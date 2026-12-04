namespace Flyknit.Core.Voice;

/// <summary>打断判断的参数（毫秒、满量程 0~1 的 RMS）。</summary>
public sealed record BargeInTiming
{
    /// <summary>开始念之后这么久不判断（播放刚开始音量不稳）。</summary>
    public int GraceMs { get; init; } = 400;

    /// <summary>
    /// 扬声器的声音传到麦克风、再进录音缓冲要一会儿，房间里还有余音：拿最近这么久里扬声器最响的那一下来比。
    /// 太短时两句之间的余音会被当成人声（AI 被自己的声音打断）。
    /// </summary>
    public int EchoWindowMs { get; init; } = 600;

    /// <summary>麦克风比「预计的回声」响这么多倍才算有人说话（3 倍约 10 分贝；外放时宁可晚点打断）。</summary>
    public double OverEcho { get; init; } = 3.0;

    /// <summary>麦克风至少这么响（RMS）才算有人说话；也要高过底噪的 3 倍。</summary>
    public double MinLevel { get; init; } = 0.015;

    /// <summary>最近 <see cref="WindowMs"/> 里有这么久是人声才打断（咳嗽、关门不算）。</summary>
    public int SpeechMs { get; init; } = 400;

    public int WindowMs { get; init; } = 600;

    /// <summary>
    /// 一开始假设麦克风收到的回声和扬声器一样响（外放、麦克风离得近时差不多就是这样），宁可晚点打断也不要被自己的声音打断；
    /// 念几句之后按实际收到的回声往下调（戴耳机时几乎收不到，很快降到底）。
    /// </summary>
    public double InitialCoupling { get; init; } = 1.0;
}

/// <summary>
/// 全双工打断（docs/voice-chat.md 第二期）：AI 念回答时，员工开口就停下来听。
///
/// 难点是麦克风也会收到电脑自己念的声音（回声）。这里不做完整的回声消除，而是做「双讲检测」：
/// 同时录扬声器正在放的声音（系统环回），估计「扬声器这么响时麦克风会收到多响的回声」（耦合系数），
/// 麦克风明显比这个预计值响、而且持续一会儿，才算员工在说话。
/// 耦合系数学得快降、慢升：员工说话时比值会突然变大，慢升就不会把人声学成回声。
/// 纯逻辑，时间由调用方给，方便单测。
/// </summary>
public sealed class BargeInDetector
{
    private readonly BargeInTiming _timing;
    private readonly long _start;
    private readonly Queue<(long At, double Rms)> _reference = new();
    private readonly Queue<(long At, int Ms)> _voiced = new();
    private double _coupling;
    private double _noise = 0.003;
    private bool _heardReference;

    public BargeInDetector(BargeInTiming timing, long nowMs)
    {
        _timing = timing;
        _start = nowMs;
        _coupling = timing.InitialCoupling;
    }

    /// <summary>当前估计的回声耦合系数（测试和日志用）。</summary>
    public double Coupling => _coupling;

    /// <summary>扬声器正在放的声音（环回录音的一块）。</summary>
    public void OnReference(double rms, long nowMs)
    {
        _reference.Enqueue((nowMs, rms));
        if (rms >= _timing.MinLevel)
        {
            _heardReference = true;
        }
        while (_reference.Count > 0 && nowMs - _reference.Peek().At > _timing.EchoWindowMs)
        {
            _reference.Dequeue();
        }
    }

    /// <summary>麦克风的一块（durationMs 是这块的时长）；返回 true = 员工在说话，该打断了。</summary>
    public bool OnMic(double rms, int durationMs, long nowMs)
    {
        while (_reference.Count > 0 && nowMs - _reference.Peek().At > _timing.EchoWindowMs)
        {
            _reference.Dequeue();
        }
        var reference = _reference.Count == 0 ? 0 : _reference.Max(x => x.Rms);
        var echo = _coupling * reference;
        var voiced = rms >= _timing.MinLevel && rms >= _noise * 3 && rms > echo * _timing.OverEcho;

        if (!voiced)
        {
            // 不像人声的块：用来学回声和底噪
            if (reference > _timing.MinLevel / 2)
            {
                var ratio = rms / reference;
                _coupling += (ratio - _coupling) * (ratio < _coupling ? 0.12 : 0.03);
            }
            else
            {
                _noise += (rms - _noise) * (rms < _noise ? 0.3 : 0.05);
            }
        }

        if (nowMs - _start < _timing.GraceMs)
        {
            return false;
        }
        // 一直没录到扬声器的声音：AI 的声音从别的设备放出来（耳机、蓝牙音箱……），这里没法分辨回声，
        // 宁可不打断（员工还能点光球），不能让 AI 被自己的声音打断
        if (!_heardReference)
        {
            return false;
        }
        if (voiced)
        {
            _voiced.Enqueue((nowMs, durationMs));
        }
        while (_voiced.Count > 0 && nowMs - _voiced.Peek().At >= _timing.WindowMs)
        {
            _voiced.Dequeue();
        }
        return _voiced.Sum(x => x.Ms) >= _timing.SpeechMs;
    }

    /// <summary>一块 16 位 PCM 的 RMS（满量程 = 1）。</summary>
    public static double Rms(ReadOnlySpan<short> samples)
    {
        if (samples.Length == 0)
        {
            return 0;
        }
        double sum = 0;
        foreach (var s in samples)
        {
            sum += (double)s * s;
        }
        return Math.Sqrt(sum / samples.Length) / short.MaxValue;
    }
}
