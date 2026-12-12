using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Gateway;
using Flyknit.Core.Platform;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版自动更新（Windows 版在 Flyknit.Client/Services/UpdateService.cs，对外一样，界面不用改）。
///
/// 服务端按系统分开发：Mac 只问自己芯片的包（macos-arm64 / macos-x64），回来的包不是这个系统的就当没有更新
/// （老服务端不分系统、不回 platform，Mac 版就不更新，免得把 Windows 包下下来）。
///
/// 和 Windows 一样下载和安装分开：后台下好、核对 sha256、用系统的 ditto 解开（保留可执行权限和签名），
/// 再核对包里是 FlyknitBuddy.app、版本号对、签名完整（codesign --verify），然后挂「重启升级」。
/// 员工点「重启升级」或者退出程序时，交给一个小脚本：等本程序退出 → 旧的 .app 挪到一边 → 新的放进去
/// （放不进去就把旧的挪回来）→ 需要时重新打开。脚本参数逐个传，不拼字符串。
///
/// 装不上的情况先探：.app 所在的文件夹（一般是「应用程序」）当前账号写不进去，就显示「需要 IT 协助」。
/// 自己下载的文件没有「来自网络」的标记，替换后 Gatekeeper 不会再拦；但临时签名每个版本都不一样，
/// 辅助功能、屏幕录制这类授权可能要员工重新打开一次（docs/macos.md）。
/// </summary>
public sealed class UpdateService : IDisposable
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private const string BundleId = "com.flyknit.buddy";

    private readonly FlyknitServerClient _server;
    private readonly string _currentVersion;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task? _loop;

    public UpdateState State { get; private set; } = UpdateState.Idle;

    public event Action<UpdateState>? Changed;

    public UpdateService(FlyknitServerClient server, string currentVersion)
    {
        _server = server;
        _currentVersion = currentVersion;
    }

    /// <summary>这一份程序的芯片：问服务端要哪个包。按程序本身的架构算（Apple 芯片上用 Rosetta 跑 Intel 版的，还给 Intel 包）。</summary>
    public static string Platform => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "macos-arm64" : "macos-x64";

    /// <summary>正在跑的 FlyknitBuddy.app；不是从 .app 里跑的（开发时直接运行）返回 null，这时不自动更新。</summary>
    public static string? AppBundle
    {
        get
        {
            var exe = Environment.ProcessPath;
            var macos = exe is null ? null : Path.GetDirectoryName(exe);
            var contents = macos is null ? null : Path.GetDirectoryName(macos);
            var app = contents is null ? null : Path.GetDirectoryName(contents);
            return app is not null && app.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(macos) == "MacOS" && Path.GetFileName(contents) == "Contents" ? app : null;
        }
    }

    /// <summary>要被替换的位置（.app 本身）。界面「需要 IT 协助」时显示它。</summary>
    public static string InstallDirectory => AppBundle ?? AppContext.BaseDirectory.TrimEnd('/');

    /// <summary>Mac 没有运维代理。</summary>
    public static bool Managed => false;

    private static string StagingRoot => Path.Combine(AppPaths.Root, "updates-mac");
    private static string ScriptLog => Path.Combine(AppPaths.Logs, "update.log");

    public void Start()
    {
        RemoveWindowsLeftovers();
        if (AppBundle is null)
        {
            Log.Info("自动更新：不是从 FlyknitBuddy.app 里运行的，不检查更新");
            return;
        }
        // 上次下好没装（程序被强制退出之类）：还是这个版本以上就继续挂着「重启升级」，装好了就清掉
        if (Staged.Read() is { } staged)
        {
            if (IsNewer(staged.Version, _currentVersion) && Directory.Exists(staged.App))
            {
                Publish(new UpdateState(UpdateStage.Ready, staged.Version, staged.Notes, 1, ""));
            }
            else
            {
                Staged.Clear();
                Cleanup(StagingRoot);
            }
        }
        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(FirstDelay, ct);
            while (!ct.IsCancellationRequested)
            {
                await CheckAsync(ct);
                await Task.Delay(Interval, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("检查更新的循环退出了", ex);
        }
    }

    public static bool IsNewer(string candidate, string current)
    {
        static Version? Parse(string v) => Version.TryParse(v.Split('-', '+')[0].Trim().TrimStart('v', 'V'), out var r) ? r : null;
        var (a, b) = (Parse(candidate), Parse(current));
        return a is not null && b is not null && a > b;
    }

    /// <summary>后台查一次：有新版本就下好、核对、解开，状态置为 Ready。</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        if (State.Stage is UpdateStage.Downloading or UpdateStage.Ready || !await _gate.WaitAsync(0, ct))
        {
            return;
        }
        try
        {
            if (await FindAsync(ct) is { } update)
            {
                await DownloadAsync(update, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("检查更新失败：" + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>设置里「检查更新」。</summary>
    public async Task<UpdateCheckResult> CheckNowAsync(CancellationToken ct)
    {
        if (AppBundle is null)
        {
            return new UpdateCheckResult(UpdateCheckOutcome.Manual, _currentVersion, "");
        }
        if (Known() is { } known)
        {
            return known;
        }
        await _gate.WaitAsync(ct);
        var handedOff = false;
        try
        {
            if (Known() is { } after)
            {
                return after;
            }
            var update = await FindAsync(ct);
            if (update is null)
            {
                return new UpdateCheckResult(UpdateCheckOutcome.UpToDate, _currentVersion, "");
            }
            Publish(new UpdateState(UpdateStage.Downloading, update.Version, update.Notes, 0, ""));
            handedOff = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await DownloadAsync(update, _cts.Token);
                }
                finally
                {
                    _gate.Release();
                }
            });
            return new UpdateCheckResult(UpdateCheckOutcome.Downloading, update.Version, "");
        }
        catch (Exception ex)
        {
            Log.Warn("手动检查更新失败", ex);
            return new UpdateCheckResult(UpdateCheckOutcome.Failed, "", ex is OperationCanceledException ? "timeout" : ex.Message);
        }
        finally
        {
            if (!handedOff)
            {
                _gate.Release();
            }
        }
    }

    private UpdateCheckResult? Known() => State.Stage switch
    {
        UpdateStage.Downloading => new UpdateCheckResult(UpdateCheckOutcome.Downloading, State.Version, ""),
        UpdateStage.Ready => new UpdateCheckResult(UpdateCheckOutcome.Ready, State.Version, ""),
        UpdateStage.NeedsIt => new UpdateCheckResult(UpdateCheckOutcome.NeedsIt, State.Version, State.Message),
        _ => null,
    };

    /// <summary>问服务端；只认这个系统、比现在新的包。</summary>
    private async Task<ClientUpdate?> FindAsync(CancellationToken ct)
    {
        var update = await _server.CheckUpdateAsync(_currentVersion, ct, Platform);
        if (!update.Available || update.Version.Length == 0)
        {
            return null;
        }
        if (!string.Equals(update.Platform, Platform, StringComparison.Ordinal))
        {
            // 老服务端不分系统（回的是 Windows 包）：不下
            Log.Info($"服务端给的新版本 {update.Version} 不是 {Platform} 的包（{(update.Platform.Length == 0 ? "服务端没说" : update.Platform)}），不下载");
            return null;
        }
        if (!IsNewer(update.Version, _currentVersion))
        {
            return null;
        }
        Log.Info($"发现新版本 {update.Version}（当前 {_currentVersion}，{Platform}）");
        return update;
    }

    private async Task DownloadAsync(ClientUpdate update, CancellationToken ct)
    {
        var dir = Path.Combine(StagingRoot, update.Version);
        try
        {
            Cleanup(StagingRoot);
            Directory.CreateDirectory(dir);
            var zip = Path.Combine(dir, "update.zip");
            Publish(new UpdateState(UpdateStage.Downloading, update.Version, update.Notes, 0, ""));
            await _server.DownloadUpdateAsync(update.Version, zip,
                p => Publish(new UpdateState(UpdateStage.Downloading, update.Version, update.Notes, p, "")), ct, Platform);

            var actual = Sha256Of(zip);
            if (!string.Equals(actual, update.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // 对不上就当没发生过：宁可停在旧版本，也不能换上来路不明的程序
                Log.Warn($"安装包校验不通过：期望 {Short(update.Sha256)}，实际 {Short(actual)}");
                Cleanup(dir);
                Publish(UpdateState.Idle);
                return;
            }
            var unpacked = Path.Combine(dir, "unpacked");
            // ditto 解开：保留可执行权限、符号链接和签名（.NET 的 ZipFile 会把可执行权限丢掉）
            Run("/usr/bin/ditto", ct, "-x", "-k", zip, unpacked);
            File.Delete(zip);
            var app = FindApp(unpacked);
            if (app is null || Verify(app, update.Version, ct) is { } bad)
            {
                Log.Warn($"新版本 {update.Version} 的包不对：{(app is null ? "里面没有 FlyknitBuddy.app" : Verify(app, update.Version, ct))}");
                Cleanup(dir);
                Publish(UpdateState.Idle);
                return;
            }
            if (!CanReplace())
            {
                Log.Warn($"{InstallDirectory} 所在的文件夹当前账号写不进去，这台 Mac 装不了更新");
                Publish(new UpdateState(UpdateStage.NeedsIt, update.Version, update.Notes, 1, InstallDirectory));
                return;
            }
            Staged.Write(new Staged(update.Version, update.Notes, app));
            Publish(new UpdateState(UpdateStage.Ready, update.Version, update.Notes, 1, ""));
            Log.Info($"新版本 {update.Version} 已就绪，等待重启安装");
        }
        catch (Exception ex)
        {
            Log.Warn($"下载 {update.Version} 失败", ex);
            Cleanup(dir);
            Publish(UpdateState.Idle);
        }
    }

    /// <summary>解开的目录里的 FlyknitBuddy.app（根上，或套了一层文件夹）。</summary>
    public static string? FindApp(string unpacked)
    {
        var direct = Path.Combine(unpacked, "FlyknitBuddy.app");
        if (Directory.Exists(direct))
        {
            return direct;
        }
        foreach (var sub in Directory.GetDirectories(unpacked))
        {
            var nested = Path.Combine(sub, "FlyknitBuddy.app");
            if (Directory.Exists(nested))
            {
                return nested;
            }
        }
        return null;
    }

    /// <summary>包里的程序对不对：是本程序（Bundle ID）、版本号和服务端说的一样、签名完整。对返回 null，不对返回原因。</summary>
    public static string? Verify(string app, string version, CancellationToken ct)
    {
        var plist = Path.Combine(app, "Contents", "Info.plist");
        if (!File.Exists(plist) || !File.Exists(Path.Combine(app, "Contents", "MacOS", "FlyknitBuddy")))
        {
            return "缺 Info.plist 或主程序";
        }
        var id = Run("/usr/bin/plutil", ct, "-extract", "CFBundleIdentifier", "raw", "-o", "-", plist).Trim();
        if (id != BundleId)
        {
            return $"Bundle ID 是 {id}";
        }
        var built = Run("/usr/bin/plutil", ct, "-extract", "CFBundleShortVersionString", "raw", "-o", "-", plist).Trim();
        if (!string.Equals(built.TrimStart('v', 'V'), version.TrimStart('v', 'V'), StringComparison.Ordinal))
        {
            return $"程序里的版本号是 {built}，服务端说的是 {version}";
        }
        try
        {
            Run("/usr/bin/codesign", ct, "--verify", "--deep", "--strict", app);
        }
        catch (InvalidOperationException ex)
        {
            return "签名校验不通过：" + ex.Message;
        }
        return null;
    }

    /// <summary>当前账号能不能把 .app 换掉：要能在它所在的文件夹里建、删东西，也要能改 .app 本身。</summary>
    private static bool CanReplace()
    {
        var app = AppBundle;
        var parent = app is null ? null : Path.GetDirectoryName(app);
        if (app is null || parent is null)
        {
            return false;
        }
        try
        {
            var probe = Path.Combine(parent, $".flyknit-write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            var inner = Path.Combine(app, "Contents", $".flyknit-write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(inner, "");
            File.Delete(inner);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>立刻装：起替换脚本（会重新打开程序），调用方接着让程序退出。</summary>
    public bool ApplyNow() => Launch(relaunch: true);

    /// <summary>退出时装（员工点了「稍后」）：退出后悄悄换上，下次打开就是新版本。</summary>
    public bool ApplyOnExit() => State.Stage == UpdateStage.Ready && Launch(relaunch: false);

    private bool Launch(bool relaunch)
    {
        var staged = Staged.Read();
        var target = AppBundle;
        if (staged is null || target is null || !Directory.Exists(staged.App))
        {
            return false;
        }
        try
        {
            var started = StartReplace(Environment.ProcessId, staged.App, target, relaunch, ScriptLog, StagingRoot);
            if (started)
            {
                Staged.Clear();
                Log.Info($"已交给替换脚本，程序退出后装上 {staged.Version}");
            }
            return started;
        }
        catch (Exception ex)
        {
            Log.Warn("启动替换脚本失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 等 pid 退出后把 target（旧 .app）换成 source（新 .app），最后删掉 cleanup（下载目录）。脚本放在临时目录，参数逐个传。
    /// 公开出来给自检用（拿一个马上退出的进程和两个假的 .app 走一遍）。
    /// </summary>
    public static bool StartReplace(int pid, string source, string target, bool relaunch, string log, string cleanup)
    {
        var script = Path.Combine(Path.GetTempPath(), $"flyknit-update-{Guid.NewGuid():N}.sh");
        File.WriteAllText(script, ReplaceScript);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() };
        foreach (var a in new[] { script, pid.ToString(), source, target, relaunch ? "1" : "0", log, cleanup })
        {
            info.ArgumentList.Add(a);
        }
        using var process = Process.Start(info);
        return process is not null;
    }

    // 旧的挪到旁边（同一个文件夹里改名，不跨盘）→ 新的放进去（同一个盘直接挪，不行就拷）→ 失败把旧的挪回来。
    // 去掉「来自网络」的标记（自己下的本来没有，保险起见）；最后删掉临时文件和自己。
    private const string ReplaceScript = """
        #!/bin/sh
        pid="$1"; src="$2"; target="$3"; relaunch="$4"; log="$5"; cleanup="$6"
        exec >>"$log" 2>&1
        echo "$(date '+%F %T') 准备替换 $target"
        i=0
        while kill -0 "$pid" 2>/dev/null; do
          sleep 0.5; i=$((i + 1))
          if [ "$i" -gt 240 ]; then echo "旧程序 2 分钟没退出，不替换"; rm -f "$0"; exit 1; fi
        done
        backup="$target.flyknit-old"
        rm -rf "$backup"
        if ! mv "$target" "$backup"; then echo "挪不走旧版本，不替换"; rm -f "$0"; exit 1; fi
        if mv "$src" "$target" 2>/dev/null || ditto "$src" "$target"; then
          xattr -dr com.apple.quarantine "$target" 2>/dev/null
          rm -rf "$backup"
          echo "$(date '+%F %T') 替换完成"
        else
          rm -rf "$target"; mv "$backup" "$target"
          echo "$(date '+%F %T') 放新版本失败，已恢复旧版本"
        fi
        if [ -n "$cleanup" ]; then rm -rf "$cleanup"; fi
        if [ "$relaunch" = "1" ]; then /usr/bin/open "$target"; fi
        rm -f "$0"
        """;

    /// <summary>修好以前（Mac 版曾经去下 Windows 包）留下的文件：Windows 的下载目录和待安装记录。</summary>
    private static void RemoveWindowsLeftovers()
    {
        try
        {
            Cleanup(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flyknit", "updates"));
            var pending = Path.Combine(AppPaths.Root, "pending-update.json");
            if (File.Exists(pending))
            {
                File.Delete(pending);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("删除以前下载的 Windows 更新包失败", ex);
        }
    }

    private static string Run(string file, CancellationToken ct, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{file} 起不来");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        process.WaitForExitAsync(ct).GetAwaiter().GetResult();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(file)} 退出码 {process.ExitCode}：{error.GetAwaiter().GetResult().Trim()}");
        }
        return output.GetAwaiter().GetResult();
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    private static void Cleanup(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception)
        {
            // 清理失败不影响下一次
        }
    }

    private void Publish(UpdateState state)
    {
        State = state;
        Changed?.Invoke(state);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _gate.Dispose();
    }

    /// <summary>下好但还没装的那一份（程序退出后还要用，存在磁盘上）。</summary>
    private sealed record Staged(string Version, string Notes, string App)
    {
        private static string File_ => Path.Combine(AppPaths.Root, "pending-mac-update.json");

        public static void Write(Staged staged)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Root);
                File.WriteAllText(File_, JsonSerializer.Serialize(staged));
            }
            catch (Exception ex)
            {
                Log.Warn("记录待安装版本失败", ex);
            }
        }

        public static Staged? Read()
        {
            try
            {
                return File.Exists(File_) ? JsonSerializer.Deserialize<Staged>(File.ReadAllText(File_)) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static void Clear()
        {
            try
            {
                File.Delete(File_);
            }
            catch (Exception)
            {
            }
        }
    }
}
