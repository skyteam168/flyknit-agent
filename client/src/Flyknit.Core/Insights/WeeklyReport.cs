using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Insights;

/// <summary>一类产出文件的数量和估算省下的分钟数。</summary>
public sealed record OutputCount(string Kind, int Count, int Minutes);

/// <summary>一个技能用了几次。</summary>
public sealed record NamedCount(string Name, int Count);

/// <summary>
/// 一周（周一到周日，本机时间）里 AI 帮员工做了什么：办事任务、产出的文件、翻译、问答、用到的技能，
/// 以及按经验值估算省下的时间。全部从本机会话库里算，不上传。
/// </summary>
public sealed record WeeklyReport(
    string WeekStart,
    string WeekEnd,
    int Tasks,
    int Completed,
    int Chats,
    int Translations,
    IReadOnlyList<OutputCount> Outputs,
    IReadOnlyList<NamedCount> Skills,
    IReadOnlyList<int> Days,
    int EstimatedMinutes,
    Assets.NewAssets? Saved = null)
{
    public int Files => Outputs.Sum(o => o.Count);

    public bool Empty => Tasks == 0 && Chats == 0 && Translations == 0;
}

/// <summary>
/// 算周报。省下的时间只是估算（每类事按一个经验值），界面上一律写「约」「估算」，不当精确数字用；
/// 经验值集中在 <see cref="Minutes"/> 里，以后要调只改这一处。
/// </summary>
public static class WeeklyReports
{
    /// <summary>每类产出 / 事情估算省下的分钟数（手工做一份大概要多久，取偏保守的值）。</summary>
    public static class Minutes
    {
        public const int Document = 30;
        public const int Sheet = 20;
        public const int Slides = 45;
        public const int Pdf = 20;
        public const int Image = 15;
        public const int OtherFile = 10;
        /// <summary>做完了但没出文件的办事任务（整理文件、查资料、改设置…）</summary>
        public const int TaskWithoutFile = 10;
        public const int Translation = 3;
        public const int Chat = 2;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>某天所在那一周的周一（本机时间）。</summary>
    public static DateTime WeekStartOf(DateTime day)
    {
        var d = day.Date;
        var offset = ((int)d.DayOfWeek + 6) % 7; // 周一 = 0
        return d.AddDays(-offset);
    }

    public static string KindOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".docx" or ".doc" or ".md" or ".txt" or ".rtf" or ".odt" => "document",
        ".xlsx" or ".xls" or ".xlsm" or ".csv" or ".ods" => "sheet",
        ".pptx" or ".ppt" or ".odp" => "slides",
        ".pdf" => "pdf",
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".svg" or ".bmp" => "image",
        _ => "other",
    };

    public static int MinutesOf(string kind) => kind switch
    {
        "document" => Minutes.Document,
        "sheet" => Minutes.Sheet,
        "slides" => Minutes.Slides,
        "pdf" => Minutes.Pdf,
        "image" => Minutes.Image,
        _ => Minutes.OtherFile,
    };

    private static readonly string[] KindOrder = { "document", "sheet", "slides", "pdf", "image", "other" };

    /// <param name="weekStart">那一周的周一（本机日期）。</param>
    public static WeeklyReport Build(SqliteConnection c, DateTime weekStart)
    {
        var from = weekStart.Date;
        var to = from.AddDays(7);
        // 库里的时间是带时区的 ISO 字符串；先按字符串粗筛（前后各放一天），再逐条解析成本机时间精确判断
        var lo = new DateTimeOffset(from.AddDays(-1)).ToString("yyyy-MM-dd");
        var hi = new DateTimeOffset(to.AddDays(1)).ToString("yyyy-MM-dd");
        bool InWeek(string iso, out DateTime local)
        {
            local = default;
            if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                return false;
            }
            local = at.LocalDateTime;
            return local >= from && local < to;
        }

        // 办事任务：每轮一条 run_stats（对话被删到回收站的也算——事情确实做过）
        var days = new int[7];
        int tasks = 0, completed = 0;
        var completedMessages = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT message_id, stop_reason, created_at FROM run_stats WHERE created_at >= $lo AND created_at < $hi";
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!InWeek(r.GetString(2), out var at))
                {
                    continue;
                }
                tasks++;
                days[(at.Date - from).Days]++;
                if (r.GetString(1) == "Completed")
                {
                    completed++;
                    completedMessages.Add(r.GetString(0));
                }
            }
        }

        // 问答、翻译：员工在对话 / 翻译模式里发了几句
        int chats = 0, translations = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT conv.mode, m.created_at FROM messages m JOIN conversations conv ON conv.id = m.conversation_id
                WHERE m.role = 'user' AND conv.mode IN ('chat', 'translate') AND m.created_at >= $lo AND m.created_at < $hi
                """;
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!InWeek(r.GetString(1), out _))
                {
                    continue;
                }
                if (r.GetString(0) == "chat")
                {
                    chats++;
                }
                else
                {
                    translations++;
                }
            }
        }

        // 产出文件：回答上记着的文件，同一个文件改了好几次只算一份
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var messagesWithFiles = new HashSet<string>(StringComparer.Ordinal);
        var skills = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, outputs, tool_calls, created_at FROM messages
                WHERE role = 'assistant' AND (outputs IS NOT NULL OR tool_calls LIKE '%load_skill%')
                  AND created_at >= $lo AND created_at < $hi
                """;
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!InWeek(r.GetString(3), out _))
                {
                    continue;
                }
                if (!r.IsDBNull(1))
                {
                    foreach (var p in ReadPaths(r.GetString(1)))
                    {
                        files.Add(p);
                        messagesWithFiles.Add(r.GetString(0));
                    }
                }
                if (!r.IsDBNull(2))
                {
                    foreach (var s in LoadedSkills(r.GetString(2)))
                    {
                        skills[s] = skills.GetValueOrDefault(s) + 1;
                    }
                }
            }
        }

        var outputs = files.GroupBy(KindOf)
            .Select(g => new OutputCount(g.Key, g.Count(), g.Count() * MinutesOf(g.Key)))
            .OrderBy(o => Array.IndexOf(KindOrder, o.Kind))
            .ToList();
        // 一轮办事的回答消息不一定就是记产出的那条（多步任务产出记在最后一条回答上），所以按「这一周做完的任务数 - 出了文件的回答数」近似
        var tasksWithoutFile = Math.Max(0, completed - messagesWithFiles.Count);
        var minutes = outputs.Sum(o => o.Minutes)
                      + tasksWithoutFile * Minutes.TaskWithoutFile
                      + translations * Minutes.Translation
                      + chats * Minutes.Chat;

        return new WeeklyReport(
            from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            from.AddDays(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            tasks, completed, chats, translations, outputs,
            skills.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(5).Select(kv => new NamedCount(kv.Key, kv.Value)).ToList(),
            days, minutes,
            // 这一周新攒下的快捷指令、模板、技能、偏好（「我的」页面，docs/personal-assets.md）
            Assets.AssetsLog.Between(c, from, to));
    }

    internal static IEnumerable<string> ReadPaths(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, Json)?.Where(p => !string.IsNullOrWhiteSpace(p)) ?? Enumerable.Empty<string>();
        }
        catch (JsonException)
        {
            return Enumerable.Empty<string>();
        }
    }

    /// <summary>一条回答的 tool_calls（JSON）里用 load_skill 加载过的技能名。</summary>
    internal static List<string> LoadedSkills(string toolCallsJson)
    {
        var names = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(toolCallsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return names;
            }
            foreach (var call in doc.RootElement.EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.Object
                    || !TryProp(call, "name", out var n) || n.GetString() != "load_skill"
                    || !TryProp(call, "argumentsJson", out var a) || a.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                using var args = JsonDocument.Parse(a.GetString()!);
                if (args.RootElement.ValueKind == JsonValueKind.Object
                    && args.RootElement.TryGetProperty("name", out var skill) && skill.ValueKind == JsonValueKind.String
                    && skill.GetString()!.Trim() is { Length: > 0 and <= 80 } s)
                {
                    names.Add(s);
                }
            }
        }
        catch (JsonException)
        {
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool TryProp(JsonElement e, string name, out JsonElement value)
    {
        foreach (var p in e.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return value.ValueKind == JsonValueKind.String || name != "name";
            }
        }
        value = default;
        return false;
    }
}
