using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Agent;

public sealed partial class AgentLoop
{
    private sealed partial class Run
    {
        // 结果、写进上下文、插话、暂停前的总结、认回写进正文的工具调用（原来是 RunAsync 里的本地函数，原样搬过来）
        AgentRunResult Result(AgentStopReason reason) => new()
        {
            StopReason = reason,
            Trace = trace,
            NewMessages = newMessages,
            ModelName = modelName,
            Usage = usage,
            Compaction = compaction,
            Steps = steps,
            ToolCalls = toolCalls,
            OutputProblems = outputProblems,
            OutputProblemsAtEnd = outputProblemsAtEnd,
            PlanNudged = planNudged,
            ReplanNudged = replanNudged,
            Replans = budget.Replans,
            MaxNoProgressStreak = budget.MaxNoProgressStreak,
            GuardNudges = guardNudges,
            BudgetTokens = budget.Tokens,
            BudgetByTokens = reason == AgentStopReason.Budget && budget.StoppedByTokens,
            BudgetLimit = budget.MaxTokens,
            EstimatedCalls = budget.EstimatedCalls,
        };

        void Append(ChatMessage m)
        {
            history.Add(m);
            newMessages.Add(m);
            if (Persist is not null)
            {
                try
                {
                    Persist(m);
                }
                catch (Exception)
                {
                    // 存不下来（磁盘满、库被占用）：这一步照样做，整轮结束时还会再存一次
                }
            }
        }

        int TakeInterjections()
        {
            var list = Interjections?.Invoke();
            if (list is null || list.Count == 0)
            {
                return 0;
            }
            // 插话不是换任务：在这批的最后一条上附说明（只给模型看，员工原话不改），告诉模型原任务做到哪了、怎么合起来做
            interjectionRounds++;
            var note = InterjectionGuidance.WhileRunning(originalTask, ctx.Plan, list.Count, interjectionRounds);
            var lastOne = list[^1];
            lastOne.TurnContext = string.IsNullOrWhiteSpace(lastOne.TurnContext) ? note : lastOne.TurnContext + "\n\n" + note;
            foreach (var m in list)
            {
                Append(m);
                observer.OnInterjection(m);
            }
            var first = list[0].Content.Replace('\n', ' ');
            using var g = trace.Begin("interject", "用户插话", first.Length > 40 ? first[..40] + "…" : first);
            return list.Count;
        }

        /// <summary>
        /// 长任务模式下模型只回了一段话想收尾，但计划里还有没完成的步骤：补一句「继续」（员工看得到）接着做，返回 true。
        /// 不补的情况：没开长任务（<see cref="AgentOptions.KeepGoingNudges"/> 为 0）、次数用完、这一轮还没做过操作（纯问答）、
        /// 没有计划或计划都做完了、已经要停了；以及上一次补过之后它还是只回文字——它坚持要停，多半真要员工拿主意，照常结束。
        /// </summary>
        bool KeepGoing()
        {
            var again = keptGoingLastTurn;
            keptGoingLastTurn = false;
            if (_options.KeepGoingNudges <= 0 || keepGoingNudges >= _options.KeepGoingNudges || again
                || toolCalls == 0 || !TaskPlan.HasOpenSteps(ctx.Plan) || ct.IsCancellationRequested)
            {
                return false;
            }
            keepGoingNudges++;
            keptGoingLastTurn = true;
            var open = ctx.Plan.Count(p => p.Status != "completed");
            var nudge = ChatMessage.User(LongTaskMode.KeepGoingText(open));
            nudge.TurnContext = LongTaskMode.KeepGoingGuidance;
            Append(nudge);
            observer.OnInterjection(nudge);
            using var g = trace.Begin("keep_going", "长任务接着做", $"计划还有 {open} 步没完成，第 {keepGoingNudges}/{_options.KeepGoingNudges} 次补「继续」");
            return true;
        }

        ChatMessage? ToolMessageOf(ToolCall call) =>
            newMessages.LastOrDefault(m => m.Role == ChatRole.Tool && m.ToolCallId == call.Id);

        // 暂停前的收尾回答：不带工具，模型只能用文字说明情况。出错就算了，暂停照常
        // 预算停下后也会调这一次、不再查预算（审计 B-03，设计如此）：最多多一次不带工具的短调用，换员工看得懂的说明；
        // 用量照常计入，可以用 WrapUpOnPause 关掉
        async Task WrapUpAsync(string note)
        {
            if (!_options.WrapUpOnPause || ct.IsCancellationRequested
                || newMessages.LastOrDefault() is not { Role: ChatRole.Tool } last)
            {
                return;
            }
            last.Content += note;
            using var step = trace.Begin("model", modelName ?? "", "暂停前总结");
            try
            {
                var turn = await _gateway.CompleteAsync(
                    new ChatRequest
                    {
                        Scene = scene,
                        Messages = history,
                        Stream = true,
                        ModelId = modelId,
                        ConversationId = ctx.ConversationId,
                    },
                    observer,
                    ct);
                if (turn.Usage is { } u)
                {
                    usage = usage is null ? u : usage + u;
                }
                step.PromptTokens = turn.Usage?.PromptTokens ?? 0;
                step.CompletionTokens = turn.Usage?.CompletionTokens ?? 0;
                // 不带工具也可能吐出工具调用（个别模型），丢掉，只留文字。
                // 写成正文的调用标记（DeepSeek 的 DSML）也要去掉：评测里空转暂停后，模型被告知「不要再调用工具」，
                // 还是在正文里写了一串 DSML，员工看到的「总结」就是这串标记
                var text = ToolMarkup.Extract(turn.Content).Text;
                if (text.Trim().Length == 0)
                {
                    return;
                }
                var answer = ChatMessage.Assistant(text.Trim(), null, turn.Reasoning.Length > 0 ? turn.Reasoning : null);
                answer.ModelName = turn.ModelName;
                answer.PromptTokens = turn.Usage?.PromptTokens;
                answer.CompletionTokens = turn.Usage?.CompletionTokens;
                Append(answer);
                observer.OnAssistantMessage(answer);
            }
            catch (Exception ex) when (ex is GatewayException || (ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                step.Status = "error";
                step.Summary = ex.Message;
            }
        }

        async Task<ChatTurn> RecoverLeakedCallsAsync(ChatTurn leaked)
        {
            using var step = trace.Begin("recover", "");
            var (clean, calls) = ToolMarkup.Extract(leaked.Content);
            var mapped = tools is null ? new List<ToolCall>() : calls.Select(MapLeakedCall).OfType<ToolCall>().ToList();
            if (calls.Count > 0 && mapped.Count == calls.Count)
            {
                step.Summary = $"模型把 {calls.Count} 个工具调用写进了正文，已识别：{string.Join("、", mapped.Select(c => c.Name))}";
                return WithContent(leaked, clean, mapped);
            }
            step.Status = "warning";
            step.Summary = tools is null ? "对话模式下模型想调用工具，已去掉调用标记" : $"认不出的工具调用：{string.Join("、", calls.Select(c => c.Name).Distinct())}";
            // 提醒后再要一次回答（审计 G-04：以前整轮只重试一次，长任务里第二次写坏就只能拿到一段去掉标记的空话）。
            // 每步最多 MaxMarkupRetriesPerStep 次、整轮最多 MaxMarkupRetries 次，防止模型一直写坏时无限重试烧 token。
            // 不往界面流式输出（前面那段已经流出去了），新回答出来后整条替换
            var usageSoFar = leaked.Usage;
            for (var attempt = 0; attempt < MaxMarkupRetriesPerStep && markupRetries < MaxMarkupRetries; attempt++)
            {
                markupRetries++;
                if (attempt == 0)
                {
                    observer.OnNotice(LeakRetryNotice);
                }
                try
                {
                    var retry = await _gateway.CompleteAsync(new ChatRequest
                    {
                        Scene = scene,
                        Messages = history.Append(ChatMessage.User(LeakNote(tools is not null, calls.Select(c => c.Name)))).ToList(),
                        Tools = tools,
                        Stream = true,
                        ModelId = modelId,
                        ConversationId = ctx.ConversationId,
                    }, null, ct);
                    // 每次请求的用量都算上（外面按返回的这一轮累计）
                    usageSoFar = Sum(usageSoFar, retry.Usage);
                    if (retry.ToolCalls.Count > 0 || !ToolMarkup.Contains(retry.Content))
                    {
                        step.Summary += attempt == 0 ? "；提醒后重新回答" : $"；提醒 {attempt + 1} 次后重新回答";
                        return WithContent(retry, retry.Content, retry.ToolCalls, usageSoFar);
                    }
                    // 又写进了正文：这次认得出来就直接用
                    var (retryClean, retryCalls) = ToolMarkup.Extract(retry.Content);
                    var retryMapped = tools is null ? new List<ToolCall>() : retryCalls.Select(MapLeakedCall).OfType<ToolCall>().ToList();
                    if (retryCalls.Count > 0 && retryMapped.Count == retryCalls.Count)
                    {
                        step.Summary += $"；重答后识别：{string.Join("、", retryMapped.Select(c => c.Name))}";
                        return WithContent(retry, retryClean, retryMapped, usageSoFar);
                    }
                    clean = retryClean;
                    calls = retryCalls;
                }
                catch (GatewayException ex)
                {
                    step.Summary += $"；重试失败：{ex.Message}";
                    break;
                }
            }
            leaked = WithContent(leaked, leaked.Content, leaked.ToolCalls, usageSoFar);
            return WithContent(leaked, clean.Length > 0 ? clean : tools is null ? ChatModeFallback : AgentModeFallback, Array.Empty<ToolCall>());
        }

        ToolCall? MapLeakedCall(LeakedToolCall c) => MapLeaked(c, _tools);

        // ok：工具真的执行成功了；没执行（拦下、拒绝、停止、参数错）和执行失败都是 false
        void AppendTool(ToolCall call, string content, List<Attachment>? attachments = null, bool ok = false)
        {
            var m = ChatMessage.ToolResult(call, content);
            m.Failed = !ok;
            if (attachments is { Count: > 0 })
            {
                m.Attachments.AddRange(attachments);
            }
            Append(m);
            observer.OnToolMessage(m);
        }
    }
}
