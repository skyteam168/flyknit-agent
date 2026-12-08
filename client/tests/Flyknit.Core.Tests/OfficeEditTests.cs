using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Flyknit.Core.Documents;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// read_document / edit_document：在别的程序生成的真实文件上改（Fixtures/office 由 python-docx / openpyxl / python-pptx 生成，
/// Excel 里补了 calcChain），改完原来的格式、样式、表格、其他部件都还在；对不上就整份不写；权限和 write_file 一样。
/// </summary>
public sealed class OfficeEditTests : IDisposable
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    private readonly string _root = Directory.CreateTempSubdirectory("flyknit-office-edit").FullName;
    private readonly string _work;
    private readonly FileBackup _backup;
    private readonly List<FileChange> _changes = new();

    public OfficeEditTests()
    {
        _work = Path.Combine(_root, "work");
        Directory.CreateDirectory(_work);
        _backup = new FileBackup(Path.Combine(_root, "backups"));
        foreach (var f in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "office")))
        {
            File.Copy(f, Path.Combine(_work, Path.GetFileName(f)));
        }
    }

    public void Dispose()
    {
        // 设了 FLYKNIT_OFFICE_DUMP 就把改完的文件留下来，再用 python-docx / openpyxl / LibreOffice 打开核对
        if (Environment.GetEnvironmentVariable("FLYKNIT_OFFICE_DUMP") is { Length: > 0 } dump)
        {
            var dir = Directory.CreateDirectory(Path.Combine(dump, Guid.NewGuid().ToString("N")[..8])).FullName;
            foreach (var f in Directory.GetFiles(_work, "*", SearchOption.AllDirectories))
            {
                File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
            }
        }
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

    private async Task<ToolResult> Edit(string file, object[] ops, string? saveAs = null) =>
        await new EditDocumentTool().ExecuteAsync(Args(saveAs is null ? new { path = file, operations = ops } : new { path = file, operations = ops, save_as = saveAs } as object), Ctx(), default);

    private static async Task<string> Read(string path, object? extra = null)
    {
        var args = new Dictionary<string, object?> { ["path"] = path };
        if (extra is not null)
        {
            foreach (var p in extra.GetType().GetProperties())
            {
                args[p.Name] = p.GetValue(extra);
            }
        }
        var r = await new ReadDocumentTool().ExecuteAsync(Args(args), new ToolContext { Policy = CommandPolicy.Default(), ConversationId = "c1" }, default);
        Assert.True(r.Ok, r.Output);
        return r.Output;
    }

    /// <summary>打开结果：每个 XML 部件能解析，原来的部件（除了说好要删的）都还在。</summary>
    private static Dictionary<string, XDocument> Open(string path, string original, params string[] removed)
    {
        using var zip = ZipFile.OpenRead(path);
        using var before = ZipFile.OpenRead(original);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();
        foreach (var e in before.Entries.Where(e => !removed.Contains(e.FullName)))
        {
            Assert.Contains(e.FullName, names);
        }
        var parts = new Dictionary<string, XDocument>();
        foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".xml") || e.FullName.EndsWith(".rels")))
        {
            using var s = e.Open();
            parts[e.FullName] = XDocument.Load(s, LoadOptions.PreserveWhitespace);
        }
        return parts;
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "office", name);

    // ---------- 读 ----------

    [Fact]
    public async Task ReadsWordWithBlockIdsHeaderAndTables()
    {
        var text = await Read(P("quote.docx"));
        Assert.Contains("[页眉] 飞织鞋业 报价单 {{日期}}", text);
        Assert.Contains("客户：{{客户}}", text);      // 拆成几块的占位符读出来是连在一起的
        Assert.Contains("T1 表格 2 行", text);
        Assert.Contains("第2行: 飞织鞋面 A1 | 1000 | 12.5", text);
        Assert.Matches(@"P\d+ \[Heading1\] 报价单", text);
        Assert.Contains("•第一条要点", text);
    }

    [Fact]
    public async Task ReadsExcelWithAddressesFormulasDatesAndMerges()
    {
        var text = await Read(P("sales.xlsx"));
        Assert.Contains("「销售」(A1:E4)", text);
        Assert.Contains("「汇总」", text);
        Assert.Contains("合并单元格：A1:E1", text);
        Assert.Contains("3: A3=2026-11-01 | B3=越南 A 厂 | C3=100 | D3=12.50 | E3=[=C3*D3]", text);

        var summary = await Read(P("sales.xlsx"), new { sheet = "汇总" });
        Assert.Contains("B1=[=SUM(销售!E3:E4)]", summary);
        var ranged = await Read(P("sales.xlsx"), new { range = "B3:C4" });
        Assert.Contains("4: B4=广州 B 司 | C4=80", ranged);
        Assert.DoesNotContain("A4=", ranged);
    }

    [Fact]
    public async Task ReadsSlides()
    {
        var text = await Read(P("report.pptx"));
        Assert.Contains("PPT：2 页", text);
        Assert.Contains("2026 年 11 月 经营汇报", text);
        Assert.Contains("汇报人：{{汇报人}}", text);
        Assert.Contains("10 月 | 12000", text);
    }

    [Fact]
    public async Task ReadRejectsOldAndEncryptedFormatsWithAReason()
    {
        File.WriteAllBytes(P("old.docx"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0, 0, 0, 0 });
        var r = await new ReadDocumentTool().ExecuteAsync(Args(new { path = P("old.docx") }), Ctx(), default);
        Assert.False(r.Ok);
        Assert.Contains("密码", r.Output);
        r = await new ReadDocumentTool().ExecuteAsync(Args(new { path = P("a.doc") }), Ctx(), default);
        Assert.False(r.Ok);
    }

    // ---------- Word ----------

    [Fact]
    public async Task FillsSplitPlaceholdersKeepingRunFormattingAndHeader()
    {
        var r = await Edit(P("quote.docx"), new object[] { new { op = "fill", values = new Dictionary<string, string> { ["客户"] = "越南 A 厂", ["日期"] = "2026-12-08", ["没有的"] = "x" } } });
        Assert.True(r.Ok, r.Output);
        Assert.Contains("填了 2 处占位符", r.Output);
        Assert.Contains("{{没有的}}", r.Output);  // 没对上的提醒一句，不算失败

        var parts = Open(P("quote.docx"), Fixture("quote.docx"));
        var doc = parts["word/document.xml"];
        var p = doc.Descendants(W + "p").Single(x => string.Concat(x.Descendants(W + "t").Select(t => t.Value)).StartsWith("客户："));
        Assert.Equal("客户：越南 A 厂", string.Concat(p.Descendants(W + "t").Select(t => t.Value)));
        // 换进去的字在原来「{{」那一块里，还是红色
        var run = p.Descendants(W + "r").Single(x => x.Element(W + "t")?.Value == "越南 A 厂");
        Assert.Equal("C00000", run.Element(W + "rPr")!.Element(W + "color")!.Attribute(W + "val")!.Value);
        Assert.DoesNotContain(parts.Where(x => x.Key.StartsWith("word/header")).SelectMany(x => x.Value.Descendants(W + "t")), t => t.Value.Contains("{{"));
        Assert.Contains(parts.Where(x => x.Key.StartsWith("word/header")).SelectMany(x => x.Value.Descendants(W + "t")), t => t.Value.Contains("2026-12-08"));
        Assert.Single(_changes);
        Assert.Equal(FileChange.Modified, _changes[0].Kind);
        Assert.NotNull(_changes[0].BackupPath);   // 原文件备份了，能还原
    }

    [Fact]
    public async Task AddsTableRowsLikeTheTemplateRowAndEditsParagraphs()
    {
        var read = await Read(P("quote.docx"));
        var bullet = System.Text.RegularExpressions.Regex.Match(read, @"(P\d+) (?:\[[^\]]+\] )?•第一条要点").Groups[1].Value;
        var r = await Edit(P("quote.docx"), new object[]
        {
            new { op = "table_add_rows", table = "T1", rows = new[] { new[] { "飞织鞋面 B2", "500", "13" }, new[] { "鞋垫", "2000", "1.2" } } },
            new { op = "table_set_cell", table = "t1", row = 2, col = 2, text = "1200" },
            new { op = "insert_paragraphs", after = bullet, text = "第二条要点\n第三条要点" },
            new { op = "set_paragraph", containing = "交货期", text = "交货期：45 天" },
            new { op = "delete_paragraphs", containing = "备注" },
            new { op = "insert_paragraphs", after = "end", text = "有效期 15 天" },
        });
        Assert.True(r.Ok, r.Output);

        var doc = Open(P("quote.docx"), Fixture("quote.docx"))["word/document.xml"];
        var rows = doc.Descendants(W + "tbl").Single().Elements(W + "tr").ToList();
        Assert.Equal(4, rows.Count);
        Assert.Equal("飞织鞋面 B2", rows[2].Elements(W + "tc").First().Descendants(W + "t").Single().Value);
        // 新行照最后一行的字号（9 磅 = 18 半磅）
        Assert.Equal("18", rows[3].Descendants(W + "sz").First().Attribute(W + "val")!.Value);
        Assert.Equal("1200", rows[1].Elements(W + "tc").ElementAt(1).Descendants(W + "t").Single().Value);

        var texts = doc.Root!.Element(W + "body")!.Elements(W + "p").Select(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value))).ToList();
        var i = texts.IndexOf("第一条要点");
        Assert.Equal(new[] { "第一条要点", "第二条要点", "第三条要点" }, texts.Skip(i).Take(3));
        // 新的要点沿用列表格式
        var second = doc.Root!.Element(W + "body")!.Elements(W + "p").ElementAt(i + 1);
        Assert.NotNull(second.Element(W + "pPr")?.Element(W + "pStyle"));
        Assert.Contains("交货期：45 天", texts);
        Assert.DoesNotContain(texts, t => t.Contains("备注"));
        Assert.Equal("有效期 15 天", texts.Last(t => t.Length > 0));
        // 页面设置还在正文最后
        Assert.Equal("sectPr", doc.Root!.Element(W + "body")!.Elements().Last().Name.LocalName);
    }

    [Fact]
    public async Task AFailingStepLeavesTheFileUntouched()
    {
        var before = File.ReadAllBytes(P("quote.docx"));
        var r = await Edit(P("quote.docx"), new object[]
        {
            new { op = "replace", find = "交货期", replace = "交期" },
            new { op = "replace", find = "根本没有这句话", replace = "x" },
        });
        Assert.False(r.Ok);
        Assert.Contains("第 2 步", r.Output);
        Assert.Contains("文件没有改动", r.Output);
        Assert.Equal(before, File.ReadAllBytes(P("quote.docx")));
        Assert.Empty(_changes);

        r = await Edit(P("quote.docx"), new object[] { new { op = "table_add_rows", table = "T9", rows = new[] { new[] { "a" } } } });
        Assert.False(r.Ok);
        Assert.Contains("没有 T9", r.Output);
        r = await Edit(P("quote.docx"), new object[] { new { op = "set_cells", cells = new { A1 = 1 } } });
        Assert.False(r.Ok);
        Assert.Contains("Word 不认识", r.Output);
        Assert.Equal(before, File.ReadAllBytes(P("quote.docx")));
    }

    [Fact]
    public async Task SaveAsKeepsTheOriginal()
    {
        var before = File.ReadAllBytes(P("quote.docx"));
        var r = await Edit(P("quote.docx"), new object[] { new { op = "replace", find = "30 天", replace = "60 天" } }, saveAs: P("out/quote-越南A厂.docx"));
        Assert.True(r.Ok, r.Output);
        Assert.Equal(before, File.ReadAllBytes(P("quote.docx")));
        Assert.Contains("交货期：60 天", await Read(P("out/quote-越南A厂.docx")));
        Assert.Equal(FileChange.Created, Assert.Single(_changes).Kind);
        // 工具输出的是规范化后的完整路径（Windows 上是反斜杠）
        Assert.Contains(Path.GetFullPath(P("out/quote-越南A厂.docx")), r.Outputs!);

        r = await Edit(P("quote.docx"), new object[] { new { op = "replace", find = "30", replace = "60" } }, saveAs: P("x.xlsx"));
        Assert.False(r.Ok);
    }

    [Fact]
    public async Task ReplacementWithNewlinesBecomesLineBreaks()
    {
        var r = await Edit(P("quote.docx"), new object[] { new { op = "replace", find = "备注：价格含税", replace = "备注：\n1. 价格含税\n2. 不含运费" } });
        Assert.True(r.Ok, r.Output);
        var doc = Open(P("quote.docx"), Fixture("quote.docx"))["word/document.xml"];
        var p = doc.Descendants(W + "p").Single(x => x.Descendants(W + "t").Any(t => t.Value == "2. 不含运费"));
        Assert.Equal(2, p.Descendants(W + "br").Count());
    }

    // ---------- Excel ----------

    [Fact]
    public async Task SetsCellsKeepingStylesTypesAndRecalculates()
    {
        var r = await Edit(P("sales.xlsx"), new object[]
        {
            new { op = "set_cells", cells = new Dictionary<string, object?> { ["C3"] = 200, ["D4"] = "13.5", ["A4"] = "2026-11-05", ["B4"] = " 广州 C 司", ["F3"] = "=E3*1.1", ["C4"] = null } },
            new { op = "set_cells", sheet = "汇总", cells = new Dictionary<string, object?> { ["B2"] = "已确认" } },
        });
        Assert.True(r.Ok, r.Output);
        Assert.Contains("打开时重新计算", r.Output);

        var parts = Open(P("sales.xlsx"), Fixture("sales.xlsx"), "xl/calcChain.xml");
        Assert.DoesNotContain("xl/calcChain.xml", parts.Keys);   // 计算顺序缓存删掉了，关系和内容类型里也去掉
        Assert.DoesNotContain(parts["xl/_rels/workbook.xml.rels"].Root!.Elements(), e => ((string?)e.Attribute("Target") ?? "").Contains("calcChain"));
        Assert.DoesNotContain(parts["[Content_Types].xml"].Root!.Elements(), e => ((string?)e.Attribute("PartName") ?? "").Contains("calcChain"));
        Assert.Equal("1", parts["xl/workbook.xml"].Root!.Element(S + "calcPr")!.Attribute("fullCalcOnLoad")!.Value);

        var sheet = parts["xl/worksheets/sheet1.xml"];
        XElement Cell(string r) => sheet.Descendants(S + "c").Single(c => (string?)c.Attribute("r") == r);
        Assert.Equal("200", Cell("C3").Element(S + "v")!.Value);
        Assert.Null(Cell("C3").Attribute("t"));
        Assert.Equal("13.5", Cell("D4").Element(S + "v")!.Value);   // 原来是数字的格子写文字形式的数字，还按数字存
        Assert.Equal("46331", Cell("A4").Element(S + "v")!.Value);  // 日期格子：存日期序号
        Assert.NotNull(Cell("A4").Attribute("s"));
        Assert.Equal("inlineStr", (string?)Cell("B4").Attribute("t"));
        Assert.Equal(" 广州 C 司", Cell("B4").Element(S + "is")!.Element(S + "t")!.Value);
        Assert.Equal("E3*1.1", Cell("F3").Element(S + "f")!.Value);
        Assert.False(Cell("C4").HasElements);                     // 清空，样式留着
        // 新格子 F3 前面的格子顺序没乱
        Assert.Equal(new[] { "A3", "B3", "C3", "D3", "E3", "F3" }, Cell("F3").Parent!.Elements(S + "c").Select(c => (string)c.Attribute("r")!));
        Assert.Equal("A1:F4", (string?)sheet.Root!.Element(S + "dimension")!.Attribute("ref"));

        var read = await Read(P("sales.xlsx"));
        Assert.Contains("A4=2026-11-05", read);
        Assert.Contains("C3=200", read);
        Assert.Contains("B2=已确认", await Read(P("sales.xlsx"), new { sheet = "汇总" }));
    }

    [Fact]
    public async Task AppendRowsCopiesStylesAndGrowsTheTable()
    {
        var r = await Edit(P("sales.xlsx"), new object[]
        {
            new { op = "append_rows", rows = new object[] { new object[] { "2026-11-03", "宁波 D 司", 60, 12, "=C5*D5" }, new object[] { "2026-11-04", "胡志明 E 厂", 120, 11.5, "=C6*D6" } } },
        });
        Assert.True(r.Ok, r.Output);
        Assert.Contains("第 5~6 行", r.Output);
        var parts = Open(P("sales.xlsx"), Fixture("sales.xlsx"), "xl/calcChain.xml");
        var sheet = parts["xl/worksheets/sheet1.xml"];
        XElement Cell(string a) => sheet.Descendants(S + "c").Single(c => (string?)c.Attribute("r") == a);
        Assert.Equal((string?)Cell("D4").Attribute("s"), (string?)Cell("D5").Attribute("s"));
        Assert.Equal((string?)Cell("A4").Attribute("s"), (string?)Cell("A6").Attribute("s"));
        Assert.Equal("C6*D6", Cell("E6").Element(S + "f")!.Value);
        var table = parts.Single(p => p.Key.StartsWith("xl/tables/")).Value.Root!;
        Assert.Equal("A2:E6", (string?)table.Attribute("ref"));
        Assert.Contains("表格「明细表」的范围扩到了第 6 行", r.Output);
    }

    [Fact]
    public async Task RefusesToWriteInsideAMergedAreaOrUnknownSheet()
    {
        var r = await Edit(P("sales.xlsx"), new object[] { new { op = "set_cells", cells = new { C1 = "x" } } });
        Assert.False(r.Ok);
        Assert.Contains("合并单元格 A1:E1", r.Output);
        r = await Edit(P("sales.xlsx"), new object[] { new { op = "set_cells", sheet = "不存在", cells = new { A1 = "x" } } });
        Assert.False(r.Ok);
        Assert.Contains("销售", r.Output);
        r = await Edit(P("sales.xlsx"), new object[] { new { op = "set_cells", cells = new { ZZZZ1 = "x" } } });
        Assert.False(r.Ok);
        Assert.Empty(_changes);
    }

    [Fact]
    public async Task ReplaceWorksOnSharedStringsToo()
    {
        var r = await Edit(P("sales.xlsx"), new object[] { new { op = "replace", find = "待确认", replace = "已发货" } });
        Assert.True(r.Ok, r.Output);
        Assert.Contains("B2=已发货", await Read(P("sales.xlsx"), new { sheet = "汇总" }));
    }

    // ---------- PPT ----------

    [Fact]
    public async Task ReplacesTextAcrossRunsInSlidesAndTables()
    {
        var r = await Edit(P("report.pptx"), new object[]
        {
            new { op = "fill", values = new { 汇报人 = "生产部 阿英" } },
            new { op = "replace", find = "12000", replace = "13500" },
            new { op = "replace", find = "经营汇报", replace = "经营汇报\n（初稿）" },
        });
        Assert.True(r.Ok, r.Output);
        var parts = Open(P("report.pptx"), Fixture("report.pptx"));
        var text = await Read(P("report.pptx"));
        Assert.Contains("汇报人：生产部 阿英", text);
        Assert.Contains("10 月 | 13500", text);
        Assert.Contains(parts.Where(p => p.Key.StartsWith("ppt/slides/slide")).SelectMany(p => p.Value.Descendants(A + "br")), _ => true);
        r = await Edit(P("report.pptx"), new object[] { new { op = "append_rows", rows = new[] { new[] { "a" } } } });
        Assert.False(r.Ok);
        Assert.Contains("PPT 不认识", r.Output);
    }

    // ---------- 权限 ----------

    [Fact]
    public void EditNeedsWritePermissionOnTheTargetAndIsGoneWhereWritingIsNotAllowed()
    {
        var tool = new EditDocumentTool();
        var args = Args(new { path = P("quote.docx"), operations = new[] { new { op = "replace", find = "a", replace = "b" } } });
        Assert.NotEqual(RiskLevel.Auto, tool.Assess(args, Ctx(PermissionMode.ReadOnly)).Level);
        Assert.Equal(new WriteFileTool().Assess(Args(new { path = P("quote.docx"), content = "" }), Ctx()).Level, tool.Assess(args, Ctx()).Level);
        // 另存时按目标位置判（工作区外要确认）
        var outside = Args(new { path = P("quote.docx"), save_as = Path.Combine(_root, "elsewhere", "q.docx"), operations = new[] { new { op = "replace", find = "a", replace = "b" } } });
        Assert.Equal(new WriteFileTool().Assess(Args(new { path = Path.Combine(_root, "elsewhere", "q.docx"), content = "" }), Ctx()).Level, tool.Assess(outside, Ctx()).Level);

        Assert.Contains("edit_document", Flyknit.Core.Experts.ExpertRuntime.WriteTools);
        Assert.False(Flyknit.Core.Agent.PlanMode.Allows(tool));
        Assert.True(ToolKinds.Matches(ToolKinds.Write, tool));
        Assert.Contains("edit_document", Flyknit.Core.Agent.LoopGuard.TargetTools);
        Assert.Contains("edit_document", Flyknit.Core.Sandbox.SandboxToolSet.Replaces);
        Assert.Contains("read_document", Flyknit.Core.Sandbox.SandboxToolSet.Replaces);

        // 读不用确认，计划模式、只读专家里都能用
        var read = new ReadDocumentTool();
        Assert.Equal(RiskLevel.Auto, read.Assess(Args(new { path = P("quote.docx") }), Ctx(PermissionMode.ReadOnly)).Level);
        Assert.True(Flyknit.Core.Agent.PlanMode.Allows(read));
        Assert.DoesNotContain("read_document", Flyknit.Core.Experts.ExpertRuntime.WriteTools);
    }

    [Fact]
    public async Task RejectsUnsupportedFilesAndTooManySteps()
    {
        File.WriteAllText(P("a.txt"), "x");
        var r = await Edit(P("a.txt"), new object[] { new { op = "replace", find = "x", replace = "y" } });
        Assert.False(r.Ok);
        Assert.Contains("create_document", r.Output);
        var many = Enumerable.Range(0, OfficeEditor.MaxOperations + 1).Select(_ => (object)new { op = "replace", find = "a", replace = "b" }).ToArray();
        r = await Edit(P("quote.docx"), many);
        Assert.False(r.Ok);
        Assert.Empty(_changes);
    }
}
