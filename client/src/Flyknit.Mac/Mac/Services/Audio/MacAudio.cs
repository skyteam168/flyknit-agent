using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Core.Speech;
using Flyknit.Core.Meetings;
using Flyknit.Core.Voice;

namespace Flyknit.Client.Services.Audio;

// Mac 的声音：麦克风用 AudioQueue（语音输入、语音对话、录音纪要都能用）。
// 录电脑正在播放的声音（会议里对方说的话）、带回声消除的麦克风、唤醒词还没做：报「这台电脑用不了」，
// 录音纪要就只录麦克风，语音对话不能说话打断 AI。

public sealed class AudioDeviceException : Exception
{
    public AudioDeviceException(string message) : base(message) { }
}

/// <summary>
/// Mac 麦克风录音：系统自带的 AudioQueue（AudioToolbox 的 C 接口），直接要 16kHz 单声道 16 位，
/// 系统负责从麦克风的格式转换过来。和 Windows 的 waveIn 版本同样的用法（语音输入、语音对话、录音纪要共用）。
///
/// 麦克风权限：第一次用时系统会问员工；被拒绝过就说清楚去哪里打开，不偷偷录一段静音。
/// Info.plist 里写了 NSMicrophoneUsageDescription（没有它系统会直接结束程序）。
/// </summary>
public sealed unsafe class WaveInRecorder : IDisposable
{
    private const int BufferCount = 4;
    private const int BufferMillis = 100;

    private readonly object _gate = new();
    private readonly List<byte[]> _chunks = new();
    private GCHandle _self;
    private IntPtr _queue;
    private volatile bool _running;
    private double _peak;
    private long _bytes;

    public event Action<double>? LevelChanged;
    public event Action<byte[]>? DataAvailable;

    public bool KeepAudio { get; init; } = true;
    public long ByteCount => Interlocked.Read(ref _bytes);
    public double Peak { get { lock (_gate) { return _peak; } } }
    public TimeSpan Elapsed => RecordingLimits.DurationOf(ByteCount);

    /// <summary>有没有默认的录音设备（没有麦克风时界面上的按钮置灰）。</summary>
    public static bool HasDevice()
    {
        try
        {
            var address = new PropertyAddress { Selector = 0x64496E20 /* 'dIn ' 默认输入设备 */, Scope = 0x676C6F62 /* 'glob' */, Element = 0 };
            uint device = 0;
            uint size = sizeof(uint);
            return AudioObjectGetPropertyData(1 /* 系统对象 */, ref address, 0, IntPtr.Zero, ref size, ref device) == 0 && device != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>麦克风权限：0 还没问过，1 受限制（家长控制 / 公司描述文件），2 拒绝过，3 允许。拿不到时当成允许（交给系统）。</summary>
    public static int Permission()
    {
        try
        {
            NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");
            var device = ObjC.Class("AVCaptureDevice");
            return device == IntPtr.Zero ? 3
                : (int)SendInt(device, ObjC.Sel("authorizationStatusForMediaType:"), ObjC.Str("soun") /* AVMediaTypeAudio */);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return 3;
        }
    }

    /// <summary>弹系统的「允许使用麦克风」提示（只在还没问过时有效）。结果不等，员工点完再用一次就行。</summary>
    private static void RequestPermission()
    {
        var block = ObjCBlock.Create((_, _) => { });
        ObjC.Send(ObjC.Class("AVCaptureDevice"), ObjC.Sel("requestAccessForMediaType:completionHandler:"), ObjC.Str("soun"), block);
    }

    public void Start()
    {
        if (_running)
        {
            return;
        }
        switch (Permission())
        {
            case 0:
                RequestPermission();
                throw new AudioDeviceException("第一次使用麦克风：请在系统弹出的提示里点「允许」，然后再试一次");
            case 1:
            case 2:
                throw new AudioDeviceException("FlyknitBuddy 没有麦克风权限：请在「系统设置 → 隐私与安全性 → 麦克风」里打开 FlyknitBuddy，然后再试一次");
        }
        if (!HasDevice())
        {
            throw new AudioDeviceException("没有找到可用的麦克风");
        }

        var format = new StreamFormat
        {
            SampleRate = RecordingLimits.SampleRate,
            FormatId = 0x6C70636D, // 'lpcm'
            FormatFlags = 0x4 | 0x8, // 有符号整数 | 紧凑排列
            BytesPerPacket = (uint)(RecordingLimits.Channels * RecordingLimits.BitsPerSample / 8),
            FramesPerPacket = 1,
            BytesPerFrame = (uint)(RecordingLimits.Channels * RecordingLimits.BitsPerSample / 8),
            ChannelsPerFrame = RecordingLimits.Channels,
            BitsPerChannel = RecordingLimits.BitsPerSample,
        };
        lock (_gate)
        {
            _chunks.Clear();
            _peak = 0;
        }
        Interlocked.Exchange(ref _bytes, 0);
        _self = GCHandle.Alloc(this);
        // 回调在 AudioQueue 自己的线程上（runLoop 传空）
        var status = AudioQueueNewInput(ref format, &OnInput, GCHandle.ToIntPtr(_self), IntPtr.Zero, IntPtr.Zero, 0, out _queue);
        if (status != 0)
        {
            _self.Free();
            throw new AudioDeviceException(Describe(status));
        }
        var size = (uint)(RecordingLimits.BytesPerSecond * BufferMillis / 1000);
        for (var i = 0; i < BufferCount; i++)
        {
            if (AudioQueueAllocateBuffer(_queue, size, out var buffer) == 0)
            {
                AudioQueueEnqueueBuffer(_queue, buffer, 0, IntPtr.Zero);
            }
        }
        _running = true;
        status = AudioQueueStart(_queue, IntPtr.Zero);
        if (status != 0)
        {
            _running = false;
            Cleanup();
            throw new AudioDeviceException(Describe(status));
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnInput(IntPtr user, IntPtr queue, IntPtr buffer, IntPtr startTime, uint packets, IntPtr descriptions)
    {
        try
        {
            if (GCHandle.FromIntPtr(user).Target is WaveInRecorder self)
            {
                self.Receive(queue, buffer);
            }
        }
        catch (Exception)
        {
            // 回调里不能把异常抛回系统
        }
    }

    private void Receive(IntPtr queue, IntPtr buffer)
    {
        // AudioQueueBuffer：容量(4) + 对齐(4) + 数据指针(8) + 已写字节数(4)
        var data = Marshal.ReadIntPtr(buffer, 8);
        var length = Marshal.ReadInt32(buffer, 16);
        if (_running && length > 0 && data != IntPtr.Zero)
        {
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, length);
            var level = LevelMeter.Measure(bytes);
            lock (_gate)
            {
                if (KeepAudio) { _chunks.Add(bytes); }
                if (level > _peak) { _peak = level; }
            }
            Interlocked.Add(ref _bytes, bytes.Length);
            try { DataAvailable?.Invoke(bytes); } catch (Exception) { /* 订阅方出错不能拖垮录音 */ }
            try { LevelChanged?.Invoke(level); } catch (Exception) { /* 同上 */ }
        }
        if (_running)
        {
            AudioQueueEnqueueBuffer(queue, buffer, 0, IntPtr.Zero);
        }
    }

    /// <summary>停止录音，返回打好包的 WAV。没录到东西时返回空数组。</summary>
    public byte[] Stop()
    {
        if (!_running)
        {
            return Array.Empty<byte>();
        }
        _running = false;
        Cleanup();
        lock (_gate)
        {
            return _chunks.Count == 0 ? Array.Empty<byte>() : WavWriter.Wrap(_chunks);
        }
    }

    public void Cancel()
    {
        if (!_running)
        {
            return;
        }
        _running = false;
        Cleanup();
        lock (_gate) { _chunks.Clear(); }
    }

    private void Cleanup()
    {
        if (_queue != IntPtr.Zero)
        {
            // 立即停（true），再连同缓冲区一起释放；之后不会再有回调
            AudioQueueStop(_queue, 1);
            AudioQueueDispose(_queue, 1);
            _queue = IntPtr.Zero;
        }
        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    public void Dispose()
    {
        try { Cancel(); } catch (Exception) { /* 退出时尽力而为 */ }
    }

    private static string Describe(int status) => status switch
    {
        0x21717565 or 0x68616C74 => "麦克风被其他程序占用了，关掉会议或录音软件再试", // '!que' / 'halt'
        _ => $"打不开麦克风（错误码 {status}）",
    };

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
    private struct PropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    private const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueNewInput(ref StreamFormat format,
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, uint, IntPtr, void> callback,
        IntPtr userData, IntPtr runLoop, IntPtr runLoopMode, uint flags, out IntPtr queue);

    [DllImport(AudioToolbox)] private static extern int AudioQueueAllocateBuffer(IntPtr queue, uint size, out IntPtr buffer);
    [DllImport(AudioToolbox)] private static extern int AudioQueueEnqueueBuffer(IntPtr queue, IntPtr buffer, uint packetCount, IntPtr packetDescriptions);
    [DllImport(AudioToolbox)] private static extern int AudioQueueStart(IntPtr queue, IntPtr startTime);
    [DllImport(AudioToolbox)] private static extern int AudioQueueStop(IntPtr queue, byte immediate);
    [DllImport(AudioToolbox)] private static extern int AudioQueueDispose(IntPtr queue, byte immediate);

    [DllImport(CoreAudio)]
    private static extern int AudioObjectGetPropertyData(uint objectId, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier,
        ref uint dataSize, ref uint data);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nint SendInt(IntPtr receiver, IntPtr selector, IntPtr a);
}

/// <summary>录音纪要、语音对话的麦克风：复用上面的录音（16kHz 单声道 16 位），边录边送、不留在内存。</summary>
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

public static class AecMicAudioSource
{
    public static IAudioSource? TryCreate() => null;
}

public static class LoopbackAudioSource
{
    public static IAudioSource? TryCreate() => null;
}

public sealed class WindowsWakeWordSpotter : IWakeWordSpotter
{
#pragma warning disable CS0067
    public event Action<string>? Heard;
#pragma warning restore CS0067

    public Task<string?> StartAsync(string language, IReadOnlyDictionary<string, string[]> phrases, CancellationToken ct) =>
        Task.FromResult<string?>("Mac 版暂不支持唤醒词");

    public Task StopAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
