using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Flyknit.Core.Platform;

/// <summary>本机文件服务给出的一次响应。Body 由服务负责关掉。</summary>
public sealed record LocalResponse(int Status, string ContentType = "text/plain", Stream? Body = null, long? Length = null, string? ContentRange = null, string? CacheControl = null)
{
    public static readonly LocalResponse NotFound = new(404);
}

/// <summary>
/// Mac 外壳给界面提供资料库文件、视频、通知图片用的本机服务（Windows 上由 WebView2 拦截 https://files|media|notices.flyknit.local 提供）。
/// WKWebView 的自定义协议接口（Photino）只能一次给出整块数据、没有状态码和分段读取，视频没法拖进度、大文件要整个读进内存，
/// 所以在 127.0.0.1 上开一个只给自己用的 HTTP 服务：
/// - 只监听本机回环地址，端口随机；
/// - 地址里带每次启动随机生成的口令（/{口令}/files/…），口令对不上一律 404，别的程序、网页猜不到；
/// - 只认 Host 是 127.0.0.1:端口 的请求（挡 DNS 重绑定）；只接受 GET / HEAD；
/// - 内容由宿主按 ID / 令牌去找（资料库索引、媒体令牌、通知媒体），地址里给不了任意路径。
/// 宿主发给界面的消息里把 https://{files|media|notices}.flyknit.local/ 换成这里的地址（<see cref="ToPage"/>），
/// 界面发回来的再换回去（<see cref="FromPage"/>），共用的桥接代码和 Windows 都不用改。
/// </summary>
public sealed class LocalFileServer : IDisposable
{
    /// <summary>Windows 的虚拟主机名 → 这里的路径前缀</summary>
    public static readonly IReadOnlyDictionary<string, string> Hosts = new Dictionary<string, string>
    {
        ["files.flyknit.local"] = "files",
        ["media.flyknit.local"] = "media",
        ["notices.flyknit.local"] = "notices",
    };

    public delegate Task<LocalResponse> Handler(string kind, string rest, string query, string? range, CancellationToken ct);

    private readonly HttpListener _listener;
    private readonly Handler _handler;
    private readonly string[] _origins;
    private readonly CancellationTokenSource _stop = new();

    public int Port { get; }
    public string Token { get; }

    /// <summary>界面里用的地址前缀，如 http://127.0.0.1:52011/{口令}/</summary>
    public string Base => $"http://127.0.0.1:{Port}/{Token}/";

    private LocalFileServer(HttpListener listener, int port, string token, Handler handler, string[] origins)
    {
        _listener = listener;
        Port = port;
        Token = token;
        _handler = handler;
        _origins = origins;
    }

    /// <summary>开服务。allowedOrigins：界面页面的来源（Mac 是 app://localhost），回 CORS 头用（PDF 预览用 fetch 取文件）。</summary>
    public static LocalFileServer Start(Handler handler, params string[] allowedOrigins)
    {
        // 端口被别的程序抢先占了就换一个再试
        for (var attempt = 0; ; attempt++)
        {
            var port = FreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException) when (attempt < 4)
            {
                listener.Close();
                continue;
            }
            var server = new LocalFileServer(listener, port, NewToken(), handler, allowedOrigins);
            _ = server.LoopAsync();
            return server;
        }
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>宿主 → 界面：虚拟主机地址换成本机服务地址。</summary>
    public string ToPage(string json) => Rewrite(json, Base, toPage: true);

    /// <summary>界面 → 宿主：本机服务地址换回虚拟主机地址（宿主按原来的地址认）。</summary>
    public string FromPage(string json) => Rewrite(json, Base, toPage: false);

    public static string Rewrite(string text, string baseUrl, bool toPage)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        var sb = new StringBuilder(text);
        foreach (var (host, kind) in Hosts)
        {
            var virtualUrl = $"https://{host}/";
            var local = $"{baseUrl}{kind}/";
            if (toPage)
            {
                sb.Replace(virtualUrl, local);
            }
            else
            {
                sb.Replace(local, virtualUrl);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 拆请求路径：/{口令}/{类型}/{其余}。口令不对、类型不认识返回 null。
    /// 口令按固定时间比较，不让人一位一位试出来。
    /// </summary>
    public static (string Kind, string Id)? Route(string absolutePath, string token)
    {
        var parts = (absolutePath ?? "").TrimStart('/').Split('/', 3);
        if (parts.Length < 3)
        {
            return null;
        }
        var given = Encoding.UTF8.GetBytes(parts[0]);
        var want = Encoding.UTF8.GetBytes(token);
        if (given.Length != want.Length || !CryptographicOperations.FixedTimeEquals(given, want))
        {
            return null;
        }
        if (!Hosts.Values.Contains(parts[1]))
        {
            return null;
        }
        var rest = Uri.UnescapeDataString(parts[2]);
        // 只给 ID / 令牌，不许再带路径
        if (rest.Length == 0 || rest.Contains('/') || rest.Contains('\\') || rest.Contains(".."))
        {
            return null;
        }
        return (parts[1], rest);
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }
            catch (Exception)
            {
                continue;
            }
            _ = Task.Run(() => ServeAsync(ctx));
        }
    }

    private async Task ServeAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        Stream? body = null;
        try
        {
            var origin = req.Headers["Origin"];
            if (origin is not null && _origins.Contains(origin, StringComparer.Ordinal))
            {
                res.Headers["Access-Control-Allow-Origin"] = origin;
                res.Headers["Vary"] = "Origin";
            }
            if (!string.Equals(req.UserHostName, $"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 404;
                return;
            }
            if (req.HttpMethod == "OPTIONS")
            {
                res.Headers["Access-Control-Allow-Methods"] = "GET, HEAD";
                res.Headers["Access-Control-Allow-Headers"] = "Range";
                res.StatusCode = 204;
                return;
            }
            if (req.HttpMethod is not ("GET" or "HEAD") || Route(req.Url?.AbsolutePath ?? "", Token) is not { } route)
            {
                res.StatusCode = 404;
                return;
            }
            var reply = await _handler(route.Kind, route.Id, req.Url?.Query ?? "", req.Headers["Range"], _stop.Token).ConfigureAwait(false);
            body = reply.Body;
            res.StatusCode = reply.Status;
            res.ContentType = reply.ContentType;
            res.Headers["Accept-Ranges"] = "bytes";
            res.Headers["Cache-Control"] = reply.CacheControl ?? "no-cache";
            res.Headers["X-Content-Type-Options"] = "nosniff";
            if (reply.ContentRange is { Length: > 0 } contentRange)
            {
                res.Headers["Content-Range"] = contentRange;
            }
            if (reply.Length is { } length)
            {
                res.ContentLength64 = length;
            }
            if (body is not null && req.HttpMethod == "GET")
            {
                await body.CopyToAsync(res.OutputStream, 64 * 1024, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 视频拖进度时浏览器会掐掉正在传的请求，这里写失败是正常的
        }
        finally
        {
            body?.Dispose();
            try
            {
                res.Close();
            }
            catch (Exception)
            {
                // 对方已经断开
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (Exception)
        {
            // 退出时关不干净也无所谓
        }
    }
}

/// <summary>
/// 拖进窗口的文件：WKWebView 里的页面只拿得到文件名和大小，拿不到磁盘路径。
/// 外壳在原生层（WKWebView 的 performDragOperation:）记下这次真实拖进来的路径，页面报上来名字和大小，按这两项对上。
/// 页面只能从「刚刚真的拖进来的那几个」里挑，造不出别的路径——和 Windows 由 WebView2 给出路径是同一个程度。
/// </summary>
public sealed class DropRegistry
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private List<string> _paths = new();
    private DateTimeOffset _at;

    /// <summary>拖进来之后多久内认（页面处理 drop 事件到发消息一般在一秒内）</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    public DropRegistry(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.UtcNow);

    public void Record(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            _paths = paths.Where(p => !string.IsNullOrEmpty(p)).ToList();
            _at = _now();
        }
    }

    /// <summary>
    /// 页面报上来的 (名字, 大小) 换成路径。每个路径只用一次；名字对不上、大小对不上（文件夹不比大小）、过期的不给。
    /// </summary>
    public List<string> Match(IEnumerable<(string Name, long Size)> wanted, Func<string, long?>? sizeOf = null)
    {
        sizeOf ??= SizeOf;
        var result = new List<string>();
        lock (_gate)
        {
            if (_paths.Count == 0 || _now() - _at > Window)
            {
                return result;
            }
            foreach (var (name, size) in wanted)
            {
                var hit = _paths.FirstOrDefault(p =>
                    string.Equals(Path.GetFileName(p.TrimEnd('/')), name, StringComparison.Ordinal)
                    && (sizeOf(p) is not { } actual || actual == size));
                if (hit is not null)
                {
                    result.Add(hit);
                    _paths.Remove(hit);
                }
            }
        }
        return result;
    }

    /// <summary>文件的大小；文件夹返回 null（页面上文件夹的 size 不可靠，不比）</summary>
    private static long? SizeOf(string path) => File.Exists(path) ? new FileInfo(path).Length : null;
}
