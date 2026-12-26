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
        // 一个工具调用的完整过程：判定 → 钩子 → 确认 / 规则 / 审核员 → 执行 → 收尾（原来是 RunAsync 里的本地函数，原样搬过来）
        async Task<bool> HandleCallAsync(ToolCall call, string rationale, ToolContext context, IAgentObserver obs, Trace trace, CancellationToken token)
        {
            if (Pause is not null)
            {
                await Pause(token);
                if (token.IsCancellationRequested)
                {
                    // 暂停中被停止：这个调用不执行了，但要给它一个结果，上下文里调用和结果才配得上
                    AppendTool(call, "已停止：用户在执行前停止了任务");
                    return false;
                }
            }
            var prepared = await PrepareCallAsync(call, rationale, context, obs, trace, token);
            if (!prepared.Ready)
            {
                return prepared.Ok;
            }
            return FinishCall(prepared, await ExecuteCallAsync(prepared, context, token), obs, trace);
        }

        // 连着几个都能同时跑的调用（只读专家）：先按顺序判定、确认，再一起执行，最后按原来的顺序收尾。
        // 收尾（记审计、通知界面、写进上下文）还是一个一个来，结果的顺序和模型发起调用的顺序一致
        async Task<List<bool>> HandleParallelAsync(IReadOnlyList<ToolCall> batch, string rationale, ToolContext context, IAgentObserver obs, Trace trace, CancellationToken token)
        {
            var prepared = new List<PreparedCall>();
            foreach (var call in batch)
            {
                prepared.Add(await PrepareCallAsync(call, rationale, context, obs, trace, token));
            }
            // 一个一个启动：每个工具在开始执行时取走自己的调用 ID（CurrentCallId），之后才 await
            var running = prepared.Select(p => p.Ready ? ExecuteCallAsync(p, context, token) : Task.FromResult<ToolResult?>(null)).ToList();
            await Task.WhenAll(running);
            var oks = new List<bool>();
            for (var k = 0; k < prepared.Count; k++)
            {
                oks.Add(prepared[k].Ready ? FinishCall(prepared[k], running[k].Result!, obs, trace) : prepared[k].Ok);
            }
            return oks;
        }

        // 第几个调用开始，连着有几个可以同时执行（至少 2 个才算，最多 MaxParallelTools 个）
        int ParallelRun(IReadOnlyList<ToolCall> calls, int from)
        {
            var n = 0;
            while (from + n < calls.Count && n < MaxParallelTools && _tools.Get(calls[from + n].Name) is IParallelTool parallel)
            {
                try
                {
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(calls[from + n].ArgumentsJson) ? "{}" : calls[from + n].ArgumentsJson);
                    if (!parallel.CanRunInParallel(doc.RootElement))
                    {
                        break;
                    }
                }
                catch (JsonException)
                {
                    break;
                }
                n++;
            }
            return n >= 2 ? n : 0;
        }

        // 判定风险、请员工确认。不需要执行的（工具不存在、参数不对、被拦截、被拒绝）在这里就写好结果
        async Task<PreparedCall> PrepareCallAsync(ToolCall call, string rationale, ToolContext context, IAgentObserver obs, Trace trace, CancellationToken token)
        {
            var step = trace.Begin("tool", call.Name);
            var tool = _tools.Get(call.Name);
            if (tool is null)
            {
                AppendTool(call, MissingToolText(call.Name, _tools));
                step.Dispose();
                return PreparedCall.Done(call, false);
            }

            JsonElement args;
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                args = doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                AppendTool(call, $"错误：参数不是合法的 JSON（{ex.Message}），请修正后重试");
                step.Dispose();
                return PreparedCall.Done(call, false);
            }

            PolicyDecision decision;
            string summary;
            try
            {
                decision = Decide(call, tool, args, context);
                summary = tool.Describe(args);
            }
            catch (Exception ex)
            {
                AppendTool(call, $"错误：{ex.Message}");
                step.Dispose();
                return PreparedCall.Done(call, false);
            }
            // IT 的钩子（docs/hooks.md）：问一下公司的安全检查，只会收紧（拦下、必须确认）
            if (context.Hooks is { IsEmpty: false } hooks)
            {
                decision = await hooks.BeforeAsync(HookCallOf(call, context), decision, token);
            }

            obs.OnToolStarted(call, summary, decision);
            var audit = new AuditEntry
            {
                ConversationId = context.ConversationId,
                GrantId = context.GrantId,
                TaskId = context.TaskId,
                Scene = scene,
                ToolName = call.Name,
                Arguments = call.ArgumentsJson,
                Risk = decision.Level switch { RiskLevel.Blocked => "blocked", RiskLevel.Confirm => "confirm", _ => "auto" },
            };

            if (decision.Level == RiskLevel.Blocked)
            {
                audit.Decision = "blocked";
                audit.Status = "skipped";
                audit.Summary = decision.Reason;
                _audit.Record(audit);
                var blocked = ToolResult.Fail($"已被安全策略阻止：{decision.Reason}。请不要尝试用其他方式绕过，向用户说明原因即可。");
                obs.OnToolFinished(call, blocked, "blocked");
                AppendTool(call, blocked.Output);
                step.Dispose();
                return PreparedCall.Done(call, true); // 被阻止不算失败，模型应向用户解释
            }

            var decisionText = "auto";
            ReviewResult? review = null;
            if (decision.Level == RiskLevel.Confirm)
            {
                // 1. 检查持久化规则
                if (!decision.AlwaysAsk && _approvals.IsAllowed(decision.Rule))
                {
                    decisionText = "remembered";
                }
                // 2. 检查会话级临时授权（本次任务内同类操作）。高危的从不自动放行：
                //    授权按程序名记（"python"、"git status"），同一个程序的删除、改系统设置照样要问
                else if (!decision.AlwaysAsk && decision.Effect != CommandEffect.Destructive && IsSessionApproved(call.Name, summary, decision))
                {
                    decisionText = "session";
                }
                // 3. AI 审核员（员工打开了「自动审核」、IT 也允许）：能交给它的确认先请它判断，
                //    放行的直接执行，明显越界的不执行，拿不准的照旧问员工。高危、每次都要问的、密码相关的不交给它（ActionReview.Eligible）
                else if ((review = await ReviewAsync(call, summary, decision, rationale, context, token)) is { Verdict: not ReviewVerdict.Ask })
                {
                    if (review.Verdict == ReviewVerdict.Deny)
                    {
                        audit.Decision = "blocked";
                        audit.Status = "skipped";
                        audit.Summary = "AI 审核员拦下：" + review.Reason;
                        _audit.Record(audit);
                        var denied = ToolResult.Fail($"AI 审核员没有放行这一步：{(review.Reason.Length > 0 ? review.Reason : "看不出是员工要求的操作")}。"
                            + "不要换个方式绕过；如果这一步确实是员工要的，停下来用文字向员工说明要做什么、为什么，请员工确认或自己操作。");
                        obs.OnToolFinished(call, denied, "blocked");
                        AppendTool(call, denied.Output);
                        step.Dispose();
                        return PreparedCall.Done(call, true);
                    }
                    decisionText = "reviewed";
                    audit.Summary = "AI 审核员放行：" + review.Reason;
                }
                else
                {
                    // 审核员看过但拿不准 / 没响应：照旧问员工，卡片上写明为什么没放行（员工和 IT 才知道自动审核在干活、卡在哪）
                    if (review is { Reason.Length: > 0 })
                    {
                        decision = decision with { Reason = $"{decision.Reason}；{ActionReview.UnsurePrefix}{review.Reason}" };
                    }
                    // 同一步的几个确认已经在一张合并卡上回答过（docs/approval-p0.md 第 7 节）：
                    // 判定和当时一样才用那个回答；变严了（比如上一个调用的结果触发了污染模式）就单独再问
                    var choice = preAnswers.Remove(call.Id, out var pre) && SameDecision(pre.Decision, decision)
                        ? pre.Choice
                        : await _confirm.ConfirmAsync(new ConfirmRequest
                        {
                            ConversationId = context.ConversationId,
                            Call = call,
                            Summary = summary,
                            Decision = decision,
                            Rationale = rationale,
                        }, token);
                    checkpoint.Asked(choice == ConfirmChoice.Reject);
                    SaveCheckpoint();

                    if (choice == ConfirmChoice.Reject)
                    {
                        audit.Decision = "rejected";
                        audit.Status = "skipped";
                        _audit.Record(audit);
                        var rejected = ToolResult.Fail("用户拒绝了这个操作。请询问用户希望怎么做，不要重复同样的操作。");
                        obs.OnToolFinished(call, rejected, "rejected");
                        AppendTool(call, rejected.Output);
                        step.Dispose();
                        return PreparedCall.Done(call, true);
                    }
                    // 3. 处理持久化规则（AllowAlways）
                    if (choice == ConfirmChoice.AllowAlways && decision.Rule is not null)
                    {
                        _approvals.Add(decision.Rule);
                    }
                    // 4. 处理会话级临时授权（AllowForSession）
                    else if (choice == ConfirmChoice.AllowForSession && decision.Effect != CommandEffect.Destructive)
                    {
                        AddSessionApproval(call.Name, summary, decision);
                    }
                    decisionText = "approved";
                }
            }
            lock (recentSteps)
            {
                recentSteps.Add($"{call.Name}：{summary}");
                if (recentSteps.Count > 12)
                {
                    recentSteps.RemoveAt(0);
                }
            }
            return new PreparedCall(call, tool, args, decisionText, audit, step) { Effect = decision.Effect };
        }

        // 真正执行。调用 ID 在第一个 await 之前交给工具，几个同时执行的工具各拿各的
        async Task<ToolResult?> ExecuteCallAsync(PreparedCall p, ToolContext context, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(p.Tool! is ILongRunningTool longRunning ? longRunning.Timeout : _options.ToolTimeout);
            try
            {
                context.CurrentCallId = p.Call.Id;
                string summary;
                try
                {
                    summary = p.Tool.Describe(p.Args);
                }
                catch (Exception)
                {
                    summary = p.Call.Name;
                }
                // 几件事同时做：写操作排队，一次一个（等锁时被停止就直接放弃这一步）
                // 沙箱工具在容器里执行、碰不到员工电脑，几件同时改各在各的容器里：不排队（docs/c4-parallel-writes.md）
                using var held = WriteGate is not null && p.Effect != CommandEffect.Read && p.Tool is not Flyknit.Core.Sandbox.ISandboxedTool
                    ? await WriteGate.AcquireAsync(token) : null;
                checkpoint.ToolStarted(p.Call.Id, p.Call.Name, summary);
                SaveCheckpoint();
                return await p.Tool.ExecuteAsync(p.Args, context, timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return ToolResult.Fail("工具执行超时");
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Fail("用户已停止任务");
            }
            catch (Exception ex)
            {
                return ToolResult.Fail($"执行失败：{ex.Message}");
            }
        }

        // 收尾：用量和预算、执行记录、审计、通知界面、产出文件检查，最后把结果写进上下文
        bool FinishCall(PreparedCall p, ToolResult? executed, IAgentObserver obs, Trace trace)
        {
            using var step = p.Step!;
            var call = p.Call;
            // 太长的结果存成文件，模型拿到开头、结尾和路径（见 ToolOutputSpill）
            var raw = executed ?? ToolResult.Fail("执行失败");
            // 连接器、浏览器、命令输出里的 Cookie / 令牌 / 密码：进模型上下文、存进对话和审计之前先打码
            if (SecretRedactor.AppliesTo(call.Name) && raw.Output.Length > 0)
            {
                raw = raw with { Output = SecretRedactor.Redact(raw.Output) };
            }
            // 外部内容：清掉看不见的字符和伪造的角色标记；像是在给 AI 下指令的，结果前加提醒，这一轮进入污染模式
            if (PromptInjectionGuard.IsUntrusted(call.Name) && raw.Output.Length > 0)
            {
                var finding = PromptInjectionGuard.Scan(raw.Output);
                raw = raw with { Output = PromptInjectionGuard.Neutralize(raw.Output) };
                if (finding is not null)
                {
                    raw = raw with { Output = PromptInjectionGuard.Warning(finding) + raw.Output };
                    if (taint is null)
                    {
                        taint = finding;
                        step.Summary = (step.Summary ?? "") + "；疑似提示词注入，这一轮之后的操作都要确认";
                        observer.OnNotice(InjectionNotice);
                    }
                }
            }
            // IT 的工具规则：结果打码、加一句公司规定（在落盘之前，存下来的也是打过码的）
            if (ctx.Rules is { IsEmpty: false } toolRules)
            {
                raw = raw with { Output = toolRules.Annotate(call.Name, call.ArgumentsJson, raw.Output) };
            }
            // 工具返回的图片先存成文件（结果里补上路径、算进产出、挂成附件），再按长度落盘
            var (withImages, images) = ToolImageStore.Save(raw, _options.ToolOutputDir, call.Name, call.Id);
            var result = ToolOutputSpill.Apply(withImages, _options.MaxToolOutputChars, _options.ToolOutputDir, call.Name, call.Id);
            if (result.Usage is { } toolUsage)
            {
                // 派遣出去的专家用掉的 token：算进这次运行的用量和预算
                usage = usage is null ? toolUsage : usage + toolUsage;
            }
            budget.AddExternal(result.BudgetTokens);
            if (result.Trace is { } traceNote)
            {
                step.Relabel(traceNote.Kind, traceNote.Name);
                step.Summary = traceNote.Summary;
                step.Detail = traceNote.Detail;
                step.PromptTokens = result.Usage?.PromptTokens ?? 0;
                step.CompletionTokens = result.Usage?.CompletionTokens ?? 0;
            }
            if (result.EndRun && result.Ok)
            {
                endRequested = true;
            }
            var audit = p.Audit!;
            audit.Decision = p.DecisionText;
            audit.Status = result.Ok ? "ok" : "error";
            // AI 审核员放行的：判定时写下的理由留在前面，安全记录里看得出为什么没问员工
            var summaryText = p.DecisionText == "reviewed" && audit.Summary.Length > 0 ? audit.Summary + "｜" + result.Output : result.Output;
            audit.Summary = summaryText.Length > 500 ? summaryText[..500] : summaryText;
            _audit.Record(audit);
            // 审计 R-05：结果一拿到就先记进断点（打过码的摘要 + 产出文件），再通知界面、检查产出文件。
            // 以前要等收尾全做完才更新，这中间程序被关，「继续」时只知道它开始了、不知道做成了什么。
            checkpoint.ToolExecuted(call.Id, result.Ok, result.Output, result.Outputs);
            SaveCheckpoint();

            obs.OnToolFinished(call, result, p.DecisionText);
            ctx.Hooks?.After(HookCallOf(call, ctx), result.Ok, result.Output);
            var text = result.Output;
            if (result.Outputs.Count > 0)
            {
                // 同一个文件被改好几次只报一次，按最后一次的状态
                var files = OutputTracker.Describe(result.Outputs).Where(f => _outputs.Add(f.Path)).ToList();
                if (files.Count > 0)
                {
                    obs.OnOutputsProduced(files);
                }
                foreach (var path in result.Outputs.Where(p => !_produced.Contains(p, StringComparer.OrdinalIgnoreCase)))
                {
                    _produced.Add(path);
                }
                if (_options.VerifyOutputs)
                {
                    // 当场检查这一步产出的文件，结果附在工具结果后面：模型看得到行数、页数，发现不对当场就能修。
                    // 检查不影响这一步算成功还是失败
                    using var verifyStep = trace.Begin("verify", "");
                    var checks = result.Outputs.Where(OutputVerifier.IsDocument).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(OutputVerifier.MaxFiles).Select(OutputVerifier.Check).ToList();
                    var problems = checks.Count(c => c.Status == OutputCheckStatus.Problem);
                    outputProblems += problems;
                    verifyStep.Summary = checks.Count == 0 ? "没有需要检查的文档" : problems == 0 ? $"检查了 {checks.Count} 个文件" : $"{problems} 个文件有问题";
                    if (problems > 0)
                    {
                        verifyStep.Status = "warning";
                    }
                    if (OutputVerifier.Describe(checks) is { } note)
                    {
                        text += note;
                    }
                }
            }
            AppendTool(call, text, images, ok: result.Ok);
            checkpoint.ToolFinished(call.Id, result.Ok);
            SaveCheckpoint();
            return result.Ok;
        }

        static HookCall HookCallOf(ToolCall call, ToolContext context) =>
            new(call.Name, call.ArgumentsJson, context.ConversationId, context.RunId, context.TaskId, context.GrantId);

        // 一个调用的最终判定：工具自己的判定 → IT 的工具规则（只收紧）→ 污染模式（只收紧）
        PolicyDecision Decide(ToolCall call, ITool tool, JsonElement args, ToolContext context)
        {
            var decision = tool.Assess(args, context);
            // IT 的工具规则：只会收紧（拦下、必须确认），见 ToolRules
            if (context.Rules is { IsEmpty: false } rules)
            {
                decision = rules.Apply(call.Name, call.ArgumentsJson, decision);
            }
            // 污染模式：读到过疑似注入的内容后，非只读操作一律请员工确认，「以后自动」「本次都允许」也跳过
            // 沙箱容器里的操作影响出不了容器，不拦；能带出容器的出口（推送、建 PR）照样拦
            if (taint is not null && decision.Level != RiskLevel.Blocked && tool is not Sandbox.ISandboxedTool
                && !PromptInjectionGuard.StaysAutomaticWhenTainted(call.Name, decision, tool is Mcp.McpTool m ? m.IsReadOnly : PlanMode.Allows(tool)))
            {
                decision = (decision.Level == RiskLevel.Auto ? PolicyDecision.Confirm(TaintReason) with { Effect = decision.Effect, Rule = decision.Rule } : decision with { Reason = TaintReason + "；" + decision.Reason })
                    with { AlwaysAsk = true };
            }
            return decision;
        }

        // 请 AI 审核员看一步。不能交给它（没开、不符合条件、次数用完、已在合并卡上回答过）时返回 null，照旧问员工
        async Task<ReviewResult?> ReviewAsync(ToolCall call, string summary, PolicyDecision decision, string rationale, ToolContext context, CancellationToken token)
        {
            if (context.Reviewer is not { } reviewer || taint is not null || !ActionReview.Eligible(call.Name, decision)
                || !reviewBudget.CanReview || preAnswers.ContainsKey(call.Id))
            {
                return null;
            }
            List<string> steps;
            lock (recentSteps)
            {
                steps = recentSteps.ToList();
            }
            ReviewResult result;
            try
            {
                result = await reviewer.ReviewAsync(new ReviewRequest
                {
                    UserRequest = context.UserRequest,
                    ToolName = call.Name,
                    Summary = summary,
                    PolicyReason = decision.Reason,
                    ArgumentsJson = call.ArgumentsJson,
                    Workspace = context.Workspace ?? "",
                    Permission = PermissionModes.Describe(context.EffectivePermission, context.Workspace),
                    RecentSteps = steps,
                    Unattended = context.Unattended,
                }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return new ReviewResult(ReviewVerdict.Ask, "审核员没有响应");
            }
            reviewBudget.Record(result.Verdict);
            return result;
        }

        // 要不要真的问员工：长期规则、本任务授权都放行不了的确认
        bool NeedsAsking(ToolCall call, string summary, PolicyDecision decision) =>
            decision.Level == RiskLevel.Confirm
            && !(!decision.AlwaysAsk && _approvals.IsAllowed(decision.Rule))
            && !(!decision.AlwaysAsk && decision.Effect != CommandEffect.Destructive && IsSessionApproved(call.Name, summary, decision));

        static bool SameDecision(PolicyDecision a, PolicyDecision b) =>
            a.Level == b.Level && a.Effect == b.Effect && a.AlwaysAsk == b.AlwaysAsk && a.Reason == b.Reason;

        // 同一步里有好几个要员工确认的调用：先一起判定，合成一张卡问一次（docs/approval-p0.md 第 7 节）。
        // 只预判、不执行、不通知界面；真正执行时每个调用照旧完整走一遍判定，和这里不一样的单独再问。
        // 宿主不支持合并（命令行、IDE、手机端、专家的确认）时什么都不做，照旧一个一个问
        async Task PreConfirmAsync(IReadOnlyList<ToolCall> calls, string rationale, ToolContext context, CancellationToken token)
        {
            preAnswers.Clear();
            if (calls.Count < 2 || _confirm is not IBatchConfirmationHandler { CanBatch: true } batch)
            {
                return;
            }
            var asks = new List<ConfirmRequest>();
            foreach (var call in calls)
            {
                if (_tools.Get(call.Name) is not { } tool)
                {
                    continue;
                }
                try
                {
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                    var args = doc.RootElement.Clone();
                    var decision = Decide(call, tool, args, context);
                    var summary = tool.Describe(args);
                    // 会交给 AI 审核员的先不合并问：审核员放行就不用打扰员工，拿不准的到执行时单独问
                    var reviewable = context.Reviewer is not null && taint is null && reviewBudget.CanReview && ActionReview.Eligible(call.Name, decision);
                    if (NeedsAsking(call, summary, decision) && !reviewable)
                    {
                        asks.Add(new ConfirmRequest
                        {
                            ConversationId = context.ConversationId,
                            Call = call,
                            Summary = summary,
                            Decision = decision,
                            Rationale = rationale,
                        });
                    }
                }
                catch (Exception)
                {
                    // 参数不对、判定出错：留给执行时按原来的方式处理
                }
            }
            if (asks.Count < 2)
            {
                return;
            }
            IReadOnlyDictionary<string, ConfirmChoice> answers;
            try
            {
                answers = await batch.ConfirmBatchAsync(asks, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            foreach (var ask in asks)
            {
                if (answers.TryGetValue(ask.Call.Id, out var choice))
                {
                    preAnswers[ask.Call.Id] = (ask.Decision, choice);
                }
            }
        }

        // 会话级授权的辅助函数（本地函数）：键怎么算见 SessionApprovals.KeyFor
        // 判定自己带了键（网页操作按网站）就用它，否则按规则候选 / 摘要算
        bool IsSessionApproved(string toolName, string summary, PolicyDecision decision) =>
            ctx.SessionApprovals!.Contains(decision.SessionKey ?? SessionApprovals.KeyFor(toolName, summary, decision.Rule));

        void AddSessionApproval(string toolName, string summary, PolicyDecision decision) =>
            ctx.SessionApprovals!.Add(decision.SessionKey ?? SessionApprovals.KeyFor(toolName, summary, decision.Rule));
    }
}
