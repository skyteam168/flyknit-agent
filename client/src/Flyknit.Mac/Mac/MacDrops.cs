using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;
using Flyknit.Core.Platform;

namespace Flyknit.Client.Mac;

/// <summary>
/// 把文件拖进主窗口：WKWebView 里的页面拿得到文件内容、名字和大小，拿不到磁盘路径（Windows 的 WebView2 会给路径）。
/// 这里接管网页视图的 performDragOperation:，在交给 WKWebView 之前从拖动剪贴板里记下真实路径（Core 的 DropRegistry），
/// 页面发消息时报上名字和大小，宿主按这两项对回路径，再走和 Windows 一样的附件 / 上传流程。
/// 页面只能从刚刚真的拖进来的那几个里挑，造不出别的路径。
/// </summary>
internal static unsafe class MacDrops
{
    public static readonly DropRegistry Registry = new();

    private static IntPtr _original;

    public static bool Installed { get; private set; }

    /// <summary>主窗口里的 WKWebView（分享长图截图也用它）。没找到是 0。</summary>
    public static IntPtr WebView { get; private set; }

    /// <summary>主窗口建好后调。找不到网页视图返回 false（拖进来的文件照旧当成没附件）。</summary>
    public static bool Install(IntPtr nsWindow)
    {
        if (nsWindow == IntPtr.Zero || Installed)
        {
            return Installed;
        }
        var web = FindWebView(ObjC.Send(nsWindow, ObjC.Sel("contentView")), 0);
        if (web == IntPtr.Zero)
        {
            Log.Warn("没找到网页视图，拖入文件用不了");
            return false;
        }
        WebView = web;
        var cls = ObjC.object_getClass(web);
        var sel = ObjC.Sel("performDragOperation:");
        // 先拿到现在生效的实现（可能是父类 WKWebView 的），换掉之后由我们转交
        var inherited = ObjC.class_getMethodImplementation(cls, sel);
        var previous = ObjC.class_replaceMethod(cls, sel, (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&PerformDrag, "c@:@");
        _original = previous != IntPtr.Zero ? previous : inherited;
        Installed = _original != IntPtr.Zero;
        Log.Info($"已接管拖入文件（{ObjC.ClassName(web)}）");
        return Installed;
    }

    private static IntPtr FindWebView(IntPtr view, int depth)
    {
        if (view == IntPtr.Zero || depth > 6)
        {
            return IntPtr.Zero;
        }
        if (ObjC.SendReturnBool(view, ObjC.Sel("isKindOfClass:"), ObjC.Class("WKWebView")))
        {
            return view;
        }
        var subviews = ObjC.Send(view, ObjC.Sel("subviews"));
        var count = ObjC.SendReturnNInt(subviews, ObjC.Sel("count"));
        for (nint i = 0; i < count; i++)
        {
            var found = FindWebView(ObjC.SendIndex(subviews, ObjC.Sel("objectAtIndex:"), (nuint)i), depth + 1);
            if (found != IntPtr.Zero)
            {
                return found;
            }
        }
        return IntPtr.Zero;
    }

    [UnmanagedCallersOnly]
    private static byte PerformDrag(IntPtr self, IntPtr cmd, IntPtr info)
    {
        try
        {
            var paths = Paths(info);
            Registry.Record(paths);
            Log.Info($"拖进窗口 {paths.Length} 个文件");
        }
        catch (Exception ex)
        {
            Log.Warn("读取拖入的文件失败", ex);
        }
        return _original != IntPtr.Zero
            ? ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)_original)(self, cmd, info)
            : (byte)0;
    }

    /// <summary>拖动剪贴板里的文件路径（只要本机文件，网址不要）。悬浮球也用这个。</summary>
    internal static string[] Paths(IntPtr info)
    {
        var board = ObjC.Send(info, ObjC.Sel("draggingPasteboard"));
        var classes = ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), ObjC.Class("NSURL"));
        var urls = ObjC.Send(board, ObjC.Sel("readObjectsForClasses:options:"), classes, IntPtr.Zero);
        if (urls == IntPtr.Zero)
        {
            return Array.Empty<string>();
        }
        var list = new List<string>();
        var count = ObjC.SendReturnNInt(urls, ObjC.Sel("count"));
        for (nint i = 0; i < count; i++)
        {
            var url = ObjC.SendIndex(urls, ObjC.Sel("objectAtIndex:"), (nuint)i);
            if (ObjC.SendReturnBool(url, ObjC.Sel("isFileURL")) && ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("path"))) is { Length: > 0 } path)
            {
                list.Add(path);
            }
        }
        return list.ToArray();
    }

    /// <summary>
    /// 页面发来的消息里带的 __files（名字、大小，macHost.ts 加的）对回真实路径。没有就返回 null。
    /// </summary>
    public static IReadOnlyList<object>? Resolve(string json)
    {
        if (!json.Contains("\"__files\"", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("__files", out var files) || files.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }
            var wanted = new List<(string, long)>();
            foreach (var f in files.EnumerateArray())
            {
                var name = f.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var size = f.TryGetProperty("size", out var s) && s.TryGetInt64(out var v) ? v : -1;
                wanted.Add((name, size));
            }
            var paths = Registry.Match(wanted);
            if (paths.Count < wanted.Count)
            {
                Log.Warn($"拖入的文件有 {wanted.Count - paths.Count} 个对不上（超时或不是从窗口拖进来的），已忽略");
            }
            var result = new List<object>();
            foreach (var p in paths)
            {
                result.Add(new Compat.CoreWebView2File { Path = p });
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn("解析拖入文件失败", ex);
            return null;
        }
    }
}
