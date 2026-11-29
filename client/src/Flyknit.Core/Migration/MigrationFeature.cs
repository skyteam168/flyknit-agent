using System.Text.Json;
using Flyknit.Core.Hosting;
using Flyknit.Core.Projects;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Migration;

/// <summary>导入记录里的一条（设置页「导入记录」）。</summary>
public sealed record MigrationHistoryEntry
{
    public DateTimeOffset At { get; init; } = DateTimeOffset.Now;
    public string FromMachine { get; init; } = "";
    public DateTimeOffset ExportedAt { get; init; }
    public string File { get; init; } = "";
    public int Conversations { get; init; }
    public int Messages { get; init; }
    public int Schedules { get; init; }
    public int Projects { get; init; }
    public int Workspaces { get; init; }
    public int Memories { get; init; }
    public int Skipped { get; init; }
}

/// <summary>
/// 换电脑的迁移包：界面方法（功能模块，docs/extension-architecture.md）。
/// - migration.status → { allowed, history }：IT 开没开（安全中心 data_migration，默认关）、导入记录；
/// - migration.export { password, memory } → 宿主弹「保存到哪」，写加密文件；
/// - migration.import { password } → 宿主弹「选文件」，导入；已有的跳过。
/// 导出、导入都要 IT 打开；每次都写审计（宿主的 <see cref="Audit"/>）。
/// </summary>
public sealed class MigrationFeature : IBridgeModule
{
    private const int MaxHistory = 50;
    private const long MaxFileBytes = 512L * 1024 * 1024;

    private readonly Func<SqliteConnection> _open;
    private readonly ProjectStore _projects;
    private readonly Func<bool> _allowed;
    private readonly string _historyFile;
    private readonly object _gate = new();

    public MigrationFeature(Func<SqliteConnection> open, ProjectStore projects, Func<bool> allowed, string historyFile)
    {
        _open = open;
        _projects = projects;
        _allowed = allowed;
        _historyFile = historyFile;
    }

    // 宿主接上：窗口的选文件、工作区列表、审计
    public Func<string, string?>? PickSaveFile { get; set; }
    public Func<string?>? PickOpenFile { get; set; }
    public Func<IReadOnlyList<string>> Workspaces { get; set; } = () => Array.Empty<string>();
    /// <summary>加一个工作区；文件夹不在这台电脑上、已经有了返回 false。</summary>
    public Func<string, bool> AddWorkspace { get; set; } = _ => false;
    /// <summary>（动作 export / import，摘要）：写本机安全记录 + 上报服务端审计。</summary>
    public Action<string, string> Audit { get; set; } = (_, _) => { };
    public string Machine { get; set; } = Environment.MachineName;

    public IReadOnlyCollection<string> Methods { get; } = new[] { "migration.status", "migration.export", "migration.import" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        await Task.Yield();
        return method switch
        {
            "migration.status" => new { allowed = _allowed(), history = History() },
            "migration.export" => Export(args.Str("password"), args.Bool("memory"), args.OptStr("path")),
            "migration.import" => Import(args.Str("password"), args.OptStr("path")),
            _ => null,
        };
    }

    public object Export(string password, bool memory, string? path = null)
    {
        if (!_allowed())
        {
            return new { ok = false, message = "IT 没有开放「数据迁移」" };
        }
        try
        {
            MigrationPackage.CheckPassword(password);
        }
        catch (MigrationException ex)
        {
            return new { ok = false, message = ex.Message };
        }
        path ??= PickSaveFile?.Invoke($"FlyknitBuddy-迁移包-{Machine}-{DateTime.Now:yyyyMMdd}.fkmig");
        if (string.IsNullOrWhiteSpace(path))
        {
            return new { ok = false, message = "" }; // 取消了
        }
        var content = MigrationPackage.Collect(_open, _projects.All(), Workspaces(), memory, Machine);
        File.WriteAllBytes(path, MigrationPackage.Seal(content, password));
        var summary = $"导出迁移包：对话 {content.Conversations}、定时任务 {content.Schedules}、项目 {content.Projects.Count}"
                      + (memory ? $"、记忆 {content.Memories}" : "") + $" → {Path.GetFileName(path)}";
        Audit("export", summary);
        return new
        {
            ok = true,
            message = "",
            path,
            conversations = content.Conversations,
            schedules = content.Schedules,
            projects = content.Projects.Count,
            memories = content.Memories,
        };
    }

    public object Import(string password, string? path = null)
    {
        if (!_allowed())
        {
            return new { ok = false, message = "IT 没有开放「数据迁移」" };
        }
        path ??= PickOpenFile?.Invoke();
        if (string.IsNullOrWhiteSpace(path))
        {
            return new { ok = false, message = "" };
        }
        MigrationContent content;
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                return new { ok = false, message = "文件太大，不像是迁移包" };
            }
            content = MigrationPackage.Open(File.ReadAllBytes(path), password);
        }
        catch (MigrationException ex)
        {
            return new { ok = false, message = ex.Message };
        }
        catch (IOException ex)
        {
            return new { ok = false, message = "读不了这个文件：" + ex.Message };
        }
        var result = MigrationPackage.Import(content, _open, _projects, AddWorkspace);
        var entry = new MigrationHistoryEntry
        {
            FromMachine = content.Manifest.Machine,
            ExportedAt = content.Manifest.ExportedAt,
            File = Path.GetFileName(path),
            Conversations = result.Conversations,
            Messages = result.Messages,
            Schedules = result.Schedules,
            Projects = result.Projects,
            Workspaces = result.Workspaces,
            Memories = result.Memories,
            Skipped = result.Skipped,
        };
        AddHistory(entry);
        Audit("import", $"导入迁移包（来自 {content.Manifest.Machine}）：对话 {result.Conversations}、定时任务 {result.Schedules}（已关闭）、项目 {result.Projects}、记忆 {result.Memories}，跳过 {result.Skipped}");
        return new { ok = true, message = "", result = entry };
    }

    public IReadOnlyList<MigrationHistoryEntry> History()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(_historyFile)
                    ? JsonSerializer.Deserialize<List<MigrationHistoryEntry>>(File.ReadAllText(_historyFile)) ?? new()
                    : new List<MigrationHistoryEntry>();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return new List<MigrationHistoryEntry>();
            }
        }
    }

    private void AddHistory(MigrationHistoryEntry entry)
    {
        lock (_gate)
        {
            var list = History().Prepend(entry).Take(MaxHistory).ToList();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_historyFile)!);
                File.WriteAllText(_historyFile, JsonSerializer.Serialize(list));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 记录存不了不影响导入本身
            }
        }
    }
}
