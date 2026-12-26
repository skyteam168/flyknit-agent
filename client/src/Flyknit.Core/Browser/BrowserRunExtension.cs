using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Experts;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Browser;

/// <summary>
/// AI 浏览器功能模块（审计 P1-02：从 AgentHost.RunAsync 里的分支搬过来，行为不变）：
/// 这一轮有浏览器（办事对话、IT 打开「浏览器操作」、界面已就绪，由宿主判断）时出场，加上 browser_* 工具和用法说明。
/// 浏览器本身（窗口、登录状态）仍由宿主交给工具上下文；这里只决定工具和说明。
/// </summary>
public sealed class BrowserRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "browser_tools";

    private readonly Func<Conversation, bool> _available;

    /// <param name="available">这个对话这一轮有没有浏览器（宿主的 BrowserFor 不为 null）。</param>
    public BrowserRunExtension(Func<Conversation, bool> available) => _available = available;

    public string Id => ExtensionId;

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        if (scope.Conversation.Mode != ConversationMode.Agent || !_available(scope.Conversation))
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        // 和原来一样：专家禁了 browser_open 就不放用法说明；工具宿主按专家的限制逐个再筛
        var guide = scope.Expert is null || ExpertRuntime.Allows(scope.Expert, BrowserToolSet.All[0]);
        return ValueTask.FromResult<RunContribution?>(new RunContribution
        {
            SystemPrompt = guide ? PromptBuilder.BrowserGuide.Trim() : "",
            Tools = BrowserToolSet.All,
        });
    }
}
