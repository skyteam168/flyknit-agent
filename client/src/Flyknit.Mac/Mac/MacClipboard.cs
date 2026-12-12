using System;
using System.Collections.Generic;
using System.IO;
using Flyknit.Client.Mac.Native;

namespace Flyknit.Client.Mac;

/// <summary>
/// 把文件放到剪贴板，和在访达里选中文件按 ⌘C 一样：之后在访达里 ⌘V 是拷贝文件，
/// 在微信、邮件、聊天软件里 ⌘V 是发文件。放的是文件地址（NSURL），不读文件内容。
/// </summary>
internal static class MacClipboard
{
    private static IntPtr Board => ObjC.Send(ObjC.Class("NSPasteboard"), ObjC.Sel("generalPasteboard"));

    /// <summary>换掉剪贴板内容，放上这些文件（不存在的跳过）。返回放了几个。</summary>
    public static int SetFiles(IEnumerable<string> paths) => SetFiles(IntPtr.Zero, paths);

    /// <summary>同上，放到指定的那块剪贴板（空就是系统剪贴板）。</summary>
    public static int SetFiles(IntPtr target, IEnumerable<string> paths)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var urls = ObjC.Send(ObjC.Class("NSMutableArray"), ObjC.Sel("array"));
            var count = 0;
            foreach (var path in paths)
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    continue;
                }
                var url = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.Str(Path.GetFullPath(path)));
                if (url != IntPtr.Zero)
                {
                    ObjC.Send(urls, ObjC.Sel("addObject:"), url);
                    count++;
                }
            }
            if (count == 0)
            {
                return 0;
            }
            var board = target == IntPtr.Zero ? Board : target;
            ObjC.Send(board, ObjC.Sel("clearContents"));
            return ObjC.SendReturnBool(board, ObjC.Sel("writeObjects:"), urls) ? count : 0;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>剪贴板上现在的文件路径（自检用）。</summary>
    public static List<string> ReadFiles() => ReadFiles(IntPtr.Zero);

    /// <summary>某块剪贴板（访达「服务」传过来的那块；空就是系统剪贴板）上的文件路径。</summary>
    public static List<string> ReadFiles(IntPtr board)
    {
        if (board == IntPtr.Zero)
        {
            board = Board;
        }
        var result = new List<string>();
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var items = ObjC.Send(board, ObjC.Sel("pasteboardItems"));
            var n = items == IntPtr.Zero ? 0 : ObjC.SendReturnNInt(items, ObjC.Sel("count"));
            for (nint i = 0; i < n; i++)
            {
                var item = ObjC.SendIndex(items, ObjC.Sel("objectAtIndex:"), (nuint)i);
                var text = ObjC.ToManaged(ObjC.Send(item, ObjC.Sel("stringForType:"), ObjC.Str("public.file-url")));
                if (text is not null && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    result.Add(uri.LocalPath.TrimEnd('/'));
                }
            }
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
        return result;
    }
}
