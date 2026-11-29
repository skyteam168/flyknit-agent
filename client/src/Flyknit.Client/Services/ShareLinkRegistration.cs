using System;
using System.IO;
using Microsoft.Win32;

namespace Flyknit.Client.Services;

/// <summary>
/// 注册 flyknit:// 链接（当前用户，HKCU，不需要管理员权限）：同事在浏览器里点「在 FlyknitBuddy 中打开」、
/// 或者直接点 flyknit://share/编号，就拉起员工端（已经开着就转给它，见 App 的单实例管道）。
/// 员工端只认 flyknit://share/编号 这一种（Core/Sharing/ShareFeature.FromArgs），别的一律当没有参数。
/// 每次启动按当前程序路径重写一遍：装到别的目录也跟着变。
/// </summary>
public static class ShareLinkRegistration
{
    private const string Key = @"Software\Classes\flyknit";

    public static void Apply()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                return;
            }
            using var root = Registry.CurrentUser.CreateSubKey(Key);
            root.SetValue("", "URL:FlyknitBuddy");
            root.SetValue("URL Protocol", "");
            using (var icon = root.CreateSubKey("DefaultIcon"))
            {
                icon.SetValue("", $"\"{exe}\",0");
            }
            using var command = root.CreateSubKey(@"shell\open\command");
            command.SetValue("", $"\"{exe}\" \"%1\"");
        }
        catch (Exception ex)
        {
            // 组策略禁写注册表之类：点链接拉不起来而已，员工端里粘贴链接照样能打开
            Log.Warn("注册 flyknit:// 链接失败", ex);
        }
    }
}
