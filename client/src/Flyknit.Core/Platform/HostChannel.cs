using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Flyknit.Core.Platform;

/// <summary>
/// Mac 版（Photino / WKWebView）宿主通道的口令。
/// WKWebView 的消息通道（window.webkit.messageHandlers）页面里的每个框架都能调，包括预览 HTML 用的
/// allow-scripts 沙箱 iframe；宿主分不出消息是主界面发的还是预览内容发的。
/// 所以每次启动生成一个随机口令，只放在主界面的地址里（沙箱 iframe 是不透明源，读不到父页面地址和存储），
/// 主界面发的每条消息都带上，宿主对不上就丢掉。Windows 的 WebView2 按消息来源地址判断，不用这个。
/// </summary>
public static class HostChannel
{
    /// <summary>新口令：32 字节随机数，URL 安全的 base64。</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>页面发来的是「口令 + 换行 + 消息」；口令对得上返回消息，对不上返回 null。</summary>
    public static string? Open(string? raw, string token)
    {
        if (raw is null || token.Length == 0)
        {
            return null;
        }
        var cut = raw.IndexOf('\n');
        if (cut <= 0)
        {
            return null;
        }
        var given = Encoding.UTF8.GetBytes(raw[..cut]);
        var expected = Encoding.UTF8.GetBytes(token);
        return CryptographicOperations.FixedTimeEquals(given, expected) ? raw[(cut + 1)..] : null;
    }

    /// <summary>
    /// 程序自带的界面文件：相对路径规整后必须还在 root 里面、而且是存在的文件，否则 null。
    /// ../、编码过的 %2e%2e、绝对路径都跳不出去。
    /// </summary>
    public static string? StaticFile(string root, string relative)
    {
        relative = relative.Replace('\\', '/').TrimStart('/');
        if (relative.Length == 0)
        {
            relative = "index.html";
        }
        if (Path.IsPathRooted(relative) || relative.Contains('\0'))
        {
            return null;
        }
        var baseDir = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(baseDir, relative));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(baseDir, comparison) && File.Exists(full) ? full : null;
    }
}
