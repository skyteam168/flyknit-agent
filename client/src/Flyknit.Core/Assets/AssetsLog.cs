using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Assets;

/// <summary>这一周新攒下的东西（个人周报里的一行「本周新存了…」）。</summary>
public sealed record NewAssets(int Commands, int Templates, int Skills, int Memories)
{
    public int Total => Commands + Templates + Skills + Memories;
}

/// <summary>
/// 记「什么时候新加了一条快捷指令 / AI 学会了一个技能」：这两样存在文件里、没有时间，周报要数「本周新存了几条」就靠这里。
/// 只记种类、名字和时间，不记内容。
/// </summary>
public static class AssetsLog
{
    public const string Command = "command";
    public const string Skill = "skill";

    public static void Migrate(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS assets_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                kind TEXT NOT NULL,
                name TEXT NOT NULL,
                at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_assets_log_at ON assets_log(at);
            """;
        cmd.ExecuteNonQuery();
    }

    public static void Record(Func<SqliteConnection> open, string kind, IEnumerable<string> names, DateTimeOffset? at = null)
    {
        var list = names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
        {
            return;
        }
        using var c = open();
        Migrate(c);
        using var tx = c.BeginTransaction();
        foreach (var name in list)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO assets_log(kind, name, at) VALUES ($k, $n, $at)";
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$n", name.Length > 80 ? name[..80] : name);
            cmd.Parameters.AddWithValue("$at", (at ?? DateTimeOffset.Now).ToString("O"));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>员工保存快捷指令时：和保存前比，新出现的名字记一笔（改了内容、删了的不算「新存」）。</summary>
    public static IReadOnlyList<string> Added(IEnumerable<string> before, IEnumerable<string> after)
    {
        var old = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
        return after.Where(n => !old.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>[from, to) 这段本机时间里新攒下的：快捷指令、模板、AI 学会或更新的技能、AI 新记住的偏好。表不在的按 0 算。</summary>
    public static NewAssets Between(SqliteConnection c, DateTime from, DateTime to)
    {
        var lo = new DateTimeOffset(from.AddDays(-1)).ToString("yyyy-MM-dd");
        var hi = new DateTimeOffset(to.AddDays(1)).ToString("yyyy-MM-dd");
        bool In(string iso) =>
            DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            && at.LocalDateTime >= from && at.LocalDateTime < to;

        int Distinct(string kind)
        {
            if (!TableExists(c, "assets_log"))
            {
                return 0;
            }
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT name, at FROM assets_log WHERE kind = $k AND at >= $lo AND at < $hi";
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (In(r.GetString(1)))
                {
                    names.Add(r.GetString(0));
                }
            }
            return names.Count;
        }

        int Rows(string table, string column, string where)
        {
            if (!TableExists(c, table))
            {
                return 0;
            }
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {column} FROM {table} WHERE {column} >= $lo AND {column} < $hi AND {where}";
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            var n = 0;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (In(r.GetString(0)))
                {
                    n++;
                }
            }
            return n;
        }

        return new NewAssets(
            Distinct(Command),
            Rows("asset_templates", "created_at", "1 = 1"),
            Distinct(Skill),
            Rows("memory_items", "first_seen", "status = 'active'"));
    }

    internal static bool TableExists(SqliteConnection c, string table)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $t";
        cmd.Parameters.AddWithValue("$t", table);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }
}
