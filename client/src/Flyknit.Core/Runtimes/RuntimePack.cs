using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;

namespace Flyknit.Core.Runtimes;

/// <summary>服务端下发的运行环境清单（/client/config 的 runtimes，见 server/app/services/runtime_pack.py）。</summary>
public sealed class RuntimeManifest
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("pip_index")] public string PipIndex { get; set; } = "";
    [JsonPropertyName("npm_registry")] public string NpmRegistry { get; set; } = "";
    [JsonPropertyName("items")] public List<RuntimeItem> Items { get; set; } = new();
}

public sealed class RuntimeItem
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("format")] public string Format { get; set; } = "zip";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    /// <summary>装好后加进 PATH 的子目录（相对安装目录，"" = 安装目录本身）。</summary>
    [JsonPropertyName("bin")] public List<string> Bin { get; set; } = new();
    /// <summary>装好后要能在某个 bin 目录里找到的程序，找不到就算没装好。</summary>
    [JsonPropertyName("exe")] public string Exe { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

/// <summary>一个装好、能用的运行环境。</summary>
public sealed record ReadyRuntime(string Name, string Title, string Version, IReadOnlyList<string> BinDirs);

/// <summary>
/// 运行环境包（docs/runtime-pack.md）：把 IT 上传的便携版 Python / Node.js / Git 下载到员工自己的用户目录
/// （%LOCALAPPDATA%\Flyknit\runtimes，不需要管理员权限），加到 FlyknitBuddy 进程环境变量 PATH 的**最前面**——
/// FlyknitBuddy 启动的命令、MCP 连接器（npx / uvx）、终端都继承；放在最前面是为了盖过 Windows 自带的
/// 「python.exe 去应用商店安装」空壳，AI 以为有 Python、一跑就报错的情况就没了。
///
/// 安全：
/// - 只从自己的服务端下载（设备令牌），按清单里的 SHA-256 核对，对不上不用；
/// - 解压防路径穿越（条目解出来必须在目标目录里）、跳过链接、限总大小；bin 目录只认相对路径；
/// - 只改「有没有」：运行脚本、装包照旧由命令分级和确认决定（CommandAnalyzer 把解释器当成不能自动放行）。
/// </summary>
public sealed class RuntimeManager
{
    /// <summary>解压后最多多大（防压缩炸弹）。</summary>
    public const long MaxExtractedBytes = 3L * 1024 * 1024 * 1024;

    private const string Marker = ".flyknit-ok";
    private const string SavedManifest = "manifest.json";

    private readonly Func<string, Stream, CancellationToken, Task<string?>> _download;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _originalPath;
    private RuntimeManifest _manifest = new();

    /// <param name="root">装到哪（每种每个版本一个子目录）。</param>
    /// <param name="download">从服务端下载（相对地址，写进流）；成功返回 null，失败返回原因。</param>
    public RuntimeManager(string root, Func<string, Stream, CancellationToken, Task<string?>> download, Action<string>? log = null)
    {
        Root = root;
        _download = download;
        _log = log ?? (_ => { });
        _originalPath = Environment.GetEnvironmentVariable("PATH") ?? "";
    }

    public string Root { get; }

    public IReadOnlyList<ReadyRuntime> Ready { get; private set; } = Array.Empty<ReadyRuntime>();

    public string PipIndex => _manifest.Enabled ? _manifest.PipIndex : "";

    /// <summary>装好的变了（宿主据此刷新界面、日志）。</summary>
    public event Action? Changed;

    public static string DefaultRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flyknit", "runtimes");

    /// <summary>启动时：按上次的清单把已经装好的用起来（不联网），服务端的新清单到了再 <see cref="SyncAsync"/>。</summary>
    public void LoadInstalled()
    {
        try
        {
            var file = Path.Combine(Root, SavedManifest);
            if (File.Exists(file) && JsonSerializer.Deserialize<RuntimeManifest>(File.ReadAllText(file)) is { } saved)
            {
                _manifest = saved;
                Ready = saved.Enabled ? saved.Items.Select(Installed).OfType<ReadyRuntime>().ToList() : Array.Empty<ReadyRuntime>();
                Apply();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _log("运行环境：读不了上次的清单：" + ex.Message);
        }
    }

    /// <summary>按服务端清单装齐（缺的下载、对不上的重下、不要了的删掉），然后生效。不抛异常，失败的记日志、跳过。</summary>
    public async Task SyncAsync(RuntimeManifest manifest, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _manifest = manifest;
            var ready = new List<ReadyRuntime>();
            if (manifest.Enabled)
            {
                Directory.CreateDirectory(Root);
                foreach (var item in manifest.Items)
                {
                    if (Validate(item) is { } bad)
                    {
                        _log($"运行环境：{item.Name} {item.Version} 清单不对（{bad}），跳过");
                        continue;
                    }
                    var have = Installed(item);
                    if (have is null)
                    {
                        try
                        {
                            have = await InstallAsync(item, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                        {
                            _log($"运行环境：{item.Title} {item.Version} 安装失败：{ex.Message}");
                        }
                    }
                    if (have is not null)
                    {
                        ready.Add(have);
                    }
                }
                Cleanup(manifest);
            }
            Ready = ready;
            try
            {
                Directory.CreateDirectory(Root);
                File.WriteAllText(Path.Combine(Root, SavedManifest), JsonSerializer.Serialize(manifest));
            }
            catch (IOException)
            {
            }
            Apply();
            Changed?.Invoke();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>清单里的一项合不合规（防服务端被冒充或配错时把东西装到别处、往 PATH 里加奇怪的目录）。</summary>
    public static string? Validate(RuntimeItem item)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(item.Name, "^[a-z]{2,20}$"))
        {
            return "名称";
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(item.Version, @"^[0-9A-Za-z][0-9A-Za-z.\-_+]{0,39}$"))
        {
            return "版本号";
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(item.Sha256, "^[0-9a-f]{64}$"))
        {
            return "校验值";
        }
        if (item.Format is not ("zip" or "tar.gz"))
        {
            return "格式";
        }
        if (item.Bin.Count == 0 || item.Bin.Any(b => Path.IsPathRooted(b) || b.Split('/', '\\').Any(p => p == "..") || b.Contains(':')))
        {
            return "bin 目录";
        }
        if (item.Exe.Length == 0 || item.Exe.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
        {
            return "程序名";
        }
        if (!item.Url.StartsWith("api/v1/runtimes/", StringComparison.Ordinal) || item.Url.Contains(".."))
        {
            return "下载地址";
        }
        return null;
    }

    private string DirOf(RuntimeItem item) => Path.Combine(Root, $"{item.Name}-{item.Version}");

    /// <summary>已经装好、校验值对得上、程序在：返回它；否则 null。</summary>
    private ReadyRuntime? Installed(RuntimeItem item)
    {
        if (Validate(item) is not null)
        {
            return null;
        }
        var dir = DirOf(item);
        var marker = Path.Combine(dir, Marker);
        try
        {
            if (!File.Exists(marker) || File.ReadAllText(marker).Trim() != item.Sha256)
            {
                return null;
            }
        }
        catch (IOException)
        {
            return null;
        }
        var bins = item.Bin.Select(b => b.Length == 0 ? dir : Path.Combine(dir, b)).Where(Directory.Exists).ToList();
        return bins.Any(b => File.Exists(Path.Combine(b, item.Exe)))
            ? new ReadyRuntime(item.Name, item.Title.Length > 0 ? item.Title : item.Name, item.Version, bins)
            : null;
    }

    private async Task<ReadyRuntime?> InstallAsync(RuntimeItem item, CancellationToken ct)
    {
        _log($"运行环境：开始下载 {item.Title} {item.Version}（{item.Size / 1024 / 1024} MB）");
        var downloads = Path.Combine(Root, ".downloads");
        Directory.CreateDirectory(downloads);
        var archive = Path.Combine(downloads, $"{item.Name}-{item.Version}.{item.Format}");
        try
        {
            await using (var file = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (await _download(item.Url, file, ct).ConfigureAwait(false) is { } error)
                {
                    _log($"运行环境：{item.Title} 下载失败：{error}");
                    return null;
                }
            }
            string actual;
            await using (var read = File.OpenRead(archive))
            {
                actual = Convert.ToHexString(await SHA256.HashDataAsync(read, ct).ConfigureAwait(false)).ToLowerInvariant();
            }
            if (actual != item.Sha256)
            {
                _log($"运行环境：{item.Title} 校验值对不上（可能下载不完整或被篡改），不用");
                return null;
            }
            var staging = Path.Combine(Root, $".tmp-{Guid.NewGuid():N}");
            try
            {
                Extract(archive, item.Format, staging);
                Flatten(staging);
                var dir = DirOf(item);
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
                Directory.Move(staging, dir);
                File.WriteAllText(Path.Combine(dir, Marker), item.Sha256);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, true);
                }
            }
            var ready = Installed(item);
            _log(ready is null
                ? $"运行环境：{item.Title} 解压后找不到 {item.Exe}，包可能不对"
                : $"运行环境：{item.Title} {item.Version} 已就绪");
            return ready;
        }
        finally
        {
            try
            {
                File.Delete(archive);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>解压，防路径穿越（解出来必须在 target 里）、跳过链接、限总大小。</summary>
    public static void Extract(string archive, string format, string target)
    {
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        long total = 0;

        string Safe(string entry)
        {
            var full = Path.GetFullPath(Path.Combine(root, entry.Replace('\\', '/').TrimStart('/')));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"压缩包里有指向外面的路径：{entry}");
            }
            return full;
        }

        void Count(long n)
        {
            total += n;
            if (total > MaxExtractedBytes)
            {
                throw new InvalidDataException("解压后太大");
            }
        }

        if (format == "zip")
        {
            using var zip = ZipFile.OpenRead(archive);
            foreach (var e in zip.Entries)
            {
                var path = Safe(e.FullName);
                if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(path);
                    continue;
                }
                Count(e.Length);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                e.ExtractToFile(path, overwrite: true);
            }
            return;
        }
        using var gz = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (tar.GetNextEntry() is { } e)
        {
            var path = Safe(e.Name);
            switch (e.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(path);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    Count(e.Length);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    e.ExtractToFile(path, overwrite: true);
                    break;
                default:
                    break; // 链接、设备文件等一律跳过
            }
        }
    }

    /// <summary>包里只有一个顶层文件夹（node-v22-win-x64/、python/）：把它的内容提上来。</summary>
    public static void Flatten(string dir)
    {
        var files = Directory.GetFiles(dir);
        var dirs = Directory.GetDirectories(dir);
        if (files.Length != 0 || dirs.Length != 1)
        {
            return;
        }
        var inner = dirs[0];
        foreach (var d in Directory.GetDirectories(inner))
        {
            Directory.Move(d, Path.Combine(dir, Path.GetFileName(d)));
        }
        foreach (var f in Directory.GetFiles(inner))
        {
            File.Move(f, Path.Combine(dir, Path.GetFileName(f)));
        }
        Directory.Delete(inner);
    }

    /// <summary>不在清单里的旧版本删掉（只删我们自己的「名称-版本」目录和临时目录）。</summary>
    private void Cleanup(RuntimeManifest manifest)
    {
        var keep = manifest.Items.Select(i => $"{i.Name}-{i.Version}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Directory.GetDirectories(Root))
        {
            var name = Path.GetFileName(d);
            var ours = name.StartsWith(".tmp-", StringComparison.Ordinal)
                       || (File.Exists(Path.Combine(d, Marker)) && !keep.Contains(name));
            if (!ours)
            {
                continue;
            }
            try
            {
                Directory.Delete(d, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 正在被占用（还有命令在跑）：下次再删
            }
        }
    }

    /// <summary>把装好的加到本进程环境变量里（之后启动的子进程都继承）；关掉时恢复原来的 PATH。</summary>
    public void Apply()
    {
        Environment.SetEnvironmentVariable("PATH", ComputePath(Ready.SelectMany(r => r.BinDirs), _originalPath));
        var on = _manifest.Enabled && Ready.Count > 0;
        Set("PIP_INDEX_URL", on && Ready.Any(r => r.Name == "python") ? _manifest.PipIndex : "");
        Set("NPM_CONFIG_REGISTRY", on && Ready.Any(r => r.Name == "node") ? _manifest.NpmRegistry : "");
        // Python 在中文 Windows 上默认按 GBK 读写，中文文件名、Excel 内容常乱码报错
        Set("PYTHONUTF8", on && Ready.Any(r => r.Name == "python") ? "1" : "");
        Set("PIP_DISABLE_PIP_VERSION_CHECK", on && Ready.Any(r => r.Name == "python") ? "1" : "");
    }

    private static void Set(string name, string value) => Environment.SetEnvironmentVariable(name, value.Length > 0 ? value : null);

    /// <summary>我们的目录放最前面（盖过应用商店的 python 空壳），原来的接在后面，去重。</summary>
    public static string ComputePath(IEnumerable<string> ours, string original)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        foreach (var p in ours.Concat(original.Split(Path.PathSeparator)))
        {
            var t = p.Trim();
            if (t.Length > 0 && seen.Add(t.TrimEnd('\\', '/')))
            {
                parts.Add(t);
            }
        }
        return string.Join(Path.PathSeparator, parts);
    }

    /// <summary>给模型的说明：这台电脑有哪些、怎么用。没有就不说（空串）。</summary>
    public string PromptSection()
    {
        if (Ready.Count == 0)
        {
            return "";
        }
        var sb = new StringBuilder();
        sb.AppendLine("## 运行环境（IT 统一配好的）");
        sb.Append("这台电脑上已经备好：");
        sb.AppendLine(string.Join("；", Ready.Select(r => r.Name switch
        {
            "python" => $"Python {r.Version}（python、pip）",
            "node" => $"Node.js {r.Version}（node、npm、npx）",
            "git" => $"Git {r.Version}（git）",
            _ => $"{r.Title} {r.Version}",
        })) + "。");
        sb.AppendLine("- 用 run_shell 直接用这些命令，不要说「没装」，也不要因为担心没装就改用别的办法绕；处理表格、批量改文件这类事，写个脚本跑往往最稳。");
        if (Ready.Any(r => r.Name == "python"))
        {
            sb.AppendLine("- Python 脚本放在工作区里再运行（python 脚本.py），不要用 python -c 塞一大段代码；缺第三方包用 python -m pip install 包名" +
                          (PipIndex.Length > 0 ? "（已经配好公司的镜像）" : "") + "，装包按当前权限可能要员工确认。");
        }
        sb.AppendLine("- 命令报「找不到」时先如实告诉员工，不要反复换写法重试。");
        return sb.ToString();
    }
}

/// <summary>功能模块：办事对话里告诉模型有哪些运行环境（docs/runtime-pack.md）。没有装好的就不出场。</summary>
public sealed class RuntimeRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "runtime_pack";

    private readonly RuntimeManager _runtimes;

    public RuntimeRunExtension(RuntimeManager runtimes) => _runtimes = runtimes;

    public string Id => ExtensionId;
    public IReadOnlyCollection<string> Excludes { get; } = Array.Empty<string>();

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        var text = scope.Conversation.Mode == ConversationMode.Agent ? _runtimes.PromptSection() : "";
        return ValueTask.FromResult<RunContribution?>(text.Length == 0 ? null : new RunContribution { SystemPrompt = text });
    }
}
