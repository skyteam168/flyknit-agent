namespace Flyknit.Core.Storage;

/// <summary>
/// 本机数据被 EFS 加密后，这个 Windows 账号的加密钥匙没了（本地账号被管理员「重置」密码、
/// 清理软件删了钥匙文件、用户配置重建……），history.db 读不了，SQLite 报 14（unable to open database file）。
/// 以前员工端只弹「启动失败」，怎么双击都一样。现在认出这种情况，经员工同意把读不了的目录**改名挪开**
/// （不删，钥匙找回后 IT 还能改回来），用新的空库照常启动。
///
/// 只认「文件是加密的 + 当前账号读它被拒绝」：被别的程序占着、没权限但没加密这些情况不动，照旧报启动失败，
/// 免得把只是一时打不开的数据挪走。
/// </summary>
public static class UnreadableData
{
    public const string Suffix = ".unreadable-";

    /// <summary>
    /// 库文件存在、带加密属性、当前账号打开它被拒绝。
    /// <paramref name="tryOpen"/> 测试用；默认真的去打开一次（只读、允许别人同时读写，不改任何东西）。
    /// </summary>
    public static bool IsLockedOut(string databasePath, Func<string, bool> isEncrypted, Func<string, Exception?>? tryOpen = null)
    {
        if (!File.Exists(databasePath) || !isEncrypted(databasePath))
        {
            return false;
        }
        var error = (tryOpen ?? TryOpen)(databasePath);
        return error is UnauthorizedAccessException;
    }

    private static Exception? TryOpen(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// 把这些目录改名成「原名.unreadable-时间」，不存在的跳过，重名加序号。只改名、不删、不复制。
    /// 第一个（库所在的目录）挪不动就抛出去：库没挪开，新库建不起来，没有意义再挪别的。
    /// 后面的挪不动只记下来（返回里没有它），不影响用新库启动。<paramref name="move"/> 测试用。
    /// </summary>
    public static IReadOnlyList<(string From, string To)> MoveAside(IReadOnlyList<string> directories, DateTime now,
        Action<string, Exception>? onError = null, Action<string, string>? move = null)
    {
        var moved = new List<(string, string)>();
        for (var i = 0; i < directories.Count; i++)
        {
            var dir = Path.TrimEndingDirectorySeparator(directories[i]);
            if (!Directory.Exists(dir))
            {
                continue;
            }
            var target = dir + Suffix + now.ToString("yyyyMMdd-HHmmss");
            for (var n = 2; Directory.Exists(target) || File.Exists(target); n++)
            {
                target = dir + Suffix + now.ToString("yyyyMMdd-HHmmss") + "-" + n;
            }
            try
            {
                (move ?? Directory.Move)(dir, target);
                moved.Add((dir, target));
            }
            catch (Exception ex) when (i > 0)
            {
                onError?.Invoke(dir, ex);
            }
        }
        return moved;
    }
}
