using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Flyknit.Core.Preview.Pptx;

/// <summary>
/// 形状轮廓 → SVG path（坐标就是形状框的宽高，单位 EMU）。常用的预设形状按 Office 的默认调整值画，
/// 认不出的退回矩形；自由形状（custGeom）按它自己的路径画。
/// </summary>
internal static class ShapeGeometry
{
    private static readonly XNamespace A = DrawingTheme.A;

    /// <summary>线条类形状：只描边、不填充、文字不放在形状里。</summary>
    public static bool IsLine(string prst) =>
        prst is "line" or "straightConnector1" or "lineInv"
        || prst.StartsWith("bentConnector", StringComparison.Ordinal)
        || prst.StartsWith("curvedConnector", StringComparison.Ordinal);

    public static string Preset(string prst, double w, double h, XElement? avLst)
    {
        double Adj(string name, double def)
        {
            var gd = avLst?.Elements(A + "gd").FirstOrDefault(g => g.Attribute("name")?.Value == name);
            var fmla = gd?.Attribute("fmla")?.Value;
            if (fmla is not null && fmla.StartsWith("val ", StringComparison.Ordinal)
                && double.TryParse(fmla[4..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                return v;
            }
            return def;
        }
        var ss = Math.Min(w, h);
        var p = new PathBuilder();
        switch (prst)
        {
            case "roundRect":
            case "flowChartAlternateProcess":
            {
                var r = Math.Min(ss * Adj("adj", 16667) / 100000, ss / 2);
                return RoundRect(w, h, r);
            }
            case "flowChartTerminator":
                return RoundRect(w, h, ss / 2);
            case "ellipse":
            case "flowChartConnector":
            case "circle":
                return Ellipse(w, h);
            case "donut":
            {
                var t = ss * Adj("adj", 25000) / 100000;
                return Ellipse(w, h) + " " + EllipseAt(t, t, w - 2 * t, h - 2 * t);
            }
            case "triangle":
            case "flowChartExtract":
                return p.Poly((w * Adj("adj", 50000) / 100000, 0), (w, h), (0, h));
            case "rtTriangle":
                return p.Poly((0, 0), (w, h), (0, h));
            case "diamond":
            case "flowChartDecision":
                return p.Poly((w / 2, 0), (w, h / 2), (w / 2, h), (0, h / 2));
            case "parallelogram":
            case "flowChartInputOutput":
            {
                var x = prst == "parallelogram" ? ss * Adj("adj", 25000) / 100000 : w / 5;
                return p.Poly((x, 0), (w, 0), (w - x, h), (0, h));
            }
            case "trapezoid":
            {
                var x = ss * Adj("adj", 25000) / 100000;
                return p.Poly((x, 0), (w - x, 0), (w, h), (0, h));
            }
            case "pentagon":
                return p.Poly((w / 2, 0), (w, h * 0.38), (w * 0.81, h), (w * 0.19, h), (0, h * 0.38));
            case "homePlate":
            {
                var x = w - Math.Min(ss * Adj("adj", 50000) / 100000, w);
                return p.Poly((0, 0), (x, 0), (w, h / 2), (x, h), (0, h));
            }
            case "chevron":
            {
                var x = Math.Min(ss * Adj("adj", 50000) / 100000, w);
                return p.Poly((0, 0), (w - x, 0), (w, h / 2), (w - x, h), (0, h), (x, h / 2));
            }
            case "hexagon":
            {
                var x = ss * Adj("adj", 25000) / 100000;
                return p.Poly((x, 0), (w - x, 0), (w, h / 2), (w - x, h), (x, h), (0, h / 2));
            }
            case "octagon":
            {
                var x = ss * Adj("adj", 29289) / 100000;
                return p.Poly((x, 0), (w - x, 0), (w, x), (w, h - x), (w - x, h), (x, h), (0, h - x), (0, x));
            }
            case "plus":
            case "flowChartSummingJunction":
            {
                var x = ss * Adj("adj", 25000) / 100000;
                return p.Poly((x, 0), (w - x, 0), (w - x, x), (w, x), (w, h - x), (w - x, h - x), (w - x, h), (x, h), (x, h - x), (0, h - x), (0, x), (x, x));
            }
            case "rightArrow":
            case "leftArrow":
            case "upArrow":
            case "downArrow":
            {
                var horizontal = prst is "rightArrow" or "leftArrow";
                var (len, thick) = horizontal ? (w, h) : (h, w);
                var shaft = thick * Adj("adj1", 50000) / 100000;
                var head = Math.Min(Math.Min(w, h) * Adj("adj2", 50000) / 100000, len);
                var a = (thick - shaft) / 2;
                var pts = new (double, double)[]
                {
                    (0, a), (len - head, a), (len - head, 0), (len, thick / 2), (len - head, thick), (len - head, a + shaft), (0, a + shaft),
                };
                var mapped = pts.Select(pt => prst switch
                {
                    "rightArrow" => pt,
                    "leftArrow" => (w - pt.Item1, pt.Item2),
                    "downArrow" => (pt.Item2, pt.Item1),
                    _ => (pt.Item2, h - pt.Item1),
                }).ToArray();
                return p.Poly(mapped);
            }
            case "leftRightArrow":
            {
                var shaft = h * Adj("adj1", 50000) / 100000;
                var head = Math.Min(ss * Adj("adj2", 50000) / 100000, w / 2);
                var a = (h - shaft) / 2;
                return p.Poly((0, h / 2), (head, 0), (head, a), (w - head, a), (w - head, 0), (w, h / 2), (w - head, h), (w - head, a + shaft), (head, a + shaft), (head, h));
            }
            case "star5":
            {
                var pts = new List<(double, double)>();
                for (var i = 0; i < 10; i++)
                {
                    var ang = -Math.PI / 2 + i * Math.PI / 5;
                    var r = i % 2 == 0 ? 1.0 : 0.382;
                    pts.Add((w / 2 + r * w / 2 * Math.Cos(ang), h / 2 + r * h / 2 * Math.Sin(ang) * 1.05 + h * 0.025));
                }
                return p.Poly(pts.ToArray());
            }
            case "wedgeRectCallout":
            case "wedgeRoundRectCallout":
            {
                // 对话框：尖角指向 adj1/adj2（相对中心的偏移），底座落在离尖角最近的那条边上
                var tx = w / 2 + w * Adj("adj1", -20833) / 100000;
                var ty = h / 2 + h * Adj("adj2", 62500) / 100000;
                var dx = (tx - w / 2) / w;
                var dy = (ty - h / 2) / h;
                double b1, b2;
                if (Math.Abs(dy) >= Math.Abs(dx))
                {
                    (b1, b2) = dx < 0 ? (w / 6, w * 5 / 12) : (w * 7 / 12, w * 5 / 6);
                    return dy > 0
                        ? p.Poly((0, 0), (w, 0), (w, h), (b2, h), (tx, ty), (b1, h), (0, h))
                        : p.Poly((0, 0), (b1, 0), (tx, ty), (b2, 0), (w, 0), (w, h), (0, h));
                }
                (b1, b2) = dy < 0 ? (h / 6, h * 5 / 12) : (h * 7 / 12, h * 5 / 6);
                return dx > 0
                    ? p.Poly((0, 0), (w, 0), (w, b1), (tx, ty), (w, b2), (w, h), (0, h))
                    : p.Poly((0, 0), (w, 0), (w, h), (0, h), (0, b2), (tx, ty), (0, b1));
            }
            case "frame":
            {
                var t = ss * Adj("adj1", 12500) / 100000;
                return p.Poly((0, 0), (w, 0), (w, h), (0, h)) + " " + new PathBuilder().Poly((t, t), (t, h - t), (w - t, h - t), (w - t, t));
            }
            case "line":
            case "straightConnector1":
                return $"M0 0 L{F(w)} {F(h)}";
            case "lineInv":
                return $"M0 {F(h)} L{F(w)} 0";
            case "bentConnector2":
                return $"M0 0 L{F(w)} 0 L{F(w)} {F(h)}";
            case "bentConnector3":
            case "bentConnector4":
            case "bentConnector5":
            {
                var x = w * Adj("adj1", 50000) / 100000;
                return $"M0 0 L{F(x)} 0 L{F(x)} {F(h)} L{F(w)} {F(h)}";
            }
            case "curvedConnector2":
            case "curvedConnector3":
            case "curvedConnector4":
            case "curvedConnector5":
                return $"M0 0 C{F(w / 2)} 0 {F(w / 2)} {F(h)} {F(w)} {F(h)}";
            default:
                return p.Poly((0, 0), (w, 0), (w, h), (0, h));
        }
    }

    /// <summary>
    /// 预设形状的文字区（相对形状框四边往里缩多少）。PowerPoint 每种形状都定义了文字区：
    /// 椭圆的字在内切矩形里、燕尾形的字在两个缺口之间、箭头的字在箭杆上。
    /// </summary>
    public static (double L, double T, double R, double B) TextInsets(string prst, double w, double h, XElement? avLst)
    {
        double Adj(string name, double def)
        {
            var gd = avLst?.Elements(A + "gd").FirstOrDefault(g => g.Attribute("name")?.Value == name);
            var fmla = gd?.Attribute("fmla")?.Value;
            return fmla is not null && fmla.StartsWith("val ", StringComparison.Ordinal)
                   && double.TryParse(fmla[4..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
        }
        var ss = Math.Min(w, h);
        switch (prst)
        {
            case "ellipse":
            case "flowChartConnector":
            case "circle":
            case "donut":
                return (w * 0.1464, h * 0.1464, w * 0.1464, h * 0.1464);
            case "roundRect":
            case "flowChartAlternateProcess":
            {
                var r = Math.Min(ss * Adj("adj", 16667) / 100000, ss / 2) * 0.29289;
                return (r, r, r, r);
            }
            case "flowChartTerminator":
                return (ss / 2 * 0.29289, 0, ss / 2 * 0.29289, 0);
            case "diamond":
            case "flowChartDecision":
                return (w / 4, h / 4, w / 4, h / 4);
            case "triangle":
                return (w / 4, h / 2, w / 4, 0);
            case "rtTriangle":
                return (w / 12, h * 7 / 12, w * 5 / 12, h / 12);
            case "chevron":
            {
                var x = Math.Min(ss * Adj("adj", 50000) / 100000, w / 2);
                return (x, 0, x, 0);
            }
            case "homePlate":
            {
                var x = Math.Min(ss * Adj("adj", 50000) / 100000, w);
                return (0, 0, x / 2, 0);
            }
            case "hexagon":
            {
                var x = ss * Adj("adj", 25000) / 100000;
                return (x / 2, h / 8, x / 2, h / 8);
            }
            case "octagon":
            {
                var x = ss * Adj("adj", 29289) / 100000 / 2;
                return (x, x, x, x);
            }
            case "parallelogram":
            case "trapezoid":
            {
                var x = ss * Adj("adj", 25000) / 100000 / 2;
                return (x, 0, x, 0);
            }
            case "pentagon":
                return (w * 0.19, h * 0.38, w * 0.19, 0);
            case "rightArrow":
            case "leftArrow":
            {
                var shaft = h * Adj("adj1", 50000) / 100000;
                var head = Math.Min(ss * Adj("adj2", 50000) / 100000, w) / 2;
                var a = (h - shaft) / 2;
                return prst == "rightArrow" ? (0, a, head, a) : (head, a, 0, a);
            }
            case "upArrow":
            case "downArrow":
            {
                var shaft = w * Adj("adj1", 50000) / 100000;
                var head = Math.Min(ss * Adj("adj2", 50000) / 100000, h) / 2;
                var a = (w - shaft) / 2;
                return prst == "downArrow" ? (a, 0, a, head) : (a, head, a, 0);
            }
            case "plus":
            {
                var x = ss * Adj("adj", 25000) / 100000;
                return (0, x, 0, x);
            }
            case "star5":
                return (w * 0.3, h * 0.38, w * 0.3, h * 0.25);
            default:
                return (0, 0, 0, 0);
        }
    }

    public static string RoundRect(double w, double h, double r)
    {
        if (r <= 0)
        {
            return new PathBuilder().Poly((0, 0), (w, 0), (w, h), (0, h));
        }
        return $"M{F(r)} 0 H{F(w - r)} A{F(r)} {F(r)} 0 0 1 {F(w)} {F(r)} V{F(h - r)} A{F(r)} {F(r)} 0 0 1 {F(w - r)} {F(h)} " +
               $"H{F(r)} A{F(r)} {F(r)} 0 0 1 0 {F(h - r)} V{F(r)} A{F(r)} {F(r)} 0 0 1 {F(r)} 0 Z";
    }

    public static string Ellipse(double w, double h) => EllipseAt(0, 0, w, h);

    private static string EllipseAt(double x, double y, double w, double h)
    {
        double rx = w / 2, ry = h / 2;
        return $"M{F(x)} {F(y + ry)} A{F(rx)} {F(ry)} 0 1 1 {F(x + w)} {F(y + ry)} A{F(rx)} {F(ry)} 0 1 1 {F(x)} {F(y + ry)} Z";
    }

    /// <summary>
    /// 自由形状：每条 a:path 有自己的坐标系（w / h），缩放到形状框。
    /// 只认数字坐标；用公式（gdLst 名字）写的点按 0 处理，画出来可能走样，但不会出错。
    /// </summary>
    public static IEnumerable<(string D, bool Fill, bool Stroke)> Custom(XElement custGeom, double w, double h)
    {
        var list = custGeom.Element(A + "pathLst");
        if (list is null)
        {
            yield break;
        }
        foreach (var path in list.Elements(A + "path"))
        {
            var pw = Num(path, "w", w);
            var ph = Num(path, "h", h);
            double sx = pw > 0 ? w / pw : 1, sy = ph > 0 ? h / ph : 1;
            var sb = new StringBuilder();
            double cx = 0, cy = 0;
            foreach (var cmd in path.Elements())
            {
                var pts = cmd.Elements(A + "pt").Select(pt => (X: Num(pt, "x", 0) * sx, Y: Num(pt, "y", 0) * sy)).ToList();
                switch (cmd.Name.LocalName)
                {
                    case "moveTo" when pts.Count > 0:
                        sb.Append($"M{F(pts[0].X)} {F(pts[0].Y)} ");
                        (cx, cy) = pts[0];
                        break;
                    case "lnTo" when pts.Count > 0:
                        sb.Append($"L{F(pts[0].X)} {F(pts[0].Y)} ");
                        (cx, cy) = pts[0];
                        break;
                    case "cubicBezTo" when pts.Count >= 3:
                        sb.Append($"C{F(pts[0].X)} {F(pts[0].Y)} {F(pts[1].X)} {F(pts[1].Y)} {F(pts[2].X)} {F(pts[2].Y)} ");
                        (cx, cy) = pts[2];
                        break;
                    case "quadBezTo" when pts.Count >= 2:
                        sb.Append($"Q{F(pts[0].X)} {F(pts[0].Y)} {F(pts[1].X)} {F(pts[1].Y)} ");
                        (cx, cy) = pts[1];
                        break;
                    case "arcTo":
                    {
                        var wr = Num(cmd, "wR", 0) * sx;
                        var hr = Num(cmd, "hR", 0) * sy;
                        var st = Num(cmd, "stAng", 0) / 60000 * Math.PI / 180;
                        var sw = Num(cmd, "swAng", 0) / 60000 * Math.PI / 180;
                        if (wr <= 0 || hr <= 0 || Math.Abs(sw) < 1e-9)
                        {
                            break;
                        }
                        var ox = cx - wr * Math.Cos(st);
                        var oy = cy - hr * Math.Sin(st);
                        var ex = ox + wr * Math.Cos(st + sw);
                        var ey = oy + hr * Math.Sin(st + sw);
                        var large = Math.Abs(sw) > Math.PI ? 1 : 0;
                        var sweep = sw > 0 ? 1 : 0;
                        sb.Append($"A{F(wr)} {F(hr)} 0 {large} {sweep} {F(ex)} {F(ey)} ");
                        (cx, cy) = (ex, ey);
                        break;
                    }
                    case "close":
                        sb.Append("Z ");
                        break;
                }
            }
            if (sb.Length > 0)
            {
                var fill = path.Attribute("fill")?.Value != "none";
                var stroke = path.Attribute("stroke")?.Value is not ("0" or "false");
                yield return (sb.ToString().TrimEnd(), fill, stroke);
            }
        }
    }

    private static double Num(XElement e, string attr, double def) =>
        double.TryParse(e.Attribute(attr)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;

    public static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    private sealed class PathBuilder
    {
        public string Poly(params (double X, double Y)[] pts)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < pts.Length; i++)
            {
                sb.Append(i == 0 ? 'M' : 'L').Append(F(pts[i].X)).Append(' ').Append(F(pts[i].Y)).Append(' ');
            }
            return sb.Append('Z').ToString();
        }
    }
}
