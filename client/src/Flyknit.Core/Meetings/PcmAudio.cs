using System.Buffers.Binary;

namespace Flyknit.Core.Meetings;

/// <summary>录音纪要用的统一格式：16kHz、单声道、16 位 PCM（实时识别要的就是这个）。</summary>
public static class MeetingAudio
{
    public const int SampleRate = 16000;
    public const int BytesPerSecond = SampleRate * 2;
    /// <summary>每 100 毫秒送一块给识别服务</summary>
    public const int FrameMillis = 100;
    public const int FrameSamples = SampleRate * FrameMillis / 1000;

    public static long MillisOf(long bytes) => bytes * 1000 / BytesPerSecond;

    /// <summary>0～1 的响度（峰值），画录音动效用</summary>
    public static double Level(ReadOnlySpan<short> samples)
    {
        var peak = 0;
        foreach (var s in samples)
        {
            var a = s == short.MinValue ? short.MaxValue : Math.Abs((int)s);
            if (a > peak)
            {
                peak = a;
            }
        }
        return peak / 32767.0;
    }
}

/// <summary>
/// 把系统播放的声音（WASAPI 环回，通常 48kHz 立体声 float）换成 16kHz 单声道 16 位。
/// 多声道取平均、线性插值重采样；跨调用保留小数位置，切块送进来也不会有接缝。
/// </summary>
public sealed class StreamResampler
{
    private readonly int _sourceRate;
    private readonly int _channels;
    private double _pos;      // 下一个输出样本在输入里的位置（相对于 _prev 那个样本）
    private float _prev;      // 上一块最后一个单声道样本
    private bool _hasPrev;

    public StreamResampler(int sourceRate, int channels)
    {
        if (sourceRate <= 0 || channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceRate));
        }
        _sourceRate = sourceRate;
        _channels = channels;
    }

    /// <summary>输入交错排列的 float 样本（-1～1），返回 16kHz 单声道 16 位样本。</summary>
    public short[] Process(ReadOnlySpan<float> interleaved)
    {
        var frames = interleaved.Length / _channels;
        if (frames == 0)
        {
            return Array.Empty<short>();
        }
        // 先合成单声道，前面接上上一块的最后一个样本，插值才连得上
        var offset = _hasPrev ? 1 : 0;
        var mono = new float[frames + offset];
        if (_hasPrev)
        {
            mono[0] = _prev;
        }
        for (var f = 0; f < frames; f++)
        {
            var sum = 0f;
            for (var c = 0; c < _channels; c++)
            {
                sum += interleaved[f * _channels + c];
            }
            mono[f + offset] = sum / _channels;
        }

        var step = (double)_sourceRate / MeetingAudio.SampleRate;
        var output = new List<short>((int)(mono.Length / step) + 2);
        var pos = _hasPrev ? _pos : 0;
        while (pos + 1 < mono.Length)
        {
            var i = (int)pos;
            var t = (float)(pos - i);
            var v = mono[i] + (mono[i + 1] - mono[i]) * t;
            output.Add(ToShort(v));
            pos += step;
        }
        // 下一块从最后一个样本开始接
        _pos = pos - (mono.Length - 1);
        _prev = mono[^1];
        _hasPrev = true;
        return output.ToArray();
    }

    /// <summary>16 位整数输入（少数声卡的环回格式）：先换成 float 再走同一条路。</summary>
    public short[] Process(ReadOnlySpan<short> interleaved)
    {
        var f = new float[interleaved.Length];
        for (var i = 0; i < f.Length; i++)
        {
            f[i] = interleaved[i] / 32768f;
        }
        return Process(f);
    }

    public static short ToShort(float v)
    {
        var x = (int)MathF.Round(v * 32767f);
        return (short)Math.Clamp(x, short.MinValue, short.MaxValue);
    }
}

/// <summary>
/// 麦克风 + 系统声音混成一路。按真实时间往外取：每次取「这段时间该有的样本数」，哪一路不够就补静音，
/// 积压太多（某一路卡了一阵又一下子送来）就丢掉最旧的，不让两路越错越远。
/// 系统声音在没东西播放时 WASAPI 不送数据，所以不能让它来驱动节奏。
/// </summary>
public sealed class PcmMixer
{
    /// <summary>每一路最多积压多少样本（1 秒），再多就丢旧的</summary>
    public const int MaxBacklog = MeetingAudio.SampleRate;

    private readonly Queue<short>[] _queues;
    private readonly bool[] _enabled;
    private readonly object _gate = new();

    public PcmMixer(int sources)
    {
        _queues = Enumerable.Range(0, sources).Select(_ => new Queue<short>()).ToArray();
        _enabled = Enumerable.Repeat(true, sources).ToArray();
    }

    public void SetEnabled(int source, bool enabled)
    {
        lock (_gate)
        {
            _enabled[source] = enabled;
            if (!enabled)
            {
                _queues[source].Clear();
            }
        }
    }

    public void Push(int source, ReadOnlySpan<short> samples)
    {
        lock (_gate)
        {
            if (!_enabled[source])
            {
                return;
            }
            var q = _queues[source];
            foreach (var s in samples)
            {
                q.Enqueue(s);
            }
            while (q.Count > MaxBacklog)
            {
                q.Dequeue();
            }
        }
    }

    /// <summary>取出 count 个混好的样本（不够的补静音）。</summary>
    public short[] Pull(int count) => Pull(count, null);

    /// <summary>同上，顺便给出每一路这一段的能量（平均平方），用来判断这句话是谁说的（麦克风 = 我，电脑声音 = 对方）。</summary>
    public short[] Pull(int count, double[]? energies)
    {
        var mixed = new int[count];
        lock (_gate)
        {
            for (var s = 0; s < _queues.Length; s++)
            {
                if (!_enabled[s])
                {
                    continue;
                }
                var q = _queues[s];
                double sum = 0;
                for (var i = 0; i < count && q.Count > 0; i++)
                {
                    var v = q.Dequeue();
                    mixed[i] += v;
                    sum += (double)v * v;
                }
                if (energies is not null && s < energies.Length)
                {
                    energies[s] = sum / count;
                }
            }
        }
        var output = new short[count];
        for (var i = 0; i < count; i++)
        {
            output[i] = (short)Math.Clamp(mixed[i], short.MinValue, short.MaxValue);
        }
        return output;
    }
}

/// <summary>边录边写 WAV：先写占位的文件头，结束时补上长度。中途崩了也能用工具修复（数据都在）。</summary>
public sealed class WavFileWriter : IDisposable
{
    private readonly FileStream _file;
    private long _dataBytes;

    public WavFileWriter(string path, bool append = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (append && File.Exists(path) && new FileInfo(path).Length >= 44)
        {
            _file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            _dataBytes = _file.Length - 44;
            _file.Seek(0, SeekOrigin.End);
            return;
        }
        _file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        _file.Write(Header(0));
    }

    public long DataBytes => _dataBytes;

    public void Write(ReadOnlySpan<short> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
        }
        _file.Write(bytes);
        _dataBytes += bytes.Length;
    }

    public void Flush()
    {
        var end = _file.Position;
        _file.Seek(0, SeekOrigin.Begin);
        _file.Write(Header(_dataBytes));
        _file.Seek(end, SeekOrigin.Begin);
        _file.Flush();
    }

    public void Dispose()
    {
        try
        {
            Flush();
        }
        finally
        {
            _file.Dispose();
        }
    }

    public static byte[] Header(long dataBytes)
    {
        var h = new byte[44];
        var size = (uint)Math.Min(dataBytes, uint.MaxValue - 36);
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), 36 + size);
        "WAVEfmt "u8.CopyTo(h.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), MeetingAudio.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), MeetingAudio.BytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), 16);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), size);
        return h;
    }
}
