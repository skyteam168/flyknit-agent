using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Storage;

namespace Flyknit.Core.Agent;

/// <summary>
/// 计划模式 / 预演的说明（审计 P1-02：从 AgentHost.RunAsync 里的分支搬过来）。
/// 这一轮是不是只读由宿主按对话状态定（<see cref="RunScope.ReadOnlyRun"/>，别的扩展也看它，所以不能由某个扩展决定）；
/// 只读一轮的权限封顶、只留只读工具也由宿主做（权限要在写提示词「当前权限」之前封顶，而且不能因为少注册一个扩展就失效）。
/// 这里只放给模型看的说明：预演（定时任务）和计划模式各一段。
/// </summary>
public sealed class PlanModeRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "plan_mode";

    private readonly Func<Conversation, bool> _rehearsal;

    /// <param name="rehearsal">这个对话这一轮是不是预演（定时任务的试跑）；否则只读一轮就是计划模式。</param>
    public PlanModeRunExtension(Func<Conversation, bool> rehearsal) => _rehearsal = rehearsal;

    public string Id => ExtensionId;

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        if (!scope.ReadOnlyRun || scope.Conversation.Mode != ConversationMode.Agent)
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        var guide = _rehearsal(scope.Conversation) ? PlanMode.RehearsalGuide : PlanMode.Guide;
        return ValueTask.FromResult<RunContribution?>(new RunContribution { SystemPrompt = guide.Trim() });
    }
}
