using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flyknit.Client.Services;

/// <summary>本地目录约定，见 docs/architecture.md。</summary>
public static class AppPaths
{
    // Windows：%APPDATA%\Flyknit（和以前一样）；Mac：~/Library/Application Support/Flyknit
    public static string Root { get; } = Flyknit.Core.Platform.AppPaths.UserData;

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string Database => Path.Combine(Root, "data", "history.db");
    public static string Memory => Path.Combine(Root, "memory");

    /// <summary>资料库：上传和截图的副本（files）、缩略图（thumbs）。索引在 history.db。</summary>
    public static string Library => Path.Combine(Root, "library");
    /// <summary>录音纪要：录音、转写稿、笔记（只在这台电脑上）</summary>
    public static string Meetings => Path.Combine(Root, "meetings");

    /// <summary>密码保管箱（DPAPI 加密，只有这个 Windows 账号解得开，见 docs/password-vault.md）。</summary>
    public static string Credentials => Path.Combine(Root, "credentials.json");
    public static string Skills => Path.Combine(Root, "skills");
    public static string OrgSkills => Path.Combine(Root, "skills", "org");
    public static string LearnedSkills => Path.Combine(Root, "skills", "learned");

    /// <summary>
    /// 整台电脑共用的技能目录（C:\ProgramData\FlyknitBuddy\skills）。
    /// IT 拷一次，这台机器上所有 Windows 用户都能用；普通用户没有写权限，所以按企业技能处理（只读、不能卸载）。
    /// </summary>
    public static string MachineSkills { get; } = Path.Combine(Flyknit.Core.Platform.AppPaths.MachineData, "skills");
    public static string Logs => Path.Combine(Root, "logs");

    /// <summary>覆盖写之前留的原文件副本。</summary>
    public static string Backups => Path.Combine(Root, "backups");
    /// <summary>旧版「记住一模一样的命令」的文件，已不再使用。</summary>
    public static string Approvals => Path.Combine(Root, "approvals.json");

    /// <summary>自动执行规则（按命令前缀 + 工作区），取代旧的 approvals.json。</summary>
    public static string ApprovalRules => Path.Combine(Root, "approval-rules.json");

    /// <summary>默认工作区：我的文档\Flyknit。</summary>
    public static string DefaultWorkspace { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Flyknit");

    public static string Temp { get; } = Path.Combine(Path.GetTempPath(), "Flyknit");

    /// <summary>MCP 连接器用的便携 Node.js / uv / Python（从公司服务器下载），以及 npm、uv 的缓存。</summary>
    public static string Runtimes { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flyknit", "runtimes");

    public static string WebViewData { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flyknit", "WebView2");
}

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string ServerUrl { get; set; } = "";

    /// <summary>
    /// 设备令牌。内存里是明文，落盘时用 DPAPI 包一层——它等同于这台机器的身份，
    /// 和代理密码一样不该以明文躺在 settings.json 里。
    /// </summary>
    [JsonIgnore]
    public string DeviceToken { get; set; } = "";

    /// <summary>落盘用。老版本升上来时文件里是明文，读出来照用，下次保存自动包上。</summary>
    [JsonPropertyName("deviceToken")]
    public string DeviceTokenStored
    {
        get => DataProtection.Protect(DeviceToken);
        set => DeviceToken = DataProtection.Unprotect(value);
    }

    /// <summary>zh-CN / vi-VN / en-US；为空时按 Windows 区域自动选择。</summary>
    public string UiLanguage { get; set; } = "";

    /// <summary>system / light / dark</summary>
    public string Theme { get; set; } = "system";

    /// <summary>新建会话默认使用的模型（服务端模型 ID），为空表示自动。</summary>
    public int? DefaultModelId { get; set; }

    public double? BallLeft { get; set; }
    public double? BallTop { get; set; }
    public bool ShowBall { get; set; } = true;

    public double WindowWidth { get; set; } = 1040;
    public double WindowHeight { get; set; } = 720;

    /// <summary>用户添加过的工作区目录（默认工作区始终在列表中）。</summary>
    public System.Collections.Generic.List<string> Workspaces { get; set; } = new();

    /// <summary>新任务默认使用的工作区，为空时使用默认工作区。</summary>
    public string? DefaultWorkspace { get; set; }

    /// <summary>新任务默认的权限：readonly / workspace。完全权限只对单个任务生效，不会成为默认值。</summary>
    public string DefaultPermission { get; set; } = "workspace";

    /// <summary>被用户停用的技能名。</summary>
    public System.Collections.Generic.List<string> DisabledSkills { get; set; } = new();

    /// <summary>企业要求安装的技能名（服务端下发，不允许停用或卸载）。</summary>
    public System.Collections.Generic.List<string> RequiredSkills { get; set; } = new();

    /// <summary>从插件装进 org 目录的技能：插件卸载、停用或这台电脑不在范围里了就删掉。</summary>
    public System.Collections.Generic.List<string> PluginSkills { get; set; } = new();

    /// <summary>任务结束后自动复盘，学习偏好与经验。</summary>
    public bool EnableLearning { get; set; } = true;

    /// <summary>开会提醒：发现腾讯会议、钉钉、Teams 等在用麦克风时，托盘提示要不要录音纪要。默认关。</summary>
    public bool MeetingReminder { get; set; }

    /// <summary>语音对话：喊「你好小飞」唤醒（还要 IT 打开 voice_wake_word）。员工自己打开，默认关。</summary>
    public bool VoiceWake { get; set; }

    /// <summary>语音对话：AI 说话时开口就能打断。默认开。</summary>
    public bool VoiceBargeIn { get; set; } = true;

    /// <summary>自动审核：本来要弹窗的确认先交给 AI 审核员（还要 IT 打开 auto_review）。员工自己在权限菜单里打开，默认关。</summary>
    public bool AutoReview { get; set; }

    /// <summary>对话深度思考（翻译模式服务端会忽略）。默认关，避免空等很久。</summary>
    public bool DeepThinking { get; set; }

    /// <summary>对话联网搜索（仅「对话」模式，且管理员已开启）。</summary>
    public bool WebSearch { get; set; }

    /// <summary>办事模式一轮最多执行多少步（调用模型的次数）。空转另有检测，这里只是最后的保险。</summary>
    public int AgentMaxSteps { get; set; } = Flyknit.Core.Agent.AgentOptions.DefaultMaxSteps;

    /// <summary>可选的步数上限。</summary>
    public static readonly int[] AgentMaxStepsChoices = { 50, 100, 200 };

    /// <summary>员工自己选的自动压缩线，单位万 tokens，0 = 自动（用 IT 在安全中心定的）。见 Flyknit.Core.Context.CompactLine。</summary>
    public int ContextCompactAt { get; set; }

    public int ResolveAgentMaxSteps() => AgentMaxSteps is >= 10 and <= 500 ? AgentMaxSteps : Flyknit.Core.Agent.AgentOptions.DefaultMaxSteps;

    /// <summary>窗口不在前台时，用 Windows 系统通知提醒确认和任务完成。</summary>
    public bool EnableNotifications { get; set; } = true;

    /// <summary>上次关闭时窗口是否最大化。</summary>
    public bool WindowMaximized { get; set; }

    /// <summary>
    /// 界面当前的底色（跟着主题走，网页每次切换主题时告诉宿主）。窗口和 WebView2 的默认底色用它，
    /// 收起、最小化、恢复的瞬间露出来的底色就和界面一样，不会闪白；下次启动也直接用上次的颜色。
    /// </summary>
    public string WindowBackground { get; set; } = "#F4F6F9";

    /// <summary>界面字号倍率：0.85 / 0.925 / 1.0（默认）/ 1.1 / 1.25。</summary>
    public double FontScale { get; set; } = 1.0;

    /// <summary>登录 Windows 后自动启动。实际开关写在注册表的 Run 项里，这里只记用户的选择。</summary>
    public bool AutoStart { get; set; }

    /// <summary>在资源管理器的右键菜单里显示 FlyknitBuddy（默认显示）。</summary>
    public bool ExplorerMenu { get; set; } = true;

    /// <summary>锁屏运行：off / tasks（默认，只在有任务时挡住睡眠）/ awake / screen，见 KeepAwake。</summary>
    public string KeepAwakeMode { get; set; } = Flyknit.Core.Settings.KeepAwake.Tasks;

    /// <summary>回复语气预设（见 Personas）；空表示还没选过，按 soul.md 有没有被改过推断。</summary>
    public string Persona { get; set; } = "";

    /// <summary>AI 对用户的称呼、AI 的名字；空表示不指定。</summary>
    public string UserCallName { get; set; } = "";
    public string AssistantName { get; set; } = "";

    /// <summary>direct（直连）/ system（跟随系统）/ manual（手动填地址）。</summary>
    public string ProxyMode { get; set; } = "system";

    /// <summary>手动代理地址，例如 http://10.0.0.8:8080。</summary>
    public string ProxyUrl { get; set; } = "";

    public string ProxyUser { get; set; } = "";

    [JsonIgnore]
    public string ProxyPassword { get; set; } = "";

    [JsonPropertyName("proxyPassword")]
    public string ProxyPasswordStored
    {
        get => DataProtection.Protect(ProxyPassword);
        set => ProxyPassword = DataProtection.Unprotect(value);
    }

    /// <summary>通知提示音的音色：none / soft / alert（系统声音）/ chime / marimba / bell / digital / bubble（合成，见 SoundThemes）。</summary>
    public string NotificationSound { get; set; } = "none";

    /// <summary>哪些时刻响：任务做完、要你处理（确认 / 回答 / 到上限）、出错。默认都响（音色选「无」时都不响）。</summary>
    public bool SoundOnDone { get; set; } = true;
    public bool SoundOnAttention { get; set; } = true;
    public bool SoundOnFailed { get; set; } = true;

    /// <summary>安全中心里用户自己改过的项。只存没被 IT 锁住的那几项。</summary>
    public System.Collections.Generic.Dictionary<string, object?> SecurityChoices { get; set; } = new();

    /// <summary>
    /// 划词翻译的目标语言（翻译语言代码）。"auto" 表示跟界面语言走；
    /// 用户在弹窗里选过一次就记住它。原文本来就是这种语言时会自动换一个。
    /// </summary>
    public string SelectionTranslateTo { get; set; } = "auto";

    /// <summary>快捷键改动：命令 id → 按键。只存和默认不一样的，默认值变了也能跟上。</summary>
    public System.Collections.Generic.Dictionary<string, string> Shortcuts { get; set; } = new();

    /// <summary>软件别名，例如 "生产程序" → "D:\MES\client.exe"。后续由服务端下发。</summary>
    public System.Collections.Generic.Dictionary<string, string> AppAliases { get; set; } = new();

    [JsonIgnore]
    public bool IsRegistered => !string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(DeviceToken);

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), Json);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch (JsonException ex)
        {
            // 文件坏了（断电写了一半之类）：先留一份再用默认设置，下次保存会把它覆盖掉
            Log.Error("设置文件已损坏，改用默认设置", ex);
            try
            {
                var backup = $"{AppPaths.SettingsFile}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(AppPaths.SettingsFile, backup, overwrite: true);
                Log.Info($"损坏的设置文件已另存为 {backup}");
            }
            catch (Exception copyEx)
            {
                Log.Warn("备份损坏的设置文件失败", copyEx);
            }
        }
        catch (Exception ex)
        {
            Log.Error("读取设置失败", ex);
        }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.Root);
        var tmp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
    }

    /// <summary>确保默认工作区存在、在列表里（没有就放首位），去掉重复项。用户在侧栏拖过的顺序保留。</summary>
    public void EnsureWorkspaces()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DefaultWorkspace);
        }
        catch (Exception ex)
        {
            Log.Warn("创建默认工作区失败", ex);
        }
        var list = new System.Collections.Generic.List<string>();
        foreach (var w in Workspaces)
        {
            var full = NormalizeDir(w);
            if (full.Length > 0 && !list.Exists(x => x.Equals(full, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(full);
            }
        }
        if (!list.Exists(x => x.Equals(AppPaths.DefaultWorkspace, StringComparison.OrdinalIgnoreCase)))
        {
            list.Insert(0, AppPaths.DefaultWorkspace);
        }
        Workspaces = list;
    }

    public void AddWorkspace(string path)
    {
        var full = NormalizeDir(path);
        if (full.Length > 0 && !Workspaces.Exists(x => x.Equals(full, StringComparison.OrdinalIgnoreCase)))
        {
            Workspaces.Add(full);
        }
    }

    /// <summary>任务实际使用的工作区：指定的目录不存在时退回默认工作区。</summary>
    public string ResolveWorkspace(string? workspace)
    {
        foreach (var candidate in new[] { workspace, DefaultWorkspace })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
            {
                return NormalizeDir(candidate);
            }
        }
        Directory.CreateDirectory(AppPaths.DefaultWorkspace);
        return AppPaths.DefaultWorkspace;
    }

    public static string NormalizeDir(string path)
    {
        try
        {
            var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
            var root = Path.GetPathRoot(full);
            return full.Length > (root?.Length ?? 0) ? full.TrimEnd('\\', '/') : full;
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>首次启动时根据 Windows 区域选择界面语言。</summary>
    public string ResolveUiLanguage()
    {
        if (UiLanguage is "zh-CN" or "vi-VN" or "en-US")
        {
            return UiLanguage;
        }
        var culture = System.Globalization.CultureInfo.CurrentUICulture.Name;
        return culture.StartsWith("vi", StringComparison.OrdinalIgnoreCase) ? "vi-VN"
            : culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN"
            : culture.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en-US"
            : "zh-CN";
    }
}

/// <summary>简单的文件日志，按天滚动。</summary>
public static class Log
{
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.Logs);
                var file = Path.Combine(AppPaths.Logs, $"flyknit-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} {level} {message}{(ex is null ? "" : Environment.NewLine + ex)}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
