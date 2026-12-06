using System.Security.Cryptography;
using System.Text;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Brand;
using Flyknit.Core.Chat;
using Flyknit.Core.Images;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 品牌素材库（docs/brand-kits.md）：文件校验后才落盘、坏编号不拼路径、关了 / 收回就删缓存、断网保留上次的、
/// 提示词里只有办事模式才给文件、render_image 把 brand: 引用换成内嵌图片。
/// </summary>
public sealed class BrandTests : IDisposable
{
    private static readonly byte[] Logo = Encoding.ASCII.GetBytes("\x89PNG fake logo bytes");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "flyknit-brand-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeServer : IBrandService
    {
        public BrandKitList? List;
        public Exception? Error;
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly List<string> Downloads = new();

        public Task<BrandKitList?> GetBrandKitsAsync(CancellationToken ct) =>
            Error is null ? Task.FromResult(List) : Task.FromException<BrandKitList?>(Error);

        public Task<byte[]?> DownloadBrandAssetAsync(string kitId, string assetId, CancellationToken ct)
        {
            Downloads.Add($"{kitId}/{assetId}");
            return Task.FromResult(Files.TryGetValue($"{kitId}/{assetId}", out var data) ? data : null);
        }
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static BrandKit Kit(string id = "acme", string assetId = "abc123", string? sha = null, string mime = "image/png") => new()
    {
        Id = id,
        Name = "飞织品牌",
        Colors = { new BrandColor { Name = "主色", Hex = "#1D4ED8", Usage = "标题" } },
        Fonts = { new BrandFont { Name = "思源黑体", Usage = "标题", Fallback = "Microsoft YaHei" } },
        Guidelines = "Logo 四周留白；不要拉伸。",
        Assets = { new BrandAsset { Id = assetId, Name = "横版 Logo", Kind = "logo", Mime = mime, Sha256 = sha ?? Sha(Logo), Width = 400, Height = 120 } },
    };

    private (BrandLibrary Library, FakeServer Server, List<string> Warnings) Make()
    {
        var server = new FakeServer();
        server.Files["acme/abc123"] = Logo;
        var warnings = new List<string>();
        return (new BrandLibrary(server, _root, warnings.Add), server, warnings);
    }

    [Fact]
    public async Task SyncDownloadsVerifiedFilesAndResolvesReferences()
    {
        var (lib, server, _) = Make();
        server.List = new BrandKitList { Enabled = true, Kits = { Kit() } };
        await lib.SyncAsync(CancellationToken.None);

        var path = lib.LocalPath("acme", "abc123");
        Assert.NotNull(path);
        Assert.Equal(Path.Combine(_root, "acme", "abc123.png"), path);
        Assert.Equal(Logo, File.ReadAllBytes(path!));
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Logo), lib.DataUri("brand:acme/abc123"));
        Assert.Null(lib.DataUri("brand:acme/zzz999"));
        Assert.Null(lib.DataUri("x brand:acme/abc123")); // 只认整个引用

        // 再同步：本机文件校验对了就不重新下载
        await lib.SyncAsync(CancellationToken.None);
        Assert.Single(server.Downloads);
    }

    [Fact]
    public async Task BadHashesAndIdsNeverReachTheDisk()
    {
        var (lib, server, warnings) = Make();
        server.Files["acme/def456"] = Logo;
        var kit = Kit(sha: new string('0', 64));
        kit.Assets.Add(new BrandAsset { Id = "../../x", Name = "坏编号", Mime = "image/png", Sha256 = Sha(Logo) });
        kit.Assets.Add(new BrandAsset { Id = "def456", Name = "不认的类型", Mime = "text/html", Sha256 = Sha(Logo) });
        server.List = new BrandKitList { Enabled = true, Kits = { kit, Kit(id: "../evil") } };
        await lib.SyncAsync(CancellationToken.None);

        Assert.Single(lib.Kits);
        Assert.Empty(lib.Kits[0].Assets); // 校验不对的、坏编号的、类型不认的都去掉
        Assert.Contains(warnings, w => w.Contains("校验不对"));
        Assert.Equal(new[] { "acme/abc123" }, server.Downloads);
        Assert.False(Directory.Exists(Path.Combine(_root, "acme")) && Directory.GetFiles(Path.Combine(_root, "acme")).Length > 0);
        Assert.False(Directory.Exists(Path.GetFullPath(Path.Combine(_root, "..", "evil"))));
    }

    [Fact]
    public async Task SwitchedOffOrRevokedClearsTheCacheButOfflineKeepsIt()
    {
        var (lib, server, warnings) = Make();
        server.List = new BrandKitList { Enabled = true, Kits = { Kit() } };
        await lib.SyncAsync(CancellationToken.None);
        Assert.NotNull(lib.LocalPath("acme", "abc123"));

        server.Error = new HttpRequestException("断网");
        await lib.SyncAsync(CancellationToken.None);
        Assert.Single(lib.Kits); // 断网：先用上次的
        Assert.Contains(warnings, w => w.Contains("断网"));

        server.Error = null;
        server.List = new BrandKitList { Enabled = false, Kits = { Kit() } }; // IT 关了总开关
        await lib.SyncAsync(CancellationToken.None);
        Assert.Empty(lib.Kits);
        Assert.False(Directory.Exists(Path.Combine(_root, "acme")));

        server.List = new BrandKitList { Enabled = true, Kits = { Kit() } };
        await lib.SyncAsync(CancellationToken.None);
        server.List = null; // 老服务端（或接口没了）
        await lib.SyncAsync(CancellationToken.None);
        Assert.Empty(lib.Kits);
        Assert.False(Directory.Exists(Path.Combine(_root, "acme")));
    }

    [Fact]
    public async Task PromptHasBrandInBothModesButFilesOnlyWhenDoingTasks()
    {
        var (lib, server, _) = Make();
        var ext = new BrandRunExtension(lib);
        Assert.Null(await ext.PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None)); // 没素材：不出场

        server.List = new BrandKitList { Enabled = true, Kits = { Kit() } };
        await lib.SyncAsync(CancellationToken.None);
        var agent = (await ext.PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None))!;
        Assert.Contains("#1D4ED8", agent.SystemPrompt);
        Assert.Contains("Microsoft YaHei", agent.SystemPrompt);
        Assert.Contains("不要拉伸", agent.SystemPrompt);
        Assert.Contains("brand:acme/abc123", agent.SystemPrompt);
        Assert.Contains(lib.LocalPath("acme", "abc123")!, agent.SystemPrompt);
        Assert.Contains("参考资料", agent.SystemPrompt);
        Assert.Empty(agent.Tools); // 只加提示词

        var chat = (await ext.PrepareAsync(Scope(ConversationMode.Chat), CancellationToken.None))!;
        Assert.Contains("#1D4ED8", chat.SystemPrompt);
        Assert.DoesNotContain("brand:acme", chat.SystemPrompt);
        Assert.DoesNotContain(_root, chat.SystemPrompt);
    }

    [Fact]
    public void LongGuidelinesAreTrimmed()
    {
        var kit = Kit();
        kit.Guidelines = new string('规', 3000);
        var text = BrandRunExtension.Guide(new[] { kit }, agent: false, (_, _) => null);
        Assert.Contains(new string('规', BrandRunExtension.MaxGuidelineChars) + "…", text);
        Assert.DoesNotContain(new string('规', BrandRunExtension.MaxGuidelineChars + 1), text);
    }

    [Fact]
    public void RenderImageInlinesBrandReferences()
    {
        var html = "<img src=\"brand:acme/abc123\"><img src='brand:acme/abc123'><div style=\"background:url(brand:acme/zzz999)\"></div>";
        var calls = 0;
        var (output, missing) = RenderImageTool.InlineBrandAssets(html, r =>
        {
            calls++;
            return r == "brand:acme/abc123" ? "data:image/png;base64,AAA" : null;
        });
        Assert.Equal("<img src=\"data:image/png;base64,AAA\"><img src='data:image/png;base64,AAA'><div style=\"background:url(brand:acme/zzz999)\"></div>", output);
        Assert.Equal(new[] { "brand:acme/zzz999" }, missing);
        Assert.Equal(2, calls); // 同一个引用只读一次文件

        // 没有品牌素材：原样
        Assert.Equal(html, RenderImageTool.InlineBrandAssets(html, null).Html);
    }

    [Fact]
    public async Task RenderImageToolPassesInlinedHtmlToTheRenderer()
    {
        var ws = Path.Combine(_root, "ws");
        Directory.CreateDirectory(ws);
        var renderer = new CapturingRenderer();
        var tool = new RenderImageTool(renderer, r => r == "brand:acme/abc123" ? "data:image/png;base64,AAA" : null);
        var args = System.Text.Json.JsonSerializer.SerializeToElement(new { html = "<img src=\"brand:acme/abc123\"><img src=\"brand:acme/nope99\">" });
        var ctx = new Flyknit.Core.Tools.ToolContext
        {
            Policy = CommandPolicy.Default(), ConversationId = "c1", Permission = PermissionMode.Workspace, Workspace = ws, RecordChange = _ => { },
        };
        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);
        Assert.True(result.Ok, result.Output);
        Assert.Contains("data:image/png;base64,AAA", renderer.Html);
        Assert.Contains("brand:acme/nope99", result.Output);
    }

    private sealed class CapturingRenderer : IHtmlImageRenderer
    {
        public string Html = "";

        public Task<byte[]?> RenderAsync(string html, int width, CancellationToken ct)
        {
            Html = html;
            return Task.FromResult<byte[]?>(new byte[] { 1, 2, 3 });
        }
    }

    private static RunScope Scope(ConversationMode mode) => new()
    {
        Conversation = new Conversation { Id = "c1", Mode = mode },
        Query = "做一张招聘海报",
        History = new[] { ChatMessage.User("做一张招聘海报") },
        RunId = "r1",
        Scene = "agent",
        Confirm = new AllowAll(),
    };

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }
}
