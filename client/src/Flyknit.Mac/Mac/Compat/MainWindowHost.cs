namespace Flyknit.Client.Windows;

/// <summary>
/// 和 Windows 的 MainWindow 同名，只放共用代码用到的常量（WebBridge 用它核对消息来源）。
/// Mac 的主窗口在 Flyknit.Client.Mac.MacMainWindow。
/// </summary>
public static class MainWindow
{
    public const string VirtualHost = "app.flyknit.local";
}

/// <summary>上报本机信息里的「浏览器内核版本」：Mac 上是系统自带的 WKWebView，随系统升级。</summary>
public static class WebViewCompat
{
    public static string SafeVersion() => "WKWebView (macOS " + System.Environment.OSVersion.Version + ")";
}
