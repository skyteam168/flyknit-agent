using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Hosting;
using Flyknit.Core.Sharing;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 分享对话（员工端这一半）：只带员工说的话和 AI 的回答（工具、思考、附件文件都不带）、按勾选取、
/// 认得出两种链接、编号不对不发请求、别人分享来的复制成「对话模式」的新任务。权限在服务端（server/tests/test_shares.py）。
/// </summary>
public sealed class ShareFeatureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fk-share-").FullName;
    private readonly ConversationStore _store;
    private readonly FakeServer _server = new();
    private readonly ShareFeature _feature;

    public ShareFeatureTests()
    {
        _store = new ConversationStore(Path.Combine(_dir, "history.db"));
        _feature = new ShareFeature(_server, _store);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private sealed class FakeServer : IShareServer
    {
        public List<(HttpMethod Method, string Path, string Body)> Calls { get; } = new();
        public Func<string, ShareResponse> Reply { get; set; } = _ => new(200, JsonSerializer.SerializeToElement(new { id = "AbCdEfGhIjKlMnOpQrStUv" }), "");
        public string ServerUrl => "http://fk.local:8000";

        public Task<ShareResponse> SendShareAsync(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            Calls.Add((method, path, body is null ? "" : JsonSerializer.Serialize(body)));
            return Task.FromResult(Reply(path));
        }
    }

    private static BridgeArgs Args(object o) => new(JsonSerializer.SerializeToElement(o));

    private (string Conv, ChatMessage Ask, ChatMessage Answer) Conversation()
    {
        var conv = _store.Create(ConversationMode.Agent, "整理考勤");
        var ask = ChatMessage.User("把考勤汇总一下", new[] { new Attachment { FileName = "考勤.xlsx", LocalPath = @"D:\data\考勤.xlsx" } });
        var call = new ToolCall("c1", "read_file", "{\"path\":\"D:\\\\data\\\\考勤.xlsx\"}");
        var step = ChatMessage.Assistant("", new[] { call }, reasoning: "先读文件");
        var tool = ChatMessage.ToolResult(call, "张三,迟到 2 次");
        var answer = ChatMessage.Assistant("汇总好了：张三迟到 2 次", reasoning: "内部思考");
        _store.AddMessages(conv.Id, new[] { ask, step, tool, answer });
        return (conv.Id, ask, answer);
    }

    [Fact]
    public async Task OnlyWordsAreSharedNeverToolsThinkingOrFiles()
    {
        var (conv, _, _) = Conversation();
        var r = await _feature.HandleAsync("share.create", Args(new { conversationId = conv, title = "考勤", scope = "department" }), default);
        var (method, path, body) = _server.Calls.Single();
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("api/v1/shares", path);
        using var doc = JsonDocument.Parse(body);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(new[] { "user", "assistant" }, messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Contains("（附件：考勤.xlsx）", messages[0].GetProperty("content").GetString());
        Assert.DoesNotContain("D:\\data", body);        // 本机路径不出去
        Assert.DoesNotContain("迟到 2 次\"", body.Replace("张三迟到 2 次", "")); // 工具结果不出去
        Assert.DoesNotContain("内部思考", body);
        Assert.DoesNotContain("read_file", body);
        Assert.Equal("department", doc.RootElement.GetProperty("scope").GetString());
        // 界面拿到完整链接
        Assert.Equal("http://fk.local:8000/s/AbCdEfGhIjKlMnOpQrStUv", r!.GetType().GetProperty("link")!.GetValue(r));
    }

    [Fact]
    public void OnlyTheTickedMessagesAreTaken()
    {
        var (conv, _, answer) = Conversation();
        var picked = _feature.Collect(conv, new[] { answer.Id });
        Assert.Equal("汇总好了：张三迟到 2 次", picked.Single().Content);
        Assert.Empty(_feature.Collect("no-such-conversation", Array.Empty<string>()));
    }

    [Theory]
    [InlineData("flyknit://share/AbCdEfGhIjKlMnOpQrStUv", "AbCdEfGhIjKlMnOpQrStUv")]
    [InlineData("http://10.0.0.5:8000/s/AbCdEfGhIjKlMnOpQrStUv", "AbCdEfGhIjKlMnOpQrStUv")]
    [InlineData("看看这个 https://fk.corp/s/AbCdEfGhIjKl_-MnOpQr 谢谢", "AbCdEfGhIjKl_-MnOpQr")]
    [InlineData("AbCdEfGhIjKlMnOpQrStUv", "AbCdEfGhIjKlMnOpQrStUv")]
    [InlineData("flyknit://share/../../admin", null)]
    [InlineData("https://example.com/other", null)]
    [InlineData("", null)]
    public void LinksAreRecognised(string text, string? id) => Assert.Equal(id, ShareFeature.ParseLink(text));

    [Fact]
    public void OnlyShareLinksInStartupArgumentsCount()
    {
        Assert.Equal("AbCdEfGhIjKlMnOpQrStUv", ShareFeature.FromArgs(new[] { "flyknit://share/AbCdEfGhIjKlMnOpQrStUv/" }));
        Assert.Null(ShareFeature.FromArgs(new[] { "--silent" }));
        Assert.Null(ShareFeature.FromArgs(new[] { "flyknit://pair?c=123" }));
        Assert.Null(ShareFeature.FromArgs(new[] { "flyknit://share/x\" --shell ask C:\\a" }));
        Assert.Null(ShareFeature.FromArgs(new[] { "https://fk/s/AbCdEfGhIjKlMnOpQrStUv" })); // 命令行里只认 flyknit://
    }

    [Fact]
    public async Task BadIdsNeverReachTheServer()
    {
        var r = await _feature.HandleAsync("share.open", Args(new { id = "../admin" }), default);
        Assert.Empty(_server.Calls);
        Assert.False((bool)r!.GetType().GetProperty("ok")!.GetValue(r)!);
    }

    [Fact]
    public async Task ServerRefusalsAreReportedAsTheyAre()
    {
        _server.Reply = _ => new(403, null, "你没有权限查看这条分享，请联系分享人邀请你");
        var r = await _feature.HandleAsync("share.open", Args(new { id = "AbCdEfGhIjKlMnOpQrStUv" }), default);
        Assert.Equal("你没有权限查看这条分享，请联系分享人邀请你", r!.GetType().GetProperty("message")!.GetValue(r));
    }

    [Fact]
    public async Task ACopiedShareBecomesAChatTaskWithoutTools()
    {
        _server.Reply = _ => new(200, JsonSerializer.SerializeToElement(new
        {
            id = "AbCdEfGhIjKlMnOpQrStUv",
            title = "AI 平台对比",
            owner = "张三",
            messages = new object[]
            {
                new { role = "user", content = "比较几家 AI 平台" },
                new { role = "assistant", content = "对比结果……" },
                new { role = "tool", content = "不该进来" },
            },
        }), "");
        var r = await _feature.HandleAsync("share.copyToTask", Args(new { id = "AbCdEfGhIjKlMnOpQrStUv" }), default);
        var id = (string)r!.GetType().GetProperty("conversationId")!.GetValue(r)!;
        var conv = _store.Get(id)!;
        Assert.Equal(ConversationMode.Chat, conv.Mode);
        Assert.Equal("AI 平台对比（张三 分享）", conv.Title);
        Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant }, _store.GetMessages(id).Select(m => m.Role));
    }
}
