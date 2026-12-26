using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Flyknit.Core.Chat;
using Flyknit.Core.Security;

namespace Flyknit.Core.Gateway;

public sealed record DeviceRegistration(
    [property: JsonPropertyName("device_id")] int DeviceId,
    [property: JsonPropertyName("token")] string Token);

public sealed class SceneInfo
{
    [JsonPropertyName("scene")] public string Scene { get; set; } = "";
    [JsonPropertyName("available")] public bool Available { get; set; }
    [JsonPropertyName("model_name")] public string ModelName { get; set; } = "";
    [JsonPropertyName("supports_tools")] public bool SupportsTools { get; set; }
    [JsonPropertyName("supports_vision")] public bool SupportsVision { get; set; }
    [JsonPropertyName("context_length")] public int ContextLength { get; set; }
}

public sealed class ClientConfig
{
    [JsonPropertyName("server_version")] public string ServerVersion { get; set; } = "";
    [JsonPropertyName("scenes")] public List<SceneInfo> Scenes { get; set; } = new();
    [JsonPropertyName("policy")] public PolicyConfig? Policy { get; set; }

    /// <summary>安全中心每一项的值和锁状态。锁住的由 IT 统一配置，本机改不了。</summary>
    [JsonPropertyName("security")]
    public Dictionary<string, Flyknit.Core.Security.SecurityItem> Security { get; set; } = new();

    [JsonPropertyName("revision")] public int Revision { get; set; }
    [JsonPropertyName("owner")] public string Owner { get; set; } = "";
    [JsonPropertyName("department")] public string Department { get; set; } = "";
    /// <summary>后台已开启联网搜索且密钥就绪。</summary>
    [JsonPropertyName("web_search_enabled")] public bool WebSearchEnabled { get; set; }
    /// <summary>IT 写的工具规则（只带启用的）。旧版服务端没有这一项。</summary>
    [JsonPropertyName("tool_rules")] public List<Flyknit.Core.Security.ToolRule> ToolRules { get; set; } = new();
    /// <summary>IT 配的钩子的匹配条件（docs/hooks.md）。旧版服务端、总开关关着时为空。</summary>
    [JsonPropertyName("hooks")] public List<Flyknit.Core.Security.HookSpec> Hooks { get; set; } = new();
    /// <summary>运行环境包（docs/runtime-pack.md）。旧版服务端没有这一项（null = 不动本机已装的）。</summary>
    [JsonPropertyName("runtimes")] public Flyknit.Core.Runtimes.RuntimeManifest? Runtimes { get; set; }
}

public sealed class ClientModel
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("provider")] public string Provider { get; set; } = "";
    [JsonPropertyName("supports_tools")] public bool SupportsTools { get; set; }
    [JsonPropertyName("supports_vision")] public bool SupportsVision { get; set; }
}

/// <summary>本机的 token 用量与配额。</summary>
public sealed class UsageStats
{
    [JsonPropertyName("day")] public string Day { get; set; } = "";
    [JsonPropertyName("today_tokens")] public int TodayTokens { get; set; }
    [JsonPropertyName("daily_limit")] public int DailyLimit { get; set; }
    [JsonPropertyName("remaining")] public int Remaining { get; set; }
    [JsonPropertyName("exceeded")] public bool Exceeded { get; set; }
    /// <summary>今天的额度什么时候清零。老服务端没有这个字段时为 null。</summary>
    [JsonPropertyName("resets_at")] public DateTimeOffset? ResetsAt { get; set; }
    [JsonPropertyName("by_scene")] public List<SceneUsage> ByScene { get; set; } = new();
    [JsonPropertyName("by_day")] public List<DayUsage> ByDay { get; set; } = new();
    [JsonPropertyName("contact_name")] public string ContactName { get; set; } = "";
    [JsonPropertyName("contact_email")] public string ContactEmail { get; set; } = "";
    [JsonPropertyName("contact_phone")] public string ContactPhone { get; set; } = "";
}

public sealed class TranscriptResult
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "";
    [JsonPropertyName("duration_seconds")] public int DurationSeconds { get; set; }
    [JsonPropertyName("transport")] public string Transport { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
}

public sealed class SceneUsage
{
    [JsonPropertyName("scene")] public string Scene { get; set; } = "";
    [JsonPropertyName("prompt")] public int Prompt { get; set; }
    [JsonPropertyName("completion")] public int Completion { get; set; }
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("requests")] public int Requests { get; set; }
}

public sealed class DayUsage
{
    [JsonPropertyName("day")] public string Day { get; set; } = "";
    [JsonPropertyName("tokens")] public int Tokens { get; set; }
}

/// <summary>服务端有没有更新。Available=false 时其余字段不用看。</summary>
public sealed class ClientUpdate
{
    [JsonPropertyName("available")] public bool Available { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; } = "";

    /// <summary>更新日志，员工点「更新日志」看到的就是这段。</summary>
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }

    /// <summary>下完自己算一遍。对不上就不装。</summary>
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";

    /// <summary>这个包是哪个系统的（windows / macos-arm64 / macos-x64）。老服务端不回，空着。</summary>
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
}

/// <summary>公司技能库里的一个技能。</summary>
/// <summary>技能套件：IT 把几个技能打成一包（只含这台电脑能装的）。</summary>
public sealed class ServerSkillSuite
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("theme")] public string Theme { get; set; } = "indigo";
    [JsonPropertyName("icon")] public string Icon { get; set; } = "package";
    [JsonPropertyName("skills")] public List<string> Skills { get; set; } = new();
}

public sealed class ServerSkill
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("origin")] public string Origin { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }

    /// <summary>管理员要求所有电脑都安装。</summary>
    [JsonPropertyName("required")] public bool Required { get; set; }

    /// <summary>由哪个插件带来的（空 = 管理员直接导入）。</summary>
    [JsonPropertyName("plugin")] public string Plugin { get; set; } = "";

    /// <summary>分类（技能广场分组；空 = 员工端按名字和说明自动归类）。旧服务端没有这一项。</summary>
    [JsonPropertyName("category")] public string Category { get; set; } = "";

    [JsonPropertyName("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AuditEntry
{
    [JsonPropertyName("conversation_id")] public string ConversationId { get; set; } = "";
    [JsonPropertyName("tool_name")] public string ToolName { get; set; } = "";
    [JsonPropertyName("arguments")] public string Arguments { get; set; } = "";
    /// <summary>发生在哪种模式：agent / chat / translate。</summary>
    [JsonPropertyName("scene")] public string Scene { get; set; } = "";

    [JsonPropertyName("risk")] public string Risk { get; set; } = "auto";
    [JsonPropertyName("decision")] public string Decision { get; set; } = "auto";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("occurred_at")] public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.Now;

    /// <summary>专家执行时所属的子任务；主助手自己的操作为空。</summary>
    [JsonPropertyName("subtask_id")] public string? SubtaskId { get; set; }

    /// <summary>main（主助手）或 expert:&lt;专家 ID&gt;。</summary>
    [JsonPropertyName("actor")] public string Actor { get; set; } = "main";

    /// <summary>远程 / 定时 / 事件任务依据的授权记录；员工自己发起的为空。</summary>
    [JsonPropertyName("grant_id")] public string GrantId { get; set; } = "";

    /// <summary>所属任务（本机任务账本的 tasks.id）。老服务端不认这个字段，忽略即可。</summary>
    [JsonPropertyName("task_id")] public string TaskId { get; set; } = "";
}

/// <summary>后台下发给本机、要由 AI agent 执行的一条指令。</summary>
public sealed class ClientInstruction
{
    [JsonPropertyName("run_id")] public int RunId { get; set; }
    [JsonPropertyName("instruction_id")] public int InstructionId { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
}

internal sealed class ClientInstructionPoll
{
    [JsonPropertyName("instructions")] public List<ClientInstruction> Instructions { get; set; } = new();
    [JsonPropertyName("poll_after")] public int PollAfter { get; set; } = 60;
}

internal sealed class InstructionStartResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
}

/// <summary>通道（钉钉）里员工发来、要在这台电脑上执行的一条消息。</summary>
public sealed class ChannelTask
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("sender")] public string Sender { get; set; } = "";
    /// <summary>接着上次的对话；空表示新开一个。</summary>
    [JsonPropertyName("conversation_id")] public string ConversationId { get; set; } = "";

    /// <summary>事件触发（channel=event）：这次任务的权限上限（readonly / workspace / full）；别的通道为空。</summary>
    [JsonPropertyName("permission")] public string Permission { get; set; } = "";

    /// <summary>事件触发：只预演，不真的执行。</summary>
    [JsonPropertyName("rehearsal")] public bool Rehearsal { get; set; }

    /// <summary>回归评测（channel=eval）：用哪位专家回答；空 = 普通办事助手。</summary>
    [JsonPropertyName("expert_id")] public string ExpertId { get; set; } = "";
}

public sealed class ChannelPoll
{
    [JsonPropertyName("messages")] public List<ChannelTask> Messages { get; set; } = new();
    /// <summary>手机录的会转好了、等这台电脑领的场数（老服务端没有这个字段，按 0）</summary>
    [JsonPropertyName("meetings")] public int Meetings { get; set; }
}

public sealed class ChannelBindingInfo
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("external_name")] public string ExternalName { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("last_used")] public DateTimeOffset? LastUsed { get; set; }
}

public sealed class ChannelState
{
    /// <summary>后台开了钉钉通道。</summary>
    [JsonPropertyName("dingtalk")] public bool DingTalk { get; set; }
    /// <summary>后台开了企业微信通道。</summary>
    [JsonPropertyName("wecom")] public bool WeCom { get; set; }
    /// <summary>后台开了手机端（手机绑定也在 Bindings 里，channel = mobile）。</summary>
    [JsonPropertyName("mobile")] public bool Mobile { get; set; }
    [JsonPropertyName("bindings")] public List<ChannelBindingInfo> Bindings { get; set; } = new();
}

/// <summary>远程执行到需要确认的操作时，服务端能不能交给发起的手机去批准。</summary>
public sealed class ChannelApprovalTicket
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("timeout_sec")] public int TimeoutSec { get; set; }
}

internal sealed class ChannelApprovalStatus
{
    [JsonPropertyName("status")] public string Status { get; set; } = "";
}

/// <summary>手机发来的事正在执行：手机上补充的话（插话）、要不要停下。</summary>
public sealed class ChannelInputs
{
    [JsonPropertyName("inputs")] public List<string> Inputs { get; set; } = new();
    [JsonPropertyName("stop")] public bool Stop { get; set; }
    /// <summary>这件事在服务端已经结束了，不用再来取。</summary>
    [JsonPropertyName("done")] public bool Done { get; set; }
}

/// <summary>绑定在这台电脑上的一部手机。</summary>
public sealed class MobilePhoneInfo
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("app_version")] public string AppVersion { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("last_seen")] public DateTimeOffset? LastSeen { get; set; }
    [JsonPropertyName("connected")] public bool Connected { get; set; }
}

public sealed class MobileState
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("phones")] public List<MobilePhoneInfo> Phones { get; set; } = new();
    /// <summary>后台发布过的最新 App；没有为 null。</summary>
    [JsonPropertyName("app")] public MobileAppDownload? App { get; set; }
}

public sealed class MobileAppDownload
{
    [JsonPropertyName("version_name")] public string VersionName { get; set; } = "";
    /// <summary>相对服务器地址的下载路径。</summary>
    [JsonPropertyName("download_path")] public string DownloadPath { get; set; } = "";
}

public sealed class MobilePairCode
{
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class ChannelBindCode
{
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>与 Flyknit 服务端通信：模型网关、设备注册、配置、审计。</summary>
public sealed class FlyknitServerClient : IChatGateway, IEmbeddingGateway, Flyknit.Core.Mcp.IMcpRuntimeSource, Flyknit.Core.Experts.Delegation.ISubtaskRegistry,
    Flyknit.Core.Teams.ITeamService, Flyknit.Core.Notices.INoticeService, Flyknit.Core.Security.IHookClient, Flyknit.Core.Sharing.IShareServer,
    Flyknit.Core.Speech.ISpeechSynthesisService, Flyknit.Core.Meetings.IPhoneMeetingServer, Flyknit.Core.Home.IHomeSceneService,
    Flyknit.Core.Brand.IBrandService, Flyknit.Core.Outcomes.IRunOutcomeService, Flyknit.Core.Roaming.IRoamingServer, Flyknit.Core.Roaming.IChatRoamingServer, Flyknit.Core.Roaming.IRoamingFileServer,
    Flyknit.Core.Agent.SubAgents.ISubAgentRegistry
{
    private HttpClient _http;
    private string? _token;

    private readonly string _serverUrl;

    /// <summary>换掉底层的 HttpClient（改代理时用）。地址和 Token 保持不变，上层无感。</summary>
    public void ReplaceHttpClient(HttpClient http)
    {
        var old = _http;
        http.BaseAddress = new Uri(_serverUrl.TrimEnd('/') + "/");
        http.Timeout = Timeout.InfiniteTimeSpan;
        _http = http;
        try { old.Dispose(); } catch (Exception) { /* 旧连接可能还在用，释放失败不影响新的 */ }
    }

    public FlyknitServerClient(HttpClient http, string serverUrl, string? deviceToken)
    {
        _serverUrl = serverUrl;
        _http = http;
        _http.BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/");
        _http.Timeout = Timeout.InfiniteTimeSpan; // 流式请求由 CancellationToken 控制
        _token = deviceToken;
    }

    /// <summary>等响应头最多这么久（流式请求、下载）。服务端拿到上游的响应头就会回，正常几秒内。</summary>
    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>流式读取时这么久一点数据都没收到，就当连接已经悄悄断了。</summary>
    public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>普通请求（含非流式的模型调用）整体最多等这么久，兜住连接悄悄断掉一直挂着的情况。</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(5);

    internal const string TimeoutMessage = "连接模型服务超时，请检查网络后重试";
    internal const string BrokenMessage = "与服务器的连接中断了，请重试";
    internal const string TruncatedMessage = "回答被中断了，请重试";

    public bool IsRegistered => !string.IsNullOrEmpty(_token);

    public string ServerUrl => _serverUrl.TrimEnd('/');

    /// <summary>网络检测：服务端健康检查（不带令牌）。返回 HTTP 状态码，连不上就抛异常。</summary>
    public async Task<int> HealthStatusAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync("healthz", ct);
        return (int)resp.StatusCode;
    }

    /// <summary>网络检测：带设备令牌访问一次，看服务端还认不认这台电脑。返回 HTTP 状态码。</summary>
    public async Task<int> AuthStatusAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/usage?days=1");
        using var resp = await _http.SendAsync(req, ct);
        return (int)resp.StatusCode;
    }

    /// <summary>退出登录：让服务端作废这台电脑的设备令牌。</summary>
    public async Task LogoutAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/devices/logout");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public Task<DeviceRegistration> RegisterAsync(string enrollmentKey, string uiLanguage, string clientVersion, CancellationToken ct) =>
        PostRegistrationAsync(new
        {
            enrollment_key = enrollmentKey,
            machine_name = Environment.MachineName,
            user_name = Environment.UserName,
            os_version = Environment.OSVersion.VersionString,
            client_version = clientVersion,
            ui_language = uiLanguage,
            machine_guid = MachineInfo.SystemGuid(),
        }, ct);

    /// <summary>
    /// 用安装包里的安装凭证注册（员工点了「登录」）。员工身份由本机确认过：域账号是 Windows 已验证的，本机账号刚校验过密码。
    /// </summary>
    /// <param name="agreedLegal">登录界面上同意的用户协议和隐私政策版本（<see cref="GetLegalAsync"/> 给的 versions）。</param>
    /// <param name="loginMethod">不填按账号算 domain / local；Mac 由系统确认（指纹 / 开机密码）后传 "mac"。</param>
    public Task<DeviceRegistration> RegisterWithTicketAsync(string ticket, Setup.WindowsAccount account, string agreedLegal, string uiLanguage, string clientVersion, CancellationToken ct, string? loginMethod = null) =>
        PostRegistrationAsync(new
        {
            ticket,
            agreed_legal = agreedLegal,
            login_method = loginMethod ?? (account.Kind == Setup.LoginKind.Domain ? "domain" : "local"),
            domain = loginMethod is null && account.Kind == Setup.LoginKind.Domain ? account.Domain : "",
            machine_name = account.MachineName,
            user_name = account.Display,
            os_version = Environment.OSVersion.VersionString,
            client_version = clientVersion,
            ui_language = uiLanguage,
            machine_guid = MachineInfo.SystemGuid(),
        }, ct);

    /// <summary>用户协议和隐私政策（登录界面显示，还没登录所以不带令牌）。原样返回服务端的 JSON。</summary>
    public async Task<string> GetLegalAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "api/v1/legal");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private async Task<DeviceRegistration> PostRegistrationAsync(object body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/v1/devices/register") { Content = JsonContent.Create(body) };
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        var reg = await resp.Content.ReadFromJsonAsync<DeviceRegistration>(cancellationToken: ct)
                  ?? throw new GatewayException("注册返回为空");
        _token = reg.Token;
        return reg;
    }

    public async Task<ClientConfig> GetConfigAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/config");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<ClientConfig>(cancellationToken: ct) ?? new ClientConfig();
    }

    /// <summary>
    /// 长轮询等配置变更：带上手里的版本号，服务端一旦发现 IT 改了配置就立刻返回新版本号，
    /// 否则挂起到服务端超时（约 25 秒）再返回。据此做到近乎即时地拉取新配置。
    /// </summary>
    public async Task<int> WaitForConfigChangeAsync(int revision, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/config/wait?rev={revision}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        var doc = await resp.Content.ReadFromJsonAsync<WaitResult>(cancellationToken: ct);
        return doc?.Revision ?? revision;
    }

    private sealed class WaitResult
    {
        [JsonPropertyName("revision")] public int Revision { get; set; }
    }

    /// <summary>
    /// 上报本机信息，供后台做资产台账。注册时采的那一份很快就过时了——IP 跟着
    /// DHCP 变，用户换人登录，客户端会升级——所以每次拉配置后都重报一次。
    /// </summary>
    public async Task ReportMachineAsync(MachineInfo info, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/devices/heartbeat");
        req.Content = JsonContent.Create(info);
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>输入框可选择的模型。</summary>
    public async Task<List<ClientModel>> GetModelsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/models");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<ClientModel>>(cancellationToken: ct) ?? new();
    }

    /// <summary>
    /// 报一份任务授权记录。返回服务端的 HTTP 状态码：201 收下；4xx 是服务端核对不通过（例如这条消息不是发给这台电脑的）；
    /// 404 是老版本服务端没有这个接口。
    /// </summary>
    public async Task<int> ReportGrantAsync(Flyknit.Core.Security.TaskGrant g, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/grants");
        req.Content = JsonContent.Create(new
        {
            id = g.Id,
            conversation_id = g.ConversationId,
            origin = g.Origin,
            reference = g.Reference,
            requested_by = g.RequestedBy,
            instruction = g.Instruction,
            permission = Flyknit.Core.Security.PermissionModes.ToText(g.Permission),
            workspace = g.Workspace,
        });
        using var resp = await SendAsync(req, ct);
        return (int)resp.StatusCode;
    }

    /// <summary>钩子 pre_tool（docs/hooks.md）：服务端去问匹配的钩子，回答最严的那个。</summary>
    public async Task<Flyknit.Core.Security.HookVerdict> CheckAsync(Flyknit.Core.Security.HookCall call, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/hooks/check");
        req.Content = JsonContent.Create(new
        {
            tool = call.Tool, arguments = call.Arguments, conversation_id = call.ConversationId,
            run_id = call.RunId, task_id = call.TaskId, grant_id = call.GrantId,
        });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var decision = root.TryGetProperty("decision", out var d) ? d.GetString() : null;
        var reason = root.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "";
        return new Flyknit.Core.Security.HookVerdict(Flyknit.Core.Security.HookVerdict.Parse(decision), reason);
    }

    /// <summary>钩子 post_tool / stop：服务端后台转发，马上返回。</summary>
    public async Task NotifyAsync(string hookEvent, Flyknit.Core.Security.HookCall call, bool ok, string summary, string status, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/hooks/notify");
        req.Content = JsonContent.Create(new
        {
            @event = hookEvent, tool = call.Tool, arguments = call.Arguments, conversation_id = call.ConversationId,
            run_id = call.RunId, task_id = call.TaskId, grant_id = call.GrantId, ok, summary, status,
        });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task ReportAuditAsync(IReadOnlyList<AuditEntry> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return;
        }
        using var req = Authorized(HttpMethod.Post, "api/v1/audit");
        req.Content = JsonContent.Create(new { items });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>
    /// 心跳（docs/c3-watchdog.md 第 4 节）：有任务在跑时每 2 分钟报一次正在跑的任务——只报编号和来源，不报标题和内容。
    /// 服务端据此判断「有任务在跑的电脑是不是失联了」。旧服务端没有这个接口（404），调用方忽略失败即可。
    /// </summary>
    public async Task HeartbeatAsync(IReadOnlyList<(string TaskId, string Origin)> running, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/heartbeat");
        req.Content = JsonContent.Create(new { running = running.Select(r => new { task_id = r.TaskId, origin = r.Origin }) });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>拉取后台下发、还没执行的指令。</summary>
    public async Task<List<ClientInstruction>> PollInstructionsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/instructions");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        var result = await resp.Content.ReadFromJsonAsync<ClientInstructionPoll>(cancellationToken: ct);
        return result?.Instructions ?? new();
    }

    /// <summary>开始执行前报一声。返回 false 表示已被后台取消，不要再做。</summary>
    public async Task<bool> StartInstructionAsync(int runId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/instructions/{runId}/start");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        var result = await resp.Content.ReadFromJsonAsync<InstructionStartResult>(cancellationToken: ct);
        return result?.Ok ?? false;
    }

    public async Task FinishInstructionAsync(int runId, bool ok, string answer, string error, string conversationId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/instructions/{runId}/finish");
        req.Content = JsonContent.Create(new
        {
            status = ok ? "succeeded" : "failed",
            answer,
            error,
            conversation_id = conversationId,
        });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }
    // ---------- 通道（钉钉） ----------

    public async Task<ChannelState> GetChannelsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/channels");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<ChannelState>(cancellationToken: ct) ?? new();
    }

    public async Task<ChannelBindCode> NewChannelBindCodeAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/channels/bind-code");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<ChannelBindCode>(cancellationToken: ct) ?? new();
    }

    public async Task RemoveChannelBindingAsync(int id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Delete, $"api/v1/client/channels/bindings/{id}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>领钉钉发来的消息（和手机录的会有几场等领）：没有就在服务端挂最多 wait 秒，来了立刻返回。</summary>
    public async Task<ChannelPoll> PollChannelAsync(int wait, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/channels/messages?wait={wait}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<ChannelPoll>(cancellationToken: ct) ?? new();
    }

    // ---------- 手机录音纪要（docs/meeting-minutes.md「手机录音」） ----------

    public async Task<IReadOnlyList<Flyknit.Core.Meetings.PhoneMeeting>> PendingPhoneMeetingsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/mobile-meetings");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return Array.Empty<Flyknit.Core.Meetings.PhoneMeeting>(); // 老服务端
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Flyknit.Core.Meetings.PhoneMeeting>>(cancellationToken: ct) ?? new();
    }

    public async Task DownloadPhoneMeetingAudioAsync(int id, string path, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/mobile-meetings/{id}/audio");
        // 一个多小时的录音上百 MB：边下边写，给足时间
        using var resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, TimeSpan.FromMinutes(30), ct);
        await EnsureOk(resp, ct);
        await using var file = File.Create(path);
        await resp.Content.CopyToAsync(file, ct);
    }

    public async Task PhoneMeetingDeliveredAsync(int id, string localId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/mobile-meetings/{id}/delivered");
        req.Content = JsonContent.Create(new { local_id = localId });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task PublishPhoneMeetingSummaryAsync(int id, string summary, string? title, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Put, $"api/v1/client/mobile-meetings/{id}/summary");
        req.Content = JsonContent.Create(new { summary, title });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task FinishChannelAsync(int id, bool ok, string answer, string error, string conversationId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/channels/messages/{id}/finish");
        req.Content = JsonContent.Create(new
        {
            status = ok ? "succeeded" : "failed",
            answer = answer.Length > 20_000 ? answer[..20_000] : answer,
            error = error.Length > 2000 ? error[..2000] : error,
            conversation_id = conversationId,
        });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>执行进度（手机 App 实时显示；钉钉、企业微信服务端直接忽略）。</summary>
    public async Task ReportChannelEventAsync(int id, string kind, string text, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/channels/messages/{id}/events");
        req.Content = JsonContent.Create(new { kind, text = text.Length > 2000 ? text[..2000] : text });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>远程执行到需要确认的操作：问服务端能不能交给发起的手机批准。</summary>
    public async Task<ChannelApprovalTicket> RequestChannelApprovalAsync(int id, string summary, string detail, string risk, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/channels/messages/{id}/approvals");
        req.Content = JsonContent.Create(new
        {
            summary = summary.Length > 500 ? summary[..500] : summary,
            detail = detail.Length > 2000 ? detail[..2000] : detail,
            risk,
        });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<ChannelApprovalTicket>(cancellationToken: ct) ?? new();
    }

    /// <summary>等手机上的回答，最多挂 wait 秒。返回 pending / approved / rejected / expired。</summary>
    public async Task<string> WaitChannelApprovalAsync(string approvalId, int wait, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/channels/approvals/{Uri.EscapeDataString(approvalId)}?wait={wait}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<ChannelApprovalStatus>(cancellationToken: ct))?.Status ?? "";
    }

    /// <summary>本机确认条先答了：通知服务端关掉推给手机的审批卡。</summary>
    public async Task CancelChannelApprovalAsync(string approvalId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/channels/approvals/{Uri.EscapeDataString(approvalId)}/cancel");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>长轮询手机上补充的话和打断请求（最多等 wait 秒）。</summary>
    public async Task<ChannelInputs> PollChannelInputsAsync(int id, int wait, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/channels/messages/{id}/inputs?wait={wait}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<ChannelInputs>(cancellationToken: ct) ?? new() { Done = true };
    }

    public async Task<MobileState> GetMobileAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/mobile");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<MobileState>(cancellationToken: ct) ?? new();
    }

    public async Task<MobilePairCode> NewMobilePairCodeAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/mobile/pair-code");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<MobilePairCode>(cancellationToken: ct) ?? new();
    }

    public async Task RemoveMobilePhoneAsync(int id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Delete, $"api/v1/client/mobile/phones/{id}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task<UsageStats> GetUsageAsync(CancellationToken ct, int days = 7)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/usage?days={days}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<UsageStats>(cancellationToken: ct) ?? new UsageStats();
    }

    /// <summary>语音转文字。音频字节直接上传，上游地址和密钥都在服务端，客户端不碰。</summary>
    public async Task<TranscriptResult> TranscribeAsync(byte[] audio, string format, string language, CancellationToken ct)
    {
        using var content = new MultipartFormDataContent();
        var part = new ByteArrayContent(audio);
        part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Add(part, "audio", $"clip.{format}");
        content.Add(new StringContent(format), "audio_format");
        content.Add(new StringContent(language ?? ""), "language");

        using var req = Authorized(HttpMethod.Post, "api/v1/speech/transcribe");
        req.Content = content;
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<TranscriptResult>(cancellationToken: ct) ?? new TranscriptResult();
    }

    /// <summary>朗读：服务端配没配朗读模型（老服务端没有这个接口时返回 null）。</summary>
    public async Task<Flyknit.Core.Speech.TtsStatus?> GetTtsStatusAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/speech/tts-status");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureOk(resp, ct);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = doc.RootElement;
        var enabled = root.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
        var langs = root.TryGetProperty("languages", out var l) && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : new List<string>();
        return new Flyknit.Core.Speech.TtsStatus(enabled, langs);
    }

    /// <summary>朗读一段文字：服务端调上游语音模型、下载音频再交回来。失败时按服务端给的 kind 回报（界面据此退回本机语音）。</summary>
    public async Task<Flyknit.Core.Speech.SpeechAudioResult> SynthesizeSpeechAsync(string text, string language, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/speech/synthesize");
        req.Content = JsonContent.Create(new { text, language });
        using var resp = await SendAsync(req, ct);
        if (resp.IsSuccessStatusCode)
        {
            var data = await resp.Content.ReadAsByteArrayAsync(ct);
            var mime = resp.Content.Headers.ContentType?.MediaType ?? "audio/wav";
            return new Flyknit.Core.Speech.SpeechAudioResult(true, data, mime, "", "");
        }
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return Flyknit.Core.Speech.SpeechAudioResult.Fail("not_configured", "服务器还不支持朗读");
        }
        var kind = "tts_failed";
        var message = $"朗读失败（HTTP {(int)resp.StatusCode}）";
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                if (err.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String)
                {
                    kind = k.GetString()!;
                }
                if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                {
                    message = m.GetString()!;
                }
            }
        }
        catch (JsonException)
        {
        }
        return Flyknit.Core.Speech.SpeechAudioResult.Fail(kind, message);
    }

    Task<Flyknit.Core.Speech.SpeechAudioResult> Flyknit.Core.Speech.ISpeechSynthesisService.SynthesizeAsync(string text, string language, CancellationToken ct) =>
        SynthesizeSpeechAsync(text, language, ct);

    /// <summary>录音纪要：这台电脑能不能用、今天还剩多少（老服务端没有这个接口时返回 null）。</summary>
    public Task<Flyknit.Core.Meetings.MeetingServerStatus?> GetMeetingStatusAsync(CancellationToken ct) =>
        GetSpeechStatusAsync("api/v1/speech/meeting-status", ct);

    /// <summary>语音对话（docs/voice-chat.md）：开没开、配没配实时识别、今天还剩多少（老服务端返回 null）。</summary>
    public Task<Flyknit.Core.Meetings.MeetingServerStatus?> GetVoiceStatusAsync(CancellationToken ct) =>
        GetSpeechStatusAsync("api/v1/speech/voice-status", ct);

    private async Task<Flyknit.Core.Meetings.MeetingServerStatus?> GetSpeechStatusAsync(string path, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, path);
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureOk(resp, ct);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = doc.RootElement;
        bool B(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        int I(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var x) ? x : 0;
        return new Flyknit.Core.Meetings.MeetingServerStatus(B("enabled"), B("configured"), I("daily_minutes"), I("left_seconds"));
    }

    /// <summary>录音纪要、语音对话（purpose = "voice"）：连服务端的实时转写（WebSocket，设备令牌放请求头）。</summary>
    public async Task<System.Net.WebSockets.WebSocket> ConnectRealtimeSpeechAsync(CancellationToken ct, string? purpose = null)
    {
        if (string.IsNullOrEmpty(_token))
        {
            throw new GatewayException("这台电脑还没有注册");
        }
        var baseUri = new Uri(_serverUrl.TrimEnd('/') + "/");
        var builder = new UriBuilder(new Uri(baseUri, "api/v1/speech/realtime"))
        {
            Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Query = purpose is null ? "" : "purpose=" + Uri.EscapeDataString(purpose),
        };
        var ws = new System.Net.WebSockets.ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {_token}");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(builder.Uri, timeout.Token);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    /// <summary>「意见反馈」：问题描述、截图，员工勾了「上传日志」就带上日志包。</summary>
    public async Task SubmitFeedbackAsync(string text, IReadOnlyList<Diagnostics.FeedbackImage> images, byte[]? logs, CancellationToken ct)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(text), "content");
        for (var i = 0; i < images.Count; i++)
        {
            var part = new ByteArrayContent(images[i].Data);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(images[i].MediaType);
            content.Add(part, "images", $"image-{i + 1}.{images[i].Extension}");
        }
        if (logs is { Length: > 0 })
        {
            var part = new ByteArrayContent(logs);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
            content.Add(part, "logs", "logs.zip");
        }
        using var req = Authorized(HttpMethod.Post, "api/v1/client/feedback");
        req.Content = content;
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>管理员上架的 MCP 连接器。和技能库是两个接口，互不影响。</summary>
    public async Task<List<Flyknit.Core.Mcp.McpVendor>> GetMcpVendorsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/mcp/vendors");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Flyknit.Core.Mcp.McpVendor>>(cancellationToken: ct) ?? new();
    }

    // ---------- 跨电脑同步（docs/roaming.md）：认人、开关都在服务端 ----------

    /// <summary>这个人的个人资产。老服务端没有这个接口时当作没打开。</summary>
    public async Task<Flyknit.Core.Roaming.RoamingState> GetRoamingAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/roaming");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new Flyknit.Core.Roaming.RoamingState();
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Roaming.RoamingState>(cancellationToken: ct) ?? new();
    }

    public async Task PutRoamingAsync(string kind, string name, string data, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Put, "api/v1/client/roaming/items");
        req.Content = JsonContent.Create(new { kind, name, data });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task DeleteRoamingAsync(string kind, string name, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Delete, $"api/v1/client/roaming/items/{Uri.EscapeDataString(kind)}/{Uri.EscapeDataString(name)}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    // ---------- 跨电脑同步：模板文件（docs/roaming.md 第四期） ----------

    public async Task<bool> HasRoamingFileAsync(string sha256, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Head, $"api/v1/client/roaming/files/{Uri.EscapeDataString(sha256)}");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
        await EnsureOk(resp, ct);
        return true;
    }

    /// <summary>模板文件最大 25MB，工厂网络慢时普通请求的超时不够。</summary>
    private static readonly TimeSpan FileTransferTimeout = TimeSpan.FromMinutes(10);

    public async Task PutRoamingFileAsync(string sha256, string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var req = Authorized(HttpMethod.Put, $"api/v1/client/roaming/files/{Uri.EscapeDataString(sha256)}");
        req.Content = new StreamContent(stream);
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        req.Content.Headers.ContentLength = stream.Length;
        using var resp = await SendAsync(req, HttpCompletionOption.ResponseContentRead, FileTransferTimeout, ct);
        await EnsureOk(resp, ct);
    }

    public async Task<byte[]?> GetRoamingFileAsync(string sha256, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/roaming/files/{Uri.EscapeDataString(sha256)}");
        using var resp = await SendAsync(req, HttpCompletionOption.ResponseContentRead, FileTransferTimeout, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureOk(resp, ct);
        if (resp.Content.Headers.ContentLength > Flyknit.Core.Roaming.TemplateRoamingSource.MaxBytes)
        {
            return null;
        }
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    // ---------- 跨电脑同步：对话记录（docs/roaming.md 第三期） ----------

    public async Task<Flyknit.Core.Roaming.ChatIndex> GetChatIndexAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/roaming/chats");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new Flyknit.Core.Roaming.ChatIndex(); // 旧版服务端
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Roaming.ChatIndex>(cancellationToken: ct) ?? new();
    }

    private sealed class ChatBody
    {
        [System.Text.Json.Serialization.JsonPropertyName("data")] public string Data { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("digest")] public string Digest { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("deleted")] public bool Deleted { get; set; }
    }

    public async Task<(string Data, bool Deleted)?> GetChatAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/roaming/chats/{Uri.EscapeDataString(id)}");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureOk(resp, ct);
        var body = await resp.Content.ReadFromJsonAsync<ChatBody>(cancellationToken: ct);
        return body is null ? null : (body.Data, body.Deleted);
    }

    public async Task<string> PutChatAsync(string id, string data, string baseDigest, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Put, $"api/v1/client/roaming/chats/{Uri.EscapeDataString(id)}");
        req.Content = JsonContent.Create(new { data, @base = baseDigest });
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            throw new Flyknit.Core.Roaming.ChatConflictException();
        }
        await EnsureOk(resp, ct);
        var body = await resp.Content.ReadFromJsonAsync<ChatBody>(cancellationToken: ct);
        return body?.Digest ?? "";
    }

    public async Task DeleteChatAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Delete, $"api/v1/client/roaming/chats/{Uri.EscapeDataString(id)}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    // ---------- 员工自己添加的连接器（docs/user-connectors.md）：开关、检查都在服务端，这里只转发 ----------

    /// <summary>自己添加的连接器和开关状态。老服务端没有这个接口时当作没打开。</summary>
    public async Task<System.Text.Json.Nodes.JsonNode> GetMyConnectorsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/mcp/mine");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new System.Text.Json.Nodes.JsonObject { ["enabled"] = false, ["max"] = 0, ["items"] = new System.Text.Json.Nodes.JsonArray() };
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonNode>(cancellationToken: ct) ?? new System.Text.Json.Nodes.JsonObject();
    }

    /// <summary>新加（id 为空）或修改自己添加的连接器。</summary>
    public async Task<System.Text.Json.Nodes.JsonNode> SaveMyConnectorAsync(string? id, System.Text.Json.Nodes.JsonObject body, CancellationToken ct)
    {
        using var req = id is { Length: > 0 }
            ? Authorized(HttpMethod.Put, "api/v1/client/mcp/mine/" + Uri.EscapeDataString(id))
            : Authorized(HttpMethod.Post, "api/v1/client/mcp/mine");
        req.Content = JsonContent.Create(body);
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonNode>(cancellationToken: ct) ?? new System.Text.Json.Nodes.JsonObject();
    }

    public async Task DeleteMyConnectorAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Delete, "api/v1/client/mcp/mine/" + Uri.EscapeDataString(id));
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return; // 已经没了
        }
        await EnsureOk(resp, ct);
    }

    /// <summary>在 MCP 官方目录里搜在线服务（服务端代查，只回有在线地址的）。</summary>
    public async Task<System.Text.Json.Nodes.JsonNode> SearchMcpRegistryAsync(string query, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/mcp/mine/search?q=" + Uri.EscapeDataString(query ?? ""));
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonNode>(cancellationToken: ct) ?? new System.Text.Json.Nodes.JsonArray();
    }

    /// <summary>目录里的一项 → 添加表单的草稿。</summary>
    public async Task<System.Text.Json.Nodes.JsonNode> GetMcpRegistryDraftAsync(string name, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/mcp/mine/registry");
        req.Content = JsonContent.Create(new { name });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonNode>(cancellationToken: ct) ?? new System.Text.Json.Nodes.JsonObject();
    }

    /// <summary>IT 在后台发布的快捷指令。</summary>
    public async Task<List<Flyknit.Core.Commands.SlashCommand>> GetCommandsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/commands");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<Flyknit.Core.Commands.SlashCommandList>(cancellationToken: ct))?.Items ?? new();
    }

    /// <summary>这台电脑范围内的插件（只读展示；内容各走各的接口）。服务端没有这个接口（老版本）时返回空。</summary>
    public async Task<System.Text.Json.Nodes.JsonArray> GetPluginsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/plugins");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new();
        }
        await EnsureOk(resp, ct);
        var node = await resp.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>(cancellationToken: ct);
        return node?["items"] as System.Text.Json.Nodes.JsonArray ?? new();
    }

    /// <summary>管理员发布的专家（发布时的快照）。</summary>
    public async Task<List<Flyknit.Core.Experts.Expert>> GetExpertsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/experts");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Flyknit.Core.Experts.Expert>>(cancellationToken: ct) ?? new();
    }

    // ---------- 团队（docs/team-mode.md）----------

    /// <summary>这台电脑能用的团队。服务端没有这个接口（老版本）时返回空。</summary>
    public async Task<List<Flyknit.Core.Teams.Team>> GetTeamsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/teams");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new();
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Flyknit.Core.Teams.Team>>(cancellationToken: ct) ?? new();
    }

    /// <summary>新建（id 为空）或修改团队。服务端拒绝时抛 GatewayException，消息是给员工看的中文。</summary>
    public async Task<Flyknit.Core.Teams.Team> SaveTeamAsync(string? id, Flyknit.Core.Teams.TeamInput input, CancellationToken ct)
    {
        using var req = Authorized(string.IsNullOrEmpty(id) ? HttpMethod.Post : HttpMethod.Put,
            string.IsNullOrEmpty(id) ? "api/v1/client/teams" : $"api/v1/client/teams/{Uri.EscapeDataString(id)}");
        req.Content = JsonContent.Create(input);
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Teams.Team>(cancellationToken: ct)
            ?? throw new GatewayException("服务端没有返回团队", 500);
    }

    public async Task DissolveTeamAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/teams/{Uri.EscapeDataString(id)}/dissolve");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    /// <summary>复制为「我的团队」（只复制这台电脑能用的成员）。</summary>
    public async Task<Flyknit.Core.Teams.Team> CopyTeamAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/teams/{Uri.EscapeDataString(id)}/copy");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Teams.Team>(cancellationToken: ct)
            ?? throw new GatewayException("服务端没有返回团队", 500);
    }

    /// <summary>开始一次团队任务时报一下，只记次数。</summary>
    public async Task ReportTeamStartAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/teams/{Uri.EscapeDataString(id)}/start");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task ReportTeamRunAsync(string teamId, Flyknit.Core.Teams.TeamRunReport report, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/teams/{Uri.EscapeDataString(teamId)}/runs");
        req.Content = JsonContent.Create(report);
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task RateTeamRunAsync(string teamId, string runId, int rating, string feedback, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post,
            $"api/v1/client/teams/{Uri.EscapeDataString(teamId)}/runs/{Uri.EscapeDataString(runId)}/rating");
        req.Content = JsonContent.Create(new { rating, feedback });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task<List<Flyknit.Core.Teams.TeamNote>> GetTeamNotesAsync(string teamId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/teams/{Uri.EscapeDataString(teamId)}/notes");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new();
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Flyknit.Core.Teams.TeamNote>>(cancellationToken: ct) ?? new();
    }

    public async Task<Flyknit.Core.Teams.TeamNote> AddTeamNoteAsync(string teamId, string text, string kind, string source, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/teams/{Uri.EscapeDataString(teamId)}/notes");
        req.Content = JsonContent.Create(new { text, kind, source });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Teams.TeamNote>(cancellationToken: ct)
            ?? throw new GatewayException("服务端没有返回经验", 500);
    }

    public async Task DeleteTeamNoteAsync(string teamId, string noteId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Delete,
            $"api/v1/client/teams/{Uri.EscapeDataString(teamId)}/notes/{Uri.EscapeDataString(noteId)}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    // ---------- 消息通知（docs/notices.md）----------

    /// <summary>分享接口（docs/conversation-share.md）：原样转给服务端，出错时带回服务端的说明。不抛异常。</summary>
    public async Task<Flyknit.Core.Sharing.ShareResponse> SendShareAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var req = Authorized(method, path);
            if (body is not null)
            {
                req.Content = JsonContent.Create(body);
            }
            using var resp = await SendAsync(req, ct);
            return await ToShareResponse(resp, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or GatewayException)
        {
            return new(0, null, ex is GatewayException ? ex.Message : "连不上服务器：" + ex.Message);
        }
    }

    /// <summary>分享附件上传（multipart）。不抛异常，出错带回服务端的说明。</summary>
    public async Task<Flyknit.Core.Sharing.ShareResponse> UploadShareFileAsync(string path, string fileName, Stream content, CancellationToken ct)
    {
        try
        {
            using var req = Authorized(HttpMethod.Post, path);
            using var form = new MultipartFormDataContent();
            var part = new StreamContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, "file", fileName);
            req.Content = form;
            // 附件可能几十 MB：给足时间
            using var resp = await SendAsync(req, HttpCompletionOption.ResponseContentRead, TimeSpan.FromMinutes(10), ct);
            return await ToShareResponse(resp, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or GatewayException or IOException)
        {
            return new(0, null, ex is GatewayException ? ex.Message : "上传失败：" + ex.Message);
        }
    }

    /// <summary>下载分享附件，边下边写进 destination。</summary>
    public async Task<Flyknit.Core.Sharing.ShareResponse> DownloadShareFileAsync(string path, Stream destination, CancellationToken ct)
    {
        try
        {
            using var req = Authorized(HttpMethod.Get, path);
            using var resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, RequestTimeout, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return await ToShareResponse(resp, ct);
            }
            await resp.Content.CopyToAsync(destination, ct);
            return new((int)resp.StatusCode, null, "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or GatewayException or IOException)
        {
            return new(0, null, ex is GatewayException ? ex.Message : "下载失败：" + ex.Message);
        }
    }

    private static async Task<Flyknit.Core.Sharing.ShareResponse> ToShareResponse(HttpResponseMessage resp, CancellationToken ct)
    {
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonElement? json = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                json = JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (JsonException)
            {
                // 不是 JSON（反向代理的错误页之类）：只看状态码
            }
        }
        var status = (int)resp.StatusCode;
        if (resp.IsSuccessStatusCode)
        {
            return new(status, json, "");
        }
        var detail = json is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString() ?? ""
            : "";
        if (detail.Length == 0)
        {
            detail = resp.StatusCode == System.Net.HttpStatusCode.NotFound ? "服务器还不支持这个功能，请联系 IT 升级服务端" : $"服务器返回 {status}";
        }
        return new(status, null, detail);
    }

    public async Task<Flyknit.Core.Home.HomeSceneList?> GetHomeScenesAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/home/scenes");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // 老服务端没有首页场景卡片
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Home.HomeSceneList>(cancellationToken: ct) ?? new();
    }

    public async Task ReportHomeSceneUseAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/home/scenes/{Uri.EscapeDataString(id)}/use");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            await EnsureOk(resp, ct); // 404 = 卡片下架了或总开关关了，不算错
        }
    }

    public async Task<Flyknit.Core.Outcomes.RunOutcomeSettings?> GetRunOutcomeSettingsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/outcomes/settings");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // 老服务端没有效果排行
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Outcomes.RunOutcomeSettings>(cancellationToken: ct);
    }

    public async Task ReportRunOutcomeAsync(Flyknit.Core.Outcomes.RunOutcomeReport report, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/outcomes");
        req.Content = JsonContent.Create(report);
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task ReportSubAgentAsync(Flyknit.Core.Agent.SubAgents.SubAgentReport report, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/subagents");
        req.Content = JsonContent.Create(report);
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return; // 老服务端没有子代理登记
        }
        await EnsureOk(resp, ct);
    }

    public async Task RateRunOutcomeAsync(string messageId, int rating, string reason, string comment, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/outcomes/{Uri.EscapeDataString(messageId)}/rating");
        req.Content = JsonContent.Create(new { rating, reason, comment });
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task<Flyknit.Core.Brand.BrandKitList?> GetBrandKitsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/brand");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // 老服务端没有品牌素材库
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Brand.BrandKitList>(cancellationToken: ct) ?? new();
    }

    public async Task<byte[]?> DownloadBrandAssetAsync(string kitId, string assetId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/brand/{Uri.EscapeDataString(kitId)}/assets/{Uri.EscapeDataString(assetId)}");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // 范围外、下架了、总开关关了
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<Flyknit.Core.Notices.NoticeList?> GetNoticesAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/notices");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // 老服务端没有通知
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Notices.NoticeList>(cancellationToken: ct) ?? new();
    }

    public async Task<Flyknit.Core.Notices.Notice?> GetNoticeAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/notices/{Uri.EscapeDataString(id)}");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Notices.Notice>(cancellationToken: ct);
    }

    public async Task MarkNoticeReadAsync(string id, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/notices/{Uri.EscapeDataString(id)}/read");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            await EnsureOk(resp, ct);
        }
    }

    public async Task MarkAllNoticesReadAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/notices/read-all");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    public async Task<Flyknit.Core.Notices.NoticeMediaResponse> OpenNoticeMediaAsync(string mediaId, string? range, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/notices/media/{Uri.EscapeDataString(mediaId)}");
        if (!string.IsNullOrEmpty(range))
        {
            req.Headers.TryAddWithoutValidation("Range", range);
        }
        // 只等到响应头：视频按流转给界面，不整个读进内存
        var resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, RequestTimeout, ct);
        var status = (int)resp.StatusCode;
        if (!resp.IsSuccessStatusCode)
        {
            resp.Dispose();
            return new Flyknit.Core.Notices.NoticeMediaResponse(status, "text/plain", null, null, null);
        }
        var type = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        var length = resp.Content.Headers.ContentLength;
        var contentRange = resp.Content.Headers.ContentRange?.ToString();
        var body = await resp.Content.ReadAsStreamAsync(ct);
        return new Flyknit.Core.Notices.NoticeMediaResponse(status, type, new OwnedStream(body, resp), length, contentRange);
    }

    /// <summary>流读完、释放时顺带释放响应（ResponseHeadersRead 时响应要活到流读完）。</summary>
    private sealed class OwnedStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>员工向专家发了一句话：服务端用来算使用量。</summary>
    public async Task ReportExpertUseAsync(string expertId, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/experts/{Uri.EscapeDataString(expertId)}/use");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
    }

    // ---------- 派遣专家：子任务登记 ----------

    /// <summary>向服务端登记一次派遣。服务端拒绝（开关关着、专家不可用、次数用完）时抛 DelegationRejectedException。</summary>
    public async Task<Flyknit.Core.Experts.Delegation.SubtaskTicket> RegisterAsync(
        Flyknit.Core.Experts.Delegation.SubtaskRegistration registration, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, "api/v1/client/subtasks");
        req.Content = JsonContent.Create(new
        {
            run_id = registration.RunId,
            conversation_id = registration.ConversationId,
            expert_id = registration.ExpertId,
            expert_version = registration.ExpertVersion,
            task = registration.Task,
            token_cap = registration.TokenCap,
            timeout_seconds = registration.TimeoutSeconds,
            team_id = registration.TeamId,
        });
        using var resp = await SendAsync(req, ct);
        if ((int)resp.StatusCode is 403 or 409)
        {
            var (code, message) = await ReadDetailAsync(resp, ct);
            if (code.Length > 0)
            {
                throw new Flyknit.Core.Experts.Delegation.DelegationRejectedException(code, message);
            }
        }
        await EnsureOk(resp, ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var expert = root.TryGetProperty("expert", out var e) ? e : default;
        return new Flyknit.Core.Experts.Delegation.SubtaskTicket(
            root.GetProperty("id").GetString() ?? "",
            root.TryGetProperty("seq", out var seq) ? seq.GetInt32() : 0,
            root.TryGetProperty("token_cap", out var cap) ? cap.GetInt64() : registration.TokenCap,
            root.TryGetProperty("deadline_at", out var dl) && dl.TryGetDateTimeOffset(out var deadline)
                ? deadline : DateTimeOffset.Now.AddSeconds(registration.TimeoutSeconds),
            expert.ValueKind == JsonValueKind.Object && expert.TryGetProperty("published_version", out var pv) && pv.ValueKind == JsonValueKind.Number
                ? pv.GetInt32() : registration.ExpertVersion);
    }

    public async Task<Flyknit.Core.Experts.Delegation.SubtaskServerState> FinishAsync(
        string id, Flyknit.Core.Experts.Delegation.SubtaskFinish finish, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/subtasks/{Uri.EscapeDataString(id)}/finish");
        req.Content = JsonContent.Create(new JsonObject
        {
            ["status"] = finish.Status,
            ["summary"] = finish.Summary,
            ["result"] = finish.Result?.DeepClone(),
            ["error_code"] = finish.ErrorCode,
            ["error"] = finish.Error,
            ["tool_calls"] = finish.ToolCalls,
            ["local_tokens"] = finish.LocalTokens,
        });
        return await SubtaskStateAsync(req, ct);
    }

    public async Task<Flyknit.Core.Experts.Delegation.SubtaskServerState> CancelAsync(string id, string reason, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Post, $"api/v1/client/subtasks/{Uri.EscapeDataString(id)}/cancel");
        req.Content = JsonContent.Create(new { reason });
        return await SubtaskStateAsync(req, ct);
    }

    private async Task<Flyknit.Core.Experts.Delegation.SubtaskServerState> SubtaskStateAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var tokens = root.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        int Num(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Flag(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        return new Flyknit.Core.Experts.Delegation.SubtaskServerState(
            Text("id"), Text("status"), Flag("final"), Flag("already_final"),
            Num(tokens, "prompt"), Num(tokens, "completion"), Num(tokens, "estimated_calls"), Text("error_code"));
    }

    /// <summary>FastAPI 的 {"detail": {"code": "...", "message": "..."}}（detail 也可能只是一句话）。</summary>
    private static async Task<(string Code, string Message)> ReadDetailAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("detail", out var detail))
            {
                if (detail.ValueKind == JsonValueKind.Object)
                {
                    var code = detail.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    var message = detail.TryGetProperty("message", out var m) ? m.GetString() ?? code : code;
                    return (code, message);
                }
                if (detail.ValueKind == JsonValueKind.String)
                {
                    return ("rejected", detail.GetString() ?? "");
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
        }
        return ("", "");
    }

    /// <summary>公司技能库列表。</summary>
    public async Task<List<ServerSkill>> GetSkillsAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/skills");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<ServerSkill>>(cancellationToken: ct) ?? new();
    }

    /// <summary>技能套件（技能广场的「专业套件」）。旧服务端没有这个接口：返回空。</summary>
    public async Task<List<ServerSkillSuite>> GetSkillSuitesAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/skill-suites");
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new();
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<ServerSkillSuite>>(cancellationToken: ct) ?? new();
    }

    /// <summary>下载技能包到本地文件。</summary>
    public async Task DownloadSkillAsync(string name, string destination, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/skills/{Uri.EscapeDataString(name)}/download");
        using var resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ResponseTimeout, ct);
        await EnsureOk(resp, ct);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(destination);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[81920];
        int read;
        while ((read = await ReadIdleAsync(stream, buffer, idle, ct)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    /// <summary>MCP 运行环境清单（便携 Node.js / uv / Python 和 npm、PyPI 镜像地址）。旧服务端没有这个接口，返回 null。</summary>
    public async Task<Flyknit.Core.Mcp.McpRuntimeManifest?> GetMcpRuntimesAsync(CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "api/v1/client/runtimes");
        using var resp = await SendAsync(req, ct);
        if ((int)resp.StatusCode == 404)
        {
            return null;
        }
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<Flyknit.Core.Mcp.McpRuntimeManifest>(cancellationToken: ct);
    }

    /// <summary>
    /// 下载一个运行环境的压缩包。服务端第一次要先去上游拉，响应头可能要等好几分钟。
    /// 返回响应头 X-Runtime-Sha256（服务端知道的话），调用方拿来校验。
    /// </summary>
    public async Task<string?> DownloadMcpRuntimeAsync(string name, string destination, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, $"api/v1/client/runtimes/{Uri.EscapeDataString(name)}/download");
        using var resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, TimeSpan.FromMinutes(10), ct);
        await EnsureOk(resp, ct);
        var sha = resp.Headers.TryGetValues("X-Runtime-Sha256", out var values) ? values.FirstOrDefault()?.Trim() : null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(destination);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await ReadIdleAsync(stream, buffer, idle, ct)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return string.IsNullOrEmpty(sha) ? null : sha;
    }

    /// <summary>有没有比 currentVersion 更新的版本。platform 不填 = Windows（老服务端也只认这个）。</summary>
    public async Task<ClientUpdate> CheckUpdateAsync(string currentVersion, CancellationToken ct, string? platform = null)
    {
        using var req = Authorized(HttpMethod.Get,
            $"api/v1/client/update?version={Uri.EscapeDataString(currentVersion)}{PlatformQuery(platform)}");
        using var resp = await SendAsync(req, ct);
        await EnsureOk(resp, ct);
        return await resp.Content.ReadFromJsonAsync<ClientUpdate>(cancellationToken: ct) ?? new();
    }

    /// <summary>
    /// 下载安装包。一两百 MB，所以边下边写，并通过 progress 回报进度（0~1）。
    /// </summary>
    public async Task DownloadUpdateAsync(string version, string destination,
                                          Action<double>? progress, CancellationToken ct, string? platform = null)
    {
        using var req = Authorized(HttpMethod.Get,
            $"api/v1/client/update/download?version={Uri.EscapeDataString(version)}{PlatformQuery(platform)}");
        using var resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ResponseTimeout, ct);
        await EnsureOk(resp, ct);

        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(destination);
        var buffer = new byte[128 * 1024];
        long done = 0;
        int read;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while ((read = await ReadIdleAsync(stream, buffer, idle, ct)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total > 0)
            {
                progress?.Invoke((double)done / total);
            }
        }
    }

    private static string PlatformQuery(string? platform) =>
        string.IsNullOrEmpty(platform) ? "" : "&platform=" + Uri.EscapeDataString(platform);

    public async Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = request.Scene,
            ["messages"] = OpenAiSerializer.ToMessages(request.Messages, request.InlineToolImages),
            ["stream"] = request.Stream,
        };
        if (!string.IsNullOrEmpty(request.ConversationId))
        {
            body["conversation_id"] = request.ConversationId;
        }
        if (request.Stream)
        {
            // 让模型在流的最后返回 token 用量（OpenAI 兼容接口通用参数，百炼、vLLM 均支持）
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }
        if (request.Tools is { Count: > 0 })
        {
            body["tools"] = request.Tools.DeepClone();
            body["tool_choice"] = "auto";
        }
        if (request.Temperature is { } t)
        {
            body["temperature"] = t;
        }
        if (request.MaxTokens is { } max)
        {
            body["max_tokens"] = max;
        }
        if (request.ModelId is { } modelId)
        {
            body["flyknit_model_id"] = modelId;
        }
        if (!string.IsNullOrEmpty(request.SubtaskId))
        {
            body["flyknit_subtask_id"] = request.SubtaskId;
        }
        if (!string.IsNullOrEmpty(request.Purpose))
        {
            body["flyknit_purpose"] = request.Purpose;
        }
        if (UsageSource.Current is { } source)
        {
            body["flyknit_source"] = source;
        }
        if (request.ExtraBody is not null)
        {
            foreach (var (key, value) in request.ExtraBody)
            {
                body[key] = value?.DeepClone();
            }
        }

        var json = body.ToJsonString();
        HttpResponseMessage resp;
        for (var attempt = 0; ; attempt++)
        {
            using var req = Authorized(HttpMethod.Post, "api/v1/chat/completions");
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(request.Stream ? "text/event-stream" : "application/json"));
            var canRetry = attempt < RetryDelays.Count;
            try
            {
                // 流式：服务端拿到上游响应头就回，等不到就是连接有问题；非流式要等模型整段答完才回
                resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, request.Stream ? ResponseTimeout : RequestTimeout, ct);
            }
            catch (HttpRequestException ex)
            {
                if (canRetry)
                {
                    await Task.Delay(RetryDelays[attempt], ct);
                    continue;
                }
                throw new GatewayException($"无法连接 Flyknit 服务器：{ex.Message}", null, ex) { IsNetworkError = true };
            }
            catch (GatewayException) when (canRetry)
            {
                // 连接超时（一个字都还没收到）：重发不会让模型的回答重复
                await Task.Delay(RetryDelays[attempt], ct);
                continue;
            }
            if (canRetry && await RetryAfterAsync(resp, attempt, ct) is { } wait)
            {
                resp.Dispose();
                await Task.Delay(wait, ct);
                continue;
            }
            break;
        }

        using (resp)
        {
            await EnsureOk(resp, ct);
            var model = resp.Headers.TryGetValues("X-Flyknit-Model", out var values) && values.FirstOrDefault() is { } raw
                ? Uri.UnescapeDataString(raw) // 服务端对中文模型名做了 URL 编码
                : null;
            var context = resp.Headers.TryGetValues("X-Flyknit-Context", out var ctxValues) && int.TryParse(ctxValues.FirstOrDefault(), out var len)
                ? len
                : 0;
            var sources = ParseSourcesHeader(resp);
            var masked = ParseMaskedHeader(resp);
            if (sources.Count > 0)
            {
                sink?.OnSources(sources);
            }
            if (masked.Count > 0 && !string.IsNullOrEmpty(request.ConversationId))
            {
                Masked?.Invoke(request.ConversationId, masked);
            }
            var acc = new SseAccumulator(sink);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);

            if (!request.Stream)
            {
                idle.CancelAfter(StreamIdleTimeout);
                string text;
                try
                {
                    text = await resp.Content.ReadAsStringAsync(idle.Token);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new GatewayException(TimeoutMessage, null, ex) { IsNetworkError = true, MidStream = true };
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    throw new GatewayException(BrokenMessage, null, ex) { IsNetworkError = true, MidStream = true };
                }
                try
                {
                    acc.FeedChunk(text);
                }
                catch (JsonException ex)
                {
                    throw new GatewayException(BrokenMessage, null, ex) { IsNetworkError = true, MidStream = true };
                }
                return acc.Build(model, context, sources, masked);
            }

            // 每读一行都重新计时：连接悄悄断掉（没有 FIN/RST）时不会一直挂着
            try
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (!acc.Done)
                {
                    idle.CancelAfter(StreamIdleTimeout);
                    var line = await reader.ReadLineAsync(idle.Token);
                    if (line is null)
                    {
                        break;
                    }
                    acc.FeedLine(line);
                }
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new GatewayException(TimeoutMessage, null, ex) { IsNetworkError = true, MidStream = true };
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException)
            {
                // HttpIOException 也是 IOException。包成 GatewayException，AgentLoop 才会保存已做完的步骤、按失败结束
                throw new GatewayException(BrokenMessage, null, ex) { IsNetworkError = true, MidStream = true };
            }
            // 既没有 [DONE] 也没有 finish_reason：流被截断了，不能把半截当成完整回答
            if (!acc.Done && acc.FinishReason is null)
            {
                throw new GatewayException(TruncatedMessage) { MidStream = true };
            }
            return acc.Build(model, context, sources, masked);
        }
    }

    /// <summary>
    /// 服务端把这次要发给模型的内容里的敏感信息换成了占位符（对话 id，各类型几处）。回答照常回来、任务不停，
    /// 界面据此给员工一条醒目提示。主对话、专家、子代理、团队成员的请求都带所属对话的 id，所以都会触发。
    /// 在收到响应头时（流开始前）触发；订阅方不能抛异常、不能阻塞。
    /// </summary>
    public event Action<string, IReadOnlyDictionary<string, int>>? Masked;

    /// <summary>X-Flyknit-Masked-Counts：URL 编码的 JSON，如 {"email":28}。解析不了就当没有（只影响提示，不影响回答）。</summary>
    internal static IReadOnlyDictionary<string, int> ParseMaskedHeader(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("X-Flyknit-Masked-Counts", out var values) || values.FirstOrDefault() is not { Length: > 0 } raw)
        {
            return ChatTurn.EmptyMasked;
        }
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, int>>(Uri.UnescapeDataString(raw));
            return map is null ? ChatTurn.EmptyMasked : map.Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        }
        catch (Exception ex) when (ex is JsonException or UriFormatException)
        {
            return ChatTurn.EmptyMasked;
        }
    }

    private static IReadOnlyList<WebSource> ParseSourcesHeader(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("X-Flyknit-Sources", out var values) || values.FirstOrDefault() is not { Length: > 0 } raw)
        {
            return Array.Empty<WebSource>();
        }
        try
        {
            var json = Uri.UnescapeDataString(raw);
            var list = JsonSerializer.Deserialize<List<WebSourceDto>>(json);
            if (list is null || list.Count == 0)
            {
                return Array.Empty<WebSource>();
            }
            return list.Select(s => new WebSource
            {
                Title = s.Title ?? "",
                Url = s.Url ?? "",
                Snippet = s.Snippet ?? "",
            }).ToList();
        }
        catch (Exception)
        {
            return Array.Empty<WebSource>();
        }
    }

    private sealed class WebSourceDto
    {
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("snippet")] public string? Snippet { get; set; }
    }

    /// <summary>文字转向量：POST api/v1/embeddings（OpenAI 兼容），模型由服务端的 embedding 场景决定。</summary>
    public async Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var input = new JsonArray();
        foreach (var t in texts)
        {
            input.Add(t);
        }
        using var req = Authorized(HttpMethod.Post, "api/v1/embeddings");
        req.Content = new StringContent(new JsonObject { ["model"] = "embedding", ["input"] = input }.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage resp;
        try
        {
            resp = await SendAsync(req, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new GatewayException($"无法连接 Flyknit 服务器：{ex.Message}", null, ex);
        }
        using (resp)
        {
            await EnsureOk(resp, ct);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var vectors = new float[texts.Count][];
            foreach (var item in root.GetProperty("data").EnumerateArray())
            {
                var index = item.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var n) ? n : Array.IndexOf(vectors, null);
                if (index < 0 || index >= vectors.Length)
                {
                    continue;
                }
                vectors[index] = item.GetProperty("embedding").EnumerateArray().Select(v => v.GetSingle()).ToArray();
            }
            if (vectors.Any(v => v is null))
            {
                throw new GatewayException("向量服务返回的条数不对");
            }
            // 优先用上游的模型名：管理员换了模型，旧向量就不能再用
            var model = root.TryGetProperty("model", out var m) && m.GetString() is { Length: > 0 } name
                ? name
                : resp.Headers.TryGetValues("X-Flyknit-Model", out var values) && values.FirstOrDefault() is { } raw ? Uri.UnescapeDataString(raw) : "embedding";
            return new EmbeddingResult(model, vectors);
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
        SendAsync(req, HttpCompletionOption.ResponseContentRead, RequestTimeout, ct);

    /// <summary>发请求，最多等 timeout（ResponseContentRead 时含读完响应体）。超时抛 GatewayException，调用方自己取消的照常抛 OperationCanceledException。</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, HttpCompletionOption option, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await _http.SendAsync(req, option, cts.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GatewayException(TimeoutMessage, null, ex) { IsNetworkError = true };
        }
    }

    /// <summary>下载时读一块：这么久一点数据都没收到就算超时。</summary>
    private async Task<int> ReadIdleAsync(Stream stream, byte[] buffer, CancellationTokenSource idle, CancellationToken ct)
    {
        idle.CancelAfter(StreamIdleTimeout);
        try
        {
            return await stream.ReadAsync(buffer, idle.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GatewayException(TimeoutMessage, null, ex) { IsNetworkError = true };
        }
    }

    private HttpRequestMessage Authorized(HttpMethod method, string path)
    {
        if (string.IsNullOrEmpty(_token))
        {
            throw new GatewayException("本机尚未注册到 Flyknit 服务器");
        }
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return req;
    }

    private static async Task EnsureOk(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }
        var code = (int)resp.StatusCode;
        string text;
        try
        {
            text = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            text = ""; // 错误体读不出来就只看状态码
        }
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            message = text;
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                // 数组、字符串之类的照原样给
            }
            else if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m))
            {
                message = m.GetString() ?? text;
            }
            else if (doc.RootElement.TryGetProperty("detail", out var detail))
            {
                message = detail.ValueKind == JsonValueKind.String ? detail.GetString() ?? text : detail.ToString();
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误体（比如 nginx 的 502 网页）：不往界面上塞 HTML，按状态码给一句短话
        }
        throw new GatewayException(string.IsNullOrWhiteSpace(message) ? StatusText(code) : message, code);
    }

    /// <summary>
    /// 模型请求遇到暂时性故障时的重试间隔：第 i 次重试前等 RetryDelays[i]，用完就把错误报给员工。
    /// 只在<b>还没收到任何回答</b>时重试（连不上、超时、502/503/504、非额度类的 429），
    /// 回答流到一半断掉的不重试——那时界面上已经显示了半段，重发会重复。
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3) };

    /// <summary>Retry-After 最多等这么久，再长就不等了直接报错（员工可以自己点重试）。</summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(10);

    /// <summary>这个错误响应值得重试就返回要等多久，否则 null（错误体已缓存，EnsureOk 还能再读）。</summary>
    internal static async Task<TimeSpan?> RetryAfterAsync(HttpResponseMessage resp, int attempt, IReadOnlyList<TimeSpan> delays, CancellationToken ct)
    {
        var code = (int)resp.StatusCode;
        if (resp.IsSuccessStatusCode || code is not (429 or 502 or 503 or 504))
        {
            return null;
        }
        if (code == 429)
        {
            // 今日额度用完（quota_exceeded）等多久都没用；只有「太频繁」才值得等一下
            string text;
            try
            {
                await resp.Content.LoadIntoBufferAsync();
                text = await resp.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                text = "";
            }
            if (text.Contains("quota_exceeded", StringComparison.Ordinal))
            {
                return null;
            }
        }
        var wait = delays[attempt];
        if (resp.Headers.RetryAfter is { } after)
        {
            var hinted = after.Delta ?? (after.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
            if (hinted is { } h)
            {
                if (h > MaxRetryAfter)
                {
                    return null;
                }
                wait = h > wait ? h : wait;
            }
        }
        return wait;
    }

    private Task<TimeSpan?> RetryAfterAsync(HttpResponseMessage resp, int attempt, CancellationToken ct) =>
        RetryAfterAsync(resp, attempt, RetryDelays, ct);

    /// <summary>服务端没给可读的错误说明时，按状态码说一句。</summary>
    internal static string StatusText(int code) => code switch
    {
        401 or 403 => $"服务器拒绝了请求（HTTP {code}）",
        404 => $"服务器上没有这个功能（HTTP {code}），可能需要升级服务端",
        413 => $"内容太大，服务器不接收（HTTP {code}）",
        429 => $"请求太频繁或已达用量上限（HTTP {code}），请稍后再试",
        502 or 503 or 504 => $"服务器暂时不可用（HTTP {code}），请稍后再试",
        >= 500 => $"服务器出错（HTTP {code}）",
        _ => $"请求失败（HTTP {code}）",
    };
}
