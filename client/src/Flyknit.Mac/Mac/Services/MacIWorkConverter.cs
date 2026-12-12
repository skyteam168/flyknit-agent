using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Documents;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 上让 Keynote / Pages / Numbers 自己打开文件、另存或导出（read_document 读 iWork 文件、convert_document 用）。
///
/// 做法：固定的 AppleScript 交给系统的 osascript 跑，文件路径作为参数传进去（不拼进脚本，路径里有引号也不会变成代码）。
/// App 原来没开着的，做完就退出；原来开着的不退（员工可能有没存的文稿），只关掉我们打开的那份，不保存。
///
/// 权限：第一次用时系统问「FlyknitBuddy 想要控制 Keynote」（Info.plist 的 NSAppleEventsUsageDescription），
/// 拒绝过的要去「系统设置 → 隐私与安全性 → 自动化」里打开。
/// </summary>
public sealed class MacIWorkConverter : IWorkConverter
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    /// <summary>装了任意一个 iWork App 才有意义；一个都没装时宿主不注册相关能力。</summary>
    public static MacIWorkConverter? CreateIfAvailable()
    {
        var c = new MacIWorkConverter();
        return c.IsInstalled(IWorkApp.Keynote) || c.IsInstalled(IWorkApp.Pages) || c.IsInstalled(IWorkApp.Numbers) ? c : null;
    }

    public bool IsInstalled(IWorkApp app)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        var bundle = IWorkFormats.AppName(app) + ".app";
        var home = Environment.GetEnvironmentVariable("HOME");
        return Directory.Exists(Path.Combine("/Applications", bundle))
               || (home is not null && Directory.Exists(Path.Combine(home, "Applications", bundle)));
    }

    public async Task ConvertAsync(IWorkApp app, string source, string output, string target, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("/usr/bin/osascript")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(Script(app));
        psi.ArgumentList.Add(Path.GetFullPath(source));
        psi.ArgumentList.Add(Path.GetFullPath(output));
        psi.ArgumentList.Add(target);
        using var process = Process.Start(psi) ?? throw new IWorkException("osascript 没启动");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested)
            {
                throw;
            }
            throw new IWorkException($"{IWorkFormats.AppName(app)} 超过 {Timeout.TotalMinutes:0} 分钟没做完，已放弃（文件太大，或者 App 弹了对话框在等人点）");
        }
        if (process.ExitCode != 0)
        {
            throw new IWorkException(Explain(app, (await stderrTask).Trim()));
        }
    }

    /// <summary>osascript 的报错翻成员工看得懂的话；密码、路径以外的东西不会出现在这里。</summary>
    internal static string Explain(IWorkApp app, string error)
    {
        var name = IWorkFormats.AppName(app);
        if (error.Contains("-1743") || error.Contains("Not authorized", StringComparison.OrdinalIgnoreCase) || error.Contains("不允许"))
        {
            return $"没有控制 {name} 的权限：请打开「系统设置 → 隐私与安全性 → 自动化」，在 FlyknitBuddy 下面勾上 {name}，然后再试";
        }
        if (error.Contains("-1728") || error.Contains("-43") || error.Contains("Can’t get") || error.Contains("Can't get"))
        {
            return $"{name} 打不开这个文件（文件不存在、损坏，或者格式不支持）";
        }
        return $"{name} 处理失败：{(error.Length > 300 ? error[..300] : error)}";
    }

    /// <summary>三个 App 导出格式的名字不一样，各写一份；其余一样。</summary>
    internal static string Script(IWorkApp app)
    {
        var (name, office) = app switch
        {
            IWorkApp.Keynote => ("Keynote", "Microsoft PowerPoint"),
            IWorkApp.Pages => ("Pages", "Microsoft Word"),
            _ => ("Numbers", "Microsoft Excel"),
        };
        var officeExt = IWorkFormats.OfficeExtension(app).TrimStart('.');
        return $$"""
            on run argv
                set src to POSIX file (item 1 of argv)
                set dst to POSIX file (item 2 of argv)
                set fmt to item 3 of argv
                set wasRunning to application "{{name}}" is running
                tell application "{{name}}"
                    set doc to open src
                    try
                        if fmt is "{{officeExt}}" then
                            export doc to dst as {{office}}
                        else if fmt is "pdf" then
                            export doc to dst as PDF
                        else
                            save doc in dst
                        end if
                        close doc saving no
                    on error errMsg number errNum
                        try
                            close doc saving no
                        end try
                        if not wasRunning then quit
                        error errMsg number errNum
                    end try
                    if not wasRunning then quit
                end tell
            end run
            """;
    }
}
