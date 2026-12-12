using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Mac;
using Flyknit.Client.Mac.Native;
using Flyknit.Core.Images;

namespace Flyknit.Client.Services;

/// <summary>
/// render_image 的 Mac 实现（Windows 用隐藏的 WebView2，见 Flyknit.Client/Services/HtmlImageRenderer.cs）：
/// 在一个屏幕外的 WKWebView 里打开 AI 写的 HTML，截成 PNG。
/// - 不许连网：WebKit 内容拦截规则把除 about: / data: 以外的地址全拦掉（规则编译不出来就不画，宁可画不了也不放行），
///   页面最前面再加一条内容安全策略兜底（<see cref="HtmlSandbox"/>）；用不落盘的数据存储（没有 Cookie、缓存）；
/// - 按内容算高度，短图 2 倍清晰度、太长 1 倍，超过 16000 像素就算画不了；
/// - 一次只画一张（排队），画完回到空白页。
/// </summary>
public sealed class HtmlImageRenderer : IHtmlImageRenderer
{
    private const int MaxPixels = 16000;
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(15);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IntPtr _window;
    private IntPtr _web;

    public async Task<byte[]?> RenderAsync(string html, int width, CancellationToken ct)
    {
        if (MacMain.Dispatcher is null)
        {
            return null;
        }
        width = Math.Clamp(width, 100, 2400);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var web = await EnsureAsync().ConfigureAwait(false);
            if (web == IntPtr.Zero)
            {
                return null;
            }
            await MacMain.Run(() =>
            {
                SetSize(width, 800);
                ObjC.Send(web, ObjC.Sel("loadHTMLString:baseURL:"), ObjC.Str(HtmlSandbox.WithPolicy(html)), IntPtr.Zero);
                return true;
            }).ConfigureAwait(false);

            // 等页面加载完（document.readyState == complete），最多 15 秒
            var deadline = DateTime.UtcNow + LoadTimeout;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var state = await EvaluateAsync(web, "document.readyState").ConfigureAwait(false);
                if (state == "complete")
                {
                    break;
                }
                if (DateTime.UtcNow > deadline)
                {
                    Log.Warn("排版成图：页面加载超时");
                    return null;
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            await Task.Delay(300, ct).ConfigureAwait(false); // 等字体、布局稳定

            var heightText = await EvaluateAsync(web,
                "Math.ceil(Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0))").ConfigureAwait(false);
            var height = double.TryParse(heightText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var h)
                ? (int)Math.Ceiling(h) : 0;
            if (height <= 0 || height > MaxPixels)
            {
                Log.Warn($"排版成图：页面高度 {height}，画不了");
                return null;
            }
            var scale = height * 2 <= MaxPixels && width * 2 <= 4800 ? 2 : 1;
            await MacMain.Run(() =>
            {
                SetSize(width, height);
                return true;
            }).ConfigureAwait(false);
            await Task.Delay(200, ct).ConfigureAwait(false); // 改大小后等它重新画好

            var image = await SnapshotAsync(web, width, height).ConfigureAwait(false);
            if (image == IntPtr.Zero)
            {
                Log.Warn("排版成图：截图失败");
                return null;
            }
            try
            {
                return await MacMain.Run(() => ToPng(image, width * scale, height * scale)).ConfigureAwait(false);
            }
            finally
            {
                await MacMain.Run(() =>
                {
                    ObjC.Send(image, ObjC.Sel("release"));
                    return true;
                }).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Log.Warn("排版成图失败", ex);
            return null;
        }
        finally
        {
            try
            {
                if (_web != IntPtr.Zero)
                {
                    var web = _web;
                    await MacMain.Run(() =>
                    {
                        ObjC.Send(web, ObjC.Sel("loadHTMLString:baseURL:"), ObjC.Str(""), IntPtr.Zero);
                        return true;
                    }).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn("排版成图：回到空白页失败", ex);
            }
            _gate.Release();
        }
    }

    /// <summary>第一次用时建好：先编译拦截规则（拿不到就返回 0，不画），再建 WKWebView 放进屏幕外的窗口。</summary>
    private async Task<IntPtr> EnsureAsync()
    {
        if (_web != IntPtr.Zero)
        {
            return _web;
        }
        var rules = await MacMain.RunAsync<IntPtr>(done =>
        {
            var store = ObjC.Send(ObjC.Class("WKContentRuleListStore"), ObjC.Sel("defaultStore"));
            var block = ObjCBlock.Create((list, error) =>
                done.TrySetResult(list == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(list, ObjC.Sel("retain"))));
            ObjC.Send(store, ObjC.Sel("compileContentRuleListForIdentifier:encodedContentRuleList:completionHandler:"),
                ObjC.Str("flyknit-render-block-all"), ObjC.Str(HtmlSandbox.BlockAllRules), block);
        }).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        if (rules == IntPtr.Zero)
        {
            Log.Warn("排版成图：网络拦截规则编译失败，不画（不能让页面连网）");
            return IntPtr.Zero;
        }
        return await MacMain.Run(() =>
        {
            var config = ObjC.New("WKWebViewConfiguration");
            ObjC.Send(config, ObjC.Sel("setWebsiteDataStore:"),
                ObjC.Send(ObjC.Class("WKWebsiteDataStore"), ObjC.Sel("nonPersistentDataStore")));
            var content = ObjC.Send(config, ObjC.Sel("userContentController"));
            ObjC.Send(content, ObjC.Sel("addContentRuleList:"), rules);
            var prefs = ObjC.Send(config, ObjC.Sel("preferences"));
            ObjC.SendBool(prefs, ObjC.Sel("setJavaScriptCanOpenWindowsAutomatically:"), false);

            var frame = new ObjC.NSRect(0, 0, 800, 800);
            // initWithFrame:configuration: 第一个参数是结构体，用单独的签名调用
            var web = InitWebView(frame, config);
            ObjC.Send(config, ObjC.Sel("release"));
            // 窗口不在屏幕上时 WebKit 会停止绘制（截出来一片空白）：关掉「窗口被挡住就不画」（有这个接口才调）
            var occlusion = ObjC.Sel("_setWindowOcclusionDetectionEnabled:");
            if (ObjC.SendReturnBool(web, ObjC.Sel("respondsToSelector:"), occlusion))
            {
                ObjC.SendBool(web, occlusion, false);
            }

            // 无边框、放在屏幕外、不出现在程序坞和窗口列表里
            var window = ObjC.SendRect(ObjC.Send(ObjC.Class("NSWindow"), ObjC.Sel("alloc")),
                ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), frame, 0, 2, false);
            ObjC.SendBool(window, ObjC.Sel("setReleasedWhenClosed:"), false);
            ObjC.SendBool(window, ObjC.Sel("setExcludedFromWindowsMenu:"), true);
            ObjC.SendBool(window, ObjC.Sel("setIgnoresMouseEvents:"), true);
            // 屏幕外的窗口不属于任何屏幕，WebKit 按什么色彩空间画说不准（CI 上纯红画成了 255,38,0）：明确用 sRGB
            ObjC.Send(window, ObjC.Sel("setColorSpace:"), ObjC.Send(ObjC.Class("NSColorSpace"), ObjC.Sel("sRGBColorSpace")));
            ObjC.Send(window, ObjC.Sel("setContentView:"), web);
            ObjC.SendPoint(window, ObjC.Sel("setFrameOrigin:"), new ObjC.NSPoint { X = -30000, Y = -30000 });
            ObjC.Send(window, ObjC.Sel("orderBack:"), IntPtr.Zero);
            _window = window;
            _web = web;
            return web;
        }).ConfigureAwait(false);
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendRectObj(IntPtr receiver, IntPtr selector, ObjC.NSRect rect, IntPtr obj);

    private static IntPtr InitWebView(ObjC.NSRect frame, IntPtr config) =>
        SendRectObj(ObjC.Send(ObjC.Class("WKWebView"), ObjC.Sel("alloc")), ObjC.Sel("initWithFrame:configuration:"), frame, config);

    private void SetSize(int width, int height)
    {
        ObjC.SendSize(_window, ObjC.Sel("setContentSize:"), new ObjC.NSSize { Width = width, Height = height });
        ObjC.SendRect(_web, ObjC.Sel("setFrame:"), new ObjC.NSRect(0, 0, width, height));
        ObjC.SendPoint(_window, ObjC.Sel("setFrameOrigin:"), new ObjC.NSPoint { X = -30000, Y = -30000 });
    }

    /// <summary>跑一段脚本，结果转成字符串（数字、字符串都行），出错返回 null。</summary>
    private static Task<string?> EvaluateAsync(IntPtr web, string script) =>
        MacMain.RunAsync<string?>(done =>
        {
            var block = ObjCBlock.Create((result, error) =>
            {
                string? text = null;
                if (result != IntPtr.Zero)
                {
                    var description = ObjC.Send(result, ObjC.Sel("description"));
                    text = ObjC.ToManaged(description);
                }
                done.TrySetResult(error == IntPtr.Zero ? text : null);
            });
            ObjC.Send(web, ObjC.Sel("evaluateJavaScript:completionHandler:"), ObjC.Str(script), block);
        }).WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>截下 (0,0,width,height) 这一块，返回 NSImage（已 retain，用完要 release）。</summary>
    internal static Task<IntPtr> SnapshotAsync(IntPtr web, int width, int height) =>
        MacMain.RunAsync<IntPtr>(done =>
        {
            var config = ObjC.New("WKSnapshotConfiguration");
            ObjC.SendRect(config, ObjC.Sel("setRect:"), new ObjC.NSRect(0, 0, width, height));
            ObjC.Send(config, ObjC.Sel("setSnapshotWidth:"), ObjC.Number(width));
            var block = ObjCBlock.Create((image, error) =>
                done.TrySetResult(image == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(image, ObjC.Sel("retain"))));
            ObjC.Send(web, ObjC.Sel("takeSnapshotWithConfiguration:completionHandler:"), config, block);
            ObjC.Send(config, ObjC.Sel("release"));
        }).WaitAsync(TimeSpan.FromSeconds(20));

    /// <summary>NSImage 画到 pixelWidth×pixelHeight 的位图上（白底），存成 PNG。</summary>
    internal static byte[]? ToPng(IntPtr image, int pixelWidth, int pixelHeight)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        var space = IntPtr.Zero;
        var context = IntPtr.Zero;
        var scaled = IntPtr.Zero;
        try
        {
            var cg = ObjC.Send(image, ObjC.Sel("CGImageForProposedRect:context:hints:"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (cg == IntPtr.Zero)
            {
                return null;
            }
            // 用 sRGB 画、PNG 也标成 sRGB：截图是屏幕的色彩空间（多半是 Display P3），用「设备 RGB」画会偏色
            // （#ff0000 在真 Mac 上变成了 255,38,0），换到别的电脑、发到微信里颜色就不对了
            space = SrgbSpace();
            LogSpaceOnce(cg);
            context = CGBitmapContextCreate(IntPtr.Zero, (nuint)pixelWidth, (nuint)pixelHeight, 8, 0, space, 1 /* PremultipliedLast */);
            if (context == IntPtr.Zero)
            {
                return null;
            }
            var all = new ObjC.NSRect(0, 0, pixelWidth, pixelHeight);
            CGContextSetRGBFillColor(context, 1, 1, 1, 1);
            CGContextFillRect(context, all);
            CGContextSetInterpolationQuality(context, 3 /* High */);
            CGContextDrawImage(context, all, cg);
            scaled = CGBitmapContextCreateImage(context);
            var rep = ObjC.Send(ObjC.Send(ObjC.Class("NSBitmapImageRep"), ObjC.Sel("alloc")), ObjC.Sel("initWithCGImage:"), scaled);
            var data = ObjC.SendUIntObj(rep, ObjC.Sel("representationUsingType:properties:"), 4 /* PNG */,
                ObjC.New("NSDictionary"));
            ObjC.Send(rep, ObjC.Sel("release"));
            if (data == IntPtr.Zero)
            {
                return null;
            }
            var length = (int)ObjC.SendReturnNInt(data, ObjC.Sel("length"));
            var bytes = new byte[length];
            Marshal.Copy(ObjC.Send(data, ObjC.Sel("bytes")), bytes, 0, length);
            return bytes;
        }
        finally
        {
            if (scaled != IntPtr.Zero) CGImageRelease(scaled);
            if (context != IntPtr.Zero) CGContextRelease(context);
            if (space != IntPtr.Zero) CGColorSpaceRelease(space);
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    private static int _spaceLogged;

    /// <summary>第一次截图时记一下截图带的色彩空间（查偏色用）。</summary>
    private static void LogSpaceOnce(IntPtr cg)
    {
        if (Interlocked.Exchange(ref _spaceLogged, 1) != 0)
        {
            return;
        }
        var space = CGImageGetColorSpace(cg);
        var name = space == IntPtr.Zero ? IntPtr.Zero : CGColorSpaceCopyName(space);
        Log.Info($"截图色彩空间：{(name == IntPtr.Zero ? "(没有名字)" : ObjC.ToManaged(name))}，{CGImageGetWidth(cg)}x{CGImageGetHeight(cg)}");
        if (name != IntPtr.Zero)
        {
            CFRelease(name);
        }
    }

    [DllImport(CoreGraphics)] private static extern IntPtr CGImageGetColorSpace(IntPtr image);
    [DllImport(CoreGraphics)] private static extern IntPtr CGColorSpaceCopyName(IntPtr space);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetWidth(IntPtr image);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetHeight(IntPtr image);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern void CFRelease(IntPtr cf);

    /// <summary>sRGB 色彩空间（要 CGColorSpaceRelease）。拿不到时退回设备 RGB。</summary>
    private static IntPtr SrgbSpace()
    {
        var lib = NativeLibrary.Load(CoreGraphics);
        if (NativeLibrary.TryGetExport(lib, "kCGColorSpaceSRGB", out var symbol))
        {
            var name = Marshal.ReadIntPtr(symbol);
            var space = CGColorSpaceCreateWithName(name);
            if (space != IntPtr.Zero)
            {
                return space;
            }
        }
        return CGColorSpaceCreateDeviceRGB();
    }

    [DllImport(CoreGraphics)] private static extern IntPtr CGColorSpaceCreateWithName(IntPtr name);

    [DllImport(CoreGraphics)] private static extern IntPtr CGColorSpaceCreateDeviceRGB();
    [DllImport(CoreGraphics)] private static extern void CGColorSpaceRelease(IntPtr space);
    [DllImport(CoreGraphics)] private static extern IntPtr CGBitmapContextCreate(IntPtr data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, IntPtr space, uint bitmapInfo);
    [DllImport(CoreGraphics)] private static extern void CGContextSetRGBFillColor(IntPtr context, double r, double g, double b, double a);
    [DllImport(CoreGraphics)] private static extern void CGContextFillRect(IntPtr context, ObjC.NSRect rect);
    [DllImport(CoreGraphics)] private static extern void CGContextSetInterpolationQuality(IntPtr context, int quality);
    [DllImport(CoreGraphics)] private static extern void CGContextDrawImage(IntPtr context, ObjC.NSRect rect, IntPtr image);
    [DllImport(CoreGraphics)] private static extern IntPtr CGBitmapContextCreateImage(IntPtr context);
    [DllImport(CoreGraphics)] private static extern void CGContextRelease(IntPtr context);
    [DllImport(CoreGraphics)] private static extern void CGImageRelease(IntPtr image);
}
