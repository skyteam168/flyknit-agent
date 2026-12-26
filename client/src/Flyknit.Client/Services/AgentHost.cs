using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Bridge;
using Flyknit.Client.Tools;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Context;
using Flyknit.Core.Gateway;
using Flyknit.Core.Memory;
using Flyknit.Core.Security;
using Flyknit.Core.Settings;
using Flyknit.Core.Skills;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;

namespace Flyknit.Client.Services;

/// <summary>界面事件的出口（由 WebBridge 实现）。</summary>
public interface IHostEvents
{
    void Post(object evt);
}

/// <summary>
/// 流式回答 / 思考的一小段字（chat.delta / chat.reasoning）。单独一个类型，界面桥可以把连着来的几段合成一条再推。
/// 属性名故意用小写：序列化出来和原来的匿名对象 { type, conversationId, text } 完全一样，
/// 按名字反射读事件的地方（ProgressTee）也照常能读。
/// </summary>
#pragma warning disable IDE1006 // 小写属性名是有意的
public sealed record StreamDelta(string type, string conversationId, string text);
#pragma warning restore IDE1006

/// <summary>
/// 客户端的核心编排：会话存储、Agent 循环、工具、策略、记忆、Skills、审计。
/// 与界面无关，界面通过 WebBridge 调用这里。
/// </summary>
public sealed partial class AgentHost : IDisposable
{
    /// <summary>发给模型的最大历史消息数（兜底；正常情况下由上下文压缩控制长度）。</summary>
    private const int HistoryWindow = 300;

    private readonly AppSettings _settings;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runs = new();
    private readonly Timer _configTimer;
    private readonly CancellationTokenSource _watchCts = new();
    private CommandPolicy _policy = CommandPolicy.Default();

    /// <summary>当前生效的命令与网络策略（每 10 分钟随配置刷新）。</summary>
    public CommandPolicy Policy => _policy;

    public FlyknitServerClient Server { get; }
    public ConversationStore Store { get; }

    /// <summary>录音纪要（Core/Meetings）：退出前看看是不是还在录</summary>
    public Flyknit.Core.Meetings.MeetingFeature? Meetings { get; private set; }

    /// <summary>语音对话（docs/voice-chat.md）：听员工说一句、转成文字交给界面；语音对话里的这一轮回答要口语、简短。</summary>
    public Flyknit.Core.Voice.VoiceFeature Voice { get; }

    /// <summary>员工在录音纪要页开关了「开会提醒」：App 据此起停检测</summary>
    public event Action<bool>? MeetingReminderChanged;

    public bool MeetingReminderOn => _settings.MeetingReminder;

    /// <summary>喊了唤醒词：App 把主窗口叫出来（界面收到 voice.wake 后打开语音对话）。可能在任意线程上触发。</summary>
    public event Action? VoiceWakeRequested;

    private Timer? _voiceWakeTimer;

    /// <summary>录音纪要的一句转写翻成 target：和划词翻译同一条路（翻译场景，服务端照常做数据保护）</summary>
    /// <summary>
    /// 手机录的会领回来后在后台出纪要：转写稿（开头就是整理要求）整段交给对话场景，和员工在电脑上点「整理纪要」同一句话。
    /// 经网关，数据保护、用量照常。
    /// </summary>
    private async Task<string> SummarizeMeetingAsync(string transcript, CancellationToken ct)
    {
        var request = new ChatRequest
        {
            Scene = Scenes.Chat,
            Stream = true,
            ConversationId = "meet-" + Guid.NewGuid().ToString("N"),
            Messages = new[] { Flyknit.Core.Chat.ChatMessage.User(transcript + "\n\n请按上面的要求整理这场会议的纪要。") },
        };
        var turn = await Server.CompleteAsync(request, null, ct);
        return Flyknit.Core.Translation.SelectionTranslation.StripThinking(turn.Content);
    }

    private async Task<string> TranslateMeetingLineAsync(string text, string target, CancellationToken ct)
    {
        var request = Flyknit.Core.Translation.SelectionTranslation.BuildRequest(text, target, target,
            "meet-" + Guid.NewGuid().ToString("N"));
        var turn = await Server.CompleteAsync(request, null, ct);
        return Flyknit.Core.Translation.SelectionTranslation.StripThinking(turn.Content);
    }

    /// <summary>任务账本：每件事从哪来、按什么授权、跑了几轮、用了多少 token（docs/c1-unified-tasks.md）。</summary>
    public Flyknit.Core.Tasks.TaskLedger Ledger { get; }
    public MemoryStore Memory { get; }
    public SkillCatalog Skills { get; }
    public SkillService SkillManager { get; }
    public ToolRegistry Tools { get; }

    /// <summary>MCP 连接器。和技能（Skills / SkillManager）各管各的，只在工具注册表里相遇，且工具名带 mcp__ 前缀。</summary>
    public McpService Mcp { get; }

    /// <summary>管理员发布的专家（本机缓存一份，没网也能打开专家对话）。</summary>
    public Flyknit.Core.Experts.ExpertCatalog Experts { get; }

    /// <summary>团队模式（功能模块：运行扩展 + 界面桥模块，见 docs/extension-architecture.md）。</summary>
    public Flyknit.Core.Teams.TeamFeature Teams { get; }

    /// <summary>
    /// 专家、子代理一个子任务最多用多少 token：安全中心「单个子任务 token 上限」（万），默认 40 万。
    /// 服务端子任务预算按同样的口径（缓存命中的输入打折）记，派遣时两边取小的。
    /// </summary>
    internal long SubtaskTokenCap() =>
        Math.Clamp(Security.Number(Flyknit.Core.Security.SecuritySettings.SubtaskTokenBudget, 40), 5, 500) * 10_000L;

    /// <summary>提示音：做完、要你处理、出错时各响一种（和系统通知分开，见 SoundService）。</summary>
    public SoundService Sounds { get; }

    /// <summary>消息通知（docs/notices.md）：铃铛、消息中心、正文里的媒体代理。</summary>
    public Flyknit.Core.Notices.NoticeFeature Notices { get; }

    /// <summary>效果排行（docs/run-outcomes.md）：每轮办事的结果和员工评价报给服务端。IT 打开后才上报。</summary>
    public Flyknit.Core.Outcomes.RunOutcomeFeature Outcomes { get; }

    /// <summary>演示一遍，AI 学会（docs/demonstrations.md）：录员工的操作，整理成技能 / 快捷指令草稿。安全中心打开后才能录。</summary>
    public Flyknit.Core.Demonstrations.DemonstrationFeature Demonstrations { get; }

    /// <summary>首页场景卡片（docs/home-scenes.md）：IT 配的「我想…」卡片和快捷按钮。</summary>
    public Flyknit.Core.Home.HomeSceneFeature HomeScenes { get; }

    /// <summary>个人周报、做完后的流程提示（docs/personal-insights.md），开关跟着服务端首页设置。</summary>
    public Flyknit.Core.Insights.InsightsFeature Insights { get; }

    public Flyknit.Core.Assets.AssetsFeature Assets { get; }

    /// <summary>品牌素材库（docs/brand-kits.md）：IT 配的 Logo、标准色、字体、规范，缓存在本机，办事时放进提示词。</summary>
    public Flyknit.Core.Brand.BrandLibrary Brand { get; }

    /// <summary>换电脑的迁移包（Core/Migration）：导出 / 导入对话、项目、定时任务。安全中心 data_migration 默认关。</summary>
    public Flyknit.Core.Migration.MigrationFeature Migration { get; }

    /// <summary>跨电脑同步（docs/roaming.md）。</summary>
    public Flyknit.Core.Roaming.RoamingFeature Roaming { get; }

    /// <summary>密码保管箱（IT 打开 password_vault 才有入口和代填工具）。</summary>
    public Flyknit.Core.Credentials.CredentialVault Vault { get; } =
        new(AppPaths.Credentials, new Flyknit.Core.Credentials.DpapiSecretProtector());

    private bool VaultEnabled => Security.On(SecuritySettings.PasswordVault, fallback: false);

    /// <summary>自动审核（权限菜单里的开关；IT 打开 auto_review 才能用）。</summary>
    public Flyknit.Core.Security.AutoReviewFeature AutoReview { get; private set; } = null!;

    /// <summary>分享对话（Core/Sharing，docs/conversation-share.md）：链接、附件、分享图片。</summary>
    public Flyknit.Core.Sharing.ShareFeature Shares { get; }

    /// <summary>运行环境包（docs/runtime-pack.md）：IT 上传的 Python / Node / Git，装到用户目录、加进命令的 PATH。</summary>
    public Flyknit.Core.Runtimes.RuntimeManager Runtimes { get; }

    /// <summary>AI 专用文件夹（员工标的、IT 允许时里面的普通操作不再逐个确认）。</summary>
    public Flyknit.Core.Security.TrustedFolderFeature TrustedFolders { get; }

    /// <summary>编码模式：右侧「代码」标签读写工作区文件（Core/Code/CodeFeature）。</summary>
    public Flyknit.Core.Code.CodeFeature Code { get; }

    /// <summary>左侧「项目」：项目清单（文件夹 + 目标 + 说明），见 Core/Projects。</summary>
    public Flyknit.Core.Projects.ProjectFeature Projects { get; }

    /// <summary>工作区快照（审计 S-04，安全中心 workspace_snapshots 默认关）：开发者工具的任务每轮开始前拍一张，侧面板「快照」里一键回去。</summary>
    public Flyknit.Core.Snapshots.WorkspaceSnapshotFeature Snapshots { get; }

    private readonly Flyknit.Core.Snapshots.WorkspaceSnapshots _snapshots;

    /// <summary>编码模式的语言服务（Core/Lsp）：补全、跳转、引用、报错；AI 的 code_diagnostics 等工具也用它。</summary>
    public Flyknit.Core.Lsp.LspFeature Lsp { get; }

    private Timer? _lspTimer;

    /// <summary>编码模式左边的「源代码管理」（Core/Git/SourceControl）。</summary>
    public Flyknit.Core.Git.SourceControlFeature SourceControl { get; }

    /// <summary>编码模式底部终端里员工自己的 PowerShell（Core/Terminal，开发者工具开着时可用）。</summary>
    public Flyknit.Core.Terminal.UserTerminalFeature UserTerminals { get; }

    /// <summary>功能模块注册的界面桥方法（界面桥先查这里，查不到再走自己的）。</summary>
    public Flyknit.Core.Hosting.BridgeModuleRegistry BridgeModules { get; }

    /// <summary>每轮办事开始前按顺序问一遍的运行扩展。</summary>
    private readonly Flyknit.Core.Agent.Extensions.RunExtensionPipeline<Flyknit.Core.Agent.Extensions.RunScope> _runExtensions;
    public AuditQueue Audit { get; }

    /// <summary>上报服务端的同时，把拦截与放行记录存一份在本机（用量与安全面板用）。</summary>
    private readonly RecordingAuditSink _auditSink;
    public ApprovalStore Approvals { get; }

    /// <summary>覆盖写之前留一份原文件。删除有回收站，覆盖写在这之前什么都没有。</summary>
    private Flyknit.Core.Tools.FileBackup _backup = new(AppPaths.Backups, warn: m => Log.Warn(m));

    /// <summary>安全中心每一项的值和锁状态，由服务端下发。</summary>
    public Flyknit.Core.Security.SecuritySettings Security { get; } = new();

    /// <summary>
    /// 把安全设置落到实处。界面上置灰只是提示，真正的管控要在这里生效。
    /// </summary>
    /// <summary>用户在安全中心改了可改的项之后，让它立刻生效。</summary>
    public void RefreshSecurity() => ApplySecurity();

    /// <summary>自动更新。下载在后台做完，安装只在能重启的那一刻发生。</summary>
    public UpdateService Updater { get; }

    private void ApplySecurity()
    {
        var quota = Security.Number(Flyknit.Core.Security.SecuritySettings.BackupQuotaMb, 512);
        _backup = new Flyknit.Core.Tools.FileBackup(AppPaths.Backups, quota * 1024L * 1024L, m => Log.Warn(m));
        if (Security.Get(Flyknit.Core.Security.SecuritySettings.Notifications) is { } notify)
        {
            _settings.EnableNotifications = notify.AsBool();
        }
        _settings.Save();
        RefreshKeepAwake(); // IT 可能刚关掉了锁屏运行
    }

    // ---------- 锁屏运行 ----------

    private readonly KeepAwakeService _keepAwake = new();
    private Timer? _keepAwakeTimer;

    public bool KeepAwakeAllowed => Security.On(Flyknit.Core.Security.SecuritySettings.KeepAwakeAllowed);
    public bool KeepScreenOnAllowed => Security.On(Flyknit.Core.Security.SecuritySettings.KeepScreenOn);

    /// <summary>按现在的设置、公司策略和有没有任务，决定要不要挡住睡眠。有任务开始/结束、策略变了、每分钟都会算一次。</summary>
    public void RefreshKeepAwake()
    {
        try
        {
            var now = DateTimeOffset.Now;
            var busy = _runs.Count > 0
                || Store.Schedules.List().Any(t => t.Enabled && t.NextRunAt is { } next && next <= now + KeepAwake.ScheduleLead);
            _keepAwake.Set(KeepAwake.Resolve(_settings.KeepAwakeMode, KeepAwakeAllowed, KeepScreenOnAllowed, busy));
        }
        catch (Exception ex)
        {
            Log.Warn("更新锁屏运行状态失败", ex);
        }
    }

    // ---------- 个性化 ----------

    /// <summary>现在选的语气预设（还没选过时按 soul.md 有没有被改过推断）。</summary>
    public string PersonaKey => Personas.Infer(_settings.Persona, Memory.Read(MemoryStore.SoulFile));

    public bool PlayfulPersonasAllowed => Security.On(Flyknit.Core.Security.SecuritySettings.PersonaPlayful);
    public bool CustomPersonaAllowed => Security.On(Flyknit.Core.Security.SecuritySettings.PersonaCustom);

    /// <summary>放进提示词的语气、称呼、名字（已按公司策略换算）。</summary>
    private (string Tone, string CallName, string AssistantName) PersonaForPrompt()
    {
        var soul = Memory.Read(MemoryStore.SoulFile);
        var key = Personas.Effective(Personas.Infer(_settings.Persona, soul), PlayfulPersonasAllowed, CustomPersonaAllowed);
        return (Personas.ToneText(key, soul), Personas.CleanName(_settings.UserCallName),
            CustomPersonaAllowed ? Personas.CleanName(_settings.AssistantName) : "");
    }

    /// <summary>
    /// 实际要放的提示音的音色（none 或 SoundThemes 里的一种）。安全项「通知提示音」管开关（IT 可以统一静音），
    /// 本机设置记住选的是哪种音色；服务端没下发这一项时只看本机设置。
    /// </summary>
    public string NotificationSoundChoice()
    {
        var chosen = Flyknit.Core.Notices.SoundThemes.Normalize(_settings.NotificationSound);
        if (Security.Get(Flyknit.Core.Security.SecuritySettings.NotificationSound) is not { } item)
        {
            return chosen;
        }
        return !item.AsBool(false) ? "none" : chosen == "none" ? "soft" : chosen;
    }
    public EpisodeStore Episodes { get; }

    /// <summary>学习技能的使用记录与生命周期（候选 → 启用 → 退役）。</summary>
    public Flyknit.Core.Skills.LearnedSkills LearnedSkillLedger { get; }

    /// <summary>资料库：对话里上传的文件、截图、AI 产出，以及在资料库里新建的东西。</summary>
    public LibraryService Library { get; }
    public ScheduleRunner Scheduler { get; }

    /// <summary>
    /// 代理设置改了之后换一个 HttpClient。
    /// HttpClientHandler 的代理在创建后不能改，所以只能重建；
    /// 换的是 FlyknitServerClient 内部那个客户端，上层拿到的还是同一个实例，不用重启。
    /// </summary>
    public void ApplyProxy()
    {
        try
        {
            Server.ReplaceHttpClient(ProxyFactory.CreateHttpClient(_settings));
            Mcp.ApplyProxy();
            Log.Info($"网络代理已切换为 {_settings.ProxyMode}");
            _ = RefreshConfigAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("切换网络代理失败", ex);
        }
    }

    /// <summary>测试能不能连上服务端，用来验证代理设置。</summary>
    public async Task<(bool Ok, string Message)> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            await Server.GetConfigAsync(ct);
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>界面就绪后由 WebBridge 挂上，定时任务用它推送事件和请求确认。</summary>
    public IHostEvents? Events { get; private set; }
    public IConfirmationHandler? Confirm { get; private set; }

    /// <summary>界面上的选项提问（ask_user）。界面没挂上之前没有。</summary>
    public Flyknit.Core.Tools.IQuestionHandler? Questions { get; private set; }

    private Flyknit.Core.Tools.AskUserTool? _askUser;

    public string UiLanguage => _settings.ResolveUiLanguage();

    private async Task ReconcileVoiceWakeAsync()
    {
        try
        {
            await Voice.ReconcileWakeAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("唤醒词状态核对失败", ex);
        }
    }

    /// <summary>界面（WebBridge）准备好之后调用一次。</summary>
    public void AttachUi(IHostEvents events, IConfirmationHandler confirm)
    {
        Events = events;
        Confirm = confirm;
        Questions = confirm as Flyknit.Core.Tools.IQuestionHandler;
        Inbox.Changed -= PostPending;
        Inbox.Changed += PostPending;
    }

    /// <summary>待发的插话、排队的话有变化：界面上输入框上方那一排跟着变。</summary>
    private void PostPending(string conversationId) =>
        Events?.Post(new { type = "chat.pending", conversationId, items = PendingDto(Inbox.List(conversationId)) });

    /// <summary>
    /// 这一轮能不能用选项向员工提问：只有员工看着的办事对话才有（定时任务、派出去的专家走别的路，没人回答）。
    /// 同一个工具实例跨轮共用，「一轮最多问一次」按运行 ID 计。
    /// </summary>
    private Flyknit.Core.Tools.AskUserTool? AskUserFor(Conversation conv)
    {
        // 钉钉远程发来的：人不在电脑前，弹出的问题卡片没人答，会白等半小时
        if (conv.Mode != ConversationMode.Agent || Questions is null || _remoteRuns.ContainsKey(conv.Id)
            || !Security.On(Flyknit.Core.Security.SecuritySettings.AskUser, fallback: true))
        {
            return null;
        }
        return _askUser ??= new Flyknit.Core.Tools.AskUserTool(Questions);
    }

    /// <summary>复盘沉淀出的技能放在个人技能目录下的 learned 子目录。</summary>
    public static string LearnedSkills => AppPaths.LearnedSkills;

    /// <summary>最近一次得知的模型上下文长度。</summary>
    private int _contextLength;

    public bool Connected { get; private set; }
    public string ServerMessage { get; private set; } = "";
    /// <summary>员工端是怎么装的（managed / setup / portable），「关于」页和心跳上报用。</summary>
#if MACOS
    /// <summary>Mac 版：不自动升级（见 UpdateService.Start），后台和设置里单独显示。</summary>
    public const string CurrentInstallKind = "mac";
#else
    public static string CurrentInstallKind => Flyknit.Core.Setup.InstallKind.Detect(
        UpdateService.InstallDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        UpdateService.Managed);
#endif

    public string ModelName { get; private set; } = "";

    /// <summary>后台填的台账：这台电脑的使用者实名与所属部门。界面上显示。</summary>
    public string Owner { get; private set; } = "";
    public string Department { get; private set; } = "";
    /// <summary>后台联网搜索已就绪；界面据此显示「联网」开关。</summary>
    public bool WebSearchEnabled { get; private set; }

    /// <summary>服务端配置版本号，长轮询用它判断配置有没有变。</summary>
    private int _configRevision;

    public event Action? StatusChanged;

    /// <summary>
    /// 本机的注册信息服务端不认了，需要重新注册。
    ///
    /// 只在 401 时触发，403 不触发——403 是管理员停用了这台机器，
    /// 要是停用后重启一下就能自己重新注册，那这个开关等于没有。
    /// </summary>
    public event Action? ReregistrationRequired;

    /// <summary>员工在设置里点了「退出登录」，服务端那边已经处理过。App 清掉本机令牌后重启到登录窗口。</summary>
    public event Action? LogoutRequested;

    /// <summary>
    /// 退出登录：先请服务端作废令牌（连不上也照样退——本机令牌清掉就登不回来了，
    /// 服务端那条记录只是成了一台不再上线的旧设备），再交给 App 重启到登录窗口。
    /// </summary>
    public async Task LogoutAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await Server.LogoutAsync(cts.Token);
        }
        catch (Exception ex)
        {
            Log.Warn("通知服务端退出登录失败（本机照样退出）", ex);
        }
        Log.Info("员工退出登录");
        LogoutRequested?.Invoke();
    }

    /// <summary>「重启升级」：更新器已经起来了，App 收拾干净后退出（不能只关窗口，进程在代理就换不了文件）。</summary>
    public event Action? ExitRequested;

    public void RequestExit() => ExitRequested?.Invoke();

    /// <summary>有运行中的任务或等待确认时变化，悬浮球据此显示状态。</summary>
    public event Action<int>? ActiveRunsChanged;

    /// <summary>技能目录发生变化（安装、卸载、手动拷入）。</summary>
    public event Action? SkillsChanged;

    public AgentHost(AppSettings settings)
    {
        _settings = settings;
        // 上次留下的落盘工具结果：超过 7 天的清掉（后台做，不拖慢启动）
        _ = Task.Run(() => ToolOutputSpill.Prune(ToolOutputRoot));
        Server = new FlyknitServerClient(ProxyFactory.CreateHttpClient(settings), settings.ServerUrl, settings.DeviceToken);
        // 数据保护提示（web features/privacy）：主对话、专家、子代理、团队成员发的请求都带所属对话的 id，
        // 在网关这一层统一发，不用每种子任务的观察者各接一遍。只有类型和数量
        Server.Masked += (conversationId, counts) => Events?.Post(new { type = "privacy.masked", conversationId, counts });
        Store = new ConversationStore(AppPaths.Database);
        // 任务账本（VNext 第 1 期）：上次没收尾的任务标成中断，升级前没跑完的对话补成任务
        Ledger = new Flyknit.Core.Tasks.TaskLedger(Store.Tasks, (what, ex) => Log.Warn(what, ex));
        Ledger.RecoverAfterRestart();
        RecoverSplits(); // 上次拆开、还没轮到的几件：记成停止（C2，docs/c2-router.md）
        StartWorktreeCleanup(); // 拆开的几件用过的独立工作副本：PR 结束或 7 天没动静后清掉（C4）
        // 记忆条目和会话放在同一个数据库里（数据目录），md 文件仍在记忆目录，可以直接编辑
        Memory = new MemoryStore(AppPaths.Memory, AppPaths.Database);
        Memory.SensitiveRejected += (kind, findings) => Log.Warn($"一条{MemoryStore.HeaderOf(kind)}含{string.Join("、", findings)}，没有记入记忆");
        // 服务端配了向量模型（embedding 场景）时，按意思也能找回记忆；没配就只按字面匹配
        Memory.Semantic = new SemanticIndex(Memory, Server);
        Skills = new SkillCatalog()
            // 机器级目录优先：IT 统一预装的技能对所有 Windows 用户可见
            .AddRoot(AppPaths.MachineSkills, SkillSource.Organization)
            .AddRoot(AppPaths.OrgSkills, SkillSource.Organization)
            .AddRoot(AppPaths.LearnedSkills, SkillSource.Learned)
            .AddRoot(AppPaths.Skills);
        SkillManager = new SkillService(Skills, settings, Server, () => _policy);
#if MACOS
        // Mac 版 open_app：.command / .pkg / 终端这类打开就会执行代码或改系统，规则单独分级（Core MacLaunchRisk）
        Tools = ToolRegistry.CreateDefault().Add(new MacOpenAppTool(() => _settings.AppAliases));
#else
        Tools = ToolRegistry.CreateDefault().Add(new OpenAppTool(() => _settings.AppAliases));
#endif
        Audit = new AuditQueue(Server);
        _auditSink = new RecordingAuditSink(Audit, Store);
        Approvals = new ApprovalStore(AppPaths.ApprovalRules);
        // 启动时清一次，免得上次退出前超了上限一直留着
        _ = Task.Run(() => _backup.Trim());
        // 历史任务和记忆条目在同一个库里：教训只存一份，按 ID 引用
        Episodes = new EpisodeStore(AppPaths.Memory, AppPaths.Database);
        LearnedSkillLedger = new Flyknit.Core.Skills.LearnedSkills(AppPaths.LearnedSkills, AppPaths.Database);
        Library = new LibraryService(AppPaths.Database);
        // 上次退出时还没跑完的专家子任务：如实标成失败，不假装还在跑
        _ = Task.Run(RecoverInterruptedSubtasksAsync);
        Scheduler = new ScheduleRunner(this);
        RunFinished += Scheduler.OnRunFinished;
        Updater = new UpdateService(Server, typeof(AgentHost).Assembly.GetName().Version?.ToString(3) ?? "0.1.0");
        Mcp = new McpService(settings, Server, Tools, typeof(AgentHost).Assembly.GetName().Version?.ToString(3) ?? "0.1.0");
        Experts = new Flyknit.Core.Experts.ExpertCatalog(Path.Combine(AppPaths.Root, "experts.json"));
        // 编码模式的文件读写和编辑器状态：下面的运行扩展要用，先建好
        // 语言服务：IT 装在 PATH 或 C:\ProgramData\FlyknitBuddy\lsp；员工信任了的项目才启动；空闲 10 分钟关掉
        Lsp = new Flyknit.Core.Lsp.LspFeature(
            new Flyknit.Core.Lsp.LspHub(new Flyknit.Core.Lsp.LspCatalog(Flyknit.Core.Lsp.LspCatalog.DefaultMachineDir),
                new Flyknit.Core.Lsp.LspTrust(Path.Combine(AppPaths.Root, "lsp-trust.json")),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flyknit", "lsp"),
                message => Log.Info(message)),
            WorkspaceOf, () => Security.On(SecuritySettings.DeveloperTools, fallback: false), message => Log.Info(message));
        _lspTimer = new Timer(_ => _ = Lsp.Hub.SweepAsync(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
        SourceControl = new Flyknit.Core.Git.SourceControlFeature(WorkspaceOf, () => Security.On(SecuritySettings.DeveloperTools, fallback: false), message => Log.Info(message))
        {
            SuggestMessage = SuggestCommitMessageAsync,
        };
        Projects = new Flyknit.Core.Projects.ProjectFeature(new Flyknit.Core.Projects.ProjectStore(Path.Combine(AppPaths.Root, "projects.json")), message => Log.Info(message));
        _snapshots = new Flyknit.Core.Snapshots.WorkspaceSnapshots(Path.Combine(AppPaths.Root, "snapshots"), message => Log.Info(message));
        Snapshots = new Flyknit.Core.Snapshots.WorkspaceSnapshotFeature(_snapshots, Security);
        Code = new Flyknit.Core.Code.CodeFeature(WorkspaceOf, message => Log.Info(message)) { Summarize = HandoffSummaryAsync, Exists = id => Store.Get(id) is not null };
        Runtimes = new Flyknit.Core.Runtimes.RuntimeManager(Flyknit.Core.Runtimes.RuntimeManager.DefaultRoot(), async (url, dest, ct) =>
        {
            var r = await Server.DownloadShareFileAsync(url, dest, ct);
            return r.Ok ? null : (r.Error.Length > 0 ? r.Error : $"HTTP {r.Status}");
        }, Log.Info);
        // 上次装好的先用起来（不联网）；服务端的新清单到了再同步
        Runtimes.LoadInstalled();
        // 语音对话：每句开一个麦克风、一条转写连接（purpose=voice，服务端按 voice_chat 开关放行）；正在录会时不开始
        Voice = new Flyknit.Core.Voice.VoiceFeature(
            // 语音对话的麦克风先用 Windows 自带的回声消除（减掉扬声器里 AI 念的声音），用不了再用普通麦克风
            () => (Flyknit.Core.Meetings.IAudioSource?)Audio.AecMicAudioSource.TryCreate() ?? Audio.MicAudioSource.TryCreate(),
            () => new Flyknit.Core.Meetings.ServerRealtimeTranscriber(ct => Server.ConnectRealtimeSpeechAsync(ct, "voice")),
            ct => Server.GetVoiceStatusAsync(ct),
            evt => Events?.Post(evt),
            () => Meetings?.Recording == true ? "正在录音纪要，麦克风被占用" : null,
            extras: new Flyknit.Core.Voice.VoiceExtras
            {
                // 第二期：说话打断要录扬声器的声音来分辨回声；唤醒词用 Windows 自带的离线识别（声音不出这台电脑）
                Loopback = Audio.LoopbackAudioSource.TryCreate,
                WakeSpotter = () => new Audio.WindowsWakeWordSpotter(),
                WakeAllowed = () => Security.On(Flyknit.Core.Security.SecuritySettings.VoiceChat, fallback: false)
                    && Security.On(Flyknit.Core.Security.SecuritySettings.VoiceWakeWord, fallback: false),
                ConfirmAllowed = () => Security.On(Flyknit.Core.Security.SecuritySettings.VoiceConfirm, fallback: false),
                // 语音确认：找界面上那张确认卡片对应的请求；回答和点按钮一样交回给等着的那一步
                // 经 ResolveConfirm 交回：和系统通知上点按钮一样，界面上的卡片跟着更新
                FindConfirm = id => Confirm is Bridge.WebBridge web && web.FindConfirm(id) is { Request: { } request } pending
                    ? new Flyknit.Core.Voice.VoiceConfirmTarget(pending.ConversationId, request, choice => web.ResolveConfirm(id, choice))
                    : null,
                Audit = entry => _auditSink.Record(entry),
                Prefs = () => new Flyknit.Core.Voice.VoicePrefs(_settings.VoiceWake, _settings.VoiceBargeIn),
                SavePrefs = prefs =>
                {
                    _settings.VoiceWake = prefs.Wake;
                    _settings.VoiceBargeIn = prefs.BargeIn;
                    _settings.Save();
                },
                Language = () => UiLanguage,
                OnWake = () => VoiceWakeRequested?.Invoke(),
                Log = message => Log.Info(message),
            });
        // 唤醒词跟着安全中心开关、录音纪要状态走：隔几秒核对一次（没开时什么都不做）
        _voiceWakeTimer = new Timer(_ => _ = ReconcileVoiceWakeAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3));
        // 功能模块（docs/extension-architecture.md）：底座只认扩展点，团队、派遣专家、子代理都从这里接进来。
        // 注册顺序就是出场顺序；互斥由各扩展自己声明（团队出场时派遣专家、子代理不出场）
        Teams = new Flyknit.Core.Teams.TeamFeature(Security, Server, id => Experts.Get(id), () => Dispatcher, message => Log.Warn(message),
            new Flyknit.Core.Teams.SqliteTeamRunStore(Store.ConnectionFactory), id => Store.GetSubtask(id));
        Brand = new Flyknit.Core.Brand.BrandLibrary(Server, Path.Combine(AppPaths.Root, "brand"), message => Log.Warn(message));
        _runExtensions = new Flyknit.Core.Agent.Extensions.RunExtensionPipeline<Flyknit.Core.Agent.Extensions.RunScope>(
            new Flyknit.Core.Agent.Extensions.IRunExtension<Flyknit.Core.Agent.Extensions.RunScope>[]
            {
                Teams,
                // 语音对话：浮层开着的那个对话，这一轮回答要口语、简短（只加提示词，不加工具、不改权限）
                Voice,
                // 编码模式：员工正在看的项目、文件、位置 + 项目概况，放进本轮参考资料（Core/Code/EditorContext）
                new Flyknit.Core.Code.EditorContextRunExtension(Code.Editors, Code.Handoffs),
                // 项目：任务在某个项目的文件夹里时，第一次发消息带上项目目标和说明（Core/Projects）
                new Flyknit.Core.Projects.ProjectRunExtension(Projects.Store, Security),
                // 工作区快照：开发者工具的任务每轮开始前拍一张（Core/Snapshots，默认关）
                new Flyknit.Core.Snapshots.WorkspaceSnapshotRunExtension(_snapshots, Security),
                // 语言服务工具（code_diagnostics / go_to_definition / find_references / document_symbols）：开发者工具 + 信任的项目 + 装了语言服务
                new Flyknit.Core.Lsp.LspRunExtension(Lsp.Hub, () => Security.On(SecuritySettings.DeveloperTools, fallback: false)),
                // AI 浏览器（browser_* 工具 + 用法说明）：办事对话 + IT 打开「浏览器操作」+ 界面就绪（Core/Browser）
                new Flyknit.Core.Browser.BrowserRunExtension(conv => BrowserFor(conv) is not null),
                // 后台命令（shell_output / shell_stop + 用法说明）：IT 打开「后台命令」+ 办事对话 + 有 run_shell（Core/Terminal）
                new Flyknit.Core.Terminal.TerminalRunExtension(() => Security.On(SecuritySettings.BackgroundCommands, fallback: false), () => Tools.Get("run_shell")),
                // 开发者工具（grep、multi_edit、git_*、PR 工具 + 开发说明）：IT 打开「开发者工具」+ 办事对话；这一轮的 code 场景由宿主定（Core/Tools）
                new Flyknit.Core.Tools.DeveloperToolsRunExtension(() => Security, PullRequestTools),
                // 电脑操作（desktop_* 工具，UI Automation）：IT 打开「电脑操作」+ 办事对话；能操作哪些程序看命令策略 desktop_apps
                new Flyknit.Core.Desktop.DesktopRunExtension(() => DesktopEnabled, DesktopFor, DesktopOptionsNow, () => DesktopGuideEnabled,
                    () => DesktopVisionEnabled, (capture, conversationId, token) => Flyknit.Core.Desktop.DesktopVision.AskAsync(Server, capture, conversationId, token)),
                // 一句话办：语音对话里很短的「打开 ERP / 点保存 / 往下翻」不问模型直接给出工具调用，照样过全部闸门（docs/voice-chat.md 第三期）
                new Flyknit.Core.Voice.VoiceQuickCommandExtension(() => Voice.ActiveConversation, DesktopFor),
                // 密码保管箱：员工存过的账号按名字代填（browser_fill_credential / desktop_fill_credential），密码不经过模型（Core/Credentials）
                new Flyknit.Core.Credentials.CredentialRunExtension(() => VaultEnabled, () => Vault,
                    conv => DesktopEnabled ? DesktopFor(conv) : null, DesktopOptionsNow),
                // 运行环境包：告诉模型这台电脑有哪些 Python / Node / Git（Core/Runtimes）
                new Flyknit.Core.Runtimes.RuntimeRunExtension(Runtimes),
                // 出图：generate_image（服务端生图模型）+ render_image（本机 HTML 排版成 PNG）（Core/Images）
                new Flyknit.Core.Images.ImageRunExtension(() => _imageStatus, Server.SendShareAsync, _imageRenderer, Brand.DataUri),
                // 生成 Word / Excel / PPT：create_document（Core/Documents，自带写入器，不靠 Office / Python）
#if MACOS
                // Mac 上装了 Keynote / Pages / Numbers：能读 iWork 文件，多一个 convert_document（交给 App 转格式）
                new Flyknit.Core.Documents.OfficeDocumentsRunExtension(MacIWorkConverter.CreateIfAvailable()),
#else
                new Flyknit.Core.Documents.OfficeDocumentsRunExtension(),
#endif
                // 品牌素材库：IT 打开并配了素材时，把颜色、字体、规范、Logo 放进提示词（Core/Brand）
                new Flyknit.Core.Brand.BrandRunExtension(Brand),
                new Flyknit.Core.Experts.Delegation.DelegationRunExtension(DelegationEnabled, () => Experts.All, () => Dispatcher),
                new Flyknit.Core.Agent.SubAgents.SubAgentRunExtension(Security,
                    scope => new Flyknit.Core.Agent.SubAgents.SubAgentRunner(Server, scope.Confirm, () => AgentOptionsFor(scope.Conversation), _auditSink, Approvals, Store, DelegationEvents,
                            new Flyknit.Core.Agent.SubAgents.SubAgentLimits { MaxTokensSetting = SubtaskTokenCap })
                        .WithTraceSerializer((trace, stop) => Bridge.TraceDto.Serialize(trace, stop))
                        // 跑完报服务端登记（审计 A-03）：只有数字，服务端按这台电脑的「子代理」开关决定收不收
                        .WithRegistry(Server, message => Log.Warn(message)),
                    ChatExtraBody,
                    // 子代理能选的模型：和员工在输入框里能选的同一批（后台启用的），再去掉不能调用工具的；服务端还会再查是否启用
                    () => (_models ?? new List<ClientModel>()).Where(m => m.SupportsTools)
                        .Select(m => new Flyknit.Core.Agent.SubAgents.SubAgentModel(m.Id, m.Name, m.Model)).ToList(),
                    message => Log.Warn(message)),
                // 计划模式 / 预演的说明：只读一轮（RunScope.ReadOnlyRun）才出场，放在最后，说明排在提示词末尾（Core/Agent）
                new Flyknit.Core.Agent.PlanModeRunExtension(conv => RehearsalOn(conv.Id)),
            },
            (extensionId, ex) => Log.Warn($"运行扩展 {extensionId} 准备失败，这一轮不出场", ex));
        Sounds = new SoundService(NotificationSoundChoice, cue => cue switch
        {
            Flyknit.Core.Notices.SoundCue.Done => _settings.SoundOnDone,
            Flyknit.Core.Notices.SoundCue.Attention => _settings.SoundOnAttention,
            _ => _settings.SoundOnFailed,
        });
        Notices = new Flyknit.Core.Notices.NoticeFeature(Server, evt => Events?.Post(evt), message => Log.Warn(message));
        Outcomes = new Flyknit.Core.Outcomes.RunOutcomeFeature(Server, message => Log.Warn(message));
        Demonstrations = CreateDemonstrations();
        HomeScenes = new Flyknit.Core.Home.HomeSceneFeature(Server, evt => Events?.Post(evt), message => Log.Warn(message));
        Insights = new Flyknit.Core.Insights.InsightsFeature(Store.ConnectionFactory,
            () => new Flyknit.Core.Insights.InsightsSwitches(HomeScenes.Last.WeeklyReport, HomeScenes.Last.WorkflowHints));
        // 「我的」页面里的模板（docs/personal-assets.md）：IT 在首页场景里打开「个人资产」才有
        Assets = new Flyknit.Core.Assets.AssetsFeature(
            new Flyknit.Core.Assets.TemplateStore(Store.ConnectionFactory, Library.Store),
            () => HomeScenes.Last.PersonalAssets);
        Migration = new Flyknit.Core.Migration.MigrationFeature(Store.ConnectionFactory, Projects.Store,
            () => Security.On(Flyknit.Core.Security.SecuritySettings.DataMigration, fallback: false),
            Path.Combine(AppPaths.Root, "migration-history.json"))
        {
            Workspaces = () => _settings.Workspaces.ToList(),
            // 工作区：这台电脑上有这个文件夹才加（换电脑后盘符、路径可能不一样）
            AddWorkspace = ws =>
            {
                if (!Directory.Exists(ws) || _settings.Workspaces.Exists(x => x.Equals(ws.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
                _settings.AddWorkspace(ws);
                _settings.Save();
                return true;
            },
            Audit = RecordMigration,
            // 我的快捷指令、模板、AI 学会的技能一起带走（docs/personal-assets.md）
            CollectAssets = () => Flyknit.Core.Assets.AssetsBundles.Collect(CommandStore, AppPaths.LearnedSkills, Assets.Templates, Library.Store),
            ImportAssets = bundle =>
            {
                var added = Flyknit.Core.Assets.AssetsBundles.Import(bundle, CommandStore, AppPaths.LearnedSkills, Assets.Templates, Library.Store,
                    Path.Combine(AppPaths.Temp, "migration-templates"));
                if (added.Skills > 0)
                {
                    SkillManager.Refresh();
                }
                return added;
            },
        };
        Roaming = CreateRoaming();
        TrustedFolders = new Flyknit.Core.Security.TrustedFolderFeature(
            new Flyknit.Core.Security.TrustedFolders(Path.Combine(AppPaths.Root, "trusted-folders.json")),
            () => Security.On(Flyknit.Core.Security.SecuritySettings.TrustedFolders, fallback: false),
            message => Log.Info(message));
        UserTerminals = new Flyknit.Core.Terminal.UserTerminalFeature(
            WorkspaceOf,
            () => (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && Security.On(Flyknit.Core.Security.SecuritySettings.DeveloperTools, fallback: false),
            evt => Events?.Post(evt),
            message => Log.Info(message))
        {
            WriteRun = WriteTerminalRun,
            ResizeRun = ResizeTerminalRun,
        };
        Shares = new Flyknit.Core.Sharing.ShareFeature(Server, Store);
        var meetingStore = new Flyknit.Core.Meetings.MeetingStore(AppPaths.Meetings);
        BridgeModules = new Flyknit.Core.Hosting.BridgeModuleRegistry().Register(Teams).Register(Notices).Register(Outcomes).Register(Demonstrations).Register(HomeScenes).Register(Insights).Register(Assets).Register(Code).Register(UserTerminals).Register(Projects).Register(Snapshots).Register(SourceControl).Register(Lsp).Register(TrustedFolders).Register(Migration).Register(Roaming)
            .Register(new Flyknit.Core.Credentials.CredentialVaultFeature(() => VaultEnabled, Vault))
            .Register(AutoReview = new Flyknit.Core.Security.AutoReviewFeature(
                () => Security.On(SecuritySettings.AutoReview, fallback: false),
                () => _settings.AutoReview,
                on => { _settings.AutoReview = on; _settings.Save(); }))
            .Register(Shares).Register(new Flyknit.Core.Dlp.DlpFeature(Server.SendShareAsync))
            .Register(new Flyknit.Core.Speech.ReadAloudFeature(Server))
            .Register(Voice)
            .Register(new Flyknit.Core.Search.SearchFeature(() => Store))
            // 员工自己添加连接器（docs/user-connectors.md）：转给服务端，存好后刷新连接器列表；删除时先忘掉本机存的密钥
            .Register(new Flyknit.Core.Mcp.McpUserConnectorFeature(
                new Flyknit.Core.Mcp.McpUserConnectorFeature.ServerCalls(
                    Server.GetMyConnectorsAsync, Server.SaveMyConnectorAsync, Server.DeleteMyConnectorAsync,
                    Server.SearchMcpRegistryAsync, Server.GetMcpRegistryDraftAsync),
                () => Security.On(SecuritySettings.UserConnectors, fallback: false),
                async _ => await Mcp.ListAsync(refresh: true),
                async id => await Mcp.DisconnectAsync(id, forget: true)))
            .Register(Meetings = new Flyknit.Core.Meetings.MeetingFeature(
                meetingStore,
                Audio.MicAudioSource.TryCreate,
                Audio.LoopbackAudioSource.TryCreate,
                () => new Flyknit.Core.Meetings.ServerRealtimeTranscriber(ct => Server.ConnectRealtimeSpeechAsync(ct)),
                ct => Server.GetMeetingStatusAsync(ct),
                evt => Events?.Post(evt),
                TranslateMeetingLineAsync,
                () => _settings.MeetingReminder,
                on =>
                {
                    _settings.MeetingReminder = on;
                    _settings.Save();
                    MeetingReminderChanged?.Invoke(on);
                }));
        // 手机录音纪要：通道长轮询说有转好的会时来领，存成本机的一场，后台整理纪要回传手机
        Meetings!.Phone = new Flyknit.Core.Meetings.PhoneMeetingImporter(meetingStore, Server, SummarizeMeetingAsync, evt => Events?.Post(evt));
        _configTimer = new Timer(_ => _ = RefreshConfigAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public async Task InitializeAsync()
    {
        // 自动更新最先起：后面哪一步出错（库坏了、目录建不了），修复版本照样送得到
        Updater.Start();
        Memory.EnsureDefaults();
        Library.Initialize(Store);
        _settings.EnsureWorkspaces();
        Directory.CreateDirectory(AppPaths.Skills);
        Directory.CreateDirectory(AppPaths.OrgSkills);
        Directory.CreateDirectory(AppPaths.LearnedSkills);
        SkillManager.Refresh();
        Skills.Changed += () => SkillsChanged?.Invoke();
        Skills.StartWatching();
        _ = Task.Run(RetireDuplicateSkillsOnce);
        await Task.Run(() => Store.PurgeExpired());
        // 服务器连不上时拉配置要等到超时（15 秒）：最多等 3 秒就让窗口先出来，剩下的在后台继续，
        // 拉到了会通过 StatusChanged 刷新界面。任务开始前会等这一次拉完，安全策略不会漏掉
        _initialConfig = RefreshConfigAsync();
        await Task.WhenAny(_initialConfig, Task.Delay(TimeSpan.FromSeconds(3)));
        Scheduler.Start();
        // 锁屏运行：任务开始、结束时重新算；每分钟再算一次（定时任务快到点时提前挡住睡眠）
        ActiveRunsChanged += _ => RefreshKeepAwake();
        _keepAwakeTimer = new Timer(_ => RefreshKeepAwake(), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        // 把上次连着的 MCP 连接器连回来。放后台：哪家连不上都不该拖慢启动
        _ = Task.Run(Mcp.StartAsync);
        // 长轮询监听配置变更，IT 一改安全中心/策略就近乎即时拉取生效
        _ = Task.Run(ConfigWatchLoopAsync);
        // 盯着的 PR：每分钟看一眼有没有到点要查的（每个 PR 默认 50 分钟查一次）
        StartPrWatching();
        // 对话删了、沙箱关了的容器：删掉，免得一直占磁盘
        _ = Task.Run(CleanupSandboxesAsync);
    }

    /// <summary>启动时那一次拉配置。WhenAny 不会抛异常，只是等它结束。</summary>
    private Task _initialConfig = Task.CompletedTask;

    /// <summary>长轮询监听服务端配置版本号，一变就立刻重新拉取配置（安全策略即时生效）。</summary>
    private async Task ConfigWatchLoopAsync()
    {
        var token = _watchCts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!Connected)
                {
                    // 还没连上（未注册/被停用/网络不通）就先歇会儿，等定时刷新去重建连接
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                    continue;
                }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(35));
                var rev = await Server.WaitForConfigChangeAsync(_configRevision, cts.Token);
                if (rev != _configRevision)
                {
                    await RefreshConfigAsync();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"监听配置变更失败：{ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(10), token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>
    /// 输入框的「增强提示词」：把员工写的话改写清楚。专家对话（或要呼叫专家的新对话）按专家的职责来补充。
    /// 原文由界面保留，随时可以恢复。
    /// </summary>
    public async Task<string> EnhancePromptAsync(string text, ConversationMode mode, string? expertId, string uiLanguage)
    {
        var expert = Experts.Get(expertId);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            return await new PromptEnhancer(Server).EnhanceAsync(
                new PromptEnhanceInput(text, expert is null ? mode : ConversationMode.Agent, uiLanguage, expert?.Name, expert?.Description), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new InvalidOperationException("增强提示词超时了，请再试一次");
        }
    }

    /// <summary>报一次专家使用量（列表上的「使用量」）。报不上就算了，不影响对话。</summary>
    private async Task ReportExpertUseAsync(string expertId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Server.ReportExpertUseAsync(expertId, cts.Token);
        }
        catch (Exception ex)
        {
            Log.Warn($"上报专家使用量失败：{ex.Message}");
        }
    }

    /// <summary>拉一次管理员发布的专家。失败就继续用本机缓存，下次刷新配置时再拉。</summary>
    private async Task SyncExpertsAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var experts = await Server.GetExpertsAsync(cts.Token);
            if (Experts.Replace(experts))
            {
                Log.Info($"专家列表已更新：{experts.Count} 位");
            }
        }
        catch (GatewayException ex) when (ex.StatusCode == 404)
        {
            // 服务端还是没有专家功能的旧版本：当作没有专家
            Experts.Replace(Array.Empty<Flyknit.Core.Experts.Expert>());
        }
        catch (Exception ex)
        {
            Log.Warn($"拉取专家列表失败：{ex.Message}");
        }
    }

    /// <summary>从服务端拉取策略与模型信息，失败时 1 分钟后重试，成功后每 10 分钟刷新。</summary>
    public async Task RefreshConfigAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var config = await Server.GetConfigAsync(cts.Token);
            if (config.Policy is not null)
            {
                _policy = new CommandPolicy(config.Policy);
            }
            if (config.Security.Count > 0)
            {
                // 锁住的以服务端为准，没锁的保留用户改过的值
                Security.MergeFromServer(config.Security);
                Security.ApplyLocal(_settings.SecurityChoices);
                ApplySecurity();
                OnDelegationSwitchChanged();
            }
            _sceneVision = config.Scenes.Where(s => s.Available).GroupBy(s => s.Scene).ToDictionary(g => g.Key, g => g.First().SupportsVision);
            var agent = config.Scenes.FirstOrDefault(s => s.Scene == Scenes.Agent);
            if (agent is { ContextLength: > 0 } && _contextLength == 0)
            {
                _contextLength = agent.ContextLength;
            }
            Connected = true;
            ServerMessage = agent is { Available: true } ? "" : "服务端尚未配置模型";
            ModelName = agent?.ModelName ?? "";
            _configRevision = config.Revision;
            Owner = config.Owner;
            Department = config.Department;
            WebSearchEnabled = config.WebSearchEnabled;
            // IT 的工具规则：下一轮任务起生效（正在跑的这一轮用开始时的那份）
            ToolRules = new Flyknit.Core.Security.ToolRules(config.ToolRules);
            // IT 的钩子（docs/hooks.md）：同样下一轮起生效；总开关关着时服务端下发的是空的
            ToolHooks = config.Hooks.Count > 0 ? new Flyknit.Core.Security.ToolHooks(config.Hooks, Server) : null;
            // 运行环境包：后台同步（缺的下载、不要的删掉），不耽误拉配置
            // 能不能生图（IT 的开关、模型、今天还剩几张）
            _ = RefreshImageStatusAsync();
            // 品牌素材：IT 改了就重新同步（缺的下载、收回的删掉）
            _ = Task.Run(() => Brand.SyncAsync(CancellationToken.None));
            if (config.Runtimes is { } runtimes)
            {
                _ = Task.Run(() => Runtimes.SyncAsync(runtimes, CancellationToken.None));
            }
            RefreshTaskBudget();
            _configTimer.Change(TimeSpan.FromMinutes(10), Timeout.InfiniteTimeSpan);
            // 顺带把本机信息报上去。配置拉得到就说明在线，两件事本来就是同一个信号。
            // 失败不影响对话，所以吞掉异常，不改 Connected。
            try
            {
                var version = typeof(AgentHost).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
                var info = MachineInfo.Collect(version, _settings.ResolveUiLanguage());
                info.InstallKind = CurrentInstallKind;
                info.WebViewVersion = Flyknit.Client.Windows.WebViewCompat.SafeVersion();
                await Server.ReportMachineAsync(info, cts.Token);
            }
            catch (Exception ex)
            {
                Log.Warn($"上报本机信息失败：{ex.Message}");
            }
            // IT 发布、撤回通知时服务端会推「配置变了」：顺带刷新铃铛上的未读数
            _ = Notices.RefreshAsync();
            // 效果排行的开关
            _ = Outcomes.RefreshAsync();
            // 首页场景卡片也可能改了：让界面重新拉
            HomeScenes.NotifyChanged();
            // 同步公司技能库里管理员标记为必装的技能
            _ = SkillManager.SyncRequiredAsync(CancellationToken.None);
            // 跨电脑同步（docs/roaming.md）：IT 打开了才跑，和同一个人的其它电脑对一下快捷指令、学会的技能、技能库装了哪些
            _ = Task.Run(() => Roaming.SyncNowAsync(CancellationToken.None));
            // MCP 连接器另走一条：下架的断开、改了配置的重连
            _ = Task.Run(Mcp.SyncAsync);
            _ = Task.Run(SyncExpertsAsync);
        }
        catch (GatewayException ex) when (ex.StatusCode is 401 or 403)
        {
            // 管理端把这台机器停用了，或者服务端不认这个令牌了。
            // 以前这里只会显示「连接失败」，用户和 IT 都看不出发生了什么。
            Connected = false;
            Log.Warn($"设备认证被拒（HTTP {ex.StatusCode}）：{ex.Message}");
            // 这种状态重试再快也没用，退到十分钟一次
            _configTimer.Change(TimeSpan.FromMinutes(10), Timeout.InfiniteTimeSpan);

            if (ex.StatusCode == 403)
            {
                ServerMessage = $"本机已被管理员停用。{ex.Message}";
            }
            else
            {
                // 401 = 服务端查无此设备。常见于换了服务器、或者服务端的库被重建过。
                // 引导重新注册，而不是让用户自己去删 settings.json。
                ServerMessage = "本机需要重新注册到服务器";
                ReregistrationRequired?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Connected = false;
            ServerMessage = DescribeServerError(ex);
            Log.Warn("拉取服务端配置失败", ex);
            _configTimer.Change(TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
        }
        StatusChanged?.Invoke();
    }

    /// <summary>连服务端失败时给界面看的一句话，不把英文异常原文直接摆出来。</summary>
    private static string DescribeServerError(Exception ex) => ex switch
    {
        GatewayException { IsNetworkError: true } or HttpRequestException or OperationCanceledException => "无法连接服务器，请检查网络",
        GatewayException { StatusCode: >= 500 } g => $"服务器出错（HTTP {g.StatusCode}）",
        _ => ex.Message,
    };

    public bool IsRunning(string conversationId) => _runs.ContainsKey(conversationId);

    public void Stop(string conversationId)
    {
        if (_runs.TryGetValue(conversationId, out var cts))
        {
            cts.Cancel();
        }
    }

    /// <summary>发送一条用户消息并在后台运行，过程通过 events 推送给界面。</summary>
    /// <param name="messageId">界面生成的消息 ID，保证界面与数据库中的 ID 一致（编辑、重发时使用）。</param>
    public void Send(string conversationId, string text, IReadOnlyList<Attachment> attachments, string? messageId, string uiLanguage, IConfirmationHandler confirm, IHostEvents events)
    {
        _autoContinues.TryRemove(conversationId, out _); // 员工自己说了话：自动续跑重新计数
        StartRun(conversationId, uiLanguage, confirm, events, id => NewUserMessage(messageId, text, IngestUploads(attachments, id)));
    }

    /// <summary>重新生成最后一个问题的回答：删除最后一条用户消息之后的内容，再运行一次。</summary>
    public void Regenerate(string conversationId, string uiLanguage, IConfirmationHandler confirm, IHostEvents events)
    {
        StartRun(conversationId, uiLanguage, confirm, events, id =>
        {
            var last = Store.GetMessages(id).LastOrDefault(m => m.Role == ChatRole.User)
                       ?? throw new InvalidOperationException("没有可以重新生成的问题");
            Store.DeleteMessagesFrom(id, last.Id, inclusive: false);
            return null;
        });
    }

    /// <summary>编辑某条用户消息后重新发送：删除这条消息及之后的所有内容，用新内容重新提问（保留原附件）。</summary>
    public void EditAndResend(string conversationId, string messageId, string text, string? newMessageId, string uiLanguage, IConfirmationHandler confirm, IHostEvents events)
    {
        StartRun(conversationId, uiLanguage, confirm, events, id =>
        {
            var original = Store.GetMessages(id).FirstOrDefault(m => m.Id == messageId && m.Role == ChatRole.User)
                           ?? throw new InvalidOperationException("找不到要编辑的消息");
            Store.DeleteMessagesFrom(id, messageId, inclusive: true);
            return NewUserMessage(newMessageId, text, original.Attachments);
        });
    }

    /// <summary>深度思考 / 联网：写进请求 ExtraBody，翻译不带思考，联网仅「对话」。</summary>
    /// <summary>
    /// 这一轮能用的开发者工具：办事模式、IT 打开了「开发者工具」，再按专家的 disallowed_tools 减掉（专家只做减法）。
    /// 关着时返回空，工具、提示词、场景都和以前一样。
    /// </summary>
    private IReadOnlyList<ITool> DeveloperToolsFor(Conversation conv, Flyknit.Core.Experts.Expert? expert)
    {
        // 开发者工具开着时一并给 PR 工具（建 PR、查状态、盯 PR），同样按专家限制筛；
        // 和运行扩展 DeveloperToolsRunExtension 用同一个判断（这里只用来定场景）
        return Flyknit.Core.Tools.DeveloperToolsRunExtension.ToolsFor(Security, conv.Mode, expert, PullRequestTools());
    }

    private IReadOnlyList<ITool> PullRequestTools() => Flyknit.Core.Git.PullRequestToolSet.Create(PullRequests);

    private IReadOnlyDictionary<string, JsonNode?>? ChatExtraBody(Conversation conv)
    {
        var search = _settings.WebSearch && conv.Mode == ConversationMode.Chat && WebSearchEnabled;
        var body = new Dictionary<string, JsonNode?>();
        if (conv.Mode == ConversationMode.Agent)
        {
            // 办事：「深度思考」打开时强制开；关着时不传，按模型配置的默认（多半是开的）。
            // 强制关掉思考，模型办事明显变差：计划列了不勾、步骤容易漏
            if (_settings.DeepThinking)
            {
                body["enable_thinking"] = true;
            }
        }
        else
        {
            // 对话、翻译：显式传 enable_thinking，避免模型配置里默认开思考、空等很久
            body["enable_thinking"] = _settings.DeepThinking && conv.Mode != ConversationMode.Translate;
        }
        if (search)
        {
            body["flyknit_web_search"] = true;
        }
        return body;
    }

    /// <summary>附件收进资料库；收录失败不影响发送。</summary>
    private IReadOnlyList<Attachment> IngestUploads(IReadOnlyList<Attachment> attachments, string conversationId)
    {
        if (attachments.Count == 0)
        {
            return attachments;
        }
        try
        {
            return Library.IngestUploads(attachments, conversationId);
        }
        catch (Exception ex)
        {
            Log.Warn("附件收入资料库失败", ex);
            return attachments;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex SafeId = new("^[A-Za-z0-9_-]{8,64}$");

    private static ChatMessage NewUserMessage(string? id, string text, IEnumerable<Attachment> attachments) => new()
    {
        Id = id is not null && SafeId.IsMatch(id) ? id : Guid.NewGuid().ToString("N"),
        Role = ChatRole.User,
        Content = text,
        Attachments = attachments.ToList(),
    };

    /// <summary>占用会话的运行槽位后，在后台准备消息并运行，保证同一会话同时只有一个任务。</summary>
    private void StartRun(string conversationId, string uiLanguage, IConfirmationHandler confirm, IHostEvents events, Func<string, ChatMessage?> prepare)
    {
        var conv = Store.Get(conversationId) ?? throw new InvalidOperationException("会话不存在");
        var cts = new CancellationTokenSource();
        if (!_runs.TryAdd(conversationId, cts))
        {
            cts.Dispose();
            throw new InvalidOperationException("该对话正在处理中");
        }
        ChatMessage? newUser;
        try
        {
            newUser = prepare(conversationId);
        }
        catch
        {
            _runs.TryRemove(conversationId, out _);
            cts.Dispose();
            throw;
        }
        ActiveRunsChanged?.Invoke(_runs.Count);
        _runContext[conversationId] = (uiLanguage, confirm, events);
        MarkRunStarted(conversationId, _remoteRuns.ContainsKey(conversationId) ? "remote" : "ui");
        BeginProgress(conversationId);
        _ = Task.Run(() => RunAsync(conv, newUser, uiLanguage, confirm, events, cts));
    }

    private async Task RunAsync(Conversation conv, ChatMessage? newUser, string uiLanguage, IConfirmationHandler confirm, IHostEvents events, CancellationTokenSource cts)
    {
        var id = conv.Id;
        var observer = new RunObserver(id, events, this);
        // 这一轮出场的运行扩展（docs/extension-architecture.md）；结束时统一收尾
        var extensions = Flyknit.Core.Agent.Extensions.RunAssembly.Empty;
        try
        {
            await Task.WhenAny(_initialConfig); // 启动后立刻发的任务：等 IT 的安全策略先拉下来
            if (newUser is not null)
            {
                Store.AddMessages(id, new[] { newUser });
            }
            var stored = Store.GetMessages(id);
            // 上次在某个工具执行的半路被关掉：那一步没有结果，补一句说明，不然模型服务会拒绝整段历史
            if (HistoryRepair.CloseDanglingToolCalls(stored) is > 0 and var repaired)
            {
                Log.Info($"对话 {id} 有 {repaired} 个上次没执行完的工具调用，已补上说明");
            }
            var user = stored.LastOrDefault(m => m.Role == ChatRole.User) ?? throw new InvalidOperationException("没有可以回答的问题");
            var text = user.Content;
            var attachments = user.Attachments;

            var needsTitle = conv.TitleSource == "auto" && string.IsNullOrWhiteSpace(conv.Title);
            if (needsTitle)
            {
                // 先用问题开头作为临时标题，AI 总结出来后再替换
                var draft = text.Trim().Replace('\n', ' ');
                draft = draft.Length > 24 ? draft[..24] + "…" : draft;
                if (draft.Length == 0 && attachments.Count > 0)
                {
                    draft = attachments[0].FileName;
                }
                if (draft.Length > 0 && Store.SetAutoTitle(id, draft) && Store.Get(id) is { } drafted)
                {
                    events.Post(new { type = "conversation.updated", conversation = ConversationDto.From(drafted) });
                }
            }

            var workspace = _settings.ResolveWorkspace(conv.Workspace);
            // 专家对话：换上专家的工作方式和知识，按专家的限制筛工具、压权限。
            // 专家被下线或删掉了，就按普通助手继续（界面上会提示）
            var expert = conv.Mode == ConversationMode.Agent ? Experts.Get(conv.ExpertId) : null;
            if (expert is not null && newUser is not null)
            {
                _ = Task.Run(() => ReportExpertUseAsync(expert.Id));
            }
            var permission = expert is null ? conv.Permission : Flyknit.Core.Experts.ExpertRuntime.CapPermission(expert, conv.Permission);
            // 计划模式：这一轮只读调研、出方案（见 PlanMode）
            // 预演（定时任务）和计划模式一样只读，只是提示词不同（说明由 PlanModeRunExtension 加）。
            // 只读一轮的权限封顶、只留只读工具留在这里：权限要在写提示词「当前权限」之前封顶，也不能因为少注册一个扩展就失效
            var rehearsal = conv.Mode == ConversationMode.Agent && RehearsalOn(id);
            var planMode = conv.Mode == ConversationMode.Agent && (PlanModeOn(id) || rehearsal);
            if (planMode)
            {
                permission = Flyknit.Core.Agent.PlanMode.Cap(permission);
            }
            // 远程 / 定时 / 事件任务：按授权封顶、工作区用授权里的（后续消息扩大不了授权，见 TaskGrant）
            var grant = ActiveGrant(id);
            if (grant is not null)
            {
                permission = grant.Cap(permission);
                if (grant.Workspace.Length > 0)
                {
                    workspace = grant.Workspace;
                }
            }
            var mcpServers = conv.Mode == ConversationMode.Agent ? Mcp.PromptInfo() : Array.Empty<McpPromptInfo>();
            if (expert is not null)
            {
                mcpServers = Flyknit.Core.Experts.ExpertRuntime.FilterMcp(expert, mcpServers);
            }
            var promptBuilder = new PromptBuilder(Memory, Skills, Episodes);
            var persona = PersonaForPrompt();
            var semantic = conv.Mode == ConversationMode.Translate ? null : await SemanticScoresAsync(text, cts.Token);
            // AI 浏览器：IT 打开了「浏览器操作」时这一轮才有。工具和用法说明由 BrowserRunExtension 加（提示词和工具一起出场），
            // 浏览器本身在这里拿，交给工具上下文
            var browser = BrowserFor(conv);
            if (conv.Mode == ConversationMode.Agent)
            {
                Log.Info($"对话 {id}：AI 浏览器{(browser is null ? "未开启（安全中心「浏览器操作」关着，或界面未就绪）" : "已开启")}");
            }
            // 开发者工具：IT 打开了「开发者工具」时办事模式才有，这一轮走 code 场景。
            // 工具和说明由 DeveloperToolsRunExtension 加；场景要在扩展准备之前定（子代理扩展准备时就读场景）
            var developerTools = DeveloperToolsFor(conv, expert).Count > 0;
            var (prompt, turnContext) = promptBuilder.BuildSplit(new PromptContext
            {
                Tone = persona.Tone,
                CallName = persona.CallName,
                AssistantName = persona.AssistantName,
                Mode = conv.Mode,
                UiLanguage = uiLanguage,
                TranslateFrom = conv.TranslateFrom,
                TranslateTo = conv.TranslateTo,
                Workspace = workspace,
                Permission = permission,
                Sandboxed = Security.On(Flyknit.Core.Security.SecuritySettings.Sandbox),
                Query = text,
                SemanticScores = semantic,
                McpServers = mcpServers,
                Expert = expert,
            });
            // 沙箱任务：这个对话的开发工作在本机 Docker 的一次性容器里做（不弹确认，只能推任务分支建 PR）。
            // 起容器、加说明、换工具都在 AgentHost.Sandbox.cs（审计 P1-02：沙箱要替换工具，运行扩展只能加 / 收紧，留在宿主）
            var sandbox = await SandboxForRunAsync(conv, events, cts.Token);
            prompt += SandboxGuide(sandbox);
            var scene = conv.Mode switch
            {
                ConversationMode.Translate => Scenes.Translate,
                ConversationMode.Chat => Scenes.Chat,
                // 后台没单独给 code 配模型时服务端回退到 agent，所以这里不用判断
                _ when developerTools || sandbox is not null => Scenes.Code,
                _ => Scenes.Agent,
            };

            // 运行扩展（docs/extension-architecture.md）：团队、派遣专家、子代理……各自决定这一轮要不要出场、加什么。
            // 底座不认识具体扩展，只把它们加的提示词、参考资料、工具、模型、上限合进这一轮
            var runId = Guid.NewGuid().ToString("N");
            var scope = new Flyknit.Core.Agent.Extensions.RunScope
            {
                Conversation = conv,
                Expert = expert,
                Query = text,
                History = stored,
                Semantic = semantic,
                RunId = runId,
                Scene = scene,
                NewUserMessage = newUser is not null,
                ReadOnlyRun = planMode || rehearsal,
                // 定时任务、文件夹监视、事件触发、无人值守任务：没人在电脑前点卡片
                Unattended = grant is { Origin: "schedule" or "folder" or "event" or "unattended" or "eval" },
                Confirm = confirm,
                Post = events.Post,
            };
            if (conv.Mode == ConversationMode.Agent)
            {
                extensions = await _runExtensions.PrepareAsync(scope, cts.Token);
            }
            else if (conv.Mode == ConversationMode.Chat)
            {
                // 对话模式只问愿意出场的扩展（如语音对话的口语要求），只收提示词，不加工具
                extensions = await _runExtensions.PrepareAsync(scope, cts.Token, chat: true);
            }
            var modelId = conv.ModelId ?? expert?.ModelId ?? extensions.ModelId;
            scope.Binding.ModelId = modelId;
            // 扩展只能把权限收紧（比如只读专家当团队队长）
            permission = extensions.CapPermission(permission);
            if (extensions.SystemPrompt.Length > 0)
            {
                // 整个对话不变的东西（如团队名单）放系统提示词，提示词缓存能命中
                prompt += "\n\n" + extensions.SystemPrompt;
            }
            if (extensions.TurnContext.Length > 0)
            {
                // 每轮会变的东西（如候选专家）和记忆、技能一样放本轮参考资料
                turnContext = turnContext.Length > 0 ? turnContext + "\n\n" + extensions.TurnContext : extensions.TurnContext;
            }
            // 任务计划跟着对话保存：上一轮没做完的计划带进这一轮，压缩上下文后原样附在摘要后面
            var plan = TaskPlan.Parse(conv.Plan);
            if (!TaskPlan.HasOpenSteps(plan))
            {
                plan.Clear();
            }
            // 上一个任务还没做完（被打断、上一轮结束后才读到的插话、排队的话、停下后又发的话）：
            // 告诉模型原任务做到哪了，先判断这句话和它的关系，别把做到一半的事丢掉（见 InterjectionGuidance）
            // 同一份计划只提醒一次：员工放下不管、后面问别的事时，不要每一轮都提醒（计划变了才会再提醒）
            if (conv.Mode == ConversationMode.Agent && string.IsNullOrEmpty(user.TurnContext)
                && InterjectionGuidance.UnfinishedTask(plan) is { } unfinished
                && (!_unfinishedNoted.TryGetValue(id, out var noted) || noted != conv.Plan))
            {
                _unfinishedNoted[id] = conv.Plan ?? "";
                turnContext = turnContext.Length > 0 ? unfinished + "\n\n" + turnContext : unfinished;
            }
            // 本轮参考资料跟着这条用户消息存下来（见 ChatMessage.TurnContext）。同一轮重试、续跑沿用第一次的，
            // 历史不变，提示词缓存才命中。翻译不带历史，不需要
            if (conv.Mode != ConversationMode.Translate && turnContext.Length > 0 && string.IsNullOrEmpty(user.TurnContext))
            {
                user.TurnContext = turnContext;
                Store.SetTurnContext(user.Id, turnContext);
            }

            // 短期记忆：之前压缩过的部分用摘要代替，只发送摘要之后的消息
            var summary = conv.Summary;
            var recent = (IEnumerable<ChatMessage>)stored;
            var uptoIndex = conv.SummaryUpto is null ? -1 : stored.FindIndex(m => m.Id == conv.SummaryUpto);
            if (uptoIndex >= 0)
            {
                recent = stored.Skip(uptoIndex + 1);
            }
            else
            {
                summary = null; // 摘要覆盖的消息已不存在（编辑或重新生成过），摘要作废
            }

            ContextManager? context = null;
            var history = new List<ChatMessage>();
            if (conv.Mode == ConversationMode.Translate)
            {
                history.Add(ChatMessage.System(prompt));
                history.Add(user); // 翻译不需要上下文，避免把上一段译文混进来
            }
            else
            {
                context = new ContextManager(Server, prompt, summary, _contextLength, ContextOptionsNow()) { Scene = scene, ModelId = modelId, Plan = () => plan };
                context.Progress += p => events.Post(new
                {
                    type = "context.compacting",
                    conversationId = id,
                    phase = p.Phase,
                    percent = p.Percent,
                    messages = p.MessagesCompacted,
                });
                context.Compacted += info =>
                {
                    Store.SetSummary(id, info.Summary, info.UptoMessageId);
                    Log.Info($"对话 {id} 上下文已压缩：{info.MessagesCompacted} 条消息，{info.TokensBefore} → {info.TokensAfter} tokens");
                    events.Post(new { type = "context.compacted", conversationId = id, uptoMessageId = info.UptoMessageId, tokensBefore = info.TokensBefore, tokensAfter = info.TokensAfter });
                };
                history.Add(ChatMessage.System(context.SystemPrompt));
                var window = TrimHistory(recent.ToList()).ToList();
                if (window.Count > 0 && window[0].Role != ChatRole.User)
                {
                    history.Add(ChatMessage.User(ContextManager.ContinueMarker));
                }
                history.AddRange(window);
            }

            // 任务账本：这一轮记在哪个任务下（排队的话、自动续跑、中断续跑接着记在原任务下）
            _nextRunKind.TryRemove(id, out var runKind);
            var ticket = Ledger.BeginRun(id, Store.Get(id)?.Title ?? conv.Title, runId, runKind ?? Flyknit.Core.Tasks.RunKinds.First);
            var ctx = new ToolContext
            {
                Policy = _policy,
                ConversationId = id,
                LoadedTools = LoadedToolsOf(id),
                Rules = ToolRules,
                Hooks = ToolHooks,
                UserRequest = text,
                Workspace = workspace,
                Permission = permission,
                // 员工把工作区标成了 AI 专用文件夹：IT 也允许时，里面的普通操作不再逐个确认（ToolContext.TrustedWorkspace）
                WorkspaceMarkedTrusted = TrustedFolders.Store.Contains(workspace) || RunTrustsWorkspace(id, workspace),
                // 定时任务预先授权的网站（只在那一次定时运行里）
                TrustedSites = RunTrustedSites(id),
                // 定时任务预先授权的桌面程序：点击、填写、回车不再问（删除 / 支付按钮照样问）
                TrustedApps = RunTrustedApps(id),
                // 自动审核：本来要弹窗的确认先交给 AI 审核员（高危、密码、注入后照样问人）
                Reviewer = AutoReview.Active ? new Flyknit.Core.Security.GatewayActionReviewer(Server) : null,
                Unattended = RunIsScheduled(id),
                // 任务所在项目的参考文件夹：只读（AI 能看不能改）
                ReadOnlyFolders = Projects.Store.FindFor(workspace)?.References.Select(r => r.Path).ToList()
                    ?? (System.Collections.Generic.IReadOnlyList<string>)Array.Empty<string>(),
                GrantId = grant?.Id ?? "",
                TaskId = ticket?.TaskId ?? "",
                RunId = runId,
                // 拆开的那一件在独立工作副本里：只能推它自己的 flyknit/ 分支（docs/c4-parallel-writes.md）
                IsolatedBranch = IsolatedBranchFor(id),
                Memory = Memory,
                Episodes = Episodes,
                Skills = Skills,
                Deleter = Security.On(Flyknit.Core.Security.SecuritySettings.DeleteProtection)
                    ? new RecycleBinDeleter()
                    : new PermanentDeleter(),
            Backup = Security.On(Flyknit.Core.Security.SecuritySettings.AutoBackup) ? _backup : null,
            RecordChange = ChangeRecorder(id, user.Id),
            Browser = browser,
            Terminal = conv.Mode == ConversationMode.Agent ? Terminal : null,
            Security = Security,
            };

            ctx.Plan.AddRange(plan);
            ctx.PlanChanged += updated =>
            {
                plan = updated.ToList();
                try
                {
                    Store.SetPlan(id, TaskPlan.Serialize(updated));
                }
                catch (Exception ex)
                {
                    Log.Warn("保存任务计划失败", ex);
                }
            };

            var tools = expert is null ? Tools : Flyknit.Core.Experts.ExpertRuntime.FilterTools(Tools, expert);
            var extra = new List<ITool>();
            if (AskUserFor(conv) is { } askUser && (expert is null || Flyknit.Core.Experts.ExpertRuntime.Allows(expert, askUser)))
            {
                extra.Add(askUser);
            }
            // 运行扩展加的工具；专家对话里按专家的限制再筛一遍（专家只做减法）
            extra.AddRange(extensions.Tools.Where(t => expert is null || Flyknit.Core.Experts.ExpertRuntime.Allows(expert, t)));
            if (extra.Count > 0)
            {
                // 共用的工具表不动（别的对话还在用），这一轮单独拷一份加上派遣、提问工具
                var perRun = new ToolRegistry();
                foreach (var tool in tools.All.Concat(extra))
                {
                    perRun.Add(tool);
                }
                tools = perRun;
            }
            tools = SandboxTools(tools, sandbox);
            if (planMode)
            {
                tools = Flyknit.Core.Agent.PlanMode.Filter(tools);
            }
            if (extensions.FiltersTools)
            {
                // 扩展只能把工具表收紧（比如专家当团队队长时按那位专家的限制筛）
                var narrowed = new ToolRegistry();
                foreach (var tool in tools.All.Where(extensions.AllowsTool))
                {
                    narrowed.Add(tool);
                }
                tools = narrowed;
            }
            // 扩展加的工具执行时要用这一轮最终的工具表（比如子代理继承主助手的工具）
            scope.Binding.Tools = tools;
            // 问员工确认时任务记成「等确认」；单次运行的 token 上限不超过任务还剩的预算
            var ledgerConfirm = new Flyknit.Core.Tasks.LedgerConfirmation(confirm, waiting => Ledger.Waiting(id, waiting));
            // 这一轮的 token 上限取三者里最小的：单次任务上限（长任务 ×5）或扩展给的上限（如团队，长任务同样 ×5）、
            // 这个任务还剩的额度。记下是哪一个卡住的，停下时告诉员工（不然会误以为是单次上限、去开长任务）
            var longMode = LongModeOn(conv);
            var runTokens = extensions.MaxRunTokens is { } extensionTokens
                ? (longMode ? extensionTokens * LongModeTokenFactor : extensionTokens)
                : RunTokenLimit(longMode);
            var taskRemaining = ticket?.RemainingBudget;
            var budgetSource = taskRemaining is { } left && (runTokens <= 0 || left < runTokens)
                ? "task"
                : extensions.MaxRunTokens is not null ? "team" : "run";
            // 扩展可以包一层网关（语音快捷命令：不问模型直接给出工具调用），工具调用照样过下面这个循环的全部闸门
            var loop = new AgentLoop(extensions.WrapGateway(Server), tools, ledgerConfirm, _auditSink, AgentOptionsFor(conv, taskRemaining, runTokens), Approvals)
            {
                Interjections = InterjectionsFor(id),
                Pause = PauseGateFor(id),
                Persist = PersistFor(id),
                Checkpoint = json => Store.SetRunState(id, json),
                // 看门狗的提醒（docs/c3-watchdog.md）：附在下一个工具结果后面
                Advisory = AdvisoryFor(id),
                // 几件事同时做时写操作排队（docs/c2-router.md 3.3）；默认一件接一件时为空
                WriteGate = WriteGateFor(id),
            };
            var extraBody = ChatExtraBody(conv);
            // 看门狗开着时顺带把这一轮的事件记成进展信号；关着时就是原来的观察者
            IAgentObserver runObserver = conv.Mode == ConversationMode.Agent ? WatchObserver(id, ticket?.TaskId, text, observer) : observer;
            var result = await loop.RunAsync(history, scene, ctx, runObserver, useTools: conv.Mode == ConversationMode.Agent, cts.Token, modelId, context, extraBody);
            // 把本轮产出的文件和执行链路挂到最后一条回答上，重开会话时还能查
            var answer = result.NewMessages.LastOrDefault(m => m.Role == ChatRole.Assistant);
            if (observer.Outputs.Count > 0)
            {
                answer?.Outputs.AddRange(observer.Outputs);
                Library.IngestOutputs(observer.Outputs, id);
            }
            if (answer is not null && result.Trace is { } trace)
            {
                answer.TraceJson = Bridge.TraceDto.Serialize(trace, result.StopReason.ToString());
                // 回答是边生成边推给界面的，那时候链路还没走完，所以这里补发一次，
                // 不然耗时芯片只有切走再切回来（从库里重读）才看得到。
                events.Post(new
                {
                    type = "chat.trace",
                    conversationId = id,
                    messageId = answer.Id,
                    trace = answer.TraceJson,
                });
            }
            Store.AddMessages(id, result.NewMessages);
            Ledger.EndRun(id, result.StopReason, result.Usage?.PromptTokens ?? 0, result.Usage?.CompletionTokens ?? 0, answer?.Id);
            QueueAutoContinue(conv, result);
            if (answer is not null)
            {
                try
                {
                    Memory.RecordUsage(id, answer.Id, promptBuilder.MemoryIdsUsed, promptBuilder.MemoryTokens, promptBuilder.EpisodesUsed);
                }
                catch (Exception ex)
                {
                    Log.Warn("记录记忆使用情况失败", ex);
                }
                RecordSkillRun(id, answer.Id, result.NewMessages, result.StopReason == AgentStopReason.Completed, promptBuilder.SkillsPreloaded);
                if (conv.Mode == ConversationMode.Agent)
                {
                    RecordRunStats(conv, answer.Id, result, promptBuilder.SkillsPreloaded);
                }
            }
            if (context is { ContextLength: > 0 })
            {
                _contextLength = context.ContextLength;
            }
            RecordContextUsage(id, promptBuilder.Sections, prompt,
                extensions.TurnContext, context, conv.Mode == ConversationMode.Agent ? ToolExposure.Visible(tools.All, ctx.LoadedTools, history) : Array.Empty<ITool>(), history, result, events);

            events.Post(new
            {
                type = "chat.done",
                conversationId = id,
                stopReason = result.StopReason.ToString(),
                // 因预算停下时说清楚是 token 到了上限，还是连续没有进展
                budgetByTokens = result.BudgetByTokens,
                budgetTokens = result.BudgetTokens,
                budgetLimit = result.BudgetLimit,
                // run = 单次任务上限；team = 团队任务的上限；task = 这个任务（含之前几轮、自动续跑）的总额度
                budgetSource,
                longMode,
                modelName = result.ModelName,
                usage = result.Usage is { } u ? new { promptTokens = u.PromptTokens, completionTokens = u.CompletionTokens } : null,
            });
            RunFinished?.Invoke(new RunFinishedInfo(id, Store.Get(id)?.Title ?? "", LastAnswer(result.NewMessages), result.StopReason));
            // 钩子 stop：办事任务一轮结束（对话、翻译不发，里面没有工具调用）
            if (conv.Mode == ConversationMode.Agent)
            {
                ctx.Hooks?.Finished(id, runId, ctx.TaskId, ctx.GrantId,
                    result.StopReason switch { AgentStopReason.Completed => "succeeded", AgentStopReason.Cancelled => "stopped", _ => "failed" },
                    LastAnswer(result.NewMessages));
            }

            if (needsTitle && result.StopReason != AgentStopReason.Cancelled)
            {
                await SummarizeTitleAsync(id, text, result, uiLanguage, events);
            }

            // 长期记忆：办事任务结束后在后台复盘，提炼偏好、经验和可复用的做法。
            // 被用户中途停止的任务同样复盘——用户喊停往往说明做错了方向，这是最该记下来的教训（只记教训，不记成功经验）。
            // 专家对话不自动复盘：里面是业务系统的数据和专家的做法，不该变成员工的个人记忆
            // （员工明说「记住」时照样能用 memory_write 记）
            // 回归评测的题不复盘：测试题不是员工的事，记进长期记忆会污染下一次评测和员工的使用
            if (_settings.EnableLearning && conv.Mode == ConversationMode.Agent && conv.ExpertId is null && grant?.Origin != "eval" && !LearningPolicy.From(Security).Nothing
                && Reflector.ShouldReflect(result.NewMessages, 0))
            {
                var previous = stored.Take(stored.Count - 1).LastOrDefault(m => m.Role == ChatRole.Assistant && m.Content.Length > 0)?.Content ?? "";
                _ = Task.Run(() => ReflectAsync(conv, workspace, text, previous, result.NewMessages, result.StopReason.ToString(), 0, uiLanguage, events));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 还没进 Agent 循环（语义检索等准备步骤）就按了停止：和循环里停止一样，算正常结束，不报错
            Log.Info($"对话 {id} 在准备阶段被停止");
            Ledger.EndRun(id, AgentStopReason.Cancelled, 0, 0, null);
            events.Post(new { type = "chat.done", conversationId = id, stopReason = AgentStopReason.Cancelled.ToString() });
            RunFinished?.Invoke(new RunFinishedInfo(id, Store.Get(id)?.Title ?? "", "", AgentStopReason.Cancelled));
        }
        catch (Exception ex)
        {
            Log.Error($"对话 {id} 运行失败", ex);
            Ledger.EndRun(id, null, 0, 0, null, ex.Message);
            if (ex is Flyknit.Core.Sandbox.SandboxException)
            {
                // 沙箱没起来：界面别一直停在「正在准备」
                PostSandbox(id, "idle", "");
            }
            events.Post(new { type = "chat.error", conversationId = id, message = ex is GatewayException or Flyknit.Core.Sandbox.SandboxException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}" });
            RunFinished?.Invoke(new RunFinishedInfo(id, Store.Get(id)?.Title ?? "", ex.Message, null));
        }
        finally
        {
            extensions.Dispose();
            _runs.TryRemove(id, out _);
            cts.Dispose();
            MarkRunEnded(id);
            EndProgress(id);
            // 授权只管这一轮：之后员工在电脑上接着说话按对话自己的权限来
            _activeGrants.TryRemove(id, out _);
            ActiveRunsChanged?.Invoke(_runs.Count);
            // 排队的话接着发。钉钉、企业微信、手机发来的任务由 RunChannelMessageAsync 收尾后再接着发
            if (!_remoteRuns.ContainsKey(id))
            {
                ContinuePending(id);
            }
            // 没有接着跑的了（排队的话、自动续跑都没有）：这件事到此结束，任务按最后一轮的结果收尾
            if (!IsRunning(id))
            {
                Ledger.Finish(id);
                EndWatch(id);
                GroupRunSettled(id); // 一句话拆开的几件：开下一件 / 全部结束后汇总
            }
        }
    }

    /// <summary>
    /// 语义检索：把用户这句话和记忆比一比意思。服务端没配向量模型、超时或出错时返回 null（只按字面挑记忆），
    /// 最多等几秒，不会卡住对话。
    /// </summary>
    private async Task<IReadOnlyDictionary<string, double>?> SemanticScoresAsync(string query, CancellationToken ct)
    {
        if (Memory.Semantic is not { } index)
        {
            return null;
        }
        try
        {
            // 技能也一起比：和记忆共用这一次把用户的话向量化
            var scores = await index.ScoreAsync(query, ct, SemanticExtras());
            if (scores is null && index.LastError is { } error)
            {
                Log.Info($"语义检索暂不可用，按字面匹配：{error}");
            }
            return scores;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("语义检索失败", ex);
            return null;
        }
    }

    /// <summary>Agent 循环的设置：步数上限来自本机设置，规划提醒、产出检查由 IT 在安全中心开关（没下发时默认开）。</summary>
    /// <summary>服务端配置里各场景的主模型能不能识图（拉配置时刷新）。</summary>
    private IReadOnlyDictionary<string, bool> _sceneVision = new Dictionary<string, bool>();

    /// <summary>
    /// 工具返回的图片要不要发给模型：这一轮场景的模型能识图、员工没在输入框另选模型时才发。
    /// 不能识图时发了图，网关会把整个请求改走识图场景，那个模型未必会调工具，任务就断了。
    /// </summary>
    private bool InlineToolImagesFor(Conversation? conv)
    {
        if (conv is null || conv.ModelId is not null)
        {
            return false;
        }
        var scene = DeveloperToolsFor(conv, null).Count > 0 ? Scenes.Code : Scenes.Agent;
        return _sceneVision.TryGetValue(scene, out var vision) && vision;
    }

    /// <param name="taskRemaining">这一轮所属任务还剩多少 token 预算（null = 任务不限）</param>
    /// <param name="runTokens">运行扩展给的这一轮 token 上限（如团队任务）；null = 按单次任务上限</param>
    private AgentOptions AgentOptionsFor(Conversation? conv = null, long? taskRemaining = null, long? runTokens = null) =>
        RunAssembly.ForMainRun(new RunAssembly.MainRun
        {
            Security = Security,
            BaseMaxSteps = _settings.ResolveAgentMaxSteps(),
            LongTask = LongModeOn(conv),
            RunTokens = runTokens,
            TaskRemaining = taskRemaining,
            InlineToolImages = InlineToolImagesFor(conv),
            // 长任务模式用到 token 上限后会自动接着做（QueueAutoContinue）：快到上限时别叫模型收尾。钉钉 / 手机发来的不续
            // （续跑次数用完、任务预算用完时不会再续：照常提醒收尾）
            AutoContinues = conv is not null && LongModeOn(conv) && !_remoteRuns.ContainsKey(conv.Id)
                && _autoContinues.GetValueOrDefault(conv.Id) < MaxAutoContinues && Ledger.CanContinue(conv.Id),
            // 太长的工具结果落盘：按对话分文件夹，放在临时目录里（7 天后清掉）
            ToolOutputDir = Path.Combine(ToolOutputRoot, conv?.Id ?? "misc"),
        });

    /// <summary>IT 在后台写的工具规则（拦截 / 必须确认 / 提醒 / 结果打码），随配置刷新。</summary>
    public Flyknit.Core.Security.ToolRules ToolRules { get; private set; } = Flyknit.Core.Security.ToolRules.None;

    /// <summary>IT 配的钩子（调用工具前问一下、做完 / 任务结束通知一下），随配置刷新；没有钩子时为空。</summary>
    public Flyknit.Core.Security.ToolHooks? ToolHooks { get; private set; }

    /// <summary>落盘的工具结果放在这里；启动时清掉 7 天前的。</summary>
    private static string ToolOutputRoot => Path.Combine(AppPaths.Temp, "tool-outputs");

    /// <summary>
    /// 单次任务的 token 上限：IT 在安全中心设（单位万 tokens，0 = 不限），没下发时按 200 万。
    /// 每次调用模型都把整段上下文算一遍，大任务很快就累计到几百万，所以长任务模式按 5 倍算。
    /// </summary>
    private long RunTokenLimit(bool longMode) => RunAssembly.RunTokenLimit(Security, longMode);

    /// <summary>记一轮任务的效果（只有数字），记忆面板里的“任务效果”据此统计，用来对比规划提醒、产出检查开关前后。
    /// IT 打开效果排行时，同样的数字连同用到的技能 / 专家 / 团队编号报给服务端（docs/run-outcomes.md）。</summary>
    private void RecordRunStats(Conversation conv, string messageId, AgentRunResult result, IReadOnlyList<string> preloadedSkills)
    {
        var conversationId = conv.Id;
        if (Outcomes.Enabled)
        {
            var skills = Flyknit.Core.Outcomes.RunOutcomeFeature.SkillsUsed(result.NewMessages, preloadedSkills);
            _ = Outcomes.ReportAsync(Flyknit.Core.Outcomes.RunOutcomeFeature.Build(messageId, conv.ExpertId, conv.TeamId, skills, result));
        }
        try
        {
            Store.AddRunStats(new RunStatsRecord(messageId, conversationId, result.StopReason.ToString(), result.Steps, result.ToolCalls,
                result.OutputProblems, result.OutputProblemsAtEnd,
                Security.On(Flyknit.Core.Security.SecuritySettings.PlanGuidance),
                Security.On(Flyknit.Core.Security.SecuritySettings.VerifyOutputs),
                result.PlanNudged, null,
                result.Usage?.PromptTokens ?? 0, result.Usage?.CompletionTokens ?? 0, result.Replans, result.GuardNudges,
                result.StopReason == AgentStopReason.Budget && result.BudgetByTokens));
        }
        catch (Exception ex)
        {
            Log.Warn("记录任务效果失败", ex);
        }
    }

    /// <summary>这一轮加载过的学习技能：记下用得怎么样，该转正的转正、该退役的退役。</summary>
    /// <param name="preloaded">提示词里直接给出全文的技能（自动匹配上的），和模型自己 load_skill 的一样算用过。</param>
    private void RecordSkillRun(string conversationId, string messageId, IReadOnlyList<ChatMessage> messages, bool ok, IReadOnlyList<string> preloaded)
    {
        try
        {
            var used = Flyknit.Core.Skills.LearnedSkills.LoadedIn(messages).Concat(preloaded)
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(Skills.FindAny).OfType<SkillInfo>().Where(s => s.IsLearned).ToList();
            var changed = LearnedSkillLedger.RecordRun(conversationId, messageId, used, ok);
            ApplySkillChanges(changed);
        }
        catch (Exception ex)
        {
            Log.Warn("记录技能使用情况失败", ex);
        }
    }

    /// <summary>
    /// 以前的版本会为同一类任务沉淀出好几个技能（换个名字再建一个）。升级后清一次：
    /// 留下最好用的那个，其余一次没成功过的退役（文件还在，可以手动重新启用）。之后复盘不会再建重复的。
    /// </summary>
    private void RetireDuplicateSkillsOnce()
    {
        try
        {
            var marker = Path.Combine(AppPaths.LearnedSkills, ".dedup-v1");
            if (File.Exists(marker))
            {
                return;
            }
            var changed = LearnedSkillLedger.RetireDuplicates();
            File.WriteAllText(marker, DateTime.Now.ToString("O"));
            ApplySkillChanges(changed);
        }
        catch (Exception ex)
        {
            Log.Warn("整理重复的学习技能失败", ex);
        }
    }

    private void ApplySkillChanges(IReadOnlyList<(string Name, string Status)> changed)
    {
        if (changed.Count == 0)
        {
            return;
        }
        foreach (var (name, status) in changed)
        {
            Log.Info($"学习技能 {name} → {status}");
        }
        SkillManager.Refresh();
        SkillsChanged?.Invoke();
    }

    /// <summary>一次运行结束（用于系统通知）。StopReason 为 null 表示出错。</summary>
    public event Action<RunFinishedInfo>? RunFinished;

    private static string LastAnswer(IReadOnlyList<ChatMessage> messages) =>
        messages.LastOrDefault(m => m.Role == ChatRole.Assistant && m.Content.Trim().Length > 0)?.Content.Trim() ?? "";

    private async Task ReflectAsync(Conversation conv, string workspace, string request, string previousAnswer, IReadOnlyList<ChatMessage> messages, string stopReason, int feedback, string uiLanguage, IHostEvents events)
    {
        try
        {
            var reflector = new Reflector(Server, Memory, Episodes, LearnedSkills)
            {
                Scene = Scenes.Agent,
                ModelId = conv.ModelId,
                Learned = LearnedSkillLedger,
                Policy = LearningPolicy.From(Security),
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var report = await reflector.ReflectAsync(new ReflectionInput
            {
                ConversationId = conv.Id,
                Workspace = workspace,
                UserRequest = request,
                PreviousAnswer = previousAnswer,
                Messages = messages,
                StopReason = stopReason,
                Feedback = feedback,
                UiLanguage = uiLanguage,
            }, cts.Token);
            if (report is null)
            {
                Log.Warn($"对话 {conv.Id} 复盘失败：{reflector.LastError}");
                return;
            }
            Log.Info($"对话 {conv.Id} 复盘完成：新增记忆 {report.Added.Count} 条（其中更新 {report.Updated} 条），再次确认 {report.Reinforced} 条，拒绝 {report.Rejected} 条，未达写入门槛 {report.Filtered.Values.Sum()} 条（{string.Join("，", report.Filtered.Select(f => $"{f.Key} {f.Value}"))}），历史任务 {(report.Episode is null ? "无" : report.Episode.Title)}，技能 {report.SkillName ?? "无"}");
            if (report.SkillName is not null)
            {
                SkillManager.Refresh();
                // 个人周报「本周 AI 学会了几个技能」（docs/personal-assets.md）
                try
                {
                    Flyknit.Core.Assets.AssetsLog.Record(Store.ConnectionFactory, Flyknit.Core.Assets.AssetsLog.Skill, new[] { report.SkillName });
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    Log.Warn("记录新学会的技能失败", ex);
                }
            }
            if (report.Added.Count > 0 || report.SkillName is not null)
            {
                events.Post(new
                {
                    type = "memory.learned",
                    conversationId = conv.Id,
                    items = report.Added.Select(a => new { kind = a.Kind.ToString().ToLowerInvariant(), text = a.Text }).ToList(),
                    skill = report.SkillName,
                });
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"对话 {conv.Id} 复盘异常", ex);
        }
    }

    /// <summary>
    /// 用户对回答点赞或点踩：保存评价，同步到历史任务；点踩时复盘这一轮，记下教训。
    /// </summary>
    public void Feedback(string conversationId, string messageId, int? value, string uiLanguage, IHostEvents events)
    {
        Store.SetFeedback(messageId, value);
        // 效果排行：👍 / 取消评价在这里记；👎 由界面带着原因调 outcomes.rate（两条并发会互相覆盖原因）
        if (value is not -1)
        {
            _ = Outcomes.RateAsync(messageId, value ?? 0, "", "");
        }
        try
        {
            // 这条回答用到的记忆跟着记上评价：常被点踩的记忆以后排得靠后，满了先被淘汰
            Memory.ApplyFeedback(messageId, value);
        }
        catch (Exception ex)
        {
            Log.Warn("记录记忆评价失败", ex);
        }
        try
        {
            // 用过的学习技能也跟着记上评价：点踩算一次失败
            var skills = LearnedSkillLedger.ApplyFeedback(messageId, value).Select(Skills.FindAny).OfType<SkillInfo>();
            ApplySkillChanges(skills.Select(LearnedSkillLedger.Review).OfType<(string, string)>().ToList());
        }
        catch (Exception ex)
        {
            Log.Warn("记录技能评价失败", ex);
        }
        if (value is null)
        {
            return;
        }
        Episodes.SetFeedback(conversationId, value.Value);
        // 专家对话不复盘，点踩也一样（理由见 RunAsync）
        if (value.Value >= 0 || !_settings.EnableLearning || Store.Get(conversationId) is not { } conv || conv.ExpertId is not null)
        {
            return;
        }
        var messages = Store.GetMessages(conversationId);
        var index = messages.FindIndex(m => m.Id == messageId);
        var userIndex = index < 0 ? -1 : messages.FindLastIndex(index, m => m.Role == ChatRole.User);
        if (userIndex < 0)
        {
            return;
        }
        var nextUser = messages.FindIndex(userIndex + 1, m => m.Role == ChatRole.User);
        var turn = messages.Skip(userIndex + 1).Take((nextUser < 0 ? messages.Count : nextUser) - userIndex - 1).ToList();
        var previous = messages.Take(userIndex).LastOrDefault(m => m.Role == ChatRole.Assistant && m.Content.Length > 0)?.Content ?? "";
        var workspace = _settings.ResolveWorkspace(conv.Workspace);
        _ = Task.Run(() => ReflectAsync(conv, workspace, messages[userIndex].Content, previous, turn, "Completed", -1, uiLanguage, events));
    }

    /// <summary>整理记忆：把换了说法重复记下的条目合并。</summary>
    public async Task<ConsolidationReport> ConsolidateMemoryAsync(CancellationToken ct)
    {
        var consolidator = new MemoryConsolidator(Server, Memory) { Scene = Scenes.Agent };
        var report = await consolidator.RunAsync(ct);
        Log.Info($"整理记忆：合并 {report.Groups} 组共 {report.ItemsMerged} 条{(report.Errors.Count > 0 ? "，出错：" + string.Join("；", report.Errors) : "")}");
        return report;
    }

    private async Task SummarizeTitleAsync(string id, string text, AgentRunResult result, string uiLanguage, IHostEvents events)
    {
        try
        {
            var answer = result.NewMessages.LastOrDefault(m => m.Role == ChatRole.Assistant && m.Content.Length > 0)?.Content ?? "";
            var generator = new TitleGenerator(Server);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var title = await generator.GenerateAsync(text, answer, uiLanguage, cts.Token);
            if (string.IsNullOrWhiteSpace(title))
            {
                Log.Warn($"会话 {id} 标题生成失败：{generator.LastError}");
                return; // 保留临时标题
            }
            if (Store.SetAutoTitle(id, title) && Store.Get(id) is { } updated)
            {
                events.Post(new { type = "conversation.updated", conversation = ConversationDto.From(updated) });
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"会话 {id} 标题生成异常", ex);
        }
    }

    private List<ClientModel>? _models;
    private DateTime _modelsAt;

    /// <summary>输入框可选的模型列表，缓存 5 分钟。</summary>
    public async Task<List<ClientModel>> GetModelsAsync(bool refresh = false)
    {
        if (!refresh && _models is not null && DateTime.Now - _modelsAt < TimeSpan.FromMinutes(5))
        {
            return _models;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            _models = await Server.GetModelsAsync(cts.Token);
            _modelsAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            Log.Warn("获取模型列表失败", ex);
            _models ??= new List<ClientModel>();
        }
        return _models;
    }

    /// <summary>只保留最近的消息，并保证从一条用户消息开始，避免工具消息失去对应的调用。</summary>
    private static IEnumerable<ChatMessage> TrimHistory(List<ChatMessage> messages)
    {
        if (messages.Count <= HistoryWindow)
        {
            return messages;
        }
        var start = messages.Count - HistoryWindow;
        while (start < messages.Count && messages[start].Role != ChatRole.User)
        {
            start++;
        }
        return messages.Skip(start);
    }

    /// <summary>
    /// 执行一条后台下发的指令：新建一个会话，把指令当成用户消息，走和员工自己点「发送」
    /// 完全相同的那套通道——会话进侧栏、自动打开、逐字回答与逐个工具调用在界面上实时呈现，
    /// 办完把最终结果回报给调用方（指令轮询器据此上报服务端）。
    ///
    /// 和员工自己发消息的区别只有一处：确认环节自动放行（IT 下发即授权）。但这只对「需要确认」
    /// 的那一档生效——被安全策略判为「阻止」的危险命令照样执行不了，每一步工具调用也照常写进审计。
    /// </summary>
    /// <param name="reference">指令执行编号（服务端的 instruction_runs.id），写进授权记录、由服务端核对。</param>
    public async Task<InstructionOutcome> RunInstructionAsync(string prompt, string title, CancellationToken ct, string reference = "")
    {
        using var source = UsageSource.Use(UsageSource.Instruction);
        var displayTitle = string.IsNullOrWhiteSpace(title) ? "IT 指令" : $"IT 指令 · {title}";
        var conv = Store.Create(ConversationMode.Agent, displayTitle);
        Store.Rename(conv.Id, conv.Title); // 固定标题，不让 AI 自动总结覆盖
        var confirm = new AutoApprove();
        var (grant, refused) = await IssueGrantAsync(conv, "instruction", reference, "指令中心", prompt, ct);
        if (refused is not null)
        {
            return new InstructionOutcome(false, "", refused, conv.Id);
        }
        ExpectTask(Flyknit.Core.Tasks.TaskOrigins.Instruction, conv, conv.Title, reference, "指令中心", grant);
        try
        {
            return await RunInstructionCoreAsync(conv, prompt, confirm, ct);
        }
        finally
        {
            EndGrant(conv.Id, grant);
        }
    }

    private async Task<InstructionOutcome> RunInstructionCoreAsync(Conversation conv, string prompt, IConfirmationHandler confirm, CancellationToken ct)
    {

        // 界面还没就绪（窗口没加载过 webview）时静默执行，照样受策略约束、写审计
        if (Events is not { } events)
        {
            return await RunInstructionHeadlessAsync(conv, prompt, confirm, ct);
        }

        // 捕获本轮运行结果：RunAsync 收尾时（成功或失败）都会触发 RunFinished
        var tcs = new TaskCompletionSource<RunFinishedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFinished(RunFinishedInfo info)
        {
            if (info.ConversationId == conv.Id)
            {
                tcs.TrySetResult(info);
            }
        }
        RunFinished += OnFinished;
        using var reg = ct.Register(() => Stop(conv.Id));
        try
        {
            // 让会话出现在侧栏并自动打开，接着像正常发消息一样跑，过程实时可见
            events.Post(new { type = "conversation.updated", conversation = ConversationDto.From(conv) });
            events.Post(new { type = "app.openConversation", conversationId = conv.Id });
            Send(conv.Id, prompt, Array.Empty<Attachment>(), null, UiLanguage, confirm, events);
            var info = await tcs.Task;
            Log.Info($"指令会话 {conv.Id} 结束：{info.StopReason}");
            return ToOutcome(conv.Id, info.StopReason, info.Answer);
        }
        catch (Exception ex)
        {
            Log.Error($"执行下发指令失败（会话 {conv.Id}）", ex);
            return new InstructionOutcome(false, "", ex.Message, conv.Id);
        }
        finally
        {
            RunFinished -= OnFinished;
        }
    }

    /// <summary>把运行结果翻成给服务端回报用的结构。</summary>
    private static InstructionOutcome ToOutcome(string conversationId, AgentStopReason? stopReason, string answer)
    {
        var ok = stopReason == AgentStopReason.Completed;
        var error = ok ? "" : stopReason switch
        {
            AgentStopReason.Cancelled => "执行被取消",
            AgentStopReason.MaxSteps => "超过最大步数仍未完成",
            AgentStopReason.TooManyFailures => "连续多次失败后停止",
            AgentStopReason.Stuck => "反复执行同一个操作没有进展，已停止",
            AgentStopReason.Budget => "到了单次任务的 token 上限，或连续多轮没有进展，已暂停",
            _ => answer.Length > 0 ? answer : "执行失败",
        };
        return new InstructionOutcome(ok, answer, error, conversationId);
    }

    /// <summary>界面没就绪时的兜底：不推界面事件，静默跑同一套 Agent 循环。</summary>
    private async Task<InstructionOutcome> RunInstructionHeadlessAsync(Conversation conv, string prompt, IConfirmationHandler confirm, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_runs.TryAdd(conv.Id, cts))
        {
            cts.Dispose();
            return new InstructionOutcome(false, "", "会话正忙", conv.Id);
        }
        MarkRunStarted(conv.Id, "headless");
        BeginProgress(conv.Id);
        ActiveRunsChanged?.Invoke(_runs.Count);
        try
        {
            await Task.WhenAny(_initialConfig);
            var uiLanguage = _settings.ResolveUiLanguage();
            var user = NewUserMessage(null, prompt, Array.Empty<Attachment>());
            Store.AddMessages(conv.Id, new[] { user });

            var workspace = _settings.ResolveWorkspace(conv.Workspace);
            // 指令中心的任务按授权封顶（RunInstructionAsync 里起的）
            var grant = ActiveGrant(conv.Id);
            var permission = grant?.Cap(conv.Permission) ?? conv.Permission;
            if (grant is { Workspace.Length: > 0 })
            {
                workspace = grant.Workspace;
            }
            var persona = PersonaForPrompt();
            var scheduledPrompt = new PromptBuilder(Memory, Skills, Episodes);
            var systemPrompt = scheduledPrompt.Build(new PromptContext
            {
                Tone = persona.Tone,
                CallName = persona.CallName,
                AssistantName = persona.AssistantName,
                Mode = ConversationMode.Agent,
                UiLanguage = uiLanguage,
                Workspace = workspace,
                Permission = permission,
                Sandboxed = Security.On(Flyknit.Core.Security.SecuritySettings.Sandbox),
                Query = prompt,
                SemanticScores = await SemanticScoresAsync(prompt, cts.Token),
                McpServers = Mcp.PromptInfo(),
            });

            var context = new ContextManager(Server, systemPrompt, null, _contextLength, ContextOptionsNow()) { Scene = Scenes.Agent, ModelId = conv.ModelId };
            context.Compacted += info => Store.SetSummary(conv.Id, info.Summary, info.UptoMessageId);
            var history = new List<ChatMessage> { ChatMessage.System(context.SystemPrompt), user };

            var headlessRun = Guid.NewGuid().ToString("N");
            var headlessTicket = Ledger.BeginRun(conv.Id, conv.Title, headlessRun, Flyknit.Core.Tasks.RunKinds.First);
            var ctx = new ToolContext
            {
                Policy = _policy,
                ConversationId = conv.Id,
                LoadedTools = LoadedToolsOf(conv.Id),
                Rules = ToolRules,
                Hooks = ToolHooks,
                UserRequest = prompt,
                Workspace = workspace,
                Permission = permission,
                GrantId = grant?.Id ?? "",
                TaskId = headlessTicket?.TaskId ?? "",
                RunId = headlessRun,
                Memory = Memory,
                Episodes = Episodes,
                Skills = Skills,
                Deleter = Security.On(Flyknit.Core.Security.SecuritySettings.DeleteProtection)
                    ? new RecycleBinDeleter()
                    : new PermanentDeleter(),
                Backup = Security.On(Flyknit.Core.Security.SecuritySettings.AutoBackup) ? _backup : null,
                RecordChange = ChangeRecorder(conv.Id, user.Id),
                Security = Security,
            };

            var loop = new AgentLoop(Server, Tools, confirm, _auditSink, AgentOptionsFor(conv, headlessTicket?.RemainingBudget), Approvals)
            {
                Interjections = InterjectionsFor(conv.Id),
                Pause = PauseGateFor(conv.Id),
                Persist = PersistFor(conv.Id),
                Advisory = AdvisoryFor(conv.Id),
            };
            var result = await loop.RunAsync(history, Scenes.Agent, ctx, WatchObserver(conv.Id, headlessTicket?.TaskId, user.Content, new HeadlessObserver()),
                useTools: true, cts.Token, conv.ModelId, context);
            Store.AddMessages(conv.Id, result.NewMessages);
            Ledger.EndRun(conv.Id, result.StopReason, result.Usage?.PromptTokens ?? 0, result.Usage?.CompletionTokens ?? 0,
                result.NewMessages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Id);
            if (result.NewMessages.LastOrDefault(m => m.Role == ChatRole.Assistant) is { } done)
            {
                RecordSkillRun(conv.Id, done.Id, result.NewMessages, result.StopReason == AgentStopReason.Completed, scheduledPrompt.SkillsPreloaded);
                RecordRunStats(conv, done.Id, result, scheduledPrompt.SkillsPreloaded);
            }
            if (context.ContextLength > 0)
            {
                _contextLength = context.ContextLength;
            }
            Log.Info($"指令会话 {conv.Id} 结束（静默）：{result.StopReason}");
            return ToOutcome(conv.Id, result.StopReason, LastAnswer(result.NewMessages));
        }
        catch (Exception ex)
        {
            Log.Error($"执行下发指令失败（会话 {conv.Id}）", ex);
            Ledger.EndRun(conv.Id, null, 0, 0, null, ex.Message);
            return new InstructionOutcome(false, "", ex.Message, conv.Id);
        }
        finally
        {
            _runs.TryRemove(conv.Id, out _);
            cts.Dispose();
            MarkRunEnded(conv.Id);
            EndProgress(conv.Id);
            ActiveRunsChanged?.Invoke(_runs.Count);
            Ledger.Finish(conv.Id);
            EndWatch(conv.Id);
        }
    }

    /// <summary>后台下发的指令：IT 已授权，确认环节一律自动放行（安全策略仍会拦阻止级操作）。</summary>
    private sealed class AutoApprove : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) =>
            Task.FromResult(ConfirmChoice.AllowOnce);
    }

    /// <summary>无界面运行，事件都丢弃（执行结果通过返回值拿）。</summary>
    private sealed class HeadlessObserver : IAgentObserver
    {
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
    }

    public void Dispose()
    {
        // 语言服务进程跟着程序退出（不留孤儿进程）
        _lspTimer?.Dispose();
        try
        {
            Lsp.Hub.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
        }
        UserTerminals.Dispose();
        // 正在录的会议：停掉麦克风和系统声音、把录音文件的长度写好（转写稿和笔记已经随时存了）
        try
        {
            Meetings?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
        }
        // 语音对话正在听：关掉麦克风和转写连接、唤醒词
        try
        {
            _voiceWakeTimer?.Dispose();
            Voice.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
        }
        _watchCts.Cancel();
        foreach (var cts in _runs.Values)
        {
            cts.Cancel();
        }
        try { _configTimer.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        try { _keepAwakeTimer?.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        try { _prTimer?.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        try { _keepAwake.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        try { Scheduler.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        try { DisposeTerminal(); } catch (Exception) { /* 尽力而为 */ }
        try { Skills.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        try { Updater.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        try { Mcp.Dispose(); } catch (Exception) { /* 尽力而为 */ }
        // 退出时别在调用方线程上同步等网络：UI 线程 .Wait 会和 Dispatcher 死锁，卡几十秒
        try
        {
            var flush = Audit.FlushAsync();
            _ = flush.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    Log.Warn("退出时审计上报出错", t.Exception?.GetBaseException());
                }
            }, TaskContinuationOptions.ExecuteSynchronously);
            flush.Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception) { /* 尽力而为 */ }
        try { Audit.Dispose(); } catch (Exception) { /* 尽力而为 */ }
    }

    /// <summary>
    /// 安全中心里的一项被用户改了。本机记一条「配置变更」，同时上报服务端——
    /// 出了事能查到是谁、什么时候关掉的。
    /// </summary>
    /// <summary>迁移包导出 / 导入：本机记一条，同时上报服务端审计（导出聊天记录属于数据外带，要查得到）。</summary>
    private void RecordMigration(string action, string summary)
    {
        Audit.Record(new AuditEntry
        {
            ToolName = "data_migration",
            Arguments = JsonSerializer.Serialize(new { action }),
            Risk = "auto",
            Decision = "auto",
            Status = action,
            Summary = summary,
        });
        try
        {
            Store.AddSecurityEvent(new SecurityEvent { Tool = "data_migration", Detail = summary, Decision = action });
        }
        catch (Exception ex)
        {
            Log.Warn("保存迁移记录失败", ex);
        }
        Log.Info(summary);
    }

    /// <summary>
    /// 启动时发现本机记录读不了（加密钥匙变了），员工同意后挪开了旧目录：本机记一条、上报 IT 审计，
    /// IT 才知道这台电脑出过这事、旧记录在哪（摘要里只有目录名，没有内容）。
    /// </summary>
    public void RecordUnreadableDataMoved(IReadOnlyList<(string From, string To)> moved)
    {
        var summary = moved.Count == 0
            ? "本机记录读不了（加密钥匙变了），挪开旧目录失败"
            : "本机记录读不了（加密钥匙变了），员工同意后旧目录已挪开：" + string.Join("；", moved.Select(m => $"{Path.GetFileName(m.From)} → {Path.GetFileName(m.To)}"));
        Audit.Record(new AuditEntry
        {
            ToolName = "data_protection",
            Arguments = JsonSerializer.Serialize(new { action = "unreadable_moved" }),
            Risk = "auto",
            Decision = "auto",
            Status = "unreadable_moved",
            Summary = summary,
        });
        try
        {
            Store.AddSecurityEvent(new SecurityEvent { Tool = "data_protection", Detail = summary, Decision = "unreadable_moved" });
        }
        catch (Exception ex)
        {
            Log.Warn("保存记录失败", ex);
        }
    }

    public void RecordSettingChange(string key, string title, string before, string after)
    {
        var detail = $"「{title}」：{before} → {after}";
        // 服务端只认这几种 decision，用 auto + status 区分，老版本服务端也收得下
        Audit.Record(new AuditEntry
        {
            ToolName = "security_settings",
            Arguments = JsonSerializer.Serialize(new { key, from = before, to = after }),
            Risk = "auto",
            Decision = "auto",
            Status = "changed",
            Summary = detail,
        });
        try
        {
            Store.AddSecurityEvent(new SecurityEvent
            {
                Tool = "security_settings",
                Detail = detail,
                Decision = "changed",
            });
        }
        catch (Exception ex)
        {
            Log.Warn("保存配置变更记录失败", ex);
        }
    }

    /// <summary>
    /// 审计出口：危险命令拦截、用户放行和拒绝都记在本机一份，同时照常上报服务端。
    /// 自动执行的只读操作不记（量大且没有安全意义）。
    /// </summary>
    private sealed class RecordingAuditSink : IAuditSink
    {
        private readonly IAuditSink _inner;
        private readonly ConversationStore _store;

        public RecordingAuditSink(IAuditSink inner, ConversationStore store)
        {
            _inner = inner;
            _store = store;
        }

        public void Record(AuditEntry entry)
        {
            _inner.Record(entry);
            var decision = entry.Decision;
            if (decision == "auto" && IsNetworkAccess(entry))
            {
                // 白名单内自动放行的联网操作也记一笔：员工和 IT 都该能看到 AI 访问过哪些网站
                decision = "allowed";
            }
            if (decision is not ("blocked" or "approved" or "remembered" or "rejected" or "allowed" or "reviewed"))
            {
                return;
            }
            try
            {
                _store.AddSecurityEvent(new SecurityEvent
                {
                    ConversationId = entry.ConversationId,
                    Scene = entry.Scene,
                    Tool = entry.ToolName,
                    Detail = Detail(entry),
                    Decision = decision,
                    // 被拦下的、AI 审核员放行的都记上理由，员工和 IT 回头能看懂为什么
                    Reason = entry.Decision is "blocked" or "reviewed" ? entry.Summary : "",
                    CreatedAt = entry.OccurredAt,
                });
            }
            catch (Exception ex)
            {
                Log.Warn("保存安全记录失败", ex);
            }
        }

        private static bool IsNetworkAccess(AuditEntry entry)
        {
            var text = ArgumentText(entry);
            return entry.ToolName switch
            {
                "open_app" => NetworkPolicy.UrlsIn(text).Count > 0 || NetworkPolicy.BareHostsIn(text).Count > 0,
                "run_shell" => NetworkPolicy.IsNetworkCommand(text) || NetworkPolicy.UrlsIn(text).Count > 0,
                _ => false,
            };
        }

        /// <summary>open_app 的网址常在启动参数里（msedge https://...），只记软件名看不出访问了哪里。</summary>
        private static string Detail(AuditEntry entry) =>
            entry.ToolName == "open_app" ? ArgumentText(entry) : ToolDetail.From(entry.Arguments);

        private static string ArgumentText(AuditEntry entry)
        {
            try
            {
                using var doc = JsonDocument.Parse(entry.Arguments);
                var root = doc.RootElement;
                string Get(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                return entry.ToolName == "open_app" ? $"{Get("name")} {Get("arguments")}".Trim() : Get("command");
            }
            catch (JsonException)
            {
                return "";
            }
        }
    }

    /// <summary>把一次运行中的事件转成界面消息。</summary>
    private sealed class RunObserver : IAgentObserver
    {
        private readonly string _id;
        private readonly IHostEvents _events;
        private readonly AgentHost? _host;

        public RunObserver(string id, IHostEvents events, AgentHost? host = null)
        {
            _id = id;
            _events = events;
            _host = host;
        }

        public void OnContent(string delta) => _events.Post(new StreamDelta("chat.delta", _id, delta));

        public void OnReasoning(string delta) => _events.Post(new StreamDelta("chat.reasoning", _id, delta));

        public void OnSources(IReadOnlyList<Flyknit.Core.Gateway.WebSource> sources) =>
            _events.Post(new
            {
                type = "chat.sources",
                conversationId = _id,
                sources = sources.Select(s => new { title = s.Title, url = s.Url, snippet = s.Snippet }).ToList(),
            });

        public void OnAssistantMessage(ChatMessage message) =>
            _events.Post(new { type = "chat.message", conversationId = _id, message = MessageDto.From(message) });

        public void OnToolMessage(ChatMessage message) =>
            _events.Post(new { type = "chat.message", conversationId = _id, message = MessageDto.From(message) });

        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision)
        {
            _host?.NoteStep(_id, summary);
            PostToolStarted(call, summary, decision);
        }

        private void PostToolStarted(ToolCall call, string summary, PolicyDecision decision) => _events.Post(new
        {
            type = "tool.started",
            conversationId = _id,
            callId = call.Id,
            name = call.Name,
            // MCP 工具的参数名各家不一样，用工具自己给的一句话；内置工具照旧取 command / path 这些
            summary = !Flyknit.Core.Mcp.McpNames.IsMcp(call.Name) && ToolDetail.From(call.ArgumentsJson) is { Length: > 0 } detail ? detail : summary,
            // 原始参数：界面展开卡片时逐项列出来，让人看得到 AI 到底拿什么去调的
            args = call.ArgumentsJson.Length > 4000 ? call.ArgumentsJson[..4000] : call.ArgumentsJson,
            risk = decision.Level switch { RiskLevel.Blocked => "blocked", RiskLevel.Confirm => "confirm", _ => "auto" },
        });

        public void OnToolFinished(ToolCall call, ToolResult result, string decision)
        {
            _events.Post(new
            {
                type = "tool.finished",
                conversationId = _id,
                callId = call.Id,
                ok = result.Ok,
                output = result.Output,
                decision,
            });
            // AI 写了 / 改了 Markdown 文稿：在右侧文档画布里打开（已经开着就刷新）
            if (result.Ok && call.Name is "write_file" or "edit_file")
            {
                foreach (var path in result.Outputs)
                {
                    _host?.NoteDocumentWritten(_id, path, _events);
                }
            }
            // 编码模式（web features/code）：AI 改了文件，代码标签里开着的刷新成改动对比，「跟随 AI」时自动打开
            if (result.Ok && call.Name is "write_file" or "edit_file" or "multi_edit" && result.Outputs.Count > 0)
            {
                _events.Post(new { type = "code.changed", conversationId = _id, paths = result.Outputs, tool = call.Name });
            }
            // 编码模式的文件树：AI 新建 / 删除了文件（命令也可能建文件，比如 npm init、git checkout）时重新列一遍
            if (result.Ok && call.Name is "write_file" or "delete_path" or "multi_edit" or "run_shell" or "git_commit")
            {
                _events.Post(new { type = "code.treeChanged", conversationId = _id, tool = call.Name });
            }
        }

        public void OnContextCompacted(CompactionInfo info)
        {
            // 由 ContextManager.Compacted 事件统一处理（保存摘要并通知界面）
        }

        /// <summary>比压缩轻的整理（裁掉较早的工具输出等）：界面在这一轮下面提示一句，员工知道上下文有人在管。</summary>
        public void OnContextTrimmed(Flyknit.Core.Context.ContextTrim trim) =>
            _events.Post(new { type = "context.trimmed", conversationId = _id, kind = trim.Kind, count = trim.Count, tokensBefore = trim.TokensBefore, tokensAfter = trim.TokensAfter });

        /// <summary>本轮产出的文件，按出现顺序去重。</summary>
        public List<string> Outputs { get; } = new();

        public void OnNotice(string text) => _events.Post(new { type = "chat.notice", conversationId = _id, text });

        /// <summary>插话交给 AI 了：放进对话里（在它前后的工具卡片之间）。</summary>
        public void OnInterjection(ChatMessage message) =>
            _events.Post(new { type = "chat.message", conversationId = _id, message = MessageDto.From(message) });

        public void OnOutputsProduced(IReadOnlyList<OutputFile> files)
        {
            foreach (var f in files)
            {
                if (!Outputs.Contains(f.Path, StringComparer.OrdinalIgnoreCase))
                {
                    Outputs.Add(f.Path);
                }
            }
            _events.Post(new
            {
                type = "files.produced",
                conversationId = _id,
                files = files.Select(f => Bridge.OutputFileDto.From(f.Path)).ToList(),
            });
        }

        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan)
        {
            PostPlan(plan);
            _host?.NotePlan();
        }

        private void PostPlan(IReadOnlyList<PlanItem> plan) => _events.Post(new
        {
            type = "plan.updated",
            conversationId = _id,
            plan = plan.Select(p => new { step = p.Step, status = p.Status }).ToList(),
        });
    }
}

public sealed record RunFinishedInfo(string ConversationId, string Title, string Answer, AgentStopReason? StopReason);

/// <summary>一条下发指令在本机执行后的结果。</summary>
public sealed record InstructionOutcome(bool Ok, string Answer, string Error, string ConversationId);
