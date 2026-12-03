using System;
using System.Runtime.InteropServices;
using System.Threading;
using Flyknit.Core.Meetings;

namespace Flyknit.Client.Services.Audio;

/// <summary>录音纪要的麦克风：复用语音输入的 waveIn 录音（16kHz 单声道 16 位），边录边送、不留在内存。</summary>
public sealed class MicAudioSource : IAudioSource
{
    private WaveInRecorder? _recorder;

    public event Action<short[]>? Samples;

    public static MicAudioSource? TryCreate() => WaveInRecorder.HasDevice() ? new MicAudioSource() : null;

    public void Start()
    {
        if (_recorder is not null)
        {
            return;
        }
        var recorder = new WaveInRecorder { KeepAudio = false };
        recorder.DataAvailable += bytes =>
        {
            var samples = new short[bytes.Length / 2];
            Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 2);
            Samples?.Invoke(samples);
        };
        recorder.Start();
        _recorder = recorder;
    }

    public void Stop()
    {
        var r = _recorder;
        _recorder = null;
        if (r is null)
        {
            return;
        }
        r.Cancel();
        r.Dispose();
    }

    public void Dispose() => Stop();
}

/// <summary>
/// 录电脑正在播放的声音（腾讯会议、钉钉、Teams 里对方说的话）：WASAPI 环回录音，系统自带的接口，不引第三方库。
/// 取默认播放设备的混音格式（一般 48kHz 立体声 float），后台线程每 10 毫秒取一次，换成 16kHz 单声道 16 位送出去。
/// 没有声音在播放时 WASAPI 不给数据，补静音由 PcmMixer 按时间做。
/// </summary>
public sealed class LoopbackAudioSource : IAudioSource
{
    private Thread? _thread;
    private volatile bool _running;

    public event Action<short[]>? Samples;

    /// <summary>有没有默认播放设备（没有就录不了系统声音）</summary>
    public static LoopbackAudioSource? TryCreate()
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            try
            {
                var hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out var device);
                if (hr != 0 || device is null)
                {
                    return null;
                }
                Marshal.ReleaseComObject(device);
                return new LoopbackAudioSource();
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    public void Start()
    {
        if (_running)
        {
            return;
        }
        var ready = new ManualResetEventSlim();
        Exception? failure = null;
        _running = true;
        // COM 对象在哪个线程建就在哪个线程用：整个采集都放在这一个后台线程里
        _thread = new Thread(() => Capture(ready, e => failure = e)) { IsBackground = true, Name = "flyknit-loopback" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
        if (failure is not null)
        {
            _running = false;
            throw new InvalidOperationException("录不了电脑声音：" + failure.Message, failure);
        }
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Capture(ManualResetEventSlim ready, Action<Exception> fail)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        var format = IntPtr.Zero;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            Check(enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out device));
            (client, format, var wf, var isFloat) = OpenLoopback(device!);
            var iidCapture = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref iidCapture, out var captureObj));
            capture = (IAudioCaptureClient)captureObj;
            var resampler = new StreamResampler((int)wf.nSamplesPerSec, wf.nChannels);
            Check(client.Start());
            ready.Set();

            while (_running)
            {
                Thread.Sleep(10);
                while (_running && capture.GetNextPacketSize(out var packet) == 0 && packet > 0)
                {
                    Check(capture.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                    try
                    {
                        var count = (int)frames * wf.nChannels;
                        short[] mono;
                        if ((flags & BufferFlagsSilent) != 0 || data == IntPtr.Zero)
                        {
                            mono = resampler.Process(new float[count]);
                        }
                        else if (isFloat)
                        {
                            var buf = new float[count];
                            Marshal.Copy(data, buf, 0, count);
                            mono = resampler.Process(buf);
                        }
                        else
                        {
                            var buf = new short[count];
                            Marshal.Copy(data, buf, 0, count);
                            mono = resampler.Process(buf);
                        }
                        if (mono.Length > 0)
                        {
                            try { Samples?.Invoke(mono); } catch (Exception) { /* 订阅方出错不能拖垮录音 */ }
                        }
                    }
                    finally
                    {
                        capture.ReleaseBuffer(frames);
                    }
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            fail(ex);
            ready.Set();
        }
        finally
        {
            if (format != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(format);
            }
            foreach (var o in new object?[] { capture, client, device, enumerator })
            {
                if (o is not null)
                {
                    try { Marshal.ReleaseComObject(o); } catch (Exception) { }
                }
            }
        }
    }

    /// <summary>
    /// 打开环回采集。先用声卡自己的混音格式；有的声卡驱动（音效增强、杜比 / 空间音效、蓝牙耳机等）
    /// 拿混音格式做环回也会报「格式不支持」(AUDCLNT_E_UNSUPPORTED_FORMAT)，
    /// 这时换成标准格式（32 位浮点 / 16 位，立体声），让 Windows 自动转换（AUTOCONVERTPCM）。
    /// 返回的 format 由调用方用 FreeCoTaskMem 释放。
    /// </summary>
    private static (IAudioClient Client, IntPtr Format, WaveFormatEx Wf, bool IsFloat) OpenLoopback(IMMDevice device)
    {
        IAudioClient Activate()
        {
            var iid = typeof(IAudioClient).GUID;
            Check(device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var obj));
            return (IAudioClient)obj;
        }

        var client = Activate();
        Check(client.GetMixFormat(out var mix));
        var wf = Marshal.PtrToStructure<WaveFormatEx>(mix);
        var isFloat = wf.wFormatTag == WaveFormatIeeeFloat
                      || (wf.wFormatTag == WaveFormatExtensible && wf.wBitsPerSample == 32 && IsFloatSubFormat(mix));
        var rate = wf.nSamplesPerSec is >= 8000 and <= 192000 ? wf.nSamplesPerSec : 48000u;
        int hr = AudclntUnsupportedFormat;
        if (isFloat || wf.wBitsPerSample == 16)
        {
            hr = client.Initialize(ShareModeShared, StreamFlagsLoopback, 10_000_000, 0, mix, IntPtr.Zero);
            if (hr == 0)
            {
                return (client, mix, wf, isFloat);
            }
        }
        Marshal.FreeCoTaskMem(mix);
        Marshal.ReleaseComObject(client);
        if (hr != AudclntUnsupportedFormat)
        {
            Check(hr);
        }
        Log.Warn($"录电脑声音：声卡混音格式不能直接环回（{wf.wFormatTag}/{wf.wBitsPerSample} 位/{wf.nChannels} 声道/{wf.nSamplesPerSec}），改用自动转换");

        // 第二、三次：标准格式 + 让 Windows 转换（每次都要新的 IAudioClient，初始化失败过的不能再用）
        foreach (var (tag, bits) in new[] { (WaveFormatIeeeFloat, (short)32), ((short)1, (short)16) })
        {
            var fmt = new WaveFormatEx
            {
                wFormatTag = tag,
                nChannels = 2,
                nSamplesPerSec = rate,
                wBitsPerSample = bits,
                nBlockAlign = (short)(2 * bits / 8),
                nAvgBytesPerSec = rate * (uint)(2 * bits / 8),
                cbSize = 0,
            };
            var ptr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
            Marshal.StructureToPtr(fmt, ptr, false);
            client = Activate();
            hr = client.Initialize(ShareModeShared, StreamFlagsLoopback | StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality,
                10_000_000, 0, ptr, IntPtr.Zero);
            if (hr == 0)
            {
                return (client, ptr, fmt, tag == WaveFormatIeeeFloat);
            }
            Marshal.FreeCoTaskMem(ptr);
            Marshal.ReleaseComObject(client);
        }
        throw new InvalidOperationException(Describe(hr));
    }

    /// <summary>常见的 WASAPI 错误说成人话（带上原始代码，IT 好查）</summary>
    public static string Describe(int hr) => (uint)hr switch
    {
        0x88890008 => $"声卡不支持录这种格式，可以试试在 Windows 声音设置里关掉「音频增强 / 空间音效」，或换个播放设备（0x{hr:X8}）",
        0x8889000A => $"播放设备被别的程序独占了，请关掉独占它的程序再试（0x{hr:X8}）",
        0x88890004 => $"播放设备刚刚变了（拔插耳机、切换设备），请再点一次开始（0x{hr:X8}）",
        0x88890010 => $"Windows 音频服务没有运行（0x{hr:X8}）",
        _ => $"0x{hr:X8}",
    };

    private static bool IsFloatSubFormat(IntPtr format)
    {
        // WAVEFORMATEXTENSIBLE：WAVEFORMATEX(18) + Samples(2) + ChannelMask(4) 之后是 SubFormat GUID
        var guid = Marshal.PtrToStructure<Guid>(format + 24);
        return guid == new Guid("00000003-0000-0010-8000-00aa00389b71");
    }

    private static void Check(int hr)
    {
        if (hr != 0)
        {
            throw new InvalidOperationException(Describe(hr), Marshal.GetExceptionForHR(hr));
        }
    }

    private const int ClsCtxAll = 23;
    private const int ShareModeShared = 0;
    private const int StreamFlagsLoopback = 0x00020000;
    private const int StreamFlagsAutoConvertPcm = unchecked((int)0x80000000);
    private const int StreamFlagsSrcDefaultQuality = 0x08000000;
    private const int AudclntUnsupportedFormat = unchecked((int)0x88890008);
    private const int BufferFlagsSilent = 0x2;
    private const short WaveFormatIeeeFloat = 3;
    private const short WaveFormatExtensible = unchecked((short)0xFFFE);

    private enum EDataFlow { Render = 0, Capture = 1 }

    private enum ERole { Console = 0, Multimedia = 1, Communications = 2 }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public short wFormatTag;
        public short nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
