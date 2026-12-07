using System.Globalization;
using Flyknit.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Insights;

/// <summary>两个开关（服务端首页场景设置里，默认都关）：个人周报、做完后的流程提示。</summary>
public readonly record struct InsightsSwitches(bool WeeklyReport, bool WorkflowHints);

/// <summary>
/// 个人周报和「做完后提示变成常用流程」（docs/personal-insights.md）。
/// 只读本机会话库、只在本机算，不上传；IT 没开对应开关时什么都不给。
/// </summary>
public sealed class InsightsFeature : IBridgeModule
{
    private readonly InsightsStore _store;
    private readonly Func<InsightsSwitches> _switches;
    private readonly Func<DateTimeOffset> _now;

    public InsightsFeature(Func<SqliteConnection> open, Func<InsightsSwitches> switches, Func<DateTimeOffset>? now = null)
    {
        _store = new InsightsStore(open);
        _switches = switches;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "insights.weekly", "insights.weeklySeen", "insights.hint", "insights.hintsOff",
    };

    public Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        var on = _switches();
        object? result = method switch
        {
            // offset：0 = 本周，-1 = 上周……最多往前看一年
            "insights.weekly" => on.WeeklyReport ? Weekly(Math.Clamp(args.Int("offset") ?? -1, -52, 0)) : null,
            "insights.weeklySeen" => on.WeeklyReport && MarkSeen(args.Str("week")),
            "insights.hint" => on.WorkflowHints ? Hint(args.Str("conversationId")) : null,
            "insights.hintsOff" => TurnHintsOff(),
            _ => null,
        };
        return Task.FromResult(result);
    }

    public object Weekly(int offset)
    {
        var start = WeeklyReports.WeekStartOf(_now().LocalDateTime).AddDays(7 * offset);
        using var c = _store.Open();
        var report = WeeklyReports.Build(c, start);
        return new
        {
            report,
            seen = InsightsStore.Get(c, InsightsStore.WeeklySeen) == report.WeekStart,
        };
    }

    private bool MarkSeen(string week)
    {
        if (!DateTime.TryParseExact(week, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return false;
        }
        _store.Set(InsightsStore.WeeklySeen, week);
        return true;
    }

    private WorkflowHint? Hint(string conversationId)
    {
        if (conversationId.Length is 0 or > 64)
        {
            return null;
        }
        using var c = _store.Open();
        return WorkflowHints.Suggest(c, conversationId, _now());
    }

    /// <summary>员工点了「不再提示」：开关关着也记下来，以后 IT 打开了也不再提示这台电脑。</summary>
    private bool TurnHintsOff()
    {
        _store.Set(InsightsStore.HintsOff, "1");
        return true;
    }
}
