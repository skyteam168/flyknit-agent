using System.Globalization;
using Flyknit.Core.Library;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Assets;

/// <summary>员工存的一个模板：资料库里的一份副本 + 一句「什么时候用」。</summary>
public sealed record AssetTemplate(
    string Id,
    string Name,
    string Usage,
    string FileName,
    string Kind,
    long Size,
    string LibraryItemId,
    string CreatedAt,
    int UsedCount,
    string? LastUsedAt,
    bool Exists);

/// <summary>
/// 我的模板（docs/personal-assets.md）。文件复制一份进资料库（managed，原文件以后改了、删了都不影响模板），
/// 这里只记名字、用法、用了几次。表和会话同一个库，表名带功能前缀，只加不删。
/// </summary>
public sealed class TemplateStore
{
    public const int MaxTemplates = 200;
    public const int MaxName = 40;
    public const int MaxUsage = 300;

    /// <summary>能存成模板的文件：办公文档、PDF、文本、表格、常见图片。网页、脚本、可执行文件一律不行。</summary>
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".doc", ".xlsx", ".xls", ".xlsm", ".csv", ".pptx", ".ppt", ".pdf", ".md", ".txt", ".png", ".jpg", ".jpeg", ".webp",
    };

    private readonly Func<SqliteConnection> _open;
    private readonly LibraryStore _library;

    public TemplateStore(Func<SqliteConnection> open, LibraryStore library)
    {
        _open = open;
        _library = library;
    }

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;

    public static void Migrate(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS asset_templates (
                id TEXT PRIMARY KEY,
                library_item_id TEXT NOT NULL,
                name TEXT NOT NULL,
                usage TEXT NOT NULL DEFAULT '',
                file_name TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                used_count INTEGER NOT NULL DEFAULT 0,
                last_used_at TEXT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var c = _open();
        Migrate(c);
        return c;
    }

    public List<AssetTemplate> List()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, usage, file_name, library_item_id, created_at, used_count, last_used_at FROM asset_templates ORDER BY COALESCE(last_used_at, created_at) DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<AssetTemplate>();
        while (r.Read())
        {
            var item = _library.Get(r.GetString(4));
            var exists = item is { DeletedAt: null } && File.Exists(item.Path);
            list.Add(new AssetTemplate(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                item?.Kind ?? LibraryStore.KindOf(r.GetString(3)), item?.Size ?? 0, r.GetString(4), r.GetString(5), r.GetInt32(6),
                r.IsDBNull(7) ? null : r.GetString(7), exists));
        }
        return list;
    }

    public int Count()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM asset_templates";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public AssetTemplate? Get(string id) => List().FirstOrDefault(t => t.Id == id);

    /// <summary>
    /// 把一个文件存成模板。不行时返回 (null, 给员工看的原因)。
    /// 同一份内容已经存过模板的（资料库按内容去重），直接返回那一个，不重复存。
    /// </summary>
    public (AssetTemplate? Template, string Message) Save(string path, string? name, string? usage)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return (null, "文件不在了");
        }
        var info = new FileInfo(path);
        if (!Extensions.Contains(info.Extension))
        {
            return (null, "这类文件不能存成模板（只支持 Word、Excel、PPT、PDF、文本和图片）");
        }
        if (info.Length > LibraryStore.MaxCopyBytes)
        {
            return (null, "文件太大，不能存成模板");
        }
        if (Count() >= MaxTemplates)
        {
            return (null, $"模板最多 {MaxTemplates} 个，先删掉几个不用的");
        }
        var display = Clean(name, MaxName);
        if (display.Length == 0)
        {
            display = Clean(Path.GetFileNameWithoutExtension(info.Name), MaxName);
        }
        var item = _library.Add(info.FullName, "template", copy: true, displayName: info.Name);
        if (item is null || !item.Managed)
        {
            return (null, "存不了这个文件");
        }
        using var c = Open();
        using (var find = c.CreateCommand())
        {
            find.CommandText = "SELECT id FROM asset_templates WHERE library_item_id = $l";
            find.Parameters.AddWithValue("$l", item.Id);
            if (find.ExecuteScalar() is string existing)
            {
                return (Get(existing), "");
            }
        }
        var id = "tpl_" + Guid.NewGuid().ToString("N")[..12];
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO asset_templates(id, library_item_id, name, usage, file_name, created_at)
            VALUES ($id, $l, $n, $u, $f, $at)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$l", item.Id);
        cmd.Parameters.AddWithValue("$n", display);
        cmd.Parameters.AddWithValue("$u", Clean(usage, MaxUsage));
        cmd.Parameters.AddWithValue("$f", info.Name);
        cmd.Parameters.AddWithValue("$at", Clock().ToString("O"));
        cmd.ExecuteNonQuery();
        return (Get(id), "");
    }

    public bool Update(string id, string? name, string? usage)
    {
        var display = Clean(name, MaxName);
        if (display.Length == 0)
        {
            return false;
        }
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE asset_templates SET name = $n, usage = $u WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$n", display);
        cmd.Parameters.AddWithValue("$u", Clean(usage, MaxUsage));
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 删模板：为模板复制进资料库的那份（source = template）移进回收站（30 天内能还原）；
    /// 资料库里本来就有的同一份文件（按内容去重拿到的）、别的模板还在用的，都不动。
    /// </summary>
    public bool Delete(string id)
    {
        using var c = Open();
        string? itemId;
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT library_item_id FROM asset_templates WHERE id = $id";
            q.Parameters.AddWithValue("$id", id);
            itemId = q.ExecuteScalar() as string;
        }
        if (itemId is null)
        {
            return false;
        }
        using (var del = c.CreateCommand())
        {
            del.CommandText = "DELETE FROM asset_templates WHERE id = $id";
            del.Parameters.AddWithValue("$id", id);
            del.ExecuteNonQuery();
        }
        TrashIfUnused(itemId);
        return true;
    }

    /// <summary>用这个模板：返回资料库里那份文件（作为附件交给输入框），记一次「用过」。文件不在了返回 null。</summary>
    public LibraryItem? Use(string id)
    {
        var t = Get(id);
        if (t is null || !t.Exists)
        {
            return null;
        }
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE asset_templates SET used_count = used_count + 1, last_used_at = $at WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$at", Clock().ToString("O"));
        cmd.ExecuteNonQuery();
        return _library.Get(t.LibraryItemId);
    }

    /// <summary>迁移包导入用：直接插一条（文件已经收进资料库）。同名同文件的已经有了就跳过。</summary>
    internal bool Insert(string libraryItemId, string name, string usage, string fileName, string createdAt)
    {
        using var c = Open();
        using (var find = c.CreateCommand())
        {
            find.CommandText = "SELECT COUNT(*) FROM asset_templates WHERE library_item_id = $l";
            find.Parameters.AddWithValue("$l", libraryItemId);
            if (Convert.ToInt64(find.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
            {
                return false;
            }
        }
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO asset_templates(id, library_item_id, name, usage, file_name, created_at) VALUES ($id, $l, $n, $u, $f, $at)";
        cmd.Parameters.AddWithValue("$id", "tpl_" + Guid.NewGuid().ToString("N")[..12]);
        cmd.Parameters.AddWithValue("$l", libraryItemId);
        cmd.Parameters.AddWithValue("$n", Clean(name, MaxName) is { Length: > 0 } n ? n : Clean(Path.GetFileNameWithoutExtension(fileName), MaxName));
        cmd.Parameters.AddWithValue("$u", Clean(usage, MaxUsage));
        cmd.Parameters.AddWithValue("$f", fileName);
        cmd.Parameters.AddWithValue("$at", createdAt);
        cmd.ExecuteNonQuery();
        return true;
    }

    /// <summary>
    /// 跨电脑同步（docs/roaming.md「模板」）：按另一台电脑的模板写回，编号用那边的（两台电脑上是同一个模板）。
    /// <paramref name="filePath"/> 为 null = 文件没变，只改名字、用法；否则把这份文件收进资料库换上，
    /// 原来那份没有别的模板用、又是为模板复制的，移进回收站。
    /// </summary>
    public bool ApplySynced(string id, string name, string usage, string fileName, string createdAt, string? filePath)
    {
        var display = Clean(name, MaxName);
        if (display.Length == 0 || !Extensions.Contains(Path.GetExtension(fileName)))
        {
            return false;
        }
        string? oldItem;
        using (var c = Open())
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT library_item_id FROM asset_templates WHERE id = $id";
            q.Parameters.AddWithValue("$id", id);
            oldItem = q.ExecuteScalar() as string;
        }
        if (filePath is null)
        {
            if (oldItem is null)
            {
                return false;
            }
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE asset_templates SET name = $n, usage = $u, file_name = $f WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$n", display);
            cmd.Parameters.AddWithValue("$u", Clean(usage, MaxUsage));
            cmd.Parameters.AddWithValue("$f", fileName);
            return cmd.ExecuteNonQuery() > 0;
        }
        if (oldItem is null && Count() >= MaxTemplates)
        {
            return false;
        }
        var item = _library.Add(filePath, "template", copy: true, displayName: fileName);
        if (item is null || !item.Managed)
        {
            return false;
        }
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO asset_templates(id, library_item_id, name, usage, file_name, created_at) VALUES ($id, $l, $n, $u, $f, $at)
                ON CONFLICT(id) DO UPDATE SET library_item_id = excluded.library_item_id, name = excluded.name, usage = excluded.usage, file_name = excluded.file_name
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$l", item.Id);
            cmd.Parameters.AddWithValue("$n", display);
            cmd.Parameters.AddWithValue("$u", Clean(usage, MaxUsage));
            cmd.Parameters.AddWithValue("$f", fileName);
            cmd.Parameters.AddWithValue("$at", createdAt);
            cmd.ExecuteNonQuery();
        }
        if (oldItem is not null && oldItem != item.Id)
        {
            TrashIfUnused(oldItem);
        }
        return true;
    }

    /// <summary>同步要的原始字段（名字、用法、文件名、建立时间按库里存的原样，两台电脑算出来的内容才一样）。</summary>
    public List<(string Id, string Name, string Usage, string FileName, string CreatedAt, string LibraryItemId)> Rows()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, usage, file_name, created_at, library_item_id FROM asset_templates ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, string, string, string, string)>();
        while (r.Read())
        {
            list.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)));
        }
        return list;
    }

    private void TrashIfUnused(string itemId)
    {
        using var c = Open();
        using var still = c.CreateCommand();
        still.CommandText = "SELECT COUNT(*) FROM asset_templates WHERE library_item_id = $l";
        still.Parameters.AddWithValue("$l", itemId);
        if (Convert.ToInt64(still.ExecuteScalar(), CultureInfo.InvariantCulture) == 0 && _library.Get(itemId) is { Source: "template" })
        {
            _library.Delete(new[] { itemId });
        }
    }

    internal static string Clean(string? text, int max)
    {
        var s = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > max ? s[..max] : s;
    }
}
