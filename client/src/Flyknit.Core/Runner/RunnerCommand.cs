using System.Globalization;
using System.Text.Json;
using Flyknit.Core.Gateway;
using Flyknit.Core.Headless;

namespace Flyknit.Core.Runner;

/// <summary>flyknit runner 的参数。</summary>
public sealed record RunnerOptions
{
    public string Server { get; init; } = "";
    public string RegisterCode { get; init; } = "";
    public string ConfigPath { get; init; } = RunnerConfig.DefaultPath();
    public int Parallel { get; init; }
    public ContainerOptions Container { get; init; } = new();

    public const string Usage = """
        flyknit runner：服务端执行池的执行节点（Linux，需要 Docker）。docs/server-runner-design.md

          第一次：flyknit runner --server https://服务器地址 --register 登记码
          以后：  flyknit runner

          --server URL       公司服务端地址（登记后记住）
          --register CODE    后台「运维 → 执行池」生成的一次性登记码
          --image IMAGE      任务容器镜像（默认 flyknit-runner:latest）
          --network NET      任务容器连的 Docker 网络（默认 bridge；建议建一个只能访问服务端的网络）
          --timeout MIN      一个任务最多跑几分钟（默认 20）
          --parallel N       本机最多同时跑几个（默认按后台设置）
          --config PATH      令牌保存位置（默认 ~/.config/flyknit-runner/runner.json，权限 600）
        也可以用环境变量 FLYKNIT_RUNNER_TOKEN 给令牌（这时不写文件）。
        """;

    public static (RunnerOptions? Options, string Error) Parse(IReadOnlyList<string> args)
    {
        var o = new RunnerOptions();
        var c = new ContainerOptions();
        for (var i = 0; i < args.Count; i++)
        {
            string Next() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} 后面缺少值");
            try
            {
                switch (args[i])
                {
                    case "--server": o = o with { Server = Next().TrimEnd('/') }; break;
                    case "--register": o = o with { RegisterCode = Next().Trim() }; break;
                    case "--config": o = o with { ConfigPath = Next() }; break;
                    case "--image": c = c with { Image = Next() }; break;
                    case "--network": c = c with { Network = Next() }; break;
                    case "--timeout":
                        c = c with { Timeout = TimeSpan.FromMinutes(Positive(Next(), "--timeout", 240)) };
                        break;
                    case "--parallel": o = o with { Parallel = Positive(Next(), "--parallel", 8) }; break;
                    default: return (null, $"不认识的参数：{args[i]}");
                }
            }
            catch (ArgumentException ex)
            {
                return (null, ex.Message);
            }
        }
        if (o.Server.Length > 0 && !(Uri.TryCreate(o.Server, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
        {
            return (null, "--server 要写完整地址，例如 https://flyknit.example.com");
        }
        return (o with { Container = c }, "");
    }

    private static int Positive(string value, string name, int max) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= max
            ? n
            : throw new ArgumentException($"{name} 要写 1 到 {max} 之间的整数");
}

/// <summary>节点登记后保存的东西：服务端地址和节点令牌（文件权限 600，Linux 没有 DPAPI）。</summary>
public sealed class RunnerConfig
{
    public string Server { get; set; } = "";
    public string Token { get; set; } = "";
    public int MaxParallel { get; set; } = 2;

    public static string DefaultPath()
    {
        var home = Environment.GetEnvironmentVariable("FLYKNIT_RUNNER_HOME");
        if (string.IsNullOrEmpty(home))
        {
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "flyknit-runner");
        }
        return Path.Combine(home, "runner.json");
    }

    public static RunnerConfig Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<RunnerConfig>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // 先收紧权限再写令牌
        }
        File.WriteAllText(tmp, JsonSerializer.Serialize(this));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>flyknit runner / flyknit runner-exec 的实现（Cli 只接标准输入输出和 Ctrl+C）。</summary>
public static class RunnerCommand
{
    public static async Task<int> RunNodeAsync(IReadOnlyList<string> args, TextWriter log, string version, CancellationToken ct)
    {
        var (options, error) = RunnerOptions.Parse(args);
        if (options is null)
        {
            await log.WriteLineAsync($"flyknit runner：{error}\n\n{RunnerOptions.Usage}");
            return ExitCodes.Usage;
        }
        var config = RunnerConfig.Load(options.ConfigPath);
        var server = options.Server.Length > 0 ? options.Server : config.Server;
        if (server.Length == 0)
        {
            await log.WriteLineAsync("flyknit runner：第一次运行要用 --server 指定公司服务端地址\n\n" + RunnerOptions.Usage);
            return ExitCodes.Usage;
        }
        var envToken = Environment.GetEnvironmentVariable("FLYKNIT_RUNNER_TOKEN");
        if (options.RegisterCode.Length > 0)
        {
            try
            {
                var reg = await RunnerClient.RegisterAsync(new HttpClient(), server, options.RegisterCode, version, ct);
                config = new RunnerConfig { Server = server, Token = reg.Token, MaxParallel = reg.MaxParallel };
                config.Save(options.ConfigPath);
                await log.WriteLineAsync($"已登记为执行节点「{reg.Name}」（编号 {reg.NodeId}），令牌保存在 {options.ConfigPath}");
            }
            catch (Exception ex) when (ex is RunnerException or HttpRequestException)
            {
                await log.WriteLineAsync($"登记失败：{ex.Message}");
                return ExitCodes.NotSignedIn;
            }
        }
        var token = !string.IsNullOrEmpty(envToken) ? envToken : config.Token;
        if (string.IsNullOrEmpty(token))
        {
            await log.WriteLineAsync("还没登记：先在后台「运维 → 执行池」新建节点拿登记码，再运行 flyknit runner --server 地址 --register 登记码");
            return ExitCodes.NotSignedIn;
        }
        var parallel = options.Parallel > 0 ? options.Parallel : Math.Max(1, config.MaxParallel);
        var client = new RunnerClient(new HttpClient(), server, token);
        var launcher = new ContainerLauncher(options.Container);
        await log.WriteLineAsync($"执行节点已启动：{server}，最多同时 {parallel} 个任务，镜像 {options.Container.Image}，网络 {options.Container.Network}");
        return await LoopAsync(client, (task, c) => launcher.RunAsync(task, server, c), parallel, log, ct);
    }

    /// <summary>领任务 → 每个任务起一个容器 → 回报。令牌不认了就退出（等 IT 处理），网络问题就等一会再来。</summary>
    public static async Task<int> LoopAsync(RunnerClient client, Func<RunnerTask, CancellationToken, Task<RunnerResult>> run,
        int parallel, TextWriter log, CancellationToken ct, TimeSpan? retryDelay = null)
    {
        var active = new List<Task>();
        var delay = retryDelay ?? TimeSpan.FromSeconds(10);
        while (!ct.IsCancellationRequested)
        {
            active.RemoveAll(t => t.IsCompleted);
            if (active.Count >= parallel)
            {
                await Task.WhenAny(active).WaitAsync(ct).ContinueWith(_ => { }, CancellationToken.None);
                continue;
            }
            IReadOnlyList<RunnerTask> tasks;
            try
            {
                tasks = await client.TakeAsync(wait: 25, running: active.Count, ct);
            }
            catch (RunnerException ex) when (ex.Unauthorized)
            {
                await log.WriteLineAsync($"服务端不认这个执行节点了（{ex.Message}）。请在后台重新生成登记码后重新登记");
                await Task.WhenAll(active).ContinueWith(_ => { }, CancellationToken.None);
                return ExitCodes.NotSignedIn;
            }
            catch (Exception ex) when (ex is RunnerException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                await log.WriteLineAsync($"领任务失败，{delay.TotalSeconds:0} 秒后再试：{ex.Message}");
                await Task.Delay(delay, ct).ContinueWith(_ => { }, CancellationToken.None);
                continue;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            foreach (var task in tasks)
            {
                active.Add(RunOneAsync(client, run, task, log, ct));
            }
        }
        await Task.WhenAll(active).ContinueWith(_ => { }, CancellationToken.None);
        return ExitCodes.Interrupted;
    }

    private static async Task RunOneAsync(RunnerClient client, Func<RunnerTask, CancellationToken, Task<RunnerResult>> run,
        RunnerTask task, TextWriter log, CancellationToken ct)
    {
        await log.WriteLineAsync($"开始任务 {task.Id}（{task.Channel}）");
        RunnerResult result;
        try
        {
            result = await run(task, ct);
        }
        catch (Exception ex)
        {
            result = RunnerResult.Fail("执行节点出错：" + ex.Message);
        }
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await client.FinishAsync(task.Id, result, CancellationToken.None);
                await log.WriteLineAsync($"任务 {task.Id} 完成：{result.Status}");
                return;
            }
            catch (Exception ex) when (ex is RunnerException or HttpRequestException or TaskCanceledException)
            {
                await log.WriteLineAsync($"任务 {task.Id} 回报失败（第 {attempt} 次）：{ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// 容器里：从标准输入读任务包，跑完把结果写成一行 JSON 到标准输出。只在执行节点起的容器里跑
    /// （看 <see cref="ContainerLauncher.ContainerMarker"/>），不在宿主上直接跑：宿主上的文件工具会碰到节点自己的令牌。
    /// </summary>
    public static async Task<int> ExecAsync(TextReader stdin, TextWriter stdout, TextWriter stderr, CancellationToken ct,
        HttpMessageHandler? handler = null, string workspace = RunnerExec.ContainerWorkspace)
    {
        if (Environment.GetEnvironmentVariable(ContainerLauncher.ContainerMarker) != "1")
        {
            await stderr.WriteLineAsync("runner-exec 只在执行节点起的容器里运行（由 flyknit runner 调用），不要直接运行");
            return ExitCodes.Usage;
        }
        RunnerExecInput? input;
        try
        {
            input = JsonSerializer.Deserialize<RunnerExecInput>(await stdin.ReadToEndAsync(ct));
        }
        catch (JsonException)
        {
            input = null;
        }
        if (input is null || input.Server.Length == 0 || input.Task.Token.Length == 0)
        {
            await WriteResult(stdout, RunnerResult.Fail("任务包不完整"));
            return ExitCodes.Usage;
        }
        var server = new FlyknitServerClient(handler is null ? new HttpClient() : new HttpClient(handler), input.Server, input.Task.Token);
        var gateway = new RecordingGateway(server);
        var audit = new BufferedAudit();
        var result = await RunnerExec.RunAsync(input.Task, gateway, audit, workspace, ct);
        await audit.FlushAsync(server, msg => stderr.WriteLine(msg));
        await WriteResult(stdout, result);
        return result.Status == "succeeded" ? ExitCodes.Ok : ExitCodes.NotCompleted;
    }

    private static async Task WriteResult(TextWriter stdout, RunnerResult result)
    {
        await stdout.WriteLineAsync(JsonSerializer.Serialize(result));
        await stdout.FlushAsync();
    }
}
