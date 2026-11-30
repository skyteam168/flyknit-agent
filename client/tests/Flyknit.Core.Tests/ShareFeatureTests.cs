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

        public List<(string Path, string Name, byte[] Bytes)> Uploads { get; } = new();
        public Func<string, ShareResponse> UploadReply { get; set; } = _ => new(201, null, "");
        public byte[] DownloadBytes { get; set; } = "附件内容"u8.ToArray();

        public Task<ShareResponse> UploadShareFileAsync(string path, string fileName, Stream content, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            content.CopyTo(ms);
            Uploads.Add((path, fileName, ms.ToArray()));
            return Task.FromResult(UploadReply(fileName));
        }

        public async Task<ShareResponse> DownloadShareFileAsync(string path, Stream destination, CancellationToken ct)
        {
            Calls.Add((HttpMethod.Get, path, ""));
            await destination.WriteAsync(DownloadBytes, ct);
            return new(200, null, "");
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
    public async Task AttachmentsOfTickedMessagesAreUploadedMissingOnesAreSkipped()
    {
        var conv = _store.Create(ConversationMode.Agent, "考勤");
        var report = Path.Combine(_dir, "考勤.xlsx");
        File.WriteAllText(report, "xlsx");
        var ask = ChatMessage.User("看看这个", new[]
        {
            new Attachment { FileName = "考勤.xlsx", LocalPath = report },
            new Attachment { FileName = "旧.pdf", LocalPath = Path.Combine(_dir, "已经删了.pdf") },
        });
        var other = ChatMessage.User("这个不选", new[] { new Attachment { FileName = "不选.png", LocalPath = report } });
        _store.AddMessages(conv.Id, new[] { ask, other, ChatMessage.Assistant("好的") });
        _server.UploadReply = name => name == "考勤.xlsx" ? new(201, null, "") : new(415, null, "不收");

        var r = await _feature.HandleAsync("share.create", Args(new { conversationId = conv.Id, messageIds = new[] { ask.Id }, attach = true, expiryDays = 7 }), default);
        var upload = _server.Uploads.Single();
        Assert.Equal("api/v1/shares/AbCdEfGhIjKlMnOpQrStUv/files", upload.Path);
        Assert.Equal("考勤.xlsx", upload.Name);
        var files = (ShareFeature.FileUploadResult)r!.GetType().GetProperty("files")!.GetValue(r)!;
        Assert.Equal(new[] { "考勤.xlsx" }, files.Uploaded);
        Assert.Contains(files.Skipped, x => x.Name == "旧.pdf" && x.Reason.Contains("不在"));
        Assert.Contains("\"expiry_days\":7", _server.Calls[0].Body);

        // 不勾「带附件」就一个都不传
        _server.Uploads.Clear();
        await _feature.HandleAsync("share.create", Args(new { conversationId = conv.Id }), default);
        Assert.Empty(_server.Uploads);
    }

    [Fact]
    public async Task DownloadsLandInTheDownloadFolderWithASafeName()
    {
        _feature.DownloadDir = () => Path.Combine(_dir, "downloads");
        var r = await _feature.HandleAsync("share.download", Args(new { id = "AbCdEfGhIjKlMnOpQrStUv", fileId = new string('a', 32), name = "..\\..\\Windows\\evil:name.xlsx" }), default);
        var path = (string)r!.GetType().GetProperty("path")!.GetValue(r)!;
        Assert.Equal(Path.Combine(_dir, "downloads"), Path.GetDirectoryName(path));
        Assert.Equal("evil_name.xlsx", Path.GetFileName(path));
        Assert.Equal("附件内容", File.ReadAllText(path));
        // 重名不覆盖
        var again = await _feature.HandleAsync("share.download", Args(new { id = "AbCdEfGhIjKlMnOpQrStUv", fileId = new string('a', 32), name = "evil_name.xlsx" }), default);
        Assert.Equal("evil_name (2).xlsx", Path.GetFileName((string)again!.GetType().GetProperty("path")!.GetValue(again)!));
        // 附件编号不对不发请求
        var calls = _server.Calls.Count;
        await _feature.HandleAsync("share.download", Args(new { id = "AbCdEfGhIjKlMnOpQrStUv", fileId = "../x", name = "a" }), default);
        await _feature.HandleAsync("share.deleteFile", Args(new { id = "AbCdEfGhIjKlMnOpQrStUv", fileId = "../x" }), default);
        Assert.Equal(calls, _server.Calls.Count);
    }

    private static readonly byte[] Png = { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 1, 2, 3 };

    [Fact]
    public async Task ImagesAreCapturedAtTheRightScaleAndSavedOrCopied()
    {
        var captured = new List<(int W, int H, double Scale)>();
        _feature.CapturePage = (w, h, scale) => { captured.Add((w, h, scale)); return Task.FromResult<byte[]?>(Png); };
        var target = Path.Combine(_dir, "out.png");
        string? suggested = null;
        _feature.PickSaveImage = name => { suggested = name; return target; };
        byte[]? clip = null;
        _feature.CopyImage = bytes => { clip = bytes; return true; };

        var saved = await _feature.HandleAsync("share.image", Args(new { width = 750, height = 2400, action = "save", title = "考勤/汇总:3月" }), default);
        Assert.Equal(target, saved!.GetType().GetProperty("path")!.GetValue(saved));
        Assert.Equal(Png, File.ReadAllBytes(target));
        Assert.StartsWith("考勤_汇总_3月-", suggested); // 文件名里不能有 / 和 :
        Assert.Equal((750, 2400, 2.0), captured[0]);   // 短的出 2 倍

        await _feature.HandleAsync("share.image", Args(new { width = 750, height = 12000, action = "copy" }), default);
        Assert.Equal(1.0, captured[1].Scale);          // 长的出 1 倍
        Assert.Equal(Png, clip);

        // 太长：不截，让员工少选几条
        var tooLong = await _feature.HandleAsync("share.image", Args(new { width = 750, height = 20000 }), default);
        Assert.True((bool)tooLong!.GetType().GetProperty("tooLong")!.GetValue(tooLong)!);
        // 尺寸不对、截出来不是 PNG：不保存
        var bad = await _feature.HandleAsync("share.image", Args(new { width = 50, height = 2400 }), default);
        Assert.False((bool)bad!.GetType().GetProperty("ok")!.GetValue(bad)!);
        _feature.CapturePage = (_, _, _) => Task.FromResult<byte[]?>("not a png"u8.ToArray());
        File.Delete(target);
        await _feature.HandleAsync("share.image", Args(new { width = 750, height = 2400, action = "save" }), default);
        Assert.False(File.Exists(target));
        Assert.Equal(2, captured.Count);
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
