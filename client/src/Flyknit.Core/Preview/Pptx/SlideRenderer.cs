using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;

namespace Flyknit.Core.Preview.Pptx;

/// <summary>画一页幻灯片。母版 → 版式 → 本页逐层叠：背景取最近一层有的，形状按 母版、版式、本页 的顺序画。</summary>
internal sealed partial class SlideRenderer
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = DrawingTheme.A;
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly XNamespace Dsp = "http://schemas.microsoft.com/office/drawing/2008/diagram";
    private static readonly XNamespace Dgm = "http://schemas.openxmlformats.org/drawingml/2006/diagram";
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    public const string Css =
        "html,body{margin:0;padding:0;background:transparent;overflow:hidden}" +
        ".slide{position:relative;width:100vw;container-type:inline-size;overflow:hidden;color:#000;" +
        "font-family:Calibri,'Microsoft YaHei','PingFang SC','Noto Sans CJK SC',sans-serif;-webkit-font-smoothing:antialiased}" +
        ".sp{position:absolute}" +
        ".sp>svg{position:absolute;overflow:visible}" +
        ".tx{position:absolute;display:flex;flex-direction:column;box-sizing:border-box;white-space:pre-wrap;overflow-wrap:break-word}" +
        ".tx p,.tb p{margin:0}" +
        ".bu{display:inline-block;white-space:pre}" +
        ".grp{position:absolute;left:0;top:0;width:100%;height:100%}" +
        "table.tb{position:absolute;border-collapse:collapse;table-layout:fixed;border-spacing:0}" +
        ".tb td{box-sizing:border-box;overflow:hidden;white-space:pre-wrap;overflow-wrap:break-word}" +
        ".ph{position:absolute;display:flex;align-items:center;justify-content:center;box-sizing:border-box;" +
        "border:1px dashed #b8c0cc;background:#f3f5f8;color:#7a8494;font-size:1.4cqw;text-align:center}";

    private readonly DeckShared _deck;
    private readonly OoxmlPackage _pkg;
    private readonly string _part;
    private readonly int _number;
    private readonly double _w;
    private readonly StringBuilder _html = new();
    private int _ids;

    private readonly XElement? _slide;
    private readonly string? _layoutPart;
    private readonly XElement? _layout;
    private readonly string? _masterPart;
    private readonly XElement? _master;
    private readonly ColorResolver _colors;
    private readonly DrawingTheme _theme;

    /// <summary>当前正在画的形状属于哪个部件（图片、图表的 r:id 要在它的关系里找）。</summary>
    private string _relPart;

    public SlideRenderer(DeckShared deck, string part, int number)
    {
        _deck = deck;
        _pkg = deck.Pkg;
        _part = part;
        _relPart = part;
        _number = number;
        _w = deck.W;
        _slide = _pkg.Xml(part)?.Root;
        _layoutPart = _pkg.TargetOfType(part, "slideLayout");
        _layout = _pkg.Xml(_layoutPart)?.Root;
        _masterPart = _layoutPart is null ? null : _pkg.TargetOfType(_layoutPart, "slideMaster");
        _master = _pkg.Xml(_masterPart)?.Root;
        var themePart = _masterPart is null ? null : _pkg.TargetOfType(_masterPart, "theme");
        _theme = themePart is null
            ? new DrawingTheme()
            : deck.Themes.TryGetValue(themePart, out var t) ? t : deck.Themes[themePart] = DrawingTheme.Load(_pkg.Xml(themePart));
        var map = ColorResolver.ReadMap(_master?.Element(P + "clrMap"));
        // 版式、本页可以改映射（比如深色版式把 bg1 映射成 dk1）
        foreach (var root in new[] { _layout, _slide })
        {
            if (root?.Element(P + "clrMapOvr")?.Element(A + "overrideClrMapping") is { } ov)
            {
                map = ColorResolver.ReadMap(ov, map);
            }
        }
        _colors = new ColorResolver(_theme, map);
    }

    public PptxSlide Render()
    {
        var lines = new List<string>();
        var title = "";
        var hidden = _slide?.Attribute("show")?.Value is "0" or "false";
        try
        {
            if (_slide is null)
            {
                throw new InvalidDataException("这一页的内容读不出来");
            }
            _html.Append("<!doctype html><html><head><meta charset=\"utf-8\">")
                .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'\">")
                .Append("<style>").Append(Css).Append("</style></head><body>")
                .Append("<div class=\"slide\" style=\"aspect-ratio:").Append(F(_deck.W)).Append('/').Append(F(_deck.H))
                .Append(";font-family:").Append(FontFamily(_theme.MinorLatin, _theme.MinorEa))
                .Append(";background:").Append(BackgroundCss()).Append("\">");

            // 母版、版式上的非占位符形状（logo、色块、页脚线），本页 / 版式可以关掉
            var showMaster = _slide.Attribute("showMasterSp")?.Value is not ("0" or "false")
                             && _layout?.Attribute("showMasterSp")?.Value is not ("0" or "false");
            var showLayout = _slide.Attribute("showMasterSp")?.Value is not ("0" or "false");
            if (showMaster && _master is not null && _masterPart is not null)
            {
                Tree(Sp(_master), _masterPart, Xf.Identity, decorationsOnly: true);
            }
            if (showLayout && _layout is not null && _layoutPart is not null)
            {
                Tree(Sp(_layout), _layoutPart, Xf.Identity, decorationsOnly: true);
            }
            Tree(Sp(_slide), _part, Xf.Identity, decorationsOnly: false);
            _html.Append("</div></body></html>");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _html.Clear();
            _html.Append("<!doctype html><html><head><meta charset=\"utf-8\">")
                .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">")
                .Append("<style>").Append(Css).Append("</style></head><body>")
                .Append("<div class=\"slide\" style=\"aspect-ratio:").Append(F(_deck.W)).Append('/').Append(F(_deck.H)).Append(";background:#fff\">")
                .Append("<div class=\"ph\" style=\"inset:4cqw\">这一页没能画出来，请用 PowerPoint / WPS 打开查看</div></div></body></html>");
        }

        if (_slide is not null)
        {
            foreach (var sp in _slide.Descendants().Where(e => e.Name.LocalName is "sp" or "graphicFrame"))
            {
                var text = string.Join(" ", sp.Descendants(A + "p")
                    .Select(p => string.Concat(p.Descendants(A + "t").Select(t => t.Value)).Trim())
                    .Where(t => t.Length > 0));
                if (text.Length == 0)
                {
                    continue;
                }
                lines.Add(text);
                if (title.Length == 0 && PhType(sp) is "title" or "ctrTitle")
                {
                    title = text;
                }
            }
        }
        if (lines.Count == 0 && _slide is not null)
        {
            // 不按规范放形状的文件（文字直接挂在页面下）：至少把字取出来，供搜索、对比和「备注」区
            lines.AddRange(_slide.Descendants(A + "p")
                .Select(p => string.Concat(p.Descendants(A + "t").Select(t => t.Value)).Trim())
                .Where(t => t.Length > 0));
        }
        if (title.Length == 0)
        {
            title = lines.FirstOrDefault() ?? "";
        }
        return new PptxSlide(_number, title, string.Join("\n", lines), Notes(), hidden, _html.ToString());
    }

    public static int NumberIn(string name)
    {
        var digits = new string(name.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var n) ? n : int.MaxValue;
    }

    private static XElement? Sp(XElement root) => root.Element(P + "cSld")?.Element(P + "spTree");

    // ---------------- 背景 ----------------

    private string BackgroundCss()
    {
        foreach (var root in new[] { _slide, _layout, _master })
        {
            var bg = root?.Element(P + "cSld")?.Element(P + "bg");
            if (bg is null)
            {
                continue;
            }
            var part = root == _slide ? _part : root == _layout ? _layoutPart! : _masterPart!;
            var saved = _relPart;
            _relPart = part;
            try
            {
                Fill? fill = null;
                if (bg.Element(P + "bgPr") is { } bgPr)
                {
                    fill = FillOf(bgPr, null);
                }
                else if (bg.Element(P + "bgRef") is { } bgRef)
                {
                    fill = StyleFill(bgRef);
                }
                if (fill is not null)
                {
                    return FillCss(fill);
                }
            }
            finally
            {
                _relPart = saved;
            }
        }
        return "#fff";
    }

    private static string FillCss(Fill fill) => fill switch
    {
        SolidFill s => s.Color.Css,
        GradFill g when g.Stops.Count > 0 => g.Radial
            ? $"radial-gradient(circle,{Stops(g)})"
            : $"linear-gradient({F(g.Angle + 90)}deg,{Stops(g)})",
        ImageFill i => $"url(\"{i.Uri}\") center/100% 100% no-repeat",
        _ => "#fff",
    };

    private static string Stops(GradFill g) =>
        string.Join(",", g.Stops.Select(s => $"{s.Color.Css} {F(s.Pos * 100)}%"));

    // ---------------- 形状树 ----------------

    /// <summary>decorationsOnly：母版 / 版式上只画装饰（占位符是给本页用的模板，本身不显示）。</summary>
    private void Tree(XElement? tree, string part, Xf xf, bool decorationsOnly, Fill? groupFill = null)
    {
        if (tree is null)
        {
            return;
        }
        var saved = _relPart;
        _relPart = part;
        try
        {
            foreach (var child in tree.Elements())
            {
                Element(child, xf, decorationsOnly, groupFill);
            }
        }
        finally
        {
            _relPart = saved;
        }
    }

    private void Element(XElement e, Xf xf, bool decorationsOnly, Fill? groupFill)
    {
        if (e.Name == Mc + "AlternateContent")
        {
            // 兼容块：新格式写在 Choice 里，Fallback 是给老版本看的等价内容，老内容我们都认得
            var pick = e.Element(Mc + "Fallback") ?? e.Element(Mc + "Choice");
            if (pick is not null)
            {
                foreach (var c in pick.Elements())
                {
                    Element(c, xf, decorationsOnly, groupFill);
                }
            }
            return;
        }
        if (decorationsOnly && Ph(e) is not null)
        {
            return;
        }
        try
        {
            switch (e.Name.LocalName)
            {
                case "sp":
                    Shape(e, xf, groupFill, connector: false);
                    break;
                case "cxnSp":
                    Shape(e, xf, groupFill, connector: true);
                    break;
                case "pic":
                    Picture(e, xf, groupFill);
                    break;
                case "grpSp":
                    Group(e, xf, decorationsOnly);
                    break;
                case "graphicFrame":
                    GraphicFrame(e, xf);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 一个形状坏了不影响整页
        }
    }

    private void Group(XElement grp, Xf xf, bool decorationsOnly)
    {
        var spPr = Child(grp, "grpSpPr");
        var x = spPr?.Element(A + "xfrm");
        var inner = xf;
        if (x is not null)
        {
            var off = x.Element(A + "off");
            var ext = x.Element(A + "ext");
            var chOff = x.Element(A + "chOff");
            var chExt = x.Element(A + "chExt");
            var kx = Num(chExt, "cx") > 0 ? Num(ext, "cx") / Num(chExt, "cx") : 1;
            var ky = Num(chExt, "cy") > 0 ? Num(ext, "cy") / Num(chExt, "cy") : 1;
            inner = new Xf(
                xf.Sx * kx,
                xf.Sy * ky,
                xf.Ox + xf.Sx * (Num(off, "x") - Num(chOff, "x") * kx),
                xf.Oy + xf.Sy * (Num(off, "y") - Num(chOff, "y") * ky));
        }
        var rot = Num(x, "rot") / 60000;
        var flipH = Bool(x, "flipH");
        var flipV = Bool(x, "flipV");
        var wrap = Math.Abs(rot) > 0.01 || flipH || flipV;
        if (wrap)
        {
            var b = xf.Box(x!);
            _html.Append("<div class=\"grp\" style=\"transform-origin:").Append(Q(b.X + b.W / 2)).Append(' ').Append(Q(b.Y + b.H / 2))
                .Append(";transform:").Append(Transform(rot, flipH, flipV)).Append("\">");
        }
        var fill = FillOf(spPr, null);
        foreach (var child in grp.Elements())
        {
            Element(child, inner, decorationsOnly, fill);
        }
        if (wrap)
        {
            _html.Append("</div>");
        }
    }

    // ---------------- 普通形状 ----------------

    private void Shape(XElement sp, Xf xf, Fill? groupFill, bool connector)
    {
        var ph = Ph(sp);
        var (layoutPh, masterPh) = Inherited(ph);
        var spPr = Child(sp, "spPr");
        var xfrm = spPr?.Element(A + "xfrm") ?? Child(layoutPh, "spPr")?.Element(A + "xfrm") ?? Child(masterPh, "spPr")?.Element(A + "xfrm");
        if (xfrm is null)
        {
            return;
        }
        var box = xf.Box(xfrm);
        var style = Child(sp, "style");

        var geomSource = spPr?.Element(A + "prstGeom") is not null || spPr?.Element(A + "custGeom") is not null
            ? spPr
            : Child(layoutPh, "spPr") ?? Child(masterPh, "spPr");
        var prst = geomSource?.Element(A + "prstGeom")?.Attribute("prst")?.Value ?? "rect";
        var isLine = connector || ShapeGeometry.IsLine(prst);

        var fill = isLine ? null : FillOf(spPr, groupFill) ?? FillOf(Child(layoutPh, "spPr"), groupFill) ?? FillOf(Child(masterPh, "spPr"), groupFill);
        if (fill is null && !isLine && style?.Element(A + "fillRef") is { } fillRef)
        {
            fill = StyleFill(fillRef);
        }
        var line = LineOf(spPr?.Element(A + "ln") ?? Child(layoutPh, "spPr")?.Element(A + "ln") ?? Child(masterPh, "spPr")?.Element(A + "ln"), style?.Element(A + "lnRef"));

        OpenBox(box);
        Geometry(geomSource, prst, box, fill, line);

        var txBody = Child(sp, "txBody");
        if (!connector && txBody is not null && HasText(txBody))
        {
            var (il, it, ir, ib) = ShapeGeometry.TextInsets(prst, box.W, box.H, geomSource?.Element(A + "prstGeom")?.Element(A + "avLst"));
            var text = new Box(il, it, Math.Max(box.W - il - ir, 0), Math.Max(box.H - it - ib, 0), 0, false, false);
            if (sp.Element(Dsp + "txXfrm") is { } txXfrm)
            {
                // SmartArt 里文字框和形状框不一定重合
                var tb = xf.Box(txXfrm);
                text = new Box(tb.X - box.X, tb.Y - box.Y, tb.W, tb.H, 0, false, false);
            }
            var scope = TextScope.ForShape(this, sp, ph, layoutPh, masterPh, style);
            TextBox(txBody, scope, text, Child(layoutPh, "txBody"), Child(masterPh, "txBody"));
        }
        _html.Append("</div>");
    }

    private void Picture(XElement pic, Xf xf, Fill? groupFill)
    {
        var ph = Ph(pic);
        var (layoutPh, masterPh) = Inherited(ph);
        var spPr = Child(pic, "spPr");
        var xfrm = spPr?.Element(A + "xfrm") ?? Child(layoutPh, "spPr")?.Element(A + "xfrm") ?? Child(masterPh, "spPr")?.Element(A + "xfrm");
        if (xfrm is null)
        {
            return;
        }
        var box = xf.Box(xfrm);
        var prst = spPr?.Element(A + "prstGeom")?.Attribute("prst")?.Value ?? "rect";
        var blipFill = Child(pic, "blipFill");
        Fill fill = ImageOf(blipFill) ?? (Fill)new MissingImage();
        var line = LineOf(spPr?.Element(A + "ln"), Child(pic, "style")?.Element(A + "lnRef"));
        OpenBox(box);
        Geometry(spPr, prst, box, fill, line);
        _html.Append("</div>");
    }

    private void OpenBox(Box box)
    {
        _html.Append("<div class=\"sp\" style=\"left:").Append(Q(box.X)).Append(";top:").Append(Q(box.Y))
            .Append(";width:").Append(Q(box.W)).Append(";height:").Append(Q(box.H));
        if (Math.Abs(box.Rot) > 0.01)
        {
            _html.Append(";transform:rotate(").Append(F(box.Rot)).Append("deg)");
        }
        _html.Append("\">");
    }

    /// <summary>形状轮廓：一律画成 SVG（预设形状、自由形状、线条、图片裁成形状都走这一条）。</summary>
    private void Geometry(XElement? spPr, string prst, Box box, Fill? fill, Line? line)
    {
        var hasFill = fill is not null and not NoFill;
        var hasLine = line is { Color: not null } && line.Width > 0;
        if (!hasFill && !hasLine)
        {
            return;
        }
        double w = Math.Max(box.W, 1), h = Math.Max(box.H, 1);
        var paths = new List<(string D, bool Fill, bool Stroke)>();
        if (spPr?.Element(A + "custGeom") is { } cust)
        {
            paths.AddRange(ShapeGeometry.Custom(cust, w, h));
        }
        if (paths.Count == 0)
        {
            paths.Add((ShapeGeometry.Preset(prst, w, h, spPr?.Element(A + "prstGeom")?.Element(A + "avLst")), true, true));
        }

        // SVG 框往外留一圈，横线 / 竖线（高或宽为 0）和描边、箭头才不会被裁掉
        var pad = Math.Max(line?.Width ?? 0, 12700) * 4;
        _html.Append("<svg viewBox=\"").Append(F(-pad)).Append(' ').Append(F(-pad)).Append(' ').Append(F(w + 2 * pad)).Append(' ').Append(F(h + 2 * pad))
            .Append("\" preserveAspectRatio=\"none\" style=\"left:").Append(Q(-pad)).Append(";top:").Append(Q(-pad))
            .Append(";width:").Append(Q(w + 2 * pad)).Append(";height:").Append(Q(h + 2 * pad));
        if (box.FlipH || box.FlipV)
        {
            _html.Append(";transform:scale(").Append(box.FlipH ? "-1" : "1").Append(',').Append(box.FlipV ? "-1" : "1").Append(')');
        }
        _html.Append("\">");

        var defs = new StringBuilder();
        string fillAttr = "none";
        var fillOpacity = "1";
        if (fill is SolidFill sf)
        {
            fillAttr = sf.Color.Hex;
            fillOpacity = sf.Color.Opacity;
        }
        else if (fill is GradFill gf && gf.Stops.Count > 0)
        {
            var id = "g" + ++_ids;
            if (gf.Radial)
            {
                defs.Append("<radialGradient id=\"").Append(id).Append("\" cx=\"0.5\" cy=\"0.5\" r=\"0.7\">");
            }
            else
            {
                var rad = gf.Angle * Math.PI / 180;
                double dx = Math.Cos(rad) / 2, dy = Math.Sin(rad) / 2;
                defs.Append("<linearGradient id=\"").Append(id).Append("\" x1=\"").Append(F(0.5 - dx, 3)).Append("\" y1=\"").Append(F(0.5 - dy, 3))
                    .Append("\" x2=\"").Append(F(0.5 + dx, 3)).Append("\" y2=\"").Append(F(0.5 + dy, 3)).Append("\">");
            }
            foreach (var s in gf.Stops)
            {
                defs.Append("<stop offset=\"").Append(F(s.Pos, 3)).Append("\" stop-color=\"").Append(s.Color.Hex)
                    .Append("\" stop-opacity=\"").Append(s.Color.Opacity).Append("\"/>");
            }
            defs.Append(gf.Radial ? "</radialGradient>" : "</linearGradient>");
            fillAttr = $"url(#{id})";
        }
        else if (fill is MissingImage)
        {
            fillAttr = "#eef1f5";
        }

        string? markerStart = null, markerEnd = null;
        if (hasLine && line!.Head is { } head)
        {
            markerStart = Marker(defs, head, line, start: true);
        }
        if (hasLine && line!.Tail is { } tail)
        {
            markerEnd = Marker(defs, tail, line, start: false);
        }
        if (defs.Length > 0)
        {
            _html.Append("<defs>").Append(defs).Append("</defs>");
        }

        if (fill is ImageFill img)
        {
            // 图片按形状裁剪；srcRect 是在原图上裁掉的比例
            var clip = "c" + ++_ids;
            _html.Append("<clipPath id=\"").Append(clip).Append("\">");
            foreach (var p in paths)
            {
                _html.Append("<path d=\"").Append(p.D).Append("\"/>");
            }
            _html.Append("</clipPath>");
            var iw = w / Math.Max(0.01, 1 - img.L - img.R);
            var ih = h / Math.Max(0.01, 1 - img.T - img.B);
            _html.Append("<image href=\"").Append(img.Uri).Append("\" x=\"").Append(F(-img.L * iw)).Append("\" y=\"").Append(F(-img.T * ih))
                .Append("\" width=\"").Append(F(iw)).Append("\" height=\"").Append(F(ih))
                .Append("\" preserveAspectRatio=\"none\" clip-path=\"url(#").Append(clip).Append(")\"");
            if (img.Alpha < 0.999)
            {
                _html.Append(" opacity=\"").Append(F(img.Alpha, 3)).Append('"');
            }
            _html.Append("/>");
            fillAttr = "none";
        }

        foreach (var p in paths)
        {
            _html.Append("<path d=\"").Append(p.D).Append("\" fill=\"").Append(p.Fill ? fillAttr : "none").Append('"');
            if (p.Fill && fillAttr != "none" && fillOpacity != "1")
            {
                _html.Append(" fill-opacity=\"").Append(fillOpacity).Append('"');
            }
            if (hasLine && p.Stroke)
            {
                _html.Append(" stroke=\"").Append(line!.Color!.Value.Hex).Append("\" stroke-width=\"").Append(F(line.Width)).Append('"');
                if (line.Color.Value.A < 0.999)
                {
                    _html.Append(" stroke-opacity=\"").Append(line.Color.Value.Opacity).Append('"');
                }
                if (line.Dash is { } dash)
                {
                    _html.Append(" stroke-dasharray=\"").Append(dash).Append('"');
                }
                _html.Append(" stroke-linejoin=\"round\"");
                if (markerStart is not null)
                {
                    _html.Append(" marker-start=\"url(#").Append(markerStart).Append(")\"");
                }
                if (markerEnd is not null)
                {
                    _html.Append(" marker-end=\"url(#").Append(markerEnd).Append(")\"");
                }
            }
            _html.Append("/>");
        }
        _html.Append("</svg>");
    }

    private string Marker(StringBuilder defs, string type, Line line, bool start)
    {
        var id = "m" + ++_ids;
        var color = line.Color!.Value.Hex;
        // 箭头按线宽的倍数画（PowerPoint 默认中号箭头大约是线宽的 3 倍）
        defs.Append("<marker id=\"").Append(id).Append("\" viewBox=\"0 0 10 10\" refX=\"").Append(type == "oval" ? "5" : start ? "0" : "10")
            .Append("\" refY=\"5\" markerUnits=\"strokeWidth\" markerWidth=\"3.5\" markerHeight=\"3.5\" orient=\"auto-start-reverse\">");
        defs.Append(type switch
        {
            "oval" => $"<circle cx=\"5\" cy=\"5\" r=\"5\" fill=\"{color}\"/>",
            "diamond" => $"<path d=\"M0 5 L5 0 L10 5 L5 10 Z\" fill=\"{color}\"/>",
            "arrow" => $"<path d=\"M0 0 L10 5 L0 10\" fill=\"none\" stroke=\"{color}\" stroke-width=\"1.5\"/>",
            _ => $"<path d=\"M0 0 L10 5 L0 10 Z\" fill=\"{color}\"/>",
        });
        defs.Append("</marker>");
        return id;
    }

    // ---------------- 填充 / 线条 ----------------

    private abstract record Fill;
    private sealed record NoFill : Fill;
    private sealed record SolidFill(Rgba Color) : Fill;
    private sealed record GradFill(List<(double Pos, Rgba Color)> Stops, double Angle, bool Radial) : Fill;
    private sealed record ImageFill(string Uri, double L, double T, double R, double B, double Alpha) : Fill;
    private sealed record MissingImage : Fill;

    private sealed record Line(Rgba? Color, double Width, string? Dash, string? Head, string? Tail);

    /// <summary>container 里第一个填充元素；没有填充元素返回 null（表示「没说」，可以往上继承）。</summary>
    private Fill? FillOf(XElement? container, Fill? groupFill, Rgba? phClr = null)
    {
        if (container is null)
        {
            return null;
        }
        foreach (var f in container.Elements())
        {
            if (f.Name.Namespace != A)
            {
                continue;
            }
            switch (f.Name.LocalName)
            {
                case "noFill":
                    return new NoFill();
                case "solidFill":
                    return _colors.In(f, phClr) is { } c ? new SolidFill(c) : null;
                case "gradFill":
                {
                    var stops = f.Element(A + "gsLst")?.Elements(A + "gs")
                        .Select(gs => (Pos: Num(gs, "pos") / 100000, Color: _colors.In(gs, phClr)))
                        .Where(s => s.Color is not null)
                        .Select(s => (s.Pos, s.Color!.Value))
                        .OrderBy(s => s.Pos)
                        .ToList() ?? new List<(double, Rgba)>();
                    var lin = f.Element(A + "lin");
                    return new GradFill(stops, Num(lin, "ang") / 60000, lin is null && f.Element(A + "path") is not null);
                }
                case "blipFill":
                    return ImageOf(f, phClr);
                case "pattFill":
                    return _colors.In(f.Element(A + "fgClr"), phClr) is { } fg ? new SolidFill(fg) : null;
                case "grpFill":
                    return groupFill;
            }
        }
        return null;
    }

    /// <summary>a:blipFill / p:blipFill：图片部件 + 裁剪比例。外部链接的图片不加载。</summary>
    private Fill? ImageOf(XElement? blipFill, Rgba? phClr = null)
    {
        var blip = blipFill?.Element(A + "blip");
        if (blip is null)
        {
            return null;
        }
        var part = _pkg.Target(_relPart, blip.Attribute(R + "embed")?.Value);
        var uri = part is null ? null : _deck.Images.DataUri(part);
        if (uri is null)
        {
            return new MissingImage();
        }
        var src = blipFill!.Element(A + "srcRect");
        var alpha = blip.Element(A + "alphaModFix") is { } am ? Num(am, "amt", 100000) / 100000 : 1;
        return new ImageFill(uri, Num(src, "l") / 100000, Num(src, "t") / 100000, Num(src, "r") / 100000, Num(src, "b") / 100000, alpha);
    }

    /// <summary>形状 style / 背景引用主题的填充样式表：idx 1~3 是普通填充，1001 起是背景填充。</summary>
    private Fill? StyleFill(XElement fillRef)
    {
        var idx = (int)Num(fillRef, "idx");
        var color = _colors.In(fillRef);
        if (idx == 0)
        {
            return new NoFill();
        }
        var list = idx >= 1000 ? _theme.BgFillStyles : _theme.FillStyles;
        var i = idx >= 1000 ? idx - 1001 : idx - 1;
        if (i >= 0 && i < list.Count)
        {
            var holder = new XElement("x", list[i]);
            return FillOf(holder, null, color) ?? (color is { } c ? new SolidFill(c) : null);
        }
        return color is { } fallback ? new SolidFill(fallback) : null;
    }

    private Line? LineOf(XElement? ln, XElement? lnRef)
    {
        Rgba? color = null;
        double width = 0;
        string? dash = null, head = null, tail = null;
        var any = false;
        if (lnRef is not null && Num(lnRef, "idx") > 0)
        {
            var refColor = _colors.In(lnRef);
            var i = (int)Num(lnRef, "idx") - 1;
            var themeLn = i < _theme.LineStyles.Count ? _theme.LineStyles[i] : null;
            width = Num(themeLn, "w", 9525);
            color = (themeLn is null ? null : LineColor(themeLn, refColor)) ?? refColor;
            any = true;
        }
        if (ln is not null)
        {
            if (ln.Attribute("w") is not null)
            {
                width = Num(ln, "w");
            }
            else if (!any)
            {
                width = 9525;
            }
            if (LineColor(ln, null) is { } own)
            {
                color = own;
            }
            if (ln.Element(A + "noFill") is not null)
            {
                color = null;
            }
            if (ln.Element(A + "prstDash")?.Attribute("val")?.Value is { } d && d != "solid")
            {
                var u = Math.Max(width, 9525);
                dash = d switch
                {
                    "dot" or "sysDot" => $"{F(u)} {F(u * 2)}",
                    "dash" or "sysDash" => $"{F(u * 4)} {F(u * 3)}",
                    "lgDash" => $"{F(u * 8)} {F(u * 3)}",
                    "dashDot" or "sysDashDot" => $"{F(u * 4)} {F(u * 3)} {F(u)} {F(u * 3)}",
                    _ => $"{F(u * 4)} {F(u * 3)}",
                };
            }
            head = ln.Element(A + "headEnd")?.Attribute("type")?.Value is { } hv && hv != "none" ? hv : null;
            tail = ln.Element(A + "tailEnd")?.Attribute("type")?.Value is { } tv && tv != "none" ? tv : null;
            any = true;
        }
        return any ? new Line(color, width, dash, head, tail) : null;
    }

    private Rgba? LineColor(XElement ln, Rgba? phClr)
    {
        if (ln.Element(A + "noFill") is not null)
        {
            return null;
        }
        if (ln.Element(A + "solidFill") is { } s)
        {
            return _colors.In(s, phClr);
        }
        if (ln.Element(A + "gradFill")?.Element(A + "gsLst")?.Elements(A + "gs").FirstOrDefault() is { } gs)
        {
            return _colors.In(gs, phClr);
        }
        return null;
    }

    // ---------------- 占位符 ----------------

    private static XElement? Ph(XElement shape) =>
        shape.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("nv", StringComparison.Ordinal))
            ?.Element(P + "nvPr")?.Element(P + "ph");

    private static string? PhType(XElement shape) => Ph(shape) is { } ph ? ph.Attribute("type")?.Value ?? "body" : null;

    /// <summary>本页的占位符在版式、母版上对应的那个：先按 idx 找，再按类型找。</summary>
    private (XElement? Layout, XElement? Master) Inherited(XElement? ph)
    {
        if (ph is null)
        {
            return (null, null);
        }
        var type = ph.Attribute("type")?.Value;
        var idx = ph.Attribute("idx")?.Value;
        var layoutPh = _layout is null ? null : Match(Sp(_layout), type, idx);
        var layoutType = layoutPh is null ? type : Ph(layoutPh)?.Attribute("type")?.Value ?? type;
        var masterPh = _master is null ? null : Match(Sp(_master), layoutType, null);
        return (layoutPh, masterPh);
    }

    private static XElement? Match(XElement? tree, string? type, string? idx)
    {
        if (tree is null)
        {
            return null;
        }
        var shapes = tree.Descendants().Where(e => e.Name.LocalName is "sp" or "pic" or "graphicFrame" && Ph(e) is not null).ToList();
        if (idx is not null && idx != "0")
        {
            var byIdx = shapes.FirstOrDefault(s => Ph(s)!.Attribute("idx")?.Value == idx);
            if (byIdx is not null)
            {
                return byIdx;
            }
        }
        var norm = Norm(type);
        return shapes.FirstOrDefault(s => Norm(Ph(s)!.Attribute("type")?.Value) == norm)
               ?? (norm == "subTitle" ? shapes.FirstOrDefault(s => Norm(Ph(s)!.Attribute("type")?.Value) == "body") : null);
    }

    private static string Norm(string? type) => type switch
    {
        "ctrTitle" or "title" => "title",
        null or "obj" or "body" => "body",
        _ => type,
    };

    // ---------------- 备注 ----------------

    private string Notes()
    {
        var notesPart = _pkg.TargetOfType(_part, "notesSlide");
        // 有的工具导出的文件没写关系表：只在这一页完全没有 rels 时，才按同号的 notesSlideN.xml 去找
        if (notesPart is null && _pkg.Rels(_part).Count == 0)
        {
            notesPart = $"ppt/notesSlides/notesSlide{NumberIn(Path.GetFileName(_part))}.xml";
        }
        var notes = _pkg.Xml(notesPart)?.Root;
        if (notes is null)
        {
            return "";
        }
        // 正常文件：备注在 body 占位符里；没有占位符就取全部段落，去掉页码那种纯数字行
        var body = notes.Descendants(P + "sp").FirstOrDefault(s => PhType(s) == "body");
        var scope = body ?? notes;
        return string.Join("\n", scope.Descendants(A + "p")
            .Select(p => string.Concat(p.Descendants(A + "t").Select(t => t.Value)).TrimEnd())
            .Where(l => l.Length > 0 && (body is not null || !l.All(char.IsDigit))));
    }

    // ---------------- 工具 ----------------

    /// <summary>坐标映射：组合里的形状按组合的缩放、平移换算到页面上。</summary>
    private readonly record struct Xf(double Sx, double Sy, double Ox, double Oy)
    {
        public static readonly Xf Identity = new(1, 1, 0, 0);

        public Box Box(XElement xfrm)
        {
            var off = xfrm.Element(A + "off");
            var ext = xfrm.Element(A + "ext");
            return new Box(
                Ox + Num(off, "x") * Sx,
                Oy + Num(off, "y") * Sy,
                Num(ext, "cx") * Sx,
                Num(ext, "cy") * Sy,
                Num(xfrm, "rot") / 60000,
                Bool(xfrm, "flipH"),
                Bool(xfrm, "flipV"));
        }
    }

    private readonly record struct Box(double X, double Y, double W, double H, double Rot, bool FlipH, bool FlipV);

    private static XElement? Child(XElement? e, string local) =>
        e?.Element(P + local) ?? e?.Element(Dsp + local) ?? e?.Element(A + local);

    private static double Num(XElement? e, string attr, double def = 0) => PptxRenderer.Num(e, attr, def);

    private static bool Bool(XElement? e, string attr) => e?.Attribute(attr)?.Value is "1" or "true";

    private static string Transform(double rot, bool flipH, bool flipV)
    {
        var sb = new StringBuilder();
        if (Math.Abs(rot) > 0.01)
        {
            sb.Append("rotate(").Append(F(rot)).Append("deg) ");
        }
        if (flipH || flipV)
        {
            sb.Append("scale(").Append(flipH ? "-1" : "1").Append(',').Append(flipV ? "-1" : "1").Append(')');
        }
        return sb.ToString().Trim();
    }

    /// <summary>EMU → 页面宽度的百分比（cqw）。</summary>
    private string Q(double emu) => F(emu / _w * 100, 3) + "cqw";

    private static string F(double v, int digits = 1) =>
        v.ToString(digits switch { 3 => "0.###", 2 => "0.##", _ => "0.#" }, CultureInfo.InvariantCulture);

    private static string Esc(string s) => WebUtility.HtmlEncode(s);

    /// <summary>字体名只留字母、数字、汉字、空格和 - _，防止借字体名往样式里塞东西。</summary>
    private static string SafeFont(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "";
        }
        var sb = new StringBuilder();
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_')
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Trim();
    }

    private static string FontFamily(params string?[] faces)
    {
        var list = new List<string>();
        foreach (var face in faces)
        {
            var safe = SafeFont(face);
            if (safe.Length > 0 && !list.Contains(safe))
            {
                list.Add(safe);
            }
        }
        var sb = new StringBuilder();
        foreach (var f in list)
        {
            sb.Append('\'').Append(f).Append("',");
        }
        return sb.Append("'Microsoft YaHei','PingFang SC','Noto Sans CJK SC',sans-serif").ToString();
    }
}
