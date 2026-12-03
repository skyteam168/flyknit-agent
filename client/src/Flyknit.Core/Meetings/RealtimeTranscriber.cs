using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Flyknit.Core.Meetings;

/// <summary>识别服务推回来的一条：partial（这句还在说）/ final（定稿）/ error / closed。时间是这一段开始以来的毫秒。</summary>
/// <remarks>Speaker：模型做了说话人分离时的编号（0、1、2…），没有是 -1。</remarks>
public sealed record TranscriptEvent(string Type, string Text = "", long Begin = 0, long End = 0, string Kind = "", string Message = "", int Speaker = -1);

/// <summary>一段实时转写（开始 → 送音频 → 结束）。暂停后继续是新的一段。</summary>
public interface IRealtimeTranscriber : IAsyncDisposable
{
    /// <summary>识别结果、出错、结束都从这里来（在后台线程上）</summary>
    event Action<TranscriptEvent>? Event;

    /// <summary>连上并开始；服务端拒绝（没开、没配、额度用完）时抛 <see cref="MeetingException"/>。</summary>
    Task StartAsync(string language, CancellationToken ct);

    Task SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct);

    /// <summary>说完了：等服务端把最后几句定稿、关掉连接（最多等 timeout）。</summary>
    Task StopAsync(TimeSpan timeout);
}

public sealed class MeetingException : Exception
{
    public MeetingException(string message, string kind = "asr_failed") : base(message) => Kind = kind;

    public string Kind { get; }
}

/// <summary>
/// 经我们的服务端做实时转写（server/app/routers/speech.py 的 /api/v1/speech/realtime）。
/// 设备令牌在请求头里；上游是哪家、密钥是什么，员工电脑不知道。
/// </summary>
public sealed class ServerRealtimeTranscriber : IRealtimeTranscriber
{
    private readonly Func<CancellationToken, Task<WebSocket>> _connect;
    private readonly SemaphoreSlim _send = new(1, 1);
    private WebSocket? _ws;
    private Task? _reader;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ServerRealtimeTranscriber(Func<CancellationToken, Task<WebSocket>> connect) => _connect = connect;

    public event Action<TranscriptEvent>? Event;

    public async Task StartAsync(string language, CancellationToken ct)
    {
        try
        {
            _ws = await _connect(ct);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException)
        {
            throw new MeetingException("连不上服务器，录音会继续保存，转写稍后重试", "offline");
        }
        await SendText(JsonSerializer.Serialize(new { type = "start", language }), ct);
        // 第一条回应：ready 才算开始；其余是服务端拒绝的原因
        var first = await ReadMessage(ct) ?? throw new MeetingException("服务器没有回应", "offline");
        var evt = Parse(first);
        if (evt.Type != "ready")
        {
            throw new MeetingException(evt.Message.Length > 0 ? evt.Message : "转写没有开始", evt.Kind.Length > 0 ? evt.Kind : "asr_failed");
        }
        _reader = Task.Run(ReadLoop);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
    {
        if (_ws is not { State: WebSocketState.Open })
        {
            return;
        }
        await _send.WaitAsync(ct);
        try
        {
            await _ws.SendAsync(pcm, WebSocketMessageType.Binary, true, ct);
        }
        finally
        {
            _send.Release();
        }
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        if (_ws is not { State: WebSocketState.Open })
        {
            return;
        }
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await SendText("{\"type\":\"stop\"}", cts.Token);
            await _closed.Task.WaitAsync(cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or TimeoutException)
        {
            // 等不到最后几句就算了：录音文件是完整的
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws is { State: WebSocketState.Open })
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
            }
        }
        catch (Exception)
        {
        }
        _ws?.Dispose();
        _send.Dispose();
    }

    private async Task ReadLoop()
    {
        try
        {
            while (true)
            {
                var text = await ReadMessage(CancellationToken.None);
                if (text is null)
                {
                    break;
                }
                var evt = Parse(text);
                Event?.Invoke(evt);
                if (evt.Type == "closed")
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            Event?.Invoke(new TranscriptEvent("error", Kind: "offline", Message: "和服务器的连接断了，录音会继续保存"));
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    private async Task SendText(string text, CancellationToken ct)
    {
        await _send.WaitAsync(ct);
        try
        {
            await _ws!.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task<string?> ReadMessage(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await _ws!.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage)
            {
                return r.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(ms.ToArray()) : "";
            }
        }
    }

    public static TranscriptEvent Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string S(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            long L(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
            var speaker = root.TryGetProperty("speaker", out var sp) && sp.ValueKind == JsonValueKind.Number && sp.TryGetInt32(out var n) ? n : -1;
            return new TranscriptEvent(S("type"), S("text"), L("begin"), L("end"), S("kind"), S("message"), speaker);
        }
        catch (JsonException)
        {
            return new TranscriptEvent("");
        }
    }
}
