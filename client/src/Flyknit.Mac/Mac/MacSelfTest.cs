using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// CI 自检（环境变量 FLYKNIT_MAC_SELFTEST=1）：在真 Mac 上把「关窗留后台」完整走一遍——
/// 菜单栏图标建成、点关闭按钮后窗口藏起来但程序还在、点菜单栏「打开」窗口回来——结果写进日志，然后退出。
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
        await OnMain(() => Check(main.Keeper.IsVisible, "点菜单栏「打开」后窗口没回来"));

        if (failures.Count == 0)
        {
            Log.Info("Mac 自检通过：菜单栏图标、关窗留后台、从菜单栏打开");
        }
        else
        {
            Log.Error("Mac 自检失败：" + string.Join("；", failures));
        }
        main.Quit();
    }
}
