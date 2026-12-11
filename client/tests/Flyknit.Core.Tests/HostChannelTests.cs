using System;
using System.IO;
using Flyknit.Core.Platform;
using Xunit;

namespace Flyknit.Core.Tests;

public class HostChannelTests
{
    [Fact]
    public void MessagesWithTheRightTokenAreOpened()
    {
        var token = HostChannel.NewToken();
        Assert.Equal("{\"kind\":\"request\"}", HostChannel.Open(token + "\n{\"kind\":\"request\"}", token));
    }

    [Theory]
    [InlineData("{\"kind\":\"request\"}")] // 预览 iframe 直接发，不知道口令
    [InlineData("\n{\"kind\":\"request\"}")]
    [InlineData("wrong\n{\"kind\":\"request\"}")]
    [InlineData("")]
    [InlineData(null)]
    public void MessagesWithoutTheTokenAreDropped(string? raw)
    {
        Assert.Null(HostChannel.Open(raw, HostChannel.NewToken()));
    }

    [Fact]
    public void AnEmptyTokenNeverOpens()
    {
        Assert.Null(HostChannel.Open("\n{}", ""));
    }

    [Fact]
    public void TokensAreRandomAndUrlSafe()
    {
        var a = HostChannel.NewToken();
        Assert.NotEqual(a, HostChannel.NewToken());
        Assert.True(a.Length >= 40);
        Assert.DoesNotContain('+', a);
        Assert.DoesNotContain('/', a);
        Assert.DoesNotContain('=', a);
    }

    [Fact]
    public void StaticFilesStayInsideTheRoot()
    {
        var dir = Directory.CreateTempSubdirectory("fk-www-").FullName;
        var root = Path.Combine(dir, "wwwroot");
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        File.WriteAllText(Path.Combine(root, "index.html"), "<html>");
        File.WriteAllText(Path.Combine(root, "assets", "app.js"), "");
        File.WriteAllText(Path.Combine(dir, "secret.txt"), "x");
        try
        {
            Assert.Equal(Path.Combine(root, "index.html"), HostChannel.StaticFile(root, "/"));
            Assert.Equal(Path.Combine(root, "assets", "app.js"), HostChannel.StaticFile(root, "/assets/app.js"));
            Assert.Null(HostChannel.StaticFile(root, "/../secret.txt"));
            Assert.Null(HostChannel.StaticFile(root, "assets/../../secret.txt"));
            Assert.Null(HostChannel.StaticFile(root, "..\\secret.txt"));
            Assert.Null(HostChannel.StaticFile(root, Path.Combine(dir, "secret.txt")));
            Assert.Null(HostChannel.StaticFile(root, "/assets")); // 目录不给
            Assert.Null(HostChannel.StaticFile(root, "/missing.js"));
            // 名字以 wwwroot 开头的兄弟目录也不算在里面
            Directory.CreateDirectory(root + "2");
            File.WriteAllText(Path.Combine(root + "2", "x.js"), "");
            Assert.Null(HostChannel.StaticFile(root, "../wwwroot2/x.js"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
