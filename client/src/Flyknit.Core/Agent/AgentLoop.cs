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
public sealed partial class AgentLoop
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
        // 一次运行的状态（计数、提醒有没有发过、预算、断点……）都在 Run 里，各个步骤拆成它的方法，见 AgentLoop.Run*.cs
        var run = new Run(this, history, scene, ctx, observer, useTools, ct, modelId, context, extraBody);
        return await run.ExecuteAsync();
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
}
