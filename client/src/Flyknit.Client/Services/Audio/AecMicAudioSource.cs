using System;
using System.Runtime.InteropServices;
using System.Threading;
using Flyknit.Core.Meetings;

namespace Flyknit.Client.Services.Audio;

/// <summary>
/// 带回声消除的麦克风（语音对话用）：Windows 自带的「语音采集 DSP」（Voice Capture DSP，CLSID_CWMAudioAEC），
/// Chrome 在 Windows 上的「系统回声消除」用的也是它。源模式下它自己同时录麦克风和默认扬声器，
/// 从麦克风里减掉扬声器放出去的声音（AI 念的话），输出 16kHz 单声道 16 位。系统自带，不引第三方库。
///
/// 用不了（老系统、驱动不支持、设置失败）就返回 null，宿主退回普通麦克风；语音控制层（VoiceGate）不管有没有回声消除都在。
/// 第一次用时试一次能不能开起来，结果记住，这次运行不再重试。
/// </summary>
public sealed class AecMicAudioSource : IAudioSource
{
    private const int SampleRate = 16000;
    private static int _probe; // 0 = 没试过，1 = 能用，-1 = 不能用
    private Thread? _thread;
    private volatile bool _running;

    public event Action<short[]>? Samples;

    /// <summary>能用回声消除就返回一个；不能用返回 null（调用方换普通麦克风）。</summary>
    public static AecMicAudioSource? TryCreate()
    {
        if (!OperatingSystem.IsWindows() || !WaveInRecorder.HasDevice())
        {
            return null;
        }
        if (Volatile.Read(ref _probe) == 0)
        {
            var ok = false;
            // COM 对象在多线程套间里建、用、放，和真正录音时一样
            var t = new Thread(() => ok = Probe()) { IsBackground = true, Name = "AEC probe" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            if (!t.Join(TimeSpan.FromSeconds(5)))
            {
                ok = false;
            }
            Volatile.Write(ref _probe, ok ? 1 : -1);
            Log.Info(ok ? "语音对话：Windows 回声消除可用" : "语音对话：Windows 回声消除不可用，用普通麦克风");
        }
        return Volatile.Read(ref _probe) == 1 ? new AecMicAudioSource() : null;
    }

    private static bool Probe()
    {
        Dsp? dsp = null;
        try
        {
            dsp = Dsp.Open();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Windows 回声消除初始化失败", ex);
            return false;
        }
        finally
        {
            dsp?.Dispose();
        }
    }

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }
        _running = true;
        var t = new Thread(Run) { IsBackground = true, Name = "AEC capture" };
        t.SetApartmentState(ApartmentState.MTA);
        _thread = t;
        t.Start();
    }

    public void Stop()
    {
        _running = false;
        var t = _thread;
        _thread = null;
        if (t is not null && t != Thread.CurrentThread)
        {
            t.Join(TimeSpan.FromSeconds(2));
        }
    }

    public void Dispose() => Stop();

    private void Run()
    {
        Dsp? dsp = null;
        try
        {
            dsp = Dsp.Open();
            while (_running)
            {
                // DSP 每 10 毫秒出一帧；一次把攒下的都取完
                while (_running && dsp.Read() is { Length: > 0 } samples)
                {
                    Samples?.Invoke(samples);
                }
                Thread.Sleep(10);
            }
        }
        catch (Exception ex)
        {
            // 录到一半出错（设备拔了之类）：这一句没声音了，界面会按没人说话收掉；下次换普通麦克风
            Volatile.Write(ref _probe, -1);
            Log.Warn("Windows 回声消除录音出错", ex);
        }
        finally
        {
            dsp?.Dispose();
        }
    }

    /// <summary>一个打开的语音采集 DSP（源模式，只做回声消除 + 降噪 + 自动增益）。</summary>
    private sealed class Dsp : IDisposable
    {
        private readonly IMediaObject _dmo;
        private readonly MediaBuffer _buffer = new(SampleRate * 2); // 1 秒，够装一次取到的
        private readonly IntPtr _bufferPtr;
        private bool _allocated;

        private Dsp(IMediaObject dmo)
        {
            _dmo = dmo;
            _bufferPtr = Marshal.GetComInterfaceForObject(_buffer, typeof(IMediaBuffer));
        }

        public static Dsp Open()
        {
            var type = Type.GetTypeFromCLSID(new Guid("745057c7-f353-4f2d-a7ee-58434477730e"), throwOnError: true)!;
            var obj = Activator.CreateInstance(type)!;
            var dsp = new Dsp((IMediaObject)obj);
            try
            {
                var props = (IPropertyStore)obj;
                // 源模式（DSP 自己录麦克风和扬声器）+ 单声道回声消除（AEC_SYSTEM_MODE.SINGLE_CHANNEL_AEC = 0）
                var source = PropVariant.Bool(true);
                var mode = PropVariant.Int(0);
                Check(props.SetValue(ref Keys.SourceMode, ref source), "设置源模式");
                Check(props.SetValue(ref Keys.SystemMode, ref mode), "设置回声消除模式");
                SetOutputType(dsp._dmo);
                Check(dsp._dmo.AllocateStreamingResources(), "开始采集");
                dsp._allocated = true;
                return dsp;
            }
            catch
            {
                dsp.Dispose();
                throw;
            }
        }

        private static void SetOutputType(IMediaObject dmo)
        {
            // WAVEFORMATEX：PCM，16kHz，单声道，16 位
            var wfx = Marshal.AllocCoTaskMem(18);
            var mt = Marshal.AllocCoTaskMem(Marshal.SizeOf<DmoMediaType>());
            try
            {
                Marshal.WriteInt16(wfx, 0, 1);                 // wFormatTag = WAVE_FORMAT_PCM
                Marshal.WriteInt16(wfx, 2, 1);                 // nChannels
                Marshal.WriteInt32(wfx, 4, SampleRate);        // nSamplesPerSec
                Marshal.WriteInt32(wfx, 8, SampleRate * 2);    // nAvgBytesPerSec
                Marshal.WriteInt16(wfx, 12, 2);                // nBlockAlign
                Marshal.WriteInt16(wfx, 14, 16);               // wBitsPerSample
                Marshal.WriteInt16(wfx, 16, 0);                // cbSize
                Marshal.StructureToPtr(new DmoMediaType
                {
                    MajorType = new Guid("73647561-0000-0010-8000-00aa00389b71"),   // MEDIATYPE_Audio
                    SubType = new Guid("00000001-0000-0010-8000-00aa00389b71"),     // MEDIASUBTYPE_PCM
                    FixedSizeSamples = 1,
                    TemporalCompression = 0,
                    SampleSize = 2,
                    FormatType = new Guid("05589f81-c356-11ce-bf01-00aa0055595a"),  // FORMAT_WaveFormatEx
                    Unk = IntPtr.Zero,
                    FormatSize = 18,
                    Format = wfx,
                }, mt, false);
                Check(dmo.SetOutputType(0, mt, 0), "设置输出格式");
            }
            finally
            {
                Marshal.FreeCoTaskMem(mt);
                Marshal.FreeCoTaskMem(wfx);
            }
        }

        /// <summary>取一次处理好的声音；没有新的返回空数组。</summary>
        public short[] Read()
        {
            _buffer.Length = 0;
            var output = new DmoOutputDataBuffer { Buffer = _bufferPtr };
            var hr = _dmo.ProcessOutput(0, 1, ref output, out _);
            if (hr < 0)
            {
                Check(hr, "取声音");
            }
            if (_buffer.Length <= 0)
            {
                return Array.Empty<short>();
            }
            var samples = new short[_buffer.Length / 2];
            Marshal.Copy(_buffer.Data, samples, 0, samples.Length);
            return samples;
        }

        public void Dispose()
        {
            if (_allocated)
            {
                _allocated = false;
                try
                {
                    _dmo.FreeStreamingResources();
                }
                catch (Exception)
                {
                }
            }
            Marshal.Release(_bufferPtr);
            _buffer.Free();
            if (Marshal.IsComObject(_dmo))
            {
                Marshal.ReleaseComObject(_dmo);
            }
        }

        private static void Check(int hr, string what)
        {
            if (hr < 0)
            {
                throw new COMException($"Windows 回声消除：{what}失败（0x{hr:X8}）", hr);
            }
        }
    }

    // ---------- COM 定义（mediaobj.h、propsys.h、wmcodecdsp.h） ----------

    private static class Keys
    {
        // MFPKEY_WMAAECMA_*：{6f52c567-0360-4bd2-9617-ccbf1421c939}，PID_FIRST_USABLE(2) 起依次是
        // SYSTEM_MODE、DMO_SOURCE_MODE、DEVICE_INDEXES、FEATURE_MODE……
        private static readonly Guid Fmtid = new("6f52c567-0360-4bd2-9617-ccbf1421c939");
        public static PropertyKey SystemMode = new() { FormatId = Fmtid, PropertyId = 2 };
        public static PropertyKey SourceMode = new() { FormatId = Fmtid, PropertyId = 3 };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public int PropertyId;
    }

    /// <summary>只用到 VT_I4 和 VT_BOOL；大小按 64 位的 PROPVARIANT（24 字节）留够。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public int IntValue;
        [FieldOffset(8)] public short BoolValue;

        public static PropVariant Int(int v) => new() { Type = 3, IntValue = v };          // VT_I4

        public static PropVariant Bool(bool v) => new() { Type = 11, BoolValue = (short)(v ? -1 : 0) }; // VT_BOOL
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DmoMediaType
    {
        public Guid MajorType;
        public Guid SubType;
        public int FixedSizeSamples;
        public int TemporalCompression;
        public int SampleSize;
        public Guid FormatType;
        public IntPtr Unk;
        public int FormatSize;
        public IntPtr Format;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DmoOutputDataBuffer
    {
        public IntPtr Buffer;
        public int Status;
        public long Timestamp;
        public long TimeLength;
    }

    [ComImport, Guid("d8ad0f58-5494-4102-97c5-ec798e59bcf4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaObject
    {
        [PreserveSig] int GetStreamCount(out int inputs, out int outputs);
        [PreserveSig] int GetInputStreamInfo(int stream, out int flags);
        [PreserveSig] int GetOutputStreamInfo(int stream, out int flags);
        [PreserveSig] int GetInputType(int stream, int index, IntPtr type);
        [PreserveSig] int GetOutputType(int stream, int index, IntPtr type);
        [PreserveSig] int SetInputType(int stream, IntPtr type, int flags);
        [PreserveSig] int SetOutputType(int stream, IntPtr type, int flags);
        [PreserveSig] int GetInputCurrentType(int stream, IntPtr type);
        [PreserveSig] int GetOutputCurrentType(int stream, IntPtr type);
        [PreserveSig] int GetInputSizeInfo(int stream, out int size, out int maxLookahead, out int alignment);
        [PreserveSig] int GetOutputSizeInfo(int stream, out int size, out int alignment);
        [PreserveSig] int GetInputMaxLatency(int stream, out long latency);
        [PreserveSig] int SetInputMaxLatency(int stream, long latency);
        [PreserveSig] int Flush();
        [PreserveSig] int Discontinuity(int stream);
        [PreserveSig] int AllocateStreamingResources();
        [PreserveSig] int FreeStreamingResources();
        [PreserveSig] int GetInputStatus(int stream, out int flags);
        [PreserveSig] int ProcessInput(int stream, IntPtr buffer, int flags, long time, long timeLength);
        [PreserveSig] int ProcessOutput(int flags, int count, ref DmoOutputDataBuffer buffers, out int status);
        [PreserveSig] int Lock(int lockIt);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("59eff8b9-938c-4a26-82f2-95cb84cdc837"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaBuffer
    {
        [PreserveSig] int SetLength(int length);
        [PreserveSig] int GetMaxLength(out int max);
        [PreserveSig] int GetBufferAndLength(IntPtr buffer, IntPtr length);
    }

    /// <summary>交给 DSP 往里写的缓冲（非托管内存，地址不会变）。</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class MediaBuffer : IMediaBuffer
    {
        private readonly int _max;

        public MediaBuffer(int max)
        {
            _max = max;
            Data = Marshal.AllocHGlobal(max);
        }

        public IntPtr Data { get; private set; }

        public int Length { get; set; }

        public int SetLength(int length)
        {
            if (length < 0 || length > _max)
            {
                return unchecked((int)0x80070057); // E_INVALIDARG
            }
            Length = length;
            return 0;
        }

        public int GetMaxLength(out int max)
        {
            max = _max;
            return 0;
        }

        public int GetBufferAndLength(IntPtr buffer, IntPtr length)
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.WriteIntPtr(buffer, Data);
            }
            if (length != IntPtr.Zero)
            {
                Marshal.WriteInt32(length, Length);
            }
            return 0;
        }

        public void Free()
        {
            if (Data != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(Data);
                Data = IntPtr.Zero;
            }
        }
    }
}
