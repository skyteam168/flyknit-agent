using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Gateway;
using Flyknit.Core.Hosting;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Snapshots;

/// <summary>一次快照。</summary>
public sealed record WorkspaceSnapshot(string Id, DateTimeOffset At, string Label, string ConversationId);

/// <summary>恢复的结果。</summary>
public sealed record SnapshotRestoreResult(bool Ok, string Message, int Restored, IReadOnlyList<string> KeptNewFiles, string? BeforeRestore);

/// <summary>
/// 整个工作区的快照（审计 S-04，参照 Gemini CLI 的 shadow git）：开发者工具的任务每轮开始前给工作区拍一张，
/// 改坏了员工可以在侧面板「快照」里一键回到那一轮之前。
///
/// - 存在本机数据目录 snapshots\&lt;工作区哈希&gt;（一个单独的 git 仓库，用 --git-dir / --work-tree 指向工作区），
///   不碰工作区自己的 .git、不在工作区里留任何文件；工作区的 .gitignore 照样生效，另外固定跳过 node_modules 这类大目录；
/// - 文件太多（&gt; <see cref="MaxFiles"/>）、太大（&gt; <see cref="MaxBytes"/>）、不该拍的位置（磁盘根、用户目录、系统目录，
///   同 <see cref="TrustedFolders.Ineligible"/>）就不拍，只记日志，不影响任务；
/// - 恢复只由员工在界面上点（AI 没有这个工具）；恢复前先把当前状态再拍一张，恢复本身也能撤回；
///   恢复只把快照里的文件写回去，之后新建的文件不删（列出来让员工自己决定）。
/// </summary>
public sealed class WorkspaceSnapshots
{
    public const int MaxFiles = 20_000;
    public const long MaxBytes = 500L * 1024 * 1024;
    /// <summary>一个工作区的快照仓库超过这么大就不再拍（员工可以在面板里清空）。</summary>
    public const long MaxRepoBytes = 2L * 1024 * 1024 * 1024;

    private static readonly string[] AlwaysSkip = { "node_modules", ".venv", "venv", "__pycache__", ".gradle", ".idea", ".vs" };

    private readonly string _root;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public WorkspaceSnapshots(string root, Action<string>? log = null)
    {
        _root = root;
        _log = log;
    }

    public static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private string RepoFor(string workspace)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(workspace).ToLowerInvariant())))[..16].ToLowerInvariant();
        return Path.Combine(_root, hash);
    }

    private SemaphoreSlim LockFor(string workspace) => _locks.GetOrAdd(Normalize(workspace), _ => new SemaphoreSlim(1, 1));

    private static IEnumerable<string> Git(string repo, string workspace, params string[] args) =>
        new[] { "--git-dir", repo, "--work-tree", workspace, "-c", "core.bare=false", "-c", "core.autocrlf=false",
                "-c", "user.name=FlyknitBuddy", "-c", "user.email=snapshots@flyknit.local", "-c", "commit.gpgsign=false" }.Concat(args);

    /// <summary>不能拍的原因；能拍返回 null。</summary>
    public string? Problem(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            return "工作区不存在";
        }
        if (TrustedFolders.Ineligible(workspace) is { } why)
        {
            return why;
        }
        var (files, bytes) = Measure(Normalize(workspace));
        if (files > MaxFiles)
        {
            return $"文件太多（超过 {MaxFiles} 个）";
        }
        if (bytes > MaxBytes)
        {
            return $"文件太大（超过 {MaxBytes / 1024 / 1024} MB）";
        }
        var repo = RepoFor(workspace);
        if (Directory.Exists(repo) && DirSize(repo) > MaxRepoBytes)
        {
            return $"这个工作区的快照已经超过 {MaxRepoBytes / 1024 / 1024 / 1024} GB，请在快照面板里清空后再拍";
        }
        return null;
    }

    /// <summary>粗量一下（跳过 .git 和固定跳过的大目录；.gitignore 里的照算，宁可少拍）。</summary>
    private static (int Files, long Bytes) Measure(string dir)
    {
        int files = 0;
        long bytes = 0;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0 && files <= MaxFiles && bytes <= MaxBytes)
        {
            var d = stack.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(d))
                {
                    var name = Path.GetFileName(sub);
                    if (name != ".git" && !AlwaysSkip.Contains(name, StringComparer.OrdinalIgnoreCase)
                        && !new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        stack.Push(sub);
                    }
                }
                foreach (var f in Directory.EnumerateFiles(d))
                {
                    files++;
                    bytes += new FileInfo(f).Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return (files, bytes);
    }

    private static long DirSize(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    private async Task<string> EnsureRepoAsync(string workspace, CancellationToken ct)
    {
        var repo = RepoFor(workspace);
        if (!File.Exists(Path.Combine(repo, "HEAD")))
        {
            Directory.CreateDirectory(repo);
            var init = await GitRunner.RunAsync(_root, new[] { "init", "--bare", "-q", repo }, ct);
            if (init.ExitCode != 0)
            {
                throw new InvalidOperationException("建快照仓库失败：" + init.Stderr.Trim());
            }
            Directory.CreateDirectory(Path.Combine(repo, "info"));
            await File.WriteAllTextAsync(Path.Combine(repo, "info", "exclude"),
                string.Join('\n', AlwaysSkip.Select(s => s + "/")) + "\n", ct);
            await File.WriteAllTextAsync(Path.Combine(repo, "flyknit-workspace.txt"), Normalize(workspace), ct);
        }
        return repo;
    }

    /// <summary>拍一张。没变化就不新建（返回最近那张）；拍不了返回 null 并记日志。</summary>
    public async Task<WorkspaceSnapshot?> TakeAsync(string workspace, string label, string conversationId, CancellationToken ct = default)
    {
        if (Problem(workspace) is { } why)
        {
            _log?.Invoke($"工作区快照跳过（{why}）：{workspace}");
            return null;
        }
        var gate = LockFor(workspace);
        await gate.WaitAsync(ct);
        try
        {
            var repo = await EnsureRepoAsync(workspace, ct);
            var ws = Normalize(workspace);
            var add = await GitRunner.RunAsync(ws, Git(repo, ws, "add", "-A", "."), ct);
            if (add.ExitCode != 0)
            {
                _log?.Invoke("工作区快照失败：" + add.Stderr.Trim());
                return null;
            }
            // 标签里只放这一轮的说明和对话编号，不放文件内容
            var message = $"{Clip(label, 200)}\n\nconversation: {conversationId}";
            var commit = await GitRunner.RunAsync(ws, Git(repo, ws, "commit", "-q", "--no-verify", "-m", message), ct);
            if (commit.ExitCode != 0 && !(commit.Stdout + commit.Stderr).Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
            {
                _log?.Invoke("工作区快照失败：" + commit.Stderr.Trim());
                return null;
            }
            return (await ListCoreAsync(repo, ws, 1, ct)).FirstOrDefault();
        }
        catch (GitMissingException)
        {
            _log?.Invoke("工作区快照跳过：这台电脑没装 git");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke("工作区快照失败：" + ex.Message);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<WorkspaceSnapshot>> ListAsync(string workspace, int max = 50, CancellationToken ct = default)
    {
        var repo = RepoFor(workspace);
        if (!File.Exists(Path.Combine(repo, "HEAD")) || !Directory.Exists(workspace))
        {
            return Array.Empty<WorkspaceSnapshot>();
        }
        return await ListCoreAsync(repo, Normalize(workspace), max, ct);
    }

    private static async Task<IReadOnlyList<WorkspaceSnapshot>> ListCoreAsync(string repo, string ws, int max, CancellationToken ct)
    {
        var log = await GitRunner.RunAsync(ws, Git(repo, ws, "log", $"-{max}", "--format=%H%x1f%ct%x1f%s%x1f%b%x1e"), ct);
        if (log.ExitCode != 0)
        {
            return Array.Empty<WorkspaceSnapshot>(); // 还没有任何快照
        }
        var list = new List<WorkspaceSnapshot>();
        foreach (var rec in log.Stdout.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = rec.Trim('\n', '\r').Split('\x1f');
            if (f.Length < 4 || !long.TryParse(f[1], out var ts))
            {
                continue;
            }
            var conv = f[3].Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("conversation: ", StringComparison.Ordinal))?["conversation: ".Length..] ?? "";
            list.Add(new WorkspaceSnapshot(f[0], DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime(), f[2], conv));
        }
        return list;
    }

    /// <summary>
    /// 回到某张快照：先把当前状态拍一张（「恢复前」），再把快照里的文件写回工作区。之后新建的文件不删，列出来。
    /// 只给界面上员工点的按钮用。
    /// </summary>
    public async Task<SnapshotRestoreResult> RestoreAsync(string workspace, string snapshotId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(snapshotId) || !snapshotId.All(Uri.IsHexDigit))
        {
            return new(false, "快照编号不对", 0, Array.Empty<string>(), null);
        }
        var snapshots = await ListAsync(workspace, 500, ct);
        if (snapshots.All(s => s.Id != snapshotId))
        {
            return new(false, "找不到这张快照", 0, Array.Empty<string>(), null);
        }
        var before = await TakeAsync(workspace, "恢复前自动保存", "", ct);
        if (before is null)
        {
            return new(false, "恢复前没能先保存当前状态，为了安全没有恢复", 0, Array.Empty<string>(), null);
        }
        var gate = LockFor(workspace);
        await gate.WaitAsync(ct);
        try
        {
            var repo = RepoFor(workspace);
            var ws = Normalize(workspace);
            var changed = await GitRunner.RunAsync(ws, Git(repo, ws, "diff", "--name-only", "--no-renames", snapshotId, before.Id), ct);
            var added = await GitRunner.RunAsync(ws, Git(repo, ws, "diff", "--name-only", "--no-renames", "--diff-filter=A", snapshotId, before.Id), ct);
            var restore = await GitRunner.RunAsync(ws, Git(repo, ws, "checkout", snapshotId, "--", "."), ct);
            if (restore.ExitCode != 0)
            {
                return new(false, "恢复失败：" + restore.Stderr.Trim(), 0, Array.Empty<string>(), before.Id);
            }
            // checkout 会动快照仓库自己的索引：再按工作区现状记一次，下一张快照才对得上
            await GitRunner.RunAsync(ws, Git(repo, ws, "add", "-A", "."), ct);
            var newFiles = added.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var restored = changed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length - newFiles.Count;
            return new(true, "已恢复", Math.Max(0, restored), newFiles, before.Id);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>清空这个工作区的全部快照（不动工作区本身）。</summary>
    public async Task<bool> ClearAsync(string workspace, CancellationToken ct = default)
    {
        var gate = LockFor(workspace);
        await gate.WaitAsync(ct);
        try
        {
            var repo = RepoFor(workspace);
            if (!Directory.Exists(repo))
            {
                return false;
            }
            foreach (var f in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal); // git 的对象文件是只读的
            }
            Directory.Delete(repo, true);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private static string Clip(string s, int max)
    {
        s = string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= max ? s : s[..max] + "…";
    }
}

/// <summary>
/// 运行扩展：开发者工具的任务（code 场景）每轮开始前给工作区拍一张快照。安全中心 workspace_snapshots（默认关）开着才拍。
/// 只读的一轮（计划模式、预演）不拍；拍不了不影响任务。不加工具、不加提示词。
/// </summary>
public sealed class WorkspaceSnapshotRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "workspace_snapshots";

    private readonly WorkspaceSnapshots _snapshots;
    private readonly SecuritySettings _security;

    public WorkspaceSnapshotRunExtension(WorkspaceSnapshots snapshots, SecuritySettings security)
    {
        _snapshots = snapshots;
        _security = security;
    }

    public string Id => ExtensionId;

    public async ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        var conv = scope.Conversation;
        if (!_security.On(SecuritySettings.WorkspaceSnapshots, fallback: false) || scope.Scene != Scenes.Code
            || scope.ReadOnlyRun || conv.Mode != ConversationMode.Agent || string.IsNullOrWhiteSpace(conv.Workspace))
        {
            return null;
        }
        await _snapshots.TakeAsync(conv.Workspace, "这一轮开始前：" + scope.Query, conv.Id, ct);
        return null;
    }
}

/// <summary>界面方法：snapshot.status / list / restore / clear（侧面板「快照」）。</summary>
public sealed class WorkspaceSnapshotFeature : IBridgeModule
{
    private readonly WorkspaceSnapshots _snapshots;
    private readonly SecuritySettings _security;

    public WorkspaceSnapshotFeature(WorkspaceSnapshots snapshots, SecuritySettings security)
    {
        _snapshots = snapshots;
        _security = security;
    }

    public bool Enabled => _security.On(SecuritySettings.WorkspaceSnapshots, fallback: false);

    public IReadOnlyCollection<string> Methods { get; } = new[] { "snapshot.status", "snapshot.list", "snapshot.restore", "snapshot.clear" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        var workspace = args.Str("workspace");
        switch (method)
        {
            case "snapshot.status":
                return new { enabled = Enabled };
            case "snapshot.list":
                return (await _snapshots.ListAsync(workspace, 50, ct))
                    .Select(s => new { id = s.Id, at = s.At, label = s.Label, conversationId = s.ConversationId }).ToList();
            case "snapshot.restore":
            {
                // 关掉开关后照样能恢复以前拍的：开关只管「以后还拍不拍」，不能把员工的退路一起收走
                var r = await _snapshots.RestoreAsync(workspace, args.Str("id"), ct);
                return new { ok = r.Ok, message = r.Message, restored = r.Restored, keptNewFiles = r.KeptNewFiles, beforeRestore = r.BeforeRestore };
            }
            case "snapshot.clear":
                return new { ok = await _snapshots.ClearAsync(workspace, ct) };
            default:
                return null;
        }
    }
}
