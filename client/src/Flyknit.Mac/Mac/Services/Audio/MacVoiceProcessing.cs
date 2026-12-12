using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Flyknit.Core.Meetings;

namespace Flyknit.Client.Services.Audio;

/// <summary>
/// 带回声消除的麦克风（语音对话用）：macOS 自带的语音处理单元（AudioUnit 的 VoiceProcessingIO，
/// FaceTime、Chrome 的「系统回声消除」用的也是它）。它从麦克风里减掉这台 Mac 正在外放的声音（AI 念的话），
/// 顺带降噪、自动增益；我们直接要 16kHz 单声道 16 位，系统负责转换。系统自带，不引第三方库。
///
/// 和 Windows 的 AecMicAudioSource 对外一样：用不了（没麦克风、没权限、老系统、建不起来）就返回 null，
/// 宿主退回普通麦克风；语音控制层（VoiceGate）不管有没有回声消除都在。第一次用时试一次，结果记住，这次运行不再重试。
///
/// 两点要注意：
/// - 语音处理单元要求输出那一路也开着，我们往里送静音（不放任何声音）；
/// - 它默认会把别的声音（包括界面念的 AI 回答）压低，macOS 14 起能调成压得最少；更早的系统压不压、压多少由系统定。
/// </summary>
public sealed unsafe class AecMicAudioSource : IAudioSource
{
    private const int SampleRate = MeetingAudio.SampleRate;
    private const int MaxFrames = 8192;
    /// <summary>建、开、关最多等这么久：有的机器（虚拟机、某些声卡）上系统接口会一直不返回，卡住就当用不了。</summary>
    private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(5);
    private static int _probe; // 0 = 没试过，1 = 能用，-1 = 不能用

    private readonly object _gate = new();
    private GCHandle _self;
    private IntPtr _unit;
    private IntPtr _buffer;
    private volatile bool _running;
    private MicAudioSource? _fallback;
    // 开的时候系统卡住、已经放弃的那个语音处理单元：它自己的线程回来后自己拆，别的地方不碰，也不再送声音
    private volatile bool _abandoned;

    public event Action<short[]>? Samples;

    /// <summary>这次开不起来回声消除、换成了普通麦克风（自检用）。</summary>
    public bool UsedFallback => _fallback is not null;

    /// <summary>收到过几次系统给的声音块（自检用）。</summary>
    public int Callbacks { get; private set; }

    /// <summary>能用回声消除就返回一个；不能用返回 null（调用方换普通麦克风，普通麦克风负责提示权限）。</summary>
    public static AecMicAudioSource? TryCreate()
    {
        if (!OperatingSystem.IsMacOS() || !WaveInRecorder.HasDevice() || WaveInRecorder.Permission() != 3)
        {
            return null;
        }
        if (Volatile.Read(ref _probe) == 0)
        {
            var ok = Probe();
            Volatile.Write(ref _probe, ok ? 1 : -1);
            Log.Info(ok ? "语音对话：Mac 回声消除可用" : "语音对话：Mac 回声消除不可用，用普通麦克风");
        }
        return Volatile.Read(ref _probe) == 1 ? new AecMicAudioSource() : null;
    }

    /// <summary>
    /// 建一个、开起来、马上关掉：看这台 Mac 的语音处理单元能不能用。在后台线程上做、限时，
    /// 系统接口卡住（不返回）也不会拖住语音对话，直接当用不了。
    /// </summary>
    private static bool Probe()
    {
        var ok = false;
        var t = new Thread(() =>
        {
            var source = new AecMicAudioSource();
            try
            {
                source.Open(start: true);
                source.Close();
                ok = true;
            }
            catch (Exception ex)
            {
                Log.Warn("Mac 回声消除初始化失败：" + ex.Message);
                source.Close();
            }
        }) { IsBackground = true, Name = "AEC probe" };
        t.Start();
        if (!t.Join(StepLimit + StepLimit))
        {
            Log.Warn("Mac 回声消除：系统的语音处理单元没有响应，用普通麦克风");
            return false;
        }
        return ok;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_running || _fallback is not null)
            {
                return;
            }
            Exception? error = null;
            var t = new Thread(() =>
            {
                try { Open(start: true); }
                catch (Exception ex) { error = ex; }
                if (_abandoned)
                {
                    // 卡了很久终于回来了：已经换成普通麦克风，这个拆掉
                    _running = false;
                    Close();
                }
            }) { IsBackground = true, Name = "AEC start" };
            t.Start();
            if (!t.Join(StepLimit))
            {
                // 卡住的那次不碰了（可能还在系统里）：这一句换普通麦克风接着录，以后都用普通麦克风
                _abandoned = true;
                _running = false;
                FallBack("系统的语音处理单元没有响应");
                return;
            }
            if (error is not null)
            {
                // 建不起来（设备换了之类）：同上
                Close();
                FallBack(error.Message);
            }
        }
    }

    /// <summary>回声消除开不起来：这一句换成普通麦克风（员工不会看到这一句失败），这次运行以后都直接用普通麦克风。调用方持有 _gate。</summary>
    private void FallBack(string why)
    {
        Volatile.Write(ref _probe, -1);
        Log.Warn($"Mac 回声消除开不起来（{why}），换普通麦克风");
        var mic = new MicAudioSource();
        mic.Samples += samples => Samples?.Invoke(samples);
        mic.Start(); // 普通麦克风也开不了就照常报错（权限、被占用）
        _fallback = mic;
    }

    private void Open(bool start)
    {
        var description = new ComponentDescription
        {
            Type = 0x61756F75,         // 'auou' 输出单元
            SubType = 0x7670696F,      // 'vpio' 语音处理
            Manufacturer = 0x6170706C, // 'appl'
        };
        var component = AudioComponentFindNext(IntPtr.Zero, ref description);
        if (component == IntPtr.Zero)
        {
            throw new InvalidOperationException("这台 Mac 没有语音处理单元");
        }
        Check(AudioComponentInstanceNew(component, out _unit), "建语音处理单元");

        // 1 号是麦克风那一路（要打开），0 号是扬声器那一路（语音处理要求开着，送静音）
        var on = 1u;
        Check(AudioUnitSetProperty(_unit, EnableIO, ScopeInput, 1, &on, 4), "打开麦克风");
        Check(AudioUnitSetProperty(_unit, EnableIO, ScopeOutput, 0, &on, 4), "打开输出");

        // 我们这边的格式：16kHz 单声道 16 位整数，麦克风读出来、静音送进去都是它
        var format = new StreamFormat
        {
            SampleRate = SampleRate,
            FormatId = 0x6C70636D, // 'lpcm'
            FormatFlags = 0x4 | 0x8, // 有符号整数 | 紧凑排列
            BytesPerPacket = 2,
            FramesPerPacket = 1,
            BytesPerFrame = 2,
            ChannelsPerFrame = 1,
            BitsPerChannel = 16,
        };
        var size = (uint)sizeof(StreamFormat);
        Check(AudioUnitSetProperty(_unit, StreamFormatProperty, ScopeOutput, 1, &format, size), "设置麦克风格式");
        Check(AudioUnitSetProperty(_unit, StreamFormatProperty, ScopeInput, 0, &format, size), "设置输出格式");

        _self = GCHandle.Alloc(this);
        var input = new RenderCallback { Proc = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, uint*, IntPtr, uint, uint, IntPtr, int>)&OnInput, RefCon = GCHandle.ToIntPtr(_self) };
        Check(AudioUnitSetProperty(_unit, SetInputCallback, ScopeGlobal, 0, &input, (uint)sizeof(RenderCallback)), "设置录音回调");
        var output = new RenderCallback { Proc = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, uint*, IntPtr, uint, uint, IntPtr, int>)&OnSilence, RefCon = IntPtr.Zero };
        Check(AudioUnitSetProperty(_unit, SetRenderCallback, ScopeInput, 0, &output, (uint)sizeof(RenderCallback)), "设置输出回调");

        // 少压低别的声音（AI 念的话是界面放的，算「别的声音」）：macOS 14 起才有，设不上不影响回声消除
        var ducking = new DuckingConfiguration { EnableAdvancedDucking = 0, DuckingLevel = 10 /* Min */ };
        var status = AudioUnitSetProperty(_unit, OtherAudioDucking, ScopeGlobal, 0, &ducking, (uint)sizeof(DuckingConfiguration));
        if (status != 0 && start)
        {
            Log.Info($"Mac 回声消除：调不了压低别的声音（{status}），按系统默认");
        }

        Check(AudioUnitInitialize(_unit), "初始化语音处理单元");
        if (!start)
        {
            return;
        }
        // 每块最多 MaxFrames 帧：AudioBufferList（1 个缓冲区）后面紧跟数据
        _buffer = Marshal.AllocHGlobal(24 + MaxFrames * 2);
        _running = true;
        status = AudioOutputUnitStart(_unit);
        if (status != 0)
        {
            _running = false;
            Check(status, "开始录音");
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnInput(IntPtr user, uint* flags, IntPtr timestamp, uint bus, uint frames, IntPtr data)
    {
        try
        {
            if (GCHandle.FromIntPtr(user).Target is AecMicAudioSource self)
            {
                self.Receive(flags, timestamp, bus, frames);
            }
        }
        catch (Exception)
        {
            // 回调里不能把异常抛回系统
        }
        return 0;
    }

    /// <summary>扬声器那一路：只送静音，并告诉系统这是静音。</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnSilence(IntPtr user, uint* flags, IntPtr timestamp, uint bus, uint frames, IntPtr data)
    {
        if (data != IntPtr.Zero)
        {
            var count = Marshal.ReadInt32(data);
            for (var i = 0; i < count; i++)
            {
                var at = 8 + i * 16;
                var bytes = Marshal.ReadInt32(data, at + 4);
                var ptr = Marshal.ReadIntPtr(data, at + 8);
                if (ptr != IntPtr.Zero && bytes > 0)
                {
                    new Span<byte>((void*)ptr, bytes).Clear();
                }
            }
        }
        if (flags != null)
        {
            *flags |= 1u << 4; // kAudioUnitRenderAction_OutputIsSilence
        }
        return 0;
    }

    private void Receive(uint* flags, IntPtr timestamp, uint bus, uint frames)
    {
        if (!_running || _abandoned || _buffer == IntPtr.Zero || frames == 0 || frames > MaxFrames)
        {
            return;
        }
        // AudioBufferList：个数(4) + 对齐(4) + AudioBuffer{声道数(4) 字节数(4) 数据指针(8)}
        var bytes = (int)frames * 2;
        Marshal.WriteInt32(_buffer, 0, 1);
        Marshal.WriteInt32(_buffer, 8, 1);
        Marshal.WriteInt32(_buffer, 12, bytes);
        Marshal.WriteIntPtr(_buffer, 16, _buffer + 24);
        if (AudioUnitRender(_unit, flags, timestamp, bus, frames, _buffer) != 0)
        {
            return;
        }
        var got = Math.Min(Marshal.ReadInt32(_buffer, 12), bytes);
        if (got <= 0)
        {
            return;
        }
        var samples = new short[got / 2];
        Marshal.Copy(_buffer + 24, samples, 0, samples.Length);
        Callbacks++;
        Samples?.Invoke(samples);
    }

    public void Stop()
    {
        lock (_gate)
        {
            var mic = _fallback;
            _fallback = null;
            mic?.Dispose();
            if (!_abandoned)
            {
                Close();
            }
        }
    }

    private void Close()
    {
        _running = false;
        if (_unit != IntPtr.Zero)
        {
            // Stop 返回后不会再有回调，之后才能释放缓冲区和 GCHandle
            AudioOutputUnitStop(_unit);
            AudioUnitUninitialize(_unit);
            AudioComponentInstanceDispose(_unit);
            _unit = IntPtr.Zero;
        }
        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    public void Dispose()
    {
        try { Stop(); } catch (Exception ex) { Log.Warn("关闭回声消除麦克风时出错：" + ex.Message); }
    }

    private static void Check(int status, string step)
    {
        if (status != 0)
        {
            throw new InvalidOperationException($"Mac 回声消除：{step}失败（错误码 {status}）");
        }
    }

    // ---------- AudioToolbox 定义（AudioUnitProperties.h、AudioComponent.h） ----------

    private const uint ScopeGlobal = 0;
    private const uint ScopeInput = 1;
    private const uint ScopeOutput = 2;
    private const uint StreamFormatProperty = 8;       // kAudioUnitProperty_StreamFormat
    private const uint SetRenderCallback = 23;         // kAudioUnitProperty_SetRenderCallback
    private const uint EnableIO = 2003;                // kAudioOutputUnitProperty_EnableIO
    private const uint SetInputCallback = 2005;        // kAudioOutputUnitProperty_SetInputCallback
    private const uint OtherAudioDucking = 2108;       // kAUVoiceIOProperty_OtherAudioDuckingConfiguration（macOS 14）

    [StructLayout(LayoutKind.Sequential)]
    private struct ComponentDescription
    {
        public uint Type;
        public uint SubType;
        public uint Manufacturer;
        public uint Flags;
        public uint FlagsMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamFormat
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderCallback
    {
        public IntPtr Proc;
        public IntPtr RefCon;
    }

    /// <summary>AUVoiceIOOtherAudioDuckingConfiguration：Boolean（按 4 字节对齐）+ UInt32 级别（10 最少 / 20 / 30 最多）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DuckingConfiguration
    {
        public uint EnableAdvancedDucking;
        public uint DuckingLevel;
    }

    private const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    [DllImport(AudioToolbox)] private static extern IntPtr AudioComponentFindNext(IntPtr after, ref ComponentDescription description);
    [DllImport(AudioToolbox)] private static extern int AudioComponentInstanceNew(IntPtr component, out IntPtr instance);
    [DllImport(AudioToolbox)] private static extern int AudioComponentInstanceDispose(IntPtr instance);
    [DllImport(AudioToolbox)] private static extern int AudioUnitSetProperty(IntPtr unit, uint id, uint scope, uint element, void* data, uint size);
    [DllImport(AudioToolbox)] private static extern int AudioUnitInitialize(IntPtr unit);
    [DllImport(AudioToolbox)] private static extern int AudioUnitUninitialize(IntPtr unit);
    [DllImport(AudioToolbox)] private static extern int AudioOutputUnitStart(IntPtr unit);
    [DllImport(AudioToolbox)] private static extern int AudioOutputUnitStop(IntPtr unit);
    [DllImport(AudioToolbox)] private static extern int AudioUnitRender(IntPtr unit, uint* flags, IntPtr timestamp, uint bus, uint frames, IntPtr data);
}
