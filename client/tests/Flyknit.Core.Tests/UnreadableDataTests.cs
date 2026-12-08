using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 加密钥匙没了、库读不了时：只认「加密 + 拒绝访问」，其他打不开的情况不动；挪开只改名不删，原来的内容都在。
/// </summary>
public sealed class UnreadableDataTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fk-unreadable-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Db()
    {
        var data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        var db = Path.Combine(data, "history.db");
        File.WriteAllText(db, "x");
        return db;
    }

    [Fact]
    public void OnlyEncryptedAndAccessDeniedCountsAsLockedOut()
    {
        var db = Db();
        Assert.True(UnreadableData.IsLockedOut(db, _ => true, _ => new UnauthorizedAccessException()));
        // 没加密：没权限是别的原因（比如被管理员身份建的），不挪
        Assert.False(UnreadableData.IsLockedOut(db, _ => false, _ => new UnauthorizedAccessException()));
        // 被别的程序占着、杀毒软件锁着：一时的，不挪
        Assert.False(UnreadableData.IsLockedOut(db, _ => true, _ => new IOException("in use")));
        // 读得了
        Assert.False(UnreadableData.IsLockedOut(db, _ => true, _ => null));
        Assert.False(UnreadableData.IsLockedOut(db, _ => true));
        // 还没有库（第一次运行）
        Assert.False(UnreadableData.IsLockedOut(Path.Combine(_dir, "none.db"), _ => true, _ => new UnauthorizedAccessException()));
    }

    [Fact]
    public void MoveAsideRenamesAndKeepsEverything()
    {
        var db = Db();
        var memory = Directory.CreateDirectory(Path.Combine(_dir, "memory")).FullName;
        File.WriteAllText(Path.Combine(memory, "MEMORY.md"), "m");
        var library = Path.Combine(_dir, "library"); // 不存在：跳过
        var now = new DateTime(2026, 12, 8, 14, 10, 50);

        var moved = UnreadableData.MoveAside(new[] { Path.GetDirectoryName(db)!, memory, library }, now);

        Assert.Equal(2, moved.Count);
        Assert.False(Directory.Exists(Path.GetDirectoryName(db)));
        Assert.Equal("x", File.ReadAllText(Path.Combine(_dir, "data.unreadable-20261208-141050", "history.db")));
        Assert.Equal("m", File.ReadAllText(Path.Combine(_dir, "memory.unreadable-20261208-141050", "MEMORY.md")));

        // 同一秒又出一次：不覆盖上一份，加序号
        Db();
        var again = UnreadableData.MoveAside(new[] { Path.Combine(_dir, "data") }, now);
        Assert.EndsWith("data.unreadable-20261208-141050-2", again.Single().To);
        Assert.True(File.Exists(Path.Combine(_dir, "data.unreadable-20261208-141050", "history.db")));
    }

    [Fact]
    public void FirstDirectoryMustMoveOthersMayFail()
    {
        var data = Path.GetDirectoryName(Db())!;
        var memory = Directory.CreateDirectory(Path.Combine(_dir, "memory")).FullName;
        var library = Directory.CreateDirectory(Path.Combine(_dir, "library")).FullName;
        var now = new DateTime(2026, 12, 8, 14, 10, 50);

        // 库所在目录挪不动：抛出去，调用方照旧报启动失败，别的目录也不动
        Assert.Throws<IOException>(() => UnreadableData.MoveAside(new[] { data, memory }, now,
            move: (from, _) => throw new IOException("busy " + from)));
        Assert.True(Directory.Exists(memory));

        // 后面的挪不动：记下来，其余照挪
        var errors = new List<string>();
        var moved = UnreadableData.MoveAside(new[] { data, memory, library }, now, (d, _) => errors.Add(d),
            (from, to) => { if (from == memory) throw new IOException("busy"); Directory.Move(from, to); });
        Assert.Equal(new[] { data, library }, moved.Select(m => m.From));
        Assert.Equal(new[] { memory }, errors);
        Assert.True(Directory.Exists(memory));
    }
}
