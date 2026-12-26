using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Experts;
using Flyknit.Core.Security;

namespace Flyknit.Core.Tools;

/// <summary>
/// 开发者工具功能模块（审计 P1-02：从 AgentHost.RunAsync 里的分支搬过来，行为不变）：
/// 办事对话、IT 打开「开发者工具」（默认关）时出场，加上 grep、multi_edit、git_* 和宿主给的 PR 工具，以及开发说明。
/// 这一轮走 code 场景由宿主在扩展准备之前定（子代理扩展准备时就要读场景），判断用同一个 <see cref="ToolsFor"/>。
/// </summary>
public sealed class DeveloperToolsRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "developer_tools";

    private readonly Func<SecuritySettings?> _security;
    private readonly Func<IReadOnlyList<ITool>> _extraTools;

    /// <param name="security">当前的安全设置（每轮取一次，IT 改了马上生效）。</param>
    /// <param name="extraTools">开发者工具开着时一起给的工具（桌面端：建 PR、查状态、盯 PR）。</param>
    public DeveloperToolsRunExtension(Func<SecuritySettings?> security, Func<IReadOnlyList<ITool>>? extraTools = null)
    {
        _security = security;
        _extraTools = extraTools ?? (() => Array.Empty<ITool>());
    }

    public string Id => ExtensionId;

    /// <summary>
    /// 这一轮能用的开发者工具：办事模式、开关开着，再按专家的 disallowed_tools 减掉（专家只做减法）。
    /// 一个都不剩时返回空——连 PR 工具也不给、不放说明、不走 code 场景，和以前一样。
    /// </summary>
    public static IReadOnlyList<ITool> ToolsFor(SecuritySettings? security, ConversationMode mode, Expert? expert,
        IReadOnlyList<ITool>? extraTools = null)
    {
        var tools = DeveloperToolSet.For(security, mode == ConversationMode.Agent, t => expert is null || ExpertRuntime.Allows(expert, t));
        if (tools.Count == 0 || extraTools is not { Count: > 0 })
        {
            return tools;
        }
        return tools.Concat(extraTools.Where(t => expert is null || ExpertRuntime.Allows(expert, t))).ToList();
    }

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        var tools = ToolsFor(_security(), scope.Conversation.Mode, scope.Expert, _extraTools());
        if (tools.Count == 0)
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        return ValueTask.FromResult<RunContribution?>(new RunContribution
        {
            SystemPrompt = PromptBuilder.DeveloperGuide.Trim(),
            Tools = tools,
        });
    }
}
