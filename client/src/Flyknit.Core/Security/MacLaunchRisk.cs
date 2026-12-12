using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Flyknit.Core.Security;

/// <summary>
/// Mac 上 open_app 的启动规则。
///
/// Windows 的 open_app 打开软件、文件不确认，只对 .ps1 / .bat 这类脚本走脚本检查。Mac 上「打开」能直接执行代码的东西更多：
/// 双击 .command / .tool 就在终端里跑，.scpt / .workflow 交给脚本编辑器、自动操作跑，.pkg 是装软件，
/// .mobileconfig 是装描述文件（能改网络、证书）。所以按「打开这个东西会发生什么」分三档：
/// - 网址、普通文件（文档、图片、文件夹）、/Applications 里的普通程序：直接打开；
/// - 脚本类文件：和 Windows 的脚本一样走 <see cref="PermissionRules.ForScript"/>（只读权限不让跑、完全权限自动、其余确认）；
/// - 装软件 / 改系统的文件、终端 / 系统管理 / 远程控制这类程序、不在「应用程序」文件夹里的程序（多半是刚下载的）：每次确认，不能记成规则。
/// 启动参数 Mac 上不传（<c>open -a 终端 某个脚本</c> 就等于运行脚本），由工具自己忽略。
/// </summary>
public static class MacLaunchRisk
{
    /// <summary>打开就会执行代码的文件。</summary>
    public static readonly IReadOnlySet<string> ScriptExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".command", ".tool", ".sh", ".zsh", ".bash", ".csh", ".ksh", ".fish",
        ".scpt", ".scptd", ".applescript", ".workflow", ".action", ".shortcut",
        ".py", ".rb", ".pl", ".php", ".js", ".jxa",
    };

    /// <summary>装软件、装插件、装描述文件、挂载磁盘映像：动系统，每次确认。</summary>
    public static readonly IReadOnlySet<string> InstallExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pkg", ".mpkg", ".dmg", ".mobileconfig", ".prefpane", ".kext", ".systemextension",
        ".saver", ".qlgenerator", ".mdimporter", ".plugin", ".bundle", ".appex", ".xpc", ".terminal",
    };

    /// <summary>能执行命令、改系统、远程控制、管理密码的程序：打开要确认（打开本身不改东西，但后面员工 / AI 可能顺手做了）。</summary>
    public static readonly IReadOnlySet<string> SensitiveApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "terminal", "iterm", "iterm2", "warp", "alacritty", "kitty", "wezterm", "ghostty", "hyper",
        "script editor", "automator", "shortcuts",
        "system settings", "system preferences", "activity monitor", "keychain access", "passwords", "disk utility", "console",
        "installer", "migration assistant", "directory utility", "boot camp assistant", "screen sharing", "remote desktop",
        "microsoft remote desktop", "windows app", "teamviewer", "anydesk", "todesk", "sunloginclient", "向日葵",
    };

    /// <summary>程序装在这几个「应用程序」文件夹里算正常安装的，其余地方（下载、桌面、U 盘）的程序打开要确认。</summary>
    public static bool IsInstalledLocation(string appPath, string? home)
    {
        // 不用 Path.GetFullPath / Path.Combine：Core 的测试也在 Windows 上跑，那里会把 /Applications 变成 D:\Applications
        var full = NormalizePosix(appPath);
        if (full is null)
        {
            return false;
        }
        var roots = new List<string> { "/Applications", "/System/Applications" };
        if (!string.IsNullOrEmpty(home) && NormalizePosix(home) is { } h)
        {
            roots.Add(h.TrimEnd('/') + "/Applications");
        }
        return roots.Any(r => full.StartsWith(r + "/", StringComparison.Ordinal));
    }

    /// <summary>规整 macOS 绝对路径：去掉 .、按 .. 回退、合并多余的 /。不是 / 开头、.. 退到根以上的返回 null。</summary>
    public static string? NormalizePosix(string path)
    {
        var p = (path ?? "").Trim();
        if (!p.StartsWith('/'))
        {
            return null;
        }
        var parts = new List<string>();
        foreach (var seg in p.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
            {
                continue;
            }
            if (seg == "..")
            {
                if (parts.Count == 0)
                {
                    return null;
                }
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(seg);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>程序名统一写法：去掉 .app、大小写、首尾空格（「Script Editor.app」→「script editor」）。</summary>
    public static string AppKey(string name)
    {
        var n = Path.GetFileName(name.Trim().TrimEnd('/'));
        if (n.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            n = n[..^4];
        }
        return n.Trim().ToLowerInvariant();
    }

    /// <summary>打开一个文件或文件夹（不是 .app 程序）。</summary>
    public static PolicyDecision ForFile(CommandPolicy policy, PermissionMode mode, string fullPath)
    {
        var ext = Path.GetExtension(fullPath.TrimEnd('/'));
        if (ScriptExtensions.Contains(ext))
        {
            return PermissionRules.ForScript(policy, mode, fullPath);
        }
        if (InstallExtensions.Contains(ext))
        {
            return PolicyDecision.Confirm($"打开 {Path.GetFileName(fullPath)} 会安装软件或改系统设置，需要确认");
        }
        return PolicyDecision.Auto();
    }

    /// <summary>打开一个程序（appPath 是 .app 的完整路径）。</summary>
    public static PolicyDecision ForApp(string appPath, string? home)
    {
        var key = AppKey(appPath);
        if (SensitiveApps.Contains(key))
        {
            return PolicyDecision.Confirm($"「{Path.GetFileNameWithoutExtension(appPath)}」能执行命令或改系统设置，打开需要确认");
        }
        if (!IsInstalledLocation(appPath, home))
        {
            return PolicyDecision.Confirm($"{appPath} 不在「应用程序」文件夹里（可能是刚下载的程序），打开需要确认");
        }
        return PolicyDecision.Auto();
    }
}
