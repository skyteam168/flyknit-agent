using System;
using System.Collections.Generic;
using System.Threading;

namespace Flyknit.Client.Mac.Compat;

// Mac 外壳的兼容层：WebBridge 是按 WebView2 + WPF Dispatcher 写的，这里给出同名、同用法的最小实现，
// 背后是 Photino（WKWebView）的消息通道和 Photino 的界面线程。这样桥接代码在 Windows 和 Mac 上是同一份。

/// <summary>页面 ↔ 宿主的消息通道（对应 WebView2 的 CoreWebView2）。</summary>
public sealed class CoreWebView2
{
    private readonly Action<string> _post;

    public CoreWebView2(Action<string> post) => _post = post;

    public event EventHandler<CoreWebView2WebMessageReceivedEventArgs>? WebMessageReceived;

    public void PostWebMessageAsJson(string json) => _post(json);

    /// <summary>页面发来一条消息（Photino 的 WebMessageReceived）。additional：拖进来的文件（MacDrops 对回的真实路径）。</summary>
    internal void Receive(string json, IReadOnlyList<object>? additional = null) =>
        WebMessageReceived?.Invoke(this, new CoreWebView2WebMessageReceivedEventArgs(json, additional));
}

public sealed class CoreWebView2WebMessageReceivedEventArgs : EventArgs
{
    public CoreWebView2WebMessageReceivedEventArgs(string json, IReadOnlyList<object>? additional = null)
    {
        WebMessageAsJson = json;
        AdditionalObjects = additional;
    }

    /// <summary>
    /// Photino 不告诉消息来自哪个页面。界面只从自己的 app:// 页面加载（MacMainWindow 拦掉了所有外部导航），
    /// 这里按界面的地址填，WebBridge 的来源检查照常通过。
    /// </summary>
    public string Source => $"https://{Flyknit.Client.Windows.MainWindow.VirtualHost}/index.html";

    public string WebMessageAsJson { get; }

    /// <summary>
    /// 拖进来的文件：WKWebView 不给路径，由外壳在原生层记下真实路径、按页面报的名字和大小对回来（见 MacDrops），
    /// 和 WebView2 一样是 CoreWebView2File 列表。
    /// </summary>
    public IReadOnlyList<object>? AdditionalObjects { get; }
}

public sealed class CoreWebView2File
{
    public string Path { get; init; } = "";
}

public static class CoreWebView2Environment
{
    public static string GetAvailableBrowserVersionString() => $"WKWebView (macOS {Environment.OSVersion.Version})";
}

public enum DispatcherPriority
{
    Send,
    Normal,
    Background,
    ContextIdle,
}

/// <summary>界面线程（对应 WPF 的 Dispatcher）：Photino 的窗口回调都要回到这个线程上做。</summary>
public sealed class Dispatcher
{
    private readonly Action<Action> _invoke;

    public Dispatcher(Action<Action> invoke) => _invoke = invoke;

    public void BeginInvoke(DispatcherPriority priority, Delegate action) => BeginInvoke(() => action.DynamicInvoke());

    public void BeginInvoke(Action action) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            _invoke(action);
        }
        catch (Exception ex)
        {
            Flyknit.Client.Services.Log.Warn("界面线程上的操作失败", ex);
        }
    });
}
