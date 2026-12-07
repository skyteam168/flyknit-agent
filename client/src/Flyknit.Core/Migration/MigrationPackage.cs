using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flyknit.Core.Projects;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Migration;

/// <summary>
/// 换电脑的迁移包（docs/data-migration.md，参照 WorkBuddy 5.11.3 的数据迁移，但不经过服务器）：
/// 旧电脑导出一个加了密码的文件，新电脑导入。
///
/// 带：对话和消息（删掉的不带）、项目（含参考文件夹）、定时任务（导入后默认关着，免得两台电脑重复跑）、工作区列表，
/// 员工勾了才带长期记忆。不带：工作区里的文件、资料库里的附件、技能 / 专家 / 连接器（服务端下发，新电脑登录就有）、
/// 「以后自动」规则和 AI 专用文件夹（安全相关，到新电脑上自己重新定）、设备令牌。
///
/// 表按列名搬：导出时整行带上，导入时只写目标库里有的列，已有的（同一个 ID）跳过——新旧版本之间也能互相导。
/// 加密：PBKDF2-SHA256 派生密钥 + AES-GCM，必须设密码（文件里是聊天记录，拷来拷去容易丢）。
/// </summary>
public static class MigrationPackage
{
    public const int Format = 1;
    public const int MinPassword = 6;
    private const int Iterations = 210_000;
    private static readonly byte[] Magic = "FKMIG1"u8.ToArray();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>搬哪些表、怎么挑行。memory_items 只在员工勾了「带上记忆」时搬。</summary>
    private static readonly (string Table, string Where)[] Tables =
    {
        ("conversations", "deleted_at IS NULL"),
        ("messages", "conversation_id IN (SELECT id FROM conversations WHERE deleted_at IS NULL)"),
        ("scheduled_tasks", "1 = 1"),
    };

    // ---------- 导出 ----------

    public static MigrationContent Collect(Func<SqliteConnection> open, IReadOnlyList<Project> projects, IReadOnlyList<string> workspaces,
        bool includeMemory, string machine)
    {
        var content = new MigrationContent
        {
            Manifest = new MigrationManifest { Format = Format, ExportedAt = DateTimeOffset.Now, Machine = machine, Memory = includeMemory },
            Projects = projects.ToList(),
            Workspaces = workspaces.ToList(),
        };
        using var c = open();
        foreach (var (table, where) in Tables.Concat(includeMemory ? new[] { ("memory_items", "1 = 1") } : Array.Empty<(string, string)>()))
        {
            if (!TableExists(c, table))
            {
                continue;
            }
            content.Tables[table] = ReadRows(c, table, where);
        }
        return content;
    }

    public static byte[] Seal(MigrationContent content, string password)
    {
        CheckPassword(password);
        using var plain = new MemoryStream();
        using (var gz = new GZipStream(plain, CompressionLevel.Optimal, leaveOpen: true))
        {
            JsonSerializer.Serialize(gz, content, Json);
        }
        var data = plain.ToArray();
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[data.Length];
        using (var aes = new AesGcm(Key(password, salt), tag.Length))
        {
            aes.Encrypt(nonce, data, cipher, tag, Magic);
        }
        using var file = new MemoryStream();
        file.Write(Magic);
        file.Write(salt);
        file.Write(nonce);
        file.Write(tag);
        file.Write(cipher);
        return file.ToArray();
    }

    // ---------- 导入 ----------

    /// <summary>解开迁移包。不是迁移包、密码不对、文件坏了抛 <see cref="MigrationException"/>（消息给员工看）。</summary>
    public static MigrationContent Open(byte[] file, string password)
    {
        var head = Magic.Length + 16 + 12 + 16;
        if (file.Length < head || !file.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new MigrationException("这不是 FlyknitBuddy 的迁移包");
        }
        var salt = file.AsSpan(Magic.Length, 16);
        var nonce = file.AsSpan(Magic.Length + 16, 12);
        var tag = file.AsSpan(Magic.Length + 28, 16);
        var cipher = file.AsSpan(head);
        var data = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(Key(password ?? "", salt.ToArray()), 16);
            aes.Decrypt(nonce, cipher, tag, data, Magic);
        }
        catch (CryptographicException)
        {
            throw new MigrationException("密码不对，或者迁移包已经损坏");
        }
        try
        {
            using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
            var content = JsonSerializer.Deserialize<MigrationContent>(gz, Json) ?? throw new MigrationException("迁移包是空的");
            if (content.Manifest.Format > Format)
            {
                throw new MigrationException("这个迁移包是新版本导出的，请先把 FlyknitBuddy 升级到最新版再导入");
            }
            return content;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new MigrationException("迁移包已经损坏");
        }
    }

    /// <summary>
    /// 导入：已经有的（同一个 ID / 同一个文件夹）跳过，所以重复导入不会出现两份。定时任务导入后关着、等员工检查后再打开。
    /// </summary>
    public static MigrationResult Import(MigrationContent content, Func<SqliteConnection> open, ProjectStore projects, Func<string, bool> addWorkspace)
    {
        var result = new MigrationResult();
        using (var c = open())
        {
            using var tx = c.BeginTransaction();
            foreach (var (table, rows) in content.Tables)
            {
                // 只认这几张表：迁移包是员工拿来的文件，里面多出来的表一律不碰
                if (table is not ("conversations" or "messages" or "scheduled_tasks" or "memory_items") || !TableExists(c, table))
                {
                    continue;
                }
                var columns = Columns(c, table);
                foreach (var row in rows)
                {
                    var values = row.Where(kv => columns.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => Value(kv.Value));
                    if (table == "scheduled_tasks")
                    {
                        // 两台电脑都开着同一个定时任务会重复执行：导入后关着，员工检查后自己打开
                        if (columns.Contains("enabled"))
                        {
                            values["enabled"] = 0L;
                        }
                        if (columns.Contains("next_run_at"))
                        {
                            values["next_run_at"] = DBNull.Value;
                        }
                    }
                    var added = Insert(c, tx, table, values);
                    result.Count(table, added);
                }
            }
            tx.Commit();
        }
        foreach (var project in content.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.Path) || projects.FindFor(project.Path) is { } existing
                && ProjectStore.Normalize(existing.Path).Equals(ProjectStore.Normalize(project.Path), StringComparison.OrdinalIgnoreCase))
            {
                result.Skipped++;
                continue;
            }
            try
            {
                projects.Add(project with { Id = "pj_" + Guid.NewGuid().ToString("N")[..12], OpenedAt = DateTimeOffset.Now });
                result.Projects++;
            }
            catch (InvalidOperationException)
            {
                result.Skipped++;
            }
        }
        foreach (var ws in content.Workspaces.Where(w => !string.IsNullOrWhiteSpace(w)))
        {
            if (addWorkspace(ws))
            {
                result.Workspaces++;
            }
        }
        return result;
    }

    // ---------- 内部 ----------

    public static void CheckPassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPassword)
        {
            throw new MigrationException($"密码至少 {MinPassword} 位（迁移包里是聊天记录，必须加密）");
        }
    }

    private static byte[] Key(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);

    private static bool TableExists(SqliteConnection c, string table)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $t";
        cmd.Parameters.AddWithValue("$t", table);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    private static HashSet<string> Columns(SqliteConnection c, string table)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (r.Read())
        {
            set.Add(r.GetString(0));
        }
        return set;
    }

    private static List<Dictionary<string, JsonElement>> ReadRows(SqliteConnection c, string table, string where)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {table} WHERE {where}";
        using var r = cmd.ExecuteReader();
        var rows = new List<Dictionary<string, JsonElement>>();
        while (r.Read())
        {
            var row = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            for (var i = 0; i < r.FieldCount; i++)
            {
                object? v = r.IsDBNull(i) ? null : r.GetValue(i);
                // 二进制列（向量这类）不搬：新电脑上会重新算
                if (v is byte[])
                {
                    continue;
                }
                row[r.GetName(i)] = JsonSerializer.SerializeToElement(v);
            }
            rows.Add(row);
        }
        return rows;
    }

    private static object Value(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => DBNull.Value,
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        JsonValueKind.String => e.GetString() ?? "",
        _ => e.GetRawText(),
    };

    private static bool Insert(SqliteConnection c, SqliteTransaction tx, string table, Dictionary<string, object> values)
    {
        if (values.Count == 0)
        {
            return false;
        }
        var names = values.Keys.ToList();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT OR IGNORE INTO {table} ({string.Join(", ", names.Select(n => $"\"{n}\""))}) VALUES ({string.Join(", ", names.Select((_, i) => "$p" + i))})";
        for (var i = 0; i < names.Count; i++)
        {
            cmd.Parameters.AddWithValue("$p" + i, values[names[i]]);
        }
        try
        {
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (SqliteException)
        {
            return false; // 这一行和新电脑上的数据对不上（缺必填列之类）：跳过，不影响别的
        }
    }
}

public sealed class MigrationException(string message) : Exception(message);

public sealed class MigrationManifest
{
    public int Format { get; set; }
    public DateTimeOffset ExportedAt { get; set; }
    /// <summary>导出的电脑名（导入记录里给员工看是从哪台导过来的）。</summary>
    public string Machine { get; set; } = "";
    public bool Memory { get; set; }
}

public sealed class MigrationContent
{
    public MigrationManifest Manifest { get; set; } = new();
    public Dictionary<string, List<Dictionary<string, JsonElement>>> Tables { get; set; } = new();
    public List<Project> Projects { get; set; } = new();
    public List<string> Workspaces { get; set; } = new();
    /// <summary>
    /// 我的快捷指令、我的模板、AI 学会的技能（docs/personal-assets.md）。老版本导出的包里没有（null）；
    /// 老版本导入新包时不认识这个字段，直接忽略，所以格式号不用变。
    /// </summary>
    public Assets.AssetsBundle? Assets { get; set; }

    [JsonIgnore] public int Conversations => Tables.TryGetValue("conversations", out var t) ? t.Count : 0;
    [JsonIgnore] public int Messages => Tables.TryGetValue("messages", out var t) ? t.Count : 0;
    [JsonIgnore] public int Schedules => Tables.TryGetValue("scheduled_tasks", out var t) ? t.Count : 0;
    [JsonIgnore] public int Memories => Tables.TryGetValue("memory_items", out var t) ? t.Count : 0;
}

public sealed class MigrationResult
{
    public int Conversations { get; set; }
    public int Messages { get; set; }
    public int Schedules { get; set; }
    public int Memories { get; set; }
    public int Projects { get; set; }
    public int Workspaces { get; set; }
    public int Commands { get; set; }
    public int Skills { get; set; }
    public int Templates { get; set; }
    /// <summary>已经有了、跳过的（对话、定时任务、项目……）。</summary>
    public int Skipped { get; set; }

    internal void Count(string table, bool added)
    {
        if (!added)
        {
            // 消息跟着对话走，单独数跳过的意义不大
            if (table != "messages")
            {
                Skipped++;
            }
            return;
        }
        switch (table)
        {
            case "conversations": Conversations++; break;
            case "messages": Messages++; break;
            case "scheduled_tasks": Schedules++; break;
            case "memory_items": Memories++; break;
        }
    }
}
