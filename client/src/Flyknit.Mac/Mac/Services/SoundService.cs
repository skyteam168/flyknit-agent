using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Flyknit.Core.Notices;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版提示音：和 Windows 同一套音色（SoundThemes 里的 WAV），用系统自带的 afplay 放。
/// 开关、1.5 秒内只响一次、IT 关掉「通知提示音」时不响，都和 Windows 一样。
/// </summary>
public sealed class SoundService
{
    private readonly Func<string> _theme;
    private readonly Func<SoundCue, bool> _enabled;
    private readonly ConcurrentDictionary<(string, SoundCue), string> _files = new();
    private DateTimeOffset _last = DateTimeOffset.MinValue;
    private readonly object _gate = new();

    public SoundService(Func<string> theme, Func<SoundCue, bool> enabled)
    {
        _theme = theme;
        _enabled = enabled;
    }

    public void Play(SoundCue cue)
    {
        var theme = _theme();
        if (theme == SoundThemes.None || !_enabled(cue))
        {
            return;
        }
        lock (_gate)
        {
            var now = DateTimeOffset.Now;
            if (now - _last < TimeSpan.FromSeconds(1.5))
            {
                return;
            }
            _last = now;
        }
        PlayTheme(theme, cue);
    }

    public void Preview(string theme, SoundCue cue) => PlayTheme(SoundThemes.Normalize(theme), cue);

    private void PlayTheme(string theme, SoundCue cue)
    {
        try
        {
            if (SoundThemes.Wav(theme, cue) is null)
            {
                return;
            }
            var file = _files.GetOrAdd((theme, cue), k =>
            {
                var path = Path.Combine(Path.GetTempPath(), "FlyknitBuddy", "sounds", $"{k.Item1}-{k.Item2}.wav");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, SoundThemes.Wav(k.Item1, k.Item2)!);
                return path;
            });
            var psi = new ProcessStartInfo("/usr/bin/afplay") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(file);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("播放提示音失败", ex);
        }
    }
}
