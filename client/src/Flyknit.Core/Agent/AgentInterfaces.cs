using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Agent;

public enum ConfirmChoice
{
    /// <summary>只允许这一次。</summary>
    AllowOnce,

    /// <summary>本次任务内同类操作不再询问（会话级临时授权，任务结束后失效）。</summary>
    AllowForSession,

    /// <summary>允许，并且以后完全相同的操作不再询问（持久化规则）。</summary>
    AllowAlways,

    Reject,

    /// <summary>旧版选项，等同于 AllowAlways。用于兼容旧 UI。</summary>
    [Obsolete("Use AllowAlways instead")]
    AllowForConversation = AllowAlways,
}

public sealed class ConfirmRequest
{
    public required string ConversationId { get; init; }
    public required ToolCall Call { get; init; }
    public required string Summary { get; init; }
    public required PolicyDecision Decision { get; init; }

    /// <summary>模型在调用工具前给出的说明，作为“理由”显示给用户。</summary>
    public string Rationale { get; init; } = "";

    /// <summary>谁在请求：为空是主助手自己；派遣出去的专家在干活时填专家。</summary>
    public ConfirmActor? Actor { get; init; }

    /// <summary>
    /// 派遣时的一次授权（docs/approval-p0.md 第 5 节）：这位专家这次可能要用的工具（「MES · 查询工单」）。
    /// 不为空时卡片是「这次派遣内都直接执行 / 用到时逐条问我」，不是针对某一个调用。老界面不认这个字段，照普通确认显示。
    /// </summary>
    public IReadOnlyList<string>? Bundle { get; init; }

    /// <summary>合并卡上这一项要员工自己勾（高危、污染模式、IT 规定必须确认的），「全部允许」不包括它。</summary>
    public bool MustTick => Decision.Effect == Security.CommandEffect.Destructive || Decision.AlwaysAsk;
}

/// <summary>
/// 能把同一步里的几个确认合成一张卡问一次的宿主（桌面端界面）。
/// 命令行、IDE、手机端、专家子任务的确认不实现它，照旧一个一个问。
/// </summary>
public interface IBatchConfirmationHandler
{
    /// <summary>现在能不能合并（比如外面包了一层、里面那层不支持时为 false）。</summary>
    bool CanBatch { get; }

    /// <summary>
    /// 一次问好几个。返回 调用 ID → 选择；没出现在结果里的 = 员工没表态，执行到它时再单独问。
    /// 「全部允许」不能替员工勾 <see cref="ConfirmRequest.MustTick"/> 的项。
    /// </summary>
    Task<IReadOnlyDictionary<string, ConfirmChoice>> ConfirmBatchAsync(IReadOnlyList<ConfirmRequest> requests, CancellationToken ct);
}

/// <summary>请求确认的专家（确认卡片上显示「XX 专家 请求执行」）。</summary>
public sealed record ConfirmActor(string ExpertId, string Name, string Avatar, string SubtaskId);

public interface IConfirmationHandler
{
    Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct);
}

public interface IAuditSink
{
    void Record(AuditEntry entry);
}

public sealed class NullAuditSink : IAuditSink
{
    public void Record(AuditEntry entry)
    {
    }
}

/// <summary>Agent 运行过程中的事件，界面据此实时刷新。</summary>
public interface IAgentObserver : IStreamSink
{
    void OnAssistantMessage(ChatMessage message);
    void OnToolStarted(ToolCall call, string summary, PolicyDecision decision);
    void OnToolFinished(ToolCall call, ToolResult result, string decision);
    void OnToolMessage(ChatMessage message);
    void OnPlanUpdated(IReadOnlyList<PlanItem> plan);

    /// <summary>上下文被自动压缩。</summary>
    void OnContextCompacted(Context.CompactionInfo info)
    {
    }

    /// <summary>上下文做了一次比压缩轻的整理（裁掉较早的工具输出、去掉较早几轮的资料）。界面据此提示一句。</summary>
    void OnContextTrimmed(Context.ContextTrim trim)
    {
    }

    /// <summary>运行中用户补充的话（插话）已经交给模型：界面把它放进对话里。</summary>
    void OnInterjection(ChatMessage message)
    {
    }

    /// <summary>任务产出了文件（新增或改动）。界面据此给出打开 / 预览的卡片。</summary>
    void OnOutputsProduced(IReadOnlyList<OutputFile> files)
    {
    }

    /// <summary>运行中的一条提示（例如内容被审核拦截后省略重试），显示给用户但不算回答。</summary>
    void OnNotice(string text)
    {
    }
}

public sealed class AgentOptions
{
    /// <summary>
    /// 一轮最多调用多少次模型。只是最后的保险：真正防空转靠 <see cref="LoopGuard"/>（重复同一个操作会被提醒、再犯就停），
    /// 上下文过长靠 ContextManager 压缩，所以这里可以放得比较宽，长任务不会中途被打断。
    /// </summary>
    public int MaxSteps { get; init; } = DefaultMaxSteps;

    public const int DefaultMaxSteps = 100;

    /// <summary>
    /// 一次任务最多用多少 token（每次调用模型的输入 + 输出累计）。到 70% 提醒收尾，用完就停下总结。0 表示不限。
    /// 防的是「每一步都不一样、但一直做不完」的长任务把 token 烧光——这种 <see cref="LoopGuard"/> 认不出来。
    /// </summary>
    public long MaxRunTokens { get; init; } = DefaultMaxRunTokens;

    /// <summary>
    /// 用到 token 上限后宿主会自动接着做（长任务模式，且不是钉钉 / 手机发来的任务）：快到上限时提醒模型「记好进度、会接着做」，
    /// 而不是「收尾」（见 <see cref="RunBudget.AutoContinues"/>）。
    /// </summary>
    public bool AutoContinues { get; init; }

    /// <summary>
    /// 长任务模式：计划还没做完、模型却只回一段话就想收尾时（常见的是「前几步做完了，要继续吗？」），最多补几次「继续」。
    /// 0 = 不补（普通任务：模型停下就是停下）。见 <see cref="LongTaskMode.KeepGoingNudges"/>。
    /// </summary>
    public int KeepGoingNudges { get; init; }

    public const long DefaultMaxRunTokens = 2_000_000;

    /// <summary>每隔多少步提醒模型对照计划自查一次（不停下）。0 表示不提醒。</summary>
    public int CheckpointInterval { get; init; } = 25;

    /// <summary>因步数上限或空转暂停时，先让模型不调工具总结一次做到哪了。</summary>
    public bool WrapUpOnPause { get; init; } = true;
    public TimeSpan ToolTimeout { get; init; } = TimeSpan.FromMinutes(10);
    public int MaxToolOutputChars { get; init; } = ToolResult.DefaultMaxChars;

    /// <summary>太长的工具结果存到这个目录（见 ToolOutputSpill）；为空时照旧截断。</summary>
    public string? ToolOutputDir { get; init; }

    /// <summary>这个场景的模型支持识图：工具返回的图片下一步一起发给它（见 <see cref="ChatRequest.InlineToolImages"/>）。</summary>
    public bool InlineToolImages { get; init; }

    /// <summary>连续多少次工具失败后停止，避免死循环。</summary>
    public int MaxConsecutiveFailures { get; init; } = 4;

    /// <summary>
    /// 规划提醒（只提醒，不拦截）：做了几步还没列计划时提醒一次；有计划时，连续失败或原地打转就提醒先改计划。
    /// 由 IT 在安全中心开关（plan_guidance）。
    /// </summary>
    public bool PlanGuidance { get; init; } = true;

    /// <summary>没列计划时，做了几次操作后提醒一次。简单任务两三步就完了，不会被打扰。</summary>
    public int PlanNudgeAfter { get; init; } = 3;

    /// <summary>有未完成的计划时，连续这么多次操作没更新计划就提醒一次（每次更新计划后重新计）。</summary>
    public int PlanStaleAfter { get; init; } = 5;

    /// <summary>
    /// 检查产出文件（存在、不是空的、能打开，以及行数页数），结果附在工具结果后面给模型看；
    /// 最后回答前再查一遍，有问题在回答末尾注明。由 IT 在安全中心开关（verify_outputs）。
    /// </summary>
    public bool VerifyOutputs { get; init; } = true;

    /// <summary>
    /// 交付前核对：这一轮工具调用到这么多次（或中途压缩过上下文）之后第一次出现新的产出文件时，
    /// 提醒模型交差前回原文件抽查几条（只提醒一次）。随 <see cref="VerifyOutputs"/> 开关；0 = 不做。
    /// </summary>
    public int DeliveryCheckAfterCalls { get; init; } = 30;
}

public enum AgentStopReason
{
    Completed,
    MaxSteps,
    TooManyFailures,
    Cancelled,

    /// <summary>反复做同一个操作没有进展（空转），提醒后仍然如此，主动停下。</summary>
    Stuck,

    /// <summary>模型服务返回错误（网络、鉴权、内容审核等），已经做完的部分照常保留。</summary>
    Failed,

    /// <summary>超出单次任务的预算（累计 token 用完，或连续多轮没有新进展），停下总结做到哪了。</summary>
    Budget,
}

public sealed class AgentRunResult
{
    public required AgentStopReason StopReason { get; init; }

    /// <summary>本次运行的完整链路：每一步做了什么、花了多久、用了多少 token。</summary>
    public Trace? Trace { get; init; }

    /// <summary>本次运行新产生的消息（assistant 与 tool），需要保存到会话。</summary>
    public required IReadOnlyList<ChatMessage> NewMessages { get; init; }

    public string? ModelName { get; init; }

    /// <summary>本次运行所有模型调用的 token 用量合计。</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>运行中发生的上下文压缩（最后一次）。</summary>
    public Context.CompactionInfo? Compaction { get; init; }

    /// <summary>调用了几次模型、几次工具（统计任务效果用）。</summary>
    public int Steps { get; init; }
    public int ToolCalls { get; init; }

    /// <summary>产出文件检查发现的问题（过程中发现过的 + 最后仍然存在的）。</summary>
    public int OutputProblems { get; init; }
    public int OutputProblemsAtEnd { get; init; }

    /// <summary>是否提醒过列计划 / 改计划。</summary>
    public bool PlanNudged { get; init; }
    public bool ReplanNudged { get; init; }

    /// <summary>计划被改了几次（换了要做的事，不算勾掉完成的步骤）、最长连续几轮没有新进展。</summary>
    public int Replans { get; init; }
    public int MaxNoProgressStreak { get; init; }

    /// <summary>空转 / 预算提醒了几次（链路和统计用）。</summary>
    public int GuardNudges { get; init; }

    /// <summary>计入预算的 token（含估算和派遣专家用掉的）。</summary>
    public long BudgetTokens { get; init; }

    /// <summary>因预算停下时：是 token 用到上限（true），还是连续没有进展（false）。</summary>
    public bool BudgetByTokens { get; init; }

    /// <summary>
    /// 因预算停下时给人看的原因（审计 R-06）：Budget 这一个停止原因其实是两件事——token 用到上限，或者连续几轮没有进展。
    /// 以前一律说「预算用完了」，员工以为调大额度就行，其实是 AI 在原地打转。停止原因的值（协议、统计）不变，只是说清楚。
    /// </summary>
    public static string BudgetText(bool byTokens) => byTokens ? "这次任务的 token 预算用完了" : "连续几轮没有新的进展";

    /// <summary>这次运行的 token 上限（0 表示不限）。</summary>
    public long BudgetLimit { get; init; }

    /// <summary>上游没报用量、按估算计的模型调用次数。</summary>
    public int EstimatedCalls { get; init; }
}
