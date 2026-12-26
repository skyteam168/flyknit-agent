namespace Flyknit.Core.Agent;

/// <summary>
/// 长任务模式的规则：桌面端（对话里的开关）和命令行（flyknit -p --long）共用一套数字，行为一致。
/// 安全中心 <c>long_tasks</c>（默认开）关掉时两边都不能用。
/// </summary>
public static class LongTaskMode
{
    /// <summary>每一轮最多走的步数（本机设置更大时用本机的）。</summary>
    public const int Steps = 300;

    /// <summary>一轮走到步数 / token 上限后最多自动接着做几次（之后停下等人）。</summary>
    public const int MaxAutoContinues = 5;

    /// <summary>单次任务的 token 上限是普通任务的几倍。</summary>
    public const int TokenFactor = 5;

    /// <summary>
    /// 这一轮停下的原因能不能自动接着做：走到步数上限、或 token 用到上限。
    /// 连续没有进展、原地打转、出错、被停止都不续——再跑也是原地打转，要人来看。
    /// </summary>
    public static bool Resumable(AgentRunResult result) =>
        result.StopReason == AgentStopReason.MaxSteps
        || (result.StopReason == AgentStopReason.Budget && result.BudgetByTokens);

    /// <summary>自动接着做时发给模型的话（第 n 次，从 1 起）。</summary>
    public static string ContinueText(int n) =>
        $"继续（长任务模式自动接着做，第 {n}/{MaxAutoContinues} 次）。先对照计划看看已经完成了哪些、还差什么，再接着做。";

    /// <summary>长任务模式下的 token 上限：0（不限）保持不限。</summary>
    public static long TokenLimit(long normal) => normal <= 0 ? 0 : normal * TokenFactor;
}
