using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Insights;

/// <summary>
/// 个人周报、流程提示自己的一点状态（和会话同一个库，表名带功能前缀，只加不删）：
/// 「不再提示」、哪个对话已经提示过、哪一周的周报卡片关掉了。
/// </summary>
public sealed class InsightsStore
{
    public const string HintsOff = "hints_off";
    public const string WeeklySeen = "weekly_seen";

    private readonly Func<SqliteConnection> _open;

    public InsightsStore(Func<SqliteConnection> open) => _open = open;

    public static void Migrate(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS insights_state (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public SqliteConnection Open()
    {
        var c = _open();
        Migrate(c);
        return c;
    }

    public string? Get(string key)
    {
        using var c = Open();
        return Get(c, key);
    }

    public static string? Get(SqliteConnection c, string key)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM insights_state WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void Set(string key, string value)
    {
        using var c = Open();
        Set(c, key, value);
    }

    public static void Set(SqliteConnection c, string key, string value)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO insights_state(key, value, updated_at) VALUES ($k, $v, $at)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.Now.ToString("O"));
        cmd.ExecuteNonQuery();
    }
}
