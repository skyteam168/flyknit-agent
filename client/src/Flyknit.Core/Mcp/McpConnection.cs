using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Flyknit.Core.Mcp;

/// <summary>
/// 按配置选传输方式、握手、拿到工具列表。连上之后用它调工具。
///
/// http 先按 Streamable HTTP 连；对方回 404 / 405（还停在旧版 HTTP+SSE）就自动改用 SSE 再试一次，
/// 和 Claude Code 的做法一样，管理员不用去分清厂商用的是哪一版。
/// </summary>
public sealed class McpConnection : IAsyncDisposable
{
    private McpClient? _client;

    private McpConnection(McpServerConfig config)
    {
        Config = config;
    }

    public McpServerConfig Config { get; }

    /// <summary>这个连接器的日志，可以为空。</summary>
    public McpServerLog? Log { get; private init; }

    /// <summary>连上的时间（自动重启要看它跑了多久：一启动就崩的不反复拉起）。</summary>
    public DateTimeOffset ConnectedAt { get; private set; }

    /// <summary>最近一次健康检查的往返耗时。</summary>
    public TimeSpan? LastLatency { get; set; }
    public McpClient Client => _client ?? throw new InvalidOperationException("还没连上");
    public IReadOnlyList<McpToolInfo> Tools { get; private set; } = Array.Empty<McpToolInfo>();

    /// <summary>实际用的传输方式：http / sse / stdio。</summary>
    public string TransportUsed { get; private set; } = "";

    /// <summary>连接断了（进程退出、对方关了长连接）。</summary>
    public event Action<string>? Closed;

    /// <summary>工具列表变了（对方通知、定时刷新或员工点了刷新），已经重新拉好。列表没变时不触发。</summary>
    public event Action? ToolsChanged;

    /// <summary>最近一次拉到工具列表的时间（连上时、通知后、定时刷新、手动刷新）。</summary>
    public DateTimeOffset ToolsRefreshedAt { get; private set; }

    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    /// <param name="bearer">OAuth 连接器：每次发请求前取一下当前的 access_token（过期会先刷新）。</param>
    /// <param name="runtime">stdio 连接器用的托管运行环境（见 McpRuntimeManager），没有就用这台电脑自己的。</param>
    public static async Task<McpConnection> ConnectAsync(
        McpServerConfig config, HttpClient http, string clientVersion,
        Func<CancellationToken, Task<string?>>? bearer, string? workingDirectory, CancellationToken ct,
        McpRuntimeEnvironment? runtime = null, McpServerLog? log = null)
    {
        var connection = new McpConnection(config) { Log = log };
        async Task<IReadOnlyDictionary<string, string>> Headers(CancellationToken token)
        {
            var headers = new Dictionary<string, string>(config.Headers, StringComparer.OrdinalIgnoreCase);
            if (bearer is not null && await bearer(token) is { Length: > 0 } accessToken)
            {
                headers["Authorization"] = "Bearer " + accessToken;
            }
            return headers;
        }

        switch (config.Transport)
        {
            case "stdio":
                var stdio = new StdioTransport(config, workingDirectory, runtime);
                try
                {
                    await connection.StartAsync(stdio, "stdio", clientVersion, ct);
                }
                catch (McpException) when (BrokenNpxInstall(stdio.StderrTail) is { } broken && TryDeleteDirectory(broken))
                {
                    // npx 上次装到一半被打断，留下缺文件的包，之后每次都会「找不到模块」：删掉重装一次
                    await connection.StartAsync(new StdioTransport(config, workingDirectory, runtime), "stdio", clientVersion, ct);
                }
                break;
            case "sse":
                await connection.StartAsync(new LegacySseTransport(http, ParseUrl(config.Url), Headers), "sse", clientVersion, ct);
                break;
            default:
                var url = ParseUrl(config.Url);
                try
                {
                    await connection.StartAsync(new StreamableHttpTransport(http, url, Headers), "http", clientVersion, ct);
                }
                catch (McpHttpStatusException ex) when (ex.StatusCode is 404 or 405)
                {
                    await connection.StartAsync(new LegacySseTransport(http, url, Headers), "sse", clientVersion, ct);
                }
                break;
        }
        return connection;
    }

    /// <summary>这些命令第一次运行要先下载安装包，经服务器转一道的话一两分钟很正常。</summary>
    private static readonly HashSet<string> PackageRunners = new(StringComparer.OrdinalIgnoreCase)
    {
        "npx", "pnpx", "bunx", "uvx", "pipx", "pnpm", "yarn", "bun", "uv",
    };

    internal static readonly TimeSpan FirstInstallHandshake = TimeSpan.FromMinutes(5);

    internal static bool InstallsPackages(McpServerConfig config) =>
        config.Transport == "stdio" && PackageRunners.Contains(Path.GetFileNameWithoutExtension(config.Command.Trim().Trim('"').Replace('\\', '/').Split('/')[^1]));

    private static readonly Regex NpxDir = new(
        @"(?:file:///(?=[A-Za-z]:)|file://)?((?:[A-Za-z]:)?[\\/][^'""\s]*?[\\/]_npx[\\/][0-9a-fA-F]{8,})[\\/]node_modules[\\/]",
        RegexOptions.Compiled);

    /// <summary>
    /// npx 装到一半被打断（超时被结束、断网），_npx 下留着缺文件的包；npx 看到目录在就不再装，之后每次启动都报找不到模块。
    /// 从错误输出里认出这种情况，返回那个 _npx\&lt;hash&gt; 目录。
    /// </summary>
    internal static string? BrokenNpxInstall(string stderr)
    {
        if (!stderr.Contains("ERR_MODULE_NOT_FOUND", StringComparison.Ordinal) && !stderr.Contains("Cannot find module", StringComparison.Ordinal)
            && !stderr.Contains("Cannot find package", StringComparison.Ordinal))
        {
            return null;
        }
        var m = NpxDir.Match(stderr);
        if (!m.Success)
        {
            return null;
        }
        var dir = Uri.UnescapeDataString(m.Groups[1].Value).Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        return Directory.Exists(dir) ? dir : null;
    }

    private static bool TryDeleteDirectory(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task StartAsync(McpTransport transport, string kind, string clientVersion, CancellationToken ct)
    {
        transport.Log = Log;
        Log?.Write($"开始连接（{kind}）");
        var client = new McpClient(transport, Config.Timeout)
        {
            HandshakeTimeout = InstallsPackages(Config) ? FirstInstallHandshake : null,
        };
        try
        {
            await client.ConnectAsync(clientVersion, ct);
            Tools = await client.ListToolsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log?.Write("连接失败：" + ex.Message);
            var detail = transport is StdioTransport stdio && stdio.StderrTail.Length > 0 && ex is not McpAuthRequiredException
                ? $"{ex.Message}\n{Tail(stdio.StderrTail)}"
                : ex.Message;
            await client.DisposeAsync();
            throw ex switch
            {
                McpAuthRequiredException or McpHttpStatusException => ex,
                McpException when detail == ex.Message => ex,
                HttpRequestException http => new McpException($"连不上 {Config.Name}：{http.Message}", http),
                _ => new McpException(detail, ex),
            };
        }
        _client = client;
        TransportUsed = kind;
        ConnectedAt = DateTimeOffset.Now;
        ToolsRefreshedAt = ConnectedAt;
        Log?.Write($"已连接：{client.ServerName} {client.ServerVersion}，协议 {client.NegotiatedVersion}，{Tools.Count} 个工具");
        client.Closed += reason => Log?.Write("连接断开：" + reason);
        client.Closed += reason => Closed?.Invoke(reason);
        client.ToolsChanged += () => _ = RefreshToolsAsync();
    }

    private async Task RefreshToolsAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await RefreshToolsAsync(cts.Token);
        }
        catch (Exception ex)
        {
            // 拉不到就先用旧的
            Log?.Write("重新拉取工具列表失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 重新拉一次工具列表。有些服务加了工具不发通知（或者推送通道连不上），靠这里定时 / 手动补上，不用断开重连。
    /// 同一时间只拉一次；列表真的变了（增删工具、改了说明或参数）才触发 <see cref="ToolsChanged"/>。
    /// </summary>
    /// <returns>列表有没有变。</returns>
    public async Task<bool> RefreshToolsAsync(CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            var fresh = await Client.ListToolsAsync(ct);
            ToolsRefreshedAt = DateTimeOffset.Now;
            var diff = Diff(Tools, fresh);
            if (diff.Same)
            {
                return false;
            }
            Tools = fresh;
            Log?.Write($"工具列表变了：{diff}，共 {fresh.Count} 个");
            ToolsChanged?.Invoke();
            return true;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>两次工具列表的差别：新增、去掉、说明或参数改了的。</summary>
    public sealed record ToolsDiff(IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string> Changed)
    {
        public bool Same => Added.Count == 0 && Removed.Count == 0 && Changed.Count == 0;

        public override string ToString()
        {
            var parts = new List<string>();
            if (Added.Count > 0) parts.Add("新增 " + string.Join("、", Added));
            if (Removed.Count > 0) parts.Add("去掉 " + string.Join("、", Removed));
            if (Changed.Count > 0) parts.Add("更新 " + string.Join("、", Changed));
            return parts.Count == 0 ? "没有变化" : string.Join("；", parts);
        }
    }

    public static ToolsDiff Diff(IReadOnlyList<McpToolInfo> before, IReadOnlyList<McpToolInfo> after)
    {
        var old = before.GroupBy(t => t.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Signature(g.First()), StringComparer.Ordinal);
        var now = after.GroupBy(t => t.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Signature(g.First()), StringComparer.Ordinal);
        return new ToolsDiff(
            now.Keys.Where(k => !old.ContainsKey(k)).ToList(),
            old.Keys.Where(k => !now.ContainsKey(k)).ToList(),
            now.Where(kv => old.TryGetValue(kv.Key, out var o) && o != kv.Value).Select(kv => kv.Key).ToList());
    }

    private static string Signature(McpToolInfo t) =>
        $"{t.Title}\u0001{t.Description}\u0001{t.InputSchema.ToJsonString()}\u0001{t.ReadOnly}\u0001{t.Destructive}";

    public Task<McpCallResult> CallAsync(string tool, JsonNode? arguments, CancellationToken ct) =>
        Client.CallToolAsync(tool, arguments, ct);

    public Task<TimeSpan> PingAsync(TimeSpan timeout, CancellationToken ct) => Client.PingAsync(timeout, ct);

    private static Uri ParseUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
            ? u
            : throw new McpException($"服务地址不对：{url}");

    private static string Tail(string s) => s.Length <= 600 ? s : "…" + s[^600..];

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }
}
