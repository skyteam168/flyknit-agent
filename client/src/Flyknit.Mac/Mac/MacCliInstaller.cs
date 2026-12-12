using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 命令行 flyknit 在 Mac 上：和程序一起装在 FlyknitBuddy.app/Contents/MacOS/flyknit，
/// 员工在菜单栏点一次「安装 flyknit 命令」，在 /usr/local/bin（系统默认 PATH 里有）放一个指过去的链接（和 VS Code 的 code 命令一样）。
/// 为什么要员工点、要输开机密码：/usr/local/bin 只有管理员能写；Windows 上是安装程序（本来就要管理员）把程序目录加进 PATH。
/// 链接指向 .app 里面：自动升级整个换掉 .app 后路径不变，链接照样能用。能不能用命令行还是看安全中心的「命令行 / IDE 接入」，这里不管。
/// </summary>
internal static class MacCliInstaller
{
    public const string LinkPath = "/usr/local/bin/flyknit";

    /// <summary>程序里带的 flyknit（开发时直接运行、没打进 .app 时没有）。</summary>
    public static string BundledPath => Path.Combine(AppContext.BaseDirectory, "flyknit");

    public static bool Bundled => File.Exists(BundledPath);

    /// <summary>/usr/local/bin/flyknit 已经指向这个程序里的 flyknit。</summary>
    public static bool Installed
    {
        get
        {
            try
            {
                var link = new FileInfo(LinkPath);
                if (!link.Exists && link.LinkTarget is null)
                {
                    return false;
                }
                var target = link.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? link.FullName;
                return string.Equals(Path.GetFullPath(target), Path.GetFullPath(BundledPath), StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 弹系统的管理员密码框，建好链接。员工取消或出错返回 false。
    /// 路径放进 osascript 的参数（argv），用 quoted form 交给 shell，不拼进脚本源码。
    /// </summary>
    public static async Task<bool> InstallAsync()
    {
        if (!Bundled)
        {
            return false;
        }
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("on run argv\n" +
                "do shell script \"/bin/mkdir -p /usr/local/bin && /bin/ln -sf \" & quoted form of (item 1 of argv) & \" " + LinkPath + "\" with administrator privileges\n" +
                "end run");
            psi.ArgumentList.Add(BundledPath);
            using var p = Process.Start(psi);
            if (p is null)
            {
                return false;
            }
            var err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0)
            {
                // -128 = 员工点了取消
                Log.Info($"安装 flyknit 命令没完成（{p.ExitCode}）：{err.Trim()}");
                return false;
            }
            Log.Info($"已安装 flyknit 命令：{LinkPath} → {BundledPath}");
            return Installed;
        }
        catch (Exception ex)
        {
            Log.Warn("安装 flyknit 命令失败", ex);
            return false;
        }
    }
}
