using System.Text.Json.Serialization;
using Flyknit.Core.Experts.Delegation;

namespace Flyknit.Core.Agent.SubAgents;

/// <summary>
/// 子代理跑完报给服务端的数字（审计 A-03，服务端 /api/v1/client/subagents）：后台能看到谁开了子代理、结果怎样、花了多少。
/// 故意没有任务说明、子代理的回答和标题——对话正文不出员工电脑。服务端只在这台电脑的「子代理」开关开着时收。
/// </summary>
public sealed record SubAgentReport(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("conversation_id")] string ConversationId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("context")] string Context,
    [property: JsonPropertyName("read_only")] bool ReadOnly,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("error_code")] string ErrorCode,
    [property: JsonPropertyName("tool_calls")] int ToolCalls,
    [property: JsonPropertyName("tool_failures")] int ToolFailures,
    [property: JsonPropertyName("prompt_tokens")] long PromptTokens,
    [property: JsonPropertyName("completion_tokens")] long CompletionTokens,
    [property: JsonPropertyName("token_cap")] long TokenCap,
    [property: JsonPropertyName("duration_ms")] long DurationMs)
{
    /// <summary>从子任务存档里挑出能报的数字（纯函数，便于测试）。</summary>
    public static SubAgentReport From(SubtaskRecord record, bool readOnly) => new(
        record.Id, record.ConversationId, record.RunId, record.Context, readOnly, record.Status,
        record.ErrorCode.Length > 48 ? record.ErrorCode[..48] : record.ErrorCode,
        record.ToolCalls.Sum(t => t.Count), record.ToolCalls.Sum(t => t.Failed),
        record.PromptTokens, record.CompletionTokens, record.TokenCap, Math.Max(0, record.DurationMs));
}

/// <summary>子代理登记的服务端接口（由 <see cref="Gateway.FlyknitServerClient"/> 实现）。</summary>
public interface ISubAgentRegistry
{
    Task ReportSubAgentAsync(SubAgentReport report, CancellationToken ct);
}
