using System.Net;
using System.Text;
using Flyknit.Core.Gateway;
using Flyknit.Core.Headless;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>审计 S-01：员工端 / 命令行的审计先落本机，断网、重启都不丢。</summary>
public class AuditOutboxTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-audit").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string File1 => Path.Combine(_dir, "data", "audit-outbox.jsonl");

    private static AuditEntry Entry(string tool, string decision = "auto") => new() { ToolName = tool, Decision = decision, Arguments = "{\"path\":\"D:/a.txt\"}" };

    /// <summary>可控的服务端：down 时抛网络错误，status 不为空时返回那个状态码。</summary>
    private sealed class FakeServer
    {
        public bool Down { get; set; }
        public int? Status { get; set; }
        public List<List<string>> Batches { get; } = new();

        public Task Send(IReadOnlyList<AuditEntry> items, CancellationToken ct)
        {
            if (Down)
            {
                throw new HttpRequestException("连不上");
            }
            if (Status is { } code)
            {
                throw new GatewayException("拒绝", code);
            }
            Batches.Add(items.Select(i => i.ToolName).ToList());
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task EntriesSurviveALongOutageAndAreAllReportedWhenTheServerComesBack()
    {
        var server = new FakeServer { Down = true };
        var now = DateTimeOffset.Parse("2026-12-26T08:00:00+08:00");
        var box = new AuditOutbox(server.Send, File1, timer: false, now: () => now);
        for (var i = 0; i < 450; i++)
        {
            box.Record(Entry($"t{i}"));
        }

        // 断网 30 分钟：一直失败、一直退避，一条都不丢（以前连续失败 5 次就丢掉这一批）
        for (var minute = 0; minute < 30; minute++)
        {
            now = now.AddMinutes(1);
            await box.FlushAsync();
        }
        Assert.Equal(450, box.Pending);
        Assert.True(box.Failures >= 5);

        server.Down = false;
        now = now.AddMinutes(11); // 退避最长 10 分钟
        await box.FlushAsync();

        Assert.Equal(0, box.Pending);
        Assert.Equal(new[] { 200, 200, 50 }, server.Batches.Select(b => b.Count));
        Assert.Equal(Enumerable.Range(0, 450).Select(i => $"t{i}"), server.Batches.SelectMany(b => b)); // 顺序不乱
        Assert.False(File.Exists(File1)); // 报完了，发件箱清空
    }

    [Fact]
    public async Task UnsentEntriesAreReportedAfterARestart()
    {
        var server = new FakeServer { Down = true };
        var first = new AuditOutbox(server.Send, File1, timer: false);
        first.Record(Entry("run_shell", "allowed"));
        first.Record(Entry("delete_path", "blocked")); // 被阻止的会马上试着报一次：这时也连不上
        await first.FlushAsync(force: true);
        first.Dispose();
        Assert.True(File.Exists(File1));

        // 程序重启：从文件里接着报
        server.Down = false;
        var second = new AuditOutbox(server.Send, File1, timer: false);
        Assert.Equal(2, second.Pending);
        await second.FlushAsync();

        Assert.Equal(new[] { "run_shell", "delete_path" }, server.Batches.SelectMany(b => b));
        Assert.Equal(0, second.Pending);
        Assert.False(File.Exists(File1));
    }

    [Fact]
    public async Task OnlyRejectedDataIsDroppedNotAuthOrRateLimitErrors()
    {
        foreach (var code in new[] { 401, 403, 408, 429, 500, 502 })
        {
            var server = new FakeServer { Status = code };
            var box = new AuditOutbox(server.Send, null, timer: false);
            box.Record(Entry("a"));
            await box.FlushAsync(force: true);
            Assert.Equal(1, box.Pending); // 留着重试
        }
        foreach (var code in new[] { 400, 413, 422 })
        {
            var warnings = new List<string>();
            var server = new FakeServer { Status = code };
            var box = new AuditOutbox(server.Send, null, (m, _) => warnings.Add(m), timer: false);
            box.Record(Entry("a"));
            await box.FlushAsync(force: true);
            Assert.Equal(0, box.Pending); // 数据本身有问题：丢掉，并记日志
            Assert.Contains(warnings, w => w.Contains("拒绝"));
        }
    }

    [Fact]
    public async Task BackoffDoublesUpToTenMinutesAndBlockedCommandsSkipIt()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), AuditOutbox.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(40), AuditOutbox.Backoff(2));
        Assert.Equal(TimeSpan.FromMinutes(10), AuditOutbox.Backoff(20));

        var server = new FakeServer { Down = true };
        var now = DateTimeOffset.Parse("2026-12-26T08:00:00+08:00");
        var box = new AuditOutbox(server.Send, null, timer: false, now: () => now);
        box.Record(Entry("a"));
        await box.FlushAsync();
        Assert.Equal(1, box.Failures);
        await box.FlushAsync(); // 还在退避期：不试
        Assert.Equal(1, box.Failures);

        server.Down = false;
        box.Record(Entry("rm", "blocked")); // 被阻止的危险命令不等退避，马上报
        await Task.Delay(50);
        Assert.Equal(0, box.Pending);
    }

    [Fact]
    public void TheBacklogIsCappedByDroppingTheOldest()
    {
        var warnings = new List<string>();
        var box = new AuditOutbox((_, _) => throw new HttpRequestException("x"), File1, (m, _) => warnings.Add(m), timer: false);
        for (var i = 0; i < AuditOutbox.MaxQueued + 3; i++)
        {
            box.Record(Entry($"t{i}"));
        }
        Assert.Equal(AuditOutbox.MaxQueued, box.Pending);
        Assert.Contains(warnings, w => w.Contains("丢掉最早的"));
        var reloaded = new AuditOutbox((_, _) => Task.CompletedTask, File1, timer: false);
        Assert.Equal(AuditOutbox.MaxQueued, reloaded.Pending);
    }

    [Fact]
    public void AHalfWrittenLineFromAPowerCutIsSkipped()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File1)!);
        File.WriteAllText(File1, "{\"tool_name\":\"read_file\",\"decision\":\"auto\"}\n{\"tool_name\":\"wri", new UTF8Encoding(false));
        var box = new AuditOutbox((_, _) => Task.CompletedTask, File1, timer: false);
        Assert.Equal(1, box.Pending);
    }

    // ---------- 命令行 ----------

    private sealed class AuditHandler : HttpMessageHandler
    {
        public bool Down { get; set; }
        public int Posts { get; private set; }
        public int Items { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down)
            {
                throw new HttpRequestException("连不上");
            }
            Posts++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            Items += body.Split("\"tool_name\"").Length - 1;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task TheCommandLineSpoolsWhatItCouldNotReportAndSendsItNextTime()
    {
        var spool = Path.Combine(_dir, "data", "audit-outbox-cli.jsonl");
        var handler = new AuditHandler { Down = true };
        var server = new FlyknitServerClient(new HttpClient(handler), "http://server", "token");
        var warnings = new List<string>();

        var run1 = new BufferedAudit(spool);
        run1.Record(Entry("run_shell"));
        run1.Record(Entry("write_file"));
        await run1.FlushAsync(server, warnings.Add);
        Assert.Contains(warnings, w => w.Contains("已暂存在本机"));
        Assert.Equal(2, File.ReadAllLines(spool).Length);

        // 下一次运行：网好了，先补报上次的，再报这次的
        handler.Down = false;
        var run2 = new BufferedAudit(spool);
        run2.Record(Entry("read_file"));
        await run2.FlushAsync(server, warnings.Add);
        Assert.Equal(3, handler.Items);
        Assert.Equal(0, new FileInfo(spool).Length);

        // 执行节点（容器里）不暂存：报不上去照旧只提示
        handler.Down = true;
        var runner = new BufferedAudit();
        runner.Record(Entry("x"));
        await runner.FlushAsync(server, warnings.Add);
        Assert.Contains(warnings, w => w.StartsWith("审计记录上报失败（1 条）："));
    }

    [Fact]
    public void TheSpoolLivesInTheProfileDataFolder()
    {
        Assert.Null(new LocalProfile().AuditSpoolFile);
        Assert.Equal(Path.Combine(_dir, "data", "audit-outbox-cli.jsonl"), new LocalProfile { Root = _dir }.AuditSpoolFile);
    }
}
