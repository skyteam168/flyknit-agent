using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Agent;

/// <summary>
/// 思考 → 规划 → 执行 → 观察 的循环：
/// 调用模型 → 模型返回工具调用 → 按策略阻止 / 确认 / 自动执行 → 结果回填 → 再次调用模型，直到模型给出最终答复。
/// </summary>
public sealed class AgentLoop
{
    private readonly IChatGateway _gateway;
    private readonly ToolRegistry _tools;
    private readonly IConfirmationHandler _confirm;
    private readonly IAuditSink _audit;
    private readonly AgentOptions _options;

    /// <summary>用户授权过的操作（同样的命令确认一次后不再询问）。由宿主提供并持久化，跨对话、跨重启有效。</summary>
    private readonly ApprovalStore _approvals;

    /// <summary>
    /// 会话级临时授权：本次任务内同类操作不再询问。ToolContext 没带进来时用这一份；
    /// 带进来的（主助手的那份）由派出去的专家、子代理共用，见 <see cref="SessionApprovals"/>。
    /// </summary>
    private readonly SessionApprovals _sessionApprovals = new();

    /// <summary>本轮已经报过的产出文件，避免同一个文件反复出现在界面上。</summary>
    private readonly HashSet<string> _outputs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本轮工具报告过的全部产出路径（按出现顺序），交付前再检查一遍。</summary>
    private readonly List<string> _produced = new();

    private const string UpdatePlanName = "update_plan";

    /// <summary>一次最多同时执行几个可以并行的调用（只读专家）。</summary>
    public const int MaxParallelTools = 3;

    // ---------- 模型把工具调用写进正文 ----------

    public const string LeakRetryNotice = "模型返回的格式不对，正在重新生成回答…";

    /// <summary>读到疑似提示词注入的内容时给员工的提示。</summary>
    public const string InjectionNotice = "读到的内容里有像是在给 AI 下指令的文字（可能是提示词注入），这一轮接下来除了查看，每一步都会先请你确认。";

    internal const string TaintReason = "这一轮读到的内容里有疑似提示词注入，为安全起见这一步需要你确认";

    public const string ChatModeFallback = "（AI 想执行操作，但对话模式下不能调用工具。需要它操作电脑的话，请切换到“办事”模式再问一次。）";

    public const string AgentModeFallback = "（模型返回的工具调用格式无法识别，没有执行。请再试一次，或者换一个模型。）";

    private static string LeakNote(bool toolsAvailable, IEnumerable<string> names) => toolsAvailable
        ? $"（系统提示）你刚才把工具调用（{string.Join("、", names.Distinct())}）写成了正文里的标记，这样不会被执行。请通过函数调用接口调用提供的工具，只能用工具列表里有的工具；不需要工具就直接用文字回答。"
        : "（系统提示）当前是对话模式，没有可用的工具，不能执行命令或读写文件。请直接用文字回答；如果确实需要操作电脑，告诉用户切换到“办事”模式。";

    private static readonly HashSet<string> ShellAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "shell", "cmd", "powershell", "pwsh", "terminal", "execute_command", "run_command", "exec", "command", "run_terminal_cmd",
    };

    private static readonly HashSet<string> ReadAliases = new(StringComparer.OrdinalIgnoreCase) { "read", "cat", "open_file", "view_file", "readfile" };

    private static readonly HashSet<string> ListAliases = new(StringComparer.OrdinalIgnoreCase) { "ls", "dir", "list_directory", "list_files", "listdir" };

    /// <summary>
    /// 正文里认出来的调用 → 能执行的工具调用。工具列表里有同名的直接用；模型训练时常用的几个名字
    /// （bash、cmd、cat、ls…）映射到对应的工具；其余认不出来，返回 null。
    /// </summary>
    /// <summary>上游没报用量时估一次调用的 token：发出去的上下文加上这次的回答。宁多勿少。</summary>
    internal static long EstimateTokens(IReadOnlyList<ChatMessage> history, ChatTurn turn)
    {
        long total = 0;
        foreach (var m in history)
        {
            total += Context.TokenEstimator.Estimate(m.Content ?? "");
        }
        total += Context.TokenEstimator.Estimate(turn.Content ?? "") + Context.TokenEstimator.Estimate(turn.Reasoning ?? "");
        foreach (var call in turn.ToolCalls)
        {
            total += Context.TokenEstimator.Estimate(call.ArgumentsJson ?? "");
        }
        return Math.Max(total, 1);
    }

    public static ToolCall? MapLeaked(LeakedToolCall call, ToolRegistry registry)
    {
        var id = "call_" + Guid.NewGuid().ToString("N")[..16];
        if (registry.Get(call.Name) is not null)
        {
            return new ToolCall(id, call.Name, call.Arguments.ToJsonString());
        }
        string? Arg(params string[] keys) =>
            keys.Select(k => call.Arguments[k]).OfType<System.Text.Json.Nodes.JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : null).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        if (ShellAliases.Contains(call.Name) && registry.Get("run_shell") is not null && Arg("command", "cmd", "script", "code", "commandLine") is { } command)
        {
            var args = new System.Text.Json.Nodes.JsonObject { ["command"] = command };
            var shell = call.Name.ToLowerInvariant() switch
            {
                // Mac 上 run_shell 本来就是 zsh / bash
                "bash" or "sh" or "zsh" or "shell" or "terminal" when OperatingSystem.IsMacOS() => call.Name.ToLowerInvariant() == "bash" ? "bash" : null,
                "cmd" => "cmd",
                "powershell" or "pwsh" => "powershell",
                // 模型常在 bash 的名义下写 cmd 语法（2>nul、&、&&），PowerShell 5 不认这些
                _ => command.Contains("2>nul", StringComparison.OrdinalIgnoreCase) || command.Contains("&&") || command.Contains(" & ") ? "cmd" : null,
            };
            if (shell is not null)
            {
                args["shell"] = shell;
            }
            if (Arg("cwd", "workdir", "working_directory") is { } cwd)
            {
                args["working_directory"] = cwd;
            }
            return new ToolCall(id, "run_shell", args.ToJsonString());
        }
        if (ReadAliases.Contains(call.Name) && registry.Get("read_file") is not null && Arg("path", "file", "file_path", "filename") is { } file)
        {
            return new ToolCall(id, "read_file", new System.Text.Json.Nodes.JsonObject { ["path"] = file }.ToJsonString());
        }
        if (ListAliases.Contains(call.Name) && registry.Get("list_dir") is not null && Arg("path", "dir", "directory") is { } dir)
        {
            return new ToolCall(id, "list_dir", new System.Text.Json.Nodes.JsonObject { ["path"] = dir }.ToJsonString());
        }
        return null;
    }

    private static ChatTurn WithContent(ChatTurn turn, string content, IReadOnlyList<ToolCall> calls, TokenUsage? usage = null) => new()
    {
        Content = content,
        Reasoning = turn.Reasoning,
        ToolCalls = calls,
        FinishReason = turn.FinishReason,
        ModelName = turn.ModelName,
        Usage = usage ?? turn.Usage,
        ContextLength = turn.ContextLength,
    };

    private static TokenUsage? Sum(TokenUsage? a, TokenUsage? b) => a is null ? b : b is null ? a : a + b;

    /// <summary>做了几步还没列计划时的提醒。</summary>
    public static string PlanNudgeText(int actions) => $"""


        【系统提醒】这个任务已经做了 {actions} 步，还没有列计划。如果后面还有好几步，先用 update_plan 把剩下的步骤列出来再继续；
        如果马上就能做完，忽略这条，直接完成。
        """;

    /// <summary>有计划但卡住了（连续失败、原地打转）时的提醒。</summary>
    /// <summary>有计划、做了好几步却一直没更新：提醒勾掉做完的步骤（员工靠右侧计划看进度）。</summary>
    public static string PlanStaleText(int actions) => $"""


        【系统提醒】自上次更新计划以来已经做了 {actions} 步操作，计划还停在原来的状态。
        如果有步骤已经完成，用 update_plan 把它标成 completed、把下一步标成 in_progress，员工在界面上靠它看进度；如果确实还在同一步，忽略这条提醒继续。
        """;

    /// <summary>连着失败两次时附在最后一个工具结果后面：先找原因，不要换个写法硬试。</summary>
    public static string FailureStreakText(int max) => $"""


        【系统提醒】已经连着失败 2 次（连续 {max} 次会暂停任务）。先停下来仔细读上面的报错原文，找到真正的原因
        （命令或语法写法、名字拼错、表 / 文件 / 字段不存在、权限、连接、程序没装），针对原因改，不要只换个写法再试一次。
        如果还是同一个原因，或者缺只有用户知道的信息（地址、账号、库名），就用 ask_user 问用户，或者停下来说明情况。
        """;

    public const string ReplanText = """


        【系统提醒】现在的做法不太顺。先回头看看计划：这一步行不通就用 update_plan 改掉它（换个办法、拆小、或者标记需要用户帮忙），再继续执行。
        """;

    /// <summary>
    /// 运行中用户又说的话（插话）。每次调模型之前、以及模型准备收尾时取一次：有就作为用户消息接进上下文，
    /// 模型下一步就会读到，不用等这一轮跑完或者停掉重来。宿主按会话提供，取走即清空。
    /// </summary>
    public Func<IReadOnlyList<ChatMessage>>? Interjections { get; init; }

    /// <summary>
    /// 暂停闸门：每一步调模型之前、每个工具执行之前过一下。宿主在用户暂停时让它一直等着（直到继续或停止），
    /// 正在进行的那次模型调用 / 那个工具会先做完，不会被打断在半中间。停止时应正常返回（不抛异常），由循环自己收尾。
    /// </summary>
    public Func<CancellationToken, Task>? Pause { get; init; }

    /// <summary>
    /// 每产生一条新消息（模型的回答、工具结果、插话、系统提醒）就交给宿主保存一次：
    /// 长任务做到一半程序被关、电脑重启，已经做过的步骤不会丢，可以接着做。保存失败不影响运行。
    /// </summary>
    public Action<ChatMessage>? Persist { get; init; }

    /// <summary>
    /// 断点（<see cref="RunCheckpoint"/> 的 JSON）：每执行一个工具、改一次计划、请员工确认一次就给一份，宿主存起来。
    /// 程序被关后「继续」时据此说清做到哪一步、最后那个操作有没有执行完。保存失败不影响运行。
    /// </summary>
    public Action<string>? Checkpoint { get; init; }

    /// <summary>
    /// 外部的提醒（看门狗，docs/c3-watchdog.md）：每一步的工具都执行完后取一次，有就附在这一步最后一个工具结果后面，
    /// 和 <see cref="LoopGuard"/> 的提醒同一个位置；不新增消息、不打断工具调用。宿主按会话提供，取走即清空。
    /// </summary>
    public Func<string?>? Advisory { get; init; }

    /// <summary>
    /// 写操作全局排队（docs/c2-router.md 3.3）：宿主在「几件事同时做」时给一把共用的锁，不是只读的工具执行前先拿锁。
    /// 为空（默认）时不排队，和以前一样。
    /// </summary>
    public WriteGate? WriteGate { get; init; }

    public AgentLoop(IChatGateway gateway, ToolRegistry tools, IConfirmationHandler confirm, IAuditSink? audit = null, AgentOptions? options = null, ApprovalStore? approvals = null)
    {
        _gateway = gateway;
        _tools = tools;
        // 外部服务工具多时按需加载（见 ToolExposure）：加载工具和要加载的工具在同一个清单里，专家筛过的清单也一样
        if (_tools.Get(LoadToolsTool.ToolName) is null)
        {
            _tools.Add(new LoadToolsTool(_tools));
        }
        _confirm = confirm;
        _audit = audit ?? new NullAuditSink();
        _options = options ?? new AgentOptions();
        _approvals = approvals ?? new ApprovalStore();
    }

    /// <param name="history">完整上下文（含系统提示词），新消息会追加到此列表。</param>
    /// <param name="useTools">为 false 时只做普通对话（翻译模式、标题生成等）。</param>
    public async Task<AgentRunResult> RunAsync(
        List<ChatMessage> history,
        string scene,
        ToolContext ctx,
        IAgentObserver observer,
        bool useTools,
        CancellationToken ct,
        int? modelId = null,
        Context.ContextManager? context = null,
        IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?>? extraBody = null)
    {
        var newMessages = new List<ChatMessage>();
        var trace = new Trace(ctx.ConversationId);
        // 这次任务的「本任务内不再询问」：上层（主助手）带了就用上层的，派出去的专家、子代理经 ToolContext 拿到同一份
        ctx.SessionApprovals ??= _sessionApprovals;
        // 发给模型的工具：外部服务工具多时只发已加载的（每一步重新算，load_tools 之后下一步就带上）
        JsonArray? ToolsNow() => useTools
            ? new JsonArray(ToolExposure.Visible(_tools.All, ctx.LoadedTools, history).Select(t => (JsonNode)ToolRegistry.Definition(t)).ToArray())
            : null;
        var tools = ToolsNow();
        var failures = 0;
        var failureHinted = false;
        string? modelName = null;
        TokenUsage? usage = null;
        Context.CompactionInfo? compaction = null;
        var guard = new LoopGuard();
        var markupRetried = false;      // 正文里的调用标记认不出来时，只提醒重答一次
        var steps = 0;
        var toolCalls = 0;
        var actions = 0;               // 除了更新计划以外的操作次数
        var actionsSincePlan = 0;      // 上次 update_plan 之后的操作次数
        var staleNudged = false;       // 这段没更新计划的期间已经提醒过
        var planNudged = false;
        var replanNudged = false;
        var replanHintedThisStreak = false;
        var outputProblems = 0;
        var outputProblemsAtEnd = 0;
        var budget = new RunBudget { MaxTokens = _options.MaxRunTokens, AutoContinues = _options.AutoContinues };
        ctx.Budget = budget; // 派遣专家时据此预留额度，专家用掉的再记回来
        ctx.ToolNames = () => _tools.All.Select(t => t.Name).ToList();
        var endRequested = false; // 专家交卷：本次运行到此为止
        var guardNudges = 0;
        // 工具定义每次请求都要整份发过去（几十个工具能占好几万 token），压缩上下文时要算上
        var toolTokens = tools is null ? 0 : Context.TokenEstimator.Estimate(tools.ToJsonString());
        if (context is not null)
        {
            context.ToolTokens = toolTokens;
        }

        var checkpoint = new RunCheckpoint { RunId = ctx.RunId };
        // 提示词注入：这一轮读到过可疑的外部内容后，除了只读操作每一步都要员工确认（见 PromptInjectionGuard）
        PromptInjectionGuard.Finding? taint = null;
        // 合并卡上的回答：调用 ID → （当时的判定，员工的选择）。每一步开始前重新填
        var preAnswers = new Dictionary<string, (PolicyDecision Decision, ConfirmChoice Choice)>(StringComparer.Ordinal);
        // AI 审核员（自动审核，见 Security/ActionReview）：这一轮的次数 / 被拒计数，和给它看的前几步
        var reviewBudget = new ReviewBudget();
        var recentSteps = new List<string>();
        void SaveCheckpoint()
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
        void PlanChanged(IReadOnlyList<PlanItem> plan)
        {
            observer.OnPlanUpdated(plan);
            checkpoint.PlanUpdated(plan);
            SaveCheckpoint();
        }
        ctx.PlanChanged += PlanChanged;
        try
        {
            for (var step = 0; step < _options.MaxSteps; step++)
            {
                if (Pause is not null)
                {
                    await Pause(ct);
                }
                if (ct.IsCancellationRequested)
                {
                    return Result(AgentStopReason.Cancelled);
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
                        if (context is not null)
                        {
                            context.ToolTokens = toolTokens;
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
                    return Result(AgentStopReason.Budget);
                }
                if (budgetVerdict == BudgetVerdict.Nudge && newMessages.LastOrDefault(m => m.Role == ChatRole.Tool) is { } nudgeTarget)
                {
                    nudgeTarget.Content += budgetNote;
                    guardNudges++;
                    using var g = trace.Begin("guard", "预算提醒", budgetNote.Trim().Split('\n')[0]);
                    g.Status = "warning";
                }

                ChatTurn turn;
                Context.PromptBreakdown? breakdown = null;
                using var modelStep = trace.Begin("model", modelName ?? "", $"第 {step + 1} 轮");
                try
                {
                    if (context is not null)
                    {
                        // 短期记忆管理：上下文过长时裁剪旧工具输出或压缩为摘要
                        using var compactStep = trace.Begin("compact", "context");
                        var info = await context.PrepareAsync(history, ct);
                        if (info is not null)
                        {
                            compaction = info;
                            compactStep.Summary = $"压缩 {info.MessagesCompacted} 条，{info.TokensBefore} → {info.TokensAfter} tokens";
                            observer.OnContextCompacted(info);
                        }
                        else
                        {
                            compactStep.Status = "skipped";
                        }
                    }
                    breakdown = Context.PromptBreakdown.Of(history, toolTokens);
                    turn = await _gateway.CompleteAsync(
                        new ChatRequest
                        {
                            Scene = scene,
                            Messages = history,
                            Tools = tools,
                            Stream = true,
                            ModelId = modelId,
                            ConversationId = ctx.ConversationId,
                            ExtraBody = extraBody,
                            InlineToolImages = _options.InlineToolImages,
                        },
                        observer,
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    modelStep.Status = "stopped";
                    return Result(AgentStopReason.Cancelled);
                }
                catch (GatewayException ex) when (ContentFilter.IsBlocked(ex) && ContentFilter.Redact(history))
                {
                    modelStep.Status = "blocked";
                    modelStep.Summary = "内容审核拦截，省略后重试";
                    // 内容审核拦截：多半是刚读进来的文件里有触发词。
                    // 把最近那段大的工具输出换成占位符再试一次，让任务能走下去，而不是整轮报废。
                    observer.OnNotice(ContentFilter.RetryNotice);
                    continue;
                }
                catch (GatewayException ex)
                {
                    modelStep.Status = "error";
                    modelStep.Summary = ex.Message;
                    // 模型服务出错：把原因作为一条回答留在对话里，已经做完的步骤照常保存
                    var failure = ChatMessage.Assistant(ContentFilter.Explain(ex));
                    Append(failure);
                    observer.OnAssistantMessage(failure);
                    return Result(AgentStopReason.Failed);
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

                context?.Observe(turn);
                if (turn.Usage is { } u)
                {
                    usage = usage is null ? u : usage + u;
                }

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

                if (turn.ToolCalls.Count == 0)
                {
                    // 模型准备收尾时用户又补充了要求：不结束，接着按新要求做
                    if (TakeInterjections() > 0)
                    {
                        continue;
                    }
                    return Result(AgentStopReason.Completed);
                }

                var verdict = LoopVerdict.Ok;
                // 这一轮有没有新进展：做了之前没做过的事并且成功、完成了计划里的一步、或者产出了文件
                var progress = false;
                var completedBefore = ctx.Plan.Count(p => p.Status == "completed");
                var producedBefore = _produced.Count;
                // 每个调用做完后的记账：失败计数、空转检测、有没有新进展
                void AfterCall(ToolCall call, bool ok)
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
                    return Result(AgentStopReason.Completed);
                }
                if (ctx.Plan.Count(p => p.Status == "completed") > completedBefore || _produced.Count > producedBefore)
                {
                    progress = true;
                }
                budget.ObserveRound(progress);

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

                if (ct.IsCancellationRequested)
                {
                    return Result(AgentStopReason.Cancelled);
                }
                if (failures >= _options.MaxConsecutiveFailures)
                {
                    // 以前直接停：员工只看到「连续多次失败，已暂停」和一排红色的失败，不知道卡在哪、该做什么
                    await WrapUpAsync($"""


                        【系统提醒】已经连续 {failures} 次操作失败，任务暂停。不要再调用工具。
                        请用一两段话告诉用户：想做什么、报错原文里最关键的一句、你判断的原因，
                        以及需要用户提供什么信息或做什么（比如确认连接信息、安装工具、换一种方式）。不要编造没拿到的结果。
                        """);
                    return Result(AgentStopReason.TooManyFailures);
                }
                if (verdict == LoopVerdict.Stop)
                {
                    // 提醒过了还在原地打转：停下，让模型说明卡在哪，不再继续烧 token
                    await WrapUpAsync($"""


                        【系统提醒】你已经多次重复调用 {guard.LastTool} 仍没有进展，任务已暂停。不要再调用工具。
                        请用一两段话告诉用户：卡在哪一步、已经试过什么、需要用户提供什么信息或做什么操作。
                        """);
                    return Result(AgentStopReason.Stuck);
                }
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
            foreach (var m in list)
            {
                Append(m);
                observer.OnInterjection(m);
            }
            var first = list[0].Content.Replace('\n', ' ');
            using var g = trace.Begin("interject", "用户插话", first.Length > 40 ? first[..40] + "…" : first);
            return list.Count;
        }

        ChatMessage? ToolMessageOf(ToolCall call) =>
            newMessages.LastOrDefault(m => m.Role == ChatRole.Tool && m.ToolCallId == call.Id);

        // 暂停前的收尾回答：不带工具，模型只能用文字说明情况。出错就算了，暂停照常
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
                if (turn.Content.Trim().Length == 0)
                {
                    return;
                }
                // 不带工具也可能吐出工具调用（个别模型），丢掉，只留文字
                var answer = ChatMessage.Assistant(turn.Content, null, turn.Reasoning.Length > 0 ? turn.Reasoning : null);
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
            if (!markupRetried)
            {
                // 提醒一次再要一次回答。不往界面流式输出（前面那段已经流出去了），新回答出来后整条替换
                markupRetried = true;
                observer.OnNotice(LeakRetryNotice);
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
                    // 两次请求的用量都算上（外面按返回的这一轮累计）
                    var both = Sum(leaked.Usage, retry.Usage);
                    if (retry.ToolCalls.Count > 0 || !ToolMarkup.Contains(retry.Content))
                    {
                        step.Summary += "；提醒后重新回答";
                        return WithContent(retry, retry.Content, retry.ToolCalls, both);
                    }
                    clean = ToolMarkup.Extract(retry.Content).Text;
                    leaked = WithContent(leaked, leaked.Content, leaked.ToolCalls, both);
                }
                catch (GatewayException ex)
                {
                    step.Summary += $"；重试失败：{ex.Message}";
                }
            }
            return WithContent(leaked, clean.Length > 0 ? clean : tools is null ? ChatModeFallback : AgentModeFallback, Array.Empty<ToolCall>());
        }

        ToolCall? MapLeakedCall(LeakedToolCall c) => MapLeaked(c, _tools);

        void AppendTool(ToolCall call, string content, List<Attachment>? attachments = null)
        {
            var m = ChatMessage.ToolResult(call, content);
            if (attachments is { Count: > 0 })
            {
                m.Attachments.AddRange(attachments);
            }
            Append(m);
            observer.OnToolMessage(m);
        }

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
            AppendTool(call, text, images);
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
    /// <summary>一个已经判定、确认过的工具调用，等着执行；Ready 为 false 时结果已经写好了。</summary>
    private sealed class PreparedCall
    {
        public PreparedCall(ToolCall call, ITool tool, JsonElement args, string decisionText, AuditEntry audit, Trace.StepTimer step)
        {
            Call = call;
            Tool = tool;
            Args = args;
            DecisionText = decisionText;
            Audit = audit;
            Step = step;
            Ready = true;
        }

        private PreparedCall(ToolCall call, bool ok)
        {
            Call = call;
            Ok = ok;
        }

        public static PreparedCall Done(ToolCall call, bool ok) => new(call, ok);

        public ToolCall Call { get; }
        public ITool? Tool { get; }
        public JsonElement Args { get; }
        public string DecisionText { get; } = "";
        public AuditEntry? Audit { get; }
        public Trace.StepTimer? Step { get; }
        public bool Ready { get; }
        /// <summary>这一步的副作用分级：不是只读的，在 <see cref="AgentLoop.WriteGate"/> 打开时要排队。</summary>
        public CommandEffect Effect { get; init; } = CommandEffect.Read;
        public bool Ok { get; }
    }

    /// <summary>
    /// 模型调了一个不存在的工具。连接器工具（mcp__x__y）说清楚是哪种情况：连接器没连上，还是连上了但没有这个工具——
    /// 并列出那个连接器真实的工具名，免得它接着猜。
    /// </summary>
    internal static string MissingToolText(string name, ToolRegistry tools)
    {
        if (!Mcp.McpNames.IsMcp(name))
        {
            return $"错误：不存在名为 {name} 的工具";
        }
        var rest = name[Mcp.McpNames.Prefix.Length..];
        var cut = rest.IndexOf("__", StringComparison.Ordinal);
        var server = cut > 0 ? rest[..cut] : rest;
        var prefix = Mcp.McpNames.Prefix + server + "__";
        var real = tools.All.Select(t => t.Name).Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(n => n).ToList();
        return real.Count == 0
            ? $"错误：没有 {name} 这个工具——连接器「{server}」现在没有连上（或者不存在）。不要再猜它的工具名；告诉员工这一步需要先在「连接器」里连接「{server}」，没有的话请 IT 上架。"
            : $"错误：连接器「{server}」没有 {name} 这个工具。它真实的工具有：{string.Join("、", real.Take(40))}{(real.Count > 40 ? " 等" : "")}。只能用这些名字。";
    }
}
