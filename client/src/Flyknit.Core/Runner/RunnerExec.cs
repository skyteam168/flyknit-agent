using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Headless;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Runner;

/// <summary>
/// 容器里跑一个执行池任务（flyknit runner-exec）：和 flyknit -p 同一个 <see cref="HeadlessSession"/>，
/// 只是配置来自服务端下发的任务包而不是员工电脑的登录。
///
/// - 需要确认的操作一律拒绝（没人在场），高危永不放行；
/// - 没有开发者工具、技能、记忆、浏览器、连接器、子代理；文件工具只碰容器里的临时目录；
/// - 审计按短期令牌报到服务端，服务端记成来源 runner、记在发起的设备名下。
/// </summary>
public static class RunnerExec
{
    /// <summary>容器里的工作目录（tmpfs，任务结束随容器一起没了）。</summary>
    public const string ContainerWorkspace = "/work";

    /// <summary>执行池里只认这两档；别的（包括 full）一律按仅可查看。</summary>
    public static PermissionMode PermissionOf(string value) =>
        value == "workspace" ? PermissionMode.Workspace : PermissionMode.ReadOnly;

    /// <summary>把任务包变成无界面会话的运行环境。gateway / audit 由调用方给（测试里换成假的）。</summary>
    public static HeadlessEnvironment BuildEnvironment(RunnerTask task, IChatGateway gateway, IAuditSink audit)
    {
        var security = new SecuritySettings();
        security.MergeFromServer(task.Security);
        return new HeadlessEnvironment
        {
            Gateway = gateway,
            Security = security,
            Policy = task.Policy is not null ? new CommandPolicy(task.Policy) : CommandPolicy.Default(),
            ToolRules = new ToolRules(task.ToolRules),
            Approvals = null, // 不读也不记「以后自动」规则：执行池里没有员工确认过的东西
            Audit = audit,
            Actor = "runner",
            Skills = null,
            ContextLength = task.ContextLength,
            Expert = task.Expert,
            Rehearsal = task.Rehearsal,
            Deleter = new PermanentDeleter(), // 容器里没有回收站，删的也只是容器里的临时文件
        };
    }

    public static async Task<RunnerResult> RunAsync(RunnerTask task, IChatGateway gateway, IAuditSink audit, string workspace, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.Text))
        {
            return RunnerResult.Fail("任务内容是空的");
        }
        Directory.CreateDirectory(workspace);
        var env = BuildEnvironment(task, gateway, audit);
        var session = new HeadlessSession(env, workspace, PermissionOf(task.Permission), "runner-" + task.Id);
        var confirm = new NonInteractiveConfirm(allowWrites: false);
        AgentRunResult result;
        try
        {
            result = await session.PromptAsync(task.Text, confirm, new QuietObserver(), ct);
        }
        catch (GatewayException ex)
        {
            return RunnerResult.Fail("模型服务出错：" + ex.Message);
        }
        var answer = result.NewMessages.LastOrDefault(m => m.Role == ChatRole.Assistant && m.Content.Length > 0)?.Content ?? "";
        if (result.StopReason == AgentStopReason.Completed)
        {
            return new RunnerResult { Status = "succeeded", Answer = answer };
        }
        return new RunnerResult
        {
            Status = "failed",
            Answer = answer,
            Error = result.StopReason switch
            {
                AgentStopReason.Cancelled => "超时，已停止",
                AgentStopReason.Failed => "模型服务出错" + ((gateway as RecordingGateway)?.LastError is { } e ? "：" + e.Message : ""),
                AgentStopReason.Budget => AgentRunResult.BudgetText(result.BudgetByTokens),
                AgentStopReason.MaxSteps => "步数到上限",
                AgentStopReason.Stuck => "反复做同一个操作没有进展",
                AgentStopReason.TooManyFailures => "连续失败太多次",
                _ => "任务没有完成",
            },
        };
    }

    private sealed class QuietObserver : IAgentObserver
    {
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
    }
}
