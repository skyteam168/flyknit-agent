using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Browser;
using Flyknit.Core.Credentials;
using Flyknit.Core.Desktop;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>密码保管箱：存取不落明文、只填到登记的网站 / 程序、只填进对的框、勾了「直接用」才不问、密码不出现在给模型的结果里。</summary>
public class CredentialVaultTests : IDisposable
{
    private const string Secret = "Fk#2026-very-secret";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fk-vault-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>测试用的「加密」：可逆但和明文不同；Throw=true 模拟加不了密。</summary>
    private sealed class FakeProtector : ISecretProtector
    {
        public bool Throw { get; set; }
        public string Protect(string plain) => Throw ? throw new InvalidOperationException("no dpapi") : "enc:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new string(plain.Reverse().ToArray())));
        public string Unprotect(string stored) => new(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(stored["enc:".Length..])).Reverse().ToArray());
    }

    private CredentialVault Vault(FakeProtector? p = null) => new(Path.Combine(_dir, "credentials.json"), p ?? new FakeProtector());

    private static CredentialInput Input(string name = "ERP", bool auto = false, string? id = null, string? password = Secret) =>
        new(id, name, "zhangsan", password, new[] { "https://erp.factory.com:8443/login" }, new[] { "C:\\Program Files\\ERP\\erp.exe" }, auto);

    private static JsonElement Args(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement.Clone();

    [Fact]
    public void SavedPasswordIsNeverWrittenInPlainText()
    {
        var vault = Vault();
        var (entry, error) = vault.Save(Input());
        Assert.Null(error);
        Assert.Equal(new[] { "erp.factory.com" }, entry!.Sites);
        Assert.Equal(new[] { "erp" }, entry.Apps);
        var file = File.ReadAllText(Path.Combine(_dir, "credentials.json"));
        Assert.DoesNotContain(Secret, file);
        Assert.Equal(Secret, vault.SecretFor(entry));
        Assert.NotNull(vault.Find("erp")!.LastUsedAt);
    }

    [Fact]
    public void WhenEncryptionFailsNothingIsSaved()
    {
        var vault = Vault(new FakeProtector { Throw = true });
        var (entry, error) = vault.Save(Input());
        Assert.Null(entry);
        Assert.Equal("protect_failed", error);
        Assert.Empty(vault.List());
        Assert.False(File.Exists(Path.Combine(_dir, "credentials.json")) && File.ReadAllText(Path.Combine(_dir, "credentials.json")).Contains(Secret));
    }

    [Fact]
    public void SaveValidatesNameTargetsAndPassword()
    {
        var vault = Vault();
        Assert.Equal("invalid_name", vault.Save(Input(name: "  ")).Error);
        Assert.Equal("invalid_target", vault.Save(new CredentialInput(null, "X", "u", "p", new[] { "*.evil.com" }, Array.Empty<string>(), false)).Error);
        Assert.Equal("need_password", vault.Save(Input(password: "")).Error);
        var (e, _) = vault.Save(Input());
        Assert.Equal("exists", vault.Save(Input(name: "erp")).Error);
        // 修改时不填密码 = 保留原来的
        var (edited, err) = vault.Save(Input(id: e!.Id, password: "", auto: true));
        Assert.Null(err);
        Assert.True(edited!.AutoUse);
        Assert.Equal(Secret, vault.SecretFor(edited));
        Assert.True(vault.Delete(e.Id));
        Assert.Empty(vault.List());
    }

    [Fact]
    public void HostMustMatchExactlySoLookAlikeLoginPagesGetNothing()
    {
        var (entry, _) = Vault().Save(Input());
        var pwd = new BrowserElement { Index = 5, Tag = "input", Type = "password", Label = "密码" };
        Assert.Equal(RiskLevel.Confirm, CredentialRisk.Browser(entry, pwd, "erp.factory.com", true, PermissionMode.Workspace).Level);
        foreach (var host in new[] { "erp.factory.com.evil.net", "evil-erp.factory.com", "factory.com", "erp-factory.com", "" })
        {
            Assert.Equal(RiskLevel.Blocked, CredentialRisk.Browser(entry, pwd, host, true, PermissionMode.Workspace).Level);
        }
    }

    [Fact]
    public void PasswordGoesOnlyIntoPasswordBoxesAndUsernameNeverDoes()
    {
        var (entry, _) = Vault().Save(Input());
        var pwd = new BrowserElement { Index = 5, Tag = "input", Type = "password" };
        var text = new BrowserElement { Index = 2, Tag = "input", Name = "q", Label = "搜索" };
        Assert.Equal(RiskLevel.Blocked, CredentialRisk.Browser(entry, text, "erp.factory.com", true, PermissionMode.Workspace).Level);
        Assert.Equal(RiskLevel.Blocked, CredentialRisk.Browser(entry, pwd, "erp.factory.com", false, PermissionMode.Workspace).Level);
        Assert.NotEqual(RiskLevel.Blocked, CredentialRisk.Browser(entry, text, "erp.factory.com", false, PermissionMode.Workspace).Level);
        Assert.Equal(RiskLevel.Blocked, CredentialRisk.Browser(entry, pwd, "erp.factory.com", true, PermissionMode.ReadOnly).Level);
    }

    [Fact]
    public void TickingUseDirectlySkipsTheQuestionOtherwiseAskOncePerTask()
    {
        var vault = Vault();
        var (asked, _) = vault.Save(Input("ERP"));
        var (direct, _) = vault.Save(Input("ERP2", auto: true));
        var pwd = new BrowserElement { Index = 5, Tag = "input", Type = "password" };
        var a = CredentialRisk.Browser(asked, pwd, "erp.factory.com", true, PermissionMode.Workspace);
        Assert.Equal(RiskLevel.Confirm, a.Level);
        Assert.Equal("credential:" + asked!.Id, a.SessionKey);
        Assert.Null(a.Rule); // 不能记成永久规则
        Assert.Equal(RiskLevel.Auto, CredentialRisk.Browser(direct, pwd, "erp.factory.com", true, PermissionMode.Workspace).Level);
    }

    private sealed class FillDriver : IBrowserDriver
    {
        public BrowserPage? LastPage { get; set; }
        public List<(int Index, string Secret, bool Password, string Hosts)> Fills { get; } = new();
        public Task<BrowserPage> OpenAsync(string url, CancellationToken ct) => throw new NotSupportedException();
        public Task<BrowserPage> ReadAsync(CancellationToken ct) => Task.FromResult(LastPage!);
        public Task<(string Result, BrowserPage Page)> RunAsync(string script, string action, CancellationToken ct) => throw new NotSupportedException();

        public Task<(string Result, BrowserPage? Page)> FillSecretAsync(int index, string secret, bool password, IReadOnlyCollection<string> hosts, CancellationToken ct)
        {
            Fills.Add((index, secret, password, string.Join(",", hosts)));
            return Task.FromResult<(string, BrowserPage?)>(("OK", LastPage));
        }
    }

    private static BrowserPage LoginPage(string url) => new()
    {
        Url = url,
        Title = "登录",
        Elements = new()
        {
            new() { Index = 1, Tag = "input", Name = "user", Label = "用户名" },
            new() { Index = 2, Tag = "input", Type = "password", Name = "pwd", Label = "密码" },
            new() { Index = 3, Tag = "button", Type = "submit", Label = "登录" },
        },
    };

    [Fact]
    public async Task FillToolPassesThePasswordToTheDriverButNeverToTheModel()
    {
        var vault = Vault();
        vault.Save(Input(auto: true));
        var driver = new FillDriver { LastPage = LoginPage("https://erp.factory.com/login") };
        var ctx = new ToolContext { Policy = CommandPolicy.Default(), ConversationId = "c1", Browser = driver };
        var tool = new BrowserFillCredentialTool(vault);

        var user = await tool.ExecuteAsync(Args(new { index = 1, credential = "ERP", field = "username" }), ctx, CancellationToken.None);
        var pass = await tool.ExecuteAsync(Args(new { index = 2, credential = "ERP" }), ctx, CancellationToken.None);

        Assert.True(user.Ok, user.Output);
        Assert.True(pass.Ok, pass.Output);
        Assert.Equal((1, "zhangsan", false, "erp.factory.com"), driver.Fills[0]);
        Assert.Equal((2, Secret, true, "erp.factory.com"), driver.Fills[1]);
        Assert.DoesNotContain(Secret, pass.Output);
        Assert.DoesNotContain(Secret, tool.Describe(Args(new { index = 2, credential = "ERP" })));
        Assert.Contains("内容不显示", pass.Output);
    }

    [Fact]
    public async Task FillToolRechecksThePageBeforeFilling()
    {
        var vault = Vault();
        vault.Save(Input(auto: true));
        var driver = new FillDriver { LastPage = LoginPage("https://erp.factory.com.evil.net/login") };
        var ctx = new ToolContext { Policy = CommandPolicy.Default(), ConversationId = "c1", Browser = driver };
        var tool = new BrowserFillCredentialTool(vault);

        Assert.Equal(RiskLevel.Blocked, tool.Assess(Args(new { index = 2, credential = "ERP" }), ctx).Level);
        var r = await tool.ExecuteAsync(Args(new { index = 2, credential = "ERP" }), ctx, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Empty(driver.Fills);

        var missing = await tool.ExecuteAsync(Args(new { index = 2, credential = "OA" }), ctx, CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.DoesNotContain("zhangsan", missing.Output);
    }

    private sealed class DeskDriver : IDesktopDriver
    {
        public DesktopSnapshot? Last { get; set; }
        public List<(int, string, bool)> Fills { get; } = new();
        public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DesktopWindow>>(new[] { Last!.Window });
        public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));

        public Task<DesktopActionResult> FillSecretAsync(int index, string secret, bool password, IReadOnlyCollection<string> apps, CancellationToken ct)
        {
            Fills.Add((index, secret, password));
            return Task.FromResult(DesktopActionResult.Done(Last));
        }
    }

    private static DesktopSnapshot Window(string process) => new(new DesktopWindow(9, "登录", process, 1), new[]
    {
        new DesktopElement { Index = 1, Role = "edit", Name = "用户名" },
        new DesktopElement { Index = 2, Role = "edit", Name = "密码", IsPassword = true },
    });

    [Fact]
    public async Task DesktopFillOnlyWorksInTheRegisteredAllowedProgram()
    {
        var vault = Vault();
        vault.Save(Input());
        var driver = new DeskDriver { Last = Window("ERP") };
        var allow = new DesktopOptions(new[] { "erp", "wms" }, false);
        var tool = new DesktopFillCredentialTool(vault, driver, () => allow);
        var ctx = new ToolContext { Policy = CommandPolicy.Default(), ConversationId = "c1" };

        Assert.Equal(RiskLevel.Confirm, tool.Assess(Args(new { index = 2, credential = "ERP" }), ctx).Level);
        Assert.Equal(RiskLevel.Blocked, tool.Assess(Args(new { index = 1, credential = "ERP" }), ctx).Level); // 不是密码框

        var r = await tool.ExecuteAsync(Args(new { index = 2, credential = "ERP" }), ctx, CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        Assert.Equal((2, Secret, true), driver.Fills.Single());
        Assert.DoesNotContain(Secret, r.Output);

        driver.Last = Window("WMS"); // IT 允许操作，但这条账号没登记这个程序
        Assert.Equal(RiskLevel.Blocked, tool.Assess(Args(new { index = 2, credential = "ERP" }), ctx).Level);
        driver.Last = Window("notepad"); // IT 不允许操作的程序
        Assert.Equal(RiskLevel.Blocked, tool.Assess(Args(new { index = 2, credential = "ERP" }), ctx).Level);
    }

    private static RunScope Scope(Conversation conv) => new()
    {
        Conversation = conv, Query = "q", RunId = "r", Scene = "agent", NewUserMessage = true, Confirm = new AllowAll(),
    };

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    [Fact]
    public async Task RunExtensionOnlyAppearsWhenSwitchedOnInAgentModeWithSavedAccounts()
    {
        var vault = Vault();
        var on = false;
        var ext = new CredentialRunExtension(() => on, () => vault, _ => null, () => new DesktopOptions(Array.Empty<string>(), true));
        var agent = new Conversation { Id = "c1", Mode = ConversationMode.Agent };
        Assert.Null(await ext.PrepareAsync(Scope(agent), CancellationToken.None));
        on = true;
        Assert.Null(await ext.PrepareAsync(Scope(agent), CancellationToken.None)); // 还没存账号
        vault.Save(Input());
        var c = await ext.PrepareAsync(Scope(agent), CancellationToken.None);
        Assert.NotNull(c);
        Assert.Contains(c!.Tools!, t => t.Name == "browser_fill_credential");
        Assert.DoesNotContain(c.Tools!, t => t.Name == "desktop_fill_credential"); // 没有桌面驱动
        Assert.Contains("ERP", c.SystemPrompt);
        Assert.DoesNotContain("zhangsan", c.SystemPrompt);
        Assert.DoesNotContain(Secret, c.SystemPrompt);
        Assert.Null(await ext.PrepareAsync(Scope(new Conversation { Id = "c2", Mode = ConversationMode.Chat }), CancellationToken.None));
    }

    [Fact]
    public void AfterReadingSuspiciousContentEvenUseDirectlyAccountsAskAgain()
    {
        var vault = Vault();
        foreach (var tool in new ITool[] { new BrowserFillCredentialTool(vault), new DesktopFillCredentialTool(vault, new DeskDriver(), () => new DesktopOptions(Array.Empty<string>(), false)) })
        {
            Assert.False(PlanMode.Allows(tool));
            Assert.False(PromptInjectionGuard.StaysAutomaticWhenTainted(tool.Name, PolicyDecision.Auto(), PlanMode.Allows(tool)));
        }
    }
}
