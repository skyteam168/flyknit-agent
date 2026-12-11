using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Meetings;
using Flyknit.Core.Voice;

namespace Flyknit.Client.Services.Audio;

// Mac 版第一步还没有接 CoreAudio：麦克风、录扬声器、唤醒词都报「这台电脑用不了」，
// 语音输入、语音对话、录音纪要在界面上照已有逻辑显示为不可用；文字办事不受影响。

public sealed class AudioDeviceException : Exception
{
    public AudioDeviceException(string message) : base(message) { }
}

public sealed class WaveInRecorder : IDisposable
{
#pragma warning disable CS0067
    public event Action<double>? LevelChanged;
    public event Action<byte[]>? DataAvailable;
#pragma warning restore CS0067
    public bool KeepAudio { get; init; } = true;
    public long ByteCount => 0;
    public double Peak => 0;
    public TimeSpan Elapsed => TimeSpan.Zero;

    public static bool HasDevice() => false;

    public void Start() => throw new AudioDeviceException("Mac 版暂不支持录音");

    public byte[] Stop() => Array.Empty<byte>();

    public void Cancel() { }

    public void Dispose() { }
}

public static class MicAudioSource
{
    public static IAudioSource? TryCreate() => null;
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
