using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Flyknit.Core.Security;

/// <summary>安全中心里的一项。</summary>
public sealed class SecurityItem
{
    [JsonPropertyName("value")] public object? Value { get; set; }

    /// <summary>true 表示由 IT 统一配置，这台机器上改不了。</summary>
    [JsonPropertyName("locked")] public bool Locked { get; set; } = true;

    /// <summary>bool 或 int。</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "bool";

    [JsonPropertyName("title")] public string Title { get; set; } = "";

    /// <summary>关掉它的后果。用户要关的时候原样显示给他看。</summary>
    [JsonPropertyName("risk")] public string Risk { get; set; } = "";

    [JsonPropertyName("default")] public object? Default { get; set; }
    [JsonPropertyName("min")] public int? Min { get; set; }
    [JsonPropertyName("max")] public int? Max { get; set; }

    public bool AsBool(bool fallback = true) => Value switch
    {
        bool b => b,
        System.Text.Json.JsonElement e when e.ValueKind == System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonElement e when e.ValueKind == System.Text.Json.JsonValueKind.False => false,
        _ => fallback,
    };

    public int AsInt(int fallback) => Value switch
    {
        int i => i,
        long l => (int)l,
        System.Text.Json.JsonElement e when e.ValueKind == System.Text.Json.JsonValueKind.Number && e.TryGetInt32(out var n) => n,
        _ => fallback,
    };
}

/// <summary>
/// 这台机器最终生效的安全设置。
///
/// 服务端下发「值 + 锁」，锁住的项用户改不了。本地只保存没锁住的那几项的改动，
/// 下一次下发回来时，锁住的以服务端为准——IT 随时能把一台机器收回统一管理。
/// </summary>
public sealed class SecuritySettings
{
    public const string Sandbox = "sandbox";
    public const string DeleteProtection = "delete_protection";
    public const string NetworkAllowlist = "network_allowlist";
    public const string SystemTools = "system_tools";
    public const string AutoBackup = "auto_backup";
    public const string BackupQuotaMb = "backup_quota_mb";
    public const string BatchDeleteThreshold = "batch_delete_threshold";
    public const string Notifications = "notifications";
    public const string NotificationSound = "notification_sound";

    // 学习策略：IT 可以按类别关掉 AI 的自动学习（只管 AI 自己记，不管用户在记忆面板里亲手加的）
    public const string LearnPreferences = "learn_preferences";
    public const string LearnFacts = "learn_facts";
    public const string LearnExperience = "learn_experience";
    public const string LearnEpisodes = "learn_episodes";
    public const string LearnSkills = "learn_skills";

    // 任务质量：规划提醒、产出文件检查。IT 可以先在几台机器上打开，对比效果再全厂推开
    public const string PlanGuidance = "plan_guidance";

    /// <summary>长任务模式：IT 关掉后员工不能开，已经开着的对话按普通任务跑。</summary>
    public const string LongTasks = "long_tasks";

    /// <summary>AI 浏览器（看得见的网页窗口里打开、读、点、填）。默认关闭，IT 打开后才有浏览器工具。</summary>
    public const string BrowserTools = "browser_tools";

    /// <summary>电脑操作（computer use）：AI 读取、操作 IT 允许的 Windows 程序窗口（UI Automation）。默认关闭。</summary>
    public const string ComputerUse = "computer_use";

    /// <summary>「指给我看」（docs/computer-use.md 2.2）：AI 鼠标指出点哪里、填什么，AI 自己不点。默认关、锁定；只开这个时没有点击 / 填写 / 按键工具。</summary>
    public const string ComputerGuide = "computer_guide";

    /// <summary>看图识别界面（视觉兜底，docs/computer-use.md 2.3）：读不到控件时截下这一个窗口交给 vision 场景认控件。默认关、锁定；还要电脑操作或指给我看开着。</summary>
    public const string ComputerVision = "computer_vision";

    /// <summary>演示一遍，AI 学会：录员工在浏览器 / 程序里的操作，审阅后存成技能或快捷指令（docs/demonstrations.md）。默认关闭。</summary>
    public const string Demonstrations = "demonstrations";

    /// <summary>密码保管箱：员工把账号密码存在本机（DPAPI 加密、绑定网站 / 程序），AI 登录时代填，密码不经过模型（docs/password-vault.md）。默认关闭。</summary>
    public const string PasswordVault = "password_vault";

    /// <summary>电脑操作时每一次点击、填写、按键都先问员工。默认开。</summary>
    public const string ComputerUseConfirmAll = "computer_use_confirm_all";

    /// <summary>后台命令（开发服务器、监听编译这类一直运行的程序）。默认关闭，IT 打开后 run_shell 才能 background=true。</summary>
    public const string BackgroundCommands = "background_commands";

    /// <summary>开发者工具（grep、multi_edit、git_*，任务走 code 场景）。默认关闭，IT 给写程序的同事打开。</summary>
    public const string DeveloperTools = "developer_tools";

    /// <summary>数据迁移（换电脑的迁移包：导出 / 导入对话、项目、定时任务）。默认关闭——导出聊天记录属于数据外带。</summary>
    public const string DataMigration = "data_migration";
    /// <summary>后台勾了「本任务内同意一次」的连接器，会删改数据的操作在本任务内同意一次即可（McpTool.Assess）。默认关。</summary>
    public const string McpTaskApproval = "mcp_task_approval";

    /// <summary>员工自己添加连接器（只收在线服务，见 docs/user-connectors.md）。默认关闭；放行和检查在服务端，客户端只用来显不显示入口。</summary>
    public const string UserConnectors = "user_connectors";

    /// <summary>跨电脑同步（docs/roaming.md）：同一个人的几台电脑共用快捷指令、AI 学会的技能、技能库装了哪些、自己加的连接器。
    /// 默认关闭；认人、放行在服务端，客户端只用来决定同不同步、显不显示。</summary>
    public const string Roaming = "roaming";

    /// <summary>跨电脑同步长期记忆（docs/roaming.md 第二期）：还要 <see cref="Roaming"/> 开着、员工自己勾上。默认关闭；服务端再判断一次。</summary>
    public const string RoamingMemory = "roaming_memory";

    /// <summary>跨电脑同步对话记录（docs/roaming.md 第三期）：还要 <see cref="Roaming"/> 开着；员工可以自己取消。默认关闭；服务端再判断一次。</summary>
    public const string RoamingChats = "roaming_chats";

    /// <summary>跨电脑同步第四期：模板（还要 roaming 和个人资产开着，docs/roaming.md「模板」）。</summary>
    public const string RoamingTemplates = "roaming_templates";

    /// <summary>AI 专用文件夹：员工标过的工作区里普通操作不再逐个确认（见 TrustedFolders）。默认关闭。</summary>
    public const string TrustedFolders = "trusted_folders";

    /// <summary>自动审核：员工打开后，本来要弹窗的确认先交给 AI 审核员判断（见 ActionReview）。高危照样问人。默认关闭。</summary>
    public const string AutoReview = "auto_review";

    /// <summary>子代理（spawn_agent，主助手按任务开分身去调研、干活）。默认关闭。</summary>
    public const string SubAgents = "subagents";

    /// <summary>工作区快照（开发者工具的任务每轮开始前给整个工作区拍一张，员工能一键回去，见审计 S-04）。默认关闭。</summary>
    public const string WorkspaceSnapshots = "workspace_snapshots";

    /// <summary>项目记忆（project_remember：AI 把只对某个项目有用的事记到项目里，见审计 M-03）。默认关闭。</summary>
    public const string ProjectMemory = "project_memory";

    /// <summary>语音对话（服务端按它放行转写；客户端只用来决定唤醒词能不能开）。默认关闭。</summary>
    public const string VoiceChat = "voice_chat";

    /// <summary>语音对话的唤醒词：浮层关着时用本机离线识别听「你好小飞」。默认关闭，员工还要自己打开。</summary>
    public const string VoiceWakeWord = "voice_wake_word";

    /// <summary>语音对话里说「确认 / 取消」代替点按钮（只限 Voice/VoiceConfirmRules 放行的轻操作）。默认关闭。</summary>
    public const string VoiceConfirm = "voice_confirm";

    /// <summary>命令行 / IDE 接入（flyknit -p、flyknit acp）。默认关闭，IT 给写程序的同事打开；关着时 flyknit.exe 拒绝执行任务。</summary>
    public const string CliAccess = "cli_access";

    /// <summary>沙箱任务（本机 Docker）：开发类任务在一次性容器里做、不弹确认，只能推任务分支建 PR。默认关闭。</summary>
    public const string SandboxTasks = "sandbox_tasks";
    public const string SandboxNetwork = "sandbox_network";
    public const string SandboxAllowCiChanges = "sandbox_allow_ci_changes";
    public const string SandboxCpus = "sandbox_cpus";
    public const string SandboxMemoryGb = "sandbox_memory_gb";

    /// <summary>单次任务 token 上限，单位万 tokens。0 表示不限；长任务模式按 5 倍算。</summary>
    public const string RunTokenBudget = "run_token_budget";
    /// <summary>自动压缩线「自动」档，单位万 tokens，0 = 按模型上下文长度的比例（见 Context/CompactLine）。</summary>
    public const string ContextCompactAt = "context_compact_at";
    /// <summary>员工最多能把自动压缩线调到多少，单位万 tokens，0 = 不让员工自己选。</summary>
    public const string ContextCompactMax = "context_compact_max";
    /// <summary>单个任务（同一串运行合计）的 token 上限，单位万 tokens，0 = 不限（docs/c1-unified-tasks.md 第 7 节）。</summary>
    public const string TaskTokenBudget = "task_token_budget";

    /// <summary>看门狗（docs/c3-watchdog.md）：定时检查进行中的任务有没有进展。默认关。</summary>
    public const string Watchdog = "watchdog";

    /// <summary>看门狗提醒后仍没进展就自动停下。默认关（只提醒、通知）。</summary>
    public const string WatchdogAutoStop = "watchdog_auto_stop";

    /// <summary>多久没进展算可疑（分钟，默认 10，长任务模式 ×2）。</summary>
    public const string WatchdogMinutes = "watchdog_minutes";

    /// <summary>调度（docs/c2-router.md）：钉钉 / 企业微信的追问归到原任务、问进度按账本回复、重复事件合并。默认关。</summary>
    public const string Router = "router";

    /// <summary>调度：一句话里的几件事给拆分建议，员工确认后分开做。默认关。</summary>
    public const string RouterSplit = "router_split";

    /// <summary>分开做时同时做几件（1～3，默认 1 = 一件接一件）；大于 1 时写操作全局排队。</summary>
    public const string RouterParallel = "router_parallel";

    /// <summary>
    /// 拆开的几件在独立的沙箱 / 工作副本里各自改代码、各出 PR（docs/c4-parallel-writes.md）。默认关。
    /// 还要「分开做」「开发者工具」打开、「同时做几件」≥ 2，工作区是 git 仓库。
    /// </summary>
    public const string IsolatedWrites = "isolated_writes";

    /// <summary>团队模式（docs/team-mode.md）：侧栏出现「团队」，几位专家组成团队、主助手当队长。默认关。</summary>
    public const string Teams = "teams";

    /// <summary>员工能不能自己建团队（关了只能用 IT 下发的）。</summary>
    public const string TeamCreate = "team_create";

    /// <summary>一个团队最多几位成员（2～8）。</summary>
    public const string TeamMaxMembers = "team_max_members";

    /// <summary>一次团队任务里最多几位成员同时干（1～4）。</summary>
    public const string TeamParallel = "team_parallel";

    /// <summary>一次团队任务（含队长和所有成员）的 token 上限，单位万。</summary>
    public const string TeamTokenBudget = "team_token_budget";

    /// <summary>专家、子代理一个子任务最多用多少 token，单位万（从主任务剩余预算里占）。</summary>
    public const string SubtaskTokenBudget = "subtask_token_budget";
    public const string VerifyOutputs = "verify_outputs";

    // 个性化：玩笑类语气预设（天马行空、毒舌吐槽）、自定义语气和 AI 名字
    public const string PersonaPlayful = "persona_playful";
    public const string PersonaCustom = "persona_custom";

    // 锁屏运行：能不能阻止电脑睡眠、能不能让屏幕保持常亮
    public const string KeepAwakeAllowed = "keep_awake";
    public const string KeepScreenOn = "keep_screen_on";

    /// <summary>截图提问（悬浮球菜单、全局快捷键）。</summary>
    public const string ScreenshotAsk = "screenshot_ask";

    /// <summary>允许主助手派遣专家。IT 在后台开，默认关；读取时没下发按关算。</summary>
    public const string ExpertDelegation = "expert_delegation";

    /// <summary>AI 缺信息时用选项卡片向员工提问（ask_user）。没下发按开算。</summary>
    public const string AskUser = "ask_user";

    /// <summary>「会话信息」面板里员工能不能展开上下文用量的详细拆分。没下发按能算。</summary>
    public const string ContextDetails = "context_details";

    private readonly Dictionary<string, SecurityItem> _items;

    public SecuritySettings(Dictionary<string, SecurityItem>? items = null)
    {
        _items = items ?? new Dictionary<string, SecurityItem>(StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, SecurityItem> Items => _items;

    public SecurityItem? Get(string key) => _items.TryGetValue(key, out var item) ? item : null;

    /// <summary>某一项是否开着。服务端没下发这一项时按 <paramref name="fallback"/> 算。</summary>
    public bool On(string key, bool fallback = true) => Get(key)?.AsBool(fallback) ?? fallback;

    public int Number(string key, int fallback) => Get(key)?.AsInt(fallback) ?? fallback;

    /// <summary>这台机器的用户能不能自己改这一项。</summary>
    public bool CanChange(string key) => Get(key) is { Locked: false };

    /// <summary>
    /// 用户改一项。锁住的项一律拒绝——这是整个管控模型的那条线，
    /// 界面上虽然也置灰了，但不能只靠界面拦。
    /// </summary>
    public bool TrySet(string key, object value, out string reason)
    {
        var item = Get(key);
        if (item is null)
        {
            reason = "没有这一项设置";
            return false;
        }
        if (item.Locked)
        {
            reason = "这一项由 IT 统一配置，本机不能修改";
            return false;
        }
        if (item.Kind == "int")
        {
            var number = value switch
            {
                int i => i,
                long l => (int)l,
                double d => (int)d,
                string s when int.TryParse(s, out var n) => n,
                _ => int.MinValue,
            };
            if (number == int.MinValue)
            {
                reason = "需要一个数字";
                return false;
            }
            if (item.Min is { } min) { number = Math.Max(min, number); }
            if (item.Max is { } max) { number = Math.Min(max, number); }
            item.Value = number;
        }
        else
        {
            item.Value = value switch
            {
                bool b => b,
                string s => s.Equals("true", StringComparison.OrdinalIgnoreCase),
                int i => i != 0,
                _ => item.AsBool(),
            };
        }
        reason = "";
        return true;
    }

    /// <summary>
    /// 把服务端新下发的一份合并进来。
    ///
    /// 锁住的项以服务端为准，本地改动作废；没锁的项保留用户已经改过的值，
    /// 否则每次刷新配置都会把用户的选择冲掉。
    /// </summary>
    public SecuritySettings MergeFromServer(Dictionary<string, SecurityItem> fromServer)
    {
        foreach (var (key, incoming) in fromServer)
        {
            if (_items.TryGetValue(key, out var local) && !incoming.Locked && !local.Locked)
            {
                // 这一项本来就归用户管，保留他改过的值
                incoming.Value = local.Value;
            }
            _items[key] = incoming;
        }
        // 服务端不再下发的项删掉，免得界面上留着一个管不着的开关
        foreach (var stale in _items.Keys.Where(k => !fromServer.ContainsKey(k)).ToList())
        {
            _items.Remove(stale);
        }
        return this;
    }

    /// <summary>只有没锁的项才值得存本地。</summary>
    public Dictionary<string, object?> LocalChanges() =>
        _items.Where(kv => !kv.Value.Locked).ToDictionary(kv => kv.Key, kv => kv.Value.Value);

    public void ApplyLocal(Dictionary<string, object?>? saved)
    {
        foreach (var (key, value) in saved ?? new Dictionary<string, object?>())
        {
            if (value is not null && CanChange(key))
            {
                TrySet(key, value, out _);
            }
        }
    }
}
