using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 截图提问的「框选一块屏幕」：用系统自带的 screencapture -i（和按 ⌘⇧4 一样的十字框选，Esc 取消），
/// 不自己画遮罩。截下来的图只放在本程序的临时目录里，作为附件交给界面，不上传别处。
///
/// 要「屏幕与系统录音」权限：没有权限时系统只给桌面背景、看不到别的程序的窗口，
/// 所以先用 CGPreflightScreenCaptureAccess 查，没有就请求一次（系统弹提示 / 列进设置）并告诉员工去哪里打开。
/// </summary>
internal static class MacScreenCapture
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightScreenCaptureAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGRequestScreenCaptureAccess();

    /// <summary>有没有截屏权限（10.15 起才有这一说，更早的系统当作有）。</summary>
    public static bool HasAccess()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        try
        {
            return CGPreflightScreenCaptureAccess();
        }
        catch (EntryPointNotFoundException)
        {
            return true;
        }
    }

    /// <summary>请求权限：第一次系统会弹提示，之后只是把程序列进「屏幕与系统录音」等员工打开。</summary>
    public static void RequestAccess()
    {
        try
        {
            CGRequestScreenCaptureAccess();
        }
        catch (Exception ex)
        {
            Log.Warn("请求截屏权限失败", ex);
        }
    }

    /// <summary>打开「系统设置 → 隐私与安全性 → 屏幕录制」（第二次以后系统不再自己弹授权框）。</summary>
    public static void OpenPermissionSettings()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
            psi.ArgumentList.Add("x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture");
            System.Diagnostics.Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("打开屏幕录制设置失败", ex);
        }
    }

    /// <summary>
    /// 让员工框选一块屏幕，返回 PNG 路径；员工按 Esc 取消（或截出来是空的）返回 null。
    /// 路径只由我们生成，参数逐个传给 screencapture，不经过 shell。
    /// </summary>
    public static async Task<string?> CaptureAsync(string tempDir)
    {
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..40] + ".png");
        var psi = new ProcessStartInfo("/usr/sbin/screencapture")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-i"); // 交互式框选（按空格可以切成选窗口）
        psi.ArgumentList.Add("-x"); // 不放快门声
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add("png");
        psi.ArgumentList.Add(path);
        using var process = Process.Start(psi);
        if (process is null)
        {
            return null;
        }
        await process.WaitForExitAsync().ConfigureAwait(false);
        // Esc 取消时 screencapture 不写文件（退出码也可能是 0），以文件为准
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            try { File.Delete(path); } catch { /* 没有就算了 */ }
            return null;
        }
        return path;
    }
}
