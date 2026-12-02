using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Chat;
using Flyknit.Core.Runtimes;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 运行环境包（docs/runtime-pack.md）：下载 → 核对 SHA-256 → 安全解压 → 加到 PATH 最前面；
/// 清单不合规、校验值不对、压缩包里有路径穿越的都不用；关掉时 PATH 恢复；告诉模型有哪些。
/// 这些测试会改本进程的环境变量，放在不并行的集合里，结束时恢复。
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class RuntimePackTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fk-rt-").FullName;
    private readonly string _path = Environment.GetEnvironmentVariable("PATH") ?? "";
    private readonly Dictionary<string, byte[]> _files = new();
    private readonly List<string> _downloads = new();
    private readonly List<string> _log = new();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _path);
        foreach (var v in new[] { "PIP_INDEX_URL", "NPM_CONFIG_REGISTRY", "PYTHONUTF8", "PIP_DISABLE_PIP_VERSION_CHECK" })
        {
            Environment.SetEnvironmentVariable(v, null);
        }
        Directory.Delete(_dir, true);
    }

    private RuntimeManager Manager() => new(Path.Combine(_dir, "runtimes"), async (url, dest, ct) =>
    {
        _downloads.Add(url);
        if (!_files.TryGetValue(url, out var bytes))
        {
            return "HTTP 404";
        }
        await dest.WriteAsync(bytes, ct);
        return null;
    }, _log.Add);

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (name, content) in entries)
            {
                using var w = new StreamWriter(z.CreateEntry(name).Open());
                w.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static byte[] TarGz(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true))
        using (var tar = new TarWriter(gz))
        {
            foreach (var (name, content) in entries)
            {
                var e = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)) };
                tar.WriteEntry(e);
            }
        }
        return ms.ToArray();
    }

    private RuntimeItem Item(string name, string version, byte[] bytes, string format = "zip", string[]? bin = null, string exe = "python.exe")
    {
        var url = $"api/v1/runtimes/{name}/file";
        _files[url] = bytes;
        return new RuntimeItem
        {
            Name = name, Title = name == "python" ? "Python" : name, Version = version, Format = format,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), Size = bytes.Length,
            Bin = (bin ?? new[] { "", "Scripts" }).ToList(), Exe = exe, Url = url,
        };
    }

    private static RuntimeManifest On(params RuntimeItem[] items) => new()
    {
        Enabled = true, PipIndex = "https://mirrors.aliyun.com/pypi/simple", NpmRegistry = "https://registry.npmmirror.com", Items = items.ToList(),
    };

    [Fact]
    public async Task InstallsVerifiesAndPutsItFirstOnPath()
    {
        var m = Manager();
        var python = Item("python", "3.13.1", Zip(("python/python.exe", "MZ"), ("python/Scripts/pip.exe", "MZ"), ("python/Lib/os.py", "")));
        await m.SyncAsync(On(python), CancellationToken.None);

        var ready = Assert.Single(m.Ready);
        Assert.Equal("3.13.1", ready.Version);
        var root = Path.Combine(_dir, "runtimes", "python-3.13.1");
        Assert.True(File.Exists(Path.Combine(root, "python.exe"))); // 唯一的顶层文件夹提上来了
        Assert.Equal(new[] { root, Path.Combine(root, "Scripts") }, ready.BinDirs);
        var path = Environment.GetEnvironmentVariable("PATH")!;
        Assert.StartsWith(root + Path.PathSeparator, path); // 放在最前面，盖过应用商店的 python 空壳
        Assert.Contains(_path.Split(Path.PathSeparator).First(p => p.Length > 0), path); // 原来的还在
        Assert.Equal("https://mirrors.aliyun.com/pypi/simple", Environment.GetEnvironmentVariable("PIP_INDEX_URL"));
        Assert.Equal("1", Environment.GetEnvironmentVariable("PYTHONUTF8"));
        Assert.Null(Environment.GetEnvironmentVariable("NPM_CONFIG_REGISTRY")); // 没装 Node 就不设

        // 再同步一次：已经装好的不再下载
        await m.SyncAsync(On(python), CancellationToken.None);
        Assert.Single(_downloads);

        // 重启：按上次的清单直接用起来（不联网）
        Environment.SetEnvironmentVariable("PATH", _path);
        var again = Manager();
        again.LoadInstalled();
        Assert.Single(again.Ready);
        Assert.StartsWith(root, Environment.GetEnvironmentVariable("PATH")!);
        Assert.Single(_downloads);
    }

    [Fact]
    public async Task TarGzAndMultiplePacksAndPromptSection()
    {
        var m = Manager();
        var node = Item("node", "22.12.0", Zip(("node-v22.12.0-win-x64/node.exe", "MZ"), ("node-v22.12.0-win-x64/npm.cmd", "")), bin: new[] { "" }, exe: "node.exe");
        var python = Item("python", "3.12.8", TarGz(("python/python.exe", "MZ"), ("python/Scripts/pip.exe", "MZ")), format: "tar.gz");
        var git = Item("git", "2.47.1", Zip(("cmd/git.exe", "MZ"), ("mingw64/bin/git.exe", "MZ")), bin: new[] { "cmd" }, exe: "git.exe");
        await m.SyncAsync(On(python, node, git), CancellationToken.None);
        Assert.Equal(new[] { "python", "node", "git" }, m.Ready.Select(r => r.Name));
        Assert.Equal("https://registry.npmmirror.com", Environment.GetEnvironmentVariable("NPM_CONFIG_REGISTRY"));

        var prompt = m.PromptSection();
        Assert.Contains("Python 3.12.8（python、pip）", prompt);
        Assert.Contains("Node.js 22.12.0（node、npm、npx）", prompt);
        Assert.Contains("Git 2.47.1（git）", prompt);
        Assert.Contains("不要说「没装」", prompt);
        Assert.Contains("已经配好公司的镜像", prompt);
        Assert.Contains("装包按当前权限可能要员工确认", prompt);

        // 功能模块：办事对话里出场，对话模式不出场
        var ext = new RuntimeRunExtension(m);
        Assert.Contains("运行环境", (await ext.PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None))!.SystemPrompt);
        Assert.Null(await ext.PrepareAsync(Scope(ConversationMode.Chat), CancellationToken.None));
    }

    [Fact]
    public async Task WrongHashOrPathTraversalIsNotUsed()
    {
        var m = Manager();
        var tampered = Item("python", "3.13.1", Zip(("python/python.exe", "MZ")));
        tampered.Sha256 = new string('0', 64);
        await m.SyncAsync(On(tampered), CancellationToken.None);
        Assert.Empty(m.Ready);
        Assert.Contains(_log, l => l.Contains("校验值对不上"));
        Assert.DoesNotContain(_dir + Path.DirectorySeparatorChar + "runtimes", Environment.GetEnvironmentVariable("PATH")!);

        var evil = Item("python", "3.13.2", Zip(("../../evil.txt", "x"), ("python.exe", "MZ")));
        await m.SyncAsync(On(evil), CancellationToken.None);
        Assert.Empty(m.Ready);
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
        Assert.Contains(_log, l => l.Contains("指向外面的路径"));
        // 临时目录收拾干净了
        Assert.DoesNotContain(Directory.GetDirectories(Path.Combine(_dir, "runtimes")), d => Path.GetFileName(d).StartsWith(".tmp-"));

        // 包里没有该有的程序：不算装好
        var empty = Item("python", "3.13.3", Zip(("readme.txt", "")));
        await m.SyncAsync(On(empty), CancellationToken.None);
        Assert.Empty(m.Ready);
    }

    [Theory]
    [InlineData("bin", "..\\..\\Windows")]
    [InlineData("bin", "C:\\Windows\\System32")]
    [InlineData("exe", "..\\cmd.exe")]
    [InlineData("url", "https://evil.example/python.zip")]
    [InlineData("url", "api/v1/runtimes/../admin")]
    [InlineData("version", "../1")]
    [InlineData("name", "Python;rm")]
    [InlineData("format", "exe")]
    public void BadManifestEntriesAreRejected(string field, string value)
    {
        var item = new RuntimeItem
        {
            Name = "python", Version = "3.13.1", Format = "zip", Sha256 = new string('a', 64), Bin = new() { "" }, Exe = "python.exe",
            Url = "api/v1/runtimes/python/file",
        };
        switch (field)
        {
            case "bin": item.Bin = new() { value }; break;
            case "exe": item.Exe = value; break;
            case "url": item.Url = value; break;
            case "version": item.Version = value; break;
            case "name": item.Name = value; break;
            case "format": item.Format = value; break;
        }
        Assert.NotNull(RuntimeManager.Validate(item));
    }

    [Fact]
    public async Task DisablingRestoresPathAndNewVersionReplacesOld()
    {
        var m = Manager();
        await m.SyncAsync(On(Item("python", "3.12.8", Zip(("python.exe", "MZ")))), CancellationToken.None);
        await m.SyncAsync(On(Item("python", "3.13.1", Zip(("python.exe", "MZ"), ("Scripts/pip.exe", "MZ")))), CancellationToken.None);
        var dirs = Directory.GetDirectories(Path.Combine(_dir, "runtimes")).Select(Path.GetFileName).Where(n => !n!.StartsWith('.')).ToList();
        Assert.Equal(new[] { "python-3.13.1" }, dirs); // 旧版本删掉了

        await m.SyncAsync(new RuntimeManifest { Enabled = false }, CancellationToken.None);
        Assert.Empty(m.Ready);
        Assert.Equal(RuntimeManager.ComputePath(Array.Empty<string>(), _path), Environment.GetEnvironmentVariable("PATH"));
        Assert.Null(Environment.GetEnvironmentVariable("PIP_INDEX_URL"));
        Assert.Equal("", m.PromptSection());
    }

    [Fact]
    public void ComputePathPutsOursFirstAndDedupes()
    {
        var sep = Path.PathSeparator;
        // 测试机上路径分隔符可能是 ':'，路径里不用盘符
        var original = $"/win{sep}/apps/WindowsApps{sep}/rt/python/{sep}";
        Assert.Equal($"/rt/python{sep}/rt/python/Scripts{sep}/win{sep}/apps/WindowsApps",
            RuntimeManager.ComputePath(new[] { "/rt/python", "/rt/python/Scripts" }, original));
    }

    private static RunScope Scope(ConversationMode mode) => new()
    {
        Conversation = new Conversation { Id = "c1", Mode = mode },
        Query = "把这个 Excel 汇总一下",
        History = new[] { ChatMessage.User("把这个 Excel 汇总一下") },
        RunId = "r1",
        Scene = "agent",
        Confirm = new AllowAll(),
    };

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }
}

[CollectionDefinition("ProcessEnvironment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
}
