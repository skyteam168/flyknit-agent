using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Flyknit.Core.Runner;

/// <summary>执行节点起容器用的设置（flyknit runner 的参数）。</summary>
public sealed record ContainerOptions
{
    /// <summary>任务容器用的镜像：里面要有 flyknit 命令（见 deploy/runner/Dockerfile）。</summary>
    public string Image { get; init; } = "flyknit-runner:latest";

    /// <summary>容器连哪个 Docker 网络。部署时建一个只能访问公司服务端的网络（见 docs/server-runner-design.md §5）。</summary>
    public string Network { get; init; } = "bridge";

    public string Memory { get; init; } = "1g";
    public string Cpus { get; init; } = "1";
    public int PidsLimit { get; init; } = 256;

    /// <summary>一个任务最多跑多久，超时直接杀掉容器。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(20);

    public string DockerPath { get; init; } = "docker";
}

/// <summary>
/// 每个任务一个一次性容器（docker run --rm）：只读根目录、工作目录是内存盘、去掉所有特权、不能提权、
/// 用 nobody 跑、限内存 / CPU / 进程数。任务包（含短期令牌）走标准输入，不进环境变量和命令行。
/// </summary>
public sealed class ContainerLauncher
{
    /// <summary>runner-exec 用它判断自己在执行节点起的容器里（防止在宿主上误跑）。</summary>
    public const string ContainerMarker = "FLYKNIT_RUNNER_CONTAINER";

    private readonly ContainerOptions _options;

    public ContainerLauncher(ContainerOptions options) => _options = options;

    public static string ContainerName(int taskId) => $"flyknit-task-{taskId}";

    /// <summary>docker run 的参数（纯函数，单测核对每一条隔离设置都在）。</summary>
    public static IReadOnlyList<string> RunArguments(ContainerOptions o, int taskId) => new List<string>
    {
        "run", "--rm", "-i",
        "--name", ContainerName(taskId),
        "--network", o.Network,
        "--read-only",
        "--tmpfs", $"{RunnerExec.ContainerWorkspace}:rw,size=256m,mode=1777",
        "--tmpfs", "/tmp:rw,size=128m,mode=1777",
        "--cap-drop", "ALL",
        "--security-opt", "no-new-privileges",
        "--user", "65534:65534",
        "--memory", o.Memory,
        "--cpus", o.Cpus,
        "--pids-limit", o.PidsLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-e", $"{ContainerMarker}=1",
        "-e", "HOME=/tmp",
        "-e", "DOTNET_CLI_TELEMETRY_OPTOUT=1",
        o.Image,
        "flyknit", "runner-exec",
    };

    /// <summary>起容器跑一个任务，等它把结果写到标准输出。超时、起不来、输出看不懂都当失败。</summary>
    public async Task<RunnerResult> RunAsync(RunnerTask task, string serverUrl, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_options.DockerPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in RunArguments(_options, task.Id))
        {
            psi.ArgumentList.Add(a);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.Timeout);
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("docker 没有启动");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return RunnerResult.Fail("执行节点起不了容器（docker 不可用）：" + ex.Message);
        }
        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new RunnerExecInput { Server = serverUrl, Task = task }));
            process.StandardInput.Close();
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                await KillAsync(task.Id);
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return RunnerResult.Fail(ct.IsCancellationRequested ? "执行节点正在退出，任务没做完" : $"超过 {(int)_options.Timeout.TotalMinutes} 分钟，已停止");
            }
            return ParseOutput(await stdout, await stderr, process.ExitCode);
        }
    }

    /// <summary>取标准输出最后一行 JSON 作为结果；没有就把错误输出的末尾当原因（不含令牌：容器里从不打印它）。</summary>
    public static RunnerResult ParseOutput(string stdout, string stderr, int exitCode)
    {
        var last = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (last is not null && last.StartsWith('{'))
        {
            try
            {
                if (JsonSerializer.Deserialize<RunnerResult>(last) is { } r && r.Status is "succeeded" or "failed")
                {
                    return r;
                }
            }
            catch (JsonException)
            {
            }
        }
        var tail = stderr.Trim();
        tail = tail.Length > 500 ? tail[^500..] : tail;
        return RunnerResult.Fail($"容器异常退出（{exitCode}）" + (tail.Length > 0 ? "：" + tail : ""));
    }

    private async Task KillAsync(int taskId)
    {
        try
        {
            using var kill = Process.Start(new ProcessStartInfo(_options.DockerPath)
            {
                ArgumentList = { "kill", ContainerName(taskId) },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (kill is not null)
            {
                await kill.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
        }
    }
}
