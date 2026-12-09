using System.Text.Json;
using Flyknit.Core.Chat;
using Flyknit.Core.Commands;
using Flyknit.Core.Demonstrations;
using Flyknit.Core.Gateway;
using Flyknit.Core.Hosting;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>演示一遍，AI 学会（docs/demonstrations.md）：敏感输入不录、步骤整理、草稿只是说明、开关。</summary>
public class DemonstrationTests
{
    private static DemoEvent Ev(string kind, string label = "", string? value = null, string url = "https://erp.corp.local/orders", string inputType = "",
        string hints = "", bool password = false, string role = "") =>
        new() { Kind = kind, Source = "browser", Label = label, Value = value, Url = url, InputType = inputType, Hints = hints, Password = password, Role = role };

    private static DemoRecorder Recording()
    {
        var r = new DemoRecorder();
        r.Start("browser");
        return r;
    }

    [Theory]
    [InlineData("password", "", "登录密码", false)]
    [InlineData("text", "otp-code", "验证码", false)]
    [InlineData("text", "", "Mật khẩu", false)]
    [InlineData("text", "card_number", "Card", false)]
    [InlineData("text", "", "备注", true)]
    public void PasswordAndSecretFieldsKeepNoValue(string inputType, string hints, string label, bool isPasswordFlag)
    {
        var r = Recording();
        var step = r.Add(Ev("input", label, "hunter2-秘密", inputType: inputType, hints: hints, password: isPasswordFlag))!;
        Assert.True(step.Sensitive);
        Assert.Null(step.Value);
        Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(r.Steps));
    }

    [Theory]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.c2lnbmF0dXJlLXZhbHVl", true)]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123456789", true)]
    [InlineData("4111 1111 1111 1111", true)]
    [InlineData("13812345678", false)]
    [InlineData("PO-2026-0815", false)]
    [InlineData("越南A厂 3 月出货", false)]
    public void SecretLookingValuesAreTreatedAsSensitive(string value, bool secret)
    {
        Assert.Equal(secret, DemoPrivacy.LooksSecret(value));
        var step = Recording().Add(Ev("input", "备注", value))!;
        Assert.Equal(secret, step.Sensitive);
    }

    [Fact]
    public void UrlsLoseCredentialsTokensAndFragments()
    {
        Assert.Equal("https://erp.corp.local/orders?page=2",
            DemoPrivacy.CleanUrl("https://bob:pw@erp.corp.local/orders?page=2&access_token=abc&sessionid=x#token=y"));
        Assert.Equal("", DemoPrivacy.CleanUrl("javascript:alert(1)"));
        Assert.Equal("", DemoPrivacy.CleanUrl("file:///C:/secret.txt"));
    }

    [Fact]
    public void TypingInOneBoxKeepsOnlyTheLastValueAndNoiseIsDropped()
    {
        var r = Recording();
        r.Add(Ev("open", url: "https://erp.corp.local/orders"));
        r.Add(Ev("open", url: "https://erp.corp.local/orders")); // 刷新
        r.Add(Ev("input", "客户", "越"));
        r.Add(Ev("input", "客户", "越南A厂"));
        r.Add(Ev("click", ""));                                   // 点在空白处
        r.Add(Ev("click", "查询", role: "button"));
        r.Add(Ev("hover", "菜单"));                               // 不认识的动作
        Assert.Equal(new[] { "open", "input", "click" }, r.Steps.Select(s => s.Kind));
        Assert.Equal("越南A厂", r.Steps[1].Value);
        Assert.Equal(new[] { 1, 2, 3 }, r.Steps.Select(s => s.Id));
    }

    [Fact]
    public void NothingIsRecordedWhenNotRecordingAndStepsAreCapped()
    {
        var r = new DemoRecorder();
        Assert.Null(r.Add(Ev("click", "查询")));
        r.Start("browser");
        for (var i = 0; i < DemoRecorder.MaxSteps + 5; i++)
        {
            r.Add(Ev("click", $"按钮{i}"));
        }
        Assert.Equal(DemoRecorder.MaxSteps, r.Steps.Count);
        Assert.Equal(5, r.Dropped);
        r.Stop();
        Assert.Null(r.Add(Ev("click", "再点")));
    }

    [Fact]
    public void DraftDescribesStepsAndMarksWhatTheEmployeeMustEnter()
    {
        var r = Recording();
        r.Add(Ev("open", url: "https://erp.corp.local/login") with { Title = "ERP 登录" });
        r.Add(Ev("input", "用户名", "nguyen"));
        r.Add(Ev("input", "密码", "hunter2", inputType: "password"));
        r.Add(Ev("submit", "登录"));
        r.Add(Ev("select", "仓库", "A 仓"));
        var draft = DemoDraft.Build(r.Steps, "查 ERP 库存", "zh-CN", new DateTime(2026, 12, 8, 9, 30, 0));
        Assert.Contains("# 查 ERP 库存", draft.Body);
        Assert.Contains("1. 打开 https://erp.corp.local/login（ERP 登录）", draft.Body);
        Assert.Contains("在「用户名」里填：nguyen（示例）", draft.Body);
        Assert.Contains("在「密码」里填写（员工自己填，没有录制内容）", draft.Body);
        Assert.Contains("在「仓库」里选「A 仓」", draft.Body);
        Assert.Contains("每一步照常走确认", draft.Body);
        Assert.DoesNotContain("hunter2", draft.Body + draft.ShortcutTemplate);
        Assert.Equal("demo-20261208-0930", draft.Name);   // 中文标题没有字母数字：按时间起名
        Assert.Equal("查ERP库存", draft.ShortcutName);
        Assert.StartsWith("按我演示过的步骤做：查 ERP 库存", draft.ShortcutTemplate);

        var vi = DemoDraft.Build(r.Steps, "Kiểm tra tồn kho", "vi-VN", DateTime.Now);
        Assert.Contains("nhân viên tự nhập", vi.Body);
        var en = DemoDraft.Build(r.Steps, "Check stock", "en-US", DateTime.Now);
        Assert.Equal("check-stock", en.Name);
        Assert.Contains("employee enters", en.Body);
    }

    private sealed class FakeGateway : IChatGateway
    {
        public string Reply { get; set; } = "";
        public List<ChatRequest> Requests { get; } = new();

        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new ChatTurn { Content = Reply });
        }
    }

    [Fact]
    public async Task PolishedDraftMustKeepTheEmployeeEntersPlaces()
    {
        var r = Recording();
        r.Add(Ev("input", "密码", "hunter2", inputType: "password"));
        r.Add(Ev("click", "登录"));
        var draft = DemoDraft.Build(r.Steps, "登录", "zh-CN", DateTime.Now);
        var gateway = new FakeGateway { Reply = "```markdown\n# 登录\n\n1. 输入密码 hunter2 后点登录，整个流程很简单。\n```" };
        Assert.Null(await DemoDraft.PolishAsync(gateway, draft, "zh-CN", default)); // 丢了「员工自己填」
        Assert.DoesNotContain("hunter2", gateway.Requests[0].Messages.Last().Content); // 发给模型的也没有密码

        gateway.Reply = "# 登录\n\n- 标「员工自己填」的地方不要代填。\n\n1. 在「密码」里填写（员工自己填，没有录制内容），然后点「登录」进入系统。";
        Assert.StartsWith("# 登录", await DemoDraft.PolishAsync(gateway, draft, "zh-CN", default));
    }

    private sealed class FakeSource : IDemoCaptureSource
    {
        public Action<DemoEvent>? Sink { get; private set; }
        public bool Stopped { get; private set; }

        public Task StartAsync(Action<DemoEvent> sink, CancellationToken ct)
        {
            Sink = sink;
            Stopped = false;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            Stopped = true;
            return Task.CompletedTask;
        }
    }

    private static BridgeArgs Args(object o) => new(JsonSerializer.SerializeToElement(o));

    private static string J(object? o) => JsonSerializer.Serialize(o);

    [Fact]
    public async Task FeatureRecordsOnlyWhenAllowedAndSavesOnlyWhatTheEmployeeApproved()
    {
        var allowed = false;
        var source = new FakeSource();
        var posted = new List<object>();
        var skills = new List<(string Name, string Description, string Body)>();
        var shortcuts = new List<SlashCommand>();
        var now = new DateTime(2026, 12, 8, 9, 0, 0);
        var feature = new DemonstrationFeature(() => allowed, s => s == "browser" ? source : null, posted.Add, new FakeGateway(),
            new DemoSaveTargets
            {
                SaveSkill = (n, d, b) => { skills.Add((n, d, b)); return (n, null); },
                SaveShortcut = c => { shortcuts.Add(c); return null; },
            }) { Clock = () => now };

        Assert.Contains("\"allowed\":false", J(await feature.HandleAsync("demo.status", Args(new { }), default)));
        Assert.Contains("disabled", J(await feature.HandleAsync("demo.start", Args(new { source = "browser" }), default)));
        Assert.Null(source.Sink);

        allowed = true;
        Assert.Contains("unavailable", J(await feature.HandleAsync("demo.start", Args(new { source = "desktop" }), default)));
        Assert.Contains("\"ok\":true", J(await feature.HandleAsync("demo.start", Args(new { source = "browser" }), default)));
        Assert.Contains("busy", J(await feature.HandleAsync("demo.start", Args(new { source = "browser" }), default)));
        source.Sink!(Ev("click", "查询"));
        source.Sink!(Ev("input", "密码", "hunter2", inputType: "password"));
        Assert.Equal(2, posted.Count(p => J(p).Contains("demo.step")));

        var stopped = J(await feature.HandleAsync("demo.stop", Args(new { }), default));
        Assert.True(source.Stopped);
        Assert.DoesNotContain("hunter2", stopped);
        source.Sink!(Ev("click", "停了以后")); // 停了以后捕获端再报的不收
        Assert.DoesNotContain("停了以后", J(await feature.HandleAsync("demo.status", Args(new { }), default)));

        // 员工审阅：删了一步，把一个标了敏感的又填上了值 → 照样不留
        var edited = new object[]
        {
            new { id = 1, kind = "click", label = "查询" },
            new { id = 2, kind = "input", label = "密码", value = "hunter2", sensitive = true },
            new { id = 3, kind = "input", label = "备注", value = "ghp_abcdefghijklmnopqrstuvwxyz0123456789" },
        };
        var draft = J(await feature.HandleAsync("demo.draft", Args(new { steps = edited, title = "查订单", lang = "zh-CN" }), default));
        Assert.DoesNotContain("hunter2", draft);
        Assert.DoesNotContain("ghp_", draft);
        Assert.Contains("\"polished\":false", draft);

        await feature.HandleAsync("demo.saveSkill", Args(new { name = "check-orders", description = "查订单", body = "# 查订单\n\n1. 点「查询」" }), default);
        await feature.HandleAsync("demo.saveShortcut", Args(new { name = "/查订单", title = "查订单", template = "按我演示过的步骤做：查订单" }), default);
        Assert.Equal("check-orders", Assert.Single(skills).Name);
        Assert.Equal("查订单", Assert.Single(shortcuts).Name);

        // 录制中 IT 关了开关：再收到动作就停
        await feature.HandleAsync("demo.start", Args(new { source = "browser" }), default);
        allowed = false;
        source.Sink!(Ev("click", "关了以后"));
        Assert.False(feature.Recording);
    }

    [Fact]
    public async Task RecordingStopsAfterTheTimeLimit()
    {
        var source = new FakeSource();
        var now = DateTime.Now;
        var feature = new DemonstrationFeature(() => true, _ => source, _ => { }, null,
            new DemoSaveTargets { SaveSkill = (n, _, _) => (n, null), SaveShortcut = _ => null }) { Clock = () => now };
        await feature.HandleAsync("demo.start", Args(new { source = "browser" }), default);
        now += DemonstrationFeature.MaxDuration + TimeSpan.FromSeconds(1);
        source.Sink!(Ev("click", "太晚了"));
        Assert.False(feature.Recording);
    }
}

/// <summary>录制脚本在真浏览器里报出来的动作（Playwright 驱动 Chromium 录的，见 Fixtures/demo）整理成步骤。</summary>
public class DemonstrationBrowserFixtureTests
{
    [Fact]
    public void RealBrowserEventsBecomeCleanSteps()
    {
        var r = new DemoRecorder();
        r.Start("browser");
        foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "demo", "browser-events.jsonl")))
        {
            if (line.Trim().Length > 0)
            {
                r.Add(JsonSerializer.Deserialize<DemoEvent>(line)!);
            }
        }
        var lines = r.Steps.Select(s => DemoDraft.Describe(s, "zh-CN")).ToList();
        Assert.Equal(new[]
        {
            "打开 https://erp.corp.local/login（ERP 登录）",
            "在「用户名」里填：nguyen（示例）",
            "在「密码」里填写（员工自己填，没有录制内容）",
            "在「验证码」里填写（员工自己填，没有录制内容）",
            "在「仓库」里选「B 仓」",
            "点「只看未发货」",
            "在「搜索订单」里填：PO-2026（示例）",
            "按 Enter",
            "点「登 录」",
            "点「导出 Excel」",
            "点「登 录」",
        }, lines);
    }
}
