using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Gateway;
using Flyknit.Core.Hosting;
using Flyknit.Core.Mcp;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>员工自己添加的连接器（docs/user-connectors.md）：确认更严，界面桥模块按开关转发。</summary>
public class McpUserConnectorTests
{
    private static readonly JsonElement NoArgs = JsonDocument.Parse("{}").RootElement;

    private static ToolContext Ctx(bool taskApproval = false) => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Security = new SecuritySettings(new Dictionary<string, SecurityItem> { [SecuritySettings.McpTaskApproval] = new() { Value = taskApproval, Locked = true } }),
    };

    private static McpTool Tool(bool readOnly, bool destructive, bool userAdded, Func<bool>? marked = null, Func<bool>? taskApproval = null) =>
        new("my-linear-ab12", "Linear", new McpToolInfo("create_issue", "新建任务", "", new JsonObject { ["type"] = "object" }, readOnly, destructive),
            (_, _, _) => Task.FromResult(new McpCallResult(false, "ok")), marked, taskApproval, userAdded);

    [Fact]
    public void WritesToASelfAddedConnectorAlwaysAskAndCannotBeRemembered()
    {
        var write = Tool(false, false, userAdded: true).Assess(NoArgs, Ctx());
        Assert.Equal(RiskLevel.Confirm, write.Level);
        Assert.Equal(CommandEffect.Write, write.Effect);
        Assert.Null(write.Rule);
        Assert.False(write.Rememberable);
        // 「本次对话都允许」、AI 审核员都跳不过
        Assert.True(write.AlwaysAsk);
        Assert.False(ActionReview.Eligible("mcp__my-linear-ab12__create_issue", write));

        // 公司下发的同一种工具：照旧能「以后自动执行」
        var company = Tool(false, false, userAdded: false).Assess(NoArgs, Ctx());
        Assert.True(company.Rememberable);
    }

    [Fact]
    public void DestructiveOnesAlsoAlwaysAskAndIgnoreTaskApproval()
    {
        var d = Tool(false, true, userAdded: true, taskApproval: () => true).Assess(NoArgs, Ctx(taskApproval: true));
        Assert.Equal(CommandEffect.Destructive, d.Effect);
        Assert.True(d.AlwaysAsk);
        Assert.Null(d.SessionKey);
    }

    [Fact]
    public void AdminReadOnlyMarksDoNotApplyButDeclaredReadOnlyStillRuns()
    {
        // IT 的只读标注只对公司下发的生效（服务端本来也不给自己加的下发标注，这里再挡一道）
        var marked = Tool(false, false, userAdded: true, marked: () => true);
        Assert.False(marked.IsReadOnly);
        Assert.Equal(RiskLevel.Confirm, marked.Assess(NoArgs, Ctx()).Level);

        // 对方声明只读的查询照常直接执行（数据本来就是发给这个服务的）
        Assert.Equal(RiskLevel.Auto, Tool(true, false, userAdded: true).Assess(NoArgs, Ctx()).Level);
    }

    [Fact]
    public void VendorKnowsItWasUserAdded()
    {
        var v = JsonSerializer.Deserialize<McpVendor>("""{"id":"my-x-1a2b","name":"X","source_type":"user"}""")!;
        Assert.True(v.IsUserAdded);
        Assert.False(JsonSerializer.Deserialize<McpVendor>("""{"id":"x","name":"X"}""")!.IsUserAdded);
    }

    // ---------- 界面桥模块 ----------

    private sealed class Fake
    {
        public List<string> Calls { get; } = new();
        public JsonObject? LastBody { get; private set; }
        public Exception? SaveError { get; set; }

        public McpUserConnectorFeature.ServerCalls Server => new(
            _ => { Calls.Add("list"); return Task.FromResult<JsonNode>(new JsonObject { ["enabled"] = true }); },
            (id, body, _) =>
            {
                Calls.Add("save:" + (id ?? "new"));
                LastBody = body;
                return SaveError is { } e ? Task.FromException<JsonNode>(e) : Task.FromResult<JsonNode>(new JsonObject { ["id"] = id ?? "my-new-0001" });
            },
            (id, _) => { Calls.Add("delete:" + id); return Task.CompletedTask; },
            (q, _) => { Calls.Add("search:" + q); return Task.FromResult<JsonNode>(new JsonArray()); },
            (name, _) => { Calls.Add("registry:" + name); return Task.FromResult<JsonNode>(new JsonObject()); });
    }

    private static (McpUserConnectorFeature Feature, Fake Fake) Make(bool allowed)
    {
        var fake = new Fake();
        var feature = new McpUserConnectorFeature(fake.Server, () => allowed,
            _ => { fake.Calls.Add("refresh"); return Task.CompletedTask; },
            id => { fake.Calls.Add("forget:" + id); return Task.CompletedTask; });
        return (feature, fake);
    }

    private static BridgeArgs Args(string json) => new(JsonDocument.Parse(json).RootElement);

    private static string Json(object? o) => JsonSerializer.Serialize(o, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    [Fact]
    public async Task WhenITHasNotTurnedItOnNothingIsSent()
    {
        var (feature, fake) = Make(allowed: false);
        var r = await feature.HandleAsync("mcp.mine.save", Args("""{"connector":{"name":"X","url":"https://x.example/mcp"}}"""), default);
        Assert.Contains("\"ok\":false", Json(r));
        await feature.HandleAsync("mcp.mine.search", Args("""{"q":"github"}"""), default);
        await feature.HandleAsync("mcp.mine.registry", Args("""{"name":"a.b/c"}"""), default);
        Assert.Empty(fake.Calls);

        // 列表和删除照样能用（列表告诉界面开关状态；关掉后员工也该能删掉自己加过的）
        await feature.HandleAsync("mcp.mine.list", Args("{}"), default);
        await feature.HandleAsync("mcp.mine.delete", Args("""{"id":"my-x-1a2b"}"""), default);
        Assert.Equal(new[] { "list", "forget:my-x-1a2b", "delete:my-x-1a2b", "refresh" }, fake.Calls);
    }

    [Fact]
    public async Task SaveSendsOnlyOnlineServicesAndRefreshes()
    {
        var (feature, fake) = Make(allowed: true);
        var bad = await feature.HandleAsync("mcp.mine.save", Args("""{"connector":{"name":"X","transport":"stdio","command":"npx"}}"""), default);
        Assert.Contains("只能添加在线服务", Json(bad));
        Assert.Empty(fake.Calls);

        var ok = await feature.HandleAsync("mcp.mine.save", Args("""{"connector":{"name":"X","transport":"http","url":"https://x.example/mcp","command":"npx","env":{"A":"1"}}}"""), default);
        Assert.Contains("\"ok\":true", Json(ok));
        Assert.Equal(new[] { "save:new", "refresh" }, fake.Calls);
        // 本机程序的字段不带出去
        Assert.False(fake.LastBody!.ContainsKey("command"));
        Assert.False(fake.LastBody.ContainsKey("env"));
    }

    [Fact]
    public async Task OnlySelfAddedOnesCanBeEditedOrDeleted()
    {
        var (feature, fake) = Make(allowed: true);
        Assert.Contains("\"ok\":false", Json(await feature.HandleAsync("mcp.mine.save", Args("""{"id":"tencent-docs","connector":{"name":"X","url":"https://x/mcp"}}"""), default)));
        Assert.Contains("\"ok\":false", Json(await feature.HandleAsync("mcp.mine.delete", Args("""{"id":"tencent-docs"}"""), default)));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task ServerRefusalReasonIsShownAsIs()
    {
        var (feature, fake) = Make(allowed: true);
        fake.SaveError = new GatewayException("请求头 Authorization 里像是直接写了密钥");
        var r = await feature.HandleAsync("mcp.mine.save", Args("""{"connector":{"name":"X","url":"https://x.example/mcp"}}"""), default);
        Assert.Contains("像是直接写了密钥", Json(r));
        Assert.DoesNotContain("refresh", fake.Calls);
    }

    [Fact]
    public void FieldNamesAreConvertedButHeaderNamesAreLeftAlone()
    {
        var node = JsonNode.Parse("""{"enabled":true,"items":[{"id":"my-a-1b2c","registry_name":"a.b/c","created_at":"x","headers":{"X_Api_Token":"${T}","Authorization":"Bearer ${K}"}}]}""")!;
        var ui = McpUserConnectorFeature.ToUi(node);
        var item = ui["items"]![0]!.AsObject();
        Assert.Equal("a.b/c", item["registryName"]!.GetValue<string>());
        Assert.False(item.ContainsKey("registry_name"));
        Assert.True(item["headers"]!.AsObject().ContainsKey("X_Api_Token"));

        var search = McpUserConnectorFeature.ToUi(JsonNode.Parse("""[{"name":"a.b/c","needs_key":true}]""")!);
        Assert.True(search[0]!["needsKey"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SaveSendsServerFieldNames()
    {
        var (feature, fake) = Make(allowed: true);
        await feature.HandleAsync("mcp.mine.save", Args("""{"connector":{"name":"X","url":"https://x.example/mcp","registryName":"a.b/c"}}"""), default);
        Assert.Equal("a.b/c", fake.LastBody!["registry_name"]!.GetValue<string>());
        Assert.False(fake.LastBody.ContainsKey("registryName"));
    }
}
