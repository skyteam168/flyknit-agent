using System.Globalization;
using System.Xml.Linq;

namespace Flyknit.Core.Preview.Pptx;

/// <summary>一个颜色（0~255 的 RGB + 0~1 的透明度）。输出的 CSS 只会是 #rrggbb 或 rgba(...)，不会把文件里的文字原样写进样式。</summary>
internal readonly record struct Rgba(double R, double G, double B, double A = 1)
{
    public static readonly Rgba White = new(255, 255, 255);
    public static readonly Rgba Black = new(0, 0, 0);

    private static int C(double v) => (int)Math.Round(Math.Clamp(v, 0, 255));

    public string Hex => $"#{C(R):x2}{C(G):x2}{C(B):x2}";

    public string Css => A >= 0.999
        ? Hex
        : string.Create(CultureInfo.InvariantCulture, $"rgba({C(R)},{C(G)},{C(B)},{Math.Clamp(A, 0, 1):0.###})");

    public string Opacity => string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(A, 0, 1):0.###}");

    public static Rgba? FromHex(string? hex)
    {
        if (hex is null || hex.Length != 6 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
        {
            return null;
        }
        return new Rgba((v >> 16) & 0xff, (v >> 8) & 0xff, v & 0xff);
    }

    public Rgba WithAlpha(double a) => this with { A = a };

    // ---- HSL，lumMod / lumOff / satMod 要在 HSL 里算 ----
    public (double H, double S, double L) ToHsl()
    {
        double r = R / 255, g = G / 255, b = B / 255;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double h = 0, s, l = (max + min) / 2;
        var d = max - min;
        if (d < 1e-9)
        {
            s = 0;
        }
        else
        {
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == r) h = ((g - b) / d + (g < b ? 6 : 0)) / 6;
            else if (max == g) h = ((b - r) / d + 2) / 6;
            else h = ((r - g) / d + 4) / 6;
        }
        return (h, s, l);
    }

    public static Rgba FromHsl(double h, double s, double l, double a)
    {
        h = ((h % 1) + 1) % 1;
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        if (s < 1e-9)
        {
            return new Rgba(l * 255, l * 255, l * 255, a);
        }
        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
        return new Rgba(Hue(p, q, h + 1.0 / 3) * 255, Hue(p, q, h) * 255, Hue(p, q, h - 1.0 / 3) * 255, a);
    }
}

/// <summary>主题：配色方案、标题 / 正文字体、填充 / 线条样式表（形状的 style 引用它们）。</summary>
internal sealed class DrawingTheme
{
    public static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    public Dictionary<string, Rgba> Colors { get; } = new(StringComparer.Ordinal)
    {
        // 没有主题时用 Office 默认配色
        ["dk1"] = Rgba.Black,
        ["lt1"] = Rgba.White,
        ["dk2"] = Rgba.FromHex("44546A")!.Value,
        ["lt2"] = Rgba.FromHex("E7E6E6")!.Value,
        ["accent1"] = Rgba.FromHex("4472C4")!.Value,
        ["accent2"] = Rgba.FromHex("ED7D31")!.Value,
        ["accent3"] = Rgba.FromHex("A5A5A5")!.Value,
        ["accent4"] = Rgba.FromHex("FFC000")!.Value,
        ["accent5"] = Rgba.FromHex("5B9BD5")!.Value,
        ["accent6"] = Rgba.FromHex("70AD47")!.Value,
        ["hlink"] = Rgba.FromHex("0563C1")!.Value,
        ["folHlink"] = Rgba.FromHex("954F72")!.Value,
    };

    public string MajorLatin { get; private set; } = "Calibri Light";
    public string MinorLatin { get; private set; } = "Calibri";
    public string MajorEa { get; private set; } = "";
    public string MinorEa { get; private set; } = "";
    public IReadOnlyList<XElement> FillStyles { get; private set; } = Array.Empty<XElement>();
    public IReadOnlyList<XElement> LineStyles { get; private set; } = Array.Empty<XElement>();
    public IReadOnlyList<XElement> BgFillStyles { get; private set; } = Array.Empty<XElement>();

    public static DrawingTheme Load(XDocument? xml)
    {
        var theme = new DrawingTheme();
        var te = xml?.Root?.Element(A + "themeElements");
        if (te is null)
        {
            return theme;
        }
        if (te.Element(A + "clrScheme") is { } scheme)
        {
            foreach (var c in scheme.Elements())
            {
                var v = c.Element(A + "srgbClr")?.Attribute("val")?.Value ?? c.Element(A + "sysClr")?.Attribute("lastClr")?.Value;
                if (Rgba.FromHex(v) is { } rgb)
                {
                    theme.Colors[c.Name.LocalName] = rgb;
                }
            }
        }
        if (te.Element(A + "fontScheme") is { } fonts)
        {
            var major = fonts.Element(A + "majorFont");
            var minor = fonts.Element(A + "minorFont");
            theme.MajorLatin = Face(major?.Element(A + "latin")) ?? theme.MajorLatin;
            theme.MinorLatin = Face(minor?.Element(A + "latin")) ?? theme.MinorLatin;
            // 东亚字体：先看 ea，空的话看简体中文的补充字体（Hans）
            theme.MajorEa = Face(major?.Element(A + "ea")) ?? HansFont(major) ?? "";
            theme.MinorEa = Face(minor?.Element(A + "ea")) ?? HansFont(minor) ?? "";
        }
        if (te.Element(A + "fmtScheme") is { } fmt)
        {
            theme.FillStyles = fmt.Element(A + "fillStyleLst")?.Elements().ToList() ?? new List<XElement>();
            theme.LineStyles = fmt.Element(A + "lnStyleLst")?.Elements().ToList() ?? new List<XElement>();
            theme.BgFillStyles = fmt.Element(A + "bgFillStyleLst")?.Elements().ToList() ?? new List<XElement>();
        }
        return theme;
    }

    private static string? Face(XElement? font)
    {
        var face = font?.Attribute("typeface")?.Value;
        return string.IsNullOrWhiteSpace(face) ? null : face;
    }

    private static string? HansFont(XElement? group) =>
        group?.Elements(A + "font").FirstOrDefault(f => f.Attribute("script")?.Value == "Hans")?.Attribute("typeface")?.Value;
}

/// <summary>
/// 把 DrawingML 的颜色元素算成具体颜色：方案色（经 clrMap 映射 bg1 → lt1 这种）、系统色、预设色，再套上
/// lumMod / lumOff / tint / shade / satMod / alpha 这些修饰。phClr 是样式表里的占位色，由引用它的地方给。
/// </summary>
internal sealed class ColorResolver
{
    private static readonly XNamespace A = DrawingTheme.A;

    private static readonly Dictionary<string, string> PresetColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["black"] = "000000", ["white"] = "FFFFFF", ["red"] = "FF0000", ["green"] = "008000", ["blue"] = "0000FF",
        ["yellow"] = "FFFF00", ["gray"] = "808080", ["grey"] = "808080", ["darkGray"] = "A9A9A9", ["lightGray"] = "D3D3D3",
        ["orange"] = "FFA500", ["purple"] = "800080", ["navy"] = "000080", ["silver"] = "C0C0C0", ["lime"] = "00FF00",
        ["cyan"] = "00FFFF", ["magenta"] = "FF00FF", ["maroon"] = "800000", ["olive"] = "808000", ["teal"] = "008080",
        ["darkBlue"] = "00008B", ["darkRed"] = "8B0000", ["darkGreen"] = "006400", ["gold"] = "FFD700", ["pink"] = "FFC0CB",
    };

    public DrawingTheme Theme { get; }
    private readonly IReadOnlyDictionary<string, string> _map;

    public ColorResolver(DrawingTheme theme, IReadOnlyDictionary<string, string> clrMap)
    {
        Theme = theme;
        _map = clrMap;
    }

    public static Dictionary<string, string> DefaultMap() => new(StringComparer.Ordinal)
    {
        ["bg1"] = "lt1", ["tx1"] = "dk1", ["bg2"] = "lt2", ["tx2"] = "dk2",
        ["accent1"] = "accent1", ["accent2"] = "accent2", ["accent3"] = "accent3", ["accent4"] = "accent4",
        ["accent5"] = "accent5", ["accent6"] = "accent6", ["hlink"] = "hlink", ["folHlink"] = "folHlink",
    };

    /// <summary>读 p:clrMap / a:overrideClrMapping 的属性，盖在 baseMap 上。</summary>
    public static Dictionary<string, string> ReadMap(XElement? el, IReadOnlyDictionary<string, string>? baseMap = null)
    {
        var map = new Dictionary<string, string>(baseMap ?? DefaultMap(), StringComparer.Ordinal);
        if (el is not null)
        {
            foreach (var a in el.Attributes())
            {
                if (a.Name.NamespaceName.Length == 0)
                {
                    map[a.Name.LocalName] = a.Value;
                }
            }
        }
        return map;
    }

    public Rgba Scheme(string name)
    {
        if (_map.TryGetValue(name, out var mapped))
        {
            name = mapped;
        }
        return Theme.Colors.TryGetValue(name, out var c) ? c : Rgba.Black;
    }

    /// <summary>holder 是 solidFill / fillRef / buClr / gs 这类「里面放一个颜色」的元素。</summary>
    public Rgba? In(XElement? holder, Rgba? phClr = null)
    {
        if (holder is null)
        {
            return null;
        }
        foreach (var c in holder.Elements())
        {
            if (Color(c, phClr) is { } rgb)
            {
                return rgb;
            }
        }
        return null;
    }

    /// <summary>c 本身是颜色元素（srgbClr / schemeClr …）。</summary>
    public Rgba? Color(XElement c, Rgba? phClr = null)
    {
        if (c.Name.Namespace != A)
        {
            return null;
        }
        Rgba? baseColor = c.Name.LocalName switch
        {
            "srgbClr" => Rgba.FromHex(c.Attribute("val")?.Value),
            "schemeClr" => c.Attribute("val")?.Value is { } v
                ? (v == "phClr" ? phClr ?? Rgba.Black : Scheme(v))
                : null,
            "sysClr" => Rgba.FromHex(c.Attribute("lastClr")?.Value)
                        ?? (c.Attribute("val")?.Value == "window" ? Rgba.White : Rgba.Black),
            "prstClr" => Rgba.FromHex(PresetColors.GetValueOrDefault(c.Attribute("val")?.Value ?? "", "000000")),
            "scrgbClr" => new Rgba(Pct(c, "r") * 255, Pct(c, "g") * 255, Pct(c, "b") * 255),
            "hslClr" => Rgba.FromHsl(Num(c, "hue") / 21600000.0, Pct(c, "sat"), Pct(c, "lum"), 1),
            _ => null,
        };
        return baseColor is { } b ? Modify(b, c) : null;
    }

    private static Rgba Modify(Rgba color, XElement c)
    {
        foreach (var m in c.Elements())
        {
            var v = Num(m, "val") / 100000.0;
            switch (m.Name.LocalName)
            {
                case "alpha":
                    color = color with { A = v };
                    break;
                case "alphaMod":
                    color = color with { A = color.A * v };
                    break;
                case "tint":
                    // 往白色靠（在线性 RGB 里算，和 PowerPoint 一致：黑色 tint 75% 是 #898989，不是 #404040）
                    color = Linear(color, c => c * v + (1 - v));
                    break;
                case "shade":
                    color = Linear(color, c => c * v);
                    break;
                case "lumMod":
                {
                    var (h, s, l) = color.ToHsl();
                    color = Rgba.FromHsl(h, s, l * v, color.A);
                    break;
                }
                case "lumOff":
                {
                    var (h, s, l) = color.ToHsl();
                    color = Rgba.FromHsl(h, s, l + v, color.A);
                    break;
                }
                case "satMod":
                {
                    var (h, s, l) = color.ToHsl();
                    color = Rgba.FromHsl(h, s * v, l, color.A);
                    break;
                }
                case "inv":
                    color = color with { R = 255 - color.R, G = 255 - color.G, B = 255 - color.B };
                    break;
                case "gray":
                {
                    var g = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
                    color = color with { R = g, G = g, B = g };
                    break;
                }
            }
        }
        return color;
    }

    private static Rgba Linear(Rgba color, Func<double, double> f)
    {
        static double ToLinear(double c)
        {
            c /= 255;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        static double ToSrgb(double c)
        {
            c = Math.Clamp(c, 0, 1);
            return 255 * (c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055);
        }
        return color with { R = ToSrgb(f(ToLinear(color.R))), G = ToSrgb(f(ToLinear(color.G))), B = ToSrgb(f(ToLinear(color.B))) };
    }

    private static double Num(XElement e, string attr) =>
        double.TryParse(e.Attribute(attr)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static double Pct(XElement e, string attr) => Num(e, attr) / 100000.0;
}
