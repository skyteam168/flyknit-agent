using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Security;
using Flyknit.Core.Terminal;

namespace Flyknit.Core.Tools;

public sealed class RunShellTool : ITool
{
    public string Name => "run_shell";

    public string Description => OperatingSystem.IsMacOS()
        ? "在用户的 Mac 上执行 zsh（默认）或 bash 命令并返回输出，默认在工作区目录下执行。只读查询类命令会自动执行，" +
          "其他命令按用户选择的权限处理；对系统有害的命令（如 rm -rf /、diskutil eraseDisk、csrutil disable）会被直接阻止，sudo 一律要员工确认。" +
          "优先使用专用工具处理文件。命令和输出会实时显示在员工界面右侧的「终端」里。"
        : "在用户电脑上执行 PowerShell（默认）或 cmd 命令并返回输出，默认在工作区目录下执行。只读查询类命令会自动执行，" +
          "其他命令按用户选择的权限处理；对系统有害的命令（如 rm -rf、format、修改系统注册表）会被直接阻止。优先使用专用工具处理文件。" +
          "命令和输出会实时显示在员工界面右侧的「终端」里。";

    public JsonObject Parameters => ToolArgs.Schema(
        ("command", "string", "要执行的命令", true),
        ("shell", "string", OperatingSystem.IsMacOS() ? "zsh 或 bash，默认 zsh" : "powershell 或 cmd，默认 powershell", false),
        ("working_directory", "string", "工作目录，默认为工作区", false),
        ("timeout_seconds", "integer", "超时时间（秒），默认 60，最大 600。到时间还没结束：开着「后台命令」时转到后台接着跑（返回编号），否则终止", false),
        ("background", "boolean", "true 表示在后台启动、不等它结束（开发服务器、监听编译这类一直运行的程序），返回编号；之后用 shell_output 看输出、shell_stop 停止。IT 开启「后台命令」才能用", false),
        ("wait_seconds", "integer", "后台启动后先等几秒再返回开头的输出，默认 5，最大 30", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx)
    {
        var wd = args.Str("working_directory");
        string dir;
        try
        {
            dir = wd.Length > 0 ? ctx.ResolvePath(wd) : ctx.WorkingDirectory;
        }
        catch (Exception)
        {
            return PolicyDecision.Blocked("工作目录无效");
        }
        var shell = ShellOf(args);
        var command = args.Str("command");
        // 系统级工具先判：改注册表、建服务和计划任务，是在工作区之外留下长期生效的东西，
        // 权限模式和工作区范围都管不着它
        if (SystemToolPolicy.Evaluate(command, ctx.SystemTools) is { } systemTool)
        {
            return systemTool;
        }
        var decision = PermissionRules.ForCommand(ctx.Policy, ctx.EffectivePermission, ctx.Workspace, command, dir, shell, ctx.TrustedWorkspace);
        // 提到项目参考文件夹（只读）的命令：不是只读命令的，至少要员工确认，也不能记成「以后自动」
        if (decision.Level == RiskLevel.Auto && decision.Effect != CommandEffect.Read && ctx.ReadOnlyFolders.Count > 0
            && (PathResolver.FromCommand(command, dir).Any(p => p.Known && ctx.InReadOnlyFolder(p.Full!))
                // 引号里带空格的路径（"D:\设计 规范\a.css"）解析器会拆开，直接看命令原文里有没有这个文件夹
                || ctx.ReadOnlyFolders.Any(f => command.Contains(f.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))))
        {
            decision = PolicyDecision.Confirm("命令会动到项目的参考文件夹（只读），请确认它只是读取") with { Effect = decision.Effect };
        }
        return ctx.NetworkAllowlist
            ? PermissionRules.ForNetwork(decision, ctx.Policy.Network.EvaluateCommand(command))
            : decision;
    }

    public string Describe(JsonElement args) => $"执行命令：{args.Str("command")}";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var command = args.Required("command");
        var shell = ShellOf(args);
        var wd = args.Str("working_directory");
        var workingDirectory = wd.Length > 0 ? ctx.ResolvePath(wd) : ctx.WorkingDirectory;
        if (!Directory.Exists(workingDirectory))
        {
            return ToolResult.Fail($"工作目录不存在：{workingDirectory}");
        }
        var background = args.Bool("background", false);
        if (background && (ctx.Terminal is null || !ctx.BackgroundCommands))
        {
            return ToolResult.Fail("后台命令没有开启（IT 在安全中心的「后台命令」关着）。请改成普通命令执行（会等它结束），不要启动一直运行的程序。");
        }
        // 没有界面（单测、专家子任务）时用一个只给这条命令用的终端
        var hub = ctx.Terminal ?? new TerminalHub();
        var psi = BuildStartInfo(shell, command);
        psi.WorkingDirectory = workingDirectory;

        if (background)
        {
            return await StartBackgroundAsync(hub, psi, command, shell, args, ctx, ct);
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(args.Int("timeout_seconds", 60), 1, 600));

        // 命令跑的可能是任意程序，产出什么事先不知道，所以前后各扫一次工作目录比对出来
        var tracker = OutputTracker.Snapshot(workingDirectory);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var promoted = false;
        var run = hub.Start(ctx.ConversationId, psi, command, shell, background: false, (line, error) =>
        {
            if (promoted)
            {
                return; // 转到后台后输出只记在终端里（有上限），这里不再攒
            }
            var sb = error ? stderr : stdout;
            lock (sb) sb.AppendLine(line);
        });

        bool finished;
        try
        {
            finished = await TerminalHub.WaitAsync(run, timeout, ct);
        }
        catch (OperationCanceledException)
        {
            hub.Stop(run);
            throw;
        }
        // 跑太久的命令：后台命令开着、还有空位时转到后台接着跑，不杀掉（同 DeepSeek Harness / Claude Code 的做法）。
        // 员工停任务时它也接着跑，和后台启动的一样，可以在终端里停
        if (!finished && ctx.Terminal is not null && ctx.BackgroundCommands && hub.Promote(run))
        {
            promoted = true;
            // 这次结果里已经给了的输出，shell_output 不再重复给
            var sofar = run.ReadNew(ShellOutputTool.MaxChars, out var skipped);
            var note = new StringBuilder();
            note.AppendLine($"命令运行超过 {timeout.TotalSeconds:0} 秒还没结束，已转到后台继续运行，编号 {run.Id}（没有终止）。");
            note.AppendLine("用 shell_output 查看后续输出（可以带 wait_seconds 等它结束），不再需要时用 shell_stop 停掉。");
            if (skipped > 0)
            {
                note.AppendLine($"…（前面省略 {skipped} 个字符）…");
            }
            note.Append(sofar.Length > 0 ? sofar.TrimEnd() : "（暂时还没有输出）");
            return ToolResult.Success(note.ToString());
        }
        if (!finished)
        {
            hub.Stop(run);
            return ToolResult.Fail($"命令执行超时（{timeout.TotalSeconds:0} 秒），已终止。" +
                (ctx.BackgroundCommands && ctx.Terminal is not null ? "一直运行的程序（开发服务器、监听编译）请用 background=true 在后台启动。" : "") +
                $"\n{stdout}");
        }

        var output = new StringBuilder();
        output.AppendLine($"退出码：{run.ExitCode}");
        if (stdout.Length > 0) output.AppendLine(stdout.ToString().TrimEnd());
        if (stderr.Length > 0) output.AppendLine("[错误输出]").AppendLine(stderr.ToString().TrimEnd());
        var produced = tracker?.Changed() ?? Array.Empty<OutputFile>();
        // 命令改了哪些文件：新建的能还原（移到回收站）；改动的事先没备份，只能列出来
        foreach (var f in produced)
        {
            ctx.NoteChange(new FileChange(f.Path, tracker!.Existed(f.Path) ? FileChange.Modified : FileChange.Created, null, Name));
        }
        return new ToolResult(run.ExitCode == 0, output.ToString().TrimEnd())
        {
            Outputs = produced.Select(f => f.Path).ToList(),
        };
    }

    /// <summary>后台启动：等几秒看看开头的输出（启动报错一般这时候就出来了），然后交回去，命令接着跑。</summary>
    private static async Task<ToolResult> StartBackgroundAsync(TerminalHub hub, ProcessStartInfo psi, string command, string shell,
        JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        TerminalRun run;
        try
        {
            run = hub.Start(ctx.ConversationId, psi, command, shell, background: true);
        }
        catch (InvalidOperationException ex)
        {
            return ToolResult.Fail(ex.Message);
        }
        var wait = TimeSpan.FromSeconds(Math.Clamp(args.Int("wait_seconds", 5), 0, 30));
        // 这里取消（员工停了任务）不停后台命令：它本来就该接着跑，员工可以在终端里停
        var exited = await TerminalHub.WaitAsync(run, wait, ct);
        var text = run.ReadNew(ShellOutputTool.MaxChars, out var skipped);
        var sb = new StringBuilder();
        if (exited)
        {
            sb.AppendLine($"命令 {run.Id} 已经结束（退出码：{run.ExitCode?.ToString() ?? "被停止"}），没有留在后台。");
        }
        else
        {
            sb.AppendLine($"已在后台启动，编号 {run.Id}，还在运行。用 shell_output 查看后续输出，用完用 shell_stop 停掉。");
        }
        if (skipped > 0)
        {
            sb.AppendLine($"…（前面省略 {skipped} 个字符）…");
        }
        sb.Append(text.Length > 0 ? text.TrimEnd() : "（暂时还没有输出）");
        return new ToolResult(!exited || run.ExitCode == 0, sb.ToString());
    }

    /// <summary>
    /// 这台电脑上用哪个 Shell。Windows：powershell（默认）/ cmd，和以前一样；
    /// Mac：zsh（系统默认）/ bash；其他系统（单测）：sh。
    /// </summary>
    internal static string ShellOf(JsonElement args)
    {
        var asked = args.Str("shell").Trim().ToLowerInvariant();
        if (OperatingSystem.IsWindows())
        {
            return asked == "cmd" ? "cmd" : "powershell";
        }
        if (OperatingSystem.IsMacOS())
        {
            return asked == "bash" ? "bash" : "zsh";
        }
        return "sh";
    }

    private static ProcessStartInfo BuildStartInfo(string shell, string command)
    {
        if (shell is "zsh" or "bash")
        {
            // 登录 Shell（-l）：从访达、程序坞打开的程序拿到的 PATH 只有 /usr/bin:/bin，
            // Homebrew（/opt/homebrew/bin）、nvm 这些写在 ~/.zprofile 里，不读就找不到 node、python3
            var unix = new ProcessStartInfo(shell == "bash" ? "/bin/bash" : "/bin/zsh");
            unix.ArgumentList.Add("-l");
            unix.ArgumentList.Add("-c");
            unix.ArgumentList.Add(command);
            // 从访达打开的程序没有 LANG：中文文件名、输出会变成 ?? 或转义
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LANG")))
            {
                unix.Environment["LANG"] = "en_US.UTF-8";
            }
            return unix;
        }
        if (!OperatingSystem.IsWindows())
        {
            // 仅用于在非 Windows 环境下运行单元测试
            var sh = new ProcessStartInfo("/bin/sh");
            sh.ArgumentList.Add("-c");
            sh.ArgumentList.Add(command);
            return sh;
        }
        if (shell == "cmd")
        {
            var cmd = new ProcessStartInfo("cmd.exe");
            cmd.ArgumentList.Add("/d");
            cmd.ArgumentList.Add("/s");
            cmd.ArgumentList.Add("/c");
            cmd.ArgumentList.Add("chcp 65001 >nul & " + command);
            return cmd;
        }
        var ps = new ProcessStartInfo("powershell.exe");
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command" })
        {
            ps.ArgumentList.Add(a);
        }
        ps.ArgumentList.Add("[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; $ProgressPreference='SilentlyContinue'; " + command);
        return ps;
    }
}
