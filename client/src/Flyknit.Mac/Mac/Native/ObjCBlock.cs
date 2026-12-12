using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Flyknit.Client.Mac.Native;

/// <summary>
/// Objective-C 的 block（WebKit 的完成回调都要传 block）。这里只做两种：
/// - 自己造一个「收两个对象参数」的回调 block 传给系统（<see cref="Create"/>），比如 evaluateJavaScript:completionHandler:；
/// - 调用系统传进来的 block（<see cref="Invoke"/>）。
/// 造出来的 block 标成「全局 block」：系统 copy / release 它都是空操作，不会去动我们的内存；
/// 回调按 block 的地址找到对应的 C# 方法，用过一次后过一会儿再释放（系统可能在调用后还 release 一下）。
/// </summary>
internal static class ObjCBlock
{
    private const int IsGlobal = 1 << 28;
    private const int HasSignature = 1 << 30;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Callback2(IntPtr block, IntPtr a, IntPtr b);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CallNInt(IntPtr block, nint value);

    private static readonly Callback2 Trampoline = OnInvoke;
    private static readonly IntPtr TrampolinePtr = Marshal.GetFunctionPointerForDelegate(Trampoline);
    private static readonly ConcurrentDictionary<IntPtr, Action<IntPtr, IntPtr>> Handlers = new();
    private static readonly IntPtr Signature = Marshal.StringToHGlobalAnsi("v@?@@");
    private static IntPtr _globalIsa;

    private static IntPtr GlobalIsa
    {
        get
        {
            if (_globalIsa == IntPtr.Zero)
            {
                var lib = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
                _globalIsa = NativeLibrary.GetExport(lib, "_NSConcreteGlobalBlock");
            }
            return _globalIsa;
        }
    }

    /// <summary>造一个 ^(id a, id b) 回调 block。只会被调用一次（完成回调）。</summary>
    public static IntPtr Create(Action<IntPtr, IntPtr> handler)
    {
        // 布局：isa(8) flags(4) reserved(4) invoke(8) descriptor(8)，后面紧跟 descriptor：reserved(8) size(8) signature(8)
        var mem = Marshal.AllocHGlobal(32 + 24);
        Marshal.WriteIntPtr(mem, 0, GlobalIsa);
        Marshal.WriteInt32(mem, 8, IsGlobal | HasSignature);
        Marshal.WriteInt32(mem, 12, 0);
        Marshal.WriteIntPtr(mem, 16, TrampolinePtr);
        Marshal.WriteIntPtr(mem, 24, mem + 32);
        Marshal.WriteInt64(mem, 32, 0);
        Marshal.WriteInt64(mem, 40, 32);
        Marshal.WriteIntPtr(mem, 48, Signature);
        Handlers[mem] = handler;
        return mem;
    }

    private static void OnInvoke(IntPtr block, IntPtr a, IntPtr b)
    {
        if (!Handlers.TryRemove(block, out var handler))
        {
            return;
        }
        try
        {
            handler(a, b);
        }
        catch (Exception ex)
        {
            Flyknit.Client.Services.Log.Warn("系统回调处理出错", ex);
        }
        // 系统调用完可能还会 release 它（全局 block 是空操作，但会读 flags），过一会儿再释放
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => Marshal.FreeHGlobal(block), TaskScheduler.Default);
    }

    /// <summary>没被调用就不用了（比如发起调用本身失败）：直接释放。</summary>
    public static void Discard(IntPtr block)
    {
        if (Handlers.TryRemove(block, out _))
        {
            Marshal.FreeHGlobal(block);
        }
    }

    /// <summary>调用系统传进来的 ^(NSInteger) block（比如 decisionHandler）。</summary>
    public static void Invoke(IntPtr block, nint value)
    {
        var fn = Marshal.ReadIntPtr(block, 16);
        Marshal.GetDelegateForFunctionPointer<CallNInt>(fn)(block, value);
    }
}
