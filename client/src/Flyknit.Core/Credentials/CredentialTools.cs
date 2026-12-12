using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Browser;
using Flyknit.Core.Desktop;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Credentials;

/// <summary>
/// 密码保管箱的风险判定（docs/password-vault.md）。AI 只说「用哪一条、填到哪个框」，密码本身不经过模型：
/// - 只能填到保存时登记的网站（主机名完全相同）/ 程序里，防止被钓鱼页面骗走；
/// - 填密码时目标必须是密码框，填用户名时目标不能是密码框；
/// - 员工保存时勾了「以后直接用，不再问」才自动填，否则每次先问（本任务内可不再问，按这一条记）；
/// - 读到疑似注入的内容后，由 AgentLoop 统一改成每次都问。
/// </summary>
public static class CredentialRisk
{
    public const string VaultOff = "IT 没有打开密码保管箱，AI 不能代填密码";

    public static string SessionKey(CredentialEntry entry) => "credential:" + entry.Id;

    public static bool WantsPassword(JsonElement args) => !string.Equals(args.Str("field", "password").Trim(), "username", StringComparison.OrdinalIgnoreCase);

    public static PolicyDecision Browser(CredentialEntry? entry, BrowserElement? el, string host, bool password, PermissionMode permission)
    {
        if (permission == PermissionMode.ReadOnly)
        {
            return PolicyDecision.Blocked("当前是「仅可查看」权限，不能在网页上填写内容");
        }
        if (entry is null || el is null)
        {
            return PolicyDecision.Auto(); // 执行时说清楚找不到哪一条 / 哪个框
        }
        if (!entry.AllowsHost(host))
        {
            return PolicyDecision.Blocked($"「{entry.Name}」只能填到保存时登记的网站（{string.Join("、", entry.Sites)}），当前网站 {(host.Length > 0 ? host : "未知")} 不在里面。可能是仿冒的登录页，不能代填");
        }
        var isPassword = el.Type == "password";
        if (password && !isPassword)
        {
            return PolicyDecision.Blocked("这个输入框不是密码框，密码只能填到密码框里");
        }
        if (!password && isPassword)
        {
            return PolicyDecision.Blocked("这是密码框，用户名不能填到这里");
        }
        return Decide(entry);
    }

    public static PolicyDecision Desktop(CredentialEntry? entry, DesktopSnapshot? snap, DesktopElement? el, bool password,
        IReadOnlyCollection<string> allowedApps, PermissionMode permission)
    {
        if (permission == PermissionMode.ReadOnly)
        {
            return PolicyDecision.Blocked("当前是「仅可查看」权限，不能在程序里填写内容");
        }
        if (snap is null)
        {
            return PolicyDecision.Blocked("还没有读过窗口：先用 desktop_read 读取，再代填");
        }
        if (!DesktopRisk.AppAllowed(snap.Window.Process, allowedApps, out var reason))
        {
            return PolicyDecision.Blocked(reason);
        }
        if (entry is null || el is null)
        {
            return PolicyDecision.Auto();
        }
        if (!entry.AllowsApp(snap.Window.Process))
        {
            return PolicyDecision.Blocked($"「{entry.Name}」只能填到保存时登记的程序（{string.Join("、", entry.Apps.Select(a => a + ".exe"))}），当前窗口是 {snap.Window.Process}.exe，不能代填");
        }
        if (password && !el.IsPassword)
        {
            return PolicyDecision.Blocked("这个控件不是密码框，密码只能填到密码框里");
        }
        if (!password && el.IsPassword)
        {
            return PolicyDecision.Blocked("这是密码框，用户名不能填到这里");
        }
        return Decide(entry);
    }

    private static PolicyDecision Decide(CredentialEntry entry) => entry.AutoUse
        ? PolicyDecision.Auto($"员工允许直接使用「{entry.Name}」")
        : PolicyDecision.Confirm($"用密码保管箱里的「{entry.Name}」代填登录信息") with { SessionKey = SessionKey(entry) };

    /// <summary>找不到这一条时，列出能用的名字（只列名字和网站 / 程序，不给用户名和密码）。</summary>
    public static string NotFound(CredentialVault vault, string name, Func<CredentialEntry, bool> fits)
    {
        var ok = vault.List().Where(fits).Select(e => $"「{e.Name}」").ToList();
        return ok.Count == 0
            ? $"密码保管箱里没有「{name}」，也没有能用在这里的账号。请员工在「我的 → 密码保管箱」里添加，或自己输入"
            : $"密码保管箱里没有「{name}」。能用在这里的有：{string.Join("、", ok)}";
    }
}

/// <summary>browser_fill_credential：把保管箱里的用户名 / 密码填进当前网页的输入框。</summary>
public sealed class BrowserFillCredentialTool : ITool
{
    private readonly CredentialVault _vault;

    public BrowserFillCredentialTool(CredentialVault vault) => _vault = vault;

    public string Name => "browser_fill_credential";
    public string Description => "用员工存在密码保管箱里的账号登录网页：把用户名或密码填进编号为 index 的输入框（密码不经过你，你也看不到）。credential 填保管箱里那一条的名字，field 填 username 或 password。只能用在保存时登记的网站上；验证码、短信码不能代填。";
    public JsonObject Parameters => ToolArgs.Schema(
        ("index", "integer", "输入框编号", true),
        ("credential", "string", "保管箱里那一条的名字", true),
        ("field", "string", "username（用户名）或 password（密码），默认 password", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx)
    {
        var page = ctx.Browser?.LastPage;
        return CredentialRisk.Browser(_vault.Find(args.Str("credential")), page?.Element(args.Int("index", -1)),
            BrowserRisk.HostOf(page?.Url), CredentialRisk.WantsPassword(args), ctx.EffectivePermission);
    }

    public string Describe(JsonElement args) =>
        $"用保管箱里的「{args.Str("credential")}」在网页元素 [{args.Int("index", -1)}] 填{(CredentialRisk.WantsPassword(args) ? "密码" : "用户名")}";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.Browser is not { } driver)
        {
            return ToolResult.Fail("浏览器没有开启，先用 browser_open 打开登录页");
        }
        var name = args.Str("credential").Trim();
        var page = driver.LastPage;
        var host = BrowserRisk.HostOf(page?.Url);
        var entry = _vault.Find(name);
        if (entry is null)
        {
            return ToolResult.Fail(CredentialRisk.NotFound(_vault, name, e => e.AllowsHost(host)));
        }
        var index = args.Int("index", -1);
        var password = CredentialRisk.WantsPassword(args);
        // 确认框弹着的时候页面可能变了：执行前按最新页面再判一次（驱动在页面里还会核对网站和框的类型）
        var again = CredentialRisk.Browser(entry, page?.Element(index), host, password, ctx.EffectivePermission);
        if (again.Level == RiskLevel.Blocked)
        {
            return ToolResult.Fail(again.Reason);
        }
        if (page?.Element(index) is null)
        {
            return ToolResult.Fail("页面上找不到这个编号的输入框，请先用 browser_read 重新读页面");
        }
        var value = password ? _vault.SecretFor(entry) : entry.Username;
        if (string.IsNullOrEmpty(value))
        {
            return ToolResult.Fail(password ? $"「{entry.Name}」的密码读不出来（可能换了电脑或 Windows 账号），请员工在密码保管箱里重新保存" : $"「{entry.Name}」没有存用户名");
        }
        try
        {
            await driver.PointAsync(index, "type", page!.Element(index)!.Label, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
        var (result, after) = await driver.FillSecretAsync(index, value, password, entry.Sites, ct);
        value = "";
        var what = password ? "密码" : "用户名";
        if (result == "OK" && password)
        {
            ctx.RecentLogin = LoginSubmit.Browser(host, entry.Name);
        }
        return result switch
        {
            "OK" => ToolResult.Success(BrowserToolBase.Render(after ?? driver.LastPage ?? new BrowserPage(),
                $"已用保管箱里的「{entry.Name}」代填{what}（内容不显示）。")),
            "HOST" => ToolResult.Fail("页面已经跳到别的网站，没有代填。请重新读页面确认是不是正确的登录页"),
            "KIND" => ToolResult.Fail(password ? "这个输入框不是密码框，没有代填" : "这是密码框，没有填用户名"),
            "NOTFOUND" => ToolResult.Fail("页面上找不到这个编号的输入框（页面可能变了），请先用 browser_read 重新读页面"),
            _ => ToolResult.Fail("这个浏览器不支持代填，请员工自己输入"),
        };
    }
}

/// <summary>desktop_fill_credential：把保管箱里的用户名 / 密码填进当前程序窗口的输入框。</summary>
public sealed class DesktopFillCredentialTool : ITool
{
    private readonly CredentialVault _vault;
    private readonly IDesktopDriver _driver;
    private readonly Func<DesktopOptions> _options;

    public DesktopFillCredentialTool(CredentialVault vault, IDesktopDriver driver, Func<DesktopOptions> options)
    {
        _vault = vault;
        _driver = driver;
        _options = options;
    }

    public string Name => "desktop_fill_credential";
    public string Description => "用员工存在密码保管箱里的账号登录 Windows 程序：把用户名或密码填进当前窗口编号为 index 的输入框（密码不经过你）。credential 填保管箱里那一条的名字，field 填 username 或 password。只能用在保存时登记的程序上。";
    public JsonObject Parameters => ToolArgs.Schema(
        ("index", "integer", "输入框编号（desktop_read 结果里的数字）", true),
        ("credential", "string", "保管箱里那一条的名字", true),
        ("field", "string", "username（用户名）或 password（密码），默认 password", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx)
    {
        var snap = _driver.Last;
        return CredentialRisk.Desktop(_vault.Find(args.Str("credential")), snap, snap?.Element(args.Int("index", -1)),
            CredentialRisk.WantsPassword(args), _options().AllowedApps, ctx.EffectivePermission);
    }

    public string Describe(JsonElement args) =>
        $"用保管箱里的「{args.Str("credential")}」在控件 [{args.Int("index", -1)}] 填{(CredentialRisk.WantsPassword(args) ? "密码" : "用户名")}";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var name = args.Str("credential").Trim();
        var snap = _driver.Last;
        var entry = _vault.Find(name);
        if (entry is null)
        {
            return ToolResult.Fail(CredentialRisk.NotFound(_vault, name, e => snap is not null && e.AllowsApp(snap.Window.Process)));
        }
        var index = args.Int("index", -1);
        var password = CredentialRisk.WantsPassword(args);
        var again = CredentialRisk.Desktop(entry, snap, snap?.Element(index), password, _options().AllowedApps, ctx.EffectivePermission);
        if (again.Level == RiskLevel.Blocked)
        {
            return ToolResult.Fail(again.Reason);
        }
        if (snap?.Element(index) is null)
        {
            return ToolResult.Fail("窗口里找不到这个编号的控件，请先用 desktop_read 重新读取");
        }
        var value = password ? _vault.SecretFor(entry) : entry.Username;
        if (string.IsNullOrEmpty(value))
        {
            return ToolResult.Fail(password ? $"「{entry.Name}」的密码读不出来（可能换了电脑或 Windows 账号），请员工在密码保管箱里重新保存" : $"「{entry.Name}」没有存用户名");
        }
        var r = await _driver.FillSecretAsync(index, value, password, entry.Apps, ct).ConfigureAwait(false);
        value = "";
        if (!r.Ok)
        {
            return ToolResult.Fail(r.Error);
        }
        if (password)
        {
            // 紧接着点「登录」、按回车不再单独问（只认这个窗口、几分钟内、界面里还有密码框），见 LoginSubmit
            ctx.RecentLogin = LoginSubmit.Desktop(snap!.Window, entry.Name);
        }
        var done = $"已用保管箱里的「{entry.Name}」代填{(password ? "密码" : "用户名")}（内容不显示）。";
        return r.Snapshot is null ? ToolResult.Success(done) : ToolResult.Success(DesktopToolBase.Render(r.Snapshot, done));
    }
}

/// <summary>
/// 密码保管箱功能模块：IT 打开「密码保管箱」、办事对话、员工存过账号时出场，加上代填工具和账号名单（只有名字和网站 / 程序）。
/// 浏览器代填工具总是给（浏览器是在运行中按需打开的）；桌面代填要有桌面驱动（电脑操作开着）。
/// </summary>
public sealed class CredentialRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "password_vault";

    private readonly Func<bool> _enabled;
    private readonly Func<CredentialVault?> _vault;
    private readonly Func<Conversation, IDesktopDriver?> _desktopFor;
    private readonly Func<DesktopOptions> _desktopOptions;

    public CredentialRunExtension(Func<bool> enabled, Func<CredentialVault?> vault, Func<Conversation, IDesktopDriver?> desktopFor, Func<DesktopOptions> desktopOptions)
    {
        _enabled = enabled;
        _vault = vault;
        _desktopFor = desktopFor;
        _desktopOptions = desktopOptions;
    }

    public string Id => ExtensionId;
    public IReadOnlyCollection<string> Excludes { get; } = Array.Empty<string>();

    public static string Guide(IReadOnlyList<CredentialEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 密码保管箱");
        sb.AppendLine("员工把下面这些账号存在了这台电脑的密码保管箱里（加密保存，你看不到用户名和密码）。遇到这些网站 / 程序的登录框时：");
        sb.AppendLine("- 网页用 browser_fill_credential，程序用 desktop_fill_credential：分别填 field=username 和 field=password，再点登录按钮；");
        sb.AppendLine("- 只能用在每一条后面列的网站 / 程序上；网址不一样（哪怕很像）就不要填，告诉员工可能是仿冒页面；");
        sb.AppendLine("- 验证码、短信码、动态口令不在保管箱里，停下来请员工自己输入；不要用 browser_type 填密码；");
        sb.AppendLine("- 不要问员工要密码，也不要在回复里提到密码内容。");
        sb.AppendLine("账号：");
        foreach (var e in entries)
        {
            sb.AppendLine("- " + e.Describe());
        }
        return sb.ToString().TrimEnd();
    }

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        var conv = scope.Conversation;
        if (!_enabled() || conv.Mode != ConversationMode.Agent || _vault() is not { } vault)
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        var entries = vault.List();
        if (entries.Count == 0)
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        var tools = new List<ITool> { new BrowserFillCredentialTool(vault) };
        if (entries.Any(e => e.Apps.Count > 0) && _desktopFor(conv) is { } desktop)
        {
            tools.Add(new DesktopFillCredentialTool(vault, desktop, _desktopOptions));
        }
        return ValueTask.FromResult<RunContribution?>(new RunContribution { SystemPrompt = Guide(entries), Tools = tools });
    }
}
