using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Flyknit.Core.Preview.Pptx;

/// <summary>
/// 文字：段落属性和字体属性按 PowerPoint 的继承顺序找——
/// 文字自己 → 形状的列表样式 →（形状样式的字体颜色）→ 版式占位符 → 母版占位符 → 母版的标题 / 正文 / 其他样式 → 演示文稿默认样式。
/// </summary>
internal sealed partial class SlideRenderer
{
    private sealed class TextScope
    {
        /// <summary>第 0 个是形状自己的 lstStyle（可能为空），后面依次是继承来的。</summary>
        public List<XElement?> Containers { get; } = new();
        public Rgba? StyleColor { get; init; }
        public bool? StyleBold { get; init; }
        public string? StyleFace { get; init; }

        public static TextScope ForShape(SlideRenderer r, XElement sp, XElement? ph, XElement? layoutPh, XElement? masterPh, XElement? style)
        {
            var fontRef = style?.Element(A + "fontRef");
            var scope = new TextScope
            {
                StyleColor = r._colors.In(fontRef),
                StyleFace = fontRef?.Attribute("idx")?.Value switch
                {
                    "major" => r._theme.MajorLatin,
                    "minor" => r._theme.MinorLatin,
                    _ => null,
                },
            };
            scope.Containers.Add(Child(sp, "txBody")?.Element(A + "lstStyle"));
            var txStyles = r._master?.Element(P + "txStyles");
            if (ph is not null)
            {
                scope.Containers.Add(Child(layoutPh, "txBody")?.Element(A + "lstStyle"));
                scope.Containers.Add(Child(masterPh, "txBody")?.Element(A + "lstStyle"));
                var type = ph.Attribute("type")?.Value;
                scope.Containers.Add(type switch
                {
                    "title" or "ctrTitle" => txStyles?.Element(P + "titleStyle"),
                    "dt" or "ftr" or "sldNum" or "hdr" => txStyles?.Element(P + "otherStyle"),
                    _ => txStyles?.Element(P + "bodyStyle"),
                });
            }
            scope.Containers.Add(r._deck.DefaultTextStyle);
            scope.Containers.Add(txStyles?.Element(P + "otherStyle"));
            return scope;
        }

        public static TextScope ForTable(SlideRenderer r, XElement? cellLstStyle, Rgba? color, bool? bold)
        {
            var scope = new TextScope { StyleColor = color, StyleBold = bold };
            scope.Containers.Add(cellLstStyle);
            scope.Containers.Add(r._deck.DefaultTextStyle);
            scope.Containers.Add(r._master?.Element(P + "txStyles")?.Element(P + "otherStyle"));
            return scope;
        }
    }

    private static bool HasText(XElement txBody) =>
        txBody.Descendants(A + "t").Any(t => t.Value.Length > 0) || txBody.Descendants(A + "fld").Any();

    /// <summary>文字框：内边距、上中下对齐、竖排、自动缩小，里面是段落。rect 相对形状框。</summary>
    private void TextBox(XElement txBody, TextScope scope, Box rect, XElement? layoutTx, XElement? masterTx)
    {
        var bodies = new[] { txBody.Element(A + "bodyPr"), layoutTx?.Element(A + "bodyPr"), masterTx?.Element(A + "bodyPr") };
        string? BodyAttr(string name) => bodies.Select(b => b?.Attribute(name)?.Value).FirstOrDefault(v => v is not null);
        double Inset(string name, double def) =>
            double.TryParse(BodyAttr(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;

        var fit = bodies.Select(b => b?.Elements().FirstOrDefault(e => e.Name.LocalName is "normAutofit" or "spAutoFit" or "noAutofit"))
            .FirstOrDefault(e => e is not null);
        double fontScale = 1, lnReduction = 0;
        if (fit?.Name.LocalName == "normAutofit")
        {
            fontScale = Num(fit, "fontScale", 100000) / 100000;
            lnReduction = Num(fit, "lnSpcReduction") / 100000;
        }

        var anchor = BodyAttr("anchor") ?? "t";
        var vert = BodyAttr("vert") ?? "horz";
        var nowrap = BodyAttr("wrap") == "none";

        _html.Append("<div class=\"tx\" style=\"left:").Append(Q(rect.X)).Append(";top:").Append(Q(rect.Y))
            .Append(";width:").Append(Q(rect.W)).Append(";height:").Append(Q(rect.H))
            .Append(";padding:").Append(Q(Inset("tIns", 45720))).Append(' ').Append(Q(Inset("rIns", 91440))).Append(' ')
            .Append(Q(Inset("bIns", 45720))).Append(' ').Append(Q(Inset("lIns", 91440)))
            .Append(";justify-content:").Append(anchor switch { "ctr" => "center", "b" => "flex-end", _ => "flex-start" });
        if (nowrap)
        {
            _html.Append(";white-space:pre");
        }
        switch (vert)
        {
            case "vert":
            case "eaVert":
            case "wordArtVertRtl":
                _html.Append(";writing-mode:vertical-rl");
                break;
            case "vert270":
                _html.Append(";writing-mode:vertical-rl;transform:rotate(180deg)");
                break;
            case "wordArtVert":
            case "mongolianVert":
                _html.Append(";writing-mode:vertical-lr;text-orientation:upright");
                break;
        }
        if (anchor == "ctr" && BodyAttr("anchorCtr") is "1" or "true")
        {
            _html.Append(";align-items:center");
        }
        _html.Append("\">");
        Paragraphs(txBody, scope, fontScale, lnReduction);
        _html.Append("</div>");
    }

    private void Paragraphs(XElement txBody, TextScope scope, double fontScale, double lnReduction)
    {
        var counters = new Dictionary<int, (string Scheme, int Next)>();
        foreach (var p in txBody.Elements(A + "p"))
        {
            var pPr = p.Element(A + "pPr");
            var lvl = Math.Clamp((int)Num(pPr, "lvl"), 0, 8);
            var chain = new List<XElement?> { pPr };
            chain.AddRange(scope.Containers.Select(c => c?.Element(A + $"lvl{lvl + 1}pPr")));
            var defs = scope.Containers.Select(c => c?.Element(A + $"lvl{lvl + 1}pPr")?.Element(A + "defRPr")).ToList();

            string? PAttr(string name) => chain.Select(c => c?.Attribute(name)?.Value).FirstOrDefault(v => v is not null);
            XElement? PChild(string name) => chain.Select(c => c?.Element(A + name)).FirstOrDefault(e => e is not null);
            double PNum(string name) => double.TryParse(PAttr(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

            var runs = p.Elements().Where(e => e.Name.LocalName is "r" or "br" or "fld").ToList();
            var firstRun = runs.FirstOrDefault(r => r.Name.LocalName != "br");
            var firstStyle = RunStyleOf(firstRun?.Element(A + "rPr") ?? p.Element(A + "endParaRPr"), defs, scope, fontScale);
            var hasText = runs.Any(r => r.Name.LocalName == "fld" || (r.Element(A + "t")?.Value.Length ?? 0) > 0);

            _html.Append("<p style=\"font-size:").Append(Pt(firstStyle.Size));
            _html.Append(";text-align:").Append(PAttr("algn") switch
            {
                "ctr" => "center",
                "r" => "right",
                "just" or "dist" or "justLow" or "thaiDist" => "justify",
                _ => "left",
            });
            var marL = PNum("marL");
            var indent = PNum("indent");
            if (marL != 0)
            {
                _html.Append(";padding-left:").Append(Q(marL));
            }

            // 行距：百分比相对「单倍行距」（约 1.2 倍字号），磅值是绝对值；自动缩小时还会再压一点
            if (PChild("lnSpc") is { } lnSpc)
            {
                if (lnSpc.Element(A + "spcPts") is { } pts)
                {
                    _html.Append(";line-height:").Append(Pt(Num(pts, "val") / 100));
                }
                else
                {
                    var pct = Num(lnSpc.Element(A + "spcPct"), "val", 100000) / 100000;
                    _html.Append(";line-height:").Append(F(1.2 * Math.Max(0.5, pct - lnReduction), 3));
                }
            }
            else
            {
                _html.Append(";line-height:").Append(F(1.2 * Math.Max(0.5, 1 - lnReduction), 3));
            }
            Spacing("margin-top", PChild("spcBef"));
            Spacing("margin-bottom", PChild("spcAft"));

            // 项目符号 / 编号
            var buKind = chain.Select(c => c?.Elements().FirstOrDefault(e => e.Name.LocalName is "buNone" or "buChar" or "buAutoNum" or "buBlip"))
                .FirstOrDefault(e => e is not null);
            string? bullet = null;
            if (hasText && buKind?.Name.LocalName == "buChar")
            {
                bullet = BulletChar(buKind.Attribute("char")?.Value ?? "•", PChild("buFont")?.Attribute("typeface")?.Value);
                counters.Remove(lvl);
            }
            else if (hasText && buKind?.Name.LocalName == "buAutoNum")
            {
                var scheme = buKind.Attribute("type")?.Value ?? "arabicPeriod";
                var start = (int)Num(buKind, "startAt", 1);
                var next = counters.TryGetValue(lvl, out var c) && c.Scheme == scheme ? c.Next : start;
                counters[lvl] = (scheme, next + 1);
                bullet = AutoNumber(scheme, next);
            }
            else if (hasText && buKind?.Name.LocalName == "buBlip")
            {
                bullet = "•";
            }
            // 更低一级的段落会让更深层级的编号重新开始
            foreach (var deeper in counters.Keys.Where(k => k > lvl).ToList())
            {
                counters.Remove(deeper);
            }

            if (bullet is null && indent != 0)
            {
                _html.Append(";text-indent:").Append(Q(indent));
            }
            _html.Append("\">");

            if (bullet is not null)
            {
                var size = firstStyle.Size;
                if (PChild("buSzPct") is { } pct)
                {
                    size *= Num(pct, "val", 100000) / 100000;
                }
                else if (PChild("buSzPts") is { } bpts)
                {
                    size = Num(bpts, "val") / 100 * fontScale;
                }
                var color = PChild("buClr") is { } buClr && _colors.In(buClr) is { } bc ? bc : firstStyle.Color;
                _html.Append("<span class=\"bu\" style=\"font-size:").Append(Pt(size)).Append(";color:").Append(color.Css);
                if (indent < 0)
                {
                    _html.Append(";width:").Append(Q(-indent)).Append(";margin-left:").Append(Q(indent));
                }
                else
                {
                    _html.Append(";margin-left:").Append(Q(indent)).Append(";padding-right:0.4em");
                }
                _html.Append("\">").Append(Esc(bullet)).Append("</span>");
            }

            if (!hasText)
            {
                // 空段落也占一行高
                _html.Append("<span style=\"font-size:").Append(Pt(firstStyle.Size)).Append("\">&#8203;</span>");
            }
            foreach (var run in runs)
            {
                if (run.Name.LocalName == "br")
                {
                    _html.Append("<br>");
                    continue;
                }
                var text = run.Element(A + "t")?.Value ?? "";
                if (run.Name.LocalName == "fld" && run.Attribute("type")?.Value == "slidenum")
                {
                    text = _number.ToString(CultureInfo.InvariantCulture);
                }
                if (text.Length == 0)
                {
                    continue;
                }
                var s = RunStyleOf(run.Element(A + "rPr"), defs, scope, fontScale);
                Span(text, s);
            }
            _html.Append("</p>");
        }

        void Spacing(string css, XElement? spc)
        {
            if (spc?.Element(A + "spcPts") is { } pts)
            {
                _html.Append(';').Append(css).Append(':').Append(Pt(Num(pts, "val") / 100));
            }
            else if (spc?.Element(A + "spcPct") is { } pct)
            {
                _html.Append(';').Append(css).Append(':').Append(F(Num(pct, "val") / 100000 * 1.2, 3)).Append("em");
            }
        }
    }

    private sealed record RunStyle(double Size, Rgba Color, bool Bold, bool Italic, bool Underline, bool Strike, int Baseline,
        bool Caps, string Latin, string Ea, Rgba? Highlight, double Spacing);

    private RunStyle RunStyleOf(XElement? rPr, List<XElement?> defs, TextScope scope, double fontScale)
    {
        string? Attr(string name) =>
            rPr?.Attribute(name)?.Value ?? defs.Select(d => d?.Attribute(name)?.Value).FirstOrDefault(v => v is not null);

        // 颜色、粗体：形状样式（fontRef / 表格样式）排在继承来的样式前面，但在形状自己的设置后面
        Rgba? OwnColor(XElement? el) => el is null ? null : RunColor(el);
        var color = OwnColor(rPr) ?? OwnColor(defs.ElementAtOrDefault(0)) ?? scope.StyleColor
                    ?? defs.Skip(1).Select(OwnColor).FirstOrDefault(c => c is not null) ?? _colors.Scheme("tx1");
        var underline = Attr("u") is { } u && u != "none";
        if (rPr?.Element(A + "hlinkClick") is not null && OwnColor(rPr) is null)
        {
            color = _colors.Scheme("hlink");
            underline = true;
        }

        bool? Flag(XElement? el, string name) => el?.Attribute(name)?.Value is { } v ? v is "1" or "true" : null;
        var bold = Flag(rPr, "b") ?? Flag(defs.ElementAtOrDefault(0), "b") ?? scope.StyleBold
                   ?? defs.Skip(1).Select(d => Flag(d, "b")).FirstOrDefault(v => v is not null) ?? false;

        string? Face(string el) =>
            rPr?.Element(A + el)?.Attribute("typeface")?.Value
            ?? defs.Select(d => d?.Element(A + el)?.Attribute("typeface")?.Value).FirstOrDefault(v => v is not null);
        var latin = Resolve(Face("latin") ?? scope.StyleFace ?? "+mn-lt");
        var ea = Resolve(Face("ea") ?? "+mn-ea");

        var size = (double.TryParse(Attr("sz"), NumberStyles.Float, CultureInfo.InvariantCulture, out var sz) ? sz / 100 : 18) * fontScale;
        var baseline = (int)(double.TryParse(Attr("baseline"), NumberStyles.Float, CultureInfo.InvariantCulture, out var bl) ? bl : 0);
        var highlight = rPr?.Element(A + "highlight") is { } hl ? _colors.In(hl) : null;
        var spacing = double.TryParse(Attr("spc"), NumberStyles.Float, CultureInfo.InvariantCulture, out var spc) ? spc / 100 : 0;
        return new RunStyle(size, color, bold, Attr("i") is "1" or "true", underline,
            Attr("strike") is { } st && st != "noStrike", baseline, Attr("cap") == "all", latin, ea, highlight, spacing);
    }

    private Rgba? RunColor(XElement el)
    {
        if (el.Element(A + "solidFill") is { } s)
        {
            return _colors.In(s);
        }
        if (el.Element(A + "gradFill")?.Element(A + "gsLst")?.Elements(A + "gs").FirstOrDefault() is { } gs)
        {
            return _colors.In(gs);
        }
        if (el.Element(A + "noFill") is not null)
        {
            return new Rgba(0, 0, 0, 0);
        }
        return null;
    }

    private string Resolve(string face) => face switch
    {
        "+mj-lt" or "+mj-cs" => _theme.MajorLatin,
        "+mn-lt" or "+mn-cs" => _theme.MinorLatin,
        "+mj-ea" => _theme.MajorEa,
        "+mn-ea" => _theme.MinorEa,
        _ => face,
    };

    private void Span(string text, RunStyle s)
    {
        var size = s.Baseline != 0 ? s.Size * 0.7 : s.Size;
        _html.Append("<span style=\"font-size:").Append(Pt(size)).Append(";color:").Append(s.Color.Css)
            .Append(";font-family:").Append(FontFamily(s.Latin, s.Ea, _theme.MinorEa));
        if (s.Bold)
        {
            _html.Append(";font-weight:700");
        }
        if (s.Italic)
        {
            _html.Append(";font-style:italic");
        }
        if (s.Underline || s.Strike)
        {
            _html.Append(";text-decoration:").Append(s.Underline ? "underline " : "").Append(s.Strike ? "line-through" : "");
        }
        if (s.Baseline != 0)
        {
            _html.Append(";vertical-align:").Append(s.Baseline > 0 ? "super" : "sub");
        }
        if (s.Caps)
        {
            _html.Append(";text-transform:uppercase");
        }
        if (s.Highlight is { } hl)
        {
            _html.Append(";background:").Append(hl.Css);
        }
        if (Math.Abs(s.Spacing) > 0.01)
        {
            _html.Append(";letter-spacing:").Append(Pt(s.Spacing));
        }
        _html.Append("\">").Append(Esc(text)).Append("</span>");
    }

    /// <summary>磅 → 页面宽度的百分比。</summary>
    private string Pt(double pt) => Q(pt * 12700);

    /// <summary>Wingdings / Symbol 字体里的常用项目符号换成对应的 Unicode 字符，没装这些字体也显示得对。</summary>
    private static string BulletChar(string ch, string? font)
    {
        if (font is null || ch.Length == 0)
        {
            return ch;
        }
        if (font.StartsWith("Wingdings", StringComparison.OrdinalIgnoreCase))
        {
            return ch switch
            {
                "§" => "■", "l" => "●", "n" => "■", "q" => "❑", "u" => "◆", "v" => "❖", "Ø" => "➢", "ü" => "✓",
                "è" => "➔", "à" => "➜", "Ü" => "➤", "o" => "□", "p" => "◻", "w" => "⬥", "¨" => "◻", "þ" => "☑",
                _ => "•",
            };
        }
        if (font.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase))
        {
            return ch switch { "·" => "•", "-" => "–", "o" => "○", _ => ch };
        }
        return ch;
    }

    private static string AutoNumber(string scheme, int n)
    {
        string Alpha(bool upper)
        {
            var sb = new StringBuilder();
            var x = Math.Max(n, 1);
            while (x > 0)
            {
                x--;
                sb.Insert(0, (char)((upper ? 'A' : 'a') + x % 26));
                x /= 26;
            }
            return sb.ToString();
        }
        string Roman(bool upper)
        {
            var values = new[] { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
            var symbols = new[] { "M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I" };
            var sb = new StringBuilder();
            var x = Math.Clamp(n, 1, 3999);
            for (var i = 0; i < values.Length; i++)
            {
                while (x >= values[i])
                {
                    sb.Append(symbols[i]);
                    x -= values[i];
                }
            }
            return upper ? sb.ToString() : sb.ToString().ToLowerInvariant();
        }
        string Chinese()
        {
            string[] d = { "零", "一", "二", "三", "四", "五", "六", "七", "八", "九" };
            if (n <= 10) return n == 10 ? "十" : d[Math.Max(n, 0)];
            if (n < 20) return "十" + d[n % 10];
            if (n < 100) return d[n / 10] + "十" + (n % 10 == 0 ? "" : d[n % 10]);
            return n.ToString(CultureInfo.InvariantCulture);
        }
        var num = n.ToString(CultureInfo.InvariantCulture);
        return scheme switch
        {
            "arabicPeriod" => num + ".",
            "arabicParenR" => num + ")",
            "arabicParenBoth" => "(" + num + ")",
            "arabicPlain" => num,
            "alphaLcPeriod" => Alpha(false) + ".",
            "alphaUcPeriod" => Alpha(true) + ".",
            "alphaLcParenR" => Alpha(false) + ")",
            "alphaUcParenR" => Alpha(true) + ")",
            "alphaLcParenBoth" => "(" + Alpha(false) + ")",
            "romanLcPeriod" => Roman(false) + ".",
            "romanUcPeriod" => Roman(true) + ".",
            "romanLcParenR" => Roman(false) + ")",
            "romanUcParenR" => Roman(true) + ")",
            "circleNumDbPlain" or "circleNumWdBlackPlain" or "circleNumWdWhitePlain" when n is >= 1 and <= 20 => ((char)(0x2460 + n - 1)).ToString(),
            "ea1ChsPeriod" or "ea1ChtPeriod" => Chinese() + "．",
            "ea1ChsPlain" or "ea1ChtPlain" => Chinese(),
            _ => num + ".",
        };
    }
}
