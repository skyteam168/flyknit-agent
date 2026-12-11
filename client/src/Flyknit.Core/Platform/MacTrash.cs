using System.Runtime.InteropServices;

namespace Flyknit.Core.Platform;

/// <summary>
/// Mac 的废纸篓：调 Foundation 的 -[NSFileManager trashItemAtURL:resultingItemURL:error:]，
/// 和在访达里按 ⌘⌫ 一样，之后能在废纸篓里「放回原处」。
/// 不自己把文件挪进 ~/.Trash：那样没有「放回原处」，外接盘上的文件也会被拷一份到系统盘。
/// 移不进去就抛异常，绝不退回成永久删除。
/// </summary>
public static class MacTrash
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private static readonly Lazy<bool> FoundationLoaded = new(() =>
        NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out _));

    public static void Move(string path)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("只有 Mac 有废纸篓");
        }
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full))
        {
            throw new FileNotFoundException("要删除的文件不存在", full);
        }
        if (!FoundationLoaded.Value)
        {
            throw new IOException("移到废纸篓失败：系统组件加载不了");
        }
        var pool = objc_autoreleasePoolPush();
        try
        {
            var str = Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), Utf8(full, out var buffer));
            Marshal.FreeHGlobal(buffer);
            var url = Send(objc_getClass("NSURL"), sel_registerName("fileURLWithPath:"), str);
            var manager = Send(objc_getClass("NSFileManager"), sel_registerName("defaultManager"));
            if (url == IntPtr.Zero || manager == IntPtr.Zero)
            {
                throw new IOException($"移到废纸篓失败：{full}");
            }
            var error = IntPtr.Zero;
            var ok = SendTrash(manager, sel_registerName("trashItemAtURL:resultingItemURL:error:"), url, IntPtr.Zero, ref error);
            if (!ok)
            {
                throw new IOException($"移到废纸篓失败：{Describe(error) ?? full}");
            }
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    private static IntPtr Utf8(string s, out IntPtr buffer)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s + "\0");
        buffer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        return buffer;
    }

    private static string? Describe(IntPtr nsError)
    {
        if (nsError == IntPtr.Zero)
        {
            return null;
        }
        var desc = Send(nsError, sel_registerName("localizedDescription"));
        var utf8 = desc == IntPtr.Zero ? IntPtr.Zero : Send(desc, sel_registerName("UTF8String"));
        return utf8 == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8);
    }

    [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC)] private static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(ObjC)] private static extern void objc_autoreleasePoolPop(IntPtr pool);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SendTrash(IntPtr receiver, IntPtr selector, IntPtr url, IntPtr resulting, ref IntPtr error);
}
