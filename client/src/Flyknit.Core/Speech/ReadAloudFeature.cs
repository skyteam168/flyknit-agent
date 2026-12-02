using Flyknit.Core.Hosting;

namespace Flyknit.Core.Speech;

/// <summary>服务端朗读接口的状态：IT 在「模型路由」给「朗读」配了模型才是 Enabled；Languages 是配了音色的语言（zh / en / vi）。</summary>
public sealed record TtsStatus(bool Enabled, IReadOnlyList<string> Languages);

/// <summary>
/// 一段语音。Ok=false 时 Kind 告诉界面怎么办：
/// not_configured / unsupported_language / protected / content_blocked → 这一段改用电脑自带的语音念；
/// busy → 稍后再试（界面也退回本机语音，不让员工干等）；其他 → 提示 Message。
/// </summary>
public sealed record SpeechAudioResult(bool Ok, byte[] Data, string Mime, string Kind, string Message)
{
    public static SpeechAudioResult Fail(string kind, string message) => new(false, Array.Empty<byte>(), "", kind, message);
}

/// <summary>服务端的朗读接口（<see cref="Gateway.FlyknitServerClient"/> 实现）。模型、密钥、音色都在服务端。</summary>
public interface ISpeechSynthesisService
{
    /// <summary>老服务端没有这个接口时返回 null。</summary>
    Task<TtsStatus?> GetTtsStatusAsync(CancellationToken ct);

    Task<SpeechAudioResult> SynthesizeAsync(string text, string language, CancellationToken ct);
}

/// <summary>
/// 朗读回答（docs/read-aloud.md）：界面桥模块。
///
/// - readAloud.status：服务端配没配朗读模型（缓存两分钟，界面每念一条问一次也不会打到服务端）；
/// - readAloud.synthesize：一段文字（界面按句子切好，每段不超过 <see cref="MaxChars"/> 字）→ 音频（base64）。
///
/// 服务端没配、这种语言没音色、这段有受保护信息时，界面自动改用电脑自带的语音（第一期的做法），员工照样能听。
/// </summary>
public sealed class ReadAloudFeature : IBridgeModule
{
    /// <summary>和服务端 tts.MAX_TEXT 一致</summary>
    public const int MaxChars = 500;

    private static readonly TimeSpan StatusTtl = TimeSpan.FromMinutes(2);

    private readonly ISpeechSynthesisService _server;
    private readonly Func<DateTimeOffset> _now;
    private TtsStatus? _status;
    private DateTimeOffset _statusAt;

    public ReadAloudFeature(ISpeechSynthesisService server, Func<DateTimeOffset>? now = null)
    {
        _server = server;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "readAloud.status", "readAloud.synthesize" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "readAloud.status":
            {
                var status = await StatusAsync(ct);
                return new { enabled = status.Enabled, languages = status.Languages };
            }
            case "readAloud.synthesize":
            {
                var text = args.Str("text").Trim();
                if (text.Length == 0)
                {
                    return new { ok = false, kind = "bad_request", message = "没有要朗读的文字" };
                }
                if (text.Length > MaxChars)
                {
                    return new { ok = false, kind = "bad_request", message = $"一次最多朗读 {MaxChars} 字" };
                }
                SpeechAudioResult result;
                try
                {
                    result = await _server.SynthesizeAsync(text, args.OptStr("language") ?? "zh-CN", ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    // 连不上服务器：这一段退回本机语音
                    result = SpeechAudioResult.Fail("busy", "连不上服务器");
                }
                if (result.Kind == "not_configured")
                {
                    // IT 刚撤掉了朗读模型：下次直接用本机语音，不再每段都问
                    _status = new TtsStatus(false, Array.Empty<string>());
                    _statusAt = _now();
                }
                return result.Ok
                    ? new { ok = true, mime = result.Mime, data = Convert.ToBase64String(result.Data) }
                    : new { ok = false, kind = result.Kind, message = result.Message };
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(method), method, null);
        }
    }

    private async Task<TtsStatus> StatusAsync(CancellationToken ct)
    {
        if (_status is { } cached && _now() - _statusAt < StatusTtl)
        {
            return cached;
        }
        TtsStatus status;
        try
        {
            status = await _server.GetTtsStatusAsync(ct) ?? new TtsStatus(false, Array.Empty<string>());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // 服务器暂时连不上：这次按没配处理（用本机语音），不缓存，下次再问
            return new TtsStatus(false, Array.Empty<string>());
        }
        _status = status;
        _statusAt = _now();
        return status;
    }
}
