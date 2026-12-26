using System.Text.Json.Nodes;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Agent;

public sealed partial class AgentLoop
{
    /// <summary>
    /// 一次 <see cref="RunAsync"/> 的全部状态和步骤。以前是 RunAsync 里一个一千多行的函数加二十来个本地函数，
    /// 靠闭包共用三十来个局部变量；现在局部变量是这里的字段（名字没改，搬过来的代码一个字没动），
    /// 每一步拆成一个方法：<see cref="StepAsync"/> 是一轮，里面依次是调模型前的检查、调模型、记下回答、执行工具、这一轮的提醒和停止判断。
    /// 工具调用的过程在 AgentLoop.Run.Calls.cs，写进上下文 / 收尾总结在 AgentLoop.Run.Messages.cs。
    /// </summary>
    private sealed partial class Run
    {
        // ── AgentLoop 本身的（每次运行共用） ──
        private readonly IChatGateway _gateway;
        private readonly ToolRegistry _tools;
        private readonly IConfirmationHandler _confirm;
        private readonly IAuditSink _audit;
        private readonly AgentOptions _options;
        private readonly ApprovalStore _approvals;
        private readonly HashSet<string> _outputs;
        private readonly List<string> _produced;
        private readonly Func<IReadOnlyList<ChatMessage>>? Interjections;
        private readonly Func<CancellationToken, Task>? Pause;
        private readonly Action<ChatMessage>? Persist;
        private readonly Action<string>? Checkpoint;
        private readonly Func<string?>? Advisory;
        private readonly WriteGate? WriteGate;

        // ── RunAsync 的参数 ──
        private readonly List<ChatMessage> history;
        private readonly string scene;
        private readonly ToolContext ctx;
        private readonly IAgentObserver observer;
        private readonly bool useTools;
        private readonly CancellationToken ct;
        private readonly int? modelId;
        /// <summary>原来的参数名是 context；改名是因为工具调用那几个方法的 ToolContext 参数也叫 context。</summary>
        private readonly Context.ContextManager? contextManager;
        private readonly IReadOnlyDictionary<string, JsonNode?>? extraBody;

        // ── 这次运行的状态 ──
        private readonly List<ChatMessage> newMessages = new();
        private readonly Trace trace;
        private JsonArray? tools;
        private int failures;
        private bool failureHinted;
        private string? modelName;
        private TokenUsage? usage;
        private Context.CompactionInfo? compaction;
        private readonly LoopGuard guard = new();
        private int markupRetries;       // 正文里的调用标记认不出来时提醒重答的次数（每步最多 MaxMarkupRetriesPerStep，整轮最多 MaxMarkupRetries）
        private bool deliveryChecked;    // 交付前核对只提醒一次
        private int keepGoingNudges;     // 长任务模式下计划没做完就想收尾、补「继续」的次数
        private bool keptGoingLastTurn;  // 上一次只回文字时补过「继续」：这次还只回文字就算它坚持要停
        private int streamRetries;       // 回答读到一半断了重新要的次数（每步最多一次，整轮最多 MaxStreamRetries 次）
        private int producedBeforeRound; // 上一轮结束时有几个产出文件：这一轮有没有新产出
        private int steps;
        private int toolCalls;
        private int actions;               // 除了更新计划以外的操作次数
        private int actionsSincePlan;      // 上次 update_plan 之后的操作次数
        private bool staleNudged;       // 这段没更新计划的期间已经提醒过
        private bool planNudged;
        private bool replanNudged;
        private bool replanHintedThisStreak;
        private int outputProblems;
        private int outputProblemsAtEnd;
        private readonly RunBudget budget;
        private bool endRequested; // 专家交卷：本次运行到此为止
        private int guardNudges;
        private int toolTokens;
        private readonly RunCheckpoint checkpoint;
        // 提示词注入：这一轮读到过可疑的外部内容后，除了只读操作每一步都要员工确认（见 PromptInjectionGuard）
        private PromptInjectionGuard.Finding? taint;
        // 合并卡上的回答：调用 ID → （当时的判定，员工的选择）。每一步开始前重新填
        private readonly Dictionary<string, (PolicyDecision Decision, ConfirmChoice Choice)> preAnswers = new(StringComparer.Ordinal);
        // AI 审核员（自动审核，见 Security/ActionReview）：这一轮的次数 / 被拒计数，和给它看的前几步
        private readonly ReviewBudget reviewBudget = new();
        private readonly List<string> recentSteps = new();
        // 插话：这一轮开始时用户的原话（原任务），和这一轮读到过几次插话（见 InterjectionGuidance）
        private readonly string? originalTask;
        private int interjectionRounds;

        // ── 当前这一轮的工具执行（每轮开始执行工具前重置，见 RunToolCallsAsync） ──
        private LoopVerdict verdict;
        // 这一轮有没有新进展：做了之前没做过的事并且成功、完成了计划里的一步、或者产出了文件
        private bool progress;

        public Run(AgentLoop loop, List<ChatMessage> history, string scene, ToolContext ctx, IAgentObserver observer, bool useTools,
            CancellationToken ct, int? modelId, Context.ContextManager? context, IReadOnlyDictionary<string, JsonNode?>? extraBody)
        {
            _gateway = loop._gateway;
            _tools = loop._tools;
            _confirm = loop._confirm;
            _audit = loop._audit;
            _options = loop._options;
            _approvals = loop._approvals;
            _outputs = loop._outputs;
            _produced = loop._produced;
            Interjections = loop.Interjections;
            Pause = loop.Pause;
            Persist = loop.Persist;
            Checkpoint = loop.Checkpoint;
            Advisory = loop.Advisory;
            WriteGate = loop.WriteGate;

            this.history = history;
            this.scene = scene;
            this.ctx = ctx;
            this.observer = observer;
            this.useTools = useTools;
            this.ct = ct;
            this.modelId = modelId;
            contextManager = context;
            this.extraBody = extraBody;

            trace = new Trace(ctx.ConversationId);
            originalTask = history.LastOrDefault(m => m.Role == ChatRole.User)?.Content;
            // 这次任务的「本任务内不再询问」：上层（主助手）带了就用上层的，派出去的专家、子代理经 ToolContext 拿到同一份
            ctx.SessionApprovals ??= loop._sessionApprovals;
            tools = ToolsNow();
            budget = new RunBudget { MaxTokens = _options.MaxRunTokens, AutoContinues = _options.AutoContinues };
            ctx.Budget = budget; // 派遣专家时据此预留额度，专家用掉的再记回来
            ctx.ToolNames = () => _tools.All.Select(t => t.Name).ToList();
            // 工具定义每次请求都要整份发过去（几十个工具能占好几万 token），压缩上下文时要算上
            toolTokens = tools is null ? 0 : Context.TokenEstimator.Estimate(tools.ToJsonString());
            if (contextManager is not null)
            {
                contextManager.ToolTokens = toolTokens;
            }
            checkpoint = new RunCheckpoint { RunId = ctx.RunId };
        }

        // 发给模型的工具：外部服务工具多时只发已加载的（每一步重新算，load_tools 之后下一步就带上）
        private JsonArray? ToolsNow() => useTools
            ? new JsonArray(ToolExposure.Visible(_tools.All, ctx.LoadedTools, history).Select(t => (JsonNode)ToolRegistry.Definition(t)).ToArray())
            : null;

        private void SaveCheckpoint()
        {
            if (Checkpoint is null)
            {
                return;
            }
            checkpoint.Steps = steps;
            try
            {
                Checkpoint(checkpoint.ToJson());
            }
            catch (Exception)
            {
                // 断点存不下来不影响任务本身
            }
        }

        private void PlanChanged(IReadOnlyList<PlanItem> plan)
        {
            observer.OnPlanUpdated(plan);
            checkpoint.PlanUpdated(plan);
            SaveCheckpoint();
        }

        public async Task<AgentRunResult> ExecuteAsync()
        {
            ctx.PlanChanged += PlanChanged;
            try
            {
                // 较早几轮附带的资料和思考用不上了：整批去掉再发（每几句话收一次，提示词缓存不会每轮都断）
                if (contextManager?.TrimEarlierRuns(history) is > 0 and var trimmed)
                {
                    var trim = new Context.ContextTrim(Context.ContextTrim.EarlierRuns, trimmed);
                    using var g = trace.Begin("compact", "context", trim.Describe());
                    observer.OnContextTrimmed(trim);
                }
                for (var step = 0; step < _options.MaxSteps; step++)
                {
                    if (await StepAsync(step) is { } stop)
                    {
                        return Result(stop);
                    }
                }
                // 步数用完：最后让模型不调工具答一次，交代做到哪了，用户回复“继续”时有清楚的交接
                await WrapUpAsync($"""


                    【系统提醒】这一轮已经执行了 {_options.MaxSteps} 步，到达上限，任务暂停。不要再调用工具。
                    请简要总结：已经完成了什么、还差什么、下一步打算怎么做。用户回复“继续”后会接着做。
                    """);
                return Result(AgentStopReason.MaxSteps);
            }
            finally
            {
                ctx.PlanChanged -= PlanChanged;
            }
        }

        /// <summary>一轮：调一次模型、执行它要的工具。返回停止原因；返回 null 表示接着下一轮。</summary>
        private async Task<AgentStopReason?> StepAsync(int step)
        {
            if (await BeforeModelAsync(step) is { } stopped)
            {
                return stopped;
            }

            var (turn, failed) = await CallModelAsync(step);
            if (failed is not null)
            {
                return failed;
            }
            if (turn is null)
            {
                // 内容审核拦截后省略了大段工具输出：下一轮重试
                return null;
            }

            RecordTurn(turn);
            if (turn.ToolCalls.Count == 0)
            {
                // 模型准备收尾时用户又补充了要求：不结束，接着按新要求做
                if (TakeInterjections() > 0)
                {
                    return null;
                }
                // 长任务模式：计划还没做完就想停下问「要不要继续」——员工开长任务就是让它做完，补一句接着做
                if (KeepGoing())
                {
                    return null;
                }
                return AgentStopReason.Completed;
            }

            keptGoingLastTurn = false;
            await RunToolCallsAsync(turn);
            if (endRequested)
            {
                return AgentStopReason.Completed;
            }
            AddRoundNudges();
            return await CheckStopAsync() ?? AddStepNotes(step);
        }

        /// <summary>
        /// 交付前核对：长任务（这一轮工具调用够多、或压缩过上下文）里第一次出现新的产出文件时——多半是最终结果——
        /// 在这一步的工具结果后面提醒一次：先回原文件抽查几条、改正后再交差。只提醒一次，不拦截。
        /// 为什么：长任务评测里模型以「完成」结束、结果却不对的情况很多——一次读几份文件时会记进原文里没有的条目，
        /// 回答里还说「交叉核对过」。系统不知道正确答案，能做的是让它在交差前真的回原文件看一遍。
        /// 放在工具结果里而不是另加一条消息：和其他【系统提醒】一样，不改对话记录的格式、界面上不多出一条「用户消息」。
        /// </summary>
        private void AddDeliveryCheck()
        {
            var fresh = _produced.Skip(producedBeforeRound).ToList();
            producedBeforeRound = _produced.Count;
            if (deliveryChecked || fresh.Count == 0 || !_options.VerifyOutputs || _options.DeliveryCheckAfterCalls <= 0
                || (toolCalls < _options.DeliveryCheckAfterCalls && compaction is null)
                || newMessages.LastOrDefault(m => m.Role == ChatRole.Tool) is not { } lastTool)
            {
                return;
            }
            // 员工的要求里点了结果文件名（「写到 report.csv」）：等那个文件出来再提醒，
            // 中途新建的笔记文件不算——评测里提醒常被半路建的笔记用掉，真正交结果时反而没有
            var named = DeliverableNames(ctx.UserRequest);
            if (named.Count > 0 && !fresh.Any(p => named.Contains(Path.GetFileName(p))))
            {
                return;
            }
            deliveryChecked = true;
            lastTool.Content += DeliveryCheckText(TaskPlan.HasOpenSteps(ctx.Plan));
            using var step = trace.Begin("verify", "交付前核对", $"{toolCalls} 次操作后出现新的产出文件，提醒交差前回原文件抽查");
        }

        /// <summary>调模型之前：暂停闸门、停止、接上插话、刷新工具清单、全局预算。</summary>
        private async Task<AgentStopReason?> BeforeModelAsync(int step)
        {
            if (Pause is not null)
            {
                await Pause(ct);
            }
            if (ct.IsCancellationRequested)
            {
                return AgentStopReason.Cancelled;
            }
            // 上一步的工具结果都已回填，这里接上用户的插话（不会插在调用和结果之间）
            TakeInterjections();

            // 上一步加载了外部服务工具：这一步起带上它们的完整说明
            if (useTools && step > 0)
            {
                var now = ToolsNow();
                if (now!.Count != tools!.Count)
                {
                    tools = now;
                    toolTokens = Context.TokenEstimator.Estimate(tools.ToJsonString());
                    if (contextManager is not null)
                    {
                        contextManager.ToolTokens = toolTokens;
                    }
                }
            }

            // 全局预算：每次调模型前看一眼。累计 token、连续没进展的轮数、改计划的次数
            var budgetVerdict = budget.Check(out var budgetNote);
            if (budgetVerdict == BudgetVerdict.Stop)
            {
                using (var g = trace.Begin("guard", "预算", budget.StopNote))
                {
                    g.Status = "stopped";
                }
                await WrapUpAsync($"""


                    【系统提醒】{budget.StopNote}，任务已暂停。不要再调用工具。
                    请简要总结：已经完成了什么、还差什么、下一步打算怎么做。用户回复“继续”后会接着做。
                    """);
                return AgentStopReason.Budget;
            }
            if (budgetVerdict == BudgetVerdict.Nudge && newMessages.LastOrDefault(m => m.Role == ChatRole.Tool) is { } nudgeTarget)
            {
                nudgeTarget.Content += budgetNote;
                guardNudges++;
                using var g = trace.Begin("guard", "预算提醒", budgetNote.Trim().Split('\n')[0]);
                g.Status = "warning";
            }
            return null;
        }

        /// <summary>
        /// 压缩上下文、调模型、认回写进正文的调用、记用量。
        /// 返回 (回答, null)；(null, 停止原因) 表示这次运行结束；(null, null) 表示内容审核拦截后已省略输出、下一轮重试。
        /// </summary>
        private async Task<(ChatTurn? Turn, AgentStopReason? Stop)> CallModelAsync(int step)
        {
            ChatTurn turn;
            Context.PromptBreakdown? breakdown = null;
            using var modelStep = trace.Begin("model", modelName ?? "", $"第 {step + 1} 轮");
            try
            {
                if (contextManager is not null)
                {
                    // 短期记忆管理：上下文过长时裁剪旧工具输出或压缩为摘要
                    using var compactStep = trace.Begin("compact", "context");
                    var info = await contextManager.PrepareAsync(history, ct);
                    if (info is not null)
                    {
                        compaction = info;
                        // 压缩后回头重读之前的文件不算原地打转（LoopGuard.ForgetSeen）
                        guard.ForgetSeen();
                        compactStep.Summary = $"压缩 {info.MessagesCompacted} 条，{info.TokensBefore} → {info.TokensAfter} tokens";
                        observer.OnContextCompacted(info);
                    }
                    else if (contextManager.LastTrim is { } trim)
                    {
                        compactStep.Summary = trim.Describe();
                        observer.OnContextTrimmed(trim);
                    }
                    else
                    {
                        compactStep.Status = "skipped";
                    }
                }
                breakdown = Context.PromptBreakdown.Of(history, toolTokens);
                var request = new ChatRequest
                {
                    Scene = scene,
                    Messages = history,
                    Tools = tools,
                    Stream = true,
                    ModelId = modelId,
                    ConversationId = ctx.ConversationId,
                    ExtraBody = extraBody,
                    InlineToolImages = _options.InlineToolImages,
                };
                try
                {
                    turn = await _gateway.CompleteAsync(request, observer, ct);
                }
                catch (GatewayException ex) when (ex.MidStream && streamRetries < MaxStreamRetries && !ct.IsCancellationRequested)
                {
                    // 回答读到一半断了（审计 G-03）：这一步还没执行任何工具，重新要一次是安全的，
                    // 不然长任务会因为一次网络抖动整轮停下。不往界面流式输出（半段已经显示了），新回答出来后整条替换；
                    // 再断就照常按失败结束
                    streamRetries++;
                    modelStep.Summary = $"回答中途断了（{ex.Message}），重新生成";
                    observer.OnNotice(StreamRetryNotice);
                    turn = await _gateway.CompleteAsync(request, null, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                modelStep.Status = "stopped";
                return (null, AgentStopReason.Cancelled);
            }
            catch (GatewayException ex) when (ContentFilter.IsBlocked(ex) && ContentFilter.Redact(history))
            {
                modelStep.Status = "blocked";
                modelStep.Summary = "内容审核拦截，省略后重试";
                // 内容审核拦截：多半是刚读进来的文件里有触发词。
                // 把最近那段大的工具输出换成占位符再试一次，让任务能走下去，而不是整轮报废。
                observer.OnNotice(ContentFilter.RetryNotice);
                return (null, null);
            }
            catch (GatewayException ex)
            {
                modelStep.Status = "error";
                modelStep.Summary = ex.Message;
                // 模型服务出错：把原因作为一条回答留在对话里，已经做完的步骤照常保存
                var failure = ChatMessage.Assistant(ContentFilter.Explain(ex));
                Append(failure);
                observer.OnAssistantMessage(failure);
                return (null, AgentStopReason.Failed);
            }
            if (turn.ToolCalls.Count == 0 && ToolMarkup.Contains(turn.Content))
            {
                // 模型把工具调用写进了正文（上游没解析成 tool_calls）：认得出的拿回来执行，认不出的去掉再要一次
                turn = await RecoverLeakedCallsAsync(turn);
            }
            modelName ??= turn.ModelName;
            steps++;
            modelStep.PromptTokens = turn.Usage?.PromptTokens ?? 0;
            modelStep.CompletionTokens = turn.Usage?.CompletionTokens ?? 0;
            modelStep.Summary = turn.ToolCalls.Count > 0
                ? $"决定调用 {string.Join("、", turn.ToolCalls.Select(c => c.Name))}"
                : "给出回答";
            if (breakdown is not null)
            {
                modelStep.Detail = breakdown.Describe(turn.Usage?.PromptTokens ?? 0);
            }
            modelStep.Dispose(); // 这一轮的模型调用到此结束，后面是工具执行
            if (turn.Usage is not null)
            {
                budget.AddModelCall(turn.Usage);
            }
            else
            {
                // 上游没报用量不能当 0：按字数估一个，预算照样卡得住
                budget.AddEstimatedModelCall(EstimateTokens(history, turn));
            }

            contextManager?.Observe(turn);
            if (turn.Usage is { } u)
            {
                usage = usage is null ? u : usage + u;
            }
            return (turn, null);
        }

        /// <summary>模型的回答写进上下文；准备收尾时先查一遍这一轮的产出文件。</summary>
        private void RecordTurn(ChatTurn turn)
        {
            var content = turn.Content;
            if (turn.ToolCalls.Count == 0 && _options.VerifyOutputs && _produced.Count > 0)
            {
                // 交付前最后查一遍这一轮的产出：确定有问题的（不见了、空的、打不开）在回答末尾注明，
                // 不自动返工——过程中每产出一个文件都已经查过一次、模型有机会当场修
                using var verifyStep = trace.Begin("verify", "");
                var problems = _produced.Where(OutputVerifier.IsDocument).Take(OutputVerifier.MaxFiles * 2)
                    .Select(OutputVerifier.Check).Where(c => c.Status == OutputCheckStatus.Problem).ToList();
                outputProblemsAtEnd = problems.Count;
                verifyStep.Summary = problems.Count == 0 ? "产出文件检查通过" : $"{problems.Count} 个产出文件有问题";
                if (problems.Count > 0)
                {
                    verifyStep.Status = "warning";
                    content = content.TrimEnd() + "\n\n> ⚠ 系统检查：" + string.Join("；", problems.Select(p => $"{p.Name} {p.Detail}")) + "。请打开确认一下。";
                }
            }

            // fork 子代理继承到这里为止的对话（不含这条带调用的回答：它的工具结果还没有）
            var forkPoint = history.Count;
            ctx.ForkHistory = () => history.Take(forkPoint).ToList();
            var assistant = ChatMessage.Assistant(content, turn.ToolCalls, turn.Reasoning.Length > 0 ? turn.Reasoning : null);
            assistant.ModelName = turn.ModelName;
            assistant.PromptTokens = turn.Usage?.PromptTokens;
            assistant.CompletionTokens = turn.Usage?.CompletionTokens;
            Append(assistant);
            observer.OnAssistantMessage(assistant);
        }

        /// <summary>执行这一轮模型要的全部工具（能并行的只读专家一起派），每个做完记账；最后算这一轮有没有进展。</summary>
        private async Task RunToolCallsAsync(ChatTurn turn)
        {
            verdict = LoopVerdict.Ok;
            progress = false;
            var completedBefore = ctx.Plan.Count(p => p.Status == "completed");
            var producedBefore = _produced.Count;

            var calls = turn.ToolCalls;
            if (!ct.IsCancellationRequested && !endRequested)
            {
                await PreConfirmAsync(calls, turn.Content, ctx, ct);
            }
            for (var i = 0; i < calls.Count;)
            {
                var call = calls[i];
                if (ct.IsCancellationRequested)
                {
                    // 已经发起的工具调用必须有结果，否则下一轮请求会被模型服务拒绝
                    AppendTool(call, "用户已停止任务，未执行");
                    i++;
                    continue;
                }
                if (endRequested)
                {
                    AppendTool(call, "任务已经交卷，这个调用没有执行");
                    i++;
                    continue;
                }
                var run = ParallelRun(calls, i);
                if (run > 0)
                {
                    // 连着几个只读专家：同时派出去，结果按原来的顺序写回
                    var batch = calls.Skip(i).Take(run).ToList();
                    var oks = await HandleParallelAsync(batch, turn.Content, ctx, observer, trace, ct);
                    for (var k = 0; k < batch.Count; k++)
                    {
                        AfterCall(batch[k], oks[k]);
                    }
                    i += run;
                    continue;
                }
                var planBefore = call.Name == UpdatePlanName ? ctx.Plan.Select(p => p.Step).ToList() : null;
                var ok = await HandleCallAsync(call, turn.Content, ctx, observer, trace, ct);
                if (planBefore is { Count: > 0 } && ok && !planBefore.SequenceEqual(ctx.Plan.Select(p => p.Step)))
                {
                    // 要做的事变了（不是勾掉完成的步骤）：重新规划
                    budget.ObserveReplan();
                }
                AfterCall(call, ok);
                i++;
            }

            if (endRequested)
            {
                return;
            }
            if (ctx.Plan.Count(p => p.Status == "completed") > completedBefore || _produced.Count > producedBefore)
            {
                progress = true;
            }
            budget.ObserveRound(progress);
        }

        /// <summary>每个调用做完后的记账：失败计数、空转检测、有没有新进展。</summary>
        private void AfterCall(ToolCall call, bool ok)
        {
            failures = ok ? 0 : failures + 1;
            toolCalls++;
            if (call.Name != UpdatePlanName)
            {
                actions++;
                actionsSincePlan++;
            }
            else if (ok)
            {
                actionsSincePlan = 0;
                staleNudged = false;
            }
            if (ToolMessageOf(call) is { } result)
            {
                var v = guard.Observe(call, result.Content);
                if (ok && guard.LastWasNew && call.Name != UpdatePlanName)
                {
                    progress = true;
                }
                if (v != LoopVerdict.Ok)
                {
                    using var g = trace.Begin("guard", v == LoopVerdict.Stop ? "空转暂停" : "空转提醒",
                        guard.LastWasRewrite ? $"反复重写同一个文件（{call.Name}）" : $"重复调用 {call.Name} 没有进展");
                    g.Status = v == LoopVerdict.Stop ? "stopped" : "warning";
                }
                if (v == LoopVerdict.Nudge)
                {
                    guardNudges++;
                    result.Content += guard.NudgeFor(call.Name);
                    if (_options.PlanGuidance && call.Name != UpdatePlanName && TaskPlan.HasOpenSteps(ctx.Plan))
                    {
                        result.Content += ReplanText;
                        replanNudged = true;
                    }
                }
                verdict = (LoopVerdict)Math.Max((int)verdict, (int)v);
            }
        }

        /// <summary>这一轮工具做完后的提醒：还没列计划、计划一直不勾、连着失败。只提醒，不拦截，附在最后一个工具结果后面。</summary>
        private void AddRoundNudges()
        {
            AddDeliveryCheck();
            // 规划提醒：只提醒，不拦截，每种情况至多一次，不影响失败计数
            if (_options.PlanGuidance && newMessages.LastOrDefault(m => m.Role == ChatRole.Tool) is { } lastTool)
            {
                if (!planNudged && ctx.Plan.Count == 0 && actions >= _options.PlanNudgeAfter)
                {
                    // 做了几步还没有计划：多半是个多步任务，提醒一次先把剩下的步骤列出来
                    lastTool.Content += PlanNudgeText(actions);
                    planNudged = true;
                }
                else if (!staleNudged && TaskPlan.HasOpenSteps(ctx.Plan) && actionsSincePlan >= _options.PlanStaleAfter)
                {
                    // 计划列了却一直不勾：界面上一直停在第一步，员工以为卡住了
                    lastTool.Content += PlanStaleText(actionsSincePlan);
                    staleNudged = true;
                    if (failures == 0)
                    {
                        replanHintedThisStreak = false;
                    }
                }
                else if (failures == 0)
                {
                    replanHintedThisStreak = false;
                }
                else if (failures == 2 && !replanHintedThisStreak && TaskPlan.HasOpenSteps(ctx.Plan))
                {
                    // 连着失败两次：先回头看计划还行不行，而不是第三次硬试
                    lastTool.Content += ReplanText;
                    replanHintedThisStreak = true;
                    replanNudged = true;
                }
            }
            if (failures == 2 && failures < _options.MaxConsecutiveFailures && !failureHinted && !replanHintedThisStreak && newMessages.LastOrDefault(m => m.Role == ChatRole.Tool) is { } failedTool)
            {
                // 连着失败两次（没有计划也算）：模型常常只换个写法接着试，同一个原因一直失败到被暂停。
                // 提醒先读报错找原因；同一个原因再失败就停下问用户。每次连续失败只提醒一次，不影响计数
                failedTool.Content += FailureStreakText(_options.MaxConsecutiveFailures);
                failureHinted = true;
            }
            else if (failures == 0)
            {
                failureHinted = false;
            }
        }

        /// <summary>这一轮做完后要不要停：被停止、连续失败太多、原地打转。要停的先让模型用文字交代一下。</summary>
        private async Task<AgentStopReason?> CheckStopAsync()
        {
            if (ct.IsCancellationRequested)
            {
                return AgentStopReason.Cancelled;
            }
            if (failures >= _options.MaxConsecutiveFailures)
            {
                // 以前直接停：员工只看到「连续多次失败，已暂停」和一排红色的失败，不知道卡在哪、该做什么
                await WrapUpAsync($"""


                    【系统提醒】已经连续 {failures} 次操作失败，任务暂停。不要再调用工具。
                    请用一两段话告诉用户：想做什么、报错原文里最关键的一句、你判断的原因，
                    以及需要用户提供什么信息或做什么（比如确认连接信息、安装工具、换一种方式）。不要编造没拿到的结果。
                    """);
                return AgentStopReason.TooManyFailures;
            }
            if (verdict == LoopVerdict.Stop)
            {
                // 提醒过了还在原地打转：停下，让模型说明卡在哪，不再继续烧 token
                await WrapUpAsync($"""


                    【系统提醒】你已经多次重复调用 {guard.LastTool} 仍没有进展，任务已暂停。不要再调用工具。
                    请用一两段话告诉用户：卡在哪一步、已经试过什么、需要用户提供什么信息或做什么操作。
                    """);
                return AgentStopReason.Stuck;
            }
            return null;
        }

        /// <summary>接着下一轮之前：附上看门狗的提醒、每隔几步的阶段检查提醒。总是返回 null（接着做）。</summary>
        private AgentStopReason? AddStepNotes(int step)
        {
            if (Advisory?.Invoke() is { Length: > 0 } advisory
                && newMessages.LastOrDefault(m => m.Role == ChatRole.Tool) is { } advised)
            {
                advised.Content += advisory;
            }
            var done = step + 1;
            if (_options.CheckpointInterval > 0 && done % _options.CheckpointInterval == 0 && done < _options.MaxSteps
                && newMessages.LastOrDefault(m => m.Role == ChatRole.Tool) is { } last)
            {
                last.Content += LoopGuard.CheckpointText(done);
            }
            return null;
        }
    }
}
