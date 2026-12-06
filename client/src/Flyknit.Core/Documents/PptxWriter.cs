using System.IO.Compression;
using System.Text;

namespace Flyknit.Core.Documents;

/// <summary>PPT 里的一页。</summary>
public sealed class PptSlide
{
    /// <summary>title（封面 / 结尾）、section（章节页）、content（要点，可在右边配图）、table（表格）、image（整页图片）。</summary>
    public string Kind { get; set; } = "content";

    public string Title { get; set; } = "";

    /// <summary>封面 / 章节页的副标题，图片页的图片说明。</summary>
    public string Subtitle { get; set; } = "";

    public List<PptBullet> Bullets { get; set; } = new();

    /// <summary>图片地址（本机路径），content 页放右边，image 页占整页。</summary>
    public string Image { get; set; } = "";

    /// <summary>table 页：第一行是表头。</summary>
    public List<List<string>> Rows { get; set; } = new();
}

/// <summary>一条要点；Level 0 是一级，1～3 往里缩。文字里可以用 **粗体** / *斜体*。</summary>
public sealed record PptBullet(string Text, int Level = 0);

/// <summary>
/// 写 PowerPoint（.pptx，16:9）。和 <see cref="DocxWriter"/> 一样只用 System.IO.Compression，不引入第三方库。
/// 版式由这里直接画（一张空白版式 + 文本框 / 色块 / 图片 / 表格），所以 PowerPoint、WPS、LibreOffice 打开都一样；
/// 主题色只有一个 accent，默认深蓝。不写演讲者备注、动画、图表（v1 先做最常用的）。
/// </summary>
public static class PptxWriter
{
    public const int MaxSlides = 60;
    public const int MaxBullets = 14;
    public const int MaxTableRows = 16;
    public const int MaxTableCols = 8;

    // 16:9 页面，单位 EMU（1 英寸 = 914400）
    private const long W = 12_192_000, H = 6_858_000;
    private const long Margin = 609_600;            // 左右 0.67 英寸
    private const long BodyTop = 1_524_000;         // 标题下面正文开始的位置
    private const long BodyW = W - 2 * Margin;
    private const long BodyH = H - BodyTop - 685_800;

    private const string Dark = "1F2937", Gray = "6B7280", Band = "F3F4F6", Line = "D1D5DB";

    public static byte[] ToBytes(IReadOnlyList<PptSlide> slides, string title = "", string accent = "1F4E79", Func<string, OfficeImage?>? images = null)
    {
        using var ms = new MemoryStream();
        Write(ms, slides, title, accent, images);
        return ms.ToArray();
    }

    public static void Write(Stream output, IReadOnlyList<PptSlide> slides, string title = "", string accent = "1F4E79", Func<string, OfficeImage?>? images = null)
    {
        if (slides.Count == 0)
        {
            throw new ArgumentException("至少要有一页");
        }
        var color = OfficeParts.Hex(accent, "1F4E79");
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        var media = new List<OfficeImage>();
        var slideXml = new List<(string Xml, List<int> Media)>();
        for (var i = 0; i < slides.Count; i++)
        {
            var used = new List<int>();
            (OfficeImage Image, int Index)? Resolve(string src)
            {
                var img = images is null || string.IsNullOrWhiteSpace(src) ? null : images(src);
                if (img is null)
                {
                    return null;
                }
                media.Add(img);
                used.Add(media.Count);
                return (img, media.Count);
            }
            slideXml.Add((Slide(slides[i], i + 1, slides.Count, color, Resolve), used));
        }

        var ct = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        foreach (var ext in media.Select(m => m.Extension).Distinct())
        {
            ct.Append($"<Default Extension=\"{ext}\" ContentType=\"image/{ext}\"/>");
        }
        ct.Append("<Override PartName=\"/ppt/presentation.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml\"/>" +
            "<Override PartName=\"/ppt/slideMasters/slideMaster1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml\"/>" +
            "<Override PartName=\"/ppt/slideLayouts/slideLayout1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml\"/>" +
            "<Override PartName=\"/ppt/theme/theme1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.theme+xml\"/>" +
            "<Override PartName=\"/ppt/presProps.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.presProps+xml\"/>" +
            "<Override PartName=\"/ppt/viewProps.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.viewProps+xml\"/>" +
            "<Override PartName=\"/ppt/tableStyles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.tableStyles+xml\"/>" +
            "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>");
        for (var i = 1; i <= slides.Count; i++)
        {
            ct.Append($"<Override PartName=\"/ppt/slides/slide{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>");
        }
        ct.Append("</Types>");
        OfficeParts.Add(zip, "[Content_Types].xml", ct.ToString());

        OfficeParts.Add(zip, "_rels/.rels", Rels(
            ("rId1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument", "ppt/presentation.xml"),
            ("rId2", "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties", "docProps/core.xml")));
        OfficeParts.Add(zip, "docProps/core.xml", OfficeParts.Core(title));

        // presentation：rId1 母版、rId2 主题、rId3… 每页，后面三个属性部件
        var presRels = new List<(string, string, string)>
        {
            ("rId1", R + "slideMaster", "slideMasters/slideMaster1.xml"),
            ("rId2", R + "theme", "theme/theme1.xml"),
        };
        var sldIds = new StringBuilder();
        for (var i = 1; i <= slides.Count; i++)
        {
            presRels.Add(($"rId{i + 2}", R + "slide", $"slides/slide{i}.xml"));
            sldIds.Append($"<p:sldId id=\"{255 + i}\" r:id=\"rId{i + 2}\"/>");
        }
        var n = slides.Count + 3;
        presRels.Add(($"rId{n}", R + "presProps", "presProps.xml"));
        presRels.Add(($"rId{n + 1}", R + "viewProps", "viewProps.xml"));
        presRels.Add(($"rId{n + 2}", R + "tableStyles", "tableStyles.xml"));
        OfficeParts.Add(zip, "ppt/_rels/presentation.xml.rels", Rels(presRels.ToArray()));
        OfficeParts.Add(zip, "ppt/presentation.xml", Xml +
            $"<p:presentation {Ns} saveSubsetFonts=\"1\"><p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst>" +
            $"<p:sldIdLst>{sldIds}</p:sldIdLst><p:sldSz cx=\"{W}\" cy=\"{H}\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/></p:presentation>");
        OfficeParts.Add(zip, "ppt/presProps.xml", Xml + $"<p:presentationPr {Ns}/>");
        OfficeParts.Add(zip, "ppt/viewProps.xml", Xml + $"<p:viewPr {Ns}/>");
        OfficeParts.Add(zip, "ppt/tableStyles.xml", Xml + "<a:tblStyleLst xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" def=\"{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}\"/>");

        OfficeParts.Add(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", Rels(
            ("rId1", R + "slideLayout", "../slideLayouts/slideLayout1.xml"),
            ("rId2", R + "theme", "../theme/theme1.xml")));
        OfficeParts.Add(zip, "ppt/slideMasters/slideMaster1.xml", Xml +
            $"<p:sldMaster {Ns}><p:cSld><p:bg><p:bgRef idx=\"1001\"><a:schemeClr val=\"bg1\"/></p:bgRef></p:bg>{EmptyTree}</p:cSld>" +
            "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
            "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst>" +
            "<p:txStyles><p:titleStyle><a:lvl1pPr><a:defRPr sz=\"3200\"/></a:lvl1pPr></p:titleStyle><p:bodyStyle><a:lvl1pPr><a:defRPr sz=\"2000\"/></a:lvl1pPr></p:bodyStyle>" +
            "<p:otherStyle><a:lvl1pPr><a:defRPr sz=\"1800\"/></a:lvl1pPr></p:otherStyle></p:txStyles></p:sldMaster>");
        OfficeParts.Add(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", Rels(("rId1", R + "slideMaster", "../slideMasters/slideMaster1.xml")));
        OfficeParts.Add(zip, "ppt/slideLayouts/slideLayout1.xml", Xml +
            $"<p:sldLayout {Ns} type=\"blank\" preserve=\"1\"><p:cSld name=\"Blank\">{EmptyTree}</p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>");
        OfficeParts.Add(zip, "ppt/theme/theme1.xml", Theme(color));

        for (var i = 0; i < slideXml.Count; i++)
        {
            var rels = new List<(string, string, string)> { ("rId1", R + "slideLayout", "../slideLayouts/slideLayout1.xml") };
            rels.AddRange(slideXml[i].Media.Select(m => ($"rIdImg{m}", R + "image", $"../media/image{m}.{media[m - 1].Extension}")));
            OfficeParts.Add(zip, $"ppt/slides/_rels/slide{i + 1}.xml.rels", Rels(rels.ToArray()));
            OfficeParts.Add(zip, $"ppt/slides/slide{i + 1}.xml", slideXml[i].Xml);
        }
        for (var i = 0; i < media.Count; i++)
        {
            OfficeParts.Add(zip, $"ppt/media/image{i + 1}.{media[i].Extension}", media[i].Data);
        }
    }

    private static string Slide(PptSlide s, int number, int total, string accent, Func<string, (OfficeImage Image, int Index)?> resolve)
    {
        var tree = new Shapes();
        var kind = (s.Kind ?? "").Trim().ToLowerInvariant();
        switch (kind)
        {
            case "title":
                // 封面：整页主题色，白字居中
                tree.Rect(0, 0, W, H, accent);
                tree.Text(Margin, 2_133_600, BodyW, 1_371_600, s.Title, 4000, "FFFFFF", bold: true, align: "ctr", anchor: "b");
                if (!string.IsNullOrWhiteSpace(s.Subtitle))
                {
                    tree.Rect(W / 2 - 457_200, 3_611_880, 914_400, 27_432, "FFFFFF");
                    tree.Text(Margin, 3_749_040, BodyW, 1_005_840, s.Subtitle, 2000, "FFFFFF", align: "ctr", anchor: "t");
                }
                break;
            case "section":
                // 章节页：左边一条主题色，标题用主题色
                tree.Rect(0, 0, 228_600, H, accent);
                tree.Text(Margin + 304_800, 2_286_000, BodyW - 304_800, 1_143_000, s.Title, 3600, accent, bold: true, anchor: "b");
                if (!string.IsNullOrWhiteSpace(s.Subtitle))
                {
                    tree.Text(Margin + 304_800, 3_474_720, BodyW - 304_800, 914_400, s.Subtitle, 1800, Gray, anchor: "t");
                }
                break;
            case "table":
                Header(tree, s.Title, accent);
                Table(tree, s.Rows, accent);
                Footer(tree, number, total);
                break;
            case "image":
                Header(tree, s.Title, accent);
                var full = resolve(s.Image);
                var captionH = string.IsNullOrWhiteSpace(s.Subtitle) ? 0 : 457_200;
                if (full is null)
                {
                    tree.Text(Margin, BodyTop, BodyW, BodyH, $"[图片：{s.Image}]", 1600, Gray, italic: true, align: "ctr", anchor: "ctr");
                }
                else
                {
                    tree.Picture(full.Value.Image, full.Value.Index, Margin, BodyTop, BodyW, BodyH - captionH);
                }
                if (captionH > 0)
                {
                    tree.Text(Margin, BodyTop + BodyH - captionH, BodyW, captionH, s.Subtitle, 1400, Gray, align: "ctr", anchor: "t");
                }
                Footer(tree, number, total);
                break;
            default:
                Header(tree, s.Title, accent);
                var side = string.IsNullOrWhiteSpace(s.Image) ? null : resolve(s.Image);
                var textW = side is null ? BodyW : BodyW * 52 / 100;
                tree.Bullets(Margin, BodyTop, textW, BodyH, s.Bullets, accent);
                if (side is not null)
                {
                    var gap = 304_800;
                    tree.Picture(side.Value.Image, side.Value.Index, Margin + textW + gap, BodyTop, BodyW - textW - gap, BodyH);
                }
                Footer(tree, number, total);
                break;
        }
        return Xml + $"<p:sld {Ns}><p:cSld><p:spTree>{GroupProps}{tree}</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>";
    }

    private static void Header(Shapes tree, string title, string accent)
    {
        tree.Text(Margin, 381_000, BodyW, 868_680, title, 2800, Dark, bold: true, anchor: "b");
        tree.Rect(Margin, 1_295_400, 1_097_280, 45_720, accent);
    }

    private static void Footer(Shapes tree, int number, int total) =>
        tree.Text(W - Margin - 1_219_200, H - 548_640, 1_219_200, 320_040, $"{number} / {total}", 1000, Gray, align: "r", anchor: "ctr");

    private static void Table(Shapes tree, List<List<string>> rows, string accent)
    {
        if (rows.Count == 0)
        {
            return;
        }
        var cols = rows.Max(r => r.Count);
        var rowH = Math.Min(457_200L, BodyH / rows.Count);
        var size = rows.Count > 10 || cols > 6 ? 1200 : 1400;
        // 列宽按每列最长文字分（中日韩字算两格），最窄的也给一份底
        var weights = Enumerable.Range(0, cols)
            .Select(c => Math.Clamp(rows.Max(r => c < r.Count ? Width(r[c]) : 0), 4.0, 40.0)).ToArray();
        var sum = weights.Sum();
        var widths = weights.Select(w => (long)(BodyW * w / sum)).ToArray();
        widths[^1] = BodyW - widths[..^1].Sum();

        var t = new StringBuilder("<a:tbl><a:tblPr firstRow=\"1\" bandRow=\"1\"/><a:tblGrid>");
        foreach (var w in widths)
        {
            t.Append($"<a:gridCol w=\"{w}\"/>");
        }
        t.Append("</a:tblGrid>");
        for (var r = 0; r < rows.Count; r++)
        {
            var header = r == 0;
            var fill = header ? accent : r % 2 == 0 ? Band : "FFFFFF";
            t.Append($"<a:tr h=\"{rowH}\">");
            for (var c = 0; c < cols; c++)
            {
                var text = c < rows[r].Count ? rows[r][c] ?? "" : "";
                t.Append("<a:tc><a:txBody><a:bodyPr/><a:lstStyle/>")
                    .Append(Paragraph(MarkdownBlocks.Inline(text), size, header ? "FFFFFF" : Dark, header, false, header ? "ctr" : "l", ""))
                    .Append("</a:txBody><a:tcPr marL=\"91440\" marR=\"91440\" marT=\"45720\" marB=\"45720\" anchor=\"ctr\">");
                foreach (var side in new[] { "lnL", "lnR", "lnT", "lnB" })
                {
                    t.Append($"<a:{side} w=\"6350\"><a:solidFill><a:srgbClr val=\"{Line}\"/></a:solidFill></a:{side}>");
                }
                t.Append($"<a:solidFill><a:srgbClr val=\"{fill}\"/></a:solidFill></a:tcPr></a:tc>");
            }
            t.Append("</a:tr>");
        }
        t.Append("</a:tbl>");
        tree.Graphic(Margin, BodyTop, BodyW, rowH * rows.Count, t.ToString());
    }

    private static double Width(string? s) => (s ?? "").Sum(ch => ch >= 0x2E80 ? 2.0 : 1.0);

    /// <summary>一段文字：按行拆成多个 run，**粗体** 这类行内格式照写。</summary>
    private static string Paragraph(List<DocRun> runs, int size, string color, bool bold, bool italic, string align, string pPrInner, string pPrAttrs = "")
    {
        var p = new StringBuilder("<a:p>");
        p.Append($"<a:pPr algn=\"{align}\"{pPrAttrs}>{pPrInner}</a:pPr>");
        foreach (var run in runs)
        {
            var lines = run.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    p.Append($"<a:br><a:rPr lang=\"zh-CN\" sz=\"{size}\"/></a:br>");
                }
                if (lines[i].Length == 0)
                {
                    continue;
                }
                var b = bold || run.Bold ? " b=\"1\"" : "";
                var it = italic || run.Italic ? " i=\"1\"" : "";
                var strike = run.Strike ? " strike=\"sngStrike\"" : "";
                var u = run.Link is { Length: > 0 } ? " u=\"sng\"" : "";
                var font = run.Code ? "<a:latin typeface=\"Consolas\"/><a:ea typeface=\"等线\"/>" : "";
                p.Append($"<a:r><a:rPr lang=\"zh-CN\" altLang=\"en-US\" sz=\"{size}\"{b}{it}{u}{strike} dirty=\"0\"><a:solidFill><a:srgbClr val=\"{color}\"/></a:solidFill>{font}</a:rPr>")
                    .Append($"<a:t>{DocxWriter.Escape(lines[i])}</a:t></a:r>");
            }
        }
        p.Append($"<a:endParaRPr lang=\"zh-CN\" sz=\"{size}\" dirty=\"0\"/></a:p>");
        return p.ToString();
    }

    /// <summary>一页里的形状，自动编号（id 在页内唯一）。</summary>
    private sealed class Shapes
    {
        private readonly StringBuilder _xml = new();
        private int _id = 1;

        public override string ToString() => _xml.ToString();

        private string Xfrm(long x, long y, long cx, long cy) => $"<a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm>";

        public void Rect(long x, long y, long cx, long cy, string fill)
        {
            var id = ++_id;
            _xml.Append($"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"Shape {id}\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>")
                .Append($"<p:spPr>{Xfrm(x, y, cx, cy)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:solidFill><a:srgbClr val=\"{fill}\"/></a:solidFill><a:ln><a:noFill/></a:ln></p:spPr></p:sp>");
        }

        public void Text(long x, long y, long cx, long cy, string text, int size, string color, bool bold = false, bool italic = false, string align = "l", string anchor = "t")
        {
            var body = new StringBuilder();
            foreach (var line in (text ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                body.Append(Paragraph(MarkdownBlocks.Inline(line), size, color, bold, italic, align, ""));
            }
            Box(x, y, cx, cy, anchor, body.ToString());
        }

        public void Bullets(long x, long y, long cx, long cy, List<PptBullet> bullets, string accent)
        {
            // 要点越多字越小，尽量一页放得下（PowerPoint 里还能再「缩小文字以适应」）
            var lines = bullets.Sum(b => 1 + Width(b.Text) / (cx / 914_400.0 * 6));
            var size = lines <= 6 ? 2000 : lines <= 8 ? 1800 : lines <= 11 ? 1600 : 1400;
            var body = new StringBuilder();
            foreach (var b in bullets)
            {
                var level = Math.Clamp(b.Level, 0, 3);
                var marL = 342_900 + level * 457_200;
                var levelSize = Math.Max(1200, size - level * 200);
                var bullet = level == 0 ? "■" : level == 1 ? "•" : "–";
                var inner = $"<a:spcBef><a:spcPts val=\"{(level == 0 ? 900 : 300)}\"/></a:spcBef>" +
                    $"<a:buClr><a:srgbClr val=\"{(level == 0 ? accent : Gray)}\"/></a:buClr><a:buSzPct val=\"{(level == 0 ? 70000 : 100000)}\"/>" +
                    $"<a:buFont typeface=\"Arial\"/><a:buChar char=\"{bullet}\"/>";
                body.Append(Paragraph(MarkdownBlocks.Inline(b.Text ?? ""), levelSize, level == 0 ? Dark : "374151", false, false, "l", inner,
                    $" marL=\"{marL}\" lvl=\"{level}\" indent=\"-285750\""));
            }
            if (bullets.Count == 0)
            {
                body.Append("<a:p><a:endParaRPr lang=\"zh-CN\" dirty=\"0\"/></a:p>");
            }
            Box(x, y, cx, cy, "t", body.ToString(), autofit: true);
        }

        private void Box(long x, long y, long cx, long cy, string anchor, string paragraphs, bool autofit = false)
        {
            var id = ++_id;
            _xml.Append($"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"TextBox {id}\"/><p:cNvSpPr txBox=\"1\"/><p:nvPr/></p:nvSpPr>")
                .Append($"<p:spPr>{Xfrm(x, y, cx, cy)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:noFill/></p:spPr>")
                .Append($"<p:txBody><a:bodyPr wrap=\"square\" lIns=\"91440\" tIns=\"45720\" rIns=\"91440\" bIns=\"45720\" anchor=\"{anchor}\" rtlCol=\"0\">")
                .Append(autofit ? "<a:normAutofit/>" : "<a:noAutofit/>")
                .Append($"</a:bodyPr><a:lstStyle/>{paragraphs}</p:txBody></p:sp>");
        }

        /// <summary>图片按比例放进框里、居中。</summary>
        public void Picture(OfficeImage img, int index, long x, long y, long cx, long cy)
        {
            var (w, h) = Fit(img, cx, cy);
            var id = ++_id;
            _xml.Append($"<p:pic><p:nvPicPr><p:cNvPr id=\"{id}\" name=\"Picture {id}\"/><p:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>")
                .Append($"<p:blipFill><a:blip r:embed=\"rIdImg{index}\"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>")
                .Append($"<p:spPr>{Xfrm(x + (cx - w) / 2, y + (cy - h) / 2, w, h)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr></p:pic>");
        }

        public void Graphic(long x, long y, long cx, long cy, string table)
        {
            var id = ++_id;
            _xml.Append($"<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id=\"{id}\" name=\"Table {id}\"/><p:cNvGraphicFramePr><a:graphicFrameLocks noGrp=\"1\"/></p:cNvGraphicFramePr><p:nvPr/></p:nvGraphicFramePr>")
                .Append($"<p:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></p:xfrm>")
                .Append($"<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/table\">{table}</a:graphicData></a:graphic></p:graphicFrame>");
        }

        private static (long, long) Fit(OfficeImage img, long cx, long cy)
        {
            // PPT 里图片按框放大到填满（和 Word 不同，小图也放大，不然一页上只有一小块）
            double scale = Math.Min((double)cx / img.Width, (double)cy / img.Height);
            return ((long)(img.Width * scale), (long)(img.Height * scale));
        }
    }

    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private const string Xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";
    private const string Ns = "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"";
    private const string GroupProps = "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>" +
        "<p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>";
    private const string EmptyTree = "<p:spTree>" + GroupProps + "</p:spTree>";

    private static string Rels(params (string Id, string Type, string Target)[] rels)
    {
        var s = new StringBuilder(Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        foreach (var (id, type, target) in rels)
        {
            s.Append($"<Relationship Id=\"{id}\" Type=\"{type}\" Target=\"{target}\"/>");
        }
        return s.Append("</Relationships>").ToString();
    }

    private static string Theme(string accent) => Xml +
        "<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"Flyknit\"><a:themeElements>" +
        "<a:clrScheme name=\"Flyknit\"><a:dk1><a:srgbClr val=\"" + Dark + "\"/></a:dk1><a:lt1><a:srgbClr val=\"FFFFFF\"/></a:lt1>" +
        "<a:dk2><a:srgbClr val=\"1F2937\"/></a:dk2><a:lt2><a:srgbClr val=\"F3F4F6\"/></a:lt2>" +
        $"<a:accent1><a:srgbClr val=\"{accent}\"/></a:accent1><a:accent2><a:srgbClr val=\"ED7D31\"/></a:accent2><a:accent3><a:srgbClr val=\"A5A5A5\"/></a:accent3>" +
        "<a:accent4><a:srgbClr val=\"FFC000\"/></a:accent4><a:accent5><a:srgbClr val=\"5B9BD5\"/></a:accent5><a:accent6><a:srgbClr val=\"70AD47\"/></a:accent6>" +
        "<a:hlink><a:srgbClr val=\"0563C1\"/></a:hlink><a:folHlink><a:srgbClr val=\"954F72\"/></a:folHlink></a:clrScheme>" +
        "<a:fontScheme name=\"Flyknit\"><a:majorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"等线\"/><a:cs typeface=\"\"/></a:majorFont>" +
        "<a:minorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"等线\"/><a:cs typeface=\"\"/></a:minorFont></a:fontScheme>" +
        "<a:fmtScheme name=\"Flyknit\"><a:fillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:fillStyleLst>" +
        "<a:lnStyleLst><a:ln w=\"6350\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"12700\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"19050\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln></a:lnStyleLst>" +
        "<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>" +
        "<a:bgFillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:bgFillStyleLst></a:fmtScheme>" +
        "</a:themeElements><a:objectDefaults/><a:extraClrSchemeLst/></a:theme>";
}
