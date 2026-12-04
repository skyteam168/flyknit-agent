using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Voice;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;

namespace Flyknit.Client.Services.Audio;

/// <summary>
/// 唤醒词（docs/voice-chat.md 第二期）：Windows 自带的离线语音识别，只认 <see cref="WakePhrases"/> 里那几个短语。
/// 用的是系统装好的语音识别语言包，声音只在这台电脑上处理，不联网、不经过服务端，不引第三方库。
///
/// 用不了的情况（返回原因，界面显示给员工）：这台电脑没装中文 / 英文的语音识别；
/// 系统设置里「允许桌面应用访问麦克风」关着；语音识别服务出错。
/// </summary>
public sealed class WindowsWakeWordSpotter : IWakeWordSpotter
{
    private SpeechRecognizer? _recognizer;
    private volatile bool _wanted;

    public event Action<string>? Heard;

    public async Task<string?> StartAsync(string language, IReadOnlyDictionary<string, string[]> phrases, CancellationToken ct)
    {
        IReadOnlyList<Language> installed;
        try
        {
            installed = SpeechRecognizer.SupportedGrammarLanguages.ToList();
        }
        catch (Exception ex)
        {
            return "这台电脑的语音识别用不了：" + ex.Message;
        }
        var tag = Pick(language, phrases.Keys, installed.Select(l => l.LanguageTag).ToList());
        if (tag is null)
        {
            return "这台电脑没有装中文或英文的语音识别（Windows 设置 › 时间和语言 › 语音），唤醒词用不了";
        }
        try
        {
            var recognizer = new SpeechRecognizer(new Language(tag));
            var key = phrases.Keys.First(k => SameLanguage(k, tag));
            recognizer.Constraints.Add(new SpeechRecognitionListConstraint(phrases[key], "wake"));
            var compiled = await recognizer.CompileConstraintsAsync();
            ct.ThrowIfCancellationRequested();
            if (compiled.Status != SpeechRecognitionResultStatus.Success)
            {
                recognizer.Dispose();
                return "唤醒词准备失败（" + compiled.Status + "）";
            }
            // 一直听：默认安静一会儿就自己结束，这里设得很长，结束了也会重新开始
            recognizer.ContinuousRecognitionSession.AutoStopSilenceTimeout = TimeSpan.FromDays(1);
            recognizer.ContinuousRecognitionSession.ResultGenerated += OnResult;
            recognizer.ContinuousRecognitionSession.Completed += OnCompleted;
            _recognizer = recognizer;
            _wanted = true;
            await recognizer.ContinuousRecognitionSession.StartAsync(SpeechContinuousRecognitionMode.Default);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            await StopAsync();
            return "系统不允许使用麦克风（Windows 设置 › 隐私 › 麦克风 › 允许桌面应用访问麦克风）";
        }
        catch (Exception ex)
        {
            await StopAsync();
            return "唤醒词启动失败：" + ex.Message;
        }
    }

    /// <summary>界面语言优先，其次中文、英文；只挑这台电脑装了的。</summary>
    internal static string? Pick(string preferred, IEnumerable<string> ours, IReadOnlyList<string> installed)
    {
        var order = new List<string> { preferred, "zh-CN", "en-US" };
        foreach (var want in order)
        {
            if (!ours.Any(k => SameLanguage(k, want)))
            {
                continue;
            }
            var hit = installed.FirstOrDefault(i => string.Equals(i, want, StringComparison.OrdinalIgnoreCase))
                ?? installed.FirstOrDefault(i => SameLanguage(i, want));
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }

    private static bool SameLanguage(string a, string b) =>
        string.Equals(a.Split('-')[0], b.Split('-')[0], StringComparison.OrdinalIgnoreCase);

    private void OnResult(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionResultGeneratedEventArgs args)
    {
        var r = args.Result;
        // 只要中、高把握的：低把握的多半是别人在说别的
        if (r.Status == SpeechRecognitionResultStatus.Success
            && r.Confidence is SpeechRecognitionConfidence.High or SpeechRecognitionConfidence.Medium
            && !string.IsNullOrWhiteSpace(r.Text))
        {
            Heard?.Invoke(r.Text);
        }
    }

    private async void OnCompleted(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionCompletedEventArgs args)
    {
        // 系统自己结束了（超时、音频设备换了）：还要听就重新开始
        if (!_wanted || _recognizer is null)
        {
            return;
        }
        try
        {
            await Task.Delay(1000);
            if (_wanted && _recognizer is { } recognizer)
            {
                await recognizer.ContinuousRecognitionSession.StartAsync(SpeechContinuousRecognitionMode.Default);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("唤醒词重新开始失败", ex);
        }
    }

    public async Task StopAsync()
    {
        _wanted = false;
        var recognizer = _recognizer;
        _recognizer = null;
        if (recognizer is null)
        {
            return;
        }
        recognizer.ContinuousRecognitionSession.ResultGenerated -= OnResult;
        recognizer.ContinuousRecognitionSession.Completed -= OnCompleted;
        try
        {
            await recognizer.ContinuousRecognitionSession.CancelAsync();
        }
        catch (Exception)
        {
            // 没在听（启动失败、已经结束）
        }
        recognizer.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
