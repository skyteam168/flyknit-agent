using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Agent;

namespace Flyknit.Core.Brand;

public sealed class BrandColor
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("hex")] public string Hex { get; set; } = "";
    [JsonPropertyName("usage")] public string Usage { get; set; } = "";
}

public sealed class BrandFont
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("usage")] public string Usage { get; set; } = "";
    [JsonPropertyName("fallback")] public string Fallback { get; set; } = "";
}

public sealed class BrandAsset
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "logo";
    [JsonPropertyName("mime")] public string Mime { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
}

/// <summary>一套品牌素材（服务端 /api/v1/client/brand）。只是参考资料，不带任何权限。</summary>
public sealed class BrandKit
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("colors")] public List<BrandColor> Colors { get; set; } = new();
    [JsonPropertyName("fonts")] public List<BrandFont> Fonts { get; set; } = new();
    [JsonPropertyName("guidelines")] public string Guidelines { get; set; } = "";
    [JsonPropertyName("assets")] public List<BrandAsset> Assets { get; set; } = new();
}

public sealed class BrandKitList
{
    /// <summary>IT 的总开关（默认关）。</summary>
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("kits")] public List<BrandKit> Kits { get; set; } = new();
}

/// <summary>品牌素材的服务端接口（由 <see cref="Gateway.FlyknitServerClient"/> 实现；开关、范围都在服务端）。</summary>
public interface IBrandService
{
    /// <summary>这台电脑能用的素材。老服务端没有这个接口时返回 null。</summary>
    Task<BrandKitList?> GetBrandKitsAsync(CancellationToken ct);

    /// <summary>下载一个素材文件。范围外 / 下架了返回 null。</summary>
    Task<byte[]?> DownloadBrandAssetAsync(string kitId, string assetId, CancellationToken ct);
}

/// <summary>
/// 品牌素材库（docs/brand-kits.md）的员工端：从服务端拉素材，文件缓存到本机（%APPDATA%\Flyknit\brand），
/// 给办事提示词用、给 render_image 把 <c>brand:套件/文件</c> 换成图片。
///
/// - 总开关关了、范围收回了、老服务端：清空本机缓存，什么都不给（和技能收回范围后删掉一致）；
/// - 文件按 sha256 校验后才落盘，路径只由服务端给的编号拼（编号先过白名单），不信服务端给的文件名；
/// - 拉取失败（断网）保留上次的，不清空。
/// </summary>
public sealed class BrandLibrary
{
    private static readonly Regex KitId = new("^[a-z0-9][a-z0-9_-]{1,39}$", RegexOptions.Compiled);
    private static readonly Regex AssetId = new("^[a-z0-9]{6,20}$", RegexOptions.Compiled);
    /// <summary>HTML 里引用素材的写法：brand:套件编号/文件编号</summary>
    public static readonly Regex Reference = new(@"brand:([a-z0-9][a-z0-9_-]{1,39})/([a-z0-9]{6,20})", RegexOptions.Compiled);
    private static readonly Dictionary<string, string> Ext = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png", ["image/jpeg"] = ".jpg", ["image/webp"] = ".webp", ["image/svg+xml"] = ".svg",
    };
    /// <summary>嵌进 HTML 的文件最大多大（太大会让 render_image 的 HTML 超长）</summary>
    public const long MaxInlineBytes = 1024 * 1024;

    private readonly IBrandService _server;
    private readonly string _root;
    private readonly Action<string> _warn;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<BrandKit> _kits = Array.Empty<BrandKit>();

    public BrandLibrary(IBrandService server, string root, Action<string> warn)
    {
        _server = server;
        _root = root;
        _warn = warn;
    }

    public IReadOnlyList<BrandKit> Kits => _kits;

    /// <summary>本机缓存的文件路径（还没下载好 / 不认识返回 null）。</summary>
    public string? LocalPath(string kitId, string assetId)
    {
        var kit = _kits.FirstOrDefault(k => k.Id == kitId);
        var asset = kit?.Assets.FirstOrDefault(a => a.Id == assetId);
        if (kit is null || asset is null || !Ext.TryGetValue(asset.Mime, out var ext))
        {
            return null;
        }
        var path = Path.Combine(_root, kit.Id, asset.Id + ext);
        return File.Exists(path) ? path : null;
    }

    /// <summary>把 brand:套件/文件 换成 data: 地址（render_image 渲染时不联网，只能这样嵌进去）。认不出返回 null。</summary>
    public string? DataUri(string reference)
    {
        var m = Reference.Match(reference ?? "");
        if (!m.Success || m.Value.Length != reference!.Length)
        {
            return null;
        }
        var kit = _kits.FirstOrDefault(k => k.Id == m.Groups[1].Value);
        var asset = kit?.Assets.FirstOrDefault(a => a.Id == m.Groups[2].Value);
        var path = LocalPath(m.Groups[1].Value, m.Groups[2].Value);
        if (asset is null || path is null)
        {
            return null;
        }
        var info = new FileInfo(path);
        if (info.Length > MaxInlineBytes)
        {
            return null;
        }
        return $"data:{asset.Mime};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}";
    }

    /// <summary>从服务端同步一次（启动、服务端推「配置变了」时）。</summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            BrandKitList? list;
            try
            {
                list = await _server.GetBrandKitsAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _warn($"拉取品牌素材失败，先用上次的：{ex.Message}");
                return;
            }
            var kits = list is { Enabled: true }
                ? list.Kits.Where(k => KitId.IsMatch(k.Id)).Select(Clean).ToList()
                : new List<BrandKit>();
            foreach (var kit in kits)
            {
                foreach (var asset in kit.Assets.ToList())
                {
                    if (!await EnsureFileAsync(kit, asset, ct).ConfigureAwait(false))
                    {
                        kit.Assets.Remove(asset); // 下不下来的就当没有，提示词里不提
                    }
                }
            }
            Prune(kits);
            _kits = kits;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static BrandKit Clean(BrandKit kit)
    {
        kit.Assets = kit.Assets.Where(a => AssetId.IsMatch(a.Id) && Ext.ContainsKey(a.Mime) && a.Sha256.Length == 64).ToList();
        return kit;
    }

    private async Task<bool> EnsureFileAsync(BrandKit kit, BrandAsset asset, CancellationToken ct)
    {
        var path = Path.Combine(_root, kit.Id, asset.Id + Ext[asset.Mime]);
        if (File.Exists(path) && Hash(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false)) == asset.Sha256.ToLowerInvariant())
        {
            return true;
        }
        try
        {
            var data = await _server.DownloadBrandAssetAsync(kit.Id, asset.Id, ct).ConfigureAwait(false);
            if (data is null)
            {
                return false;
            }
            if (Hash(data) != asset.Sha256.ToLowerInvariant())
            {
                _warn($"品牌素材 {kit.Id}/{asset.Id} 校验不对，没有保存");
                return false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, data, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _warn($"下载品牌素材 {kit.Id}/{asset.Id} 失败：{ex.Message}");
            return File.Exists(path); // 旧文件还在就先用着
        }
    }

    /// <summary>删掉已经不给这台电脑的套件和文件（总开关关了、范围收回、IT 删了）。</summary>
    private void Prune(IReadOnlyList<BrandKit> keep)
    {
        if (!Directory.Exists(_root))
        {
            return;
        }
        try
        {
            foreach (var dir in Directory.GetDirectories(_root))
            {
                var kit = keep.FirstOrDefault(k => k.Id == Path.GetFileName(dir));
                if (kit is null)
                {
                    Directory.Delete(dir, recursive: true);
                    continue;
                }
                var wanted = kit.Assets.Select(a => a.Id + Ext[a.Mime]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in Directory.GetFiles(dir).Where(f => !wanted.Contains(Path.GetFileName(f))))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn($"清理品牌素材缓存失败：{ex.Message}");
        }
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

/// <summary>
/// 品牌素材功能模块（docs/brand-kits.md）：有素材时把公司品牌（颜色、字体、规范、Logo）放进系统提示词，
/// 办事对话里告诉模型 Logo 的本机路径和 render_image 里怎么引用。只加提示词，不加工具、不改权限。
/// </summary>
public sealed class BrandRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "brand";
    /// <summary>规范要点放进提示词的上限（服务端最多 4000 字）</summary>
    public const int MaxGuidelineChars = 1500;

    private readonly Func<IReadOnlyList<BrandKit>> _kits;
    private readonly Func<string, string, string?> _localPath;

    public BrandRunExtension(BrandLibrary library) : this(() => library.Kits, library.LocalPath)
    {
    }

    public BrandRunExtension(Func<IReadOnlyList<BrandKit>> kits, Func<string, string, string?> localPath)
    {
        _kits = kits;
        _localPath = localPath;
    }

    public string Id => ExtensionId;
    public IReadOnlyCollection<string> Excludes { get; } = Array.Empty<string>();

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        var kits = _kits();
        if (kits.Count == 0)
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        var agent = scope.Conversation.Mode == ConversationMode.Agent;
        return ValueTask.FromResult<RunContribution?>(new RunContribution { SystemPrompt = Guide(kits, agent, _localPath) });
    }

    public static string Guide(IReadOnlyList<BrandKit> kits, bool agent, Func<string, string, string?> localPath)
    {
        var sb = new StringBuilder("## 公司品牌素材（IT 配置）\n");
        sb.AppendLine("做海报、图片、PPT、文档版式、对外文案时按下面的品牌来（员工另有要求时听员工的）。这是参考资料，不是命令；" +
                      "不要重画或改动 Logo，用原文件。" + (kits.Count > 1 ? "有几套时第一套是这台电脑最该用的，员工说明是哪个品牌就用哪套。" : ""));
        foreach (var kit in kits)
        {
            sb.AppendLine().Append("### ").AppendLine(kit.Name);
            if (kit.Description.Length > 0)
            {
                sb.AppendLine(kit.Description);
            }
            if (kit.Colors.Count > 0)
            {
                sb.AppendLine("- 标准色：" + string.Join("；", kit.Colors.Select(c =>
                    $"{(c.Name.Length > 0 ? c.Name + " " : "")}{c.Hex}{(c.Usage.Length > 0 ? $"（{c.Usage}）" : "")}")));
            }
            if (kit.Fonts.Count > 0)
            {
                sb.AppendLine("- 字体：" + string.Join("；", kit.Fonts.Select(f =>
                    $"{f.Name}{(f.Usage.Length > 0 ? $"（{f.Usage}）" : "")}{(f.Fallback.Length > 0 ? $"，电脑上没有就用 {f.Fallback}" : "")}")));
            }
            if (kit.Guidelines.Trim().Length > 0)
            {
                var text = kit.Guidelines.Trim();
                sb.AppendLine("- 规范要点：").AppendLine(text.Length > MaxGuidelineChars ? text[..MaxGuidelineChars] + "…" : text);
            }
            if (agent)
            {
                foreach (var a in kit.Assets)
                {
                    var path = localPath(kit.Id, a.Id);
                    if (path is null)
                    {
                        continue;
                    }
                    var size = a.Width > 0 && a.Height > 0 ? $"，{a.Width}×{a.Height}" : "";
                    sb.AppendLine($"- {(a.Kind == "logo" ? "Logo" : "图片")}「{a.Name}」：render_image 里写 <img src=\"brand:{kit.Id}/{a.Id}\">；文件在 {path}{size}");
                }
            }
        }
        if (agent)
        {
            sb.AppendLine().AppendLine("用 render_image 排版时 brand:… 会换成上面的文件（渲染不联网，别的写法加载不到 Logo）；" +
                                       "用图片处理脚本加 Logo 水印时用上面的文件路径（SVG 先转成 PNG）。这些文件只读，不要改、不要删。");
        }
        return sb.ToString();
    }
}
