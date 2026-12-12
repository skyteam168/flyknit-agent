using System.Diagnostics;
using System.Text;
using Flyknit.Core.Terminal;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// Mac / Linux 伪终端（真的起 /bin/sh，不是假的）。Windows 上跳过（那边是 PseudoConsole）。
/// macOS CI 也跑这一套：控制终端、窗口大小、信号恢复这些在两个系统上的系统调用参数不一样，必须真机验证。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
public class UnixPtyTests
{
    private static bool Skip => OperatingSystem.IsWindows();

    /// <summary>一直读到输出里出现 <paramref name="marker"/>（或超时），返回读到的全部。</summary>
    private static async Task<string> ReadUntilAsync(UnixPty pty, StringBuilder all, string marker, int seconds = 10)
    {
        var buffer = new byte[4096];
        var decoder = new UTF8Encoding(false).GetDecoder();
        var chars = new char[4100];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!all.ToString().Contains(marker))
        {
            int n;
            try
            {
                n = await pty.ReadAsync(buffer, cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (n <= 0)
            {
                break;
            }
            all.Append(chars, 0, decoder.GetChars(buffer, 0, n, chars, 0));
        }
        return all.ToString();
    }

    private static UnixPty Sh(string script, short cols = 80, short rows = 24, string? cwd = null) =>
        Flyknit.Core.Terminal.UnixPty.Start("/bin/sh", new[] { "-c", script }, cwd ?? Path.GetTempPath(), cols, rows);

    [Fact]
    public async Task RunsProgramReadsOutputAndExitCode()
    {
        if (Skip) return;
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var pty = Sh("echo hello-pty; exit 7");
        var all = new StringBuilder();
        var text = await ReadUntilAsync(pty, all, "hello-pty");
        Assert.Contains("hello-pty", text);
        Assert.Equal(7, await pty.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task IsARealTerminalWithControllingTtyAndSize()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        // [ -t 0 ]：标准输入是终端；stty size：窗口大小设上了；
        // (exec </dev/tty)：/dev/tty 能打开，说明有控制终端（Ctrl+C、job control 靠它）
        using var pty = Sh("[ -t 0 ] && echo IS-TTY; stty size; (exec </dev/tty) && echo HAS-CTTY; echo TERM=$TERM; echo DONE", cols: 101, rows: 33);
        var all = new StringBuilder();
        var text = await ReadUntilAsync(pty, all, "DONE");
        Assert.Contains("IS-TTY", text);
        Assert.Contains("33 101", text);
        Assert.Contains("HAS-CTTY", text);
        Assert.Contains("TERM=xterm-256color", text);
    }

    [Fact]
    public async Task ResizeChangesWindowSize()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var pty = Sh("read x; stty size; echo DONE");
        var all = new StringBuilder();
        pty.Resize(132, 40);
        pty.Write("go\n");
        var text = await ReadUntilAsync(pty, all, "DONE");
        Assert.Contains("40 132", text);
    }

    [Fact]
    public async Task InputGoesToProgramIncludingChinese()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var pty = Sh("read line; echo \"got:$line\"; echo DONE");
        var all = new StringBuilder();
        pty.Write("你好 pty\r");
        var text = await ReadUntilAsync(pty, all, "DONE");
        Assert.Contains("got:你好 pty", text);
    }

    [Fact]
    public async Task CtrlCInterruptsForegroundProgram()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        // 没有控制终端（或终端的前台进程组没设上）时，按 Ctrl+C（\x03）不会给前台程序发 SIGINT，sleep 会一直睡到 30 秒
        var (code, text) = await InterruptAsync("/bin/sh", new[] { "-c", "echo READY; sleep 30; echo AFTER-$?" }, 10);
        if (code != 128 + 2)
        {
            // 失败时把能查原因的信息都带上（只在真 Mac 上能看到）
            var diag = new StringBuilder();
            diag.AppendLine($"Ctrl+C 没有打断前台程序（退出码 {code?.ToString() ?? "超时"}）。输出：{text}");
            diag.AppendLine("--- 进程 / 终端：" + await RunAsync("/bin/sh", new[] { "-c",
                "ps -o pid,pgid,tpgid,sess,stat -p $$; ps -o sigignore= -p $$ 2>&1; ps -o sigmask= -p $$ 2>&1; stty -a; echo DONE" }));
            var perl = await InterruptAsync("/usr/bin/perl", new[] { "-MPOSIX", "-e",
                "POSIX::tcsetpgrp(0, getpgrp()) or print \"tcsetpgrp: $!\\n\"; exec @ARGV", "/bin/sh", "-c", "echo READY; sleep 30" }, 4);
            diag.AppendLine($"--- perl tcsetpgrp：{perl.Code?.ToString() ?? "超时"} {perl.Text}");
            var bash = await InterruptAsync("/bin/bash", new[] { "-c", "set -m; /usr/bin/true; set +m; echo READY; sleep 30" }, 4);
            diag.AppendLine($"--- bash set -m：{bash.Code?.ToString() ?? "超时"} {bash.Text}");
            Assert.Fail(diag.ToString());
        }
    }

    private static async Task<(int? Code, string Text)> InterruptAsync(string file, string[] args, int seconds)
    {
        if (!File.Exists(file))
        {
            return (null, "（没有 " + file + "）");
        }
        using var pty = Flyknit.Core.Terminal.UnixPty.Start(file, args, Path.GetTempPath(), 80, 24);
        var all = new StringBuilder();
        await ReadUntilAsync(pty, all, "READY", 5);
        // 打印 READY 之后 shell 还要起 sleep：子进程刚分出来、还没换成 sleep 的那一瞬间收到 Ctrl+C 可能躲过去
        // （CI 机器忙的时候碰到过）。所以和人一样，没停就每半秒再按一次；控制终端真没设好的话按多少次都没用
        var exit = pty.WaitForExitAsync(CancellationToken.None);
        var reading = ReadUntilAsync(pty, all, "\u0000never", seconds);
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!exit.IsCompleted && DateTime.UtcNow < deadline)
        {
            pty.Write("\x03");
            await Task.WhenAny(exit, Task.Delay(500));
        }
        return exit.IsCompleted ? (await exit, all.ToString()) : (null, all.ToString());
    }

    private static async Task<string> RunAsync(string file, string[] args)
    {
        using var pty = Flyknit.Core.Terminal.UnixPty.Start(file, args, Path.GetTempPath(), 80, 24);
        var all = new StringBuilder();
        return await ReadUntilAsync(pty, all, "DONE", 5);
    }

    [Fact]
    public async Task SignalsAreResetToDefault()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        // .NET 把 SIGPIPE 设成忽略了；子进程要恢复默认，否则 yes | head 里的 yes 会一直报写入错误而不是安静退出
        using var pty = Sh("yes | head -n 1 >/dev/null; echo \"PIPE=${PIPESTATUS:-x}\"; trap -p; echo DONE");
        var all = new StringBuilder();
        var text = await ReadUntilAsync(pty, all, "DONE");
        Assert.DoesNotContain("Broken pipe", text);
        Assert.DoesNotContain("trap -- '' PIPE", text);
        Assert.DoesNotContain("trap -- '' SIGPIPE", text);
    }

    [Fact]
    public async Task StartsInWorkingDirectoryWithSpaces()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var dir = Path.Combine(Path.GetTempPath(), "flyknit pty 'dir' " + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        try
        {
            using var pty = Sh("pwd; echo DONE", cwd: dir);
            var all = new StringBuilder();
            var text = await ReadUntilAsync(pty, all, "DONE");
            // Mac 的 /tmp、/var 是 /private 下的链接，只比最后一段
            Assert.Contains(Path.GetFileName(dir), text);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DisposeHangsUpWholeSession()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var pty = Sh("sleep 60 & echo CHILD=$!; wait");
        var all = new StringBuilder();
        var text = await ReadUntilAsync(pty, all, "\n", 10);
        text = await ReadUntilAsync(pty, all, "CHILD=", 10);
        await Task.Delay(300);
        var child = int.Parse(new string(all.ToString().Split("CHILD=")[1].TakeWhile(char.IsDigit).ToArray()));
        var exit = pty.WaitForExitAsync(CancellationToken.None);
        pty.Dispose();
        await exit.WaitAsync(TimeSpan.FromSeconds(10));
        // 后台的 sleep 也跟着结束（关终端 = 整个会话挂断）
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var alive = true;
        while (DateTime.UtcNow < deadline && (alive = Alive(child)))
        {
            await Task.Delay(100);
        }
        Assert.False(alive, "关掉终端后后台子进程还在");
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public void MissingProgramIsReported()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        Assert.Throws<FileNotFoundException>(() => Flyknit.Core.Terminal.UnixPty.Start("/no/such/shell", Array.Empty<string>(), "/", 80, 24));
        Assert.Throws<FileNotFoundException>(() => Flyknit.Core.Terminal.UnixPty.Start("relative-sh", Array.Empty<string>(), "/", 80, 24));
    }

    [Fact]
    public void EnvironmentGetsTermLangAndDropsBadEntries()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var env = Flyknit.Core.Terminal.UnixPty.BuildEnvironment(new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin:/bin",
            ["TERM"] = "dumb",
            ["A=B"] = "x",
            ["NUL"] = "a\0b",
            ["GONE"] = null,
            ["KEEP"] = "1",
        });
        Assert.Contains("TERM=xterm-256color", env);
        Assert.Contains("LANG=en_US.UTF-8", env);
        Assert.Contains("KEEP=1", env);
        Assert.DoesNotContain(env, e => e.StartsWith("A=B") || e.StartsWith("NUL=") || e.StartsWith("GONE="));
        Assert.Contains(env, e => e.StartsWith("PATH=") && e.EndsWith("/usr/bin:/bin"));
    }

    /// <summary>员工自己的终端：不换假的，真的开登录 shell，敲命令能看到输出，关掉后发 pty.exit。</summary>
    [Fact]
    public async Task UserTerminalOpensRealLoginShell()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var events = new System.Collections.Concurrent.ConcurrentQueue<System.Text.Json.JsonElement>();
        using var feature = new UserTerminalFeature(_ => Path.GetTempPath(), () => true,
            e => events.Enqueue(System.Text.Json.JsonSerializer.SerializeToElement(e)), _ => { });
        var opened = System.Text.Json.JsonSerializer.SerializeToElement(feature.Open("c1", 100, 30));
        Assert.True(opened.GetProperty("ok").GetBoolean(), opened.ToString());
        var id = opened.GetProperty("id").GetString()!;
        Assert.Equal(Path.GetFileName(Flyknit.Core.Terminal.UnixPty.DefaultShell()) + " 1", opened.GetProperty("title").GetString());

        feature.Write(id, "echo flyknit-$((6*7))\r");
        var text = new StringBuilder();
        for (var i = 0; i < 200 && !text.ToString().Contains("flyknit-42"); i++)
        {
            while (events.TryDequeue(out var e))
            {
                if (e.GetProperty("type").GetString() == "pty.output")
                {
                    text.Append(e.GetProperty("data").GetString());
                }
            }
            await Task.Delay(50);
        }
        Assert.Contains("flyknit-42", text.ToString());

        feature.Write(id, "exit 3\r");
        var exited = false;
        for (var i = 0; i < 200 && !exited; i++)
        {
            while (events.TryDequeue(out var e))
            {
                if (e.GetProperty("type").GetString() == "pty.exit")
                {
                    exited = true;
                    Assert.Equal(3, e.GetProperty("exitCode").GetInt32());
                }
            }
            await Task.Delay(50);
        }
        Assert.True(exited, "shell 退出后没有发 pty.exit");
    }
}
