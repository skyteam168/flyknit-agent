using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Core.Meetings;

namespace Flyknit.Client.Services.Audio;

/// <summary>
/// 录电脑正在播放的声音（腾讯会议、钉钉、Teams 里对方说的话）：macOS 14.2 起系统自带的「音频抓取」（Core Audio process tap），
/// 不装虚拟声卡、不要「屏幕录制」权限。做法和苹果示例一样：建一个抓全部播放声音的 tap，
/// 挂到一个只给本程序用的（private）聚合设备上，从这个设备读输入，换成 16kHz 单声道 16 位送出去。
///
/// 权限：第一次开始录时系统会问「允许 FlyknitBuddy 录制系统音频」（Info.plist 的 NSAudioCaptureUsageDescription）。
/// 员工拒绝时系统只给静音、不报错，也没有公开接口能查到拒没拒绝——所以界面上照常录，文档里写清楚去哪里打开。
/// 更早的系统（14.2 以前）返回 null，录音纪要就只录麦克风，和以前一样。
/// </summary>
public sealed unsafe class LoopbackAudioSource : IAudioSource
{
    private readonly object _gate = new();
    private GCHandle _self;
    private uint _tap;
    private uint _device;
    private IntPtr _proc;
    private StreamResampler? _resampler;
    private int _channels;
    private bool _float;
    private volatile bool _running;

    public event Action<short[]>? Samples;

    /// <summary>收到过几次系统给的声音块（自检用）。</summary>
    public int Callbacks { get; private set; }

    public static LoopbackAudioSource? TryCreate()
    {
        try
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(14, 2))
            {
                return null;
            }
            // CATapDescription 在 CoreAudio 里：框架还没加载时按名字找类会找不到，先确保加载上（启动后第一个问的可能就是这里）
            System.Runtime.InteropServices.NativeLibrary.TryLoad("/System/Library/Frameworks/CoreAudio.framework/CoreAudio", out _);
            if (ObjC.Class("CATapDescription") == IntPtr.Zero)
            {
                return null;
            }
            return new LoopbackAudioSource();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>正在做哪一步（自检卡住时看是哪一步）。</summary>
    public string Stage { get; private set; } = "";

    public void Start()
    {
        lock (_gate)
        {
            if (_running)
            {
                return;
            }
            try
            {
                Open();
            }
            catch
            {
                Close();
                throw;
            }
        }
    }

    private void Open()
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            // 1. 抓所有程序播放的声音，混成立体声；private：只有本程序看得到这个 tap
            var description = ObjC.Send(ObjC.Send(ObjC.Class("CATapDescription"), ObjC.Sel("alloc")),
                ObjC.Sel("initStereoGlobalTapButExcludeProcesses:"), ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("array")));
            if (description == IntPtr.Zero)
            {
                throw new InvalidOperationException("录不了电脑声音：系统不支持音频抓取");
            }
            if (ObjC.SendReturnBool(description, ObjC.Sel("respondsToSelector:"), ObjC.Sel("setPrivateTap:")))
            {
                ObjC.SendBool(description, ObjC.Sel("setPrivateTap:"), true);
            }
            var tapUid = ObjC.Send(ObjC.Send(description, ObjC.Sel("UUID")), ObjC.Sel("UUIDString"));
            Stage = "建音频抓取";
            var status = AudioHardwareCreateProcessTap(description, out _tap);
            ObjC.Send(description, ObjC.Sel("release"));
            Check(status, "建音频抓取");

            // 2. 读 tap 的格式（一般 48kHz 立体声 float）
            var format = default(StreamFormat);
            var address = new PropertyAddress { Selector = 0x74666D74 /* 'tfmt' */, Scope = Global, Element = 0 };
            var size = (uint)sizeof(StreamFormat);
            Check(AudioObjectGetPropertyData(_tap, ref address, 0, IntPtr.Zero, ref size, &format), "读声音格式");
            if (format.SampleRate <= 0 || format.ChannelsPerFrame == 0)
            {
                throw new InvalidOperationException("录不了电脑声音：声音格式不对");
            }
            _channels = (int)format.ChannelsPerFrame;
            _float = (format.FormatFlags & 0x1) != 0; // kAudioFormatFlagIsFloat；不是 float 就是 16 位整数
            if (!_float && format.BitsPerChannel != 16)
            {
                throw new InvalidOperationException($"录不了电脑声音：不支持的格式（{format.BitsPerChannel} 位）");
            }
            _resampler = new StreamResampler((int)format.SampleRate, _channels);

            // 3. 只给本程序用的聚合设备，里面只有这个 tap（有默认播放设备时按苹果示例把它当主设备，时钟跟它走）
            var dict = ObjC.New("NSMutableDictionary");
            void Set(string key, IntPtr value) => ObjC.Send(dict, ObjC.Sel("setObject:forKey:"), value, ObjC.Str(key));
            IntPtr Bool(bool v) => ObjC.SendBool(ObjC.Class("NSNumber"), ObjC.Sel("numberWithBool:"), v);
            Set("name", ObjC.Str("FlyknitBuddy 录音纪要"));
            Set("uid", ObjC.Str("com.flyknit.buddy.tap." + Guid.NewGuid().ToString("N")));
            Set("private", Bool(true));
            Set("stacked", Bool(false));
            Set("tapautostart", Bool(true));
            var output = DefaultOutputUid();
            if (output != IntPtr.Zero)
            {
                Set("master", output);
                var sub = ObjC.New("NSMutableDictionary");
                ObjC.Send(sub, ObjC.Sel("setObject:forKey:"), output, ObjC.Str("uid"));
                Set("subdevices", ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), sub));
                ObjC.Send(sub, ObjC.Sel("release"));
            }
            var tapEntry = ObjC.New("NSMutableDictionary");
            ObjC.Send(tapEntry, ObjC.Sel("setObject:forKey:"), tapUid, ObjC.Str("uid"));
            ObjC.Send(tapEntry, ObjC.Sel("setObject:forKey:"), Bool(true), ObjC.Str("drift"));
            Set("taps", ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), tapEntry));
            ObjC.Send(tapEntry, ObjC.Sel("release"));
            // 聚合设备里带着 tap：系统可能在这一步就要「允许录制系统音频」，员工点之前不返回
            Stage = "建录音设备（可能在等系统授权）";
            status = AudioHardwareCreateAggregateDevice(dict, out _device);
            ObjC.Send(dict, ObjC.Sel("release"));
            Check(status, "建录音设备");

            // 4. 从聚合设备读声音（回调在系统的音频线程上）
            _self = GCHandle.Alloc(this);
            Check(AudioDeviceCreateIOProcID(_device, &OnAudio, GCHandle.ToIntPtr(_self), out _proc), "开录音回调");
            _running = true;
            // 第一次开始时系统会弹「允许录制系统音频」，员工点之前这一步不返回
            Stage = "开始录（可能在等系统授权）";
            status = AudioDeviceStart(_device, _proc);
            Stage = "录音中";
            if (status != 0)
            {
                _running = false;
                Check(status, "开始录电脑声音");
            }
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>默认播放设备的 UID（NSString，归自动释放池），没有播放设备时为空。</summary>
    private static IntPtr DefaultOutputUid()
    {
        var address = new PropertyAddress { Selector = 0x644F7574 /* 'dOut' */, Scope = Global, Element = 0 };
        uint device = 0;
        var size = (uint)sizeof(uint);
        if (AudioObjectGetPropertyData(1, ref address, 0, IntPtr.Zero, ref size, &device) != 0 || device == 0)
        {
            return IntPtr.Zero;
        }
        address = new PropertyAddress { Selector = 0x75696420 /* 'uid ' */, Scope = Global, Element = 0 };
        IntPtr uid = IntPtr.Zero;
        size = (uint)IntPtr.Size;
        if (AudioObjectGetPropertyData(device, ref address, 0, IntPtr.Zero, ref size, &uid) != 0 || uid == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        // 拿到的是要自己释放的 CFString：交给自动释放池
        return ObjC.Send(uid, ObjC.Sel("autorelease"));
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnAudio(uint device, IntPtr now, IntPtr input, IntPtr inputTime, IntPtr output, IntPtr outputTime, IntPtr user)
    {
        try
        {
            if (input != IntPtr.Zero && GCHandle.FromIntPtr(user).Target is LoopbackAudioSource self)
            {
                self.Receive(input);
            }
        }
        catch (Exception)
        {
            // 回调里不能把异常抛回系统
        }
        return 0;
    }

    private void Receive(IntPtr list)
    {
        if (!_running || _resampler is null)
        {
            return;
        }
        // AudioBufferList：缓冲区个数(4) + 对齐(4)，然后每个 AudioBuffer：声道数(4) + 字节数(4) + 数据指针(8)
        var count = Marshal.ReadInt32(list);
        if (count <= 0)
        {
            return;
        }
        float[] interleaved;
        if (count == 1)
        {
            // 交错排列：一个缓冲区里放着所有声道
            var channels = Marshal.ReadInt32(list, 8);
            var bytes = Marshal.ReadInt32(list, 12);
            var data = Marshal.ReadIntPtr(list, 16);
            if (data == IntPtr.Zero || bytes <= 0 || channels != _channels)
            {
                return;
            }
            interleaved = Read(data, bytes);
        }
        else
        {
            // 分开排列：每个声道一个缓冲区，交错成一块再交给重采样
            if (count != _channels)
            {
                return;
            }
            float[]? merged = null;
            var frames = 0;
            for (var c = 0; c < count; c++)
            {
                var at = 8 + c * 16;
                var bytes = Marshal.ReadInt32(list, at + 4);
                var data = Marshal.ReadIntPtr(list, at + 8);
                if (data == IntPtr.Zero || bytes <= 0)
                {
                    return;
                }
                var plane = Read(data, bytes);
                if (merged is null)
                {
                    frames = plane.Length;
                    merged = new float[frames * count];
                }
                for (var f = 0; f < Math.Min(frames, plane.Length); f++)
                {
                    merged[f * count + c] = plane[f];
                }
            }
            interleaved = merged ?? Array.Empty<float>();
        }
        Callbacks++;
        var samples = _resampler.Process(interleaved);
        if (samples.Length > 0)
        {
            Samples?.Invoke(samples);
        }
    }

    private float[] Read(IntPtr data, int bytes)
    {
        if (_float)
        {
            var values = new float[bytes / 4];
            Marshal.Copy(data, values, 0, values.Length);
            return values;
        }
        var shorts = new short[bytes / 2];
        Marshal.Copy(data, shorts, 0, shorts.Length);
        var result = new float[shorts.Length];
        for (var i = 0; i < shorts.Length; i++)
        {
            result[i] = shorts[i] / 32768f;
        }
        return result;
    }

    public void Stop()
    {
        lock (_gate)
        {
            Close();
        }
    }

    private void Close()
    {
        _running = false;
        if (_device != 0 && _proc != IntPtr.Zero)
        {
            // Stop 返回后不会再有回调，之后才能释放 GCHandle
            AudioDeviceStop(_device, _proc);
            AudioDeviceDestroyIOProcID(_device, _proc);
        }
        _proc = IntPtr.Zero;
        if (_device != 0)
        {
            AudioHardwareDestroyAggregateDevice(_device);
            _device = 0;
        }
        if (_tap != 0)
        {
            AudioHardwareDestroyProcessTap(_tap);
            _tap = 0;
        }
        if (_self.IsAllocated)
        {
            _self.Free();
        }
        _resampler = null;
    }

    public void Dispose()
    {
        try { Stop(); } catch (Exception ex) { Log.Warn("关闭录电脑声音时出错：" + ex.Message); }
    }

    private static void Check(int status, string step)
    {
        if (status != 0)
        {
            throw new InvalidOperationException($"录不了电脑声音：{step}失败（错误码 {status}）");
        }
    }

    private const uint Global = 0x676C6F62; // 'glob'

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

    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";

    [DllImport(CoreAudio)] private static extern int AudioHardwareCreateProcessTap(IntPtr description, out uint tap);
    [DllImport(CoreAudio)] private static extern int AudioHardwareDestroyProcessTap(uint tap);
    [DllImport(CoreAudio)] private static extern int AudioHardwareCreateAggregateDevice(IntPtr description, out uint device);
    [DllImport(CoreAudio)] private static extern int AudioHardwareDestroyAggregateDevice(uint device);
    [DllImport(CoreAudio)]
    private static extern int AudioDeviceCreateIOProcID(uint device,
        delegate* unmanaged[Cdecl]<uint, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int> proc, IntPtr clientData, out IntPtr procId);
    [DllImport(CoreAudio)] private static extern int AudioDeviceDestroyIOProcID(uint device, IntPtr procId);
    [DllImport(CoreAudio)] private static extern int AudioDeviceStart(uint device, IntPtr procId);
    [DllImport(CoreAudio)] private static extern int AudioDeviceStop(uint device, IntPtr procId);
    [DllImport(CoreAudio)]
    private static extern int AudioObjectGetPropertyData(uint objectId, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier,
        ref uint dataSize, void* data);
}
