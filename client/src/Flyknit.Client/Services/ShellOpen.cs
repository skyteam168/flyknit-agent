using System;
using System.Diagnostics;
using System.IO;

namespace Flyknit.Client.Services;

/// <summary>
/// 在系统的文件管理器里打开 / 定位文件，或用默认程序打开文件。Windows 用资源管理器，Mac 用访达（/usr/bin/open）。
/// 以前桥接代码里直接写 explorer.exe，Mac 版共用这份代码，点「在文件夹中显示」「打开文件夹」都没反应。
/// 路径都当一个参数传（ArgumentList），不拼进命令行。
/// </summary>
public static class ShellOpen
{
    /// <summary>在文件管理器里选中这个文件；传的是文件夹就打开它。不存在返回 false。</summary>
    public static bool Reveal(string path)
    {
        if (File.Exists(path))
        {
#if MACOS
            return Run("/usr/bin/open", "-R", path);
#else
            return Run("explorer.exe", $"/select,\"{path}\"");
#endif
        }
        return Directory.Exists(path) && Folder(path);
    }

    /// <summary>打开文件夹（不存在不建）。</summary>
    public static bool Folder(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }
#if MACOS
        return Run("/usr/bin/open", path);
#else
        return Run("explorer.exe", $"\"{path}\"");
#endif
    }

    /// <summary>用系统默认程序打开文件或网址（.pptx → PowerPoint / Keynote）。</summary>
    public static bool Launch(string target)
    {
#if MACOS
        return Run("/usr/bin/open", target);
#else
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"打开失败：{target}", ex);
            return false;
        }
#endif
    }

#if MACOS
    private static bool Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { UseShellExecute = false };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"打开失败：{string.Join(' ', args)}", ex);
            return false;
        }
    }
#else
    private static bool Run(string file, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"打开失败：{arguments}", ex);
            return false;
        }
    }
#endif
}
