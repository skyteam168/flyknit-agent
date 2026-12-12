using System;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Compat;

namespace Flyknit.Client.Mac;

/// <summary>主线程（AppKit、WebKit 只能在主线程上用）。主窗口建好时设上；之前调用的会失败。</summary>
internal static class MacMain
{
    public static Dispatcher? Dispatcher { get; set; }

    /// <summary>在主线程上跑 <paramref name="action"/>，等它跑完拿结果。</summary>
    public static Task<T> Run<T>(Func<T> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Dispatcher is not { } dispatcher)
        {
            done.SetException(new InvalidOperationException("主窗口还没建好"));
            return done.Task;
        }
        dispatcher.BeginInvoke(() =>
        {
            try
            {
                done.TrySetResult(action());
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        });
        return done.Task;
    }

    /// <summary>在主线程上发起一个带完成回调的系统调用（<paramref name="start"/> 里把 TaskCompletionSource 交给回调）。</summary>
    public static async Task<T> RunAsync<T>(Action<TaskCompletionSource<T>> start)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Run(() =>
        {
            start(done);
            return true;
        }).ConfigureAwait(false);
        return await done.Task.ConfigureAwait(false);
    }
}
