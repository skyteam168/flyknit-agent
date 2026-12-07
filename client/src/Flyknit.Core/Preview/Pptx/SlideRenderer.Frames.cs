using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Flyknit.Core.Preview.Pptx;

/// <summary>graphicFrame：表格、图表、SmartArt、嵌入对象。</summary>
internal sealed partial class SlideRenderer
{
    private void GraphicFrame(XElement gf, Xf xf)
    {
        var (layoutPh, masterPh) = Inherited(Ph(gf));
        var xfrm = gf.Element(P + "xfrm") ?? layoutPh?.Element(P + "xfrm") ?? Child(layoutPh, "spPr")?.Element(A + "xfrm")
                   ?? masterPh?.Element(P + "xfrm");
        if (xfrm is null)
        {
            return;
        }
        var box = xf.Box(xfrm);
        var data = gf.Element(A + "graphic")?.Element(A + "graphicData");
        var uri = data?.Attribute("uri")?.Value ?? "";
        if (data?.Element(A + "tbl") is { } tbl)
        {
            Table(tbl, box);
        }
        else if (uri.EndsWith("/chart", StringComparison.Ordinal))
        {
            if (!Chart(data!, box))
            {
                Placeholder(box, "图表");
            }
        }
        else if (uri.EndsWith("/diagram", StringComparison.Ordinal))
        {
            if (!SmartArt(data!, box))
            {
                Placeholder(box, "SmartArt 图形");
            }
        }
        else if (data?.Descendants(P + "pic").FirstOrDefault() is { } pic)
        {
            // 嵌入的 Excel / Word 对象：画它保存的那张预览图
            if (Child(pic, "spPr")?.Element(A + "xfrm") is null)
            {
                OpenBox(box);
                Geometry(null, "rect", box, ImageOf(Child(pic, "blipFill")) ?? new MissingImage(), null);
                _html.Append("</div>");
            }
            else
            {
                Picture(pic, xf, null);
            }
        }
        else
        {
            Placeholder(box, "嵌入对象");
        }
    }

    private void Placeholder(Box box, string label)
    {
        _html.Append("<div class=\"ph\" style=\"left:").Append(Q(box.X)).Append(";top:").Append(Q(box.Y))
            .Append(";width:").Append(Q(box.W)).Append(";height:").Append(Q(box.H)).Append("\">")
            .Append(Esc(label)).Append("</div>");
    }

    // ---------------- 表格 ----------------

    /// <summary>PowerPoint 新建表格默认用的样式（中度样式 2 - 强调 1）。文件里没写样式定义时按它画。</summary>
    private const string DefaultTableStyleId = "{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}";

    private static readonly XElement DefaultTableStyle = XElement.Parse("""
        <a:tblStyle xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" styleId="{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}">
          <a:wholeTbl>
            <a:tcTxStyle><a:schemeClr val="dk1"/></a:tcTxStyle>
            <a:tcStyle>
              <a:tcBdr>
                <a:left><a:ln w="12700"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:left>
                <a:right><a:ln w="12700"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:right>
                <a:top><a:ln w="12700"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:top>
                <a:bottom><a:ln w="12700"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:bottom>
                <a:insideH><a:ln w="12700"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:insideH>
                <a:insideV><a:ln w="12700"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:insideV>
              </a:tcBdr>
              <a:fill><a:solidFill><a:schemeClr val="accent1"><a:tint val="20000"/></a:schemeClr></a:solidFill></a:fill>
            </a:tcStyle>
          </a:wholeTbl>
          <a:band1H><a:tcStyle><a:fill><a:solidFill><a:schemeClr val="accent1"><a:tint val="40000"/></a:schemeClr></a:solidFill></a:fill></a:tcStyle></a:band1H>
          <a:band1V><a:tcStyle><a:fill><a:solidFill><a:schemeClr val="accent1"><a:tint val="40000"/></a:schemeClr></a:solidFill></a:fill></a:tcStyle></a:band1V>
          <a:lastCol><a:tcTxStyle b="on"><a:schemeClr val="lt1"/></a:tcTxStyle><a:tcStyle><a:fill><a:solidFill><a:schemeClr val="accent1"/></a:solidFill></a:fill></a:tcStyle></a:lastCol>
          <a:firstCol><a:tcTxStyle b="on"><a:schemeClr val="lt1"/></a:tcTxStyle><a:tcStyle><a:fill><a:solidFill><a:schemeClr val="accent1"/></a:solidFill></a:fill></a:tcStyle></a:firstCol>
          <a:lastRow>
            <a:tcTxStyle b="on"><a:schemeClr val="lt1"/></a:tcTxStyle>
            <a:tcStyle><a:tcBdr><a:top><a:ln w="38100"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:top></a:tcBdr>
              <a:fill><a:solidFill><a:schemeClr val="accent1"/></a:solidFill></a:fill></a:tcStyle>
          </a:lastRow>
          <a:firstRow>
            <a:tcTxStyle b="on"><a:schemeClr val="lt1"/></a:tcTxStyle>
            <a:tcStyle><a:tcBdr><a:bottom><a:ln w="38100"><a:solidFill><a:schemeClr val="lt1"/></a:solidFill></a:ln></a:bottom></a:tcBdr>
              <a:fill><a:solidFill><a:schemeClr val="accent1"/></a:solidFill></a:fill></a:tcStyle>
          </a:firstRow>
        </a:tblStyle>
        """);

    private XElement? TableStyle(string? id)
    {
        id ??= _deck.TableStyles?.Attribute("def")?.Value;
        if (id is null)
        {
            return null;
        }
        var found = _deck.TableStyles?.Elements(A + "tblStyle").FirstOrDefault(s => s.Attribute("styleId")?.Value == id);
        return found ?? (id == DefaultTableStyleId ? DefaultTableStyle : null);
    }

    private void Table(XElement tbl, Box box)
    {
        var cols = tbl.Element(A + "tblGrid")?.Elements(A + "gridCol").Select(g => Num(g, "w")).ToList() ?? new List<double>();
        var rows = tbl.Elements(A + "tr").ToList();
        if (cols.Count == 0 || rows.Count == 0)
        {
            return;
        }
        var tblPr = tbl.Element(A + "tblPr");
        var flags = new TableFlags(Bool(tblPr, "firstRow"), Bool(tblPr, "lastRow"), Bool(tblPr, "firstCol"), Bool(tblPr, "lastCol"),
            Bool(tblPr, "bandRow"), Bool(tblPr, "bandCol"), rows.Count, cols.Count);
        var style = TableStyle(tblPr?.Element(A + "tableStyleId")?.Value);

        _html.Append("<table class=\"tb\" style=\"left:").Append(Q(box.X)).Append(";top:").Append(Q(box.Y))
            .Append(";width:").Append(Q(cols.Sum()));
        if (FillOf(tblPr, null) is SolidFill tf)
        {
            _html.Append(";background:").Append(tf.Color.Css);
        }
        _html.Append("\"><colgroup>");
        foreach (var c in cols)
        {
            _html.Append("<col style=\"width:").Append(Q(c)).Append("\">");
        }
        _html.Append("</colgroup>");

        for (var r = 0; r < rows.Count; r++)
        {
            _html.Append("<tr style=\"height:").Append(Q(Num(rows[r], "h"))).Append("\">");
            var cells = rows[r].Elements(A + "tc").ToList();
            for (var c = 0; c < cells.Count; c++)
            {
                var tc = cells[c];
                if (Bool(tc, "hMerge") || Bool(tc, "vMerge"))
                {
                    continue;
                }
                var look = CellLook(style, flags, r, c);
                var tcPr = tc.Element(A + "tcPr");
                var fill = FillOf(tcPr, null) ?? look.Fill;
                _html.Append("<td");
                if (Num(tc, "gridSpan") > 1)
                {
                    _html.Append(" colspan=\"").Append((int)Num(tc, "gridSpan")).Append('"');
                }
                if (Num(tc, "rowSpan") > 1)
                {
                    _html.Append(" rowspan=\"").Append((int)Num(tc, "rowSpan")).Append('"');
                }
                _html.Append(" style=\"padding:").Append(Q(Num(tcPr, "marT", 45720))).Append(' ').Append(Q(Num(tcPr, "marR", 91440))).Append(' ')
                    .Append(Q(Num(tcPr, "marB", 45720))).Append(' ').Append(Q(Num(tcPr, "marL", 91440)))
                    .Append(";vertical-align:").Append(tcPr?.Attribute("anchor")?.Value switch { "ctr" => "middle", "b" => "bottom", _ => "top" });
                if (fill is SolidFill sf)
                {
                    _html.Append(";background:").Append(sf.Color.Css);
                }
                else if (fill is GradFill gf && gf.Stops.Count > 0)
                {
                    _html.Append(";background:").Append(FillCss(gf));
                }
                foreach (var (side, own) in new[] { ("left", "lnL"), ("right", "lnR"), ("top", "lnT"), ("bottom", "lnB") })
                {
                    var line = tcPr?.Element(A + own) is { } ln ? LineOf(ln, null) : look.Borders.GetValueOrDefault(side);
                    if (line is { Color: { } lc } && line.Width > 0)
                    {
                        _html.Append(";border-").Append(side).Append(":max(1px,").Append(Q(line.Width)).Append(") solid ").Append(lc.Css);
                    }
                }
                _html.Append("\">");
                if (tc.Element(A + "txBody") is { } txBody)
                {
                    Paragraphs(txBody, TextScope.ForTable(this, txBody.Element(A + "lstStyle"), look.TextColor, look.Bold), 1, 0);
                }
                _html.Append("</td>");
            }
            _html.Append("</tr>");
        }
        _html.Append("</table>");
    }

    private sealed record TableFlags(bool FirstRow, bool LastRow, bool FirstCol, bool LastCol, bool BandRow, bool BandCol, int Rows, int Cols);

    private sealed record CellStyle(Fill? Fill, Dictionary<string, Line?> Borders, Rgba? TextColor, bool? Bold);

    /// <summary>
    /// 表格样式按 整表 → 镶边行 / 列 → 首末列 → 末行 → 标题行 依次盖上去；
    /// 每一部分的边框按它管的区域算外框（left / top …）和内线（insideH / insideV）。
    /// </summary>
    private CellStyle CellLook(XElement? style, TableFlags f, int r, int c)
    {
        Fill? fill = null;
        Rgba? color = null;
        bool? bold = null;
        var borders = new Dictionary<string, Line?>();
        if (style is null)
        {
            return new CellStyle(null, borders, null, null);
        }
        var headerRows = f.FirstRow ? 1 : 0;
        var isHeader = f.FirstRow && r == 0;
        var isTotal = f.LastRow && r == f.Rows - 1;
        var parts = new List<(string Name, int R0, int R1, int C0, int C1)> { ("wholeTbl", 0, f.Rows - 1, 0, f.Cols - 1) };
        if (f.BandCol)
        {
            var k = c - (f.FirstCol ? 1 : 0);
            if (k >= 0)
            {
                parts.Add((k % 2 == 0 ? "band1V" : "band2V", 0, f.Rows - 1, c, c));
            }
        }
        if (f.BandRow && !isHeader && !isTotal)
        {
            var k = r - headerRows;
            parts.Add((k % 2 == 0 ? "band1H" : "band2H", r, r, 0, f.Cols - 1));
        }
        if (f.LastCol && c == f.Cols - 1)
        {
            parts.Add(("lastCol", 0, f.Rows - 1, c, c));
        }
        if (f.FirstCol && c == 0)
        {
            parts.Add(("firstCol", 0, f.Rows - 1, 0, 0));
        }
        if (isTotal)
        {
            parts.Add(("lastRow", r, r, 0, f.Cols - 1));
        }
        if (isHeader)
        {
            parts.Add(("firstRow", 0, 0, 0, f.Cols - 1));
        }

        foreach (var (name, r0, r1, c0, c1) in parts)
        {
            var part = style.Element(A + name);
            if (part is null)
            {
                continue;
            }
            var tcStyle = part.Element(A + "tcStyle");
            if (tcStyle?.Element(A + "fill") is { } fillEl && FillOf(fillEl, null) is { } pf)
            {
                fill = pf;
            }
            else if (tcStyle?.Element(A + "fillRef") is { } fillRef && StyleFill(fillRef) is { } rf)
            {
                fill = rf;
            }
            if (tcStyle?.Element(A + "tcBdr") is { } bdr)
            {
                void Side(string side, string el)
                {
                    var holder = bdr.Element(A + el);
                    if (holder is null)
                    {
                        return;
                    }
                    borders[side] = LineOf(holder.Element(A + "ln"), holder.Element(A + "lnRef"));
                }
                Side("top", r == r0 ? "top" : "insideH");
                Side("bottom", r == r1 ? "bottom" : "insideH");
                Side("left", c == c0 ? "left" : "insideV");
                Side("right", c == c1 ? "right" : "insideV");
            }
            if (part.Element(A + "tcTxStyle") is { } tx)
            {
                if (tx.Attribute("b")?.Value is { } b)
                {
                    bold = b == "on";
                }
                var direct = tx.Elements().Select(e => _colors.Color(e)).FirstOrDefault(x => x is not null);
                color = direct ?? _colors.In(tx.Element(A + "fontRef")) ?? color;
            }
        }
        return new CellStyle(fill, borders, color, bold);
    }

    // ---------------- SmartArt ----------------

    /// <summary>
    /// SmartArt 的排版要按布局算法现算，太复杂；但 PowerPoint 保存时会把排好的结果存成一份普通形状（drawing 部件），
    /// 我们画这一份。老文件没有这一份时退回占位框。
    /// </summary>
    private bool SmartArt(XElement data, Box box)
    {
        var dm = data.Element(Dgm + "relIds")?.Attribute(R + "dm")?.Value;
        var dataPart = _pkg.Target(_relPart, dm);
        string? drawingPart = null;
        if (_pkg.Xml(dataPart)?.Root is { } dataRoot)
        {
            var relId = dataRoot.Descendants().Select(e => e.Attribute("relId")?.Value).FirstOrDefault(v => v is not null);
            drawingPart = _pkg.Target(_relPart, relId);
        }
        var drawing = _pkg.Xml(drawingPart)?.Root;
        var tree = drawing?.Element(Dsp + "spTree");
        if (tree is null)
        {
            return false;
        }
        Tree(tree, drawingPart!, new Xf(1, 1, box.X, box.Y), decorationsOnly: false);
        return true;
    }

    // ---------------- 图表 ----------------

    /// <summary>
    /// 图表按文件里缓存的数据画：柱形 / 条形（簇状、堆积）、折线、面积、饼图 / 圆环。
    /// 别的类型（雷达、散点气泡、组合图的第二种）只画第一种认得的，认不出的退回占位框。
    /// </summary>
    private bool Chart(XElement data, Box box)
    {
        var id = data.Element(C + "chart")?.Attribute(R + "id")?.Value;
        var part = _pkg.Target(_relPart, id);
        var chart = _pkg.Xml(part)?.Root?.Element(C + "chart");
        var plot = chart?.Element(C + "plotArea");
        if (plot is null || box.W <= 0 || box.H <= 0)
        {
            return false;
        }
        var type = plot.Elements().FirstOrDefault(e => e.Name.LocalName is "barChart" or "bar3DChart" or "lineChart" or "line3DChart"
            or "pieChart" or "pie3DChart" or "doughnutChart" or "areaChart" or "area3DChart" or "scatterChart");
        if (type is null)
        {
            return false;
        }
        var series = type.Elements(C + "ser").Select((s, i) => ReadSeries(s, i)).Where(s => s.Values.Count > 0).ToList();
        if (series.Count == 0)
        {
            return false;
        }
        // 图表内部按「磅」排版：用 EMU 当坐标时字号会是几十万，浏览器画不出这么大的字
        var w = box.W / 12700;
        var h = box.H / 12700;
        var title = chart!.Element(C + "autoTitleDeleted")?.Attribute("val")?.Value is "1" or "true"
            ? null
            : ChartTitle(chart.Element(C + "title"), series);
        var legendEl = chart.Element(C + "legend");
        var legend = legendEl is not null;
        // 图例默认在右边
        var legendRight = legend && (legendEl!.Element(C + "legendPos")?.Attribute("val")?.Value ?? "r") is "r" or "l" or "tr";
        // 图表文字默认 10 磅；图表自己设了字号（c:txPr）就用它的
        var chartSz = _pkg.Xml(part)?.Root?.Element(C + "txPr")?.Descendants(A + "defRPr").FirstOrDefault()?.Attribute("sz")?.Value;
        var fontSize = double.TryParse(chartSz, NumberStyles.Float, CultureInfo.InvariantCulture, out var csz) ? csz / 100 : 10;
        var textColor = _colors.Scheme("tx1").WithAlpha(0.75);

        var svg = new StringBuilder();
        svg.Append("<svg viewBox=\"0 0 ").Append(F(w)).Append(' ').Append(F(h)).Append("\" style=\"left:0;top:0;width:100%;height:100%\" font-family=\"")
            .Append(FontFamily(_theme.MinorLatin, _theme.MinorEa).Replace('"', '\'')).Append("\">");
        var top = h * 0.04;
        if (title is not null)
        {
            svg.Append(SvgText(w / 2, top + fontSize * 1.4, title, fontSize * 1.35, textColor, "middle", bold: false));
            top += fontSize * 2.4;
        }
        var bottom = h - (legend && !legendRight ? fontSize * 2.6 : fontSize * 0.6);
        var plotRight = w;
        if (legendRight)
        {
            var names = type.Name.LocalName is "pieChart" or "pie3DChart" or "doughnutChart" ? series[0].Categories : series.Select(s => s.Name).ToList();
            plotRight = w - (fontSize * 2.4 + names.Max(n => TextWidth(n, fontSize)));
        }
        var kind = type.Name.LocalName;
        if (kind is "pieChart" or "pie3DChart" or "doughnutChart")
        {
            var hole = kind == "doughnutChart" ? Num(type.Element(C + "holeSize"), "val", 50) / 100 : 0;
            var first = Num(type.Element(C + "firstSliceAng"), "val");
            PieChart(svg, series[0], plotRight, top, bottom, hole, first, fontSize, ShowLabels(type, series[0].El));
            if (legend)
            {
                Legend(svg, series[0].Categories.Select((c, i) => (c, series[0].PointColor(i))).ToList(), w, h, fontSize, textColor, legendRight, plotRight, top, bottom);
            }
        }
        else
        {
            var horizontal = type.Element(C + "barDir")?.Attribute("val")?.Value == "bar";
            var grouping = type.Element(C + "grouping")?.Attribute("val")?.Value ?? "clustered";
            AxisChart(svg, kind, series, plotRight, top, bottom, horizontal, grouping, fontSize, textColor, ShowLabels(type, series[0].El),
                Num(type.Element(C + "gapWidth"), "val", 150) / 100);
            if (legend)
            {
                Legend(svg, series.Select(s => (s.Name, s.Color)).ToList(), w, h, fontSize, textColor, legendRight, plotRight, top, bottom);
            }
        }
        svg.Append("</svg>");

        _html.Append("<div class=\"sp\" style=\"left:").Append(Q(box.X)).Append(";top:").Append(Q(box.Y))
            .Append(";width:").Append(Q(box.W)).Append(";height:").Append(Q(box.H)).Append("\">").Append(svg).Append("</div>");
        return true;
    }

    private sealed record Series(XElement El, string Name, List<string> Categories, List<double> Values, Rgba Color, Dictionary<int, Rgba> Points, Func<int, Rgba> Accent)
    {
        public Rgba PointColor(int i) => Points.TryGetValue(i, out var c) ? c : Accent(i);
    }

    private Series ReadSeries(XElement ser, int index)
    {
        var name = ser.Element(C + "tx")?.Descendants(C + "v").FirstOrDefault()?.Value ?? $"系列 {index + 1}";
        var cats = CachePoints(ser.Element(C + "cat"));
        var vals = CachePoints(ser.Element(C + "val") ?? ser.Element(C + "yVal"));
        var count = vals.Count == 0 ? 0 : vals.Keys.Max() + 1;
        var values = Enumerable.Range(0, count)
            .Select(i => vals.TryGetValue(i, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0)
            .ToList();
        var categories = Enumerable.Range(0, count).Select(i => cats.TryGetValue(i, out var cv) ? cv : (i + 1).ToString(CultureInfo.InvariantCulture)).ToList();
        Rgba Accent(int i) => _colors.Scheme($"accent{i % 6 + 1}");
        var spPr = ser.Element(C + "spPr");
        var color = (FillOf(spPr, null) as SolidFill)?.Color ?? LineColor(spPr?.Element(A + "ln") ?? new XElement("x"), null) ?? Accent(index);
        var points = new Dictionary<int, Rgba>();
        foreach (var dPt in ser.Elements(C + "dPt"))
        {
            if (FillOf(dPt.Element(C + "spPr"), null) is SolidFill pf)
            {
                points[(int)Num(dPt.Element(C + "idx"), "val")] = pf.Color;
            }
        }
        return new Series(ser, name, categories, values, color, points, Accent);
    }

    private static Dictionary<int, string> CachePoints(XElement? holder)
    {
        var map = new Dictionary<int, string>();
        var cache = holder?.Descendants().FirstOrDefault(e => e.Name.LocalName is "numCache" or "strCache" or "numLit" or "strLit");
        if (cache is null)
        {
            // 多级分类：取最里面一层
            cache = holder?.Descendants(C + "lvl").FirstOrDefault();
        }
        foreach (var pt in cache?.Elements(C + "pt") ?? Enumerable.Empty<XElement>())
        {
            map[(int)Num(pt, "idx")] = pt.Element(C + "v")?.Value ?? "";
        }
        return map;
    }

    private static string? ChartTitle(XElement? title, List<Series> series)
    {
        if (title is null)
        {
            // 没写标题、也没删自动标题：只有一个系列时 PowerPoint 拿系列名当标题
            return series.Count == 1 ? series[0].Name : null;
        }
        var text = string.Concat(title.Descendants(A + "t").Select(t => t.Value));
        if (text.Length == 0)
        {
            text = title.Descendants(C + "v").FirstOrDefault()?.Value ?? "";
        }
        // 只有一个系列、标题没写字时，PowerPoint 用系列名当标题
        return text.Length > 0 ? text : series.Count == 1 ? series[0].Name : null;
    }

    private static (bool Value, bool Percent) ShowLabels(XElement type, XElement ser)
    {
        var lbl = ser.Element(C + "dLbls") ?? type.Element(C + "dLbls");
        return (lbl?.Element(C + "showVal")?.Attribute("val")?.Value is "1" or "true",
            lbl?.Element(C + "showPercent")?.Attribute("val")?.Value is "1" or "true");
    }

    private void AxisChart(StringBuilder svg, string kind, List<Series> series, double w, double top, double bottom, bool horizontal,
        string grouping, double fs, Rgba textColor, (bool Value, bool Percent) labels, double gap)
    {
        var cats = series.Max(s => s.Values.Count);
        var stacked = grouping is "stacked" or "percentStacked";
        var percent = grouping == "percentStacked";
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (var i = 0; i < cats; i++)
        {
            if (stacked)
            {
                var pos = series.Sum(s => Math.Max(0, s.Values.ElementAtOrDefault(i)));
                var neg = series.Sum(s => Math.Min(0, s.Values.ElementAtOrDefault(i)));
                max = Math.Max(max, percent ? (pos > 0 ? 1 : 0) : pos);
                min = Math.Min(min, percent ? (neg < 0 ? -1 : 0) : neg);
            }
            else
            {
                foreach (var s in series)
                {
                    max = Math.Max(max, s.Values.ElementAtOrDefault(i));
                    min = Math.Min(min, s.Values.ElementAtOrDefault(i));
                }
            }
        }
        if (double.IsInfinity(min) || double.IsInfinity(max))
        {
            (min, max) = (0, 1);
        }
        // 和 Excel 一样：数值都挤在一个窄范围里（最小值超过最大值的 5/6）时，坐标轴不从 0 开始；否则从 0 开始
        if (!stacked && min > 0 && min > max * 5 / 6)
        {
            min = Math.Max(0, min - (max - min) / 2);
        }
        else
        {
            min = Math.Min(min, 0);
            max = Math.Max(max, 0);
        }
        // 最大值正好压在刻度线上时，Excel 会再往上留一格
        max += (max - min) * 0.05;
        var (lo, hi, step) = NiceScale(min, max);
        var left = fs * 1.2 + Math.Max(TextWidth(FormatNumber(hi), fs), TextWidth(FormatNumber(lo), fs));
        if (horizontal)
        {
            left = fs * 1.2 + series[0].Categories.Select(c => TextWidth(c, fs)).DefaultIfEmpty(fs).Max();
        }
        var right = w - fs;
        var plotBottom = bottom - fs * 1.8;
        var grid = _colors.Scheme("tx1").WithAlpha(0.15);

        // 数值轴网格线和刻度
        for (var v = lo; v <= hi + step / 2; v += step)
        {
            var t = (v - lo) / (hi - lo);
            var label = percent ? $"{v * 100:0}%" : FormatNumber(v);
            if (horizontal)
            {
                var x = left + t * (right - left);
                svg.Append(SvgLine(x, top, x, plotBottom, grid, fs * 0.06));
                svg.Append(SvgText(x, plotBottom + fs * 1.3, label, fs, textColor, "middle"));
            }
            else
            {
                var y = plotBottom - t * (plotBottom - top);
                svg.Append(SvgLine(left, y, right, y, grid, fs * 0.06));
                svg.Append(SvgText(left - fs * 0.4, y + fs * 0.35, label, fs, textColor, "end"));
            }
        }
        double Pos(double v) => (v - lo) / (hi - lo);
        var slotLen = (horizontal ? plotBottom - top : right - left) / Math.Max(cats, 1);

        // 分类标签
        for (var i = 0; i < cats; i++)
        {
            var label = series[0].Categories.ElementAtOrDefault(i) ?? "";
            if (horizontal)
            {
                var y = top + slotLen * (i + 0.5);
                svg.Append(SvgText(left - fs * 0.4, y + fs * 0.35, label, fs, textColor, "end"));
            }
            else
            {
                var x = left + slotLen * (i + 0.5);
                svg.Append(SvgText(x, plotBottom + fs * 1.3, label, fs, textColor, "middle"));
            }
        }

        if (kind is "barChart" or "bar3DChart")
        {
            // gapWidth 是「间隔 = 一根柱子宽度的百分之几」
            var barLen = slotLen / ((stacked ? 1 : series.Count) + gap);
            var group = barLen * (stacked ? 1 : series.Count);
            for (var i = 0; i < cats; i++)
            {
                double posAcc = 0, negAcc = 0;
                var total = percent ? series.Sum(s => Math.Abs(s.Values.ElementAtOrDefault(i))) : 1;
                for (var si = 0; si < series.Count; si++)
                {
                    var v = series[si].Values.ElementAtOrDefault(i);
                    if (percent && total > 0)
                    {
                        v /= total;
                    }
                    double from, to;
                    if (stacked)
                    {
                        from = v >= 0 ? posAcc : negAcc;
                        to = from + v;
                        if (v >= 0) posAcc = to;
                        else negAcc = to;
                    }
                    else
                    {
                        from = 0;
                        to = v;
                    }
                    var offset = slotLen * i + (slotLen - group) / 2 + (stacked ? 0 : barLen * si);
                    var color = series[si].Points.Count > 0 ? series[si].PointColor(i) : series[si].Color;
                    double a = Pos(Math.Min(from, to)), b = Pos(Math.Max(from, to));
                    if (horizontal)
                    {
                        var x0 = left + a * (right - left);
                        var x1 = left + b * (right - left);
                        var y0 = top + offset;
                        svg.Append(SvgRect(x0, y0, x1 - x0, barLen, color));
                        if (labels.Value && !stacked)
                        {
                            svg.Append(SvgText(x1 + fs * 0.3, y0 + barLen / 2 + fs * 0.35, FormatNumber(series[si].Values.ElementAtOrDefault(i)), fs * 0.9, textColor, "start"));
                        }
                    }
                    else
                    {
                        var y0 = plotBottom - b * (plotBottom - top);
                        var y1 = plotBottom - a * (plotBottom - top);
                        var x0 = left + offset;
                        svg.Append(SvgRect(x0, y0, barLen, y1 - y0, color));
                        if (labels.Value && !stacked)
                        {
                            svg.Append(SvgText(x0 + barLen / 2, y0 - fs * 0.3, FormatNumber(series[si].Values.ElementAtOrDefault(i)), fs * 0.9, textColor, "middle"));
                        }
                    }
                }
            }
        }
        else
        {
            // 折线 / 面积 / 散点（按分类等距摆放）
            var area = kind is "areaChart" or "area3DChart";
            var acc = new double[cats];
            foreach (var s in series)
            {
                var pts = new List<(double X, double Y)>();
                for (var i = 0; i < s.Values.Count; i++)
                {
                    var v = s.Values[i] + (stacked ? acc[i] : 0);
                    if (stacked)
                    {
                        acc[i] = v;
                    }
                    pts.Add((left + slotLen * (i + 0.5), plotBottom - Pos(v) * (plotBottom - top)));
                }
                var d = string.Join(" ", pts.Select((p, i) => (i == 0 ? "M" : "L") + F(p.X) + " " + F(p.Y)));
                if (area && pts.Count > 0)
                {
                    var baseY = plotBottom - Pos(0) * (plotBottom - top);
                    svg.Append("<path d=\"").Append(d).Append(" L").Append(F(pts[^1].X)).Append(' ').Append(F(baseY)).Append(" L").Append(F(pts[0].X))
                        .Append(' ').Append(F(baseY)).Append(" Z\" fill=\"").Append(s.Color.Hex).Append("\" fill-opacity=\"0.85\"/>");
                }
                else
                {
                    svg.Append("<path d=\"").Append(d).Append("\" fill=\"none\" stroke=\"").Append(s.Color.Hex).Append("\" stroke-width=\"")
                        .Append(F(fs * 0.22)).Append("\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>");
                    foreach (var p in pts)
                    {
                        svg.Append("<circle cx=\"").Append(F(p.X)).Append("\" cy=\"").Append(F(p.Y)).Append("\" r=\"").Append(F(fs * 0.28))
                            .Append("\" fill=\"").Append(s.Color.Hex).Append("\"/>");
                    }
                }
                if (labels.Value)
                {
                    for (var i = 0; i < pts.Count; i++)
                    {
                        svg.Append(SvgText(pts[i].X, pts[i].Y - fs * 0.6, FormatNumber(s.Values[i]), fs * 0.9, textColor, "middle"));
                    }
                }
            }
        }
        // 坐标轴线
        var axis = _colors.Scheme("tx1").WithAlpha(0.35);
        if (horizontal)
        {
            svg.Append(SvgLine(left + Pos(0) * (right - left), top, left + Pos(0) * (right - left), plotBottom, axis, fs * 0.08));
        }
        else
        {
            var y0 = plotBottom - Pos(0) * (plotBottom - top);
            svg.Append(SvgLine(left, y0, right, y0, axis, fs * 0.08));
        }
    }

    private void PieChart(StringBuilder svg, Series s, double w, double top, double bottom, double hole, double firstAngle, double fs,
        (bool Value, bool Percent) labels)
    {
        var total = s.Values.Where(v => v > 0).Sum();
        if (total <= 0)
        {
            return;
        }
        var r = Math.Min(w * 0.9, bottom - top) / 2;
        var cx = w / 2;
        var cy = (top + bottom) / 2;
        var angle = (firstAngle - 90) * Math.PI / 180;
        for (var i = 0; i < s.Values.Count; i++)
        {
            var v = s.Values[i];
            if (v <= 0)
            {
                continue;
            }
            var sweep = v / total * Math.PI * 2;
            var end = angle + sweep;
            var color = s.PointColor(i);
            if (sweep >= Math.PI * 2 - 1e-6)
            {
                svg.Append("<circle cx=\"").Append(F(cx)).Append("\" cy=\"").Append(F(cy)).Append("\" r=\"").Append(F(r)).Append("\" fill=\"").Append(color.Hex).Append("\"/>");
            }
            else
            {
                var large = sweep > Math.PI ? 1 : 0;
                svg.Append("<path d=\"M").Append(F(cx)).Append(' ').Append(F(cy))
                    .Append(" L").Append(F(cx + r * Math.Cos(angle))).Append(' ').Append(F(cy + r * Math.Sin(angle)))
                    .Append(" A").Append(F(r)).Append(' ').Append(F(r)).Append(" 0 ").Append(large).Append(" 1 ")
                    .Append(F(cx + r * Math.Cos(end))).Append(' ').Append(F(cy + r * Math.Sin(end)))
                    .Append(" Z\" fill=\"").Append(color.Hex).Append("\" stroke=\"#fff\" stroke-width=\"").Append(F(fs * 0.08)).Append("\"/>");
            }
            if (labels.Value || labels.Percent)
            {
                var mid = angle + sweep / 2;
                var lr = hole > 0 ? r * (1 + hole) / 2 : r * 0.65;
                var text = labels.Percent ? $"{v / total * 100:0}%" : FormatNumber(v);
                svg.Append(SvgText(cx + lr * Math.Cos(mid), cy + lr * Math.Sin(mid) + fs * 0.35, text, fs, Rgba.White, "middle", bold: true));
            }
            angle = end;
        }
        if (hole > 0)
        {
            svg.Append("<circle cx=\"").Append(F(cx)).Append("\" cy=\"").Append(F(cy)).Append("\" r=\"").Append(F(r * hole)).Append("\" fill=\"#fff\"/>");
        }
    }

    /// <summary>估算文字宽度（汉字一个字宽，西文约半个）。</summary>
    private static double TextWidth(string text, double fs) => Math.Max(1, text.Sum(ch => ch > 0x2E80 ? 1.0 : 0.55)) * fs;

    private static void Legend(StringBuilder svg, List<(string Name, Rgba Color)> items, double w, double h, double fs, Rgba textColor,
        bool right, double plotRight, double top, double bottom)
    {
        if (items.Count == 0)
        {
            return;
        }
        if (right)
        {
            var lx = plotRight + fs * 1.2;
            var ly = (top + bottom) / 2 - items.Count * fs * 1.5 / 2 + fs;
            foreach (var (name, color) in items)
            {
                svg.Append(SvgRect(lx, ly - fs * 0.75, fs * 0.9, fs * 0.9, color));
                svg.Append(SvgText(lx + fs * 1.3, ly, name, fs, textColor, "start"));
                ly += fs * 1.5;
            }
            return;
        }
        var widths = items.Select(i => fs * 1.6 + TextWidth(i.Name, fs) + fs).ToList();
        var total = widths.Sum();
        var x = Math.Max(fs, (w - total) / 2);
        var y = h - fs * 1.2;
        for (var i = 0; i < items.Count; i++)
        {
            svg.Append(SvgRect(x, y - fs * 0.75, fs * 0.9, fs * 0.9, items[i].Color));
            svg.Append(SvgText(x + fs * 1.3, y, items[i].Name, fs, textColor, "start"));
            x += widths[i];
        }
    }

    private static (double Lo, double Hi, double Step) NiceScale(double min, double max)
    {
        if (max <= min)
        {
            max = min + 1;
        }
        var range = max - min;
        var rough = range / 5;
        var mag = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        var norm = rough / mag;
        var step = (norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 2.5 ? 2.5 : norm <= 5 ? 5 : 10) * mag;
        var lo = Math.Floor(min / step) * step;
        var hi = Math.Ceiling(max / step) * step;
        if (hi <= lo)
        {
            hi = lo + step;
        }
        return (lo, hi, step);
    }

    private static string FormatNumber(double v) =>
        Math.Abs(v - Math.Round(v)) < 1e-9 ? Math.Round(v).ToString("#,0", CultureInfo.InvariantCulture) : v.ToString("#,0.##", CultureInfo.InvariantCulture);

    private static string SvgText(double x, double y, string text, double size, Rgba color, string anchor, bool bold = false) =>
        $"<text x=\"{F(x)}\" y=\"{F(y)}\" font-size=\"{F(size)}\" fill=\"{color.Hex}\" fill-opacity=\"{color.Opacity}\" text-anchor=\"{anchor}\"" +
        (bold ? " font-weight=\"700\"" : "") + $">{Esc(text)}</text>";

    private static string SvgRect(double x, double y, double w, double h, Rgba color) =>
        $"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(Math.Max(w, 0))}\" height=\"{F(Math.Max(h, 0))}\" fill=\"{color.Hex}\"/>";

    private static string SvgLine(double x1, double y1, double x2, double y2, Rgba color, double width) =>
        $"<line x1=\"{F(x1)}\" y1=\"{F(y1)}\" x2=\"{F(x2)}\" y2=\"{F(y2)}\" stroke=\"{color.Hex}\" stroke-opacity=\"{color.Opacity}\" stroke-width=\"{F(width)}\"/>";
}
