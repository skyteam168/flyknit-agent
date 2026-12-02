using System.Text.Json;
using Flyknit.Core.Hosting;
using Flyknit.Core.Speech;
using Xunit;

namespace Flyknit.Core.Tests;

public class ReadAloudFeatureTests
{
    private sealed class FakeServer : ISpeechSynthesisService
    {
        public TtsStatus? Status = new(true, new[] { "zh", "en" });
        public Exception? StatusError;
        public int StatusCalls;
        public Func<string, string, SpeechAudioResult> Reply = (_, _) => new SpeechAudioResult(true, new byte[] { 1, 2, 3 }, "audio/wav", "", "");
        public readonly List<(string Text, string Lang)> Calls = new();

        public Task<TtsStatus?> GetTtsStatusAsync(CancellationToken ct)
        {
            StatusCalls++;
            if (StatusError is not null)
            {
                throw StatusError;
            }
            return Task.FromResult(Status);
        }

        public Task<SpeechAudioResult> SynthesizeAsync(string text, string language, CancellationToken ct)
        {
            Calls.Add((text, language));
            return Task.FromResult(Reply(text, language));
        }
    }

    private static BridgeArgs Args(object value) => new(JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement);

    private static JsonElement Json(object? result) => JsonDocument.Parse(JsonSerializer.Serialize(result)).RootElement;

    [Fact]
    public async Task SynthesizeReturnsBase64Audio()
    {
        var server = new FakeServer();
        var feature = new ReadAloudFeature(server);
        var r = Json(await feature.HandleAsync("readAloud.synthesize", Args(new { text = "  你好  ", language = "zh-CN" }), CancellationToken.None));
        Assert.True(r.GetProperty("ok").GetBoolean());
        Assert.Equal("audio/wav", r.GetProperty("mime").GetString());
        Assert.Equal(new byte[] { 1, 2, 3 }, Convert.FromBase64String(r.GetProperty("data").GetString()!));
        Assert.Equal(("你好", "zh-CN"), server.Calls.Single());
    }

    [Fact]
    public async Task EmptyOrTooLongTextNeverReachesServer()
    {
        var server = new FakeServer();
        var feature = new ReadAloudFeature(server);
        var empty = Json(await feature.HandleAsync("readAloud.synthesize", Args(new { text = "   " }), CancellationToken.None));
        var longText = Json(await feature.HandleAsync("readAloud.synthesize", Args(new { text = new string('字', ReadAloudFeature.MaxChars + 1) }), CancellationToken.None));
        Assert.False(empty.GetProperty("ok").GetBoolean());
        Assert.Equal("bad_request", longText.GetProperty("kind").GetString());
        Assert.Empty(server.Calls);
    }

    [Fact]
    public async Task FailureKindIsPassedThroughSoUiCanFallBack()
    {
        var server = new FakeServer { Reply = (_, _) => SpeechAudioResult.Fail("protected", "这段内容里有受保护的信息") };
        var feature = new ReadAloudFeature(server);
        var r = Json(await feature.HandleAsync("readAloud.synthesize", Args(new { text = "电话 13812345678" }), CancellationToken.None));
        Assert.False(r.GetProperty("ok").GetBoolean());
        Assert.Equal("protected", r.GetProperty("kind").GetString());
        Assert.False(r.TryGetProperty("data", out _));
    }

    [Fact]
    public async Task NetworkErrorBecomesBusyInsteadOfThrowing()
    {
        var server = new FakeServer { Reply = (_, _) => throw new HttpRequestException("down") };
        var feature = new ReadAloudFeature(server);
        var r = Json(await feature.HandleAsync("readAloud.synthesize", Args(new { text = "你好" }), CancellationToken.None));
        Assert.Equal("busy", r.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task StatusIsCachedAndRefreshedAfterTtl()
    {
        var now = DateTimeOffset.Parse("2026-12-02T08:00:00Z");
        var server = new FakeServer();
        var feature = new ReadAloudFeature(server, () => now);
        var r = Json(await feature.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None));
        Assert.True(r.GetProperty("enabled").GetBoolean());
        Assert.Equal(new[] { "zh", "en" }, r.GetProperty("languages").EnumerateArray().Select(x => x.GetString()).ToArray());
        await feature.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None);
        Assert.Equal(1, server.StatusCalls);
        now = now.AddMinutes(3);
        await feature.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None);
        Assert.Equal(2, server.StatusCalls);
    }

    [Fact]
    public async Task OldServerOrUnreachableServerMeansLocalVoice()
    {
        var server = new FakeServer { Status = null };
        var feature = new ReadAloudFeature(server);
        var r = Json(await feature.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None));
        Assert.False(r.GetProperty("enabled").GetBoolean());

        var down = new FakeServer { StatusError = new HttpRequestException("down") };
        var feature2 = new ReadAloudFeature(down);
        Assert.False(Json(await feature2.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None)).GetProperty("enabled").GetBoolean());
        await feature2.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None);
        Assert.Equal(2, down.StatusCalls); // 连不上的结果不缓存
    }

    [Fact]
    public async Task NotConfiguredReplyTurnsStatusOffImmediately()
    {
        var server = new FakeServer { Reply = (_, _) => SpeechAudioResult.Fail("not_configured", "还没有配置朗读模型") };
        var feature = new ReadAloudFeature(server);
        Assert.True(Json(await feature.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None)).GetProperty("enabled").GetBoolean());
        await feature.HandleAsync("readAloud.synthesize", Args(new { text = "你好" }), CancellationToken.None);
        Assert.False(Json(await feature.HandleAsync("readAloud.status", Args(new { }), CancellationToken.None)).GetProperty("enabled").GetBoolean());
    }
}
