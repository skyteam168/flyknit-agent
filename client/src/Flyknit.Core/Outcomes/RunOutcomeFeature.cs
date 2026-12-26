using System.Text.Json.Serialization;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Hosting;
using Flyknit.Core.Skills;

namespace Flyknit.Core.Outcomes;

/// <summary>一轮办事任务结束时上报的数字（不含对话正文）。服务端只留它认识的技能 / 专家 / 团队。</summary>
public sealed record RunOutcomeReport(
    [property: JsonPropertyName("message_id")] string MessageId,
    [property: JsonPropertyName("expert_id")] string ExpertId,
    [property: JsonPropertyName("team_id")] string TeamId,
    [property: JsonPropertyName("skills")] IReadOnlyList<string> Skills,
    [property: JsonPropertyName("stop_reason")] string StopReason,
    [property: JsonPropertyName("steps")] int Steps,
    [property: JsonPropertyName("tool_calls")] int ToolCalls,
    [property: JsonPropertyName("tokens")] long Tokens,
    // 停在「预算」时：true = token 用完，false = 连续几轮没进展；别的停止原因不带（null）。老服务端不认这个字段，照旧只记 Budget
    [property: JsonPropertyName("budget_by_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? BudgetByTokens = null);

/// <summary>服务端 /api/v1/client/outcomes/settings。</summary>
public sealed class RunOutcomeSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("reasons")] public List<string> Reasons { get; set; } = new();
}

/// <summary>效果排行的服务端接口（由 <see cref="Gateway.FlyknitServerClient"/> 实现；总开关、只留认识的编号、打码都在服务端）。</summary>
public interface IRunOutcomeService
{
    /// <summary>老服务端没有这个接口时返回 null。</summary>
    Task<RunOutcomeSettings?> GetRunOutcomeSettingsAsync(CancellationToken ct);

    Task ReportRunOutcomeAsync(RunOutcomeReport report, CancellationToken ct);

    Task RateRunOutcomeAsync(string messageId, int rating, string reason, string comment, CancellationToken ct);
}

/// <summary>
/// 效果排行（docs/run-outcomes.md）：每轮办事结束把数字报给服务端，员工 👍 / 👎 时补上评价，
/// 后台据此给技能、专家、团队排出成功率、平均轮数、点踩原因。
///
/// - IT 打开总开关（默认关）后才上报；开关随「配置变了」刷新；
/// - 界面方法：outcomes.status（开没开、点踩原因有哪些）、outcomes.rate（点踩后选的原因和一句话）；
/// - 只报数字和编号：用了哪些技能（load_skill 和提示词里直接给全文的）、哪位专家、哪个团队、停在哪、几轮、几次工具、多少 token；
/// - 上报失败只记日志，不影响任务；没上报过的那一轮评价服务端会忽略。
/// </summary>
public sealed class RunOutcomeFeature : IBridgeModule
{
    public const int MaxComment = 200;
    private readonly IRunOutcomeService _server;
    private readonly Action<string> _warn;
    private RunOutcomeSettings _settings = new();

    public RunOutcomeFeature(IRunOutcomeService server, Action<string> warn)
    {
        _server = server;
        _warn = warn;
    }

    public bool Enabled => _settings.Enabled;

    public IReadOnlyCollection<string> Methods { get; } = new[] { "outcomes.status", "outcomes.rate" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "outcomes.status":
                return new { enabled = _settings.Enabled, reasons = _settings.Reasons };
            case "outcomes.rate":
                await RateAsync(args.Str("messageId"), args.Int("rating") ?? 0, args.Str("reason"), args.Str("comment"), ct);
                return null;
            default:
                return null;
        }
    }

    /// <summary>拉一次开关（启动、配置变了时调）。</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        try
        {
            _settings = await _server.GetRunOutcomeSettingsAsync(ct) ?? new RunOutcomeSettings();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warn($"拉取效果排行开关失败：{ex.Message}");
        }
    }

    /// <summary>这一轮用过的技能：模型 load_skill 的，加上提示词里直接给了全文的（自动匹配上的）。去重，最多 20 个。</summary>
    public static IReadOnlyList<string> SkillsUsed(IEnumerable<ChatMessage> messages, IEnumerable<string> preloaded) =>
        LearnedSkills.LoadedIn(messages).Concat(preloaded).Select(s => s.Trim()).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();

    /// <summary>组一条上报（纯函数，便于测试）。</summary>
    public static RunOutcomeReport Build(string messageId, string? expertId, string? teamId, IReadOnlyList<string> skills, AgentRunResult result) =>
        new(messageId, expertId ?? "", teamId ?? "", skills, result.StopReason.ToString(), result.Steps, result.ToolCalls,
            (result.Usage?.PromptTokens ?? 0) + (result.Usage?.CompletionTokens ?? 0),
            result.StopReason == AgentStopReason.Budget ? result.BudgetByTokens : null);

    /// <summary>一轮办事结束。开关关着时什么都不做。</summary>
    public async Task ReportAsync(RunOutcomeReport report, CancellationToken ct = default)
    {
        if (!_settings.Enabled || report.MessageId.Length == 0)
        {
            return;
        }
        try
        {
            await _server.ReportRunOutcomeAsync(report, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warn($"上报任务效果失败：{ex.Message}");
        }
    }

    /// <summary>员工的评价。👍 / 取消评价不带原因；👎 的原因只认服务端给的那几个。</summary>
    public async Task RateAsync(string messageId, int rating, string reason, string comment, CancellationToken ct = default)
    {
        if (!_settings.Enabled || string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }
        rating = Math.Sign(rating);
        reason = rating < 0 && _settings.Reasons.Contains(reason) ? reason : "";
        comment = rating < 0 ? string.Join(' ', (comment ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "";
        if (comment.Length > MaxComment)
        {
            comment = comment[..MaxComment];
        }
        try
        {
            await _server.RateRunOutcomeAsync(messageId, rating, reason, comment, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warn($"上报评价失败：{ex.Message}");
        }
    }
}
