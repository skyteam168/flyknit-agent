using System;
using System.IO;
using System.Security;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版开机自启：当前用户的 LaunchAgent（~/Library/LaunchAgents/com.flyknit.buddy.plist），登录时带 --silent 启动。
/// 和 Windows 的 HKCU Run 一样只管这个员工自己，不要管理员权限；以这个文件在不在为准。
/// </summary>
public static class AutoStart
{
    private const string Label = "com.flyknit.buddy";

    private static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist");

    public static bool IsEnabled() => File.Exists(PlistPath);

    public static (bool Ok, string Message) Set(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                File.Delete(PlistPath);
                return (true, "");
            }
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                return (false, "找不到程序路径");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(PlistPath)!);
            File.WriteAllText(PlistPath, Plist(exe));
            Log.Info("开机自启已开启");
            return (true, "");
        }
        catch (Exception ex)
        {
            Log.Warn("设置开机自启失败", ex);
            return (false, $"设置失败：{ex.Message}");
        }
    }

    internal static string Plist(string exe) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{Label}</string>
          <key>ProgramArguments</key>
          <array><string>{SecurityElement.Escape(exe)}</string><string>--silent</string></array>
          <key>RunAtLoad</key><true/>
          <key>ProcessType</key><string>Interactive</string>
        </dict>
        </plist>
        """;
}

/// <summary>Mac 的访达右键菜单是 Info.plist 里登记的「服务」（Mac/MacServices.cs），不用每次启动写；设置关掉时由 MacServices 那边不处理。</summary>
public static class ExplorerMenuRegistration
{
    public static void Apply(bool enabled, string uiLanguage) { }

    public static void Remove() { }
}
