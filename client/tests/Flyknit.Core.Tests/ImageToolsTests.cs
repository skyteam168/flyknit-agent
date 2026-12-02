using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Chat;
using Flyknit.Core.Images;
using Flyknit.Core.Security;
using Flyknit.Core.Sharing;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 出图（docs/image-generation.md）：generate_image 只把描述交给服务端、把返回的图存进工作区「图片」文件夹；
/// render_image 交给宿主渲染；写文件照常过权限；功能模块按服务端开关和渲染能力出场；对话模式只提醒切办事模式。
/// </summary>
public sealed class ImageToolsTests : IDisposable
{
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
    private readonly string _ws = Directory.CreateTempSubdirectory("fk-img-").FullName;
    private readonly List<(HttpMethod Method, string Path, string Body)> _calls = new();
    private Func<ShareResponse> _reply = () => new(200, JsonSerializer.SerializeToElement(new
    {
        model = "千问生图",
        note = "",
        images = new[] { new { mime = "image/png", data = Convert.ToBase64String(Png) }, new { mime = "image/jpeg", data = Convert.ToBase64String(Png) } },
    }), "");

    public void Dispose() => Directory.Delete(_ws, true);

    private Task<ShareResponse> Send(HttpMethod m, string p, object? b, CancellationToken ct)
    {
        _calls.Add((m, p, b is null ? "" : JsonSerializer.Serialize(b)));
        return Task.FromResult(_reply());
    }

    private readonly List<FileChange> _changes = new();

    private ToolContext Ctx(PermissionMode mode = PermissionMode.Workspace, string? ws = "") =>
        new() { Policy = CommandPolicy.Default(), ConversationId = "c1", Permission = mode, Workspace = ws == "" ? _ws : ws, RecordChange = _changes.Add };

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    private sealed class FakeRenderer : IHtmlImageRenderer
    {
        public List<(string Html, int Width)> Calls { get; } = new();
        public byte[]? Result { get; set; } = Png;

        public Task<byte[]?> RenderAsync(string html, int width, CancellationToken ct)
        {
            Calls.Add((html, width));
            return Task.FromResult(Result);
        }
    }

    [Fact]
    public async Task GenerateSavesImagesIntoTheWorkspaceImagesFolder()
    {
        var tool = new GenerateImageTool(Send);
        var ctx = Ctx();
        Assert.Equal(RiskLevel.Auto, tool.Assess(Args(new { prompt = "白色飞织跑鞋" }), ctx).Level);

        var r = await tool.ExecuteAsync(Args(new { prompt = "白色飞织跑鞋，产品图", shape = "LANDSCAPE", n = 9, file_name = "../../跑鞋" }), ctx, CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        var call = Assert.Single(_calls);
        Assert.Equal("api/v1/images/generate", call.Path);
        using var sent = JsonDocument.Parse(call.Body);
        Assert.Equal("landscape", sent.RootElement.GetProperty("shape").GetString());
        Assert.Equal(4, sent.RootElement.GetProperty("n").GetInt32()); // 最多 4 张
        Assert.Equal("c1", sent.RootElement.GetProperty("conversation_id").GetString());

        // 文件名里的路径去掉，不会写到工作区外面；同名不覆盖；扩展名按图片类型
        var dir = Path.Combine(_ws, "图片");
        Assert.Equal(new[] { Path.Combine(dir, "跑鞋.png"), Path.Combine(dir, "跑鞋.jpg") }, r.Outputs);
        var again = await tool.ExecuteAsync(Args(new { prompt = "再来一张", file_name = "跑鞋" }), ctx, CancellationToken.None);
        Assert.Equal(Path.Combine(dir, "跑鞋-2.png"), again.Outputs![0]); // 同名不覆盖
        Assert.All(r.Outputs!, p => Assert.Equal(Png, File.ReadAllBytes(p)));
        Assert.Contains("已生成 2 张图片", r.Output);
        Assert.Contains("你看不到图片内容", r.Output); // 不让模型编造图里画了什么
        Assert.Equal(4, _changes.Count(c => c.Kind == FileChange.Created)); // 能在「改动」里看到、一键还原
    }

    [Fact]
    public async Task GenerateFailureExplainsAndSuggestsRenderImage()
    {
        _reply = () => new(403, null, "AI 生图没有打开，请联系 IT");
        var r = await new GenerateImageTool(Send).ExecuteAsync(Args(new { prompt = "海报" }), Ctx(), CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("AI 生图没有打开", r.Output);
        Assert.Contains("render_image", r.Output);
        Assert.False(Directory.Exists(Path.Combine(_ws, "图片")));
    }

    [Fact]
    public void WritingImagesFollowsThePermissionMode()
    {
        var gen = new GenerateImageTool(Send);
        var render = new RenderImageTool(new FakeRenderer());
        // 仅可查看：不能写文件
        Assert.NotEqual(RiskLevel.Auto, gen.Assess(Args(new { prompt = "x" }), Ctx(PermissionMode.ReadOnly)).Level);
        Assert.NotEqual(RiskLevel.Auto, render.Assess(Args(new { html = "<p>x</p>" }), Ctx(PermissionMode.ReadOnly)).Level);
        // 没有工作区：没地方存
        Assert.Equal(RiskLevel.Blocked, gen.Assess(Args(new { prompt = "x" }), Ctx(ws: null)).Level);
    }

    [Fact]
    public async Task RenderImageHandsHtmlToTheHostAndSavesPng()
    {
        var renderer = new FakeRenderer();
        var tool = new RenderImageTool(renderer);
        var html = "<html><body style='background:#fff'><h1>12 月排班表</h1></body></html>";
        var r = await tool.ExecuteAsync(Args(new { html, width = 99999, file_name = "排班表" }), Ctx(), CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        Assert.Equal((html, 2400), Assert.Single(renderer.Calls)); // 宽度封顶
        Assert.Equal(Path.Combine(_ws, "图片", "排班表.png"), Assert.Single(r.Outputs!));

        var tooLong = await tool.ExecuteAsync(Args(new { html = new string('a', RenderImageTool.MaxHtmlChars + 1) }), Ctx(), CancellationToken.None);
        Assert.False(tooLong.Ok);
        renderer.Result = null;
        var blank = await tool.ExecuteAsync(Args(new { html = "<p></p>" }), Ctx(), CancellationToken.None);
        Assert.False(blank.Ok);
        Assert.Single(r.Outputs!);
    }

    [Fact]
    public async Task EditSendsWorkspaceImagesAsReferencesAndKeepsTheOriginal()
    {
        var src = Path.Combine(_ws, "跑鞋.png");
        File.WriteAllBytes(src, Png);
        var tool = new EditImageTool(Send);
        var schema = tool.Parameters.ToJsonString();
        Assert.Contains("\"images\"", schema);

        var r = await tool.ExecuteAsync(Args(new { prompt = "把鞋面换成红色，其他不变", images = new[] { "跑鞋.png" } }), Ctx(), CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        using var sent = JsonDocument.Parse(Assert.Single(_calls).Body);
        Assert.Equal("keep", sent.RootElement.GetProperty("shape").GetString()); // 默认保持原图尺寸
        Assert.Equal(Convert.ToBase64String(Png), sent.RootElement.GetProperty("images")[0].GetString());
        Assert.Equal(Png, File.ReadAllBytes(src)); // 原图不动
        Assert.Equal(Path.Combine(_ws, "图片", "跑鞋-修改.png"), r.Outputs![0]);
        Assert.Contains("已改好", r.Output);
    }

    [Fact]
    public async Task EditRefusesBadInputsWithoutCallingTheServer()
    {
        File.WriteAllText(Path.Combine(_ws, "说明.txt"), "x");
        File.WriteAllBytes(Path.Combine(_ws, "a.png"), Png);
        var tool = new EditImageTool(Send);
        foreach (var (images, expect) in new (string[] Images, string Expect)[]
                 {
                     (Array.Empty<string>(), "images 不能为空"),
                     (new[] { "没有这个.png" }, "找不到图片"),
                     (new[] { "说明.txt" }, "只能用 PNG"),
                     (new[] { "a.png", "a.png", "a.png", "a.png" }, "最多 3 张"),
                 })
        {
            var r = await tool.ExecuteAsync(Args(new { prompt = "改", images }), Ctx(), CancellationToken.None);
            Assert.False(r.Ok);
            Assert.Contains(expect, r.Output);
        }
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("..\\..\\Windows\\x", "....Windowsx")]
    [InlineData("a/b:c*?\"<>|d", "abcd")]
    [InlineData("   ", "默认")]
    public void SafeNameKeepsFilesInsideTheImagesFolder(string input, string expected) =>
        Assert.Equal(expected.Trim('.'), ImageFiles.SafeName(input, "默认"));

    [Fact]
    public async Task ExtensionAppearsAccordingToServerSwitchAndRenderer()
    {
        var on = new ImageStatus(true, 18, 20, "千问生图");
        var agent = Scope(ConversationMode.Agent);

        var both = await new ImageRunExtension(() => on, Send, new FakeRenderer()).PrepareAsync(agent, CancellationToken.None);
        Assert.Equal(new[] { "generate_image", "render_image" }, both!.Tools.Select(t => t.Name));
        var withEdit = await new ImageRunExtension(() => on with { EditEnabled = true }, Send, new FakeRenderer()).PrepareAsync(agent, CancellationToken.None);
        Assert.Equal(new[] { "generate_image", "edit_image", "render_image" }, withEdit!.Tools.Select(t => t.Name));
        Assert.Contains("edit_image", withEdit.SystemPrompt);
        Assert.Contains("generate_image", both.SystemPrompt);
        Assert.DoesNotContain("18", both.SystemPrompt); // 剩几张会变，不放进系统提示词（会让提示词缓存失效）

        var renderOnly = await new ImageRunExtension(() => ImageStatus.Off, Send, new FakeRenderer()).PrepareAsync(agent, CancellationToken.None);
        Assert.Equal(new[] { "render_image" }, renderOnly!.Tools.Select(t => t.Name));
        Assert.Contains("没开 AI 生图", renderOnly.SystemPrompt);

        Assert.Null(await new ImageRunExtension(() => ImageStatus.Off, Send, null).PrepareAsync(agent, CancellationToken.None));

        // 对话模式没有工具：只提醒员工切到办事模式
        var chat = await new ImageRunExtension(() => on, Send, new FakeRenderer()).PrepareAsync(Scope(ConversationMode.Chat), CancellationToken.None);
        Assert.Empty(chat!.Tools);
        Assert.Equal(ImageRunExtension.ChatHint, chat.SystemPrompt);
    }

    private static RunScope Scope(ConversationMode mode) => new()
    {
        Conversation = new Conversation { Id = "c1", Mode = mode },
        Query = "画一张白色飞织跑鞋的产品图",
        History = new[] { ChatMessage.User("画一张白色飞织跑鞋的产品图") },
        RunId = "r1",
        Scene = "agent",
        Confirm = new AllowAll(),
    };

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }
}
