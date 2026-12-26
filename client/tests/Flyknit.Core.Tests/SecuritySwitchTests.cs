using System.Text.Json;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 安全中心里的开关，必须真的管住事。
///
/// 这组测试是补一个已经发生过的问题：system_tools、sandbox、command_policy 三项
/// 服务端下发了、界面画出来了、客户端常量也定义了，但**没有任何代码读过它们**。
/// 后台显示「系统级工具：已禁用」，而 wmic 和 schtasks /create 照跑。
/// 一个显示为关、实际是开的安全开关，比没有这个开关更糟——它让人据此做判断。
///
/// 所以每加一个开关，这里就要有一条「关着时真的做不到」的测试。
/// </summary>
public class SecuritySwitchTests
{
    private static ToolContext Context(
        PermissionMode permission = PermissionMode.Workspace,
        bool systemTools = false,
        bool sandbox = true,
        string? workspace = null)
    {
        var security = new SecuritySettings(new Dictionary<string, SecurityItem>
        {
            [SecuritySettings.SystemTools] = new() { Value = systemTools, Locked = true },
            [SecuritySettings.Sandbox] = new() { Value = sandbox, Locked = true },
            [SecuritySettings.NetworkAllowlist] = new() { Value = false, Locked = true },
        });
        return new ToolContext
        {
            Policy = CommandPolicy.Default(),
            ConversationId = "c1",
            Workspace = workspace ?? Directory.CreateTempSubdirectory("flyknit-switch").FullName,
            Permission = permission,
            Security = security,
        };
    }

    private static JsonElement Args(string command) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new { command })).RootElement.Clone();

    // ---------- 系统级工具 ----------

    [Theory]
    // cmd 那套
    [InlineData("reg add HKLM\\Software\\Microsoft\\Windows\\CurrentVersion\\Run /v x /d evil.exe /f")]
    [InlineData("reg delete HKCU\\Software\\Test /f")]
    [InlineData("regedit /s payload.reg")]
    [InlineData("sc config windefend start= disabled")]
    [InlineData("sc create backdoor binPath= C:\\evil.exe")]
    [InlineData("net stop windefend")]
    [InlineData("schtasks /create /tn backdoor /tr evil.exe /sc onlogon")]
    [InlineData("wmic process call create calc.exe")]
    // PowerShell 那套干的是同一件事，只拦前者等于没拦
    [InlineData("Set-ItemProperty -Path 'HKLM:\\Software\\Test' -Name x -Value 1")]
    [InlineData("New-Item -Path HKCU:\\Software\\Evil")]
    [InlineData("Set-Service -Name windefend -StartupType Disabled")]
    [InlineData("Stop-Service windefend")]
    [InlineData("Register-ScheduledTask -TaskName backdoor -Action $a")]
    [InlineData("Invoke-CimMethod -ClassName Win32_Process -MethodName Create")]
    public void SystemToolsOffBlocksThem(string command)
    {
        var d = new RunShellTool().Assess(Args(command), Context(systemTools: false));
        Assert.Equal(RiskLevel.Blocked, d.Level);
        Assert.Contains("系统级工具", d.Reason);
    }

    [Theory]
    [InlineData("reg query HKLM\\Software\\Microsoft\\Windows\\CurrentVersion")]
    [InlineData("sc query windefend")]
    [InlineData("Get-Service windefend")]
    [InlineData("Get-CimInstance Win32_OperatingSystem")]
    [InlineData("dir C:\\Windows")]
    [InlineData("python regedit_notes.py")]
    [InlineData("copy sc.txt backup\\sc.txt")]
    public void LookingIsStillFine(string command)
    {
        // 查询不改东西，没必要连看一眼都拦——拦了只会逼人去用别的办法
        var d = new RunShellTool().Assess(Args(command), Context(systemTools: false));
        Assert.NotEqual(RiskLevel.Blocked, d.Level);
    }

    [Fact]
    public void SystemToolsOnLetsThemThroughToTheNormalRules()
    {
        // 打开不等于放行：命令回到原来的分级里，该确认还是要确认
        var d = new RunShellTool().Assess(Args("schtasks /create /tn 备份 /tr backup.bat /sc daily"),
                                          Context(systemTools: true));
        Assert.NotEqual(RiskLevel.Blocked, d.Level);
    }

    [Theory]
    [InlineData("sc config windefend start= disabled")]
    [InlineData("reg add HKLM\\Software\\Test /v x /d 1 /f")]
    [InlineData("Set-Service -Name windefend -StartupType Disabled")]
    public void TheBaselineRulesStillBlockTheWorstOnesEvenWithTheSwitchOn(string command)
    {
        // 这几条在 default-policy.json 里是硬拦的。开关是额外一层，不是总开关——
        // 打开它不该把基线规则一起打开
        var d = new RunShellTool().Assess(Args(command), Context(systemTools: true));
        Assert.Equal(RiskLevel.Blocked, d.Level);
    }

    [Fact]
    public void OpenAppCannotGoAroundTheSwitch()
    {
        // run_shell 拦住了但 open_app 放行，等于没拦
        Assert.NotNull(SystemToolPolicy.Evaluate("regedit /s payload.reg", allowed: false));
        Assert.Null(SystemToolPolicy.Evaluate("regedit /s payload.reg", allowed: true));
    }

    // ---------- 工作区隔离 ----------

    [Fact]
    public void SandboxCapsFullPermission()
    {
        // 隔离开着时，员工在输入框里选「完全权限」也越不过工作区
        Assert.Equal(PermissionMode.Workspace,
            Context(PermissionMode.Full, sandbox: true).EffectivePermission);
        Assert.Equal(PermissionMode.Full,
            Context(PermissionMode.Full, sandbox: false).EffectivePermission);
    }

    [Fact]
    public void SandboxDoesNotLoosenTheOtherModes()
    {
        // 这一档只会更严。关掉隔离不会把「仅可查看」变成能写
        Assert.Equal(PermissionMode.ReadOnly,
            Context(PermissionMode.ReadOnly, sandbox: false).EffectivePermission);
        Assert.Equal(PermissionMode.Workspace,
            Context(PermissionMode.Workspace, sandbox: false).EffectivePermission);
    }

    [Fact]
    public void WritingOutsideTheWorkspaceIsBlockedEvenWithFullPermission()
    {
        var ctx = Context(PermissionMode.Full, sandbox: true);
        var outside = Path.Combine(Path.GetTempPath(), "flyknit-outside", "report.xlsx");
        Assert.Equal(RiskLevel.Blocked, ctx.AssessWrite(outside).Level);

        // 给这台机器关掉隔离之后才可以
        var opened = Context(PermissionMode.Full, sandbox: false);
        Assert.NotEqual(RiskLevel.Blocked, opened.AssessWrite(outside).Level);
    }

    [Fact]
    public void CommandsStillRunOutsideOnlyWhenTheSandboxIsOff()
    {
        var ctx = Context(PermissionMode.Full, sandbox: true);
        var d = new RunShellTool().Assess(Args("del D:\\数据\\旧报表.xlsx"), ctx);
        Assert.NotEqual(RiskLevel.Auto, d.Level);
    }

    // ---------- 开关不应该悄悄消失 ----------

    [Fact]
    public void EverySwitchWeShipIsActuallyRead()
    {
        // 这条是给以后的人看的：在 SecuritySettings 里加一个常量，就要有代码读它。
        // 下面这几个都有对应的使用点；加新的请一并加测试，别让它变成画在界面上的摆设。
        var wired = new[]
        {
            SecuritySettings.Sandbox,
            // AgentHost 读这一项决定给不给任务配 AI 审核员（AutoReviewFeature.Active，见 AutoApprovalTests）
            SecuritySettings.AutoReview,
            SecuritySettings.SystemTools,
            SecuritySettings.NetworkAllowlist,
            SecuritySettings.DeleteProtection,
            SecuritySettings.AutoBackup,
            SecuritySettings.BackupQuotaMb,
            SecuritySettings.BatchDeleteThreshold,
            SecuritySettings.Notifications,
            SecuritySettings.NotificationSound,
            // 学习策略：LearningPolicy.From 读，复盘和 memory_write 据此跳过（见 MemoryPhase3Tests）
            SecuritySettings.LearnPreferences,
            SecuritySettings.LearnFacts,
            SecuritySettings.LearnExperience,
            SecuritySettings.LearnEpisodes,
            SecuritySettings.LearnSkills,
            // AgentHost 读这两项填 AgentOptions（见 AgentQualityTests）
            SecuritySettings.PlanGuidance,
            SecuritySettings.VerifyOutputs,
            // AgentHost 读这几项：能选哪些语气、能不能锁屏运行（见 PersonalizationTests）
            SecuritySettings.PersonaPlayful,
            SecuritySettings.PersonaCustom,
            SecuritySettings.KeepAwakeAllowed,
            SecuritySettings.KeepScreenOn,
            // App 读这一项：悬浮球菜单里有没有「截图提问」、快捷键截图前再挡一道
            SecuritySettings.ScreenshotAsk,
            // AgentHost 读这一项决定主助手能不能派遣专家；ExpertDispatcher 每次派遣、每次工具调用前再看（见 DelegationTests）
            SecuritySettings.ExpertDelegation,
            // AgentHost 读这一项决定这一轮有没有 ask_user（见 AskUserTests）
            SecuritySettings.AskUser,
            // WebBridge 读这一项推给界面：会话信息面板能不能展开详细拆分
            SecuritySettings.ContextDetails,
            // AgentHost.LongModeOn / SetLongMode 读这一项：IT 关掉后长任务模式打不开；WebBridge 推给界面决定显不显示开关
            SecuritySettings.LongTasks,
            // AgentHost.BrowserToolsFor 读这一项：关着（默认）时这一轮没有浏览器工具
            SecuritySettings.BrowserTools,
            // AgentHost.Desktop 读这两项：电脑操作开关（DesktopRunExtension 出不出场）、每一步都先确认（DesktopOptions.ConfirmEveryAction，见 DesktopTests）
            SecuritySettings.ComputerUse,
            SecuritySettings.ComputerUseConfirmAll,
            // AgentHost 读这一项：只开它时 desktop_* 只有读和指（DesktopRunExtension 的 guideEnabled，见 DesktopGuideTests）
            SecuritySettings.ComputerGuide,
            // AgentHost 读这一项：看图识别界面（DesktopRunExtension 的 visionEnabled，见 DesktopVisionTests）
            SecuritySettings.ComputerVision,
            // AgentHost 读这一项决定这一轮有没有 shell_output / shell_stop 和提示词；RunShellTool 执行 background=true 前再看（见 TerminalTests）
            SecuritySettings.BackgroundCommands,
            // AgentHost.DeveloperToolsFor → DeveloperToolSet.For 读这一项：关着（默认）时没有 grep / multi_edit / git_*，场景仍是 agent（见 DeveloperToolsTests）
            SecuritySettings.DeveloperTools,
            // AgentHost 读这一项（SubAgentRunner.Enabled）：关着（默认）时主助手没有 spawn_agent（见 SubAgentTests）
            SecuritySettings.SubAgents,
            SecuritySettings.WorkspaceSnapshots,
            // HeadlessAccess.Problem 读这一项：关着（默认）时 flyknit -p 和 flyknit acp 都不执行任务（见 HeadlessTests）
            SecuritySettings.CliAccess,
            // SandboxSettings.Enabled 读这一项（还要开发者工具）：关着（默认）时没有沙箱开关，AgentHost 不起容器（见 SandboxTests）
            SecuritySettings.SandboxTasks,
            // SandboxSettings.Options 读下面四项：容器联网、出口许不许改 CI 配置、CPU、内存
            SecuritySettings.SandboxNetwork,
            SecuritySettings.SandboxAllowCiChanges,
            SecuritySettings.SandboxCpus,
            SecuritySettings.SandboxMemoryGb,
            // AgentHost.RunTokenLimit 读这一项填 AgentOptions.MaxRunTokens（长任务 ×5）；撞到 token 上限时长任务自动接着做
            SecuritySettings.RunTokenBudget,
            // AgentHost.RefreshTaskBudget 读这一项填 TaskLedger.DefaultBudget；每轮按任务剩余预算收紧 MaxRunTokens（见 TaskLedgerTests）
            SecuritySettings.TaskTokenBudget,
            // AgentHost.ContextOptionsNow / HeadlessSession 读这两项：自动压缩线的「自动」档和员工能选到的上限（见 ContextCompactLineTests）
            SecuritySettings.ContextCompactAt,
            SecuritySettings.ContextCompactMax,
            // AgentHost.Watchdog 读这三项：关着（默认）时不检查；自动停止默认关；阈值分钟数（见 WatchdogTests）
            SecuritySettings.Watchdog,
            SecuritySettings.WatchdogAutoStop,
            SecuritySettings.WatchdogMinutes,
            // AgentHost.Router 读这三项：钉钉追问归档 / 问进度 / 事件合并；拆分建议；分开做时同时做几件（见 RouterTests）
            SecuritySettings.Router,
            SecuritySettings.RouterSplit,
            SecuritySettings.RouterParallel,
            // AgentHost.IsolationForAsync 读这一项：拆开的几件在独立的沙箱 / worktree 里各自改代码（见 WorktreeTests）
            SecuritySettings.IsolatedWrites,
            // AgentHost.Teams 读这三项：团队模式开关（关着时侧栏没有「团队」、不拉列表）、员工能否自建、成员上限（编辑器用）
            SecuritySettings.Teams,
            SecuritySettings.TeamCreate,
            SecuritySettings.TeamMaxMembers,
            // AgentHost.Teams 读这两项：团队调度同时干活的成员数（TeamScheduler.Parallel）、团队对话一轮的 token 上限（AgentOptionsFor）
            SecuritySettings.TeamParallel,
            SecuritySettings.TeamTokenBudget,
            // AgentHost.SubtaskTokenCap 读它：派专家、开子代理时最多从主任务剩余预算里占多少（见 SubAgentTests.LimitsFollowTheSecuritySetting…）
            SecuritySettings.SubtaskTokenBudget,
            // ToolContext.TrustedWorkspace 读它：员工标的 AI 专用文件夹，IT 允许时里面的普通操作不再逐个确认（见 TrustedFolderTests）
            SecuritySettings.TrustedFolders,
            // AgentHost.Migration 读它：换电脑的迁移包能不能导出 / 导入（见 MigrationTests）
            SecuritySettings.DataMigration,
            // AgentHost.CreateDemonstrations 读它：关着（默认）时没有「演示一遍」入口，录到一半关了就停（见 DemonstrationTests）
            SecuritySettings.Demonstrations,
            // AgentHost.VaultEnabled 读它：密码保管箱的代填工具和「我的」里的入口（见 CredentialVaultTests）
            SecuritySettings.PasswordVault,
            // McpTool.Assess 读它：后台勾了「本任务内同意一次」的连接器，会删改数据的操作本任务内同意一次即可（见 McpTests / SessionApprovalTests）
            SecuritySettings.McpTaskApproval,
            // McpUserConnectorFeature 读它：IT 打开了才显示「添加连接器」、才发添加 / 搜索请求（服务端再查一次，见 McpUserConnectorTests）
            SecuritySettings.UserConnectors,
            // AgentHost.CreateRoaming 读它：IT 打开了才和同一个人的其它电脑同步（服务端再判断一次，见 RoamingTests）
            SecuritySettings.Roaming,
            // AgentHost.CreateRoaming / RoamingFeature 读它：IT 打开了、员工自己也勾了才同步长期记忆（服务端再判断一次）
            SecuritySettings.RoamingMemory,
            // AgentHost.CreateRoaming / RoamingFeature 读它：IT 打开了才同步对话记录（员工可以取消；服务端再判断一次）
            SecuritySettings.RoamingChats,
            SecuritySettings.RoamingTemplates,
            // AgentHost 给 VoiceExtras 读这三项：唤醒词要语音对话 + 唤醒词都开（WakeAllowed）；语音确认（ConfirmAllowed，见 VoicePhase2Tests）
            SecuritySettings.VoiceChat,
            SecuritySettings.VoiceWakeWord,
            SecuritySettings.VoiceConfirm,
            // ProjectRunExtension 读它：关着（默认）时没有 project_remember、项目里记下的也不给 AI（见 ProjectMemoryTests）
            SecuritySettings.ProjectMemory,
        };
        var declared = typeof(SecuritySettings)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.Equal(declared.OrderBy(x => x, StringComparer.Ordinal),
                     wired.OrderBy(x => x, StringComparer.Ordinal));
    }
}
