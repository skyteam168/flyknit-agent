using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// Mac 登录时确认「是这台 Mac 的主人本人」：系统自带的 LocalAuthentication，弹系统自己的框，
/// 有指纹（触控 ID）按指纹，没有就输这台 Mac 的开机密码（LAPolicyDeviceOwnerAuthentication）。
/// 密码由系统核对，我们拿不到、不经过网络。对应 Windows 的「本机账号输一次 Windows 密码」（WindowsLogon.Verify）。
/// </summary>
internal static unsafe class MacLocalAuth
{
    private const string Lib = "/System/Library/Frameworks/LocalAuthentication.framework/LocalAuthentication";
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private const nint DeviceOwnerAuthentication = 2; // 指纹或开机密码

    public enum Outcome
    {
        Ok,
        Cancelled,
        Failed,
    }

    /// <summary>这台 Mac 能不能用系统确认（自检用；正常的 Mac 都能，至少有开机密码）。</summary>
    public static bool Available(out string? reason)
    {
        reason = null;
        if (!Load())
        {
            reason = "LocalAuthentication 加载不了";
            return false;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var context = ObjC.New("LAContext");
            IntPtr error = IntPtr.Zero;
            var ok = CanEvaluate(context, ObjC.Sel("canEvaluatePolicy:error:"), DeviceOwnerAuthentication, &error);
            if (!ok && error != IntPtr.Zero)
            {
                reason = ObjC.ToManaged(ObjC.Send(error, ObjC.Sel("localizedDescription")));
            }
            ObjC.Send(context, ObjC.Sel("release"));
            return ok;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>弹系统的确认框，等员工按指纹 / 输密码。reason 显示在框里（「FlyknitBuddy 正在尝试……」）。</summary>
    public static Task<(Outcome Outcome, string? Message)> ConfirmAsync(string reason)
    {
        var tcs = new TaskCompletionSource<(Outcome, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Load())
        {
            tcs.SetResult((Outcome.Failed, "LocalAuthentication 加载不了"));
            return tcs.Task;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var context = ObjC.New("LAContext");
            // 回调：^(BOOL success, NSError *error)。ObjCBlock 的回调按两个指针收，BOOL 在第一个参数的最低字节
            var block = ObjCBlock.Create((success, error) =>
            {
                try
                {
                    if (((long)success & 0xFF) != 0)
                    {
                        tcs.TrySetResult((Outcome.Ok, null));
                        return;
                    }
                    var code = error == IntPtr.Zero ? 0 : (long)ObjC.SendReturnNInt(error, ObjC.Sel("code"));
                    var text = error == IntPtr.Zero ? null : ObjC.ToManaged(ObjC.Send(error, ObjC.Sel("localizedDescription")));
                    // LAErrorUserCancel -2、SystemCancel -4、AppCancel -9、UserFallback -3（不会出现：这个策略自己就有密码）
                    var cancelled = code is -2 or -3 or -4 or -9;
                    tcs.TrySetResult((cancelled ? Outcome.Cancelled : Outcome.Failed, text));
                }
                finally
                {
                    ObjC.Send(context, ObjC.Sel("release"));
                }
            });
            Evaluate(context, ObjC.Sel("evaluatePolicy:localizedReason:reply:"), DeviceOwnerAuthentication, ObjC.Str(reason), block);
        }
        catch (Exception ex)
        {
            Log.Warn("Mac 身份确认出错", ex);
            tcs.TrySetResult((Outcome.Failed, ex.Message));
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
        return tcs.Task;
    }

    private static bool _loaded;

    private static bool Load()
    {
        if (_loaded)
        {
            return true;
        }
        try
        {
            NativeLibrary.Load(Lib);
            _loaded = ObjC.Class("LAContext") != IntPtr.Zero;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            _loaded = false;
        }
        return _loaded;
    }

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CanEvaluate(IntPtr receiver, IntPtr selector, nint policy, IntPtr* error);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void Evaluate(IntPtr receiver, IntPtr selector, nint policy, IntPtr reason, IntPtr reply);
}
