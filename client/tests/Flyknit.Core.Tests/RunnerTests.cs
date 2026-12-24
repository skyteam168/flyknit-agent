using System.Net;
using System.Text;
using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Headless;
using Flyknit.Core.Runner;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>服务端执行池的执行节点（docs/server-runner-design.md）：容器隔离参数、任务包里的限制只收不放、领 / 报循环。</summary>
public class RunnerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-runner").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class ScriptedGateway : IChatGateway
    {
        private readonly Queue<ChatTurn> _turns;
        public List<ChatRequest> Requests { get; } = new();

        public ScriptedGateway(params ChatTurn[] turns) => _turns = new Queue<ChatTurn>(turns);

        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_turns.Count > 0 ? _turns.Dequeue() : new ChatTurn { Content = "完成" });
        }
    }

    private sealed class ListAudit : IAuditSink
    {
        public List<AuditEntry> Entries { get; } = new();
        public void Record(AuditEntry entry) => Entries.Add(entry);
    }

    private static RunnerTask MakeTask(string text = "上周产量多少？", string permission = "readonly", bool devTools = false, Experts.Expert? expert = null) => new()
    {
        Id = 7,
        Channel = "eval",
        Text = text,
        Permission = permission,
        Rehearsal = true,
        Token = "fkt_secret",
        Security = devTools ? new() { [SecuritySettings.DeveloperTools] = new SecurityItem { Value = true } } : new(),
        Expert = expert,
    };

    [Fact]
    public void Container_is_isolated_and_the_token_never_goes_on_the_command_line()
    {
        var args = ContainerLauncher.RunArguments(new ContainerOptions { Network = "flyknit-egress" }, 42);
        var joined = string.Join(' ', args);
        Assert.Contains("--rm", args);
        Assert.Contains("--read-only", args);
        Assert.Contains("ALL", args[args.ToList().IndexOf("--cap-drop") + 1]);
        Assert.Contains("no-new-privileges", args);
        Assert.Equal("65534:65534", args[args.ToList().IndexOf("--user") + 1]);
        Assert.Equal("flyknit-egress", args[args.ToList().IndexOf("--network") + 1]);
        Assert.Contains("--pids-limit", args);
        Assert.Contains("--memory", args);
        Assert.Contains("flyknit-task-42", args);
        Assert.Equal(new[] { "flyknit", "runner-exec" }, args.TakeLast(2));
        Assert.DoesNotContain("fkt_", joined);
        Assert.DoesNotContain("-v", args); // 不挂载宿主的任何目录
        Assert.DoesNotContain("--privileged", args);
    }

    [Theory]
    [InlineData("{\"status\":\"succeeded\",\"answer\":\"12480\",\"error\":\"\"}", "succeeded", "12480")]
    [InlineData("log line\n{\"status\":\"failed\",\"answer\":\"\",\"error\":\"超时\"}\n", "failed", "")]
    public void Result_is_the_last_json_line(string stdout, string status, string answer)
    {
        var r = ContainerLauncher.ParseOutput(stdout, "", 0);
        Assert.Equal(status, r.Status);
        Assert.Equal(answer, r.Answer);
    }

    [Fact]
    public void Garbage_output_is_a_failure_with_the_stderr_tail()
    {
        var r = ContainerLauncher.ParseOutput("not json", "Unable to find image", 125);
        Assert.Equal("failed", r.Status);
        Assert.Contains("125", r.Error);
        Assert.Contains("Unable to find image", r.Error);
    }

    [Fact]
    public void Options_parse_and_reject_bad_values()
    {
        var (o, _) = RunnerOptions.Parse(new[] { "--server", "https://fk.example.com/", "--register", " abc ", "--timeout", "30", "--network", "egress" });
        Assert.NotNull(o);
        Assert.Equal("https://fk.example.com", o!.Server);
        Assert.Equal("abc", o.RegisterCode);
        Assert.Equal(TimeSpan.FromMinutes(30), o.Container.Timeout);
        Assert.Equal("egress", o.Container.Network);
        Assert.Null(RunnerOptions.Parse(new[] { "--server", "ftp://x" }).Options);
        Assert.Null(RunnerOptions.Parse(new[] { "--server", "fk.example.com" }).Options);
        Assert.Null(RunnerOptions.Parse(new[] { "--timeout", "0" }).Options);
        Assert.Null(RunnerOptions.Parse(new[] { "--parallel", "99" }).Options);
        Assert.Null(RunnerOptions.Parse(new[] { "--what" }).Options);
        Assert.Null(RunnerOptions.Parse(new[] { "--server" }).Options);
    }

    [Fact]
    public void Config_file_is_private()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var path = Path.Combine(_dir, "cfg", "runner.json");
        new RunnerConfig { Server = "https://x", Token = "fkr_t" }.Save(path);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal("fkr_t", RunnerConfig.Load(path).Token);
    }

    [Fact]
    public void Runner_sessions_have_no_developer_tools_or_personal_tools_and_never_full_permission()
    {
        var env = RunnerExec.BuildEnvironment(MakeTask(devTools: true), new ScriptedGateway(), new ListAudit());
        var session = new HeadlessSession(env, _dir, RunnerExec.PermissionOf("full"));
        Assert.Equal(PermissionMode.ReadOnly, session.Permission);
        var names = session.BuildTools().All.Select(t => t.Name).ToHashSet();
        Assert.DoesNotContain("git_commit", names);
        Assert.DoesNotContain("grep", names);
        Assert.DoesNotContain("memory_write", names);
        Assert.DoesNotContain("load_skill", names);
        Assert.DoesNotContain("open_app", names);
        Assert.Contains("read_file", names);
        Assert.Null(env.Approvals); // 不读不记「以后自动」
        Assert.Equal("runner", env.Actor);
        Assert.Equal(PermissionMode.Workspace, RunnerExec.PermissionOf("workspace"));
    }

    [Fact]
    public void Expert_only_takes_away()
    {
        var expert = new Experts.Expert { Id = "mes", Name = "MES", ReadOnly = true, DisallowedTools = new() { "run_shell" }, Instructions = "只答产量" };
        var env = RunnerExec.BuildEnvironment(MakeTask(permission: "workspace", expert: expert), new ScriptedGateway(), new ListAudit());
        var session = new HeadlessSession(env, _dir, RunnerExec.PermissionOf("workspace"));
        Assert.Equal(PermissionMode.ReadOnly, session.Permission);
        var names = session.BuildTools().All.Select(t => t.Name).ToHashSet();
        Assert.DoesNotContain("write_file", names);
        Assert.DoesNotContain("run_shell", names);
        var prompt = session.BuildPrompt("问");
        Assert.Contains("只答产量", prompt);
        Assert.Contains(PlanMode.RehearsalGuide.Trim()[..20], prompt);
        Assert.Contains("执行池", prompt);
    }

    [Fact]
    public async Task Writes_needing_confirmation_are_declined_and_audited_as_runner()
    {
        var target = Path.Combine(_dir, "out.txt");
        var gateway = new ScriptedGateway(
            new ChatTurn { ToolCalls = new[] { new ToolCall("c1", "write_file", JsonSerializer.Serialize(new { path = target, content = "x" })) } },
            new ChatTurn { Content = "写不了，只列出要改的内容" });
        var audit = new ListAudit();
        var result = await RunnerExec.RunAsync(MakeTask(permission: "readonly"), gateway, audit, _dir, CancellationToken.None);
        Assert.Equal("succeeded", result.Status);
        Assert.Equal("写不了，只列出要改的内容", result.Answer);
        Assert.False(File.Exists(target));
        Assert.All(audit.Entries, e => Assert.Equal("runner", e.Actor));
        Assert.Equal(Scenes.Agent, gateway.Requests[0].Scene);
    }

    [Fact]
    public async Task Exec_refuses_to_run_outside_the_container()
    {
        Environment.SetEnvironmentVariable(ContainerLauncher.ContainerMarker, null);
        var err = new StringWriter();
        var code = await RunnerCommand.ExecAsync(new StringReader("{}"), new StringWriter(), err, CancellationToken.None);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("容器", err.ToString());
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public int Takes;
        public List<string> Finished { get; } = new();
        public Func<int, HttpResponseMessage>? OnTake;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Assert.Equal("Bearer fkr_node", request.Headers.Authorization?.ToString());
            if (path == "/api/v1/runner/tasks")
            {
                return OnTake!(++Takes);
            }
            if (path.EndsWith("/finish"))
            {
                Finished.Add(path + " " + await request.Content!.ReadAsStringAsync(ct));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Loop_runs_each_task_reports_it_and_stops_when_the_token_is_revoked()
    {
        var server = new FakeServer
        {
            OnTake = n => n switch
            {
                1 => Json(new { tasks = new[] { new { id = 5, channel = "eval", text = "问", token = "fkt_x", permission = "readonly", rehearsal = true } } }),
                2 => Json(new { tasks = Array.Empty<object>() }),
                _ => Json(new { detail = "执行节点已被管理员停用" }, HttpStatusCode.Forbidden),
            },
        };
        var client = new RunnerClient(new HttpClient(server), "http://fk.test", "fkr_node");
        var ran = new List<int>();
        var log = new StringWriter();
        var code = await RunnerCommand.LoopAsync(client, (t, _) =>
        {
            ran.Add(t.Id);
            Assert.Equal("fkt_x", t.Token);
            return Task.FromResult(new RunnerResult { Status = "succeeded", Answer = "12480" });
        }, parallel: 2, log, CancellationToken.None, TimeSpan.Zero);
        Assert.Equal(ExitCodes.NotSignedIn, code);
        Assert.Equal(new[] { 5 }, ran);
        Assert.Single(server.Finished);
        Assert.Contains("/api/v1/runner/tasks/5/finish", server.Finished[0]);
        Assert.Contains("12480", server.Finished[0]);
        Assert.Contains("停用", log.ToString());
    }
}
