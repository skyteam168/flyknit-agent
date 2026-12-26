using System.Text;
using System.Text.Json.Nodes;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;

namespace Flyknit.Core.Context;

public sealed class ContextOptions
{
    /// <summary>模型上下文长度未知时使用的默认值。</summary>
    public int DefaultContextLength { get; init; } = 131072;

    /// <summary>为模型回答预留的 token。</summary>
    public int ReserveOutputTokens { get; init; } = 8192;

    /// <summary>超过预算的这个比例时，开始裁剪较早的工具输出（微压缩）。</summary>
    /// <remarks>以前是 35%：12.8 万上下文的模型要到 4 万多 token 才开始裁，读过的大文件每一步都原样重发。</remarks>
    public double PruneRatio { get; init; } = 0.25;

    /// <summary>
    /// 攒够这么多（占预算的比例）可以省下的旧工具输出才裁一次，一次裁完。
    /// 模型服务商的提示词缓存按前缀命中：以前每一步都把「倒数第 5 条」裁掉，裁剪点每步往后挪一格，
    /// 从那条往后每一步都不命中缓存；攒一批再裁，两次裁剪之间历史前缀保持不变。
    /// </summary>
    public double PruneBatchRatio { get; init; } = 0.08;

    /// <summary>超过预算的这个比例时，把较早的对话压缩成摘要（自动压缩）。</summary>
    /// <remarks>
    /// 以前是 50%：系统提示词和工具定义每次都要带、压不掉，它们本身就可能占到预算的一半左右，
    /// 压完还是超过 50%，下一步马上又压——一个任务里一分钟压好几次。参照 Claude Code（约 90% 才压），取 75%。
    /// </remarks>
    public double CompactRatio { get; init; } = 0.75;

    /// <summary>两次压缩之间，上下文至少要再长出预算的这个比例。刚压缩完就算还偏大，也先只裁剪工具输出，不再压。</summary>
    public double MinGrowthRatio { get; init; } = 0.15;

    /// <summary>能压缩的对话（不含系统提示词、工具定义和保留的最近内容）不到预算的这个比例时不压缩：省下的不值一次模型调用。</summary>
    public double MinCompressibleRatio { get; init; } = 0.10;

    /// <summary>压缩时保留原文的最近内容占预算的比例。</summary>
    public double KeepRecentRatio { get; init; } = 0.25;

    /// <summary>最近多少条工具输出不裁剪。</summary>
    public int KeepRecentToolResults { get; init; } = 4;

    /// <summary>裁剪后每条工具输出保留的字符数。</summary>
    public int PrunedToolChars { get; init; } = 1200;

    /// <summary>
    /// 自动压缩线（token），0 = 按模型上下文长度的 <see cref="CompactRatio"/> 算。
    /// 只按比例算时，1M 上下文的模型要到七八十万 token 才压缩：长对话里每走一步都把几十万 token 重发一遍，
    /// 一个小任务十几步就是几百万。设了这个值，预算按它折算（压缩线 = 它），裁剪、保留最近内容这些比例跟着一起缩小；
    /// 比模型自己的上限还大时照模型的算。
    /// </summary>
    public int CompactAtTokens { get; init; }

    /// <summary>
    /// 新一轮开始时，去掉较早几轮附带的资料和思考（见 <see cref="ContextManager.TrimEarlierRuns"/>）。
    /// </summary>
    public bool TrimEarlierRuns { get; init; } = true;

    /// <summary>每隔几句话整批收一次（越大，提示词缓存断得越少，但旧资料留得越久）。</summary>
    public int TrimEveryTurns { get; init; } = 8;
}

/// <summary>一次压缩的结果，宿主据此保存摘要，下次对话直接从摘要之后开始。</summary>
/// <summary>压缩进度，用来在对话里显示进度条。</summary>
/// <param name="Phase">scanning（挑要压缩的部分）/ summarizing（让模型提炼）/ done</param>
public sealed record CompactionProgress(string Phase, int Percent, int MessagesCompacted);

/// <summary>
/// 一次比压缩轻的整理（不调模型）：员工在对话里看得到「整理过上下文」，不会以为对话越来越长没人管。
/// </summary>
/// <param name="Kind">tool_outputs（较早的工具输出只留开头）/ earlier_runs（去掉较早几轮附带的资料和思考）</param>
/// <param name="Count">整理了几条</param>
/// <param name="TokensBefore">整理前的估算（tool_outputs 才有；earlier_runs 为 0）</param>
/// <param name="TokensAfter">整理后的估算</param>
public sealed record ContextTrim(string Kind, int Count, int TokensBefore = 0, int TokensAfter = 0)
{
    public const string ToolOutputs = "tool_outputs";
    public const string EarlierRuns = "earlier_runs";

    /// <summary>记进运行过程（中文，给「过程」和日志看）。</summary>
    public string Describe() => Kind == EarlierRuns
        ? $"去掉较早几轮的资料和思考：{Count} 条"
        : $"较早的 {Count} 段工具输出只留开头：约 {TokensBefore:N0} → {TokensAfter:N0} tokens";
}

public sealed class CompactionInfo
{
    public required string Summary { get; init; }

    /// <summary>被摘要覆盖的最后一条消息 ID（含）。</summary>
    public required string UptoMessageId { get; init; }

    public int MessagesCompacted { get; init; }
    public int TokensBefore { get; init; }
    public int TokensAfter { get; init; }
}

/// <summary>
/// 短期记忆（工作上下文）管理，参照 Claude Code 的 auto-compact：
/// 1. 微压缩：上下文超过预算一半时，较早的大段工具输出只保留开头，需要时让模型重新读取；
/// 2. 自动压缩：超过 75% 时（两次之间对话至少再长 15%），用模型把较早的对话整理成结构化摘要，最近几轮保留原文；
/// 3. 兜底：摘要失败时更激进地裁剪工具输出，保证请求不超长。
/// 
/// 优化：后台渐进式 Session Memory
/// - Session Memory Agent 在后台异步更新摘要，不影响主 Context
/// - 首次建立：对话达到 10K tokens 后
/// - 后续更新：距上次提取新增约 5K tokens
/// - Compact 时优先使用已有的 Session Memory，减少等待
/// 
/// 摘要放在系统提示词末尾（部分模型只接受一条开头的 system 消息）。
/// </summary>
public sealed class ContextManager
{
    private readonly IChatGateway _gateway;
    private readonly ContextOptions _options;
    private readonly string _baseSystemPrompt;
    private readonly SessionMemoryAgent? _sessionMemory;

    /// <summary>当前生效的摘要（之前的对话压缩结果）。</summary>
    public string? Summary { get; private set; }

    /// <summary>Session Memory Agent（后台渐进式维护摘要）。</summary>
    public SessionMemoryAgent? SessionMemory => _sessionMemory;

    /// <summary>模型上下文长度，收到服务端响应后更新。</summary>
    public int ContextLength { get; set; }

    /// <summary>最近一次请求模型返回的真实输入 token 数。</summary>
    public int? LastPromptTokens { get; private set; }

    /// <summary>
    /// 每次请求都要带上的工具定义占多少 token。它不在 history 里，以前不算进去：几十个工具几万 token，
    /// 估算出来的上下文远小于实际发出去的，压缩一直「跳过」，每次调用都把七八万 token 原样再发一遍。
    /// </summary>
    public int ToolTokens { get; set; }

    /// <summary>上次发出去时估算的大小（history + 工具定义），和模型返回的真实值一比就知道估算偏了多少。</summary>
    private int _lastEstimate;

    /// <summary>上次压缩（或压缩失败）之后的上下文大小，用来控制两次压缩的间隔。0 = 这一轮还没压过。</summary>
    private int _lastCompactAt;

    /// <summary>真实 / 估算。估算器按字符数粗算，中文、JSON、代码的实际 token 往往更多；用真实值把它拉回来。</summary>
    private double _calibration = 1.0;

    /// <summary>压缩时使用的场景与模型（与对话一致）。</summary>
    public string Scene { get; init; } = Scenes.Agent;
    public int? ModelId { get; init; }

    public event Action<CompactionInfo>? Compacted;

    /// <summary>上一次 <see cref="PrepareAsync"/> 裁剪了较早的工具输出（没压缩时）：给界面一句「整理过上下文」。没裁为 null。</summary>
    public ContextTrim? LastTrim { get; private set; }

    /// <summary>压缩过程中的进度（界面上的进度条）。</summary>
    public event Action<CompactionProgress>? Progress;

    /// <param name="enableSessionMemory">
    /// 是否启用后台 Session Memory（渐进式更新）。默认关：宿主每轮都新建 ContextManager、状态没有存下来，
    /// 结果对话一过 1 万 token，员工每发一句就在后台把整段对话重新摘要一遍（还要再合并一次），
    /// 而摘要只有同一轮刚好要压缩时才用得上，绝大多数被丢掉。压缩时照常同步生成摘要。
    /// 要重新打开，得先把状态跟对话一起保存（sessionMemoryState）。
    /// </param>
    /// <param name="sessionMemoryState">已有的 Session Memory 状态（从上次会话恢复）。</param>
    public ContextManager(IChatGateway gateway, string baseSystemPrompt, string? existingSummary = null, int contextLength = 0, 
        ContextOptions? options = null, bool enableSessionMemory = false, SessionMemoryState? sessionMemoryState = null)
    {
        _gateway = gateway;
        _options = options ?? new ContextOptions();
        _baseSystemPrompt = baseSystemPrompt;
        Summary = string.IsNullOrWhiteSpace(existingSummary) ? null : existingSummary;
        ContextLength = contextLength;

        if (enableSessionMemory)
        {
            _sessionMemory = new SessionMemoryAgent(gateway);
            if (sessionMemoryState is not null)
            {
                _sessionMemory.LoadState(sessionMemoryState);
                // 如果有已初始化的 Session Memory，使用它的摘要
                if (sessionMemoryState.Initialized && !string.IsNullOrWhiteSpace(sessionMemoryState.Summary))
                {
                    Summary ??= sessionMemoryState.Summary;
                }
            }
        }
    }

    /// <summary>模型本身能用的输入预算（上下文长度减去给回答预留的）。</summary>
    public int ModelBudget => ModelBudgetFor(_options, ContextLength);

    /// <summary>
    /// 实际按这个预算管理上下文：设了压缩线（<see cref="ContextOptions.CompactAtTokens"/>）时按压缩线折算，
    /// 但不超过模型本身的预算。裁剪、压缩、保留最近内容的比例都按它算。
    /// </summary>
    public int Budget => BudgetFor(_options, ContextLength);

    private static int ModelBudgetFor(ContextOptions o, int contextLength) =>
        Math.Max(4096, (contextLength > 0 ? contextLength : o.DefaultContextLength) - o.ReserveOutputTokens);

    private static int BudgetFor(ContextOptions o, int contextLength) => o.CompactAtTokens > 0
        ? Math.Min(ModelBudgetFor(o, contextLength), Math.Max(4096, (int)(o.CompactAtTokens / o.CompactRatio)))
        : ModelBudgetFor(o, contextLength);

    /// <summary>按这套设置和模型上下文长度算出的自动压缩线（没有 ContextManager 时用，比如界面显示）。</summary>
    public static int CompactThresholdFor(ContextOptions o, int contextLength) => (int)(BudgetFor(o, contextLength) * o.CompactRatio);

    /// <summary>
    /// 当前的任务计划。较早的消息被压缩成摘要后，update_plan 的调用也跟着没了，模型会忘了计划走到哪一步；
    /// 所以有摘要时把计划原样（不经模型改写）附在摘要后面。
    /// </summary>
    public Func<IReadOnlyList<Tools.PlanItem>>? Plan { get; init; }

    /// <summary>系统提示词 + 摘要（+ 未完成的任务计划）。</summary>
    public string SystemPrompt
    {
        get
        {
            var prompt = WithSummary(_baseSystemPrompt, Summary);
            if (Summary is not null && Plan?.Invoke() is { Count: > 0 } plan && Tools.TaskPlan.HasOpenSteps(plan))
            {
                prompt += "\n\n" + Tools.TaskPlan.Render(plan);
            }
            return prompt;
        }
    }

    /// <summary>
    /// 摘要前的说明。以前写的是「继续工作时以此为准」：摘要只有一千来字，逐项统计的任务做到一半被压缩，
    /// 前面读到的条目没写进摘要，模型照着摘要直接交差，少了一大半还说做完了（评测里 12 条报警只交了 2 条）。
    /// 所以讲明摘要可能有漏，确切的数回原文件或笔记里核对；逐项累积的结果随手记进笔记文件，压缩后靠笔记接着做。
    /// </summary>
    public const string SummaryPreamble =
        "以下是本次对话较早部分的摘要（原文已压缩）。摘要由 AI 整理，可能有遗漏："
        + "需要确切的数字、逐项清单时，回到原文件或你记的笔记里核对，不要凭摘要估计或补全；"
        + "逐项统计、清点这类工作，把已经得到的结果随时写进一个笔记文件，之后再被压缩也能接着做。";

    public static string WithSummary(string systemPrompt, string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return systemPrompt;
        }
        return systemPrompt.TrimEnd() + "\n\n<较早对话的摘要>\n" + SummaryPreamble + "\n"
               + summary.Trim() + "\n</较早对话的摘要>";
    }

    /// <summary>校准系数的范围：最多把估算放大 3 倍，最多缩到 0.7。</summary>
    internal const double MinCalibration = 0.7, MaxCalibration = 3.0;

    /// <summary>
    /// 按真实用量更新校准系数（审计 C-06）。以前只往大了校、最低 1.0：估算器按字数粗算，碰上分词更省的模型
    /// （DeepSeek 一个汉字常常不到 0.75 token）一直估多，压缩线没到就压缩，白白丢了上下文、多花压缩的钱。
    /// 现在两个方向都校，但不对称：往大立刻跟上（估少了会超窗口），往小每次只走一半、最低 0.7（宁可早一点压缩）。
    /// </summary>
    internal static double Calibrate(double current, int realTokens, int estimatedTokens)
    {
        var ratio = Math.Clamp((double)realTokens / estimatedTokens, MinCalibration, MaxCalibration);
        return ratio >= current ? ratio : current + (ratio - current) * 0.5;
    }

    /// <summary>记录模型返回的真实用量与上下文长度。</summary>
    public void Observe(ChatTurn turn)
    {
        if (turn.ContextLength > 0)
        {
            ContextLength = turn.ContextLength;
        }
        if (turn.Usage is { PromptTokens: > 0 } usage)
        {
            LastPromptTokens = usage.PromptTokens;
            if (_lastEstimate > 0)
            {
                _calibration = Calibrate(_calibration, usage.PromptTokens, _lastEstimate);
            }
        }
    }

    /// <summary>
    /// 这次请求实际要发的 token 数：history + 工具定义的估算，再按上次真实用量校准
    /// （真实值更准，但新增的内容只能估算）。
    /// </summary>
    /// <summary>自动压缩的门槛（token）：上下文超过它时把较早的对话压成摘要。</summary>
    public int CompactThreshold => (int)(Budget * _options.CompactRatio);

    public ContextOptions Options => _options;

    public int Measure(IReadOnlyList<ChatMessage> history) =>
        (int)Math.Ceiling((TokenEstimator.Estimate(history) + ToolTokens) * _calibration);

    /// <summary>每次调用模型前执行：必要时裁剪或压缩 history（原地替换元素，不修改消息对象本身）。</summary>
    public async Task<CompactionInfo?> PrepareAsync(List<ChatMessage> history, CancellationToken ct)
    {
        LastTrim = null;
        var info = await PrepareCoreAsync(history, ct);
        // 记下这次要发出去的估算值（未校准），模型返回真实用量后据此校准
        _lastEstimate = TokenEstimator.Estimate(history) + ToolTokens;
        return info;
    }

    private async Task<CompactionInfo?> PrepareCoreAsync(List<ChatMessage> history, CancellationToken ct)
    {
        var before = Measure(history);

        if (before <= Budget * _options.PruneRatio)
        {
            // 后台 Session Memory：检查是否需要触发更新（不阻塞主流程）
            _sessionMemory?.CheckAndTrigger(history, before);
            return null;
        }

        // 攒够一批才裁（见 PruneBatchRatio）；已经接近压缩线时不等，照裁
        if (before > Budget * _options.CompactRatio
            || PrunableTokens(history, _options.KeepRecentToolResults, _options.PrunedToolChars) * _calibration >= Budget * _options.PruneBatchRatio)
        {
            var pruned = PruneToolOutputs(history, _options.KeepRecentToolResults, _options.PrunedToolChars);
            if (pruned > 0)
            {
                LastTrim = new ContextTrim(ContextTrim.ToolOutputs, pruned, before, Measure(history));
            }
        }
        if (Measure(history) <= Budget * _options.CompactRatio)
        {
            _sessionMemory?.CheckAndTrigger(history, before);
            return null;
        }
        // 刚压缩过、对话还没长多少：先不压（压不掉的系统提示词和工具定义会让它一直偏大，
        // 以前每一步都重新压一次）。快顶到上限时只做更狠的裁剪兜底
        var now = Measure(history);
        if (_lastCompactAt > 0 && now - _lastCompactAt < Budget * _options.MinGrowthRatio)
        {
            if (now > Budget * 0.9)
            {
                PruneToolOutputs(history, keepRecent: 1, keepChars: 400);
            }
            return null;
        }

        // 这一轮马上要同步压缩：不再另起后台摘要。否则同一段对话会被摘要两次（多花一次模型调用），
        // 而后台那份这次压缩又用不上

        CompactionInfo? info = null;
        try
        {
            info = await CompactAsync(history, before, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // 摘要失败时走兜底裁剪
        }

        if (Measure(history) > Budget * 0.9)
        {
            PruneToolOutputs(history, keepRecent: 1, keepChars: 400);
        }
        // 成功、失败、没什么可压都记下来：下一次至少等对话再长一截
        _lastCompactAt = Measure(history);
        return info;
    }

    /// <summary>
    /// 新一轮开始（员工刚发了一句话）时调用一次：较早几轮附带的东西已经用不上了，去掉再发。
    /// <list type="bullet">
    /// <item>旧消息上附带的技能 / 记忆 / 相似任务资料（TurnContext）：那是给当时那个问题挑的，
    /// 以前跟着每句话一直重发，聊三十句就背着三十份。</item>
    /// <item>旧的模型思考内容：下一轮用不上，推理模型的思考常常比回答还长。</item>
    /// </list>
    /// 改动已经发过的消息会让提示词缓存从那里开始失效（Anthropic 的 clear_at_least 也是为这个），所以不是每轮都收：
    /// 每 <see cref="ContextOptions.TrimEveryTurns"/> 句话整批收一次，收到上一批的边界为止。同一份记录每次算出来一样，
    /// 两次收之间「系统提示词 + 历史」的前缀不变。旧工具输出不在这里收，由 PrepareAsync 的分批裁剪处理。
    /// 不改动消息对象本身（原地换成副本），对话记录里照样是完整的。
    /// </summary>
    /// <returns>收短了几条消息。</returns>
    public int TrimEarlierRuns(List<ChatMessage> history) =>
        _options.TrimEarlierRuns ? TrimEarlierRuns(history, _options.TrimEveryTurns) : 0;

    public static int TrimEarlierRuns(List<ChatMessage> history, int everyTurns)
    {
        everyTurns = Math.Max(1, everyTurns);
        var turns = Enumerable.Range(0, history.Count)
            .Where(i => history[i].Role == ChatRole.User && history[i].Content != ContinueMarker)
            .ToList();
        // 当前这句之前有几句；按整批算边界：第 1～8 句不收，第 9 句起收前 8 句，第 17 句起收前 16 句……
        var earlier = turns.Count - 1;
        var batch = earlier / everyTurns * everyTurns;
        if (batch <= 0)
        {
            return 0;
        }
        var cut = turns[batch]; // 这一批之后第一句话的位置：它之前的都收
        var changed = 0;
        for (var i = 0; i < cut; i++)
        {
            var m = history[i];
            if (m.Role == ChatRole.User && !string.IsNullOrEmpty(m.TurnContext))
            {
                history[i] = CopyOf(m, m.Content, turnContext: null, reasoning: m.Reasoning);
                changed++;
            }
            else if (m.Role == ChatRole.Assistant && !string.IsNullOrEmpty(m.Reasoning) && m.Reasoning != TrimmedReasoning)
            {
                // 带工具调用的回答留一个占位：思考内容只回传这一种（OpenAiSerializer），字段一直在，
                // 这一轮模型第一次带着思考回答前后，发出去的前缀才一样（全清掉的话第二步会给它们补上空字段，缓存又断一次）
                history[i] = CopyOf(m, m.Content, m.TurnContext, reasoning: m.ToolCalls.Count > 0 ? TrimmedReasoning : null);
                changed++;
            }
        }
        return changed;
    }

    /// <summary>较早的思考内容去掉后，带工具调用的回答上留的占位。</summary>
    public const string TrimmedReasoning = "…";

    /// <summary>完整复制一条消息，只换正文、附带资料和思考。</summary>
    private static ChatMessage CopyOf(ChatMessage m, string content, string? turnContext, string? reasoning) => new()
    {
        Id = m.Id,
        Role = m.Role,
        Content = content,
        Reasoning = reasoning,
        ToolCalls = m.ToolCalls,
        ToolCallId = m.ToolCallId,
        ToolName = m.ToolName,
        Failed = m.Failed,
        Attachments = m.Attachments,
        CreatedAt = m.CreatedAt,
        Feedback = m.Feedback,
        ModelName = m.ModelName,
        PromptTokens = m.PromptTokens,
        CompletionTokens = m.CompletionTokens,
        Outputs = m.Outputs,
        TraceJson = m.TraceJson,
        TurnContext = turnContext,
    };

    /// <summary>
    /// 裁剪时原样保留的工具结果条数：最近 keepRecent 条，且不少于末尾那一批模型还没看过的结果。
    /// 模型一步并行读好几个文件时，结果全排在历史末尾；只按「最近 N 条」算的话，下一次调用模型前就把这一批里
    /// 靠前的几条裁成开头 1200 字，模型一眼都没看到原文，只能凭开头猜（评测里读班报统计，台账里混进了原文没有的条目）。
    /// 每条结果已经被 ToolOutputSpill 限过长度，一批原样留着撑不爆上下文。
    /// </summary>
    private static int Protected(IReadOnlyList<ChatMessage> history, int keepRecent)
    {
        var unseen = 0;
        for (var i = history.Count - 1; i >= 0 && history[i].Role == ChatRole.Tool; i--)
        {
            unseen++;
        }
        return Math.Max(keepRecent, unseen);
    }

    /// <summary>
    /// 这几个工具的结果不当普通旧输出裁（审计 C-02）：技能正文是接下来要照着做的步骤，记忆检索结果是查回来的参考，
    /// 员工的回答是员工的话——裁掉开头以外的部分，模型就只记得「读过一个技能」，步骤没了。它们一般也不长。
    /// 整段压缩成摘要时照常参与（摘要另有员工原话和计划保留）。
    /// </summary>
    internal static readonly HashSet<string> KeepWhole = new(StringComparer.Ordinal) { "load_skill", "memory_search", "ask_user" };

    /// <summary>可以裁剪的工具结果的位置：所有工具结果，去掉 KeepWhole 里那些工具的。</summary>
    private static List<int> PrunableToolIndexes(IReadOnlyList<ChatMessage> history)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var call in history.SelectMany(m => m.ToolCalls))
        {
            names[call.Id] = call.Name;
        }
        return history.Select((m, i) => (m, i))
            .Where(x => x.m.Role == ChatRole.Tool
                && !(x.m.ToolCallId is { } id && names.TryGetValue(id, out var name) && KeepWhole.Contains(name)))
            .Select(x => x.i)
            .ToList();
    }

    /// <summary>现在裁剪能省下多少 token（估算，未校准）。</summary>
    public static int PrunableTokens(IReadOnlyList<ChatMessage> history, int keepRecent, int keepChars)
    {
        var toolIndexes = PrunableToolIndexes(history);
        var saved = 0;
        foreach (var i in toolIndexes.Take(Math.Max(0, toolIndexes.Count - Protected(history, keepRecent))))
        {
            var content = history[i].Content;
            if (content.Length > keepChars + 200)
            {
                saved += TokenEstimator.Estimate(content.AsSpan(keepChars).ToString());
            }
        }
        return saved;
    }

    /// <summary>微压缩：较早的大段工具输出只保留开头。</summary>
    public static int PruneToolOutputs(List<ChatMessage> history, int keepRecent, int keepChars)
    {
        var toolIndexes = PrunableToolIndexes(history);
        var pruned = 0;
        foreach (var i in toolIndexes.Take(Math.Max(0, toolIndexes.Count - Protected(history, keepRecent))))
        {
            var m = history[i];
            if (m.Content.Length <= keepChars + 200)
            {
                continue;
            }
            history[i] = Clone(m, m.Content[..keepChars] + $"\n…（较早的工具输出已省略 {m.Content.Length - keepChars} 个字符，需要时请重新读取）");
            pruned++;
        }
        return pruned;
    }

    /// <summary>选出压缩边界：保留最近约 KeepRecentRatio 预算的原文，边界落在一条用户消息上，避免拆开工具调用与结果。</summary>
    public int FindBoundary(IReadOnlyList<ChatMessage> history)
    {
        var start = history.Count > 0 && history[0].Role == ChatRole.System ? 1 : 0;
        var keep = Budget * _options.KeepRecentRatio;
        var acc = 0;
        var boundary = history.Count;
        for (var i = history.Count - 1; i > start; i--)
        {
            acc += TokenEstimator.Estimate(history[i]);
            boundary = i;
            if (acc >= keep)
            {
                break;
            }
        }
        // 向后移动到最近的用户消息；没有的话退到一条不是工具结果的消息
        var userAt = Enumerable.Range(boundary, history.Count - boundary).FirstOrDefault(i => history[i].Role == ChatRole.User, -1);
        if (userAt > start)
        {
            return userAt;
        }
        for (var i = boundary; i < history.Count; i++)
        {
            if (history[i].Role == ChatRole.Assistant && i > start)
            {
                return i; // 单个超长任务内部：从某次模型调用处切开
            }
        }
        return -1;
    }

    /// <summary>
    /// 员工手动「整理对话」：不看门槛，把最近一轮之前的对话都压成摘要（最近一问一答保留原文）。
    /// 能压的不到两条时返回 null，什么也不做。
    /// </summary>
    /// <param name="focus">员工要求重点保留的内容（输入框里「/compact 保留报价和交期」后面那段），可以为空</param>
    public Task<CompactionInfo?> CompactNowAsync(List<ChatMessage> history, CancellationToken ct, string? focus = null)
    {
        var start = history.Count > 0 && history[0].Role == ChatRole.System ? 1 : 0;
        var lastUser = history.FindLastIndex(m => m.Role == ChatRole.User && m.Content != ContinueMarker);
        if (lastUser - start < 2)
        {
            return Task.FromResult<CompactionInfo?>(null);
        }
        return CompactAsync(history, Measure(history), ct, lastUser, CleanFocus(focus));
    }

    /// <summary>
    /// 新开任务接着做时的交接摘要：整段对话（连同已有的摘要）重新摘一份，写给新任务看。不改动这个对话本身。
    /// </summary>
    public async Task<string?> SummarizeForHandoffAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct)
    {
        var old = messages.Where(m => m.Role != ChatRole.System && m.Content != ContinueMarker).ToList();
        if (old.Count == 0)
        {
            return Summary;
        }
        return await SummarizeAsync(old, ct, HandoffFocus).ConfigureAwait(false);
    }

    /// <summary>交接摘要的重点（接在摘要提示词后面）。</summary>
    public const string HandoffFocus = "这份摘要交给新开的任务接着做：写清楚任务目标、已经做完的、改过哪些文件和为什么、还没做完的事、员工提过的要求和注意事项；不要写过程中的寒暄和已经放弃的尝试；不要写密码、密钥、令牌、验证码这类内容（提到时只写「员工提供过」）。";

    /// <summary>压缩重点最长这么多字：是一句要求，不是一篇文章（也免得把整段对话塞进摘要提示词）。</summary>
    public const int MaxFocusChars = 300;

    internal static string? CleanFocus(string? focus)
    {
        var text = (focus ?? "").Trim();
        if (text.Length == 0)
        {
            return null;
        }
        return text.Length > MaxFocusChars ? text[..MaxFocusChars] : text;
    }

    private async Task<CompactionInfo?> CompactAsync(List<ChatMessage> history, int tokensBefore, CancellationToken ct, int? manualBoundary = null, string? focus = null)
    {
        var start = history.Count > 0 && history[0].Role == ChatRole.System ? 1 : 0;
        var boundary = manualBoundary ?? FindBoundary(history);
        if (boundary <= start)
        {
            return null;
        }
        var old = history.Skip(start).Take(boundary - start).ToList();
        if (old.Count == 0)
        {
            return null;
        }
        // 能压的太少（大头是压不掉的系统提示词和工具定义）：压了也省不下多少，不值一次模型调用。员工手动要求时照做
        if (manualBoundary is null && TokenEstimator.Estimate(old) * _calibration < Budget * _options.MinCompressibleRatio)
        {
            return null;
        }

        Progress?.Invoke(new CompactionProgress("scanning", 5, old.Count));

        // 优先使用后台 Session Memory（如果已经准备好且覆盖了足够的内容）
        string? summary = null;
        var sessionState = _sessionMemory?.State;
        // 员工指定了重点：后台的会话摘要不是按这个重点写的，不用它，照重点重新摘
        if (focus is null && sessionState?.Initialized == true && !string.IsNullOrWhiteSpace(sessionState.Summary))
        {
            // 检查 Session Memory 是否覆盖了要压缩的部分
            var lastSummarizedIdx = old.FindIndex(m => m.Id == sessionState.LastSummarizedMessageId);
            if (lastSummarizedIdx >= old.Count * 0.5) // 至少覆盖了一半
            {
                Progress?.Invoke(new CompactionProgress("summarizing", 50, old.Count));
                summary = sessionState.Summary;
                // 只需要补充 Session Memory 之后的部分
                var remaining = old.Skip(lastSummarizedIdx + 1).ToList();
                if (remaining.Count > 0)
                {
                    var additionalSummary = await SummarizeAsync(remaining, ct);
                    if (!string.IsNullOrWhiteSpace(additionalSummary))
                    {
                        summary += "\n\n【后续进展】\n" + additionalSummary.Trim();
                    }
                }
            }
        }

        // 没有可用的 Session Memory，同步生成摘要
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = await SummarizeAsync(old, ct, focus);
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            Progress?.Invoke(new CompactionProgress("done", 100, 0));
            return null;
        }

        var upto = old[^1].Id;
        Summary = WithKeptFacts(summary.Trim(), Summary, old, KeptUserWordsTokens);
        history.RemoveRange(start, boundary - start);
        if (start == 1)
        {
            history[0] = ChatMessage.System(SystemPrompt);
        }
        else
        {
            history.Insert(0, ChatMessage.System(SystemPrompt));
        }
        if (history.Count > 1 && history[1].Role != ChatRole.User)
        {
            // 在一个长任务中间切开时，补一条用户消息，保证消息顺序合法
            history.Insert(1, ChatMessage.User(ContinueMarker));
        }

        var info = new CompactionInfo
        {
            Summary = Summary,
            UptoMessageId = upto,
            MessagesCompacted = old.Count,
            TokensBefore = tokensBefore,
            TokensAfter = Measure(history),
        };
        Progress?.Invoke(new CompactionProgress("done", 100, old.Count));
        Compacted?.Invoke(info);
        return info;
    }

    /// <summary>摘要后面原样附上的员工原话标题（压缩后员工的要求一字不差地留着，不靠模型转述）。</summary>
    public const string UserWordsHeader = "【员工原话（最近的在前，原样保留）】";

    /// <summary>摘要后面附上的最近用到的文件标题（只有路径，需要时让模型重新读）。</summary>
    public const string FilesHeader = "【最近用到的文件】";

    /// <summary>最多保留几个最近用到的文件路径。</summary>
    public const int KeptFiles = 10;

    /// <summary>
    /// 摘要后面附上的「模型自己写过的文件」标题。笔记、半成品结果都在这些文件里，压缩后应当先读它们接着做。
    /// 为什么单列：以前和读过的文件混在「最近用到的文件」里，长任务读了几十份原文，笔记要么被挤出前 10 个、
    /// 要么混在里面不起眼——评测里压缩几十次的运行，笔记只回头读了 1~4 次，原文却从头重读了几百次，还有另起一份新笔记的。
    /// </summary>
    public const string WrittenHeader = "【你写过的文件（笔记、结果都在里面）：接着做之前先读这些，确认已经做到哪里，不要从头重读原文件】";

    /// <summary>最多保留几个写过的文件路径。</summary>
    public const int KeptWrittenFiles = 8;

    /// <summary>会写文件的工具：参数里的路径算「写过的文件」。</summary>
    private static readonly HashSet<string> WriteTools = new(StringComparer.Ordinal)
    {
        "write_file", "edit_file", "multi_edit", "create_document", "edit_document",
    };

    /// <summary>每句原话最多保留这么多字（粘贴一大段的另有附件，这里只要员工的要求）。</summary>
    public const int MaxUserWordChars = 2000;

    /// <summary>
    /// 原样保留的员工原话一共最多这么多 token：同 Codex 的做法（压缩后带上最近的用户消息原文，约 2 万 token），
    /// 按预算的 5% 算、不超过 2 万。员工提过的要求、纠正过的地方不会因为摘要写漏而丢掉。
    /// </summary>
    private int KeptUserWordsTokens => Math.Min(20_000, (int)(Budget * 0.05));

    /// <summary>
    /// 模型写的摘要 + 员工原话（这次压掉的在前，加上以前留下的，按 token 上限截）+ 最近用到的文件。
    /// 这两段每次压缩都从上一份摘要里接过来，不经模型改写。
    /// </summary>
    internal static string WithKeptFacts(string modelSummary, string? previous, IReadOnlyList<ChatMessage> compacted, int maxUserWordTokens)
    {
        var (_, oldWords, oldFiles) = SplitKept(previous);
        var oldWritten = Section(previous, WrittenHeader);
        var (body, _, _) = SplitKept(modelSummary); // 模型照抄了这几段标题时去掉，以下面的为准

        var words = compacted
            .Where(m => m.Role == ChatRole.User && m.Content != ContinueMarker && m.Content.Trim().Length > 0)
            .Select(m => Clip(m.Content.Trim().Replace("\r\n", "\n"), MaxUserWordChars))
            .Reverse()
            .Concat(oldWords)
            .Distinct()
            .ToList();
        var keptWords = new List<string>();
        var used = 0;
        foreach (var w in words)
        {
            var t = TokenEstimator.Estimate(w);
            if (used + t > maxUserWordTokens)
            {
                break;
            }
            keptWords.Add(w);
            used += t;
        }

        var calls = compacted
            .Where(m => m.Role == ChatRole.Assistant)
            .SelectMany(m => m.ToolCalls)
            .ToList();
        // 写过的文件（最近写的在前）：每次压缩都接过来，不会因为后面读了很多别的文件被挤掉
        var written = calls
            .Where(c => WriteTools.Contains(c.Name))
            .Select(c => PathOf(c.ArgumentsJson))
            .OfType<string>()
            .Reverse()
            .Concat(oldWritten)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(KeptWrittenFiles)
            .ToList();
        var files = calls
            .Select(c => PathOf(c.ArgumentsJson))
            .OfType<string>()
            .Reverse()
            .Concat(oldFiles)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !written.Contains(f, StringComparer.OrdinalIgnoreCase))
            .Take(KeptFiles)
            .ToList();

        var sb = new StringBuilder(body.Trim());
        if (keptWords.Count > 0)
        {
            sb.Append("\n\n").Append(UserWordsHeader);
            foreach (var w in keptWords)
            {
                sb.Append("\n- ").Append(w.Replace("\n", "\n  "));
            }
        }
        if (written.Count > 0)
        {
            sb.Append("\n\n").Append(WrittenHeader);
            foreach (var f in written)
            {
                sb.Append("\n- ").Append(f);
            }
        }
        if (files.Count > 0)
        {
            sb.Append("\n\n").Append(FilesHeader);
            foreach (var f in files)
            {
                sb.Append("\n- ").Append(f);
            }
        }
        return sb.ToString();
    }

    /// <summary>摘要后面原样附上的几段（顺序不限）。</summary>
    private static readonly string[] KeptHeaders = { UserWordsHeader, WrittenHeader, FilesHeader };

    /// <summary>把摘要拆回「模型写的部分 / 员工原话 / 最近用到的文件」（写过的文件用 <see cref="Section"/> 取）。</summary>
    internal static (string Body, List<string> Words, List<string> Files) SplitKept(string? summary)
    {
        var text = summary ?? "";
        var cut = KeptHeaders.Select(h => text.IndexOf(h, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(text.Length).Min();
        return (text[..cut].TrimEnd(), Section(text, UserWordsHeader), Section(text, FilesHeader));
    }

    /// <summary>摘要里某一段的条目：从这段标题到下一段标题（或结尾）。</summary>
    internal static List<string> Section(string? summary, string header)
    {
        var text = summary ?? "";
        var at = text.IndexOf(header, StringComparison.Ordinal);
        if (at < 0)
        {
            return new List<string>();
        }
        var from = at + header.Length;
        var end = KeptHeaders.Where(h => h != header).Select(h => text.IndexOf(h, from, StringComparison.Ordinal))
            .Where(i => i >= 0).DefaultIfEmpty(text.Length).Min();
        return Items(text[from..end]);

        // 「- 」开头的是一条，续行（两个空格缩进）接在上一条后面
        static List<string> Items(string block)
        {
            var list = new List<string>();
            foreach (var line in block.Replace("\r\n", "\n").Split('\n'))
            {
                if (line.StartsWith("- ", StringComparison.Ordinal))
                {
                    list.Add(line[2..]);
                }
                else if (line.StartsWith("  ", StringComparison.Ordinal) && list.Count > 0)
                {
                    list[^1] += "\n" + line[2..];
                }
            }
            return list.Where(x => x.Trim().Length > 0).ToList();
        }
    }

    /// <summary>工具调用参数里的文件路径（path / file_path / file），没有返回 null。</summary>
    private static string? PathOf(string argumentsJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return null;
            }
            foreach (var key in new[] { "path", "file_path", "file" })
            {
                if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                    && v.GetString() is { Length: > 0 and < 500 } path)
                {
                    return path.Trim();
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return null;
    }

    /// <summary>
    /// 员工手动整理时附的要求，接在摘要提示词后面。
    /// 这句话是员工本人在输入框里打的（「/compact 保留报价和交期」），按员工的要求对待；
    /// 但只用来决定摘要里保留什么，所以明确写成「重点保留」，不让它改写摘要的格式和规则。
    /// </summary>
    internal static string FocusInstruction(string focus) =>
        "\n\n员工这次整理时特别交代，摘要里要重点、完整地保留下面这些内容（其他照常精简）：\n" + focus;

    private async Task<string?> SummarizeAsync(List<ChatMessage> old, CancellationToken ct, string? focus = null)
    {
        var transcript = new StringBuilder();
        if (Summary is not null)
        {
            transcript.AppendLine("【之前的摘要】").AppendLine(Summary).AppendLine();
        }
        foreach (var m in old)
        {
            transcript.AppendLine(Render(m));
        }
        // 输入本身也要控制在预算内：太长时只保留每条消息的开头
        var text = transcript.ToString();
        var maxChars = (int)(Budget * 0.6 / 0.75);
        if (text.Length > maxChars)
        {
            text = text[..(maxChars / 2)] + "\n…（中间省略）…\n" + text[^(maxChars / 2)..];
        }

        var sink = new ProgressSink(old.Count, p => Progress?.Invoke(p));
        var turn = await _gateway.CompleteAsync(new ChatRequest
        {
            Scene = Scene,
            Purpose = Flyknit.Core.Gateway.Purposes.Compact,
            ModelId = ModelId,
            Stream = true,
            Temperature = 0.2,
            MaxTokens = 4096, // 「已确认的逐项结果」不限字数，2048 时长清单会被截断
            ExtraBody = new Dictionary<string, JsonNode?> { ["enable_thinking"] = false },
            Messages = new[] { ChatMessage.System(focus is null ? CompactPrompt : CompactPrompt + FocusInstruction(focus)), ChatMessage.User(text) },
        }, sink, ct);
        return StripThink(turn.Content);
    }

    /// <summary>
    /// 摘要是流式返回的，按已经收到的字数折算进度（10% → 95%）。
    /// 摘要长度事先不知道，用 ExpectedSummaryChars 作参照，所以进度是估算，但始终单调递增、不会倒退。
    /// </summary>
    private sealed class ProgressSink : IStreamSink
    {
        private const int ExpectedSummaryChars = 1600;

        private readonly int _messages;
        private readonly Action<CompactionProgress> _report;
        private int _chars;
        private int _lastPercent = 10;

        public ProgressSink(int messages, Action<CompactionProgress> report)
        {
            _messages = messages;
            _report = report;
            report(new CompactionProgress("summarizing", 10, messages));
        }

        public void OnContent(string delta)
        {
            _chars += delta.Length;
            var percent = Math.Clamp(10 + _chars * 85 / ExpectedSummaryChars, 10, 95);
            if (percent > _lastPercent)
            {
                _lastPercent = percent;
                _report(new CompactionProgress("summarizing", percent, _messages));
            }
        }

        public void OnReasoning(string delta)
        {
        }
    }

    private static string Render(ChatMessage m)
    {
        switch (m.Role)
        {
            case ChatRole.User:
                var files = m.Attachments.Count > 0 ? $"（附件：{string.Join("、", m.Attachments.Select(a => a.LocalPath))}）" : "";
                // 粘贴的文本也要让总结看到一部分，否则摘要里只剩一个路径
                var pasted = string.Concat(m.Attachments.Where(a => a.Pasted)
                    .Select(a => PastedText.Read(a)?.Text is { } t ? $"\n  （粘贴的文本 {a.FileName}：{Clip(t, 1500)}）" : ""));
                return $"[用户] {m.Content}{files}{pasted}";
            case ChatRole.Assistant:
                var sb = new StringBuilder("[助手] ").Append(m.Content);
                foreach (var c in m.ToolCalls)
                {
                    sb.Append($"\n  → 调用 {c.Name} {Clip(c.ArgumentsJson, 400)}");
                }
                return sb.ToString();
            case ChatRole.Tool:
                return $"[工具结果 {m.ToolName}] {Clip(m.Content, 800)}";
            default:
                return "";
        }
    }

    internal static string StripThink(string text)
    {
        var end = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        return (end >= 0 ? text[(end + 8)..] : text).Trim();
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static ChatMessage Clone(ChatMessage m, string content) => new()
    {
        Id = m.Id,
        Role = m.Role,
        Content = content,
        Reasoning = m.Reasoning,
        ToolCalls = m.ToolCalls,
        ToolCallId = m.ToolCallId,
        ToolName = m.ToolName,
        Attachments = m.Attachments,
        CreatedAt = m.CreatedAt,
    };

    public const string ContinueMarker = "（较早的内容已压缩为摘要，请继续完成当前任务）";

    public const string CompactPrompt = """
        你负责压缩一段 AI 办公助手与用户的对话记录，让助手在看不到原文的情况下也能无缝继续工作。
        按下面的结构输出摘要（中文，Markdown），没有内容的部分写“无”。除「已确认的逐项结果」外，其余部分合计不超过 1200 字：

        ## 用户的目标与要求
        用户要完成什么，提出过的具体要求、格式、标准。
        ## 已完成的工作
        做过的关键操作和结果，涉及的文件、文件夹、命令要写完整路径。
        ## 重要信息与决定
        读到的关键数据和结论、双方确认过的决定、用户纠正过的地方、用户表达的偏好。
        ## 遇到的问题
        失败的操作、原因，以及是怎么解决的。
        ## 已确认的逐项结果
        任务要逐项统计、清点、汇总时（逐个文件找记录、逐行算数），把到目前为止已经确认的每一条结果原样逐条列出，
        每条一行、带上出处（文件名、行或日期），一条都不要省略、合并或概括；这一部分不受字数限制。不是这类任务写“无”。
        ## 当前进展与下一步
        做到哪一步了：哪些对象（文件、条目）已经处理完、哪些还没处理，还剩哪些步骤没完成。

        要求：保留准确的数字、路径、文件名、专有名词；不要编造原文中没有的内容；只输出摘要本身。
        """;
}
