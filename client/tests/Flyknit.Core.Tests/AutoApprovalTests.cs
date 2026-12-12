using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Agent;
using Flyknit.Core.Browser;
using Flyknit.Core.Chat;
using Flyknit.Core.Credentials;
using Flyknit.Core.Desktop;
using Flyknit.Core.Gateway;
using Flyknit.Core.Scheduling;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 少弹确认：AI 审核员（自动审核）、代填密码后点登录、定时任务预先授权的桌面程序。
/// 重点测「放宽了什么」和「哪些底线没动」。
/// </summary>
public class AutoApprovalTests
{
    // ---------- 测试替身 ----------

    private sealed class ScriptedGateway : IChatGateway
    {
        private readonly Queue<ChatTurn> _turns;
        public List<ChatRequest> Requests { get; } = new();
        public ScriptedGateway(params ChatTurn[] turns) => _turns = new Queue<ChatTurn>(turns);

        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_turns.Count > 0 ? _turns.Dequeue() : new ChatTurn { Content = "完成" });
        }
    }

    private sealed class CountingConfirm : IConfirmationHandler
    {
        private readonly ConfirmChoice _choice;
        public int Calls { get; private set; }
        public ConfirmRequest? Last { get; private set; }
        public CountingConfirm(ConfirmChoice choice) => _choice = choice;

        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct)
        {
            Calls++;
            Last = request;
            return Task.FromResult(_choice);
        }
    }

    private sealed class FixedReviewer : IActionReviewer
    {
        private readonly ReviewVerdict _verdict;
        public List<ReviewRequest> Seen { get; } = new();
        public FixedReviewer(ReviewVerdict verdict) => _verdict = verdict;

        public Task<ReviewResult> ReviewAsync(ReviewRequest request, CancellationToken ct)
        {
            Seen.Add(request);
            return Task.FromResult(new ReviewResult(_verdict, "测试"));
        }
    }

    private sealed class Audit : IAuditSink
    {
        public List<AuditEntry> Entries { get; } = new();
        public void Record(AuditEntry entry) => Entries.Add(entry);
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

    /// <summary>判定结果由测试指定的工具：用来单独测 AgentLoop 里审核员这一段。</summary>
    private sealed class ProbeTool : ITool
    {
        private readonly PolicyDecision _decision;
        public int Executed { get; private set; }
        public ProbeTool(string name, PolicyDecision decision)
        {
            Name = name;
            _decision = decision;
        }

        public string Name { get; }
        public string Description => "测试";
        public JsonObject Parameters => ToolArgs.Schema();
        public PolicyDecision Assess(JsonElement args, ToolContext ctx) => _decision;
        public string Describe(JsonElement args) => "在 ERP 里点「查询」";

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
        {
            Executed++;
            return Task.FromResult(ToolResult.Success("好了"));
        }
    }

    private static ToolContext Ctx(IActionReviewer? reviewer, string request = "登录 ERP 查今天的出库单") => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Workspace = Path.GetTempPath(),
        Permission = PermissionMode.Workspace,
        UserRequest = request,
        Reviewer = reviewer,
    };

    private static ChatTurn Call(string name) => new()
    {
        ToolCalls = new[] { new ToolCall("call_" + Guid.NewGuid().ToString("N")[..6], name, "{}") },
    };

    private static async Task<(ProbeTool Tool, CountingConfirm Confirm, Audit Audit)> RunProbe(PolicyDecision decision, IActionReviewer? reviewer,
        ConfirmChoice human = ConfirmChoice.AllowOnce, string name = "probe")
    {
        var tool = new ProbeTool(name, decision);
        var tools = new ToolRegistry().Add(tool);
        var confirm = new CountingConfirm(human);
        var audit = new Audit();
        await new AgentLoop(new ScriptedGateway(Call(name), new ChatTurn { Content = "完成" }), tools, confirm, audit)
            .RunAsync(new List<ChatMessage> { ChatMessage.User("登录 ERP 查今天的出库单") }, Scenes.Agent, Ctx(reviewer), new NullObserver(), true, CancellationToken.None);
        return (tool, confirm, audit);
    }

    // ---------- AI 审核员：AgentLoop ----------

    [Fact]
    public async Task ReviewerAllowRunsWithoutAskingAndIsAudited()
    {
        var reviewer = new FixedReviewer(ReviewVerdict.Allow);
        var (tool, confirm, audit) = await RunProbe(PolicyDecision.Confirm("可能会提交或修改数据"), reviewer);
        Assert.Equal(1, tool.Executed);
        Assert.Equal(0, confirm.Calls);
        var entry = Assert.Single(audit.Entries, e => e.ToolName == "probe");
        Assert.Equal("reviewed", entry.Decision);
        Assert.Contains("AI 审核员放行", entry.Summary);
        // 审核员看到的是员工原话和这一步，不是工具读到的内容
        Assert.Equal("登录 ERP 查今天的出库单", reviewer.Seen[0].UserRequest);
    }

    [Fact]
    public async Task ReviewerDenyDoesNotRunAndDoesNotAsk()
    {
        var (tool, confirm, audit) = await RunProbe(PolicyDecision.Confirm("可能会提交或修改数据"), new FixedReviewer(ReviewVerdict.Deny));
        Assert.Equal(0, tool.Executed);
        Assert.Equal(0, confirm.Calls);
        Assert.Equal("blocked", Assert.Single(audit.Entries, e => e.ToolName == "probe").Decision);
    }

    [Fact]
    public async Task ReviewerUnsureFallsBackToTheEmployee()
    {
        var (tool, confirm, _) = await RunProbe(PolicyDecision.Confirm("可能会提交或修改数据"), new FixedReviewer(ReviewVerdict.Ask));
        Assert.Equal(1, confirm.Calls);
        Assert.Equal(1, tool.Executed);
    }

    [Fact]
    public async Task UnsureReviewerExplainsItselfOnTheCard()
    {
        // 员工打开了自动审核却还在弹窗：卡片上要看得出审核员看过、为什么没放行
        var (_, confirm, _) = await RunProbe(PolicyDecision.Confirm("可能会提交或修改数据"), new FixedReviewer(ReviewVerdict.Ask));
        Assert.Equal("可能会提交或修改数据；" + ActionReview.UnsurePrefix + "测试", confirm.Last!.Decision.Reason);
    }

    private sealed class BrokenReviewer : IActionReviewer
    {
        public Task<ReviewResult> ReviewAsync(ReviewRequest request, CancellationToken ct) => throw new HttpRequestException("网关 502");
    }

    [Fact]
    public async Task ReviewerErrorStillAsksAndSaysSo()
    {
        var (tool, confirm, _) = await RunProbe(PolicyDecision.Confirm("可能会提交或修改数据"), new BrokenReviewer());
        Assert.Equal(1, confirm.Calls);
        Assert.Equal(1, tool.Executed);
        Assert.Contains(ActionReview.UnsurePrefix + "审核员没有响应", confirm.Last!.Decision.Reason);
    }

    [Fact]
    public async Task DestructiveNeverGoesToTheReviewer()
    {
        var reviewer = new FixedReviewer(ReviewVerdict.Allow);
        var (_, confirm, _) = await RunProbe(PolicyDecision.Confirm("删除文件") with { Effect = CommandEffect.Destructive }, reviewer, ConfirmChoice.Reject);
        Assert.Empty(reviewer.Seen);
        Assert.Equal(1, confirm.Calls);
    }

    [Fact]
    public async Task AlwaysAskAndCredentialFillNeverGoToTheReviewer()
    {
        var reviewer = new FixedReviewer(ReviewVerdict.Allow);
        var (_, c1, _) = await RunProbe(PolicyDecision.Confirm("IT 要求确认") with { AlwaysAsk = true }, reviewer, ConfirmChoice.Reject);
        var (_, c2, _) = await RunProbe(PolicyDecision.Confirm("代填") with { SessionKey = "credential:abc" }, reviewer, ConfirmChoice.Reject);
        var (_, c3, _) = await RunProbe(PolicyDecision.Confirm("代填"), reviewer, ConfirmChoice.Reject, "desktop_fill_credential");
        Assert.Empty(reviewer.Seen);
        Assert.Equal(1, c1.Calls);
        Assert.Equal(1, c2.Calls);
        Assert.Equal(1, c3.Calls);
    }

    [Fact]
    public async Task WithoutAReviewerEverythingAsksAsBefore()
    {
        var (tool, confirm, _) = await RunProbe(PolicyDecision.Confirm("可能会提交或修改数据"), null);
        Assert.Equal(1, confirm.Calls);
        Assert.Equal(1, tool.Executed);
    }

    [Fact]
    public async Task AutoDecisionsDoNotCallTheReviewer()
    {
        var reviewer = new FixedReviewer(ReviewVerdict.Deny);
        var (tool, confirm, _) = await RunProbe(PolicyDecision.Auto(), reviewer);
        Assert.Empty(reviewer.Seen);
        Assert.Equal(0, confirm.Calls);
        Assert.Equal(1, tool.Executed);
    }

    // ---------- AI 审核员：规则 ----------

    [Fact]
    public void EligibilityKeepsTheFloor()
    {
        Assert.True(ActionReview.Eligible("desktop_click", PolicyDecision.Confirm("x")));
        Assert.False(ActionReview.Eligible("desktop_click", PolicyDecision.Auto()));
        Assert.False(ActionReview.Eligible("desktop_click", PolicyDecision.Blocked("x")));
        Assert.False(ActionReview.Eligible("run_shell", PolicyDecision.Confirm("x") with { Effect = CommandEffect.Destructive }));
        Assert.False(ActionReview.Eligible("run_shell", PolicyDecision.Confirm("x") with { AlwaysAsk = true }));
        Assert.False(ActionReview.Eligible("browser_fill_credential", PolicyDecision.Confirm("x")));
        Assert.False(ActionReview.Eligible("create_pull_request", PolicyDecision.Confirm("x")));
    }

    [Theory]
    [InlineData("{\"verdict\":\"allow\",\"reason\":\"员工要查单\"}", ReviewVerdict.Allow)]
    [InlineData("好的 {\"verdict\":\"DENY\",\"reason\":\"无关\"}", ReviewVerdict.Deny)]
    [InlineData("{\"verdict\":\"ask\"}", ReviewVerdict.Ask)]
    [InlineData("{\"verdict\":\"yes\"}", ReviewVerdict.Ask)]
    [InlineData("我觉得可以", ReviewVerdict.Ask)]
    [InlineData("", ReviewVerdict.Ask)]
    [InlineData("{broken", ReviewVerdict.Ask)]
    public void ParsingIsFailClosed(string content, ReviewVerdict expected) =>
        Assert.Equal(expected, ActionReview.Parse(content).Verdict);

    [Fact]
    public void BudgetStopsAfterRepeatedDenials()
    {
        var b = new ReviewBudget();
        for (var i = 0; i < ActionReview.MaxConsecutiveDenials; i++)
        {
            Assert.True(b.CanReview);
            b.Record(ReviewVerdict.Deny);
        }
        Assert.False(b.CanReview);

        var c = new ReviewBudget();
        c.Record(ReviewVerdict.Deny);
        c.Record(ReviewVerdict.Allow);
        c.Record(ReviewVerdict.Deny);
        c.Record(ReviewVerdict.Deny);
        Assert.True(c.CanReview); // 中间放行过一次：连续计数清零
    }

    [Fact]
    public void RequestUsesTheGuardSceneWithoutToolsAndRedactsSecrets()
    {
        var req = ActionReview.Request(new ReviewRequest
        {
            UserRequest = "发邮件",
            ToolName = "run_shell",
            Summary = "curl",
            ArgumentsJson = "{\"command\":\"curl -H 'Authorization: Bearer sk-abcdefghijklmnopqrstuvwxyz0123456789'\"}",
        });
        Assert.Equal(Scenes.Guard, req.Scene);
        Assert.Equal(Purposes.Guard, req.Purpose);
        Assert.Null(req.Tools);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz0123456789", req.Messages[1].Content);
    }

    [Fact]
    public async Task GatewayReviewerTreatsErrorsAsUnsure()
    {
        var r = await new GatewayActionReviewer(new ThrowingGateway()).ReviewAsync(new ReviewRequest(), CancellationToken.None);
        Assert.Equal(ReviewVerdict.Ask, r.Verdict);
    }

    private sealed class ThrowingGateway : IChatGateway
    {
        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct) =>
            throw new GatewayException("403 auto_review_disabled");
    }

    // ---------- 代填密码后点登录 ----------

    private static readonly DesktopWindow Erp = new(100, "ERP 登录", "erp", 1);
    private static readonly string[] Allowed = { "erp" };

    private static DesktopSnapshot LoginSnap(DesktopWindow? window = null, bool withPassword = true) => new(window ?? Erp, new[]
    {
        new DesktopElement { Index = 1, Role = "edit", Name = "用户名" },
        new DesktopElement { Index = 2, Role = "edit", Name = "密码", IsPassword = withPassword },
        new DesktopElement { Index = 3, Role = "button", Name = "确定" },
        new DesktopElement { Index = 4, Role = "button", Name = "登录" },
        new DesktopElement { Index = 5, Role = "button", Name = "删除账号" },
    });

    [Fact]
    public void DesktopLoginRightAfterFillingThePasswordDoesNotAsk()
    {
        var snap = LoginSnap();
        var mark = LoginSubmit.Desktop(Erp, "ERP");
        // 「确定」平时算会提交的按钮；「登录」在「每一步都确认」下平时也要问
        Assert.Equal(RiskLevel.Auto, DesktopRisk.Click(snap, snap.Element(3), Allowed, PermissionMode.Workspace, true, mark).Level);
        Assert.Equal(RiskLevel.Auto, DesktopRisk.Click(snap, snap.Element(4), Allowed, PermissionMode.Workspace, true, mark).Level);
        Assert.Equal(RiskLevel.Auto, DesktopRisk.Key(snap, DesktopKeys.Parse("Enter", out _), "", Allowed, PermissionMode.Workspace, true, mark).Level);
        // 没代填过：照旧问
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Click(snap, snap.Element(3), Allowed, PermissionMode.Workspace, true).Level);
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Key(snap, DesktopKeys.Parse("Enter", out _), "", Allowed, PermissionMode.Workspace, true).Level);
    }

    [Fact]
    public void LoginShortcutOnlyCoversTheSameLoginScreenForAFewMinutes()
    {
        var snap = LoginSnap();
        var mark = LoginSubmit.Desktop(Erp, "ERP");
        // 删除类按钮：高危，照问
        var del = DesktopRisk.Click(snap, snap.Element(5), Allowed, PermissionMode.Workspace, true, mark);
        Assert.Equal(RiskLevel.Confirm, del.Level);
        Assert.Equal(CommandEffect.Destructive, del.Effect);
        // 别的窗口
        var other = LoginSnap(new DesktopWindow(200, "ERP", "erp", 1));
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Click(other, other.Element(3), Allowed, PermissionMode.Workspace, true, mark).Level);
        // 已经登进去了（界面里没有密码框）：点「确定」照问
        var inside = LoginSnap(withPassword: false);
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Click(inside, inside.Element(3), Allowed, PermissionMode.Workspace, true, mark).Level);
        // 过了几分钟
        var stale = LoginSubmit.Desktop(Erp, "ERP", DateTimeOffset.Now - LoginSubmit.Window - TimeSpan.FromSeconds(5));
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Click(snap, snap.Element(3), Allowed, PermissionMode.Workspace, true, stale).Level);
        // 只读权限照样不能点
        Assert.Equal(RiskLevel.Blocked, DesktopRisk.Click(snap, snap.Element(3), Allowed, PermissionMode.ReadOnly, true, mark).Level);
    }

    [Fact]
    public void BrowserLoginSubmitAfterFillingThePasswordDoesNotAsk()
    {
        var page = new BrowserPage
        {
            Url = "https://erp.example.com/login",
            Elements = new()
            {
                new() { Index = 1, Tag = "input", Type = "password", Label = "密码" },
                new() { Index = 2, Tag = "button", Type = "submit", Label = "提交" },
                new() { Index = 3, Tag = "button", Type = "submit", Label = "删除" },
            },
        };
        var mark = LoginSubmit.Browser("erp.example.com", "ERP");
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Click(page.Element(2), PermissionMode.Workspace, "erp.example.com", null, page, mark).Level);
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Click(page.Element(2), PermissionMode.Workspace, "erp.example.com").Level);
        // 别的网站（仿冒页）不算
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Click(page.Element(2), PermissionMode.Workspace, "erp.example.com.evil.net", null, page, mark).Level);
        // 删除：高危
        var del = BrowserRisk.Click(page.Element(3), PermissionMode.Workspace, "erp.example.com", null, page, mark);
        Assert.Equal(CommandEffect.Destructive, del.Effect);
        Assert.Equal(RiskLevel.Confirm, del.Level);
    }

    [Fact]
    public void BrowserTypeAndEnterOnTheLoginPageDoesNotAsk()
    {
        var page = new BrowserPage
        {
            Url = "https://erp.example.com/login",
            Elements = new()
            {
                new() { Index = 1, Tag = "input", Name = "captcha_hint", Label = "工号" },
                new() { Index = 2, Tag = "input", Type = "password", Label = "密码" },
            },
        };
        var mark = LoginSubmit.Browser("erp.example.com", "ERP");
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Type(page.Element(1), true, PermissionMode.Workspace, "erp.example.com", null, page, mark).Level);
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Type(page.Element(1), true, PermissionMode.Workspace, "erp.example.com").Level);
    }

    // ---------- 定时任务预先授权的桌面程序 ----------

    private static DesktopSnapshot ErpMain() => new(new DesktopWindow(300, "ERP 主界面", "ERP", 1), new[]
    {
        new DesktopElement { Index = 1, Role = "edit", Name = "物料编码" },
        new DesktopElement { Index = 2, Role = "button", Name = "保存" },
        new DesktopElement { Index = 3, Role = "button", Name = "作废" },
        new DesktopElement { Index = 4, Role = "button", Name = "查询" },
        new DesktopElement { Index = 5, Role = "edit", Name = "身份证号" },
    });

    private static readonly IReadOnlySet<string> TrustedErp = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "erp" };

    [Fact]
    public void PreAuthorizedAppsSkipEveryStepConfirmAndSubmitButtons()
    {
        var snap = ErpMain();
        Assert.Equal(RiskLevel.Auto, DesktopRisk.Click(snap, snap.Element(2), Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        Assert.Equal(RiskLevel.Auto, DesktopRisk.Click(snap, snap.Element(4), Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        Assert.Equal(RiskLevel.Auto, DesktopRisk.Type(snap, snap.Element(1), "A001", true, Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        Assert.Equal(RiskLevel.Auto, DesktopRisk.Key(snap, DesktopKeys.Parse("Ctrl+S", out _), "", Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        // 没预先授权：照旧问
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Click(snap, snap.Element(4), Allowed, PermissionMode.Workspace, true).Level);
    }

    [Fact]
    public void PreAuthorizedAppsStillAskForDangerousActions()
    {
        var snap = ErpMain();
        var voidIt = DesktopRisk.Click(snap, snap.Element(3), Allowed, PermissionMode.Workspace, true, null, TrustedErp);
        Assert.Equal(RiskLevel.Confirm, voidIt.Level);
        Assert.Equal(CommandEffect.Destructive, voidIt.Effect);
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Key(snap, DesktopKeys.Parse("Delete", out _), "", Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        // Mac：⌘Q 退出程序、⌘Delete 删除所选（按键里的 Ctrl 在 Mac 上按 ⌘ 发），预先授权也照样问
        var quit = DesktopKeys.Parse("Ctrl+Q", out _);
        if (quit is not null)
        {
            Assert.Equal(RiskLevel.Confirm, DesktopRisk.Key(snap, quit, "", Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        }
        var cmdDelete = DesktopKeys.Parse("Ctrl+Backspace", out _);
        if (cmdDelete is not null)
        {
            Assert.Equal(RiskLevel.Confirm, DesktopRisk.Key(snap, cmdDelete, "", Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        }
        Assert.Equal(RiskLevel.Confirm, DesktopRisk.Type(snap, snap.Element(5), "1101", false, Allowed, PermissionMode.Workspace, true, null, TrustedErp).Level);
        // 不在 IT 名单里的程序：预先授权也打不开
        Assert.Equal(RiskLevel.Blocked, DesktopRisk.Click(snap, snap.Element(4), new[] { "kingdee" }, PermissionMode.Workspace, true, null, TrustedErp).Level);
    }

    [Fact]
    public void ScheduleAuthorizationNormalizesApps()
    {
        var a = new ScheduleAuthorization
        {
            Enabled = true,
            Apps = new() { "C:\\ERP\\Erp.exe", "erp", "kingdee.exe", "cmd.exe", "explorer", "*", "Microsoft Excel", "bad\tname", "" },
        }.Normalized();
        Assert.Equal(new[] { "erp", "kingdee", "microsoft excel" }, a.Apps);
        Assert.Contains("ERP", a.AppSet);

        // 旧数据没有 apps 字段：照常读
        var old = ScheduleAuthorization.Parse("{\"enabled\":true,\"workspace\":true,\"sites\":[\"mail.example.com\"]}");
        Assert.True(old.Enabled);
        Assert.Empty(old.Apps);
        // 存了再读回来
        var back = ScheduleAuthorization.Parse(a.Serialize());
        Assert.Equal(a.Apps, back.Apps);
        // 关着时清空
        Assert.Empty(new ScheduleAuthorization { Enabled = false, Apps = new() { "erp" } }.Normalized().Apps);
    }

    [Fact]
    public void ChildContextsKeepTheReviewerAndTrustedApps()
    {
        var parent = new ToolContext
        {
            Policy = CommandPolicy.Default(),
            ConversationId = "c1",
            Reviewer = new FixedReviewer(ReviewVerdict.Allow),
            TrustedApps = TrustedErp,
            Unattended = true,
        };
        var child = parent.ForChild("r2", PermissionMode.Workspace);
        Assert.Same(parent.Reviewer, child.Reviewer);
        Assert.Same(parent.TrustedApps, child.TrustedApps);
        Assert.True(child.Unattended);
    }
    [Fact]
    public async Task AutoReviewSwitchNeedsIt()
    {
        var itOn = false;
        var mine = false;
        var feature = new AutoReviewFeature(() => itOn, () => mine, v => mine = v);
        var on = new Flyknit.Core.Hosting.BridgeArgs(JsonDocument.Parse("{\"on\":true}").RootElement);
        await feature.HandleAsync("review.set", on, CancellationToken.None);
        Assert.False(mine); // IT 没打开：员工打不开
        Assert.False(feature.Active);

        itOn = true;
        await feature.HandleAsync("review.set", on, CancellationToken.None);
        Assert.True(mine);
        Assert.True(feature.Active);

        itOn = false; // IT 后来关掉：员工的选择留着，但不生效
        Assert.True(mine);
        Assert.False(feature.Active);
    }
}
