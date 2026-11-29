using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Agent;
using Flyknit.Core.Browser;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Scheduling;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 少弹确认第 3、4 步：网页操作（完全权限打开外部网站、按网站记「本任务内不再询问」、预先授权的网站）
/// 和定时任务的预先授权（范围里不等人、范围外立刻跳过并写进结果）。
/// </summary>
public class PreAuthorizationTests
{
    private static BrowserPage Page(string url) => new()
    {
        Url = url,
        Title = "邮箱",
        Text = "",
        Elements = new()
        {
            new() { Index = 1, Tag = "button", Type = "submit", Label = "发送" },
            new() { Index = 2, Tag = "input", Name = "qty", Label = "数量" },
            new() { Index = 3, Tag = "input", Name = "idno", Label = "身份证号" },
            new() { Index = 4, Tag = "input", Type = "password", Label = "密码" },
        },
    };

    private static readonly IReadOnlySet<string> Mail = new HashSet<string> { "mail.example.com" };

    // ---------- 打开网站 ----------

    [Fact]
    public void FullPermissionOpensExternalSitesWithoutAsking()
    {
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Open("https://www.example.com/", null, PermissionMode.Workspace).Level);
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Open("https://www.example.com/", null, PermissionMode.Full).Level);
        Assert.Equal(RiskLevel.Blocked, BrowserRisk.Open("file:///C:/a.txt", null, PermissionMode.Full).Level);
    }

    [Fact]
    public void OpeningAnExternalSiteCanBeRememberedPerSite()
    {
        var d = BrowserRisk.Open("https://www.example.com/a?q=1", null);
        Assert.True(d.Rememberable);
        Assert.Equal("www.example.com", d.Rule!.Prefix);
        Assert.Equal("browser:www.example.com", d.SessionKey);
        // 记住的是完整主机名：a.com 的规则不会匹配到 a.com.evil.net
        Assert.False(ApprovalStore.StartsWithToken("www.example.com.evil.net", "www.example.com"));
    }

    [Fact]
    public void WithTheNetworkAllowlistOnlyListedSitesOpenAutomatically()
    {
        Func<string, bool> allowlist = h => h == "docs.example.com";
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Open("https://docs.example.com/", null, PermissionMode.Full, null, allowlist).Level);
        // 不在名单里：照旧问员工（浏览器以前不查白名单，不改成拦截）
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Open("https://other.com/", null, PermissionMode.Full, null, allowlist).Level);
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Open("https://mail.example.com/", null, PermissionMode.Workspace, Mail, allowlist).Level);
        // 内网照旧直接开
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Open("http://erp/", null, PermissionMode.Workspace, null, allowlist).Level);
    }

    // ---------- 提交、填写 ----------

    [Fact]
    public void SubmittingStillAsksButIsRememberedPerSite()
    {
        var page = Page("https://mail.example.com/inbox");
        var click = BrowserRisk.Click(page.Element(1), PermissionMode.Full, "mail.example.com");
        Assert.Equal(RiskLevel.Confirm, click.Level); // 完全权限下提交照样问
        Assert.Equal("browser:mail.example.com", click.SessionKey);
        Assert.Null(click.Rule); // 提交不能记成「以后自动」
        var type = BrowserRisk.Type(page.Element(2), submit: true, PermissionMode.Workspace, "mail.example.com");
        Assert.Equal("browser:mail.example.com", type.SessionKey);
        // 个人信息单独记：点过「提交」不等于同意代填身份证
        var personal = BrowserRisk.Type(page.Element(3), submit: false, PermissionMode.Workspace, "mail.example.com");
        Assert.Equal(RiskLevel.Confirm, personal.Level);
        Assert.NotEqual(click.SessionKey, personal.SessionKey);
    }

    [Fact]
    public void PreApprovedSitesOpenAndSubmitButPersonalDataAndPasswordsDoNot()
    {
        var page = Page("https://mail.example.com/inbox");
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Open("https://mail.example.com/", null, PermissionMode.Workspace, Mail).Level);
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Click(page.Element(1), PermissionMode.Workspace, "mail.example.com", Mail).Level);
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Type(page.Element(2), true, PermissionMode.Workspace, "mail.example.com", Mail).Level);
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Type(page.Element(3), false, PermissionMode.Workspace, "mail.example.com", Mail).Level);
        Assert.Equal(RiskLevel.Blocked, BrowserRisk.Type(page.Element(4), false, PermissionMode.Workspace, "mail.example.com", Mail).Level);
        // 别的网站不算
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Click(page.Element(1), PermissionMode.Workspace, "other.com", Mail).Level);
        // 仅可查看：预先授权也不能提交
        Assert.Equal(RiskLevel.Blocked, BrowserRisk.Click(page.Element(1), PermissionMode.ReadOnly, "mail.example.com", Mail).Level);
    }

    // ---------- 「本任务内不再询问」按网站算（AgentLoop 用判定带的 SessionKey） ----------

    private sealed class SiteTool : ITool
    {
        public List<string> Ran { get; } = new();
        public string Name => "browser_click";
        public string Description => "";
        public JsonObject Parameters => new();
        public PolicyDecision Assess(JsonElement args, ToolContext ctx) =>
            PolicyDecision.Confirm("点提交") with { SessionKey = BrowserRisk.SiteKey(args.Str("host")) };
        public string Describe(JsonElement args) => "点击网页元素 [1]";
        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
        {
            Ran.Add(args.Str("host"));
            return Task.FromResult(ToolResult.Success("ok"));
        }
    }

    private sealed class Answer(ConfirmChoice choice) : IConfirmationHandler
    {
        public int Asked { get; private set; }
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult(choice);
        }
    }

    private sealed class Script(params string[] hosts) : IChatGateway
    {
        private int _n;
        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            if (_n >= hosts.Length)
            {
                return Task.FromResult(new ChatTurn { Content = "完成" });
            }
            var host = hosts[_n++];
            return Task.FromResult(new ChatTurn { ToolCalls = new[] { new ToolCall($"call_{_n}", "browser_click", JsonSerializer.Serialize(new { host })) } });
        }
    }

    private sealed class NullObserver : IAgentObserver
    {
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
    }

    [Fact]
    public async Task AllowingForTheTaskOnOneSiteDoesNotCoverAnotherSite()
    {
        var tool = new SiteTool();
        var confirm = new Answer(ConfirmChoice.AllowForSession);
        var loop = new AgentLoop(new Script("a.com", "a.com", "b.com", "b.com"), new ToolRegistry().Add(tool), confirm);
        var ctx = new ToolContext { Policy = CommandPolicy.Default(), ConversationId = "c1", Workspace = Path.GetTempPath(), Security = new SecuritySettings() };
        await loop.RunAsync(new List<ChatMessage> { ChatMessage.System("s"), ChatMessage.User("发邮件") }, Scenes.Agent, ctx, new NullObserver(), useTools: true, CancellationToken.None);
        Assert.Equal(new[] { "a.com", "a.com", "b.com", "b.com" }, tool.Ran);
        Assert.Equal(2, confirm.Asked); // 每个网站问一次
    }

    [Fact]
    public void ChildContextsKeepThePreApprovedSites()
    {
        var ctx = new ToolContext { Policy = CommandPolicy.Default(), ConversationId = "c1", TrustedSites = Mail };
        Assert.Same(Mail, ctx.ForChild("r", PermissionMode.Workspace).TrustedSites);
    }

    // ---------- 定时任务的预先授权 ----------

    [Theory]
    [InlineData("mail.example.com", "mail.example.com")]
    [InlineData("https://ERP.Example.com/home?x=1", "erp.example.com")]
    [InlineData("http://10.0.0.5:8080/a", "10.0.0.5")]
    [InlineData("*.example.com", null)]
    [InlineData("mail example.com", null)]
    [InlineData("ftp://files.example.com", null)]
    [InlineData("", null)]
    public void SitesAreStoredAsHostNames(string raw, string? expected)
    {
        Assert.Equal(expected, ScheduleAuthorization.HostOf(raw));
    }

    [Fact]
    public void AuthorizationIsNormalizedAndOffMeansNothing()
    {
        var a = new ScheduleAuthorization
        {
            Enabled = true,
            Workspace = true,
            Sites = new() { "https://mail.example.com/x", "MAIL.example.com", "*.bad", "erp" },
        }.Normalized();
        Assert.Equal(new[] { "mail.example.com", "erp" }, a.Sites);
        var round = ScheduleAuthorization.Parse(a.Serialize());
        Assert.True(round.Enabled && round.Workspace);
        Assert.Equal(a.Sites, round.Sites);

        // 关着：存成空，其余项不留
        var off = new ScheduleAuthorization { Enabled = false, Workspace = true, Sites = new() { "a.com" } };
        Assert.Equal("", off.Serialize());
        Assert.Empty(off.Normalized().Sites);
        Assert.False(off.Normalized().Workspace);

        // 读不懂：当没授权
        Assert.False(ScheduleAuthorization.Parse("{not json").Enabled);
        Assert.False(ScheduleAuthorization.Parse(null).Enabled);

        var many = new ScheduleAuthorization { Enabled = true, Sites = Enumerable.Range(0, 30).Select(i => $"s{i}.com").ToList() }.Normalized();
        Assert.Equal(ScheduleAuthorization.MaxSites, many.Sites.Count);
    }

    [Fact]
    public async Task UnattendedRunsSkipWhatIsOutsideTheScopeImmediatelyAndReportIt()
    {
        var confirm = new UnattendedConfirmation();
        Assert.Equal("", confirm.Report());
        var call = new ToolCall("c1", "run_shell", "{}");
        Assert.Equal(ConfirmChoice.Reject, await confirm.ConfirmAsync(new ConfirmRequest { ConversationId = "x", Call = call, Summary = "del C:\\data\\a.txt", Decision = PolicyDecision.Confirm() }, default));
        Assert.Equal(ConfirmChoice.Reject, await confirm.ConfirmAsync(new ConfirmRequest { ConversationId = "x", Call = call, Summary = "打开网页 https://other.com", Decision = PolicyDecision.Confirm() }, default));
        var report = confirm.Report();
        Assert.Contains("2 个操作", report);
        Assert.Contains("del C:\\data\\a.txt", report);
    }

    [Fact]
    public void TheStoreKeepsTheAuthorizationAndOldTasksHaveNone()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flyknit-preauth-{Guid.NewGuid():N}.db");
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection Open()
            {
                var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
                c.Open();
                return c;
            }
            using (var c = Open())
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE scheduled_tasks (id TEXT PRIMARY KEY, name TEXT NOT NULL DEFAULT '', instructions TEXT NOT NULL DEFAULT '',
                        schedule TEXT NOT NULL DEFAULT '', enabled INTEGER NOT NULL DEFAULT 1, workspace TEXT NULL,
                        permission TEXT NOT NULL DEFAULT 'workspace', model_id INTEGER NULL, catch_up INTEGER NOT NULL DEFAULT 1,
                        next_run_at TEXT NULL, last_run_at TEXT NULL, last_status TEXT NOT NULL DEFAULT '', last_summary TEXT NOT NULL DEFAULT '',
                        last_conversation_id TEXT NULL, run_count INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL);
                    INSERT INTO scheduled_tasks (id, name, created_at) VALUES ('old', '老任务', '2026-01-01T00:00:00+08:00');
                    """;
                cmd.ExecuteNonQuery();
                ScheduledTaskStore.Migrate(c);
                ScheduledTaskStore.Migrate(c);
            }
            var store = new ScheduledTaskStore(Open);
            Assert.False(store.Get("old")!.Authorization.Enabled); // 老任务：没有预先授权，行为不变

            var task = new ScheduledTask
            {
                Name = "总结邮件",
                Instructions = "总结今天的邮件",
                Authorization = new ScheduleAuthorization { Enabled = true, Workspace = true, Sites = new() { "mail.example.com" } },
            };
            store.Save(task);
            var back = store.Get(task.Id)!.Authorization;
            Assert.True(back.Enabled && back.Workspace);
            Assert.Equal(new[] { "mail.example.com" }, back.Sites);

            task.Authorization = new ScheduleAuthorization();
            store.Save(task);
            Assert.False(store.Get(task.Id)!.Authorization.Enabled);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
