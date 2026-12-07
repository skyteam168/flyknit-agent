using System.IO.Compression;
using System.Text;
using Flyknit.Core.Documents;
using Flyknit.Core.Preview;
using Flyknit.Core.Preview.Pptx;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// PPT 预览：每一页画成一份完整 HTML，放进不给权限的 sandbox iframe。
/// 这里重点测两件事：画出来的东西对（顺序、继承、图片、尺寸），以及文件里的内容不能变成脚本 / 外链。
/// </summary>
public class PptxRendererTests : IDisposable
{
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string RelBase = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-pptx").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { }
    }

    // ---------- 安全 ----------

    [Fact]
    public void TextFromTheFileIsEscapedAndPagesCarryALockedDownCsp()
    {
        var deck = Render(Deck(slides: new[]
        {
            Slide(Shape("<script>alert(1)</script>\"'><img src=x onerror=alert(2)>")),
        }));

        var html = deck.Slides[0].Html;
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img src=x", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("default-src 'none'", html);
        Assert.Contains("img-src data:", html);
    }

    [Fact]
    public void FontNamesAndColorsCannotBreakOutOfTheStyleAttribute()
    {
        var run = """<a:r><a:rPr sz="2000"><a:solidFill><a:srgbClr val="FF0000;background:url(http://evil)"/></a:solidFill>""" +
                  """<a:latin typeface="x';}&lt;/style&gt;&lt;script&gt;alert(1)&lt;/script&gt;"/></a:rPr><a:t>标题</a:t></a:r>""";
        var deck = Render(Deck(slides: new[] { Slide(ShapeXml(run)) }));

        var html = deck.Slides[0].Html;
        Assert.DoesNotContain("evil", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        // 只有页面自己那一个 </style>，字体名没能提前闭合样式表
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "</style>"));
        Assert.Contains("标题", html);
    }

    [Fact]
    public void ExternalImagesAreNeverFetchedOnlyEmbeddedOnesBecomeDataUris()
    {
        var pics = Pic("rIdImg") + Pic("rIdExt");
        var rels = new Dictionary<string, (string Type, string Target, bool External)>
        {
            ["rIdImg"] = ("image", "../media/image1.png", false),
            ["rIdExt"] = ("image", "http://example.com/track.png", true),
        };
        var deck = Render(Deck(slides: new[] { Slide(pics, rels) }, media: new() { ["ppt/media/image1.png"] = Png }));

        var html = deck.Slides[0].Html;
        // 页面里只有占位符，图片本身在 deck.Images 里只存一份
        var token = Assert.Single(deck.Images).Key;
        Assert.Contains(token, html);
        Assert.StartsWith("data:image/png;base64,", deck.Images[token]);
        Assert.DoesNotContain("example.com", html);
        Assert.DoesNotContain("http://example", html);
    }

    [Fact]
    public void TheSameImageOnEverySlideIsStoredOnce()
    {
        var rels = new Dictionary<string, (string Type, string Target, bool External)> { ["rIdImg"] = ("image", "../media/image1.png", false) };
        var slides = Enumerable.Range(1, 5).Select(_ => Slide(Pic("rIdImg"), rels)).ToArray();
        var deck = Render(Deck(slides: slides, media: new() { ["ppt/media/image1.png"] = Png }));

        Assert.Single(deck.Images);
        Assert.All(deck.Slides, s => Assert.Contains("fkimg-1-", s.Html));
        Assert.All(deck.Slides, s => Assert.DoesNotContain("base64", s.Html));
    }

    [Fact]
    public void ImagePathsCannotEscapeThePackage()
    {
        var rels = new Dictionary<string, (string Type, string Target, bool External)>
        {
            ["rIdImg"] = ("image", "../../../../../etc/passwd", false),
        };
        var deck = Render(Deck(slides: new[] { Slide(Pic("rIdImg"), rels) }));
        Assert.Empty(deck.Images);
        Assert.DoesNotContain("fkimg-", deck.Slides[0].Html);
    }

    // ---------- 画得对 ----------

    [Fact]
    public void SlidesFollowThePresentationOrderNotFileNames()
    {
        var deck = Render(Deck(slides: new[] { Slide(Shape("第一页")), Slide(Shape("第二页")) }, order: new[] { 2, 1 }));

        Assert.Equal(2, deck.Slides.Count);
        Assert.Contains("第二页", deck.Slides[0].Text);
        Assert.Contains("第一页", deck.Slides[1].Text);
        Assert.Equal(1, deck.Slides[0].Number);
    }

    [Fact]
    public void SlideSizeComesFromThePresentation()
    {
        var deck = Render(Deck(slides: new[] { Slide(Shape("4:3")) }, size: (9144000, 6858000)));
        Assert.Equal(4.0 / 3, deck.Width / deck.Height, 3);
        Assert.Contains("aspect-ratio:", deck.Slides[0].Html);
    }

    [Fact]
    public void PlaceholdersInheritPositionAndSizeFromLayoutAndMaster()
    {
        // 页面上的标题占位符既没有位置也没有字号：位置来自版式，字号来自母版 titleStyle
        var title = """<p:sp><p:nvSpPr><p:cNvPr id="2" name="t"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr><p:spPr/>""" +
                    """<p:txBody><a:bodyPr/><a:p><a:r><a:t>季度汇报</a:t></a:r></a:p></p:txBody></p:sp>""";
        var deck = Render(Deck(slides: new[] { Slide(title) }));

        var s = deck.Slides[0];
        Assert.Equal("季度汇报", s.Title);
        // 版式里标题在 x = 1219200 EMU（页宽 12192000 的 10%）
        Assert.Contains("left:10cqw", s.Html);
        // 母版 titleStyle 44pt：44 / 960pt 页宽 = 4.583cqw
        Assert.Contains("font-size:4.583cqw", s.Html);
        // 母版的颜色映射 tx1 → dk1 = 112233
        Assert.Contains("#112233", s.Html);
    }

    [Fact]
    public void HiddenSlidesAndNotesAreReported()
    {
        var notes = """<p:notes xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"><p:cSld><p:spTree>""" +
                    """<p:sp><p:nvSpPr><p:cNvPr id="2" name="n"/><p:cNvSpPr/><p:nvPr><p:ph type="body" idx="1"/></p:nvPr></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:p><a:r><a:t>记得讲交期</a:t></a:r></a:p></p:txBody></p:sp>""" +
                    """</p:spTree></p:cSld></p:notes>""";
        var rels = new Dictionary<string, (string Type, string Target, bool External)> { ["rIdN"] = ("notesSlide", "../notesSlides/notesSlide1.xml", false) };
        var deck = Render(Deck(slides: new[] { Slide(Shape("隐藏页"), rels, hidden: true) }, media: new() { ["ppt/notesSlides/notesSlide1.xml"] = Encoding.UTF8.GetBytes(notes) }));

        Assert.True(deck.Slides[0].Hidden);
        Assert.Equal("记得讲交期", deck.Slides[0].Notes);
    }

    [Fact]
    public void TooManySlidesAreCutOffAndReported()
    {
        var slides = Enumerable.Range(1, 5).Select(i => Slide(Shape($"第{i}页"))).ToArray();
        var deck = Render(Deck(slides: slides), max: 3);
        Assert.Equal(3, deck.Slides.Count);
        Assert.True(deck.Truncated);
    }

    [Fact]
    public async Task DecksWrittenByCreateDocumentPreviewAsRealSlides()
    {
        var slides = new List<PptSlide>
        {
            new() { Kind = "title", Title = "2026 年度总结", Subtitle = "生产部" },
            new() { Kind = "content", Title = "要点", Bullets = new() { new("产量 **+12%**"), new("A 线", 1) }, Image = "logo.png" },
            new() { Kind = "table", Title = "明细", Rows = new() { new() { "车间", "产量" }, new() { "A", "100" } } },
        };
        var path = Path.Combine(_dir, "writer.pptx");
        File.WriteAllBytes(path, PptxWriter.ToBytes(slides, "年度总结", "2E7D32", s => s == "logo.png" ? OfficeImage.From(Png) : null));

        var doc = await PreviewRegistry.CreateDefault().LoadAsync(path);

        Assert.Equal(PreviewKind.Slides, doc.Kind);
        Assert.Equal(16.0 / 9, doc.Aspect!.Value, 3);
        Assert.Equal(3, doc.Sections.Count);
        Assert.Contains("2026 年度总结", doc.Sections[0].Title);
        Assert.All(doc.Sections, s => Assert.DoesNotContain("没能画出来", s.Html));
        Assert.Contains("#2E7D32", doc.Sections[0].Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fkimg-1-", doc.Sections[1].Html);
        Assert.StartsWith("data:image/png;base64,", doc.Images!["fkimg-1-"]);
        Assert.Contains("<table", doc.Sections[2].Html);
        Assert.Contains("产量", doc.Sections[2].Text);
    }

    [Fact]
    public async Task BrokenPresentationsFallBackToText()
    {
        var path = Path.Combine(_dir, "broken.pptx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Add(zip, "ppt/presentation.xml", "<p:presentation");   // 坏 XML
            Add(zip, "ppt/slides/slide1.xml", $"""<?xml version="1.0"?><sld xmlns:a="{A}"><a:p><a:r><a:t>还能看到字</a:t></a:r></a:p></sld>""");
        }
        var doc = await PreviewRegistry.CreateDefault().LoadAsync(path);
        Assert.Null(doc.Error);
        Assert.Contains("还能看到字", doc.Sections[0].Text);
    }

    // ---------- 造一个最小但完整的 pptx：presentation → slide → layout → master → theme ----------

    private sealed record SlideSpec(string Tree, Dictionary<string, (string Type, string Target, bool External)> Rels, bool Hidden);

    private static SlideSpec Slide(string tree, Dictionary<string, (string Type, string Target, bool External)>? rels = null, bool hidden = false) =>
        new(tree, rels ?? new(), hidden);

    private static string Shape(string text) =>
        ShapeXml($"<a:r><a:rPr sz=\"2000\"/><a:t>{System.Security.SecurityElement.Escape(text)}</a:t></a:r>");

    private static string ShapeXml(string runs) =>
        """<p:sp><p:nvSpPr><p:cNvPr id="3" name="tb"/><p:cNvSpPr txBox="1"/><p:nvPr/></p:nvSpPr>""" +
        """<p:spPr><a:xfrm><a:off x="609600" y="1524000"/><a:ext cx="6096000" cy="1524000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>""" +
        $"""<p:txBody><a:bodyPr/><a:p>{runs}</a:p></p:txBody></p:sp>""";

    private static string Pic(string rid) =>
        """<p:pic><p:nvPicPr><p:cNvPr id="4" name="pic"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr>""" +
        $"""<p:blipFill><a:blip r:{(rid == "rIdExt" ? "link" : "embed")}="{rid}"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>""" +
        """<p:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="1000000" cy="1000000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr></p:pic>""";

    private string Deck(SlideSpec[] slides, int[]? order = null, (long W, long H)? size = null, Dictionary<string, byte[]>? media = null)
    {
        var path = Path.Combine(_dir, $"deck{Guid.NewGuid():N}.pptx");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var (w, h) = size ?? (12192000, 6858000);
        order ??= Enumerable.Range(1, slides.Length).ToArray();

        var ids = string.Concat(order.Select((n, i) => $"""<p:sldId id="{256 + i}" r:id="rIdS{n}"/>"""));
        Add(zip, "ppt/presentation.xml",
            $"""<?xml version="1.0"?><p:presentation xmlns:a="{A}" xmlns:p="{P}" xmlns:r="{R}"><p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rIdM"/></p:sldMasterIdLst><p:sldIdLst>{ids}</p:sldIdLst><p:sldSz cx="{w}" cy="{h}"/></p:presentation>""");
        var presRels = new StringBuilder($"""<?xml version="1.0"?><Relationships xmlns="{Rel}"><Relationship Id="rIdM" Type="{RelBase}slideMaster" Target="slideMasters/slideMaster1.xml"/>""");
        for (var i = 1; i <= slides.Length; i++)
        {
            presRels.Append($"""<Relationship Id="rIdS{i}" Type="{RelBase}slide" Target="slides/slide{i}.xml"/>""");
        }
        Add(zip, "ppt/_rels/presentation.xml.rels", presRels + "</Relationships>");

        for (var i = 1; i <= slides.Length; i++)
        {
            var s = slides[i - 1];
            Add(zip, $"ppt/slides/slide{i}.xml",
                $"""<?xml version="1.0"?><p:sld xmlns:a="{A}" xmlns:p="{P}" xmlns:r="{R}"{(s.Hidden ? " show=\"0\"" : "")}><p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>{s.Tree}</p:spTree></p:cSld></p:sld>""");
            var rels = new StringBuilder($"""<?xml version="1.0"?><Relationships xmlns="{Rel}"><Relationship Id="rIdL" Type="{RelBase}slideLayout" Target="../slideLayouts/slideLayout1.xml"/>""");
            foreach (var (id, (type, target, external)) in s.Rels)
            {
                rels.Append($"""<Relationship Id="{id}" Type="{RelBase}{type}" Target="{target}"{(external ? " TargetMode=\"External\"" : "")}/>""");
            }
            Add(zip, $"ppt/slides/_rels/slide{i}.xml.rels", rels + "</Relationships>");
        }

        // 版式：只放一个标题占位符的位置
        Add(zip, "ppt/slideLayouts/slideLayout1.xml",
            $"""<?xml version="1.0"?><p:sldLayout xmlns:a="{A}" xmlns:p="{P}" xmlns:r="{R}"><p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>""" +
            """<p:sp><p:nvSpPr><p:cNvPr id="2" name="t"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr><p:spPr><a:xfrm><a:off x="1219200" y="457200"/><a:ext cx="9753600" cy="1143000"/></a:xfrm></p:spPr></p:sp>""" +
            "</p:spTree></p:cSld></p:sldLayout>");
        Add(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels",
            $"""<?xml version="1.0"?><Relationships xmlns="{Rel}"><Relationship Id="rId1" Type="{RelBase}slideMaster" Target="../slideMasters/slideMaster1.xml"/></Relationships>""");

        // 母版：标题 44pt、颜色映射、白底
        Add(zip, "ppt/slideMasters/slideMaster1.xml",
            $"""<?xml version="1.0"?><p:sldMaster xmlns:a="{A}" xmlns:p="{P}" xmlns:r="{R}"><p:cSld><p:bg><p:bgPr><a:solidFill><a:schemeClr val="bg1"/></a:solidFill></p:bgPr></p:bg><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree></p:cSld>""" +
            """<p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>""" +
            """<p:txStyles><p:titleStyle><a:lvl1pPr><a:defRPr sz="4400"><a:solidFill><a:schemeClr val="tx1"/></a:solidFill></a:defRPr></a:lvl1pPr></p:titleStyle><p:bodyStyle><a:lvl1pPr><a:defRPr sz="2800"/></a:lvl1pPr></p:bodyStyle></p:txStyles></p:sldMaster>""");
        Add(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels",
            $"""<?xml version="1.0"?><Relationships xmlns="{Rel}"><Relationship Id="rId1" Type="{RelBase}slideLayout" Target="../slideLayouts/slideLayout1.xml"/><Relationship Id="rId2" Type="{RelBase}theme" Target="../theme/theme1.xml"/></Relationships>""");
        Add(zip, "ppt/theme/theme1.xml",
            $"""<?xml version="1.0"?><a:theme xmlns:a="{A}" name="t"><a:themeElements><a:clrScheme name="c">""" +
            """<a:dk1><a:srgbClr val="112233"/></a:dk1><a:lt1><a:srgbClr val="FFFFFF"/></a:lt1><a:dk2><a:srgbClr val="44546A"/></a:dk2><a:lt2><a:srgbClr val="E7E6E6"/></a:lt2>""" +
            """<a:accent1><a:srgbClr val="4472C4"/></a:accent1><a:accent2><a:srgbClr val="ED7D31"/></a:accent2><a:accent3><a:srgbClr val="A5A5A5"/></a:accent3><a:accent4><a:srgbClr val="FFC000"/></a:accent4><a:accent5><a:srgbClr val="5B9BD5"/></a:accent5><a:accent6><a:srgbClr val="70AD47"/></a:accent6>""" +
            """<a:hlink><a:srgbClr val="0563C1"/></a:hlink><a:folHlink><a:srgbClr val="954F72"/></a:folHlink></a:clrScheme>""" +
            """<a:fontScheme name="f"><a:majorFont><a:latin typeface="Calibri Light"/><a:ea typeface=""/><a:cs typeface=""/></a:majorFont><a:minorFont><a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/></a:minorFont></a:fontScheme>""" +
            """</a:themeElements></a:theme>""");

        foreach (var (name, bytes) in media ?? new())
        {
            using var s = zip.CreateEntry(name).Open();
            s.Write(bytes);
        }
        return path;
    }

    private static PptxDeck Render(string path, int max = 200)
    {
        using var zip = ZipFile.OpenRead(path);
        var deck = PptxRenderer.Render(zip, max, CancellationToken.None);
        Assert.NotNull(deck);
        return deck!;
    }

    private static void Add(ZipArchive zip, string name, string content)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write(content);
    }
}
