using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// CI 自检（环境变量 FLYKNIT_MAC_SELFTEST=1）：在真 Mac 上把「关窗留后台」完整走一遍——
/// 菜单栏图标建成、点关闭按钮后窗口藏起来但程序还在、点菜单栏「打开」窗口回来；
/// 全局快捷键注册成功；Cmd+Q（[NSApp terminate:]）不直接退出，而是先问（自检里回答「不退出」，程序应该还在）——
/// 结果写进日志，然后退出。
/// CI 只看日志里有没有「Mac 自检通过」。员工电脑上不会设这个变量。
/// </summary>
internal static class MacSelfTest
{
    private static MacTranslatePopup? _direct;

    public static void Attach(MacMainWindow main) => main.Ready += () => _ = RunAsync(main);

    private static async Task RunAsync(MacMainWindow main)
    {
        var failures = new List<string>();
        Task OnMain(Action action)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            main.Dispatcher.BeginInvoke(() =>
            {
                try { action(); } catch (Exception ex) { failures.Add(ex.Message); }
                done.TrySetResult();
            });
            return done.Task;
        }
        void Check(bool ok, string what)
        {
            if (!ok)
            {
                failures.Add(what);
            }
        }

        await Task.Delay(TimeSpan.FromSeconds(5)); // 等界面加载
        await OnMain(() =>
        {
            Check(main.Keeper.Attached, "没找到主窗口");
            Check(main.StatusItem is not null, "菜单栏图标没建成");
            Check(main.Keeper.IsVisible, "启动后窗口不可见");
            Log.Info("自检：模拟点关闭按钮");
            main.Keeper.PerformClose();
        });
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await OnMain(() =>
        {
            Check(!main.Keeper.IsVisible, "点关闭后窗口还在");
            main.StatusItem?.Click(0); // 「打开 FlyknitBuddy」
        });
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await OnMain(() =>
        {
            Check(main.Keeper.IsVisible, "点菜单栏「打开」后窗口没回来");
            Check(main.HotKeyRegistered, "全局快捷键没注册上");
            Check(MacMenus.HasAction("copy:") && MacMenus.HasAction("paste:"), "菜单栏没有「编辑」菜单（⌘C / ⌘V 用不了）");
            Check(MacMenus.HasAction("terminate:"), "菜单栏没有「退出」");
            // 命令行 flyknit 跟着程序一起装在 .app 里（CI 另外通过链接真跑了一次 flyknit --version）
            Check(MacCliInstaller.Bundled, "程序里没带 flyknit 命令");
            Log.Info($"自检：flyknit 命令 程序里={MacCliInstaller.Bundled}，已链到 {MacCliInstaller.LinkPath}={MacCliInstaller.Installed}");
            // 界面快捷键不能被菜单栏先吃掉（Photino 自带浏览器那套 ⌘[ ⌘] ⌘R ⌘F）；⌘C / ⌘V 还在菜单里
            foreach (var key in new[] { "Meta+[", "Meta+]", "Meta+F", "Meta+R", "Meta+Backspace", "Meta+N", "Meta+K", "Meta+B", "Meta+L" })
            {
                if (MacMenus.WhoHasKey(key) is { } who)
                {
                    Check(false, $"菜单栏「{who}」占着界面快捷键 {key}");
                }
            }
            Check(MacMenus.WhoHasKey("Meta+C") is not null && MacMenus.WhoHasKey("Meta+V") is not null, "菜单栏里的 ⌘C / ⌘V 被误删了");
        });

        // 悬浮球：建成、显示、在屏幕上；收起主窗口后点它，主窗口回来；拖文件上去不出错；右键菜单有内容
        await OnMain(() =>
        {
            var ball = main.Ball;
            Check(ball is not null, "悬浮球没建成");
            if (ball is null)
            {
                return;
            }
            Check(ball.IsVisible, "悬浮球没显示");
            var f = ball.Frame;
            Check(f.Width > 0 && f.X > -10000 && f.Y > -10000, $"悬浮球位置不对（{f.X},{f.Y},{f.Width}x{f.Height}）");
            Check(ball.MenuCount >= 4, $"悬浮球右键菜单项太少（{ball.MenuCount}）");
            ball.SetState(1, 1, Array.Empty<RunSnapshot>()); // 转圈 + 琥珀色小点，不应出错
            ball.SetState(0, 0, Array.Empty<RunSnapshot>());
            main.Keeper.Hide();
        });
        await Task.Delay(TimeSpan.FromSeconds(1));
        await OnMain(() =>
        {
            Check(!main.Keeper.IsVisible, "收起主窗口失败");
            main.Ball?.Click();
        });
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await OnMain(() =>
        {
            Check(main.Keeper.IsVisible, "点悬浮球后主窗口没出来");
            var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "flyknit-selftest-drop.txt");
            System.IO.File.WriteAllText(file, "selftest");
            main.Ball?.Drop(new[] { file });
            Check(main.Keeper.IsVisible, "拖文件到悬浮球后主窗口不在");
        });

        // 悬浮球：鼠标停上去头像放大、移开还原；对话浮窗贴在悬浮球旁边，正常打开时还原原来的大小
        ObjC.NSRect mainFrame = default;
        await OnMain(() =>
        {
            var ball = main.Ball!;
            ball.Hover(true);
            Check(Math.Abs(ball.Scale - 1.08) < 1e-9, $"鼠标停上去悬浮球没放大（{ball.Scale}）");
            ball.Hover(false);
            Check(Math.Abs(ball.Scale - 1.0) < 1e-9, $"鼠标移开悬浮球没还原（{ball.Scale}）");
            mainFrame = ObjC.SendReturnRect(main.Keeper.Window, ObjC.Sel("frame"));
            main.ShowCompact();
        });
        await Task.Delay(TimeSpan.FromSeconds(1));
        await OnMain(() =>
        {
            var ball = main.Ball!.Frame;
            var f = ObjC.SendReturnRect(main.Keeper.Window, ObjC.Sel("frame"));
            Log.Info($"自检：对话浮窗 {f.X:0},{f.Y:0} {f.Width:0}x{f.Height:0}，悬浮球 {ball.X:0},{ball.Y:0}");
            Check(main.Compact && main.Keeper.IsVisible, "对话浮窗没打开");
            Check(f.Width <= 421 && f.Height <= 641, $"对话浮窗大小不对（{f.Width}x{f.Height}）");
            var gap = Math.Min(Math.Abs(f.X + f.Width - ball.X), Math.Abs(ball.X + ball.Width - f.X));
            Check(gap < 20, $"对话浮窗没贴在悬浮球旁边（差 {gap:0}）");
            main.ShowAndFocus();
        });
        await Task.Delay(TimeSpan.FromSeconds(1));
        await OnMain(() =>
        {
            var f = ObjC.SendReturnRect(main.Keeper.Window, ObjC.Sel("frame"));
            Check(!main.Compact, "正常打开后还在对话浮窗模式");
            // 原来铺满屏幕时算「放大」状态，还原时再放大一次，系统按可见区域定高，可能差几个点（CI 上 674 → 677）
            Check(Math.Abs(f.Width - mainFrame.Width) < 8 && Math.Abs(f.Height - mainFrame.Height) < 8,
                $"退出对话浮窗后大小没还原（{f.Width}x{f.Height}，原来 {mainFrame.Width}x{mainFrame.Height}）");
        });

        // 任务面板：两个假任务（只测界面，不连到真的任务），显示在悬浮球旁边；点「插话」展开输入框；任务没了自动收起
        await OnMain(() =>
        {
            main.Ball?.Hover(true);
            main.Ball?.Hover(false); // 没有任务时移进移出不应弹面板、不出错
            var panel = MacTaskPanel.TryCreate("system");
            Check(panel is not null, "任务面板没建成");
            if (panel is null || main.Ball is null)
            {
                return;
            }
            var now = DateTimeOffset.Now;
            panel.Update(new[]
            {
                new RunSnapshot("selftest-1", "整理本周报表", "正在读取 Excel", 2, 5, false, now.AddMinutes(-3), false),
                new RunSnapshot("selftest-2", "回复客户邮件", "", 0, 0, true, now.AddSeconds(-20), true),
            });
            panel.ShowNear(main.Ball.Frame);
            Check(panel.IsVisible, "任务面板没显示");
            Check(panel.RowCount == 2, $"任务面板任务块数不对（{panel.RowCount}）");
            panel.Press(0, "input");
            panel.Update(new[] { new RunSnapshot("selftest-2", "回复客户邮件", "", 0, 0, false, now.AddSeconds(-20), true) });
            Check(panel.RowCount == 1, $"任务结束后任务块没移除（{panel.RowCount}）");
            panel.Update(Array.Empty<RunSnapshot>());
            Check(!panel.IsVisible, "没有任务后任务面板没收起");
            Check(MacTaskPanel.StatusLine(new RunSnapshot("x", "t", "读文件", 2, 5, true, now.AddSeconds(-75), false), now).Contains("2/5 · 1:15 · 读文件"),
                "任务面板状态文字不对");
        });

        // 划词翻译：快捷键注册上；剪贴板拷下来再放回去内容不变；按热键的整条路走一遍（CI 上没有辅助功能权限，
        // 应该弹出浮窗并提示去允许）；直接给一段文字，浮窗去翻译（假服务器连不上，应该显示「连不上服务器」）
        await OnMain(() =>
        {
            Check(main.TranslateHotKeyRegistered, "划词翻译快捷键没注册上");
            Check(main.ScreenshotHotKeyRegistered, "截图提问快捷键没注册上");
            Check(main.MeetingHotKeyRegistered, "录音纪要快捷键没注册上");
            Check(main.VoiceHotKeyRegistered, "语音对话快捷键没注册上");
            // CI 机器没有截屏权限，只确认查权限不会崩（真框选要在员工的 Mac 上试）
            Log.Info($"自检：截屏权限 = {MacScreenCapture.HasAccess()}");
            // Keynote / Pages / Numbers：CI 机器一般没装，只记下有没有（真转换要在装了 iWork 的 Mac 上试）
            var iwork = Flyknit.Client.Services.MacIWorkConverter.CreateIfAvailable();
            Log.Info($"自检：iWork {(iwork is null ? "没装" : $"Keynote={iwork.IsInstalled(Flyknit.Core.Documents.IWorkApp.Keynote)} Pages={iwork.IsInstalled(Flyknit.Core.Documents.IWorkApp.Pages)} Numbers={iwork.IsInstalled(Flyknit.Core.Documents.IWorkApp.Numbers)}")}");
            // open_app：Mac 版注册上了，终端要确认、装好的「计算器」直接开（只判规则，不真打开）
            var openApp = main.Host.Tools.Get("open_app");
            Check(openApp is Flyknit.Client.Tools.MacOpenAppTool, "open_app 没注册 Mac 版");
            Check(Flyknit.Core.Security.MacLaunchRisk.ForApp("/System/Applications/Utilities/Terminal.app", null).Level == Flyknit.Core.Security.RiskLevel.Confirm, "打开终端没要求确认");
            var board = Native.ObjC.Send(Native.ObjC.Class("NSPasteboard"), Native.ObjC.Sel("generalPasteboard"));
            Native.ObjC.Send(board, Native.ObjC.Sel("clearContents"));
            Native.ObjC.Send(board, Native.ObjC.Sel("setString:forType:"), Native.ObjC.Str("flyknit-selftest-原来的内容"), Native.ObjC.Str("public.utf8-plain-text"));
            using var saved = MacSelection.Snapshot.Take();
            Native.ObjC.Send(board, Native.ObjC.Sel("clearContents"));
            Native.ObjC.Send(board, Native.ObjC.Sel("setString:forType:"), Native.ObjC.Str("别的"), Native.ObjC.Str("public.utf8-plain-text"));
            saved.Restore();
            var back = Native.ObjC.ToManaged(Native.ObjC.Send(board, Native.ObjC.Sel("stringForType:"), Native.ObjC.Str("public.utf8-plain-text")));
            Check(back == "flyknit-selftest-原来的内容", $"剪贴板放回去后内容变了（{back}）");
        });
        await main.TranslateSelectionAsync();
        await Task.Delay(TimeSpan.FromSeconds(1));
        await OnMain(() =>
        {
            var popup = main.TranslatePopup;
            Check(popup is { IsVisible: true }, "按划词翻译后浮窗没弹出来");
            if (popup is not null)
            {
                Log.Info($"自检：划词翻译浮窗状态「{popup.StatusText}」");
                popup.Close();
                Check(!popup.IsVisible, "划词翻译浮窗关不掉");
            }
            var direct = MacTranslatePopup.Open(main.Host.Server, main.Settings, NativeStrings.Language, main.Dispatcher.BeginInvoke,
                "Hello, this is a self test.", new Native.ObjC.NSPoint { X = 300, Y = 500 }, false, false, false);
            Check(direct is { IsVisible: true }, "划词翻译浮窗没显示");
            _direct = direct;
        });
        await Task.Delay(TimeSpan.FromSeconds(6.5)); // 网关连不上会重试两次（等 1 秒、3 秒）再报错
        await OnMain(() =>
        {
            if (_direct is { } popup)
            {
                Check(popup.StatusText == NativeStrings.T("sel.error.network"), $"连不上服务器时浮窗没说清楚（「{popup.StatusText}」）");
                Check(popup.SourceText == "Hello, this is a self test.", "浮窗原文不对");
                popup.Close();
            }
        });

        // 本机文件服务（资料库 / 媒体 / 通知图片）：起来了；令牌不对一律 404；媒体文件按范围读回 206；拖入文件的钩子装上了
        await CheckLocalFilesAsync(main, Check);
        await OnMain(() => Check(MacDrops.Installed, "拖入文件的钩子没装上（拖文件进聊天窗口拿不到路径）"));

        // PATH：合并了登录 shell 的设置，Homebrew 装了的话它的目录在里面（连接器的 npx、uvx 靠它找到）
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        Check(path.Split(':').Contains("/usr/bin"), "PATH 里没有 /usr/bin");
        if (Directory.Exists("/opt/homebrew/bin"))
        {
            Check(path.Split(':').Contains("/opt/homebrew/bin"), "装了 Homebrew 但 PATH 里没有 /opt/homebrew/bin");
        }

        // 文件放进剪贴板（资料库「复制」）：放上去读得回来，自检完把剪贴板原样放回去
        await OnMain(() =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "flyknit-clip-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(dir);
            var files = new[] { Path.Combine(dir, "报告 一.txt"), Path.Combine(dir, "b.png") };
            foreach (var f in files)
            {
                File.WriteAllText(f, "x");
            }
            using var saved = MacSelection.Snapshot.Take();
            try
            {
                Check(MacClipboard.SetFiles(files) == 2, "文件放不进剪贴板");
                var back = MacClipboard.ReadFiles().Select(Path.GetFileName).ToList();
                Check(back.Count == 2 && back.Contains("报告 一.txt") && back.Contains("b.png"), $"剪贴板里的文件不对（{string.Join(", ", back)}）");
            }
            finally
            {
                saved.Restore();
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        // 排版成图（render_image）：画得出来、尺寸和颜色对；页面里各种连网办法一个也连不出去
        await CheckRenderAsync(Check);

        // 分享长图：把界面截成比窗口还长的图（400x1500，2 倍），尺寸对，截完网页视图大小改回原样
        {
            var web = MacDrops.WebView;
            Native.ObjC.NSRect before = default;
            await OnMain(() => before = Native.ObjC.SendReturnRect(web, Native.ObjC.Sel("frame")));
            var png = await main.CapturePageAsync(400, 1500, 2);
            Native.ObjC.NSRect after = default;
            await OnMain(() => after = Native.ObjC.SendReturnRect(web, Native.ObjC.Sel("frame")));
            if (png is null || png.Length < 24)
            {
                Check(false, "分享长图截不出来");
            }
            else
            {
                int Be(int at) => (png[at] << 24) | (png[at + 1] << 16) | (png[at + 2] << 8) | png[at + 3];
                Log.Info($"自检：分享长图 {Be(16)}x{Be(20)}，{png.Length} 字节");
                Check(Be(16) == 800 && Be(20) == 3000, $"分享长图尺寸不对（{Be(16)}x{Be(20)}）");
            }
            Check(before.Width == after.Width && before.Height == after.Height && before.X == after.X && before.Y == after.Y,
                $"分享长图截完网页视图没改回原样（{before.Width}x{before.Height} → {after.Width}x{after.Height}）");
        }

        // 内置终端：在打包好的程序里真的开一个登录 shell（不走开发者工具开关，只验伪终端本身），敲命令能看到输出
        await CheckTerminalAsync(Check);

        // 麦克风：找设备、查权限不能把程序弄崩；有设备又已经允许时真录半秒（CI 机器一般没有麦克风，也不会弹权限提示）
        await CheckMicrophoneAsync(Check);

        // 录音纪要、演示一遍：界面上的「麦克风 / 电脑声音」「浏览器 / Mac 程序」选项来自这两个桥方法，按界面的调用方式直接问一遍
        await CheckPageStatusAsync(main, Check);

        // 全局快捷键真按一下：模拟键盘按 ⌃⌥⇧F12，确认系统真的把按键交给我们（注册成功不等于按了有反应）
        await CheckHotKeyPressAsync(main, Check);

        // AI 浏览器：在本机起一个小网页，打开、读、填、点链接跳页、截图、网页里点「接管」
        await CheckBrowserAsync(Check);

        // 电脑操作：Esc 规则、顶部提示条；有辅助功能权限时真的操作一个「文本编辑」窗口
        await OnMain(() => CheckDesktopBanner(Check));
        await CheckDesktopAsync(Check);

        // AI 鼠标：滑到指定位置（全局坐标、左上角原点）后光标尖正好在那儿；收起后不见
        await OnMain(() =>
        {
            MacAiPointer.MoveTo(400, 300, "AI 正在点「保存」");
            Check(MacAiPointer.IsVisible, "AI 鼠标没显示");
        });
        await Task.Delay(TimeSpan.FromSeconds(0.8));
        await OnMain(() =>
        {
            var (x, y) = MacAiPointer.Tip;
            Log.Info($"自检：AI 鼠标停在 {x:0},{y:0}");
            Check(Math.Abs(x - 400) < 2 && Math.Abs(y - 300) < 2, $"AI 鼠标位置不对：{x:0},{y:0}（应为 400,300）");
            MacAiPointer.HideNow();
            Check(!MacAiPointer.IsVisible, "AI 鼠标没收起");
        });

        // 访达右键「服务」：Info.plist 里登记了四项、方法名对得上；像访达那样把文件放在一块剪贴板上调登记的方法，收得到。
        // 调的时候先关掉设置里的右键菜单，免得自检真的开一个「总结」对话
        await OnMain(() => CheckServices(main, Check));
        await CheckShareLinkAsync(Check);
        await CheckProvisionFileAsync(Check);
        await CheckUpdaterAsync(Check);

        // Cmd+Q：应该先问；回答「不退出」后程序还在、窗口还在
        var original = main.ConfirmClose;
        var asked = 0;
        main.ConfirmClose = () =>
        {
            asked++;
            return false;
        };
        // 和员工按 ⌘Q 一样：触发菜单栏里「退出」那一项
        await OnMain(() => Check(MacMenus.Perform("terminate:"), "菜单栏里找不到「退出」"));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await OnMain(() =>
        {
            Check(asked == 1, $"Cmd+Q 没有先问（问了 {asked} 次）");
            Check(main.Keeper.IsVisible, "Cmd+Q 回答不退出后窗口不见了");
        });
        main.ConfirmClose = original;

        if (failures.Count == 0)
        {
            Log.Info("Mac 自检通过：菜单栏图标、关窗留后台、从菜单栏打开、全局快捷键、编辑菜单、悬浮球、任务面板、划词翻译、本机文件服务、拖入文件、内置终端、PATH、文件放进剪贴板、排版成图、分享长图、麦克风、开会提醒、录电脑声音、访达服务、分享链接、自动更新、AI 浏览器、演示录制（网页）、电脑操作提示条、AI 鼠标、Cmd+Q 先问");
        }
        else
        {
            Log.Error("Mac 自检失败：" + string.Join("；", failures));
        }
        main.Quit();
    }

    private static async Task CheckLocalFilesAsync(MacMainWindow main, Action<bool, string> check)
    {
        var files = main.Files;
        check(files is not null, "本机文件服务没起来（资料库、视频、通知图片打不开）");
        if (files is null)
        {
            return;
        }
        var temp = Path.Combine(Path.GetTempPath(), $"flyknit-selftest-{Guid.NewGuid():N}.mp4");
        try
        {
            await File.WriteAllBytesAsync(temp, Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray());
            var id = MediaService.Tokens.Register(temp);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            var wrong = await http.GetAsync($"http://127.0.0.1:{files.Port}/{new string('0', 32)}/media/{id}");
            check(wrong.StatusCode == HttpStatusCode.NotFound, $"本机文件服务令牌不对也能读（{(int)wrong.StatusCode}）");

            var missing = await http.GetAsync($"{files.Base}media/not-a-token");
            check(missing.StatusCode == HttpStatusCode.NotFound, $"本机文件服务找不到的媒体没回 404（{(int)missing.StatusCode}）");

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{files.Base}media/{id}");
            req.Headers.Range = new RangeHeaderValue(100, 199);
            var part = await http.SendAsync(req);
            var bytes = await part.Content.ReadAsByteArrayAsync();
            check(part.StatusCode == HttpStatusCode.PartialContent && bytes.Length == 100 && bytes[0] == 100 % 251,
                $"视频按范围读不对（{(int)part.StatusCode}，{bytes.Length} 字节）");

            // 页面里的地址改写：宿主发出去的 https://media.flyknit.local/ 换成本机地址
            var rewritten = files.ToPage("{\"src\":\"https://media.flyknit.local/" + id + "\"}");
            check(rewritten.Contains(files.Base + "media/" + id), "发给页面的媒体地址没换成本机地址");
        }
        catch (Exception ex)
        {
            check(false, "本机文件服务自检出错：" + ex.Message);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    private static void CheckDesktopBanner(Action<bool, string> check)
    {
        // 员工按的 Esc 才停；AI 自己发的 Esc（带标记）、员工在 FlyknitBuddy 里按的 Esc、别的键都不停
        check(MacDesktopEscape.IsStop(53, 0, false), "Esc 规则：员工按 Esc 应该停");
        check(!MacDesktopEscape.IsStop(53, MacDesktopDriver.InjectedMarker, false), "Esc 规则：AI 自己发的 Esc 不该停");
        check(!MacDesktopEscape.IsStop(53, 0, true), "Esc 规则：在 FlyknitBuddy 里按 Esc 不该停");
        check(!MacDesktopEscape.IsStop(36, 0, false), "Esc 规则：回车不该停");

        string? stopped = null;
        var original = MacDesktopBanner.StopRequested;
        MacDesktopBanner.StopRequested = id => stopped = id;
        MacDesktopBanner.ShowFor("selftest", "TextEdit");
        check(MacDesktopBanner.IsVisible, "电脑操作提示条没显示");
        Log.Info($"自检：电脑操作提示条显示，Esc 监听{(MacDesktopEscape.Active ? "已装上" : "没装上（没有辅助功能权限）")}");
        MacDesktopBanner.HideFor("selftest");
        check(!MacDesktopBanner.IsVisible, "电脑操作提示条没收起");
        MacDesktopBanner.StopRequested = original;
        _ = stopped;
    }

    private static async Task CheckDesktopAsync(Action<bool, string> check)
    {
        var trusted = MacDesktopDriver.Trusted();
        Log.Info($"自检：电脑操作 辅助功能权限={trusted}");
        if (!trusted)
        {
            return; // 不弹系统提示：CI 上没人点
        }
        var file = Path.Combine(Path.GetTempPath(), $"flyknit-desktop-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "");
        System.Diagnostics.Process? editor = null;
        try
        {
            editor = System.Diagnostics.Process.Start("/usr/bin/open", new[] { "-a", "TextEdit", file });
            var driver = new MacDesktopDriver(_ => { });
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(40));
            Flyknit.Core.Desktop.DesktopWindow? window = null;
            for (var i = 0; i < 20 && window is null; i++)
            {
                await Task.Delay(500);
                var windows = await driver.WindowsAsync(timeout.Token);
                window = windows.FirstOrDefault(w => w.Process == "TextEdit" && w.Title.Contains(Path.GetFileNameWithoutExtension(file), StringComparison.Ordinal));
                if (i == 19)
                {
                    Log.Info("自检：电脑操作 看到的窗口：" + string.Join("、", windows.Select(w => $"{w.Process}「{w.Title}」")));
                }
            }
            check(window is not null, "电脑操作：列不出「文本编辑」的窗口");
            if (window is null)
            {
                return;
            }
            var read = await driver.ReadAsync(window.Handle, timeout.Token);
            var edit = read.Snapshot?.Elements.FirstOrDefault(e => e.Role == "edit");
            Log.Info($"自检：电脑操作 读到 {read.Snapshot?.Elements.Count ?? 0} 个控件{(read.Ok ? "" : "：" + read.Error)}");
            check(read.Ok && edit is not null, "电脑操作：读不到「文本编辑」的输入区");
            if (edit is null)
            {
                return;
            }
            // 顺带试桌面程序的演示录制：开着录的时候填字，停下时应该记到「切到 文本编辑」「在 … 里填 flyknit selftest」。
            // CI 上「文本编辑」不一定在前台、焦点不一定在输入区，记不到只写警告；开始、停止出错才算失败。
            var capture = new MacDesktopDriver.DemoCapture();
            var demoEvents = new System.Collections.Concurrent.ConcurrentQueue<Flyknit.Core.Demonstrations.DemoEvent>();
            var capturing = false;
            try
            {
                await capture.StartAsync(demoEvents.Enqueue, timeout.Token);
                capturing = true;
                await Task.Delay(800);
            }
            catch (Exception ex)
            {
                check(false, "演示录制（桌面程序）开始不了：" + ex.Message);
            }
            var typed = await driver.TypeAsync(edit.Index, "flyknit selftest", false, timeout.Token);
            var value = typed.Snapshot?.Elements.FirstOrDefault(e => e.Role == "edit")?.Value ?? "";
            if (typed.Ok && !value.Contains("flyknit selftest", StringComparison.Ordinal))
            {
                // 填完立刻拍的快照有时还是旧的（「文本编辑」还没刷新，演示录制却已经记到了填的字）：等一下再读一次
                await Task.Delay(600);
                var again = await driver.ReadAsync(window.Handle, timeout.Token);
                value = again.Snapshot?.Elements.FirstOrDefault(e => e.Role == "edit")?.Value ?? value;
            }
            Log.Info($"自检：电脑操作 填写后「{value}」{(typed.Ok ? "" : "：" + typed.Error)}");
            check(typed.Ok && value.Contains("flyknit selftest", StringComparison.Ordinal), "电脑操作：填不进「文本编辑」");
            if (capturing)
            {
                await Task.Delay(500);
                await capture.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var recorded = demoEvents.ToArray();
                Log.Info("自检：演示录制（桌面程序）记到：" + string.Join("；", recorded.Select(e => $"{e.Kind} {e.App}「{e.Title}{e.Label}」{e.Value}")));
                if (!recorded.Any(e => e.Kind == "input" && (e.Value ?? "").Contains("flyknit selftest", StringComparison.Ordinal)))
                {
                    Log.Warn("自检：演示录制（桌面程序）没记到填写（CI 上焦点可能不在「文本编辑」），要在员工的 Mac 上录一遍");
                }
            }
        }
        catch (Exception ex)
        {
            check(false, "电脑操作出错：" + ex.Message);
        }
        finally
        {
            editor?.Dispose();
            try
            {
                System.Diagnostics.Process.Start("/usr/bin/pkill", new[] { "-9", "-x", "TextEdit" })?.WaitForExit(3000);
                File.Delete(file);
            }
            catch (Exception)
            {
            }
        }
    }

    private static async Task CheckBrowserAsync(Action<bool, string> check)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new System.Threading.CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[4096];
                        var read = await stream.ReadAsync(buffer);
                        var line = System.Text.Encoding.ASCII.GetString(buffer, 0, read).Split('\n')[0];
                        var body = line.Contains("/next")
                            ? "<!doctype html><html><head><meta charset=utf-8><title>第二页</title></head><body><p>到了第二页</p></body></html>"
                            : "<!doctype html><html><head><meta charset=utf-8><title>自检表单</title></head><body>"
                              + "<label>数量 <input name=qty></label> <a href=\"/next\">下一页</a></body></html>";
                        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                        var head = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(head);
                        await stream.WriteAsync(bytes);
                    }
                });
            }
        });

        var browser = new MacBrowserWindow();
        var shots = 0;
        browser.StateChanged += (_, _, shot) =>
        {
            if (shot is { Length: > 100 } && shot.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal))
            {
                System.Threading.Interlocked.Increment(ref shots);
            }
        };
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            var page = await browser.OpenAsync($"http://127.0.0.1:{port}/", timeout.Token);
            Log.Info($"自检：AI 浏览器打开「{page.Title}」，{page.Elements.Count} 个元素，截图 {shots} 张");
            check(page.Title == "自检表单", $"AI 浏览器读不到页面标题（{page.Title}）");
            var input = page.Elements.Find(e => e.Tag == "input");
            var link = page.Elements.Find(e => e.Tag == "a");
            check(input is not null && link is not null, "AI 浏览器读不到输入框 / 链接");
            check(browser.IsVisible, "AI 浏览器窗口没显示");
            if (input is not null && link is not null)
            {
                var (_, typed) = await browser.RunAsync(Flyknit.Core.Browser.BrowserScripts.Type(input.Index, "12", false), "填写", timeout.Token);
                check(typed.Elements.Find(e => e.Tag == "input")?.Value == "12", "AI 浏览器填不进输入框");
                var (_, next) = await browser.RunAsync(Flyknit.Core.Browser.BrowserScripts.Click(link.Index), "点击", timeout.Token);
                Log.Info($"自检：AI 浏览器点链接后「{next.Title}」{next.Url}");
                check(next.Title == "第二页", $"AI 浏览器点链接没跳到第二页（{next.Title}）");
            }
            check(shots > 0, "AI 浏览器没有截图");

            // 网页里遮罩上的「接管」按钮发的消息（经垫片转给 WebKit）要能让员工接管
            await browser.RunAsync("(() => { window.chrome.webview.postMessage('" + Flyknit.Core.Browser.BrowserScripts.TakeControlMessage + "'); return 'OK'; })()",
                "接管", timeout.Token);
            await Task.Delay(500);
            check(browser.Control.State == Flyknit.Core.Browser.BrowserController.User,
                $"网页里点「接管」没生效（{browser.Control.State}）");
            browser.Control.HandBack();
            browser.Control.Release();

            await CheckBrowserDemoAsync(browser, check);
        }
        catch (Exception ex)
        {
            check(false, "AI 浏览器出错：" + ex.Message);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await browser.HideAsync();
        }
    }

    // 演示录制（网页）：开始后浏览器归员工、页面里有录制脚本；网页报上来的一步（经垫片转给 WebKit）收得到；
    // 浮动控制条显示 / 收起。真实点击要 isTrusted 的用户事件，CI 上点不了，录到真实点击要在真 Mac 上试。
    private static async Task CheckBrowserDemoAsync(MacBrowserWindow browser, Action<bool, string> check)
    {
        var events = new System.Collections.Concurrent.ConcurrentQueue<Flyknit.Core.Demonstrations.DemoEvent>();
        await browser.StartDemoAsync(events.Enqueue);
        check(browser.Control.State == Flyknit.Core.Browser.BrowserController.User, $"开始录制后浏览器没归员工（{browser.Control.State}）");
        var installed = await browser.EvaluateForSelfTestAsync("typeof window.__fkRec");
        check(installed == "function", $"页面里没有录制脚本（{installed}）");
        await browser.EvaluateForSelfTestAsync("(() => { window.chrome.webview.postMessage('" + Flyknit.Core.Browser.BrowserScripts.DemoMessagePrefix
            + "' + JSON.stringify({ kind: 'click', label: '下一页', role: 'link' })); return 'OK'; })()");
        await Task.Delay(500);
        var got = events.ToArray();
        Log.Info($"自检：演示录制（网页）收到 {got.Length} 步");
        // 打开录制时脚本先报一步「打开了这个页面」，然后才是网页报上来的那一步
        check(got.Length == 2 && got[0].Kind == "open" && got.All(e => e.Source == "browser") && got[1].Label == "下一页",
            $"演示录制收到的不对（{string.Join("、", got.Select(e => e.Kind + ":" + e.Label))}）");
        await browser.StopDemoAsync();
        browser.Control.HandBack();
        browser.Control.Release();

        var hud = new MacDemoHud(() => null, _ => { });
        var now = DateTime.Now;
        hud.Update(new Flyknit.Core.Demonstrations.DemoIndicatorState("browser", "自检", false, now, now.AddMinutes(30), 0, null));
        await Task.Delay(400);
        var (state, line) = await MacMain.Run(() => hud.Texts);
        Log.Info($"自检：演示控制条「{state}」「{line}」");
        check(await MacMain.Run(() => hud.IsVisible) && state.Length > 2, "演示录制控制条没显示");
        hud.Hide();
        await Task.Delay(400);
        check(!await MacMain.Run(() => hud.IsVisible), "演示录制控制条没收起");
    }

    private static void CheckServices(MacMainWindow main, Action<bool, string> check)
    {
        var bundle = Flyknit.Client.Mac.Native.ObjC.Send(Flyknit.Client.Mac.Native.ObjC.Class("NSBundle"), Flyknit.Client.Mac.Native.ObjC.Sel("mainBundle"));
        var info = Flyknit.Client.Mac.Native.ObjC.Send(bundle, Flyknit.Client.Mac.Native.ObjC.Sel("infoDictionary"));
        var services = Flyknit.Client.Mac.Native.ObjC.Send(info, Flyknit.Client.Mac.Native.ObjC.Sel("objectForKey:"), Flyknit.Client.Mac.Native.ObjC.Str("NSServices"));
        var count = services == IntPtr.Zero ? 0 : (int)Flyknit.Client.Mac.Native.ObjC.SendReturnNInt(services, Flyknit.Client.Mac.Native.ObjC.Sel("count"));
        var messages = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var item = Flyknit.Client.Mac.Native.ObjC.SendIndex(services, Flyknit.Client.Mac.Native.ObjC.Sel("objectAtIndex:"), (nuint)i);
            messages.Add(Flyknit.Client.Mac.Native.ObjC.ToManaged(Flyknit.Client.Mac.Native.ObjC.Send(item, Flyknit.Client.Mac.Native.ObjC.Sel("objectForKey:"), Flyknit.Client.Mac.Native.ObjC.Str("NSMessage"))) ?? "");
        }
        Log.Info($"自检：访达服务 {string.Join("、", messages)}");
        check(messages.Count == MacServices.Messages.Count && messages.All(MacServices.Messages.ContainsKey),
            $"Info.plist 里的访达服务不对（{string.Join(",", messages)}）");

        var file = Path.Combine(Path.GetTempPath(), $"flyknit-service-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "hello");
        var board = Flyknit.Client.Mac.Native.ObjC.Send(Flyknit.Client.Mac.Native.ObjC.Class("NSPasteboard"), Flyknit.Client.Mac.Native.ObjC.Sel("pasteboardWithUniqueName"));
        var original = main.Settings.ExplorerMenu;
        main.Settings.ExplorerMenu = false;
        try
        {
            check(MacClipboard.SetFiles(board, new[] { file }) == 1, "访达服务：放不上测试文件");
            MacServices.Invoke("flyknitSummarize", board);
            var last = MacServices.Last;
            check(last is { Action: Flyknit.Core.Setup.ShellAction.Summarize } l && l.Paths.Count == 1
                && Path.GetFileName(l.Paths[0]) == Path.GetFileName(file),
                $"访达服务：没收到「总结」请求（{last?.Action} {string.Join(",", last?.Paths ?? Array.Empty<string>())}）");
        }
        finally
        {
            main.Settings.ExplorerMenu = original;
            Flyknit.Client.Mac.Native.ObjC.Send(board, Flyknit.Client.Mac.Native.ObjC.Sel("releaseGlobally"));
            File.Delete(file);
        }
    }

    // flyknit:// 分享链接：Info.plist 登记了协议；直接交一个链接能认出编号、不认识的不处理；
    // 再像浏览器那样让系统去打开一次（CI 上系统不一定把链接交给这一份程序，收不到只记警告）
    private static async Task CheckShareLinkAsync(Action<bool, string> check)
    {
        var schemes = await MacMain.Run(() =>
        {
            var bundle = Flyknit.Client.Mac.Native.ObjC.Send(Flyknit.Client.Mac.Native.ObjC.Class("NSBundle"), Flyknit.Client.Mac.Native.ObjC.Sel("mainBundle"));
            var info = Flyknit.Client.Mac.Native.ObjC.Send(bundle, Flyknit.Client.Mac.Native.ObjC.Sel("infoDictionary"));
            var types = Flyknit.Client.Mac.Native.ObjC.Send(info, Flyknit.Client.Mac.Native.ObjC.Sel("objectForKey:"), Flyknit.Client.Mac.Native.ObjC.Str("CFBundleURLTypes"));
            return Flyknit.Client.Mac.Native.ObjC.ToManaged(Flyknit.Client.Mac.Native.ObjC.Send(types, Flyknit.Client.Mac.Native.ObjC.Sel("description"))) ?? "";
        });
        check(schemes.Contains("flyknit", StringComparison.Ordinal), "Info.plist 里没登记 flyknit:// 协议");

        await MacMain.Run(() => { MacUrlHandler.Deliver("flyknit://open/whatever"); return true; });
        check(MacUrlHandler.LastShare is null, "分享链接：不认识的 flyknit:// 链接也处理了");
        var direct = "selftestdirect" + Guid.NewGuid().ToString("N")[..8];
        await MacMain.Run(() => { MacUrlHandler.Deliver("flyknit://share/" + direct); return true; });
        check(MacUrlHandler.LastShare == direct, $"分享链接：直接交进来的链接没认出编号（{MacUrlHandler.LastShare}）");

        var viaSystem = "selftestopen" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using var open = System.Diagnostics.Process.Start("/usr/bin/open", "flyknit://share/" + viaSystem);
            for (var i = 0; i < 40 && MacUrlHandler.LastShare != viaSystem; i++)
            {
                await Task.Delay(250);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("自检：分享链接 让系统打开链接失败：" + ex.Message);
        }
        if (MacUrlHandler.LastShare == viaSystem)
        {
            Log.Info("自检：分享链接 系统转来的链接收到了");
        }
        else
        {
            Log.Warn("自检：分享链接 让系统打开 flyknit:// 链接，10 秒没收到（CI 上系统可能交给了别的副本），要在真 Mac 上点一次");
        }
    }

    // 双击开通文件：Info.plist 认领了 .flyknit；像系统那样把 file:// 交给 delegate 的 application:openURLs:，
    // 开通文件路由到「已经登录」的处理（不重新开通、不改数据目录里的开通信息），别的文件不管；
    // 再让系统真的打开一次（CI 上系统不一定交给这一份，收不到只记警告）。系统的指纹 / 密码框 CI 上没人点，只查能不能用
    private static async Task CheckProvisionFileAsync(Action<bool, string> check)
    {
        var types = await MacMain.Run(() =>
        {
            var bundle = ObjC.Send(ObjC.Class("NSBundle"), ObjC.Sel("mainBundle"));
            var info = ObjC.Send(bundle, ObjC.Sel("infoDictionary"));
            var docs = ObjC.Send(info, ObjC.Sel("objectForKey:"), ObjC.Str("CFBundleDocumentTypes"));
            return ObjC.ToManaged(ObjC.Send(docs, ObjC.Sel("description"))) ?? "";
        });
        check(types.Contains("flyknit", StringComparison.Ordinal), "Info.plist 里没认领 .flyknit 开通文件");
        var canConfirm = await MacMain.Run(() => (MacLocalAuth.Available(out var why), why));
        Log.Info($"自检：开通文件 系统确认本人（指纹 / 开机密码）可用={canConfirm.Item1}{(canConfirm.why is null ? "" : "（" + canConfirm.why + "）")}");

        var dir = Directory.CreateTempSubdirectory("flyknit-provision-selftest").FullName;
        var kept = Path.Combine(AppPaths.Root, Flyknit.Core.Setup.Provisioning.FileName);
        var keptBefore = File.Exists(kept) ? File.ReadAllText(kept) : null;
        try
        {
            var file = Path.Combine(dir, "双击开通.flyknit");
            File.WriteAllText(file, """{"server_url": "http://127.0.0.1:9", "ticket": "selftest", "label": "自检"}""");
            var other = Path.Combine(dir, "readme.txt");
            File.WriteAllText(other, "x");
            await MacMain.Run(() =>
            {
                var del = ObjC.Send(ObjC.App, ObjC.Sel("delegate"));
                foreach (var path in new[] { other, file })
                {
                    var url = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.Str(path));
                    var urls = ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), url);
                    ObjC.Send(del, ObjC.Sel("application:openURLs:"), ObjC.App, urls);
                }
                return true;
            });
            check(MacUrlHandler.LastProvisionFile == file, $"开通文件：交给程序的 .flyknit 没收到（{MacUrlHandler.LastProvisionFile}）");
            var keptAfter = File.Exists(kept) ? File.ReadAllText(kept) : null;
            check(keptAfter == keptBefore, "开通文件：已经登录时双击开通文件，不该改数据目录里的开通信息");

            var viaSystem = Path.Combine(dir, "系统打开.flyknit");
            File.WriteAllText(viaSystem, """{"server_url": "http://127.0.0.1:9", "ticket": "selftest2"}""");
            using (System.Diagnostics.Process.Start("/usr/bin/open", new[] { viaSystem }))
            {
            }
            for (var i = 0; i < 40 && MacUrlHandler.LastProvisionFile != viaSystem; i++)
            {
                await Task.Delay(250);
            }
            if (MacUrlHandler.LastProvisionFile == viaSystem)
            {
                Log.Info("自检：开通文件 系统转来的开通文件收到了");
            }
            else
            {
                Log.Warn("自检：开通文件 让系统打开 .flyknit，10 秒没收到（CI 上系统可能交给了别的副本），要在真 Mac 上双击一次");
            }
        }
        catch (Exception ex)
        {
            check(false, "开通文件出错：" + ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { }
        }
    }

    // 自动更新：正在跑的这个 .app 能通过「核对包」（下载来的新版本也是同样打的包）；
    // 替换脚本拿两个假的 .app 真跑一遍：等进程退出 → 换上新的 → 旧的和下载目录都删掉
    private static async Task CheckUpdaterAsync(Action<bool, string> check)
    {
        var app = Flyknit.Client.Services.UpdateService.AppBundle;
        Log.Info($"自检：自动更新 {Flyknit.Client.Services.UpdateService.Platform}，程序在 {app ?? "（不在 .app 里）"}");
        if (app is not null)
        {
            var version = typeof(Flyknit.Client.Services.UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
            var bad = Flyknit.Client.Services.UpdateService.Verify(app, version, System.Threading.CancellationToken.None);
            check(bad is null, "自动更新：打好的 .app 过不了核对：" + bad);
            check(Flyknit.Client.Services.UpdateService.Verify(app, "9.9.9", System.Threading.CancellationToken.None) is not null, "自动更新：版本号对不上也放过了");
        }

        var root = Path.Combine(Path.GetTempPath(), $"flyknit-update-test-{Guid.NewGuid():N}");
        var target = Path.Combine(root, "Applications", "FlyknitBuddy.app");
        var stage = Path.Combine(root, "stage");
        var source = Path.Combine(stage, "unpacked", "FlyknitBuddy.app");
        Directory.CreateDirectory(Path.Combine(target, "Contents"));
        Directory.CreateDirectory(Path.Combine(source, "Contents"));
        File.WriteAllText(Path.Combine(target, "Contents", "which"), "old");
        File.WriteAllText(Path.Combine(source, "Contents", "which"), "new");
        var log = Path.Combine(root, "update.log");
        try
        {
            using var sleeper = System.Diagnostics.Process.Start("/bin/sleep", "1");
            check(Flyknit.Client.Services.UpdateService.StartReplace(sleeper!.Id, source, target, relaunch: false, log, stage), "自动更新：替换脚本起不来");
            var which = Path.Combine(target, "Contents", "which");
            for (var i = 0; i < 40 && !(File.Exists(which) && File.ReadAllText(which) == "new" && !Directory.Exists(stage)); i++)
            {
                await Task.Delay(250);
            }
            var got = File.Exists(which) ? File.ReadAllText(which) : "（没有）";
            Log.Info($"自检：自动更新 替换脚本：{(File.Exists(log) ? File.ReadAllText(log).Trim().Replace('\n', '；') : "没有日志")}");
            check(got == "new", $"自动更新：替换脚本没换上新版本（现在是 {got}）");
            check(!Directory.Exists(target + ".flyknit-old"), "自动更新：替换后旧版本没删掉");
            check(!Directory.Exists(stage), "自动更新：替换后下载目录没删掉");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { }
        }
    }

    private static async Task CheckPageStatusAsync(MacMainWindow main, Action<bool, string> check)
    {
        async Task<System.Text.Json.JsonElement?> Ask(string method)
        {
            if (!main.Host.BridgeModules.TryGet(method, out var module))
            {
                check(false, $"界面桥没有注册 {method}");
                return null;
            }
            try
            {
                using var empty = System.Text.Json.JsonDocument.Parse("{}");
                var reply = await module.HandleAsync(method, new Flyknit.Core.Hosting.BridgeArgs(empty.RootElement.Clone()), default)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                var json = System.Text.Json.JsonSerializer.Serialize(reply);
                Log.Info($"自检：{method} → {(json.Length > 600 ? json[..600] + "…" : json)}");
                return System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();
            }
            catch (Exception ex)
            {
                check(false, $"{method} 出错：{ex.GetType().Name} {ex.Message}");
                return null;
            }
        }

        if (await Ask("meeting.status") is { } meeting)
        {
            var hasDevice = Flyknit.Client.Services.Audio.WaveInRecorder.HasDevice();
            check(!hasDevice || meeting.GetProperty("mic").GetBoolean(), "有麦克风，录音纪要页却显示找不到麦克风");
            var system = Flyknit.Client.Services.Audio.LoopbackAudioSource.TryCreate() is not null;
            check(!system || meeting.GetProperty("system").GetBoolean(), "能录电脑声音，录音纪要页却显示找不到");
        }
        if (await Ask("demo.status") is { } demo)
        {
            var sources = demo.GetProperty("sources").EnumerateArray().Select(e => e.GetString()).ToList();
            check(sources.Contains("browser") && sources.Contains("desktop"), $"演示一遍没有可选的录制对象（{string.Join(",", sources)}）");
        }
    }

    private static async Task CheckMicrophoneAsync(Action<bool, string> check)
    {
        try
        {
            var hasDevice = Flyknit.Client.Services.Audio.WaveInRecorder.HasDevice();
            var permission = Flyknit.Client.Services.Audio.WaveInRecorder.Permission();
            Log.Info($"自检：麦克风 设备={hasDevice} 权限={permission}");
            CheckWakeWord(check);
            await CheckSystemAudioAsync(check);
            if (!hasDevice || permission != 3)
            {
                return;
            }
            using var recorder = new Flyknit.Client.Services.Audio.WaveInRecorder();
            recorder.Start();
            await Task.Delay(TimeSpan.FromMilliseconds(600));
            CheckMeetingReminder(check);
            var wav = recorder.Stop();
            Log.Info($"自检：麦克风录了 {recorder.ByteCount} 字节，WAV {wav.Length} 字节");
            check(recorder.ByteCount > 0 && wav.Length > 44, "麦克风开了但没录到数据");
            await CheckEchoCancellationAsync(check);
        }
        catch (Exception ex)
        {
            check(false, "麦克风出错：" + ex.Message);
        }
    }

    // 唤醒词：只看授权和这台 Mac 能离线识别哪些语言（不申请授权、不开麦克风）；送声音的格式和缓冲区要建得起来
    private static void CheckWakeWord(Action<bool, string> check)
    {
        var auth = Flyknit.Client.Services.Audio.WindowsWakeWordSpotter.Authorization();
        var languages = Flyknit.Client.Services.Audio.WindowsWakeWordSpotter.OnDeviceLanguages();
        Log.Info($"自检：唤醒词 语音识别授权={auth} 能离线识别={string.Join("、", languages)}");
        var (frames, first) = Flyknit.Client.Services.Audio.WindowsWakeWordSpotter.ProbeBuffer();
        check(frames == 160 && Math.Abs(first - 0.5f) < 1e-6, $"唤醒词：声音缓冲区不对（帧数 {frames}，采样 {first}）");
    }

    // 开会提醒：自己正在录音时，查「谁在用麦克风」必须查得到自己（证明系统接口和属性编号对）；平时的提醒不算自己
    private static void CheckMeetingReminder(Action<bool, string> check)
    {
        if (!Flyknit.Client.Services.MeetingReminderWatcher.Supported)
        {
            Log.Info("自检：开会提醒 这个系统查不到谁在用麦克风");
            return;
        }
        var all = Flyknit.Client.Services.MeetingReminderWatcher.InUse(includeSelf: true);
        var self = Flyknit.Client.Services.MeetingReminderWatcher.SelfPath ?? "";
        Log.Info($"自检：开会提醒 在录音的进程 {all.Count} 个");
        check(all.Exists(p => string.Equals(p, self, StringComparison.Ordinal)), $"开会提醒：自己在录音，却没查到自己（{string.Join("、", all)}）");
        check(!Flyknit.Client.Services.MeetingReminderWatcher.InUse().Exists(p => p == self), "开会提醒：平时的查询把自己也算进去了");
    }

    // 语音对话的回声消除麦克风：建起来、录一会儿、停下不能出错；用不了时只记一条（宿主会退回普通麦克风）
    private static async Task CheckEchoCancellationAsync(Action<bool, string> check)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        Flyknit.Client.Services.Audio.AecMicAudioSource? source;
        try
        {
            // 试探自己限时 10 秒；这里再兜一层，不能把整个自检拖住
            source = await Task.Run(Flyknit.Client.Services.Audio.AecMicAudioSource.TryCreate).WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            check(false, "回声消除麦克风：试探 15 秒没返回（应该 10 秒内放弃）");
            return;
        }
        Log.Info($"自检：回声消除麦克风 试探用了 {started.ElapsedMilliseconds} ms");
        if (source is null)
        {
            Log.Info("自检：回声消除麦克风 这台机器用不了，语音对话会用普通麦克风");
            return;
        }
        var samples = 0;
        source.Samples += s => System.Threading.Interlocked.Add(ref samples, s.Length);
        try
        {
            var limit = TimeSpan.FromSeconds(10);
            await Task.Run(source.Start).WaitAsync(limit);
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            var fallback = source.UsedFallback;
            await Task.Run(source.Dispose).WaitAsync(limit);
            Log.Info($"自检：回声消除麦克风 回调 {source.Callbacks} 次，{samples} 个样本{(fallback ? "（开不起来，换了普通麦克风）" : "")}");
            check(samples > 0, "回声消除麦克风开了但没录到数据");
        }
        catch (Exception ex)
        {
            source.Dispose();
            check(false, "回声消除麦克风出错：" + ex.Message);
        }
    }

    // 录电脑声音：建 tap 和聚合设备、开始、停下、拆掉都不能出错或崩。
    // CI 机器上没人点「允许录制系统音频」，系统给的是静音或不给数据，所以只记录收到几次，不按有没有声音判断。
    private static async Task CheckSystemAudioAsync(Action<bool, string> check)
    {
        var source = Flyknit.Client.Services.Audio.LoopbackAudioSource.TryCreate();
        if (source is null)
        {
            Log.Info($"自检：录电脑声音 这个系统用不了（{Environment.OSVersion.Version}）");
            return;
        }
        var samples = 0;
        source.Samples += s => System.Threading.Interlocked.Add(ref samples, s.Length);
        try
        {
            // 系统接口卡住时不拖垮整个自检：每一步最多等 10 秒
            var limit = TimeSpan.FromSeconds(10);
            await Task.Run(source.Start).WaitAsync(limit);
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            await Task.Run(source.Stop).WaitAsync(limit);
            await Task.Run(source.Start).WaitAsync(limit); // 第二次开（录音纪要暂停再继续）也要能用
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            await Task.Run(source.Dispose).WaitAsync(limit);
            Log.Info($"自检：录电脑声音 回调 {source.Callbacks} 次，{samples} 个样本");
        }
        catch (TimeoutException) when (source.Stage.Contains("等系统授权", StringComparison.Ordinal))
        {
            // CI 机器上没人点「允许录制系统音频」：系统一直在等授权，录不到不算这边的错（要在真 Mac 上点一次允许再试）
            Log.Warn($"自检：录电脑声音 建好了音频抓取，「{source.Stage}」这一步没返回（CI 机器上没人点允许），没有真的录到");
        }
        catch (TimeoutException)
        {
            check(false, $"录电脑声音卡住了（「{source.Stage}」这一步 10 秒没返回）");
        }
        catch (Exception ex)
        {
            source.Dispose();
            check(false, "录电脑声音出错：" + ex.Message);
        }
    }

    private static async Task CheckTerminalAsync(Action<bool, string> check)
    {
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var feature = new Flyknit.Core.Terminal.UserTerminalFeature(_ => Path.GetTempPath(), () => true,
            e => events.Enqueue(System.Text.Json.JsonSerializer.Serialize(e)), m => Log.Info("自检：" + m));
        try
        {
            var opened = System.Text.Json.JsonSerializer.SerializeToElement(feature.Open("selftest", 100, 30));
            if (!opened.GetProperty("ok").GetBoolean())
            {
                check(false, "内置终端打不开：" + opened.GetProperty("message").GetString());
                return;
            }
            var id = opened.GetProperty("id").GetString()!;
            Log.Info($"自检：终端「{opened.GetProperty("title").GetString()}」已打开");
            feature.Write(id, "echo flyknit-$((6*7)); stty size\r");
            var text = new System.Text.StringBuilder();
            for (var i = 0; i < 150 && !(text.ToString().Contains("flyknit-42") && text.ToString().Contains("30 100")); i++)
            {
                while (events.TryDequeue(out var e))
                {
                    var el = System.Text.Json.JsonDocument.Parse(e).RootElement;
                    if (el.GetProperty("type").GetString() == "pty.output")
                    {
                        text.Append(el.GetProperty("data").GetString());
                    }
                }
                await Task.Delay(100);
            }
            check(text.ToString().Contains("flyknit-42"), "内置终端敲命令没有输出");
            check(text.ToString().Contains("30 100"), "内置终端窗口大小不对");
            feature.Close(id);
        }
        catch (Exception ex)
        {
            check(false, "内置终端自检出错：" + ex.Message);
        }
    }

    private static async Task CheckRenderAsync(Action<bool, string> check)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var hits = 0;
        using var stop = new System.Threading.CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    System.Threading.Interlocked.Increment(ref hits);
                }
            }
            catch (Exception)
            {
            }
        });
        var url = $"http://127.0.0.1:{port}";
        var html = $@"<!DOCTYPE html><html><head>
<link rel=""stylesheet"" href=""{url}/css""><link rel=""prefetch"" href=""{url}/prefetch""><script src=""{url}/js""></script>
<style>body{{margin:0;background:#ff0000}} .bg{{background:url({url}/bg)}}</style></head>
<body><div class=""bg"" style=""height:500px""></div><img src=""{url}/img""><iframe src=""{url}/frame""></iframe>
<script>
try{{fetch('{url}/fetch')}}catch(e){{}}
try{{var x=new XMLHttpRequest();x.open('GET','{url}/xhr');x.send()}}catch(e){{}}
try{{new WebSocket('ws://127.0.0.1:{port}/ws')}}catch(e){{}}
try{{navigator.sendBeacon('{url}/beacon','x')}}catch(e){{}}
setTimeout(function(){{try{{location.href='{url}/nav'}}catch(e){{}}}},50);
</script></body></html>";
        try
        {
            var renderer = new HtmlImageRenderer();
            var png = await renderer.RenderAsync(html, 300, System.Threading.CancellationToken.None);
            await Task.Delay(1500); // 晚到的请求也算
            check(hits == 0, $"排版成图时页面连出去了（{hits} 次）");
            if (png is null || png.Length < 24)
            {
                check(false, "排版成图画不出来");
                return;
            }
            int Be(int at) => (png[at] << 24) | (png[at + 1] << 16) | (png[at + 2] << 8) | png[at + 3];
            var (w, h) = (Be(16), Be(20));
            Log.Info($"自检：排版成图 {w}x{h}，{png.Length} 字节");
            check(w == 600 && h >= 1000, $"排版成图尺寸不对（{w}x{h}）");
            // 判断用文件里的原始像素值（不做色彩空间换算：PNG 没带色彩空间时系统按 Generic RGB 算，换到 sRGB 纯红会变成 1,0.15,0）
            var raw = PixelAt(png, 10, 10, convert: false);
            var srgb = PixelAt(png, 10, 10, convert: true);
            Log.Info($"自检：排版成图像素 原始 {raw.R:0.00},{raw.G:0.00},{raw.B:0.00}，按 sRGB {srgb.R:0.00},{srgb.G:0.00},{srgb.B:0.00}");
            check(raw.R > 0.9 && raw.G < 0.1 && raw.B < 0.1, $"排版成图颜色不对（原始 {raw.R:0.00},{raw.G:0.00},{raw.B:0.00}）");
        }
        catch (Exception ex)
        {
            check(false, "排版成图自检出错：" + ex.Message);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
        }
    }

    /// <summary>用系统解码 PNG，读一个像素的颜色（0～1）。</summary>
    private static (double R, double G, double B) PixelAt(byte[] png, int x, int y, bool convert)
    {
        var pool = Native.ObjC.objc_autoreleasePoolPush();
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(png, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            var data = Native.ObjC.Send(Native.ObjC.Class("NSData"), Native.ObjC.Sel("dataWithBytes:length:"), pin.AddrOfPinnedObject(), (IntPtr)png.Length);
            var rep = Native.ObjC.Send(Native.ObjC.Class("NSBitmapImageRep"), Native.ObjC.Sel("imageRepWithData:"), data);
            var color = Native.ObjC.SendNIntNInt(rep, Native.ObjC.Sel("colorAtX:y:"), x, y);
            var rgb = convert
                ? Native.ObjC.Send(color, Native.ObjC.Sel("colorUsingColorSpace:"),
                    Native.ObjC.Send(Native.ObjC.Class("NSColorSpace"), Native.ObjC.Sel("sRGBColorSpace")))
                : color;
            return (Native.ObjC.SendReturnDouble(rgb, Native.ObjC.Sel("redComponent")),
                Native.ObjC.SendReturnDouble(rgb, Native.ObjC.Sel("greenComponent")),
                Native.ObjC.SendReturnDouble(rgb, Native.ObjC.Sel("blueComponent")));
        }
        finally
        {
            pin.Free();
            Native.ObjC.objc_autoreleasePoolPop(pool);
        }
    }
    // 用一个员工不会用的组合键临时注册、按一下、再注销。模拟按键要辅助功能权限，没有时只记日志
    private static async Task CheckHotKeyPressAsync(MacMainWindow main, Action<bool, string> check)
    {
        var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = false;
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Dispatcher.BeginInvoke(() =>
        {
            registered = MacAppHooks.SetHotKey(MacAppHooks.SelfTestId, "selftest", "Ctrl+Alt+Shift+F12", () => pressed.TrySetResult());
            go.TrySetResult();
        });
        await go.Task;
        check(registered, "自检用的全局快捷键注册不上");
        if (!registered)
        {
            return;
        }
        try
        {
            if (!MacSelection.HasPermission(prompt: false))
            {
                Log.Warn("自检：没有辅助功能权限，没法模拟按全局快捷键（要在真 Mac 上按一次）");
                return;
            }
            // 像真人一样：先按下 ⇧ ⌃ ⌥（每个修饰键单独一个事件），再按 F12，再倒着松开。只带标志位不按修饰键时系统可能不认
            const ulong shift = 0x20000, control = 0x40000, option = 0x80000;
            var steps = new (ushort Code, bool Down, ulong Flags)[]
            {
                (0x38, true, shift), (0x3B, true, shift | control), (0x3A, true, shift | control | option),
                (0x6F, true, shift | control | option), (0x6F, false, shift | control | option),
                (0x3A, false, shift | control), (0x3B, false, shift), (0x38, false, 0),
            };
            var source = SelfTestCGEventSourceCreate(1 /* kCGEventSourceStateHIDSystemState */);
            foreach (var (code, down, flags) in steps)
            {
                var e = SelfTestCGEventCreateKeyboardEvent(source, code, down);
                if (e == IntPtr.Zero)
                {
                    continue;
                }
                SelfTestCGEventSetFlags(e, flags);
                SelfTestCGEventPost(0 /* kCGHIDEventTap */, e);
                SelfTestCFRelease(e);
                await Task.Delay(40);
            }
            if (source != IntPtr.Zero)
            {
                SelfTestCFRelease(source);
            }
            var got = await Task.WhenAny(pressed.Task, Task.Delay(TimeSpan.FromSeconds(3))) == pressed.Task;
            // CI 虚拟机上模拟的按键不一定走系统的全局快捷键分发，收不到只记警告；真按要在员工的 Mac 上试（日志里有「全局快捷键按下」）
            if (got)
            {
                Log.Info("自检：模拟按全局快捷键 收到了");
            }
            else
            {
                Log.Warn("自检：模拟按全局快捷键 3 秒没收到（CI 上模拟按键可能不触发全局快捷键，要在真 Mac 上按一次）");
            }
        }
        finally
        {
            main.Dispatcher.BeginInvoke(() => MacAppHooks.SetHotKey(MacAppHooks.SelfTestId, "selftest", null, () => { }));
        }
    }

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventCreateKeyboardEvent")]
    private static extern IntPtr SelfTestCGEventCreateKeyboardEvent(IntPtr source, ushort keyCode, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.I1)] bool keyDown);
    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventSourceCreate")]
    private static extern IntPtr SelfTestCGEventSourceCreate(int state);
    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventSetFlags")]
    private static extern void SelfTestCGEventSetFlags(IntPtr e, ulong flags);
    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventPost")]
    private static extern void SelfTestCGEventPost(int tap, IntPtr e);
    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
    private static extern void SelfTestCFRelease(IntPtr cf);
}
