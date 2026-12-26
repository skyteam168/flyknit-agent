using System.Text;
using System.Text.Json;
using Flyknit.Core.Agent;

namespace Flyknit.Core.Gateway;

/// <summary>
/// 审计记录的发件箱（审计 S-01）：每条记录先追加写进本机文件，再批量上报，报成功了才从文件里删掉。
/// 为什么：胖客户端架构下，员工电脑上发生过什么，服务端唯一的事后来源就是这些审计。以前只在内存里排队，
/// 服务器连不上约 2 分钟（连续失败 5 次）就丢掉这一批，退出时 1 秒内没报完也丢——断网、重启都会留下空白。
/// 现在：断网只退避重试（20 秒起，翻倍，最长 10 分钟），不丢；重启后从文件接着报。
/// 只丢两种：服务端明确说数据本身有问题（4xx，令牌失效 / 超时 / 限流除外），和积压超过上限时最老的。
/// 注意：报成功了但回应丢了的那一批会再报一次（服务端目前不去重）；审计宁可多一条，不能少一条。
/// </summary>
public sealed class AuditOutbox : IAuditSink, IDisposable
{
    /// <summary>最多积压这么多条（断网很久时），再多丢最老的。</summary>
    public const int MaxQueued = 20_000;

    public const int BatchSize = 200;

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new();

    private readonly object _lock = new();
    private readonly List<AuditEntry> _pending = new();
    private readonly Func<IReadOnlyList<AuditEntry>, CancellationToken, Task> _send;
    private readonly string? _file;
    private readonly Action<string, Exception?>? _warn;
    private readonly Func<DateTimeOffset> _now;
    private readonly Timer? _timer;
    private int _flushing;
    private int _failures;
    private DateTimeOffset _retryAt = DateTimeOffset.MinValue;

    /// <param name="send">上报一批（失败抛异常）。</param>
    /// <param name="file">本机发件箱文件；空 = 只在内存（测试用）。</param>
    /// <param name="warn">记日志（失败、丢弃时）。</param>
    /// <param name="timer">按 <see cref="Interval"/> 定时上报；测试里关掉、手动调 <see cref="FlushAsync"/>。</param>
    public AuditOutbox(Func<IReadOnlyList<AuditEntry>, CancellationToken, Task> send, string? file,
        Action<string, Exception?>? warn = null, bool timer = true, Func<DateTimeOffset>? now = null)
    {
        _send = send;
        _file = file;
        _warn = warn;
        _now = now ?? (() => DateTimeOffset.Now);
        Load();
        if (timer)
        {
            // 启动后很快先报一次：上次没报完的接着报
            _timer = new Timer(_ => _ = FlushAsync(), null, TimeSpan.FromSeconds(3), Interval);
        }
    }

    /// <summary>还没报上去的条数。</summary>
    public int Pending
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>连续失败了几次（成功一次清零）。</summary>
    public int Failures => Volatile.Read(ref _failures);

    public void Record(AuditEntry entry)
    {
        lock (_lock)
        {
            _pending.Add(entry);
            if (_pending.Count > MaxQueued)
            {
                var drop = _pending.Count - MaxQueued;
                _pending.RemoveRange(0, drop);
                _warn?.Invoke($"审计积压超过 {MaxQueued} 条，丢掉最早的 {drop} 条", null);
                Rewrite();
            }
            else
            {
                Append(entry);
            }
        }
        if (entry.Decision == "blocked")
        {
            _ = FlushAsync(force: true); // 被阻止的危险命令尽快上报
        }
    }

    /// <summary>
    /// 报一轮：一批一批报到发完，或者遇到失败为止。退避期间不报，除非 force（被阻止的命令、退出时）。
    /// </summary>
    public async Task FlushAsync(bool force = false)
    {
        if (!force && _now() < _retryAt)
        {
            return;
        }
        if (Interlocked.Exchange(ref _flushing, 1) == 1)
        {
            return;
        }
        try
        {
            while (true)
            {
                List<AuditEntry> batch;
                lock (_lock)
                {
                    batch = _pending.Take(BatchSize).ToList();
                }
                if (batch.Count == 0)
                {
                    return;
                }
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await _send(batch, cts.Token).ConfigureAwait(false);
                    Remove(batch);
                    Volatile.Write(ref _failures, 0);
                    _retryAt = DateTimeOffset.MinValue;
                }
                catch (Exception ex) when (Permanent(ex))
                {
                    // 服务端明确拒收这批数据（格式、大小）：重试也不会成功，记日志丢掉，接着报后面的
                    Remove(batch);
                    _warn?.Invoke($"审计上报被服务端拒绝，丢弃 {batch.Count} 条记录", ex);
                }
                catch (Exception ex)
                {
                    var n = Interlocked.Increment(ref _failures);
                    var wait = Backoff(n);
                    _retryAt = _now() + wait;
                    _warn?.Invoke($"审计上报失败（第 {n} 次），{(int)wait.TotalSeconds} 秒后重试，还有 {Pending} 条没报", ex);
                    return;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _flushing, 0);
        }
    }

    /// <summary>第 n 次连续失败后等多久：20 秒起翻倍，最长 10 分钟。</summary>
    public static TimeSpan Backoff(int failures)
    {
        var seconds = Interval.TotalSeconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 10));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
    }

    /// <summary>
    /// 服务端说数据本身有问题的 4xx 才算永久失败。令牌失效（401 / 403）、超时（408）、限流（429）
    /// 都可能过一会儿就好（重新登录、换了令牌），照样留着重试。
    /// </summary>
    public static bool Permanent(Exception ex) =>
        ex is GatewayException { StatusCode: >= 400 and < 500 and not (401 or 403 or 408 or 429) };

    public void Dispose() => _timer?.Dispose();

    private void Remove(List<AuditEntry> sent)
    {
        lock (_lock)
        {
            // 按引用删：报的过程中可能因为积压超限从前面丢过几条，不能按位置删
            var set = new HashSet<AuditEntry>(sent, ReferenceEqualityComparer.Instance);
            _pending.RemoveAll(set.Contains);
            Rewrite();
        }
    }

    private void Load()
    {
        if (_file is null || !File.Exists(_file))
        {
            return;
        }
        try
        {
            foreach (var line in File.ReadLines(_file, Encoding.UTF8))
            {
                if (line.Trim().Length == 0)
                {
                    continue;
                }
                try
                {
                    if (JsonSerializer.Deserialize<AuditEntry>(line, Json) is { } entry)
                    {
                        _pending.Add(entry);
                    }
                }
                catch (JsonException)
                {
                    // 写到一半断电留下的半行：跳过
                }
            }
            if (_pending.Count > MaxQueued)
            {
                _pending.RemoveRange(0, _pending.Count - MaxQueued);
                Rewrite();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke("读取本机审计发件箱失败", ex);
        }
    }

    // 下面两个都在 _lock 里调用。写文件失败不影响办事：记录还在内存里，照样会报，只是重启前没报完会丢

    private void Append(AuditEntry entry)
    {
        if (_file is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.AppendAllText(_file, JsonSerializer.Serialize(entry, Json) + "\n", new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke("写本机审计发件箱失败", ex);
        }
    }

    private void Rewrite()
    {
        if (_file is null)
        {
            return;
        }
        try
        {
            if (_pending.Count == 0)
            {
                File.Delete(_file);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllLines(tmp, _pending.Select(e => JsonSerializer.Serialize(e, Json)), new UTF8Encoding(false));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke("更新本机审计发件箱失败", ex);
        }
    }
}
