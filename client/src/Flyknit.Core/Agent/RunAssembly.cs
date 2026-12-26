using Flyknit.Core.Security;
using Flyknit.Core.Tasks;

namespace Flyknit.Core.Agent;

/// <summary>
/// 一次办事循环的 <see cref="AgentOptions"/> 在这里统一算（审计 R-03）。
/// 为什么：以前桌面端（聊天 / 定时 / 远程）、命令行、专家派遣、子代理各自 new AgentOptions，
/// 步数、token 上限、规划提醒 / 产出检查开关各写一份，命令行的 token 上限公式就和桌面端重复了一遍；
/// 改一处容易漏一处（比如长任务的倍数、新加的开关）。各入口只管把「自己知道的事」交进来，公式只在这里写一次。
/// 这次只收拢、不改行为：各入口算出来的值和收拢前一致（见 RunAssemblyTests）。
/// </summary>
public static class RunAssembly
{
    /// <summary>
    /// 单次任务的 token 上限：IT 在安全中心设（单位万 tokens，0 = 不限），没下发时按 <see cref="AgentOptions.DefaultMaxRunTokens"/>。
    /// 长任务模式按 <see cref="LongTaskMode.TokenFactor"/> 倍（不限的还是不限）。
    /// </summary>
    public static long RunTokenLimit(SecuritySettings security, bool longTask)
    {
        var wan = security.Number(SecuritySettings.RunTokenBudget, (int)(AgentOptions.DefaultMaxRunTokens / 10_000));
        if (wan <= 0)
        {
            return 0;
        }
        var limit = wan * 10_000L;
        return longTask ? LongTaskMode.TokenLimit(limit) : limit;
    }

    /// <summary>长任务模式的步数：不低于 <see cref="LongTaskMode.Steps"/>（平时的上限更高时照平时的）。</summary>
    public static int MaxSteps(int normal, bool longTask) => longTask ? Math.Max(normal, LongTaskMode.Steps) : normal;

    /// <summary>员工直接发起的一轮（桌面端聊天、定时 / 远程任务、命令行）。</summary>
    public sealed record MainRun
    {
        public required SecuritySettings Security { get; init; }

        /// <summary>平时的步数上限：桌面端按本机设置，命令行按 <see cref="AgentOptions.DefaultMaxSteps"/>。</summary>
        public int BaseMaxSteps { get; init; } = AgentOptions.DefaultMaxSteps;

        public bool LongTask { get; init; }

        /// <summary>另给的 token 上限（比如团队扩展给的，已按长任务换算）；空 = 按安全中心的单次上限。</summary>
        public long? RunTokens { get; init; }

        /// <summary>这个任务还剩的 token 额度（任务中心）；空 = 不限。单次上限不超过它。</summary>
        public long? TaskRemaining { get; init; }

        /// <summary>到 token 上限后会自动接着做：快到上限时不叫模型收尾。</summary>
        public bool AutoContinues { get; init; }

        public string? ToolOutputDir { get; init; }

        public bool InlineToolImages { get; init; }
    }

    public static AgentOptions ForMainRun(MainRun run) => new()
    {
        InlineToolImages = run.InlineToolImages,
        MaxSteps = MaxSteps(run.BaseMaxSteps, run.LongTask),
        MaxRunTokens = TaskLedger.CapRunTokens(run.RunTokens ?? RunTokenLimit(run.Security, run.LongTask), run.TaskRemaining),
        AutoContinues = run.AutoContinues,
        KeepGoingNudges = run.LongTask ? LongTaskMode.KeepGoingNudges : 0,
        PlanGuidance = run.Security.On(SecuritySettings.PlanGuidance),
        VerifyOutputs = run.Security.On(SecuritySettings.VerifyOutputs),
        ToolOutputDir = run.ToolOutputDir,
    };

    /// <summary>
    /// 派出去的专家：步数取本机设置和派遣上限里小的，token 是这次派遣分到的额度。
    /// 太长的工具结果和主任务一样落盘（toolOutputDir），只留头尾在上下文里：专家的额度比主任务小，
    /// 以前没设，一次读到的大段输出只能截断丢掉中间、也没法回头分段读。识图仍不设（专家模型不一定识图）。
    /// </summary>
    public static AgentOptions ForExpert(SecuritySettings security, int baseMaxSteps, int dispatchMaxSteps, long maxTokens, string? toolOutputDir = null) => new()
    {
        MaxSteps = Math.Min(baseMaxSteps, dispatchMaxSteps),
        PlanGuidance = security.On(SecuritySettings.PlanGuidance),
        VerifyOutputs = security.On(SecuritySettings.VerifyOutputs),
        MaxRunTokens = maxTokens,
        ToolOutputDir = toolOutputDir,
    };

    /// <summary>子代理：照主任务的设置，步数不超过子代理上限，token 是分到的额度，不做规划提醒。</summary>
    public static AgentOptions ForSubAgent(AgentOptions parent, int maxSteps, long maxTokens) => new()
    {
        MaxSteps = Math.Min(parent.MaxSteps, maxSteps),
        MaxRunTokens = maxTokens,
        PlanGuidance = false,
        VerifyOutputs = parent.VerifyOutputs,
        ToolOutputDir = parent.ToolOutputDir,
        InlineToolImages = parent.InlineToolImages,
        ToolTimeout = parent.ToolTimeout,
        MaxToolOutputChars = parent.MaxToolOutputChars,
    };
}
