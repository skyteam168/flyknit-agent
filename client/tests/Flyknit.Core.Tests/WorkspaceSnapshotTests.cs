using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Gateway;
using Flyknit.Core.Hosting;
using Flyknit.Core.Security;
using Flyknit.Core.Snapshots;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>工作区快照（审计 S-04）：用真的 git 拍、列、恢复；不碰工作区自己的 .git；开关默认关；只在开发者工具的任务里拍。</summary>
public sealed class WorkspaceSnapshotTests : IDisposable
{
    // 不放系统临时目录：Windows 上它在 AppData\Local\Temp 下，按 TrustedFolders.Ineligible 本来就不拍。
    // 放在测试程序自己的目录下（CI 上是仓库检出目录，不在用户目录里）
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "snap-tests", Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly string _ws;
    private readonly WorkspaceSnapshots _snapshots;
    private readonly List<string> _log = new();

    public WorkspaceSnapshotTests()
    {
        _ws = Directory.CreateDirectory(Path.Combine(_root, "proj")).FullName;
        _snapshots = new WorkspaceSnapshots(Path.Combine(_root, "data", "snapshots"), _log.Add);
    }

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(f, FileAttributes.Normal);
        }
        Directory.Delete(_root, true);
    }

    private string P(string rel) => Path.Combine(_ws, rel);

    private static SecuritySettings Security(bool on) => new(new Dictionary<string, SecurityItem>
    {
        [SecuritySettings.WorkspaceSnapshots] = new() { Value = on, Locked = true },
    });

    private RunScope Scope(string scene, bool readOnly = false) => new()
    {
        Conversation = new Conversation { Id = "c1", Workspace = _ws, Mode = ConversationMode.Agent },
        Query = "把登录页改成新样式",
        RunId = "r1",
        Scene = scene,
        NewUserMessage = true,
        ReadOnlyRun = readOnly,
        Confirm = new Allow(),
    };

    private sealed class Allow : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    [Fact]
    public async Task TakeChangeRestoreAndUndoTheRestore()
    {
        File.WriteAllText(P("a.txt"), "原来的 A");
        Directory.CreateDirectory(P("src"));
        File.WriteAllText(P("src/b.cs"), "class B {}");
        var first = await _snapshots.TakeAsync(_ws, "这一轮开始前：改登录页", "c1");
        Assert.NotNull(first);

        // 没变化不新建
        Assert.Equal(first!.Id, (await _snapshots.TakeAsync(_ws, "再来一次", "c1"))!.Id);

        // AI 改坏了：改了 A、删了 B、新建了 C
        File.WriteAllText(P("a.txt"), "改坏的 A");
        File.Delete(P("src/b.cs"));
        File.WriteAllText(P("c.txt"), "新文件");

        var r = await _snapshots.RestoreAsync(_ws, first.Id);
        Assert.True(r.Ok, r.Message);
        Assert.Equal("原来的 A", File.ReadAllText(P("a.txt")));
        Assert.Equal("class B {}", File.ReadAllText(P("src/b.cs")));
        Assert.True(File.Exists(P("c.txt")));                 // 之后新建的不删
        Assert.Equal(new[] { "c.txt" }, r.KeptNewFiles);       // 列出来让员工决定
        Assert.NotNull(r.BeforeRestore);

        // 恢复本身也能撤回：回到「恢复前」那张
        var undo = await _snapshots.RestoreAsync(_ws, r.BeforeRestore!);
        Assert.True(undo.Ok, undo.Message);
        Assert.Equal("改坏的 A", File.ReadAllText(P("a.txt")));

        var list = await _snapshots.ListAsync(_ws);
        Assert.Contains(list, s => s.Label.Contains("改登录页") && s.ConversationId == "c1");
        Assert.Contains(list, s => s.Label.Contains("恢复前"));
    }

    [Fact]
    public async Task DoesNotTouchTheWorkspacesOwnGitAndRespectsGitignore()
    {
        var init = await GitRunner.RunAsync(_ws, new[] { "init", "-q" }, CancellationToken.None);
        Assert.Equal(0, init.ExitCode);
        File.WriteAllText(P(".gitignore"), "secret.env\n");
        File.WriteAllText(P("secret.env"), "TOKEN=abc");
        Directory.CreateDirectory(P("node_modules/x"));
        File.WriteAllText(P("node_modules/x/index.js"), "x");
        File.WriteAllText(P("app.js"), "1");

        var snap = await _snapshots.TakeAsync(_ws, "开始前", "c1");
        Assert.NotNull(snap);
        // 工作区自己的仓库没有任何提交、没有暂存
        var status = await GitRunner.RunAsync(_ws, new[] { "status", "--porcelain" }, CancellationToken.None);
        Assert.Contains("?? app.js", status.Stdout);
        Assert.NotEqual(0, (await GitRunner.RunAsync(_ws, new[] { "rev-parse", "HEAD" }, CancellationToken.None)).ExitCode);
        // 工作区里没多出文件
        Assert.Equal(new[] { ".git", ".gitignore", "app.js", "node_modules", "secret.env" },
            Directory.EnumerateFileSystemEntries(_ws).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));

        // .gitignore 里的、node_modules 不进快照：改了它们，恢复也不会动
        File.WriteAllText(P("secret.env"), "TOKEN=changed");
        File.WriteAllText(P("node_modules/x/index.js"), "y");
        File.WriteAllText(P("app.js"), "2");
        Assert.True((await _snapshots.RestoreAsync(_ws, snap!.Id)).Ok);
        Assert.Equal("1", File.ReadAllText(P("app.js")));
        Assert.Equal("TOKEN=changed", File.ReadAllText(P("secret.env")));
        Assert.Equal("y", File.ReadAllText(P("node_modules/x/index.js")));
    }

    [Fact]
    public async Task RefusesBadPlacesAndBadIds()
    {
        Assert.NotNull(_snapshots.Problem(Path.GetPathRoot(_ws)!));
        Assert.NotNull(_snapshots.Problem(Path.Combine(_root, "不存在")));
        Assert.Null(await _snapshots.TakeAsync(Path.GetPathRoot(_ws)!, "x", "c1"));
        Assert.Contains(_log, l => l.Contains("工作区快照跳过"));

        File.WriteAllText(P("a.txt"), "1");
        await _snapshots.TakeAsync(_ws, "x", "c1");
        Assert.False((await _snapshots.RestoreAsync(_ws, "../../etc")).Ok);
        Assert.False((await _snapshots.RestoreAsync(_ws, new string('a', 40))).Ok);
    }

    [Fact]
    public async Task OnlyCodeTasksWithTheSwitchOnTakeSnapshots()
    {
        File.WriteAllText(P("a.txt"), "1");
        await new WorkspaceSnapshotRunExtension(_snapshots, Security(false)).PrepareAsync(Scope(Scenes.Code), CancellationToken.None);
        await new WorkspaceSnapshotRunExtension(_snapshots, new SecuritySettings()).PrepareAsync(Scope(Scenes.Code), CancellationToken.None);
        var on = new WorkspaceSnapshotRunExtension(_snapshots, Security(true));
        await on.PrepareAsync(Scope(Scenes.Agent), CancellationToken.None);
        await on.PrepareAsync(Scope(Scenes.Code, readOnly: true), CancellationToken.None);
        Assert.Empty(await _snapshots.ListAsync(_ws));

        Assert.Null(await on.PrepareAsync(Scope(Scenes.Code), CancellationToken.None)); // 不加工具、不加提示词
        var snap = Assert.Single(await _snapshots.ListAsync(_ws));
        Assert.Contains("把登录页改成新样式", snap.Label);
    }

    [Fact]
    public async Task BridgeListsRestoresAndClears()
    {
        var feature = new WorkspaceSnapshotFeature(_snapshots, Security(true));
        File.WriteAllText(P("a.txt"), "1");
        var snap = (await _snapshots.TakeAsync(_ws, "开始前", "c1"))!;
        File.WriteAllText(P("a.txt"), "2");
        BridgeArgs A(object o) => new(JsonSerializer.SerializeToElement(o));

        Assert.Contains("true", JsonSerializer.Serialize(await feature.HandleAsync("snapshot.status", A(new { }), CancellationToken.None)));
        Assert.Contains(snap.Id, JsonSerializer.Serialize(await feature.HandleAsync("snapshot.list", A(new { workspace = _ws }), CancellationToken.None)));
        await feature.HandleAsync("snapshot.restore", A(new { workspace = _ws, id = snap.Id }), CancellationToken.None);
        Assert.Equal("1", File.ReadAllText(P("a.txt")));
        await feature.HandleAsync("snapshot.clear", A(new { workspace = _ws }), CancellationToken.None);
        Assert.Empty(await _snapshots.ListAsync(_ws));
        Assert.Equal("1", File.ReadAllText(P("a.txt"))); // 清空快照不动工作区
    }
}
