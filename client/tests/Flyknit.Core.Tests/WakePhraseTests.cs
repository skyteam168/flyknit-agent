using Flyknit.Core.Voice;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>Mac 的唤醒词：系统识别给的是自由文字，自己比对有没有唤醒词。</summary>
public class WakePhraseTests
{
    [Theory]
    [InlineData("你好小飞", "zh-CN", "你好小飞")]
    [InlineData("你好，小飞。", "zh-CN", "你好小飞")]
    [InlineData("嗯 你好晓菲", "zh-CN", "你好小飞")]
    [InlineData("小菲小飞", "zh-CN", "小飞小飞")]
    [InlineData("Hey Flyknit", "en-US", "hey flyknit")]
    [InlineData("hey, fly knit!", "en-US", "hey flyknit")]
    [InlineData("Hello Fly Knit please", "en-US", "hello flyknit")]
    public void RecognizesWakePhrases(string transcript, string language, string expected) =>
        Assert.Equal(expected, WakePhrases.Match(transcript, WakePhrases.All[language]));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("小飞")]                 // 只提到名字不算
    [InlineData("你好")]
    [InlineData("今天小飞来了吗")]
    [InlineData("hey flight")]
    public void IgnoresEverythingElse(string? transcript)
    {
        Assert.Null(WakePhrases.Match(transcript, WakePhrases.All["zh-CN"]));
        Assert.Null(WakePhrases.Match(transcript, WakePhrases.All["en-US"]));
    }
}
