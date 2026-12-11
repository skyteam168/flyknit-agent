using System.Diagnostics;
using System.Text;

namespace Flyknit.Core.Platform;

/// <summary>
/// Mac：从访达、程序坞打开的程序，PATH 只有 /usr/bin:/bin:/usr/sbin:/sbin。员工在 ~/.zprofile、~/.zshrc 里配的
/// Homebrew、nvm、pyenv 都读不到，MCP 连接器的 npx / uvx、语言服务、AI 的命令都找不到程序。
/// 和 VS Code 一样：启动时问一次员工的登录 shell 它的 PATH 是什么，合进本程序的 PATH。
///
/// 只拿 PATH，不拿别的环境变量：员工 shell 配置里可能有 API Key、令牌，不能带进本程序（再传给连接器、AI 的命令）。
/// 只认绝对路径的目录（相对路径、空项、「.」会让当前目录里的同名程序被执行）。
/// </summary>
public static class LoginShellPath
{
    private const string Begin = "__FLYKNIT_PATH_BEGIN__";
    private const string End = "__FLYKNIT_PATH_END__";

    /// <summary>员工 shell 配置里的东西可以用它判断「现在是 FlyknitBuddy 在读 PATH」，跳过耗时的初始化。</summary>
    public const string ResolvingVariable = "FLYKNIT_RESOLVING_ENVIRONMENT";

    /// <summary>
    /// 问登录 shell 要 PATH（交互 + 登录：.zprofile、.zshrc 都会读），超时或出错返回 null。
    /// 标准输入是空的，shell 配置里要等输入的东西不会卡住；超时就结束它。
    /// </summary>
    public static async Task<string?> ResolveAsync(string shell, TimeSpan timeout)
    {
        if (!Path.IsPathRooted(shell) || !File.Exists(shell))
        {
            return null;
        }
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        // fish 也认 -i -l -c；tcsh 之类不认的，调用方已经换成 /bin/zsh
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("-l");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"printf '%s%s%s' '{Begin}' \"$PATH\" '{End}'");
        psi.Environment[ResolvingVariable] = "1";
        using var cts = new CancellationTokenSource(timeout);
        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            _ = process.StandardError.ReadToEndAsync(cts.Token); // 不读的话 shell 往错误输出写多了会卡住
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return Extract(await stdout.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>从 shell 的输出里取出标记之间的 PATH（.zshrc 打印的欢迎词之类不算）。</summary>
    public static string? Extract(string output)
    {
        var b = output.LastIndexOf(Begin, StringComparison.Ordinal);
        if (b < 0)
        {
            return null;
        }
        b += Begin.Length;
        var e = output.IndexOf(End, b, StringComparison.Ordinal);
        return e < 0 ? null : output[b..e];
    }

    /// <summary>
    /// 合并：登录 shell 的在前（员工自己选的 node、python 版本优先），再接上本程序原来的，最后补上 Homebrew 的两处
    /// （员工没配 .zprofile 也能找到 brew 装的程序）。去重、只留绝对路径。
    /// </summary>
    public static string Merge(string? login, string? current, Func<string, bool>? directoryExists = null)
    {
        directoryExists ??= Directory.Exists;
        var result = new List<string>();
        void Add(string? entry, bool mustExist)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                return;
            }
            var dir = entry.Trim();
            if (!dir.StartsWith('/') || dir.Contains('\0') || dir.Split('/').Contains(".."))
            {
                return;
            }
            if (dir.Length > 1)
            {
                dir = dir.TrimEnd('/');
            }
            if (result.Contains(dir) || (mustExist && !directoryExists(dir)))
            {
                return;
            }
            result.Add(dir);
        }
        foreach (var d in (login ?? "").Split(':'))
        {
            Add(d, mustExist: false);
        }
        foreach (var d in (current ?? "").Split(':'))
        {
            Add(d, mustExist: false);
        }
        foreach (var d in new[] { "/opt/homebrew/bin", "/opt/homebrew/sbin", "/usr/local/bin" })
        {
            Add(d, mustExist: true);
        }
        foreach (var d in new[] { "/usr/bin", "/bin", "/usr/sbin", "/sbin" })
        {
            Add(d, mustExist: false);
        }
        return string.Join(':', result);
    }

    /// <summary>员工的登录 shell：$SHELL 是 zsh / bash / fish / sh 才用，否则 /bin/zsh。</summary>
    public static string ShellToAsk()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL");
        var name = string.IsNullOrEmpty(shell) ? "" : Path.GetFileName(shell);
        return name is "zsh" or "bash" or "fish" or "sh" && Path.IsPathRooted(shell) && File.Exists(shell) ? shell! : "/bin/zsh";
    }

    /// <summary>问登录 shell 要 PATH 并设到本程序上（之后起的连接器、语言服务、命令都用它）。返回新的 PATH。</summary>
    public static async Task<string> ApplyAsync(TimeSpan timeout)
    {
        var login = await ResolveAsync(ShellToAsk(), timeout).ConfigureAwait(false);
        var merged = Merge(login, Environment.GetEnvironmentVariable("PATH"));
        Environment.SetEnvironmentVariable("PATH", merged);
        return merged;
    }
}
