using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Flyknit.Core.Platform;
using Flyknit.Core.Preview;
using Xunit;

namespace Flyknit.Core.Tests;

public class LocalFileServerTests
{
    private const string Origin = "app://localhost";

    // 资料库按 ID 给、媒体按 Range 分段给：和 Mac 外壳里接的宿主服务一样的用法
    private static LocalFileServer Start(byte[] media, List<string>? seen = null) => LocalFileServer.Start((kind, rest, query, range, _) =>
    {
        seen?.Add($"{kind}:{rest}:{query}");
        if (kind == "files" && rest == "lib1")
        {
            return Task.FromResult(new LocalResponse(200, "image/png", new MemoryStream(Encoding.UTF8.GetBytes("PNG!")), 4));
        }
        if (kind == "media" && rest == "tok")
        {
            var r = HttpRange.Parse(range, media.Length);
            if (r is null)
            {
                return Task.FromResult(new LocalResponse(200, "video/mp4", new MemoryStream(media), media.Length));
            }
            return Task.FromResult(new LocalResponse(206, "video/mp4", new BoundedStream(new MemoryStream(media), r.Start, r.Length), r.Length,
                $"bytes {r.Start}-{r.End}/{media.Length}"));
        }
        return Task.FromResult(LocalResponse.NotFound);
    }, Origin);

    [Fact]
    public async Task ServesFilesOnlyWithTheRightToken()
    {
        var seen = new List<string>();
        using var server = Start(Array.Empty<byte>(), seen);
        using var http = new HttpClient();

        var ok = await http.GetAsync($"{server.Base}files/lib1?thumb=1");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("PNG!", await ok.Content.ReadAsStringAsync());
        Assert.Equal("image/png", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new[] { "files:lib1:?thumb=1" }, seen);

        // 口令不对、不带口令：一律 404，处理函数都不会被调用
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{server.Port}/{new string('0', 32)}/files/lib1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{server.Port}/files/lib1")).StatusCode);
        Assert.Single(seen);
    }

    [Fact]
    public async Task RejectsOtherHostsAndMethods()
    {
        var seen = new List<string>();
        using var server = Start(Array.Empty<byte>(), seen);

        // DNS 重绑定：域名解析到 127.0.0.1，但 Host 头不是 127.0.0.1:端口
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        var request = $"GET /{server.Token}/files/lib1 HTTP/1.1\r\nHost: evil.example:{server.Port}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var reply = await new StreamReader(stream).ReadToEndAsync();
        Assert.StartsWith("HTTP/1.1 404", reply);

        using var http = new HttpClient();
        var post = await http.PostAsync($"{server.Base}files/lib1", new StringContent("x"));
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task VideoIsServedInRanges()
    {
        var media = new byte[1000];
        for (var i = 0; i < media.Length; i++)
        {
            media[i] = (byte)(i % 251);
        }
        using var server = Start(media);
        using var http = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Get, $"{server.Base}media/tok");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 199);
        var res = await http.SendAsync(req);

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal("bytes 100-199/1000", res.Content.Headers.ContentRange?.ToString());
        var body = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal(media[100..200], body);
        Assert.Contains("bytes", res.Headers.AcceptRanges);
    }

    [Fact]
    public async Task CorsOnlyForTheInterfaceOrigin()
    {
        using var server = Start(Array.Empty<byte>());
        using var http = new HttpClient();

        var mine = new HttpRequestMessage(HttpMethod.Get, $"{server.Base}files/lib1");
        mine.Headers.Add("Origin", Origin);
        var res = await http.SendAsync(mine);
        Assert.Equal(Origin, string.Join(",", res.Headers.GetValues("Access-Control-Allow-Origin")));

        var other = new HttpRequestMessage(HttpMethod.Get, $"{server.Base}files/lib1");
        other.Headers.Add("Origin", "https://evil.example");
        var res2 = await http.SendAsync(other);
        Assert.False(res2.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("files/a/b")]          // 不许带路径
    [InlineData("files/..")]
    [InlineData("files/a%2Fb")]        // 编码过的斜杠解开后也不行
    [InlineData("other/abc")]          // 不认识的类型
    [InlineData("files/")]
    public void RouteRejectsBadPaths(string tail)
    {
        const string token = "0123456789abcdef0123456789abcdef";
        Assert.Null(LocalFileServer.Route($"/{token}/{tail}", token));
    }

    [Fact]
    public void RouteSplitsKindAndId()
    {
        const string token = "0123456789abcdef0123456789abcdef";
        Assert.Equal(("media", "deadbeef"), LocalFileServer.Route($"/{token}/media/deadbeef", token));
        Assert.Null(LocalFileServer.Route($"/{token.ToUpperInvariant()}/media/deadbeef", token));
    }

    [Fact]
    public void RewritesVirtualHostsBothWays()
    {
        const string base_ = "http://127.0.0.1:5000/tok/";
        var json = "{\"url\":\"https://files.flyknit.local/abc?thumb=1\",\"v\":\"https://media.flyknit.local/t1\",\"html\":\"<img src=\\\"https://notices.flyknit.local/n1\\\">\",\"other\":\"https://example.com/x\"}";
        var page = LocalFileServer.Rewrite(json, base_, toPage: true);
        Assert.Contains("http://127.0.0.1:5000/tok/files/abc?thumb=1", page);
        Assert.Contains("http://127.0.0.1:5000/tok/media/t1", page);
        Assert.Contains("http://127.0.0.1:5000/tok/notices/n1", page);
        Assert.Contains("https://example.com/x", page);
        Assert.DoesNotContain("flyknit.local", page);
        Assert.Equal(json, LocalFileServer.Rewrite(page, base_, toPage: false));
    }

    [Fact]
    public void DropsMatchByNameAndSizeOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var drops = new DropRegistry(() => now);
        drops.Record(new[] { "/Users/an/报表.xlsx", "/Users/an/图/a.png", "/Users/an/资料" });
        long? Size(string p) => p switch { "/Users/an/报表.xlsx" => 1200, "/Users/an/图/a.png" => 33, _ => null };

        // 页面只能报名字和大小；对得上的给路径，大小不对的不给
        var got = drops.Match(new[] { ("报表.xlsx", 1200L), ("a.png", 34L), ("资料", 0L) }, Size);
        Assert.Equal(new[] { "/Users/an/报表.xlsx", "/Users/an/资料" }, got);
        // 同一个路径只给一次
        Assert.Empty(drops.Match(new[] { ("报表.xlsx", 1200L) }, Size));
        // 没拖进来过的名字造不出来
        Assert.Empty(drops.Match(new[] { ("passwd", 0L) }, Size));
    }

    [Fact]
    public void DropsExpire()
    {
        var now = DateTimeOffset.UtcNow;
        var drops = new DropRegistry(() => now);
        drops.Record(new[] { "/tmp/a.txt" });
        now += DropRegistry.Window + TimeSpan.FromSeconds(1);
        Assert.Empty(drops.Match(new[] { ("a.txt", 1L) }, _ => 1));
    }
}
