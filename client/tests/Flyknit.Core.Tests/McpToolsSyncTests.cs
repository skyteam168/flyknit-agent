using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Flyknit.Core.Mcp;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 已连接的 MCP 服务新增 / 去掉工具后，不用断开重连就能同步：
/// 对方的通知（本机进程、HTTP 推送通道）立刻同步；不发通知的靠定时刷新和「刷新」按钮。
/// </summary>
public class McpToolsSyncTests
{
    /// <summary>可以随时改工具列表的 Streamable HTTP 服务；Push=true 时 GET 推送通道推一条「工具变了」。</summary>
    private sealed class ChangingServer : HttpMessageHandler
    {
        public List<string> ToolNames { get; } = new() { "read_doc" };
        public string Description { get; set; } = "读文档";
        public bool Push { get; init; }
        public int Gets;
        public int Lists;
        public TaskCompletionSource PushGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref Gets);
                if (!Push)
                {
                    return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
                }
                // 等测试改好工具列表再推通知
                await PushGate.Task.WaitAsync(ct);
                var sse = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            var id = body["id"];
            if (id is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            JsonObject result;
            switch (body["method"]!.ToString())
            {
                case "initialize":
                    result = new JsonObject
                    {
                        ["protocolVersion"] = "2025-03-26",
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                        ["serverInfo"] = new JsonObject { ["name"] = "docs", ["version"] = "1.0" },
                    };
                    break;
                case "tools/list":
                    Interlocked.Increment(ref Lists);
                    var tools = new JsonArray();
                    lock (ToolNames)
                    {
                        foreach (var name in ToolNames)
                        {
                            tools.Add(new JsonObject { ["name"] = name, ["description"] = name == "read_doc" ? Description : name });
                        }
                    }
                    result = new JsonObject { ["tools"] = tools };
                    break;
                default:
                    result = new JsonObject();
                    break;
            }
            var json = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static McpServerConfig Config() => new()
    {
        Id = "docs",
        Name = "文档",
        Transport = "http",
        Url = "https://docs.example.com/mcp",
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static McpToolInfo Tool(string name, string description = "") =>
        new(name, "", description, new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, false, false);

    [Fact]
    public void DiffNamesAddedRemovedAndChangedTools()
    {
        var before = new[] { Tool("a"), Tool("b", "旧说明"), Tool("c") };
        var after = new[] { Tool("a"), Tool("b", "新说明"), Tool("d") };
        var diff = McpConnection.Diff(before, after);
        Assert.Equal(new[] { "d" }, diff.Added);
        Assert.Equal(new[] { "c" }, diff.Removed);
        Assert.Equal(new[] { "b" }, diff.Changed);
        Assert.False(diff.Same);
        Assert.True(McpConnection.Diff(before, before.Reverse().ToArray()).Same); // 顺序不同不算变
    }

    [Fact]
    public async Task RefreshPicksUpNewToolsWithoutReconnecting()
    {
        var server = new ChangingServer();
        await using var conn = await McpConnection.ConnectAsync(Config(), new HttpClient(server), "1.0", null, null, CancellationToken.None);
        var changed = 0;
        conn.ToolsChanged += () => changed++;
        Assert.Equal(new[] { "read_doc" }, conn.Tools.Select(t => t.Name));

        // 没变：不打扰
        Assert.False(await conn.RefreshToolsAsync(CancellationToken.None));
        Assert.Equal(0, changed);

        lock (server.ToolNames)
        {
            server.ToolNames.Add("create_sheet");
        }
        Assert.True(await conn.RefreshToolsAsync(CancellationToken.None));
        Assert.Equal(new[] { "read_doc", "create_sheet" }, conn.Tools.Select(t => t.Name));
        Assert.Equal(1, changed);

        // 只改了说明也要同步（模型看说明决定怎么用）
        server.Description = "读文档（支持表格）";
        Assert.True(await conn.RefreshToolsAsync(CancellationToken.None));
        Assert.Equal("读文档（支持表格）", conn.Tools.First(t => t.Name == "read_doc").Description);
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task HttpPushChannelSyncsToolsAsSoonAsTheServerSaysTheyChanged()
    {
        var server = new ChangingServer { Push = true };
        await using var conn = await McpConnection.ConnectAsync(Config(), new HttpClient(server), "1.0", null, null, CancellationToken.None);
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.ToolsChanged += () => synced.TrySetResult();

        lock (server.ToolNames)
        {
            server.ToolNames.Add("export_pdf");
        }
        server.PushGate.SetResult();
        await synced.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(conn.Tools, t => t.Name == "export_pdf");
        Assert.True(server.Gets >= 1);
    }

    [Fact]
    public async Task ServersWithoutAPushChannelAreAskedOnlyOnce()
    {
        var server = new ChangingServer();
        await using var conn = await McpConnection.ConnectAsync(Config(), new HttpClient(server), "1.0", null, null, CancellationToken.None);
        await Task.Delay(300);
        Assert.Equal(1, server.Gets); // 405 之后不再反复敲门
    }

    [Fact]
    public async Task HealthCheckRefreshesToolsOnScheduleButNotWhileACallIsRunning()
    {
        var polls = 0;
        var pending = 1;
        var last = DateTimeOffset.MinValue;
        await using var monitor = new McpHealthMonitor(_ => Task.FromResult(TimeSpan.FromMilliseconds(1)), () => pending,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(200))
            .WithToolsPoll(_ =>
            {
                Interlocked.Increment(ref polls);
                last = DateTimeOffset.Now;
                return Task.CompletedTask;
            }, () => last, TimeSpan.FromMilliseconds(100));
        monitor.Start();

        await Task.Delay(150);
        Assert.Equal(0, polls); // 正在调用工具：不去拉

        pending = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (polls < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.True(polls >= 2);
        Assert.True(polls < 10); // 按间隔拉，不是每次 ping 都拉
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheOldToolsAndIsNotAHealthFailure()
    {
        var unhealthy = false;
        var last = DateTimeOffset.MinValue;
        await using var monitor = new McpHealthMonitor(_ => Task.FromResult(TimeSpan.FromMilliseconds(1)), () => 0,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(200))
            .WithToolsPoll(_ => throw new McpException("tools/list 超时"), () => last, TimeSpan.Zero);
        monitor.Unhealthy += _ => unhealthy = true;
        monitor.Start();
        await Task.Delay(200);
        Assert.False(unhealthy);
    }
}
