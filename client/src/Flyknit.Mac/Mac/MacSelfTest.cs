using System;
using System.Collections.Generic;
using System.Threading.Tasks;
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
        });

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
            Log.Info("Mac 自检通过：菜单栏图标、关窗留后台、从菜单栏打开、全局快捷键、编辑菜单、Cmd+Q 先问");
        }
        else
        {
            Log.Error("Mac 自检失败：" + string.Join("；", failures));
        }
        main.Quit();
    }
}
