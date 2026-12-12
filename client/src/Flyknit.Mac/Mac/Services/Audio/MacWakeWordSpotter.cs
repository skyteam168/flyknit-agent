using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Core.Meetings;
using Flyknit.Core.Voice;

namespace Flyknit.Client.Services.Audio;

/// <summary>
/// Mac 版唤醒词（docs/voice-chat.md 第二期）：系统自带的语音识别（Speech 框架），**只在本机识别**
/// （requiresOnDeviceRecognition，声音不发给苹果的服务器，也不经过我们的服务端、不花转写额度），
/// 认到「你好小飞 / Hey Flyknit」这几句才打开语音对话。
/// 类名和 Windows 的一样（共用的 AgentHost 按这个名字建），Windows 版在 Flyknit.Client/Services/Audio。
///
/// 和 Windows 的区别：Windows 的识别只认列表里的短语；Mac 的给自由文字，用 Core 的 <see cref="WakePhrases.Match"/> 比对，
/// 同时把唤醒词作为提示词（contextualStrings）交给识别器，认得更准。声音来自同一个麦克风（16kHz 单声道），
/// 换成浮点交给识别请求；一次识别请求最长 50 秒或认到一次唤醒词就重新开一个，免得前面的话一直留着。
///
/// 用不了的情况（返回原因，界面显示给员工）：没允许「语音识别」或「麦克风」；这台 Mac 没有中文 / 英文的离线识别
/// （系统设置 › 键盘 › 听写 里装语言）；没有麦克风。
/// </summary>
public sealed class WindowsWakeWordSpotter : IWakeWordSpotter
{
    private const string SpeechLib = "/System/Library/Frameworks/Speech.framework/Speech";
    private const string AudioLib = "/System/Library/Frameworks/AVFAudio.framework/AVFAudio";
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(50);

    /// <summary>系统回调（block）找到当前这一个。同一时间只会有一个在听（VoiceFeature 保证）。</summary>
    private static WindowsWakeWordSpotter? _current;

    private readonly object _gate = new();
    private IAudioSource? _mic;
    private IntPtr _recognizer;
    private IntPtr _format;
    private IntPtr _request;
    private IntPtr _task;
    private DateTime _requestStarted;
    private string[] _phrases = Array.Empty<string>();
    private volatile bool _wanted;

    public event Action<string>? Heard;

    /// <summary>语音识别授权：0 还没问过，1 拒绝，2 受限制，3 允许（SFSpeechRecognizerAuthorizationStatus）。</summary>
    public static int Authorization()
    {
        if (!Load())
        {
            return 2;
        }
        return (int)ObjC.SendReturnNInt(ObjC.Class("SFSpeechRecognizer"), ObjC.Sel("authorizationStatus"));
    }

    /// <summary>这台 Mac 上哪些语言能离线识别（只看我们有唤醒词的语言）。自检、排查用。</summary>
    public static IReadOnlyList<string> OnDeviceLanguages() =>
        WakePhrases.All.Keys.Where(tag => Load() && RecognizerFor(tag) is var r && r != IntPtr.Zero && Release(r)).ToList();

    /// <summary>
    /// 自检用：按识别时的做法建一块 16kHz 浮点声音（自定义的 objc_msgSend 签名对不对），读回帧数和第一个采样。
    /// 不碰麦克风、不申请授权。
    /// </summary>
    internal static unsafe (uint Frames, float First) ProbeBuffer()
    {
        if (!Load())
        {
            return (0, 0);
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var format = InitFormat(ObjC.Send(ObjC.Class("AVAudioFormat"), ObjC.Sel("alloc")),
                ObjC.Sel("initWithCommonFormat:sampleRate:channels:interleaved:"), 1, 16000, 1, 0);
            var buffer = InitBuffer(ObjC.Send(ObjC.Class("AVAudioPCMBuffer"), ObjC.Sel("alloc")),
                ObjC.Sel("initWithPCMFormat:frameCapacity:"), format, 160);
            SetFrameLength(buffer, ObjC.Sel("setFrameLength:"), 160);
            var channels = (float**)ObjC.Send(buffer, ObjC.Sel("floatChannelData"));
            channels[0][0] = 16384 / 32768f;
            var frames = (uint)ObjC.SendReturnNInt(buffer, ObjC.Sel("frameLength"));
            var first = channels[0][0];
            ObjC.Send(buffer, ObjC.Sel("release"));
            ObjC.Send(format, ObjC.Sel("release"));
            return (frames, first);
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public async Task<string?> StartAsync(string language, IReadOnlyDictionary<string, string[]> phrases, CancellationToken ct)
    {
        if (!Load())
        {
            return "这台 Mac 的语音识别用不了";
        }
        var auth = Authorization();
        if (auth == 0)
        {
            auth = await RequestAuthorizationAsync(ct);
        }
        if (auth != 3)
        {
            return "没有允许 FlyknitBuddy 使用语音识别（系统设置 › 隐私与安全性 › 语音识别）";
        }
        if (WaveInRecorder.Permission() is 1 or 2)
        {
            return "没有允许 FlyknitBuddy 使用麦克风（系统设置 › 隐私与安全性 › 麦克风）";
        }
        // 界面语言优先，其次中文、英文；只用能离线识别的
        string? tag = null;
        IntPtr recognizer = IntPtr.Zero;
        foreach (var want in new[] { language, "zh-CN", "en-US" })
        {
            var key = phrases.Keys.FirstOrDefault(k => SameLanguage(k, want));
            if (key is null)
            {
                continue;
            }
            recognizer = RecognizerFor(key);
            if (recognizer != IntPtr.Zero)
            {
                tag = key;
                break;
            }
        }
        if (tag is null)
        {
            return "这台 Mac 没有中文或英文的离线语音识别（系统设置 › 键盘 › 听写 里添加语言），唤醒词用不了";
        }
        var mic = MicAudioSource.TryCreate();
        if (mic is null)
        {
            Release(recognizer);
            return "这台 Mac 没有麦克风";
        }
        lock (_gate)
        {
            _recognizer = recognizer;
            _phrases = phrases[tag];
            // 识别请求要的声音格式：16kHz 单声道浮点（麦克风给的是 16 位整数，送进去前换一下）
            _format = InitFormat(ObjC.Send(ObjC.Class("AVAudioFormat"), ObjC.Sel("alloc")),
                ObjC.Sel("initWithCommonFormat:sampleRate:channels:interleaved:"), 1 /* Float32 */, 16000, 1, 0);
            _wanted = true;
            _current = this;
            NewRequest();
        }
        mic.Samples += OnSamples;
        try
        {
            mic.Start();
        }
        catch (Exception ex)
        {
            mic.Samples -= OnSamples;
            mic.Dispose();
            await StopAsync();
            return "麦克风打不开：" + ex.Message;
        }
        _mic = mic;
        Log.Info($"唤醒词：开始听（{tag}，本机识别）");
        return null;
    }

    /// <summary>新开一个识别请求（旧的结束掉）。调用方持有 _gate。</summary>
    private void NewRequest()
    {
        EndRequest();
        if (!_wanted || _recognizer == IntPtr.Zero)
        {
            return;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var request = ObjC.New("SFSpeechAudioBufferRecognitionRequest");
            ObjC.SendBool(request, ObjC.Sel("setRequiresOnDeviceRecognition:"), true);
            ObjC.SendBool(request, ObjC.Sel("setShouldReportPartialResults:"), true);
            var hints = ObjC.Send(ObjC.Class("NSMutableArray"), ObjC.Sel("array"));
            foreach (var p in _phrases)
            {
                ObjC.Send(hints, ObjC.Sel("addObject:"), ObjC.Str(p));
            }
            ObjC.Send(request, ObjC.Sel("setContextualStrings:"), hints);
            var task = ObjC.Send(_recognizer, ObjC.Sel("recognitionTaskWithRequest:resultHandler:"), request, ResultBlock);
            if (task != IntPtr.Zero)
            {
                ObjC.Send(task, ObjC.Sel("retain"));
            }
            _request = request;
            _task = task;
            _requestStarted = DateTime.UtcNow;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    private void EndRequest()
    {
        if (_request != IntPtr.Zero)
        {
            ObjC.Send(_request, ObjC.Sel("endAudio"));
        }
        if (_task != IntPtr.Zero)
        {
            ObjC.Send(_task, ObjC.Sel("cancel"));
            ObjC.Send(_task, ObjC.Sel("release"));
        }
        if (_request != IntPtr.Zero)
        {
            ObjC.Send(_request, ObjC.Sel("release"));
        }
        _request = IntPtr.Zero;
        _task = IntPtr.Zero;
    }

    private unsafe void OnSamples(short[] samples)
    {
        if (samples.Length == 0)
        {
            return;
        }
        lock (_gate)
        {
            if (!_wanted || _format == IntPtr.Zero)
            {
                return;
            }
            if (_request == IntPtr.Zero || DateTime.UtcNow - _requestStarted > RequestLimit)
            {
                NewRequest();
                if (_request == IntPtr.Zero)
                {
                    return;
                }
            }
            var pool = ObjC.objc_autoreleasePoolPush();
            try
            {
                var buffer = InitBuffer(ObjC.Send(ObjC.Class("AVAudioPCMBuffer"), ObjC.Sel("alloc")),
                    ObjC.Sel("initWithPCMFormat:frameCapacity:"), _format, (uint)samples.Length);
                if (buffer == IntPtr.Zero)
                {
                    return;
                }
                SetFrameLength(buffer, ObjC.Sel("setFrameLength:"), (uint)samples.Length);
                var channels = (float**)ObjC.Send(buffer, ObjC.Sel("floatChannelData"));
                var dst = channels[0];
                for (var i = 0; i < samples.Length; i++)
                {
                    dst[i] = samples[i] / 32768f;
                }
                ObjC.Send(_request, ObjC.Sel("appendAudioPCMBuffer:"), buffer);
                ObjC.Send(buffer, ObjC.Sel("release"));
            }
            finally
            {
                ObjC.objc_autoreleasePoolPop(pool);
            }
        }
    }

    /// <summary>识别结果（部分结果也会来）。在系统的队列上调。</summary>
    private void OnResult(IntPtr result, IntPtr error)
    {
        string? heard = null;
        var finished = error != IntPtr.Zero;
        if (result != IntPtr.Zero)
        {
            var text = ObjC.ToManaged(ObjC.Send(ObjC.Send(result, ObjC.Sel("bestTranscription")), ObjC.Sel("formattedString")));
            heard = WakePhrases.Match(text, _phrases);
            finished |= ObjC.SendReturnBool(result, ObjC.Sel("isFinal"));
        }
        if (heard is not null)
        {
            Log.Info("唤醒词：认到了");
            Heard?.Invoke(heard);
        }
        if (heard is not null || finished)
        {
            // 认到了 / 这一段结束了（安静太久、出错、被我们取消）：过一会儿开新的一段，清掉前面的话。
            // 被取消的那一段也会回调到这里，所以只在当前这段开了超过 2 秒时才重开，免得来回重开
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                lock (_gate)
                {
                    if (_wanted && (heard is not null || DateTime.UtcNow - _requestStarted > TimeSpan.FromSeconds(2)))
                    {
                        NewRequest();
                    }
                }
            });
        }
    }

    public Task StopAsync()
    {
        _wanted = false;
        var mic = _mic;
        _mic = null;
        if (mic is not null)
        {
            mic.Samples -= OnSamples;
            try { mic.Dispose(); } catch (Exception) { }
        }
        lock (_gate)
        {
            EndRequest();
            if (_recognizer != IntPtr.Zero)
            {
                ObjC.Send(_recognizer, ObjC.Sel("release"));
                _recognizer = IntPtr.Zero;
            }
            if (_format != IntPtr.Zero)
            {
                ObjC.Send(_format, ObjC.Sel("release"));
                _format = IntPtr.Zero;
            }
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>这种语言能离线识别时返回识别器（要 release），否则 IntPtr.Zero。</summary>
    private static IntPtr RecognizerFor(string tag)
    {
        var locale = ObjC.Send(ObjC.Class("NSLocale"), ObjC.Sel("localeWithLocaleIdentifier:"), ObjC.Str(tag));
        var recognizer = ObjC.Send(ObjC.Send(ObjC.Class("SFSpeechRecognizer"), ObjC.Sel("alloc")), ObjC.Sel("initWithLocale:"), locale);
        if (recognizer == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        if (!ObjC.SendReturnBool(recognizer, ObjC.Sel("supportsOnDeviceRecognition")))
        {
            ObjC.Send(recognizer, ObjC.Sel("release"));
            return IntPtr.Zero;
        }
        return recognizer;
    }

    private static bool Release(IntPtr obj)
    {
        ObjC.Send(obj, ObjC.Sel("release"));
        return true;
    }

    private static bool SameLanguage(string a, string b) =>
        string.Equals(a.Split('-')[0], b.Split('-')[0], StringComparison.OrdinalIgnoreCase);

    private static bool _loaded;
    private static bool _loadFailed;

    private static bool Load()
    {
        if (_loaded || _loadFailed)
        {
            return _loaded;
        }
        try
        {
            NativeLibrary.Load(SpeechLib);
            NativeLibrary.Load(AudioLib);
            _loaded = ObjC.Class("SFSpeechRecognizer") != IntPtr.Zero && ObjC.Class("AVAudioPCMBuffer") != IntPtr.Zero;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            _loaded = false;
        }
        _loadFailed = !_loaded;
        return _loaded;
    }

    // ---------- 系统回调要的 block：常驻（识别结果会来很多次），标成全局 block，系统 copy / release 不动它 ----------

    private static TaskCompletionSource<int>? _auth;

    private static Task<int> RequestAuthorizationAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth = tcs;
        ObjC.Send(ObjC.Class("SFSpeechRecognizer"), ObjC.Sel("requestAuthorization:"), AuthBlock);
        // 员工一直不点：一分钟后当没允许（下次打开开关再问）
        return tcs.Task.WaitAsync(TimeSpan.FromMinutes(1), ct).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : 0, TaskScheduler.Default);
    }

    // 用到时才建（类型初始化时不碰系统库）
    private static IntPtr _resultBlock, _authBlock;
    private static IntPtr ResultBlock => _resultBlock != IntPtr.Zero ? _resultBlock : (_resultBlock = ResultBlockPtr());
    private static IntPtr AuthBlock => _authBlock != IntPtr.Zero ? _authBlock : (_authBlock = AuthBlockPtr());

    private static unsafe IntPtr ResultBlockPtr() =>
        MakeBlock((IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnResultBlock, "v@?@@");

    private static unsafe IntPtr AuthBlockPtr() =>
        MakeBlock((IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, nint, void>)&OnAuthBlock, "v@?q");

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnResultBlock(IntPtr block, IntPtr result, IntPtr error)
    {
        try
        {
            _current?.OnResult(result, error);
        }
        catch (Exception ex)
        {
            Log.Warn("唤醒词：处理识别结果出错：" + ex.Message);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnAuthBlock(IntPtr block, nint status) => _auth?.TrySetResult((int)status);

    private static IntPtr MakeBlock(IntPtr invoke, string signature)
    {
        const int isGlobal = 1 << 28, hasSignature = 1 << 30;
        var isa = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock");
        // 布局：isa(8) flags(4) reserved(4) invoke(8) descriptor(8)，后面紧跟 descriptor：reserved(8) size(8) signature(8)
        var mem = Marshal.AllocHGlobal(32 + 24);
        Marshal.WriteIntPtr(mem, 0, isa);
        Marshal.WriteInt32(mem, 8, isGlobal | hasSignature);
        Marshal.WriteInt32(mem, 12, 0);
        Marshal.WriteIntPtr(mem, 16, invoke);
        Marshal.WriteIntPtr(mem, 24, mem + 32);
        Marshal.WriteInt64(mem, 32, 0);
        Marshal.WriteInt64(mem, 40, 32);
        Marshal.WriteIntPtr(mem, 48, Marshal.StringToHGlobalAnsi(signature));
        return mem;
    }

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr InitFormat(IntPtr receiver, IntPtr selector, nuint commonFormat, double sampleRate, uint channels, byte interleaved);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr InitBuffer(IntPtr receiver, IntPtr selector, IntPtr format, uint frameCapacity);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void SetFrameLength(IntPtr receiver, IntPtr selector, uint length);
}
