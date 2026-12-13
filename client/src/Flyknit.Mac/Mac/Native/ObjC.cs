using System;
using System.Runtime.InteropServices;

namespace Flyknit.Client.Mac.Native;

/// <summary>
/// 最小的 Objective-C 运行时调用：菜单栏图标、藏起 / 叫回窗口要用 AppKit，Photino 没有这些接口。
/// objc_msgSend 每种参数组合单独声明一个（Apple 芯片上不能当可变参数调）。只能在主线程上用。
/// </summary>
internal static class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";

    [DllImport(Lib)] public static extern IntPtr objc_getClass(string name);
    [DllImport(Lib)] public static extern IntPtr sel_registerName(string name);
    [DllImport(Lib)] public static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, IntPtr extraBytes);
    [DllImport(Lib)] public static extern void objc_registerClassPair(IntPtr cls);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool class_addMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);
    [DllImport(Lib)] public static extern IntPtr object_getClass(IntPtr obj);
    [DllImport(Lib)] public static extern IntPtr class_replaceMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);
    [DllImport(Lib)] public static extern IntPtr class_getName(IntPtr cls);
    [DllImport(Lib)] public static extern IntPtr class_getMethodImplementation(IntPtr cls, IntPtr sel);
    [DllImport(Lib)] public static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(Lib)] public static extern void objc_autoreleasePoolPop(IntPtr pool);

    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a, IntPtr b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a, IntPtr b, IntPtr c);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a, IntPtr b, IntPtr c, IntPtr d);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendNInt(IntPtr receiver, IntPtr selector, nint a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendDouble(IntPtr receiver, IntPtr selector, double a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendBool(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendSize(IntPtr receiver, IntPtr selector, NSSize a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SendReturnBool(IntPtr receiver, IntPtr selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SendReturnBool(IntPtr receiver, IntPtr selector, IntPtr a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern nint SendReturnNInt(IntPtr receiver, IntPtr selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern double SendReturnDouble(IntPtr receiver, IntPtr selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendUIntObj(IntPtr receiver, IntPtr selector, nuint a, IntPtr b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendNIntNInt(IntPtr receiver, IntPtr selector, nint a, nint b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendIndex(IntPtr receiver, IntPtr selector, nuint index);

    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendFloat(IntPtr receiver, IntPtr selector, float a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendRect(IntPtr receiver, IntPtr selector, NSRect a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendRect(IntPtr receiver, IntPtr selector, NSRect a, [MarshalAs(UnmanagedType.I1)] bool b, [MarshalAs(UnmanagedType.I1)] bool c);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendRect(IntPtr receiver, IntPtr selector, NSRect a, nuint b, nuint c, [MarshalAs(UnmanagedType.I1)] bool d);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendRectBool(IntPtr receiver, IntPtr selector, NSRect a, [MarshalAs(UnmanagedType.I1)] bool b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendPoint(IntPtr receiver, IntPtr selector, NSPoint a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendColor(IntPtr receiver, IntPtr selector, double r, double g, double b, double a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendRect(IntPtr receiver, IntPtr selector, NSRect a, nuint b, IntPtr c, IntPtr d);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendObjDouble(IntPtr receiver, IntPtr selector, IntPtr a, double b);
    /// <summary>+[NSEvent mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:]</summary>
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendMouseEvent(IntPtr receiver, IntPtr selector, nuint type, NSPoint location, nuint flags, double timestamp, nint windowNumber, IntPtr context, nint eventNumber, nint clickCount, float pressure);
    /// <summary>performSelector:withObject:afterDelay: 这类（SEL, id, double）。</summary>
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendSelObjDouble(IntPtr receiver, IntPtr selector, IntPtr sel, IntPtr obj, double delay);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern NSSize SendReturnSize(IntPtr receiver, IntPtr selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern NSPoint SendReturnPoint(IntPtr receiver, IntPtr selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern NSRect SendReturnRectArm(IntPtr receiver, IntPtr selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend_stret")] private static extern void SendReturnRectStret(out NSRect result, IntPtr receiver, IntPtr selector);

    /// <summary>返回 NSRect 的消息：Intel 上大结构体要走 objc_msgSend_stret，Apple 芯片上走普通的。</summary>
    public static NSRect SendReturnRect(IntPtr receiver, IntPtr selector)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            SendReturnRectStret(out var rect, receiver, selector);
            return rect;
        }
        return SendReturnRectArm(receiver, selector);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NSPoint
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NSRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;

        public NSRect(double x, double y, double width, double height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public bool Contains(double x, double y) => x >= X && x <= X + Width && y >= Y && y <= Y + Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NSSize
    {
        public double Width;
        public double Height;
    }

    public static IntPtr Class(string name) => objc_getClass(name);

    public static IntPtr Sel(string name) => sel_registerName(name);

    /// <summary>C# 字符串 → NSString（autorelease 的）。</summary>
    public static IntPtr Str(string value)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(value);
        try
        {
            return Send(Class("NSString"), Sel("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    public static string ClassName(IntPtr obj) => Marshal.PtrToStringUTF8(class_getName(object_getClass(obj))) ?? "";

    public static string? ToManaged(IntPtr nsString) =>
        nsString == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(nsString, Sel("UTF8String")));

    /// <summary>sRGB 颜色 → CGColor（给 CALayer 用）。</summary>
    public static IntPtr CgColor(byte r, byte g, byte b, double alpha = 1) =>
        Send(SendColor(Class("NSColor"), Sel("colorWithSRGBRed:green:blue:alpha:"), r / 255.0, g / 255.0, b / 255.0, alpha), Sel("CGColor"));

    public static IntPtr Number(double value) => SendDouble(Class("NSNumber"), Sel("numberWithDouble:"), value);

    public static IntPtr New(string cls) => Send(Send(Class(cls), Sel("alloc")), Sel("init"));

    public static IntPtr App => Send(Class("NSApplication"), Sel("sharedApplication"));
}
