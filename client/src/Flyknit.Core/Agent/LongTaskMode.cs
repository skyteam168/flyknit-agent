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

    /// <summary>
    /// 一轮里计划还没做完、模型却只回文字想收尾时，最多补几次「继续」（见 <see cref="AgentOptions.KeepGoingNudges"/>）。
    /// 补过之后模型还是只回文字（它坚持要停，多半是真要员工拿主意）就照常结束，不会一直顶着它。
    /// </summary>
    public const int KeepGoingNudges = 3;

    /// <summary>补的那句「继续」：员工在对话里看得到，所以写成人话。</summary>
    public static string KeepGoingText(int openSteps) =>
        $"继续（长任务模式：计划里还有 {openSteps} 步没完成，接着做，不用停下来问我）";

    /// <summary>随那句「继续」只给模型看的说明。</summary>
    public const string KeepGoingGuidance =
        "员工开了长任务模式，意思是让你一口气做完，中途不用停下汇报或问「要不要继续」。" +
        "对照计划接着做没完成的步骤；做完一步用 update_plan 勾掉。" +
        "只有真的缺员工才能给的信息、或者要员工在几个方案里拿主意时，才用 ask_user 问（不要只在回答里问）。" +
        "计划里的步骤确实不用做了，就用 update_plan 把它改掉，再给最终回答。";

    /// <summary>长任务模式下的 token 上限：0（不限）保持不限。</summary>
    public static long TokenLimit(long normal) => normal <= 0 ? 0 : normal * TokenFactor;
}
