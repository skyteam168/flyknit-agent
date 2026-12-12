using System.Collections;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Flyknit.Core.Terminal;

/// <summary>
/// Mac（以及 Linux，单测用）上的伪终端：和 Windows 的 <see cref="PseudoConsole"/> 一样，起一个真正的交互式 shell，
/// 输出是 VT 序列（界面用 xterm.js 画），输入原样写回去。Mac 的「终端」、VS Code 用的也是这套系统接口。
///
/// 为什么不用 forkpty：.NET 进程是多线程的，fork 之后子进程里还要回到托管代码才能 exec，
/// 碰上那一刻别的线程正好要做垃圾回收，子进程就永远卡住（终端一片空白）。所以这里用 posix_spawn，子进程里不跑我们的代码：
/// - 自己开好伪终端（posix_openpt），从端接到子进程的标准输入输出；
/// - 子进程新建会话（POSIX_SPAWN_SETSID），信号处理恢复默认、信号屏蔽清空（.NET 把 SIGPIPE 设成了忽略，不恢复的话
///   `yes | head` 这类命令会报错而不是正常结束）；
/// - 新会话还没有「控制终端」，没有它 Ctrl+C、后台任务（job control）都不灵。posix_spawn 设不了，
///   所以先跑 /bin/sh 把从端重新打开一次（会话首进程打开终端时系统自动把它设成控制终端），再 exec 真正的程序。
///
/// 这是员工自己的终端（或者 AI 已经确认过的后台命令）：这里不做命令审核，审核在调用方。
/// </summary>
[SupportedOSPlatform("macos")]
[SupportedOSPlatform("linux")]
public sealed class UnixPty : ITerminalSession
{
    private readonly SafeFileHandle _master;
    private readonly FileStream _read;
    private readonly FileStream _write;
    private readonly object _gate = new();
    private readonly Task<int> _exit;
    private bool _disposed;

    public int ProcessId { get; }

    private UnixPty(int master, int pid)
    {
        _master = new SafeFileHandle(master, ownsHandle: true);
        // 读和写分开两个句柄：同一个 FileStream 不能一边读一边写
        var writeFd = dup(master);
        if (writeFd < 0)
        {
            _master.Dispose();
            throw new IOException("复制终端句柄失败（" + Marshal.GetLastPInvokeError() + "）");
        }
        _read = new FileStream(_master, FileAccess.Read, 1, false);
        _write = new FileStream(new SafeFileHandle(writeFd, ownsHandle: true), FileAccess.Write, 1, false);
        ProcessId = pid;
        // 等子进程结束用单独的线程阻塞在 waitpid 上（.NET 只回收自己用 Process 启动的子进程，不会抢走这个）
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = new Thread(() => exited.TrySetResult(Wait(pid))) { IsBackground = true, Name = "pty-wait" };
        waiter.Start();
        _exit = exited.Task;
    }

    /// <summary>
    /// 在伪终端里启动 <paramref name="file"/>（绝对路径）。<paramref name="environment"/> 为空时用本程序的环境变量。
    /// 环境里会补上 TERM（xterm-256color），没有 LANG 时补 en_US.UTF-8（从访达打开的程序没有，中文会乱）。
    /// </summary>
    public static UnixPty Start(string file, IReadOnlyList<string> args, string workingDirectory, short cols, short rows,
        IEnumerable<KeyValuePair<string, string?>>? environment = null)
    {
        if (!Path.IsPathRooted(file) || !File.Exists(file))
        {
            throw new FileNotFoundException("找不到要启动的程序：" + file);
        }
        var master = posix_openpt(O_RDWR | O_NOCTTY);
        if (master < 0)
        {
            throw new IOException("打开伪终端失败（" + Marshal.GetLastPInvokeError() + "）");
        }
        var slave = -1;
        try
        {
            if (grantpt(master) != 0 || unlockpt(master) != 0)
            {
                throw new IOException("设置伪终端失败（" + Marshal.GetLastPInvokeError() + "）");
            }
            var slavePath = SlaveName(master);
            slave = open(slavePath, O_RDWR | O_NOCTTY);
            if (slave < 0)
            {
                throw new IOException("打开伪终端从端失败（" + Marshal.GetLastPInvokeError() + "）");
            }
            SetSize(master, cols, rows);

            // /bin/sh 把从端当成标准输入重新打开一次，拿到控制终端，再换成真正的程序。
            // 参数都从 "$@" 传，命令本身不拼字符串（文件名里有空格、引号也不会出错）
            var argv = new List<string>
            {
                "/bin/sh", "-c", "exec 0<>\"$1\" 1>&0 2>&0 || exit 127; shift; cd \"$1\" 2>/dev/null; shift; exec \"$@\"",
                "flyknit-pty", slavePath, Directory.Exists(workingDirectory) ? workingDirectory : "/", file,
            };
            argv.AddRange(args);
            var pid = Spawn("/bin/sh", argv, BuildEnvironment(environment), master, slave);
            close(slave);
            slave = -1;
            return new UnixPty(master, pid);
        }
        catch
        {
            if (slave >= 0)
            {
                close(slave);
            }
            close(master);
            throw;
        }
    }

    /// <summary>员工的登录 shell：$SHELL（只认 /etc/shells 里登记的），没有就用 /bin/zsh（Mac 默认），再没有用 /bin/sh。</summary>
    public static string DefaultShell()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrEmpty(shell) && Path.IsPathRooted(shell) && File.Exists(shell) && Listed(shell))
        {
            return shell;
        }
        return File.Exists("/bin/zsh") ? "/bin/zsh" : "/bin/sh";

        static bool Listed(string path)
        {
            try
            {
                return File.ReadLines("/etc/shells").Any(l => l.Trim() == path);
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>要传给子进程的环境变量（KEY=VALUE）。</summary>
    internal static List<string> BuildEnvironment(IEnumerable<KeyValuePair<string, string?>>? environment)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (environment is null)
        {
            foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            {
                env[(string)e.Key] = e.Value as string ?? "";
            }
        }
        else
        {
            foreach (var (k, v) in environment)
            {
                if (v is not null)
                {
                    env[k] = v;
                }
            }
        }
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        if (!env.TryGetValue("LANG", out var lang) || lang.Length == 0)
        {
            env["LANG"] = "en_US.UTF-8";
        }
        // 从访达打开的程序 PATH 只有系统目录；登录 shell 会读 ~/.zprofile 补上，这里先放上 Homebrew 的两处，
        // 员工没配 .zprofile 也能找到 brew 装的程序
        var path = env.TryGetValue("PATH", out var p) && p.Length > 0 ? p : "/usr/bin:/bin:/usr/sbin:/sbin";
        foreach (var extra in new[] { "/usr/local/bin", "/opt/homebrew/bin" })
        {
            if (!path.Split(':').Contains(extra) && Directory.Exists(extra))
            {
                path = extra + ":" + path;
            }
        }
        env["PATH"] = path;
        return env.Where(kv => kv.Key.Length > 0 && !kv.Key.Contains('=') && !kv.Key.Contains('\0') && !kv.Value.Contains('\0'))
            .Select(kv => kv.Key + "=" + kv.Value).ToList();
    }

    /// <summary>读输出（VT 序列的 UTF-8 字节）。返回 0 表示程序退出、终端关了（Linux 上是抛 IOException）。</summary>
    public async Task<int> ReadAsync(byte[] buffer, CancellationToken ct)
    {
        try
        {
            return await _read.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Linux：从端全关了（程序退出）时 read 返回 EIO，当成读完
            return 0;
        }
    }

    public void Write(string text)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(text);
            _write.Write(bytes, 0, bytes.Length);
            _write.Flush();
        }
    }

    public void Resize(short cols, short rows)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                // 改了大小系统会给前台程序发 SIGWINCH，vim、top 之类跟着重画
                SetSize((int)_master.DangerousGetHandle(), cols, rows);
            }
        }
    }

    /// <summary>等程序退出，返回退出码（被信号杀掉的是 128+信号，和 shell 的 $? 一样；拿不到时 -1）。</summary>
    public Task<int> WaitForExitAsync(CancellationToken ct) => _exit.WaitAsync(ct);

    /// <summary>关掉：给整个会话发 SIGHUP（和关掉终端窗口一样），两秒后还没退的强制结束；然后关句柄。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        if (!_exit.IsCompleted)
        {
            kill(-ProcessId, SIGHUP); // 会话首进程的进程组号就是它的进程号
            kill(ProcessId, SIGHUP);
            var pid = ProcessId;
            var exit = _exit;
            _ = Task.Run(async () =>
            {
                if (await Task.WhenAny(exit, Task.Delay(2000)).ConfigureAwait(false) != exit)
                {
                    kill(-pid, SIGKILL);
                    kill(pid, SIGKILL);
                }
            });
        }
        _write.Dispose();
        _read.Dispose();
        _master.Dispose();
    }

    // ---------- 系统调用 ----------

    private static readonly bool Mac = OperatingSystem.IsMacOS();
    private static readonly object NameGate = new();

    private static int O_RDWR => 2;
    private static int O_NOCTTY => Mac ? 0x20000 : 0x100;
    private const int SIGHUP = 1;
    private const int SIGKILL = 9;
    private static int SIGSTOP => Mac ? 17 : 19;

    private static string SlaveName(int master)
    {
        // ptsname 用的是静态缓冲区，自己加锁
        lock (NameGate)
        {
            var p = ptsname(master);
            if (p == IntPtr.Zero)
            {
                throw new IOException("拿不到伪终端名字（" + Marshal.GetLastPInvokeError() + "）");
            }
            return Marshal.PtrToStringUTF8(p)!;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Rows;
        public ushort Cols;
        public ushort XPixel;
        public ushort YPixel;
    }

    private static void SetSize(int fd, short cols, short rows)
    {
        var ws = new WinSize { Rows = (ushort)Math.Max((short)1, rows), Cols = (ushort)Math.Max((short)1, cols) };
        if (Mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            // ioctl 是可变参数函数。Apple 芯片上可变参数一律放在栈上，而普通 P/Invoke 会把第三个参数放进寄存器，
            // ioctl 就读到垃圾。前八个参数占满寄存器，第九个才会落到栈上，正好是可变参数的位置
            ioctl_arm64(fd, TIOCSWINSZ, 0, 0, 0, 0, 0, 0, ref ws);
        }
        else
        {
            ioctl(fd, TIOCSWINSZ, ref ws);
        }
    }

    private static ulong TIOCSWINSZ => Mac ? 0x80087467UL : 0x5414UL;

    private static int Spawn(string path, IReadOnlyList<string> argv, IReadOnlyList<string> envp, int master, int slave)
    {
        var allocated = new List<IntPtr>();
        IntPtr Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s + "\0");
            var mem = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, mem, bytes.Length);
            allocated.Add(mem);
            return mem;
        }
        IntPtr Array(IReadOnlyList<string> items)
        {
            var mem = Marshal.AllocHGlobal(IntPtr.Size * (items.Count + 1));
            allocated.Add(mem);
            for (var i = 0; i < items.Count; i++)
            {
                Marshal.WriteIntPtr(mem, i * IntPtr.Size, Str(items[i]));
            }
            Marshal.WriteIntPtr(mem, items.Count * IntPtr.Size, IntPtr.Zero);
            return mem;
        }

        // posix_spawnattr_t / posix_spawn_file_actions_t：glibc 上是结构体（几百字节），Mac 上是一个指针。给足空间
        var attr = Marshal.AllocHGlobal(1024);
        var actions = Marshal.AllocHGlobal(1024);
        // sigset_t：glibc 128 字节，Mac 4 字节
        var empty = Marshal.AllocHGlobal(128);
        var defaults = Marshal.AllocHGlobal(128);
        var attrInit = false;
        var actionsInit = false;
        try
        {
            Marshal.Copy(new byte[128], 0, empty, 128);
            var def = new byte[128];
            // 1～31 号信号全部恢复默认处理（SIGKILL、SIGSTOP 改不了，不放进去）
            for (var sig = 1; sig <= 31; sig++)
            {
                if (sig != SIGKILL && sig != SIGSTOP)
                {
                    def[(sig - 1) / 8] |= (byte)(1 << ((sig - 1) % 8));
                }
            }
            Marshal.Copy(def, 0, defaults, 128);
            Check(posix_spawnattr_init(attr), "posix_spawnattr_init");
            attrInit = true;
            short flags = (short)(POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK | (Mac ? 0x0400 | 0x4000 : 0x80));
            // Mac：0x0400 = SETSID，0x4000 = CLOEXEC_DEFAULT（除了下面接上的 0/1/2，本程序的其他句柄都不带过去）；glibc：0x80 = SETSID
            Check(posix_spawnattr_setflags(attr, flags), "posix_spawnattr_setflags");
            Check(posix_spawnattr_setsigmask(attr, empty), "posix_spawnattr_setsigmask");
            Check(posix_spawnattr_setsigdefault(attr, defaults), "posix_spawnattr_setsigdefault");

            Check(posix_spawn_file_actions_init(actions), "posix_spawn_file_actions_init");
            actionsInit = true;
            Check(posix_spawn_file_actions_adddup2(actions, slave, 0), "adddup2");
            Check(posix_spawn_file_actions_adddup2(actions, slave, 1), "adddup2");
            Check(posix_spawn_file_actions_adddup2(actions, slave, 2), "adddup2");
            Check(posix_spawn_file_actions_addclose(actions, master), "addclose");
            Check(posix_spawn_file_actions_addclose(actions, slave), "addclose");

            var rc = posix_spawn(out var pid, Str(path), actions, attr, Array(argv), Array(envp));
            if (rc != 0)
            {
                throw new IOException($"启动终端程序失败（{rc}）");
            }
            return pid;
        }
        finally
        {
            if (actionsInit)
            {
                posix_spawn_file_actions_destroy(actions);
            }
            if (attrInit)
            {
                posix_spawnattr_destroy(attr);
            }
            Marshal.FreeHGlobal(attr);
            Marshal.FreeHGlobal(actions);
            Marshal.FreeHGlobal(empty);
            Marshal.FreeHGlobal(defaults);
            foreach (var mem in allocated)
            {
                Marshal.FreeHGlobal(mem);
            }
        }

        static void Check(int rc, string what)
        {
            if (rc != 0)
            {
                throw new IOException($"启动终端失败：{what}（{rc}）");
            }
        }
    }

    private static int Wait(int pid)
    {
        while (true)
        {
            var r = waitpid(pid, out var status, 0);
            if (r == pid)
            {
                var sig = status & 0x7f;
                return sig == 0 ? (status >> 8) & 0xff : 128 + sig;
            }
            if (r < 0 && Marshal.GetLastPInvokeError() == 4) // EINTR
            {
                continue;
            }
            return -1;
        }
    }

    private const int POSIX_SPAWN_SETSIGDEF = 0x04;
    private const int POSIX_SPAWN_SETSIGMASK = 0x08;

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_openpt(int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int grantpt(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int unlockpt(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr ptsname(int fd);

    // open 也是可变参数，但只在带 O_CREAT 时才读第三个参数，这里不带，两个参数照常传
    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int dup(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, ref WinSize arg);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_arm64(int fd, ulong request, long r2, long r3, long r4, long r5, long r6, long r7, ref WinSize arg);

    [DllImport("libc")]
    private static extern int posix_spawn(out int pid, IntPtr path, IntPtr fileActions, IntPtr attr, IntPtr argv, IntPtr envp);

    [DllImport("libc")]
    private static extern int posix_spawnattr_init(IntPtr attr);

    [DllImport("libc")]
    private static extern int posix_spawnattr_destroy(IntPtr attr);

    [DllImport("libc")]
    private static extern int posix_spawnattr_setflags(IntPtr attr, short flags);

    [DllImport("libc")]
    private static extern int posix_spawnattr_setsigmask(IntPtr attr, IntPtr sigset);

    [DllImport("libc")]
    private static extern int posix_spawnattr_setsigdefault(IntPtr attr, IntPtr sigset);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_init(IntPtr actions);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_destroy(IntPtr actions);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int fd, int newfd);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_addclose(IntPtr actions, int fd);
}
