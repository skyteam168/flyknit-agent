using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Chat;
using Flyknit.Core.Documents;
using Flyknit.Core.Storage;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// create_document：不装 Office / Python 也能写出能打开的 Word / Excel / PPT；
/// 权限、备份、改动记录和 write_file 一样；只读专家、计划模式、沙箱任务里没有它。
/// </summary>
public sealed class OfficeDocumentTests : IDisposable
{
    // 1×1 的 PNG
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string _root = Directory.CreateTempSubdirectory("flyknit-office").FullName;
    private readonly string _work;
    private readonly FileBackup _backup;
    private readonly List<FileChange> _changes = new();

    public OfficeDocumentTests()
    {
        _work = Path.Combine(_root, "work");
        Directory.CreateDirectory(_work);
        _backup = new FileBackup(Path.Combine(_root, "backups"));
        File.WriteAllBytes(Path.Combine(_work, "logo.png"), Png);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    private ToolContext Ctx(PermissionMode mode = PermissionMode.Workspace) => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Workspace = _work,
        Permission = mode,
        Backup = _backup,
        RecordChange = _changes.Add,
        Security = new SecuritySettings(new Dictionary<string, SecurityItem>
        {
            [SecuritySettings.Sandbox] = new() { Value = false, Locked = true },
        }),
    };

    private static JsonElement Args(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement.Clone();

    private string P(string name) => Path.Combine(_work, name);

    /// <summary>打开 zip，每个 XML 部件都要能解析（Office 遇到坏 XML 会报「文件已损坏」）。</summary>
    private static Dictionary<string, XDocument> Parts(byte[] bytes, out ZipArchive zip)
    {
        zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var parts = new Dictionary<string, XDocument>(StringComparer.Ordinal);
        foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".xml", StringComparison.Ordinal) || e.FullName.EndsWith(".rels", StringComparison.Ordinal)))
        {
            using var s = e.Open();
            parts[e.FullName] = XDocument.Load(s);
        }
        return parts;
    }

    /// <summary>每条关系指向的部件都要真的在包里（漏了 PowerPoint 会要求「修复」）。</summary>
    private static void AssertRelationshipsResolve(Dictionary<string, XDocument> parts, ZipArchive zip)
    {
        var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, xml) in parts.Where(p => p.Key.EndsWith(".rels", StringComparison.Ordinal)))
        {
            var baseDir = name == "_rels/.rels" ? "" : name[..name.IndexOf("_rels/", StringComparison.Ordinal)];
            foreach (var rel in xml.Root!.Elements())
            {
                if (rel.Attribute("TargetMode")?.Value == "External")
                {
                    continue;
                }
                Assert.Contains(ZipPath(baseDir, rel.Attribute("Target")!.Value), names);
            }
        }
        // 每个部件都在 [Content_Types].xml 里有类型
        var types = parts["[Content_Types].xml"].Root!;
        var defaults = types.Elements().Where(e => e.Name.LocalName == "Default").Select(e => e.Attribute("Extension")!.Value).ToHashSet();
        var overrides = types.Elements().Where(e => e.Name.LocalName == "Override").Select(e => e.Attribute("PartName")!.Value.TrimStart('/')).ToHashSet();
        foreach (var n in names)
        {
            Assert.True(overrides.Contains(n) || defaults.Contains(Path.GetExtension(n).TrimStart('.')), $"{n} 没有内容类型");
        }
    }

    /// <summary>包内相对路径按 zip 规则解析（只认 /、..），不经过文件系统——Windows 上 GetFullPath 会带上盘符。</summary>
    private static string ZipPath(string baseDir, string target)
    {
        var parts = new List<string>();
        foreach (var seg in (target.StartsWith('/') ? target : baseDir + target).Split('/'))
        {
            if (seg == "..")
            {
                parts.RemoveAt(parts.Count - 1);
            }
            else if (seg is not ("" or "."))
            {
                parts.Add(seg);
            }
        }
        return string.Join('/', parts);
    }

    private static void Dump(string name, byte[] bytes)
    {
        // 设了这个环境变量时把样例存下来，给 python-docx / openpyxl / python-pptx 和 LibreOffice 再验一遍
        var dir = Environment.GetEnvironmentVariable("FLYKNIT_OFFICE_DUMP");
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
        }
    }

    // ---------- Markdown → 块 ----------

    [Fact]
    public void MarkdownBecomesWordBlocks()
    {
        var doc = MarkdownBlocks.Parse("""
            # 周报
            本周**产量** 95%，见 [看板](https://example.com)。
            snake_case 和 2*3 原样保留。

            - 一级
              - 二级
            1. 第一
            2. 第二

            | 车间 | 产量 |
            |---|---:|
            | A | 100 |
            | B \| C | 200 |

            > 引用一句

            ```
            code line
            ```

            ![流程图](logo.png)

            ---
            """);

        var types = doc.Blocks.Select(b => b.Type).ToList();
        Assert.Equal(new[] { "heading", "paragraph", "list", "list", "list", "list", "table", "quote", "code", "image", "hr" }, types);
        Assert.Equal(1, doc.Blocks[0].Level);
        var para = doc.Blocks[1].Runs;
        Assert.Contains(para, r => r.Text == "产量" && r.Bold);
        Assert.Contains(para, r => r.Text == "看板" && r.Link == "https://example.com");
        Assert.Contains("snake_case 和 2*3 原样保留", string.Concat(para.Select(r => r.Text)));
        Assert.DoesNotContain(para, r => r.Italic);
        Assert.Equal(1, doc.Blocks[3].Level);                        // 「  - 二级」缩进一级
        Assert.True(doc.Blocks[4].Ordered);
        Assert.Equal(doc.Blocks[2].ListId, doc.Blocks[5].ListId);    // 紧挨着的算一个列表
        Assert.Equal(3, doc.Blocks[6].Rows!.Count);
        Assert.Equal("B | C", doc.Blocks[6].Rows![2][0].Single().Text);
        Assert.Equal("logo.png", doc.Blocks[9].Text);
        Assert.Equal("流程图", doc.Blocks[9].Runs.Single().Text);
    }

    // ---------- Word ----------

    [Fact]
    public void WordEmbedsImagesAndLeavesANoteForMissingOnes()
    {
        var doc = MarkdownBlocks.Parse("# 报告\n\n![示意](a.png)\n\n![没有](b.png)\n\n| a | b |\n|---|---|\n| 1 | 2 |\n");
        var bytes = DocxWriter.ToBytes(doc, src => src == "a.png" ? OfficeImage.From(Png) : null);
        Dump("sample.docx", bytes);

        var parts = Parts(bytes, out var zip);
        AssertRelationshipsResolve(parts, zip);
        Assert.NotNull(zip.GetEntry("word/media/image1.png"));
        var body = parts["word/document.xml"].ToString();
        Assert.Contains("r:embed=\"rIdImg1\"", body);
        Assert.Contains("[图片：b.png]", body);
        Assert.Contains("<w:tbl>", body);
    }

    [Fact]
    public void ImagesAreRecognisedByContentNotExtension()
    {
        Assert.Equal("png", OfficeImage.From(Png)!.Extension);
        Assert.Null(OfficeImage.From("<svg xmlns='http://www.w3.org/2000/svg'></svg>"u8.ToArray()));
        Assert.Null(OfficeImage.From(new byte[100]));
        var (cx, cy) = OfficeImage.From(Png)!.Fit(5_000_000, 5_000_000);
        Assert.Equal((9525L, 9525L), (cx, cy));                      // 小图不放大
    }

    // ---------- Excel ----------

    [Fact]
    public void ExcelWritesTypedCellsFormulasAndAFrozenFilteredHeader()
    {
        var sheets = new List<XlsxSheet>
        {
            new()
            {
                Name = "销售/明细",
                Formats = new() { "text", "money", "percent", "date" },
                Rows = new()
                {
                    new() { "客户", "金额", "占比", "日期" },
                    new() { "越南工厂", 12345.5, "12.5%", "2026-12-01" },
                    new() { "<A&B>", "1,000", 0.3, "2026/12/02" },
                    new() { "合计", "=SUM(B2:B3)", null, "" },
                },
            },
            new() { Name = "销售/明细", Header = false, Rows = new() { new() { "第二张表同名" } } },
        };
        var bytes = XlsxWriter.ToBytes(sheets, "测试", "#c00000");
        Dump("sample.xlsx", bytes);

        var parts = Parts(bytes, out var zip);
        AssertRelationshipsResolve(parts, zip);
        XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var names = parts["xl/workbook.xml"].Descendants(x + "sheet").Select(s => s.Attribute("name")!.Value).ToList();
        Assert.Equal(new[] { "销售明细", "销售明细(2)" }, names);    // 「/」去掉，重名加编号

        var sheet = parts["xl/worksheets/sheet1.xml"];
        string? Value(string r) => sheet.Descendants(x + "c").Single(c => c.Attribute("r")!.Value == r).Element(x + "v")?.Value;
        Assert.Equal("12345.5", Value("B2"));
        Assert.Equal("1000", Value("B3"));                           // 金额列里的「1,000」变成数字
        Assert.Equal("0.125", Value("C2"));                          // 「12.5%」→ 0.125
        Assert.Equal("46357", Value("D2"));                          // 日期 → Excel 序列号
        Assert.Equal("SUM(B2:B3)", sheet.Descendants(x + "f").Single().Value);
        Assert.Contains("&lt;A&amp;B&gt;", parts["xl/worksheets/sheet1.xml"].ToString());
        Assert.Equal("A1:D4", sheet.Descendants(x + "autoFilter").Single().Attribute("ref")!.Value);
        Assert.Equal("frozen", sheet.Descendants(x + "pane").Single().Attribute("state")!.Value);
        Assert.Contains("FFC00000", parts["xl/styles.xml"].ToString());
        Assert.Empty(parts["xl/worksheets/sheet2.xml"].Descendants(x + "autoFilter"));
    }

    [Fact]
    public void AccentColourCannotInjectIntoTheXml()
    {
        var bytes = XlsxWriter.ToBytes(new List<XlsxSheet> { new() { Rows = new() { new() { "a" } } } }, "", "\"/><x a=\"");
        var parts = Parts(bytes, out _);
        Assert.Contains("FF1F4E79", parts["xl/styles.xml"].ToString());
    }

    // ---------- PPT ----------

    [Fact]
    public void PowerPointHasEverySlideWithTablesAndImages()
    {
        var slides = new List<PptSlide>
        {
            new() { Kind = "title", Title = "2026 年度总结", Subtitle = "生产部" },
            new() { Kind = "section", Title = "一、产量" },
            new() { Kind = "content", Title = "要点", Bullets = new() { new("产量 **+12%**"), new("A 线", 1), new("B 线", 1) }, Image = "logo.png" },
            new() { Kind = "table", Title = "明细", Rows = new() { new() { "车间", "产量" }, new() { "A", "100" }, new() { "B", "200" } } },
            new() { Kind = "image", Title = "现场", Image = "logo.png", Subtitle = "图 1" },
            new() { Kind = "image", Title = "找不到的图", Image = "none.png" },
        };
        var bytes = PptxWriter.ToBytes(slides, "年度总结", "2E7D32", src => src == "logo.png" ? OfficeImage.From(Png) : null);
        Dump("sample.pptx", bytes);

        var parts = Parts(bytes, out var zip);
        AssertRelationshipsResolve(parts, zip);
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        Assert.Equal(6, parts["ppt/presentation.xml"].Descendants(p + "sldId").Count());
        Assert.Contains("<a:tbl>", parts["ppt/slides/slide4.xml"].ToString().Replace(" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"", ""));
        Assert.Contains("r:embed=\"rIdImg1\"", parts["ppt/slides/slide3.xml"].ToString());
        Assert.Contains("rIdImg2", parts["ppt/slides/_rels/slide5.xml.rels"].ToString());
        Assert.Contains("[图片：none.png]", parts["ppt/slides/slide6.xml"].ToString());
        Assert.Equal(2, zip.Entries.Count(e => e.FullName.StartsWith("ppt/media/", StringComparison.Ordinal)));
        // 每页里的形状 id 不重复
        foreach (var slide in parts.Where(kv => kv.Key.StartsWith("ppt/slides/slide", StringComparison.Ordinal)))
        {
            var ids = slide.Value.Descendants(p + "cNvPr").Select(e => e.Attribute("id")!.Value).ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
        }
    }

    // ---------- 工具 ----------

    [Fact]
    public async Task ToolWritesTheFileRecordsTheChangeAndBacksUpWhenOverwriting()
    {
        var tool = new CreateDocumentTool();
        var args = Args(new { path = "表.xlsx", sheets = new[] { new { name = "数据", rows = new object[] { new object[] { "名称", "数量" }, new object[] { "布料", 3 } } } } });

        var first = await tool.ExecuteAsync(args, Ctx(), default);
        Assert.True(first.Ok, first.Output);
        Assert.Equal(new[] { P("表.xlsx") }, first.Outputs);
        Assert.Equal(FileChange.Created, _changes.Single().Kind);
        Assert.Equal("create_document", _changes.Single().Source);

        var second = await tool.ExecuteAsync(args, Ctx(), default);
        Assert.True(second.Ok, second.Output);
        var change = _changes.Last();
        Assert.Equal(FileChange.Modified, change.Kind);
        Assert.True(File.Exists(change.BackupPath));
        Assert.Contains("原文件已备份", second.Output);
    }

    [Fact]
    public async Task ToolBuildsWordAndPowerPointFromArguments()
    {
        var tool = new CreateDocumentTool();
        var word = await tool.ExecuteAsync(Args(new { path = "out/报告.docx", markdown = "# 标题\n\n正文\n\n![logo](logo.png)\n\n![远程](https://example.com/a.png)" }), Ctx(), default);
        Assert.True(word.Ok, word.Output);
        Assert.Contains("https://example.com/a.png", word.Output);    // 网址图片不下载，告诉模型哪张没放进去
        using (var zip = ZipFile.OpenRead(P("out/报告.docx")))
        {
            Assert.NotNull(zip.GetEntry("word/media/image1.png"));
        }

        var ppt = await tool.ExecuteAsync(Args(new
        {
            path = "汇报.pptx",
            slides = new object[]
            {
                new { kind = "title", title = "汇报" },
                new { kind = "content", title = "要点", bullets = new object[] { "第一条", "  - 缩进一条", new { text = "对象写法", level = 2 } } },
            },
        }), Ctx(), default);
        Assert.True(ppt.Ok, ppt.Output);
        using var pz = ZipFile.OpenRead(P("汇报.pptx"));
        var slide = XDocument.Load(pz.GetEntry("ppt/slides/slide2.xml")!.Open()).ToString();
        Assert.Contains("lvl=\"1\"", slide);
        Assert.Contains("lvl=\"2\"", slide);
        Assert.DoesNotContain("- 缩进", slide);
    }

    [Theory]
    [InlineData("""{"path":"a.doc","markdown":"x"}""", ".docx")]
    [InlineData("""{"path":"a.docx"}""", "markdown")]
    [InlineData("""{"path":"a.xlsx","sheets":[]}""", "sheets")]
    [InlineData("""{"path":"a.pptx","slides":[{"kind":"chart"}]}""", "kind")]
    [InlineData("""{"path":"a.pptx","slides":[{"kind":"table"}]}""", "rows")]
    [InlineData("""{"path":"a.pptx","slides":[{"kind":"content","bullets":["1","2","3","4","5","6","7","8","9","10","11","12","13","14","15"]}]}""", "拆成两页")]
    public async Task ToolExplainsWhatIsMissing(string json, string hint)
    {
        var r = await new CreateDocumentTool().ExecuteAsync(JsonDocument.Parse(json).RootElement, Ctx(), default);
        Assert.False(r.Ok);
        Assert.Contains(hint, r.Output);
        Assert.Empty(_changes);
    }

    [Fact]
    public void ToolNeedsWritePermissionAndIsGoneWhereWritingIsNotAllowed()
    {
        var tool = new CreateDocumentTool();
        var args = Args(new { path = "x.docx", markdown = "a" });
        Assert.NotEqual(RiskLevel.Auto, tool.Assess(args, Ctx(PermissionMode.ReadOnly)).Level);
        Assert.Equal(new WriteFileTool().Assess(Args(new { path = "x.docx", content = "" }), Ctx()).Level, tool.Assess(args, Ctx()).Level);
        Assert.Contains("create_document", Flyknit.Core.Experts.ExpertRuntime.WriteTools);   // 只读专家没有
        Assert.False(Flyknit.Core.Agent.PlanMode.Allows(tool));                               // 计划模式没有
        Assert.Contains("create_document", Flyknit.Core.Sandbox.SandboxToolSet.Replaces);     // 沙箱任务里不写员工电脑
        Assert.True(ToolKinds.Matches(ToolKinds.Write, tool));                                // 专家禁用「写文件」类时一起禁
        Assert.Contains("create_document", Flyknit.Core.Agent.LoopGuard.TargetTools);
    }

    // ---------- 功能模块 ----------

    [Fact]
    public async Task TheToolComesFromAFeatureModuleNotTheBase()
    {
        // 底座不认识它：默认工具表、底座提示词里都没有
        Assert.Null(ToolRegistry.CreateDefault().Get("create_document"));
        Assert.DoesNotContain("create_document", PromptBuilder.DocumentGuide);

        var feature = new OfficeDocumentsRunExtension();
        var agent = await feature.PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None);
        Assert.NotNull(agent);
        Assert.Equal(new[] { "create_document", "read_document", "edit_document" }, agent!.Tools.Select(t => t.Name));
        Assert.Null(ToolRegistry.CreateDefault().Get("edit_document"));
        Assert.Contains("edit_document", agent.SystemPrompt);
        Assert.Contains("create_document", agent.SystemPrompt);
        Assert.Null(agent.AllowTool);       // 只加工具，不放宽、不收紧别的
        Assert.Null(agent.CapPermission);

        // 对话模式没有工具（不变量 4）
        Assert.Null(await feature.PrepareAsync(Scope(ConversationMode.Chat), CancellationToken.None));
        using var chat = await new RunExtensionPipeline<RunScope>(new[] { feature }).PrepareAsync(Scope(ConversationMode.Chat), CancellationToken.None, chat: true);
        Assert.Empty(chat.ActiveIds);
    }

    private static RunScope Scope(ConversationMode mode) => new()
    {
        Conversation = new Conversation { Id = "c1", Mode = mode },
        Query = "把这周的产量做成 Excel",
        History = new[] { ChatMessage.User("把这周的产量做成 Excel") },
        RunId = "r1",
        Scene = "agent",
        Confirm = new AllowAll(),
    };

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }
}
