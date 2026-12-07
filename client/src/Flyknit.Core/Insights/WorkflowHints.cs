using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Insights;

/// <summary>
/// 做完一件事后的一句提示：「这类事做过 3 次了，存成快捷指令 / 每周自动做？」。
/// </summary>
/// <param name="Reason">repeat（同类事做过好几次）或 periodic（说的就是日报、周报这类定期的事）</param>
/// <param name="Times">算上这次一共做过几次（periodic 时可能是 1）</param>
/// <param name="Prompt">员工这次的原话，存成快捷指令 / 定时任务时当内容（员工保存前能看到、能改）</param>
/// <param name="Cadence">建议的周期：daily / weekly / monthly</param>
/// <param name="CanSchedule">已经有内容一样的定时任务时为 false，只提示存快捷指令</param>
public sealed record WorkflowHint(string Reason, int Times, string Title, string Prompt, string Cadence, string Skill, bool CanSchedule);

/// <summary>
/// 什么时候提示（宁可少提示，不要烦人）：
/// <list type="bullet">
/// <item>员工没点过「不再提示」，这个对话没提示过（每个对话最多一次）；</item>
/// <item>办事对话，最近一轮正常做完了，并且出了文件或用了技能（真有「成品」的事才值得变成流程）；</item>
/// <item>同一个技能最近 60 天在别的对话里用过（算上这次 ≥ 2 次），或者开头那句话很像的对话有 ≥ 2 个（算上这次 ≥ 3 次），
/// 或者话里本来就是「日报 / 周报 / 每周…」这类定期的事。</item>
/// </list>
/// 只给建议：存快捷指令、建定时任务都要员工自己点、看过再保存，这里什么都不建。
/// </summary>
public static class WorkflowHints
{
    public const int LookbackDays = 60;
    public const int MinTimesBySkill = 2;
    public const int MinTimesByText = 3;
    public const double SimilarText = 0.6;
    public const int MaxPrompt = 2000;

    private static readonly Regex Daily = new(@"日报|每天|每日|天天|daily|every\s*day|hằng\s*ngày|mỗi\s*ngày|báo\s*cáo\s*ngày", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Weekly = new(@"周报|每周|每星期|週報|weekly|every\s*week|hằng\s*tuần|mỗi\s*tuần|báo\s*cáo\s*tuần", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Monthly = new(@"月报|每月|每个月|monthly|every\s*month|hằng\s*tháng|mỗi\s*tháng|báo\s*cáo\s*tháng", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>看看这个对话刚做完的事值不值得提示；值得就记下「提示过了」再返回。</summary>
    public static WorkflowHint? Suggest(SqliteConnection c, string conversationId, DateTimeOffset now)
    {
        if (InsightsStore.Get(c, InsightsStore.HintsOff) == "1" || InsightsStore.Get(c, HintKey(conversationId)) is not null)
        {
            return null;
        }
        var hint = Evaluate(c, conversationId, now);
        if (hint is not null)
        {
            InsightsStore.Set(c, HintKey(conversationId), now.ToString("O"));
        }
        return hint;
    }

    public static string HintKey(string conversationId) => "hint:" + conversationId;

    internal static WorkflowHint? Evaluate(SqliteConnection c, string conversationId, DateTimeOffset now)
    {
        string title, mode;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT title, mode FROM conversations WHERE id = $id AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$id", conversationId);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
            {
                return null;
            }
            title = r.GetString(0);
            mode = r.GetString(1);
        }
        if (mode != "agent")
        {
            return null;
        }

        // 最近一轮：员工最后一句话，以及它后面的回答
        long userSeq;
        string prompt;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT seq, content FROM messages WHERE conversation_id = $id AND role = 'user' ORDER BY seq DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$id", conversationId);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
            {
                return null;
            }
            userSeq = r.GetInt64(0);
            prompt = r.GetString(1).Trim();
        }
        if (prompt.Length < 4 || prompt.Length > MaxPrompt)
        {
            return null;
        }

        string? lastAssistant = null;
        var outputs = 0;
        var skills = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, outputs, tool_calls FROM messages WHERE conversation_id = $id AND role = 'assistant' AND seq > $seq ORDER BY seq";
            cmd.Parameters.AddWithValue("$id", conversationId);
            cmd.Parameters.AddWithValue("$seq", userSeq);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                lastAssistant = r.GetString(0);
                if (!r.IsDBNull(1))
                {
                    outputs += WeeklyReports.ReadPaths(r.GetString(1)).Count();
                }
                if (!r.IsDBNull(2))
                {
                    skills.AddRange(WeeklyReports.LoadedSkills(r.GetString(2)));
                }
            }
        }
        if (lastAssistant is null || (outputs == 0 && skills.Count == 0) || !CompletedLast(c, conversationId))
        {
            return null;
        }
        skills = skills.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var since = now.AddDays(-LookbackDays).ToString("yyyy-MM-dd");
        var skill = "";
        var bySkill = 1;
        foreach (var s in skills)
        {
            var n = 1 + OtherConversationsWithSkill(c, conversationId, s, since);
            if (n > bySkill)
            {
                (bySkill, skill) = (n, s);
            }
        }
        var byText = 1 + SimilarConversations(c, conversationId, prompt, since);
        var cadence = Cadence(prompt);
        var periodic = cadence is not null && outputs > 0;

        string reason;
        int times;
        if (bySkill >= MinTimesBySkill || byText >= MinTimesByText)
        {
            reason = "repeat";
            times = Math.Max(bySkill >= MinTimesBySkill ? bySkill : 0, byText >= MinTimesByText ? byText : 0);
        }
        else if (periodic)
        {
            reason = "periodic";
            times = Math.Max(bySkill, byText);
        }
        else
        {
            return null;
        }

        return new WorkflowHint(reason, times, title, prompt, cadence ?? "weekly", skill, !ScheduledAlready(c, prompt));
    }

    /// <summary>话里说的是哪种定期的事；都不是返回 null。</summary>
    public static string? Cadence(string text) =>
        Daily.IsMatch(text) ? "daily" : Weekly.IsMatch(text) ? "weekly" : Monthly.IsMatch(text) ? "monthly" : null;

    private static bool CompletedLast(SqliteConnection c, string conversationId)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT stop_reason FROM run_stats WHERE conversation_id = $id ORDER BY created_at DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$id", conversationId);
        return cmd.ExecuteScalar() as string == "Completed";
    }

    private static int OtherConversationsWithSkill(SqliteConnection c, string conversationId, string skill, string since)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT m.conversation_id, m.tool_calls FROM messages m JOIN conversations conv ON conv.id = m.conversation_id
            WHERE m.role = 'assistant' AND m.tool_calls LIKE '%load_skill%' AND m.conversation_id <> $id
              AND conv.deleted_at IS NULL AND m.created_at >= $since
            """;
        cmd.Parameters.AddWithValue("$id", conversationId);
        cmd.Parameters.AddWithValue("$since", since);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (WeeklyReports.LoadedSkills(r.GetString(1)).Contains(skill, StringComparer.OrdinalIgnoreCase))
            {
                seen.Add(r.GetString(0));
            }
        }
        return seen.Count;
    }

    /// <summary>别的办事对话里，员工开头那句话和这次很像的有几个。</summary>
    private static int SimilarConversations(SqliteConnection c, string conversationId, string prompt, string since)
    {
        var mine = Bigrams(prompt);
        if (mine.Count < 3)
        {
            return 0;
        }
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT m.content FROM messages m JOIN conversations conv ON conv.id = m.conversation_id
            WHERE conv.mode = 'agent' AND conv.deleted_at IS NULL AND m.conversation_id <> $id AND m.role = 'user'
              AND m.created_at >= $since
              AND m.seq = (SELECT MIN(seq) FROM messages x WHERE x.conversation_id = m.conversation_id AND x.role = 'user')
            LIMIT 500
            """;
        cmd.Parameters.AddWithValue("$id", conversationId);
        cmd.Parameters.AddWithValue("$since", since);
        var n = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (Similarity(mine, Bigrams(r.GetString(0))) >= SimilarText)
            {
                n++;
            }
        }
        return n;
    }

    private static bool ScheduledAlready(SqliteConnection c, string prompt)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM scheduled_tasks WHERE trim(instructions) = $p";
        cmd.Parameters.AddWithValue("$p", prompt);
        try
        {
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
        catch (SqliteException)
        {
            return false; // 还没有定时任务表
        }
    }

    /// <summary>字符二元组：去掉空白标点、统一小写，数字都当成同一个字（「9 月日报」和「10 月日报」算一样）。</summary>
    internal static HashSet<string> Bigrams(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsDigit(ch))
            {
                if (sb.Length == 0 || sb[^1] != '#')
                {
                    sb.Append('#');
                }
            }
            else if (char.IsLetter(ch))
            {
                sb.Append(ch);
            }
        }
        var s = sb.ToString();
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < s.Length; i++)
        {
            set.Add(s.Substring(i, 2));
        }
        return set;
    }

    /// <summary>Dice 系数：2·|A∩B| / (|A|+|B|)。</summary>
    internal static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }
        var common = a.Count(b.Contains);
        return 2.0 * common / (a.Count + b.Count);
    }
}
