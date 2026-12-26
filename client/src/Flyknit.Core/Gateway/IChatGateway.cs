using System.Text.Json.Nodes;
using Flyknit.Core.Chat;

namespace Flyknit.Core.Gateway;

/// <summary>场景名，服务端据此路由到具体模型。</summary>
public static class Scenes
{
    public const string Chat = "chat";
    public const string Agent = "agent";

    /// <summary>开了「开发者工具」的办事任务。后台没单独配置时服务端回退到 agent。</summary>
    public const string Code = "code";
    public const string Translate = "translate";
    public const string Title = "title";
    public const string Vision = "vision";

    /// <summary>AI 审核员（自动审核，安全中心 auto_review）。后台没单独配置时服务端回退到 agent。</summary>
    public const string Guard = "guard";
}

public sealed class ChatRequest
{
    public string Scene { get; init; } = Scenes.Chat;
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public JsonArray? Tools { get; init; }
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public bool Stream { get; init; } = true;

    /// <summary>用户在输入框选择的模型（服务端模型 ID），为空时按场景路由。</summary>
    public int? ModelId { get; init; }

    /// <summary>会话 id。服务端据此把一轮一轮归到一次对话下，否则归档是散的。</summary>
    public string? ConversationId { get; init; }

    /// <summary>透传给模型的额外参数，例如 enable_thinking。</summary>
    public IReadOnlyDictionary<string, JsonNode?>? ExtraBody { get; init; }

    /// <summary>专家执行子任务时的子任务 ID：服务端据此检查子任务还能不能继续、累计用量、卡预算。</summary>
    public string? SubtaskId { get; init; }

    /// <summary>
    /// 把工具返回的图片（截图等）发给模型。只有这个场景的模型支持识图时才开：
    /// 否则网关看到图片会把整个请求改走识图场景，那个模型未必会调工具。
    /// </summary>
    public bool InlineToolImages { get; init; }

    /// <summary>
    /// 这次调用是干什么的（<see cref="Purposes"/>）：服务端按用途分开记用量，后台看得出 token 花在正常对话上，
    /// 还是花在压缩、复盘、标题这些后台调用上。为空 = 正常的对话 / 办事。只用于统计，不影响选模型和配额。
    /// </summary>
    public string? Purpose { get; init; }
}

/// <summary>模型调用的用途。和服务端 usage_store.PURPOSES 保持一致。</summary>
public static class Purposes
{
    /// <summary>正常的对话 / 办事 / 翻译（不带用途时服务端也记成这个）。</summary>
    public const string Turn = "turn";
    /// <summary>上下文快满时把较早的对话压缩成摘要。</summary>
    public const string Compact = "compact";
    /// <summary>后台提前准备的会话摘要（默认已关）。</summary>
    public const string SessionMemory = "session_memory";
    /// <summary>办事任务结束后的复盘（提炼记忆、经验、技能）。</summary>
    public const string Reflect = "reflect";
    /// <summary>整理记忆：合并重复、聚类、找矛盾。</summary>
    public const string Memory = "memory";
    /// <summary>生成对话标题。</summary>
    public const string Title = "title";
    /// <summary>优化员工输入的提示词。</summary>
    public const string Enhance = "enhance";
    /// <summary>任务进行中的「顺便问一句」。</summary>
    public const string SideChat = "sidechat";
    /// <summary>看门狗：任务一直在动却没进展时，请便宜模型判断是不是卡住 / 跑偏了。</summary>
    public const string Watchdog = "watchdog";
    /// <summary>调度（Router）：钉钉追问归档、问进度、事件合并、一句话拆成几件事的建议。</summary>
    public const string Router = "router";
    /// <summary>AI 审核员：替员工判断一步操作能不能直接执行（自动审核）。</summary>
    public const string Guard = "guard";
}

public sealed class WebSource
{
    public string Title { get; init; } = "";
    public string Url { get; init; } = "";
    public string Snippet { get; init; } = "";
}

public sealed class ChatTurn
{
    public string Content { get; init; } = "";
    public string Reasoning { get; init; } = "";
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = Array.Empty<ToolCall>();
    public string? FinishReason { get; init; }
    public string? ModelName { get; init; }

    /// <summary>本次调用的 token 用量（模型未返回时为 null）。</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>实际使用模型的上下文长度（服务端通过响应头告知，未知时为 0）。</summary>
    public int ContextLength { get; init; }

    /// <summary>联网搜索命中（服务端响应头 X-Flyknit-Sources）。</summary>
    public IReadOnlyList<WebSource> Sources { get; init; } = Array.Empty<WebSource>();

    /// <summary>
    /// 服务端数据脱敏这次把哪些内容换成了占位符、各几处（响应头 X-Flyknit-Masked-Counts，只有数量没有原值）。
    /// 键：id_card / bank_card / phone / email / secret。没换时为空。
    /// </summary>
    public IReadOnlyDictionary<string, int> Masked { get; init; } = EmptyMasked;

    internal static readonly IReadOnlyDictionary<string, int> EmptyMasked = new Dictionary<string, int>();
}

/// <param name="CachedTokens">输入里命中上游提示词缓存的部分（包含在 PromptTokens 里）。上游不报时为 0。</param>
public sealed record TokenUsage(int PromptTokens, int CompletionTokens, int CachedTokens = 0)
{
    /// <summary>
    /// 缓存命中的输入按这个比例计入任务预算。每调一次模型都要把整段上下文重发一遍，其中前面没变的部分
    /// 上游（百炼、DeepSeek 等）按缓存价收费，只有原价的一成左右；按全价算预算，长任务和专家几步就「用完」了，
    /// 和实际花费对不上。每日额度（服务端）照旧按原始用量算。
    /// </summary>
    public const double CachedWeight = 0.1;

    public int Total => PromptTokens + CompletionTokens;

    /// <summary>计入任务预算的用量：缓存命中的输入打折。</summary>
    public long BudgetTokens => PromptTokens - (long)Math.Round(Math.Clamp(CachedTokens, 0, PromptTokens) * (1 - CachedWeight)) + CompletionTokens;

    public static TokenUsage operator +(TokenUsage a, TokenUsage b) =>
        new(a.PromptTokens + b.PromptTokens, a.CompletionTokens + b.CompletionTokens, a.CachedTokens + b.CachedTokens);
}

/// <summary>流式输出回调。</summary>
public interface IStreamSink
{
    void OnContent(string delta);
    void OnReasoning(string delta);

    /// <summary>联网搜索结果（流开始前由服务端一次下发）。</summary>
    void OnSources(IReadOnlyList<WebSource> sources)
    {
    }
}

public interface IChatGateway
{
    Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct);
}

/// <summary>一次向量化的结果：用的哪个模型、每段文字的向量（顺序和输入一致）。</summary>
public sealed record EmbeddingResult(string Model, IReadOnlyList<float[]> Vectors);

/// <summary>
/// 文字转向量（服务端的 embedding 场景）。语义检索用；服务端没配向量模型时返回 503，调用方按“不可用”处理，退回字面匹配。
/// </summary>
public interface IEmbeddingGateway
{
    Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

public sealed class GatewayException : Exception
{
    public int? StatusCode { get; }

    /// <summary>网络层面的失败（连不上、超时、连接中断），不是服务端明确返回的错误。</summary>
    public bool IsNetworkError { get; init; }

    /// <summary>
    /// 回答已经开始返回、读到一半断了（连接中断、读超时、流被截断）。网关这一层不重试（界面上已经显示了半段），
    /// 由办事循环决定要不要重新要一次（审计 G-03）。
    /// </summary>
    public bool MidStream { get; init; }

    public GatewayException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
