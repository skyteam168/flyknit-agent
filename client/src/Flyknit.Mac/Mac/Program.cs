using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Services;
using Flyknit.Core.Agent;
using Flyknit.Core.Notices;

namespace Flyknit.Client.Mac;

/// <summary>
/// Mac 版入口。顺序和 Windows 的 App.StartAsync 一样：读设置 → 没登录先登录 → AgentHost → 主窗口 → 后台服务。
/// Windows 才有的东西（悬浮球、托盘、全局热键、资源管理器右键菜单、WebView2 预热）这里没有。
/// </summary>
public static class Program
{
    private static int _activeRuns;

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("未处理的异常", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Warn("未观察到的任务异常", e.Exception);
            e.SetObserved();
        };

        // 单实例：同一个账号再打开一次直接退出（macOS 从程序坞点图标本来也只会激活已在运行的那个）
        using var mutex = new Mutex(true, "FlyknitBuddy.Mac.SingleInstance", out var first);
        if (!first)
        {
            Log.Info("已经在运行，退出");
            return 0;
        }

        // 从访达打开的程序 PATH 太短（没有 Homebrew、nvm）：在后台问员工的登录 shell 要 PATH，
        // 和登录窗口同时进行，建 AgentHost（会起连接器、语言服务）之前等它，最多 5 秒
        var loginPath = Flyknit.Core.Platform.LoginShellPath.ApplyAsync(TimeSpan.FromSeconds(4));

        var settings = AppSettings.Load();
        NativeStrings.Language = settings.ResolveUiLanguage();
        if (Environment.GetEnvironmentVariable("FLYKNIT_MAC_SELFTEST") == "1" && !settings.IsRegistered)
        {
            // CI 自检：不登录，直接用一个连不上的假服务器把主窗口开起来（令牌是假的，服务端什么也不会给）
            settings.ServerUrl = "http://127.0.0.1:9";
            settings.DeviceToken = "selftest";
        }
        if (!settings.IsRegistered && !new MacLogin(settings).Run())
        {
            Log.Info("没有登录，退出");
            return 0;
        }

        var relaunch = false;
        try
        {
            if (loginPath.Wait(TimeSpan.FromSeconds(5)))
            {
                Log.Info($"PATH 已合并登录 shell 的设置（{loginPath.Result.Split(':').Length} 个目录）");
            }
            else
            {
                Log.Warn("登录 shell 太久没回 PATH，先用系统的");
            }
        }
        catch (AggregateException ex)
        {
            Log.Warn("读取登录 shell 的 PATH 失败", ex.InnerException);
        }
        // 一行写清这台 Mac 认到了什么：员工反馈「找不到麦克风」「没有语音按钮」时先看这一行
        _ = Task.Run(() =>
        {
            try
            {
                var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";
                var mic = Flyknit.Client.Services.Audio.WaveInRecorder.HasDevice();
                var micPermission = Flyknit.Client.Services.Audio.WaveInRecorder.Permission();
                var system = Flyknit.Client.Services.Audio.LoopbackAudioSource.TryCreate() is not null;
                var ax = Flyknit.Client.Services.MacDesktopDriver.Trusted();
                Log.Info($"启动：版本 {version}，macOS {Environment.OSVersion.Version}，{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}，" +
                         $"麦克风设备={mic} 权限={micPermission}（3=允许），录电脑声音={system}，辅助功能={ax}");
            }
            catch (Exception ex)
            {
                Log.Warn("启动诊断失败", ex);
            }
        });
        var host = new AgentHost(settings);
        var main = new MacMainWindow(host, settings);
        var bridge = main.Bridge;
        var notifications = new NotificationService();

        host.SkillsChanged += () => bridge.Post(new { type = "skills.changed" });
        host.Experts.Changed += () => bridge.Post(new { type = "experts.changed" });
        host.Mcp.Changed += id => bridge.Post(new { type = "mcp.changed", id, vendor = host.Mcp.Get(id) });
        host.ActiveRunsChanged += count => Interlocked.Exchange(ref _activeRuns, count);
        host.ExitRequested += main.Quit;
        host.LogoutRequested += () =>
        {
            // 清掉令牌再重开：新进程看到「未登录」就先出登录窗口
            settings.DeviceToken = "";
            settings.Save();
            relaunch = true;
            main.Quit();
        };
        host.ReregistrationRequired += () =>
        {
            settings.DeviceToken = "";
            settings.Save();
            relaunch = true;
            main.Quit();
        };
        host.VoiceWakeRequested += main.ShowAndFocus;
        host.DemoMainWindowRequested += show =>
        {
            if (show)
            {
                main.ShowAndFocus();
            }
        };
        host.PrNotice += (title, body, _) => Notify(settings, notifications, title, body);
        host.WatchdogNotice += (title, body, _) => Notify(settings, notifications, title, body);
        host.RunFinished += info =>
        {
            if (info.StopReason == AgentStopReason.Completed)
            {
                host.Sounds.Play(SoundCue.Done);
            }
            else if (info.StopReason is null)
            {
                host.Sounds.Play(SoundCue.Failed);
            }
            else if (info.StopReason != AgentStopReason.Cancelled)
            {
                host.Sounds.Play(SoundCue.Attention);
            }
            if (settings.EnableNotifications && info.StopReason != AgentStopReason.Cancelled)
            {
                notifications.ShowFinished(info);
            }
        };
        bridge.ConfirmRequested += pending =>
        {
            host.Sounds.Play(SoundCue.Attention);
            if (settings.EnableNotifications)
            {
                notifications.ShowConfirm(pending);
            }
        };

        // 还有任务在跑时关窗：问一句，免得误关把任务打断
        main.ConfirmClose = () => Volatile.Read(ref _activeRuns) == 0 || relaunch
            || main.Ask(NativeStrings.T("ball.exitBusy").Replace("{n}", _activeRuns.ToString()));

        var noticeWatcher = new NoticeWatcher(notifications, action => main.Dispatcher.BeginInvoke(action));
        noticeWatcher.Start();
        var instructions = new InstructionPoller(host, (title, body) => Notify(settings, notifications, title, body));
        var channels = new ChannelRelay(host, (title, body) => Notify(settings, notifications, title, body));
        _ = Task.Run(async () =>
        {
            try
            {
                await host.InitializeAsync();
                instructions.Start();
                channels.Start();
            }
            catch (Exception ex)
            {
                Log.Error("启动后台服务失败", ex);
            }
        });

        main.BackgroundNotice = text => notifications.ShowNotice("FlyknitBuddy", text);
        // 开会提醒（默认关，员工在录音纪要页打开）：Mac 的通知点了回不到程序，所以文字说「打开录音纪要」
        var meetingReminder = new MeetingReminderWatcher(() => host.Meetings?.Active ?? false, app =>
        {
            if (host.Meetings?.Active != true)
            {
                notifications.ShowNotice(NativeStrings.T("meeting.remind.title"),
                    string.Format(NativeStrings.T("meeting.remind.bodyMac"), app));
            }
        });
        meetingReminder.SetEnabled(host.MeetingReminderOn);
        host.MeetingReminderChanged += meetingReminder.SetEnabled;
        // 注销、关机：系统直接结束进程，先在这里把设置存好、后台服务停掉
        main.SystemQuit = () => Shutdown(settings, host, notifications, noticeWatcher, instructions, channels, meetingReminder);
        main.FinalQuit = () =>
        {
            // 下好了没装的（员工点过「稍后」）：退出时交给替换脚本，下次打开就是新版本。
            // 要马上重开的（注销登录之类）不装：新进程会从旧的 .app 起来，脚本这时换它会出错
            if (!relaunch)
            {
                try { host.Updater.ApplyOnExit(); }
                catch (Exception ex) { Log.Warn("退出时启动更新出错", ex); }
            }
            Shutdown(settings, host, notifications, noticeWatcher, instructions, channels, meetingReminder);
            if (relaunch)
            {
                Relaunch();
            }
        };
        if (Environment.GetEnvironmentVariable("FLYKNIT_MAC_SELFTEST") == "1")
        {
            MacSelfTest.Attach(main);
        }

        main.Run(silent: Array.IndexOf(args, "--silent") >= 0); // 阻塞到真的退出

        // 一般走不到这里（退出时 AppKit 直接结束进程，收尾在 FinalQuit 里做过了）；兜底再收一次，重复调用无害
        Shutdown(settings, host, notifications, noticeWatcher, instructions, channels, meetingReminder);
        return 0;
    }

    private static void Notify(AppSettings settings, NotificationService notifications, string title, string body)
    {
        if (settings.EnableNotifications)
        {
            notifications.ShowNotice(title, body);
        }
    }

    private static int _shutDown;

    private static void Shutdown(AppSettings settings, AgentHost host, NotificationService notifications, params IDisposable[] services)
    {
        if (Interlocked.Exchange(ref _shutDown, 1) == 1)
        {
            return;
        }
        // 兜底：后面任何一步卡住，最多再等 3 秒就结束进程（和 Windows 版一样）
        new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(3));
            try { Log.Warn("退出 3 秒后进程还在，强制结束"); } catch (Exception) { /* 尽力而为 */ }
            Environment.Exit(0);
        }) { IsBackground = true, Name = "Flyknit exit watchdog" }.Start();

        try { settings.Save(); } catch (Exception ex) { Log.Warn("退出时保存设置出错", ex); }
        try { notifications.ClearAll(); } catch (Exception) { /* 尽力而为 */ }
        foreach (var service in services)
        {
            var started = Stopwatch.StartNew();
            try { service.Dispose(); } catch (Exception) { /* 尽力而为 */ }
            if (started.ElapsedMilliseconds > 300)
            {
                Log.Info($"退出时停 {service.GetType().Name} 用了 {started.ElapsedMilliseconds} ms");
            }
        }
        if (!Task.Run(() =>
            {
                try { host.Dispose(); }
                catch (Exception ex) { Log.Warn("退出时停止后台服务出错", ex); }
            }).Wait(TimeSpan.FromSeconds(1.5)))
        {
            Log.Warn("退出时后台服务未在 1.5 秒内停完，交给看门狗强杀");
        }
    }

    private static void Relaunch()
    {
        try
        {
            if (Environment.ProcessPath is { } exe)
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("重新启动失败", ex);
        }
    }
}
