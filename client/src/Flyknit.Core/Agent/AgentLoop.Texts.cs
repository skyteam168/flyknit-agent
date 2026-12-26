using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Agent;

/// <summary>
/// AgentLoop 里不依赖一次运行状态的部分：模型把工具调用写进正文时的识别和改写、各种【系统提醒】的文字、
/// 找不到工具时的说明。从 AgentLoop.cs 拆出来，行为不变；运行循环本身在 AgentLoop.cs。
/// </summary>
public sealed partial class AgentLoop
{
    // ---------- 模型把工具调用写进正文 ----------

    public const string LeakRetryNotice = "模型返回的格式不对，正在重新生成回答…";

    /// <summary>模型把工具调用写坏在正文里时，每步最多提醒重答几次、整轮最多几次（审计 G-04）。</summary>
    internal const int MaxMarkupRetriesPerStep = 2;
    internal const int MaxMarkupRetries = 6;

    /// <summary>回答读到一半断了、自动重新要一次时给员工的提示（审计 G-03）。</summary>
    public const string StreamRetryNotice = "和模型服务的连接中途断了，正在重新生成这一步的回答…";

    /// <summary>一轮任务里回答中途断了最多自动重来几次（每步最多一次）。</summary>
    internal const int MaxStreamRetries = 3;

    /// <summary>读到疑似提示词注入的内容时给员工的提示。</summary>
    public const string InjectionNotice = "读到的内容里有像是在给 AI 下指令的文字（可能是提示词注入），这一轮接下来除了查看，每一步都会先请你确认。";

    internal const string TaintReason = "这一轮读到的内容里有疑似提示词注入，为安全起见这一步需要你确认";

    /// <summary>员工要求里点名的文件（带常见扩展名的文件名），交付前核对用来认出「最终结果」是哪个文件。</summary>
    internal static HashSet<string> DeliverableNames(string? request)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(request))
        {
            return names;
        }
        foreach (System.Text.RegularExpressions.Match m in DeliverableName.Matches(request))
        {
            names.Add(m.Value);
        }
        return names;
    }

    private static readonly System.Text.RegularExpressions.Regex DeliverableName = new(
        @"[\w\-\u4e00-\u9fff]+\.(?:csv|xlsx|xls|docx|doc|pptx|md|txt|json|pdf|html|htm)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// 交付前核对的提醒。要它真的回原文件看（而不是凭记忆说「核对过」），并且点明长任务最常见的错：
    /// 一次读几份文件后凭印象记，记进了原文里没有的条目。
    /// </summary>
    internal static string DeliveryCheckText(bool planOpen) =>
        "\n\n【系统提醒】交付前核对（只提醒这一次）：如果这已经是最终结果、准备交差了——这个任务步骤多，结果很可能有错——最常见的是一次读了几份文件后凭印象记，" +
        "笔记或结果里多了原文里没有的条目，或者数字记串了。交差前先：\n" +
        "1. 从结果里挑几条（优先挑数字大的、你没把握的），用工具回到原文件找到对应的那一处，逐字对照；\n" +
        "2. 发现错了就改正结果文件，并顺着同样的错再查一查别的地方；\n" +
        (planOpen ? "3. 计划里还有没完成的步骤，做完或说明为什么不做；\n" : "") +
        "核对完再给最终回答，回答里逐条列出你核对的条目：哪个原文件、原文那一行怎么写的、结果里是多少、改了什么。" +
        "没有调工具回原文件看过的，不要写「已核对」。";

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
