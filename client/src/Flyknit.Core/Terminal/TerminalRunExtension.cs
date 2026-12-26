using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Experts;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Terminal;

/// <summary>
/// 后台命令功能模块（审计 P1-02：从 AgentHost.RunAsync 里的分支搬过来，行为不变）：
/// IT 打开「后台命令」、办事对话、这一轮有 run_shell（专家没禁掉它）时出场，加上 shell_output / shell_stop 和用法说明。
/// 提示词和工具一起出场、一起缺席，不会出现「说明里有、工具表里没有」。
/// </summary>
public sealed class TerminalRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "background_commands";

    private readonly Func<bool> _enabled;
    private readonly Func<ITool?> _shell;

    /// <param name="enabled">安全中心「后台命令」开关。</param>
    /// <param name="shell">这台电脑注册的 run_shell（没有就是 null）。</param>
    public TerminalRunExtension(Func<bool> enabled, Func<ITool?> shell)
    {
        _enabled = enabled;
        _shell = shell;
    }

    public string Id => ExtensionId;

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        if (scope.Conversation.Mode != ConversationMode.Agent || !_enabled() || _shell() is not { } shell
            || (scope.Expert is { } expert && !ExpertRuntime.Allows(expert, shell)))
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        return ValueTask.FromResult<RunContribution?>(new RunContribution
        {
            SystemPrompt = PromptBuilder.TerminalGuide.Trim(),
            // 专家对话里宿主还会按专家的限制再筛一遍
            Tools = TerminalToolSet.All,
        });
    }
}
