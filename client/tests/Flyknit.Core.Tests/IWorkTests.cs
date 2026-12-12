using System.IO.Compression;
using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Documents;
using Flyknit.Core.Storage;
using Flyknit.Core.Preview;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// Keynote / Pages / Numbers 接入：格式对应表、read_document 读 iWork、convert_document 转格式（假 App）、封面预览。
/// 真的让 Keynote 打开、导出要在装了 iWork 的 Mac 上试（CI 机器没装）。
/// </summary>
public sealed class IWorkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("flyknit-iwork").FullName;
    private readonly string _work;
    private readonly List<FileChange> _changes = new();
    private readonly FileBackup _backup;

    public IWorkTests()
    {
        _work = Path.Combine(_root, "work");
        Directory.CreateDirectory(_work);
        _backup = new FileBackup(Path.Combine(_root, "backups"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    /// <summary>假的 iWork：导出成 Office 时拷一份测试用的 Office 文件，存成原生 / PDF 时写几个字节；记下每次调用。</summary>
    private sealed class FakeConverter : IWorkConverter
    {
        public readonly List<(IWorkApp App, string Source, string Output, string Target)> Calls = new();
        public HashSet<IWorkApp> Installed { get; } = new() { IWorkApp.Keynote, IWorkApp.Pages, IWorkApp.Numbers };
        public string? Fail { get; set; }

        public bool IsInstalled(IWorkApp app) => Installed.Contains(app);

        public Task ConvertAsync(IWorkApp app, string source, string output, string target, CancellationToken ct)
        {
            Calls.Add((app, source, output, target));
            if (Fail is not null)
            {
                throw new IWorkException(Fail);
            }
            var fixture = target switch
            {
                "pptx" => "report.pptx",
                "docx" => "quote.docx",
                "xlsx" => "sales.xlsx",
                _ => null,
            };
            if (fixture is not null)
            {
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "office", fixture), output, true);
            }
            else
            {
                File.WriteAllBytes(output, new byte[] { 1, 2, 3, (byte)target.Length });
            }
            return Task.CompletedTask;
        }
    }

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    private ToolContext Ctx(PermissionMode mode = PermissionMode.Workspace) => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Workspace = _work,
        Permission = mode,
        Backup = _backup,
        RecordChange = _changes.Add,
    };

    private static JsonElement Args(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement.Clone();

    private string P(string name) => Path.Combine(_work, name);

    [Theory]
    [InlineData("a.key", "pptx", IWorkApp.Keynote, "pptx", ".pptx")]
    [InlineData("a.key", "PowerPoint", IWorkApp.Keynote, "pptx", ".pptx")]
    [InlineData("a.key", "pdf", IWorkApp.Keynote, "pdf", ".pdf")]
    [InlineData("a.pages", "docx", IWorkApp.Pages, "docx", ".docx")]
    [InlineData("a.numbers", ".xlsx", IWorkApp.Numbers, "xlsx", ".xlsx")]
    [InlineData("a.pptx", "keynote", IWorkApp.Keynote, "native", ".key")]
    [InlineData("a.docx", "pages", IWorkApp.Pages, "native", ".pages")]
    [InlineData("a.xlsx", "numbers", IWorkApp.Numbers, "native", ".numbers")]
    [InlineData("a.xlsx", "pdf", IWorkApp.Numbers, "pdf", ".pdf")]
    public void PlansConversions(string source, string to, IWorkApp app, string target, string ext)
    {
        var (plan, error) = IWorkFormats.PlanFor(source, to);
        Assert.Null(error);
        Assert.Equal(new IWorkFormats.Plan(app, target, ext), plan);
    }

    [Theory]
    [InlineData("a.key", "docx")]     // Keynote 不能出 Word
    [InlineData("a.pptx", "pages")]   // PPT 不能交给 Pages
    [InlineData("a.txt", "pdf")]
    [InlineData("a.doc", "pages")]    // 旧格式不认
    public void RejectsUnsupportedConversions(string source, string to)
    {
        var (plan, error) = IWorkFormats.PlanFor(source, to);
        Assert.Null(plan);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public async Task ReadsKeynoteThroughExportWithoutTouchingTheOriginal()
    {
        File.WriteAllBytes(P("方案.key"), new byte[] { 9, 9, 9 });
        var fake = new FakeConverter();
        var r = await new ReadDocumentTool(fake).ExecuteAsync(Args(new { path = P("方案.key") }), Ctx(), default);

        Assert.True(r.Ok, r.Output);
        Assert.Contains("Keynote", r.Output);
        Assert.Single(fake.Calls);
        Assert.Equal("pptx", fake.Calls[0].Target);
        Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(P("方案.key")));     // 原文件没动
        Assert.False(File.Exists(fake.Calls[0].Output));                           // 临时导出的删掉了
        Assert.Empty(_changes);                                                    // 只读，不记改动
    }

    [Fact]
    public async Task ReadingIWorkWithoutTheAppExplainsWhatToDo()
    {
        File.WriteAllBytes(P("a.numbers"), new byte[] { 1 });
        var r = await new ReadDocumentTool().ExecuteAsync(Args(new { path = P("a.numbers") }), Ctx(), default);
        Assert.False(r.Ok);
        Assert.Contains("Numbers", r.Output);

        var fake = new FakeConverter();
        fake.Installed.Remove(IWorkApp.Numbers);
        r = await new ReadDocumentTool(fake).ExecuteAsync(Args(new { path = P("a.numbers") }), Ctx(), default);
        Assert.False(r.Ok);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task ConvertsPptxToKeynoteNextToTheOriginalAndRecordsTheChange()
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "office", "report.pptx"), P("report.pptx"));
        var fake = new FakeConverter();
        var r = await new ConvertDocumentTool(fake).ExecuteAsync(Args(new { path = P("report.pptx"), to = "keynote" }), Ctx(), default);

        Assert.True(r.Ok, r.Output);
        Assert.True(File.Exists(P("report.key")));
        Assert.Equal(("native", IWorkApp.Keynote), (fake.Calls[0].Target, fake.Calls[0].App));
        Assert.NotEqual(P("report.key"), fake.Calls[0].Output);       // App 先存到临时目录，再按写文件那一套放过去
        var change = Assert.Single(_changes);
        Assert.Equal(P("report.key"), change.Path);
        Assert.Equal(FileChange.Created, change.Kind);
    }

    [Fact]
    public async Task OverwritingKeepsABackup()
    {
        File.WriteAllBytes(P("a.key"), new byte[] { 7 });
        File.WriteAllBytes(P("a.pdf"), new byte[] { 5, 5 });
        var r = await new ConvertDocumentTool(new FakeConverter()).ExecuteAsync(Args(new { path = P("a.key"), to = "pdf" }), Ctx(), default);
        Assert.True(r.Ok, r.Output);
        var change = Assert.Single(_changes);
        Assert.Equal(FileChange.Modified, change.Kind);
        Assert.NotNull(change.BackupPath);
    }

    [Fact]
    public async Task ConvertUsesTheSameWritePermissionAsWriteFile()
    {
        var tool = new ConvertDocumentTool(new FakeConverter());
        var inside = Args(new { path = P("a.key"), to = "pptx" });
        Assert.Equal(new WriteFileTool().Assess(Args(new { path = P("a.pptx"), content = "" }), Ctx()).Level, tool.Assess(inside, Ctx()).Level);
        Assert.NotEqual(RiskLevel.Auto, tool.Assess(inside, Ctx(PermissionMode.ReadOnly)).Level);

        var outside = Args(new { path = P("a.key"), to = "pptx", save_as = Path.Combine(_root, "elsewhere", "a.pptx") });
        Assert.Equal(new WriteFileTool().Assess(Args(new { path = Path.Combine(_root, "elsewhere", "a.pptx"), content = "" }), Ctx()).Level,
            tool.Assess(outside, Ctx()).Level);
    }

    [Fact]
    public async Task AppErrorsAreReportedAndNothingIsWritten()
    {
        File.WriteAllBytes(P("a.pages"), new byte[] { 1 });
        var fake = new FakeConverter { Fail = "没有控制 Pages 的权限" };
        var r = await new ConvertDocumentTool(fake).ExecuteAsync(Args(new { path = P("a.pages"), to = "docx" }), Ctx(), default);
        Assert.False(r.Ok);
        Assert.Contains("权限", r.Output);
        Assert.False(File.Exists(P("a.docx")));
        Assert.Empty(_changes);
    }

    [Fact]
    public async Task RejectsWrongSaveAsExtensionAndSameFile()
    {
        File.WriteAllBytes(P("a.key"), new byte[] { 1 });
        var tool = new ConvertDocumentTool(new FakeConverter());
        Assert.False((await tool.ExecuteAsync(Args(new { path = P("a.key"), to = "pptx", save_as = P("b.docx") }), Ctx(), default)).Ok);
        Assert.False((await tool.ExecuteAsync(Args(new { path = P("a.pptx"), to = "pptx" }), Ctx(), default)).Ok);
    }

    [Fact]
    public async Task ExtensionAddsConvertToolOnlyWhenIWorkIsAvailable()
    {
        RunScope Scope() => new()
        {
            Conversation = new Conversation { Id = "c_iwork", Mode = ConversationMode.Agent },
            Query = "把这个 PPT 转成 Keynote",
            RunId = "run_1",
            Scene = "agent",
            Confirm = new AllowAll(),
        };
        var without = await new OfficeDocumentsRunExtension().PrepareAsync(Scope(), default);
        Assert.DoesNotContain(without!.Tools!, t => t.Name == "convert_document");
        Assert.DoesNotContain("Keynote", without.SystemPrompt);

        var with = await new OfficeDocumentsRunExtension(new FakeConverter()).PrepareAsync(Scope(), default);
        Assert.Contains(with!.Tools!, t => t.Name == "convert_document");
        Assert.Contains("Keynote", with.SystemPrompt);
    }

    [Fact]
    public async Task PreviewShowsTheEmbeddedCoverImage()
    {
        var path = P("封面.key");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("preview.jpg");
            await using var s = e.Open();
            s.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2 });
        }
        var provider = new IWorkPreviewProvider();
        Assert.True(provider.CanHandle(path));
        var doc = await provider.LoadAsync(path, default);
        Assert.Equal(PreviewKind.Image, doc.Kind);
        Assert.StartsWith("data:image/jpeg;base64,", doc.DataUrl);
        Assert.Contains("Keynote", doc.Notice);

        using (ZipFile.Open(P("空.numbers"), ZipArchiveMode.Create)) { }
        Assert.NotEqual(PreviewKind.Image, (await provider.LoadAsync(P("空.numbers"), default)).Kind);
    }
}
