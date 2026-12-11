using System.Diagnostics;
using Flyknit.Core.Platform;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>Mac 从访达打开时 PATH 太短：问登录 shell 要 PATH，合进来（只拿 PATH、只认绝对路径）。</summary>
public class LoginShellPathTests
{
    [Fact]
    public void ExtractTakesTextBetweenMarkersIgnoringBanner()
    {
        Assert.Equal("/a:/b", LoginShellPath.Extract("Welcome!\n__FLYKNIT_PATH_BEGIN__/a:/b__FLYKNIT_PATH_END__"));
        Assert.Null(LoginShellPath.Extract("no markers"));
        Assert.Null(LoginShellPath.Extract("__FLYKNIT_PATH_BEGIN__/a"));
    }

    [Fact]
    public void MergePutsLoginFirstDedupesAndDropsRelativeEntries()
    {
        var merged = LoginShellPath.Merge(
            "/Users/me/.nvm/versions/node/v20/bin:/opt/homebrew/bin:.:bin:/usr/bin:/x/../evil:/opt/homebrew/bin/",
            "/usr/bin:/bin:/usr/sbin:/sbin",
            _ => false);
        Assert.Equal("/Users/me/.nvm/versions/node/v20/bin:/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin", merged);
    }

    [Fact]
    public void MergeAddsHomebrewOnlyWhenItExists()
    {
        var merged = LoginShellPath.Merge(null, "/usr/bin:/bin", d => d == "/opt/homebrew/bin");
        Assert.Equal("/usr/bin:/bin:/opt/homebrew/bin:/usr/sbin:/sbin", merged);
        Assert.DoesNotContain("/usr/local/bin", merged);
    }

    [Fact]
    public void MergeWithNothingStillHasSystemDirectories()
    {
        Assert.Equal("/usr/bin:/bin:/usr/sbin:/sbin", LoginShellPath.Merge(null, null, _ => false));
    }

    private static string FakeShell(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), "fk-shell-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task ResolveRunsShellAndReadsPathPastBanner()
    {
        if (OperatingSystem.IsWindows()) return;
        // 参数是 -i -l -c 命令：第 4 个是命令。先打一段欢迎词（像 .zshrc 里的），再改 PATH，最后执行命令
        var shell = FakeShell("echo 'Hello from zshrc'; [ \"$FLYKNIT_RESOLVING_ENVIRONMENT\" = 1 ] || exit 3; PATH=/fake/brew/bin:$PATH; eval \"$4\"");
        try
        {
            var path = await LoginShellPath.ResolveAsync(shell, TimeSpan.FromSeconds(10));
            Assert.NotNull(path);
            Assert.StartsWith("/fake/brew/bin:", path);
        }
        finally
        {
            File.Delete(shell);
        }
    }

    [Fact]
    public async Task ResolveGivesUpOnHangingShell()
    {
        if (OperatingSystem.IsWindows()) return;
        var shell = FakeShell("sleep 30");
        try
        {
            var sw = Stopwatch.StartNew();
            Assert.Null(await LoginShellPath.ResolveAsync(shell, TimeSpan.FromSeconds(1)));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8));
        }
        finally
        {
            File.Delete(shell);
        }
    }

    [Fact]
    public async Task ResolveIgnoresMissingOrRelativeShell()
    {
        Assert.Null(await LoginShellPath.ResolveAsync("/no/such/zsh", TimeSpan.FromSeconds(1)));
        Assert.Null(await LoginShellPath.ResolveAsync("zsh", TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ResolveWithRealShellReturnsSomething()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh")) return;
        var path = await LoginShellPath.ResolveAsync("/bin/sh", TimeSpan.FromSeconds(10));
        Assert.False(string.IsNullOrEmpty(path));
        Assert.Contains("/bin", path);
    }
}
