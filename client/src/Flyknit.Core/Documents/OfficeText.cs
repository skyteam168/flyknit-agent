using System.Xml.Linq;

namespace Flyknit.Core.Documents;

/// <summary>
/// 段落级的查找替换：Word 的 w:p / w:t、PPT 的 a:p / a:t 都是「一段里有好几个文字块（run），每块有自己的格式」。
/// 要找的字常被拆在几块里（拼写检查、输入法、改过一半的格式都会拆），所以按整段拼起来找，
/// 替换后的字放进匹配开头所在的那一块（沿用它的字体、颜色、粗细），后面被覆盖的块删掉相应的字。
/// </summary>
internal static class OfficeText
{
    public static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    public static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Xml = XNamespace.Xml;

    /// <summary>这一段自己的文字块（不含段里嵌着的文本框里的段落）。</summary>
    public static List<XElement> Texts(XElement paragraph)
    {
        var p = paragraph.Name;
        var t = p.Namespace + "t";
        return paragraph.Descendants(t)
            .Where(x => x.Ancestors(p).FirstOrDefault() == paragraph)
            .ToList();
    }

    public static string Text(XElement paragraph) => string.Concat(Texts(paragraph).Select(t => t.Value));

    /// <summary>在一段里把 find 换成 replacement。返回换了几处。</summary>
    public static int Replace(XElement paragraph, string find, string replacement, int limit = int.MaxValue)
    {
        if (find.Length == 0 || limit <= 0)
        {
            return 0;
        }
        var texts = Texts(paragraph);
        if (texts.Count == 0)
        {
            return 0;
        }
        var full = string.Concat(texts.Select(t => t.Value));
        var matches = new List<int>();
        for (var i = full.IndexOf(find, StringComparison.Ordinal); i >= 0 && matches.Count < limit; i = full.IndexOf(find, i + find.Length, StringComparison.Ordinal))
        {
            matches.Add(i);
        }
        if (matches.Count == 0)
        {
            return 0;
        }

        // 每块在原文里的起点
        var starts = new int[texts.Count];
        for (int i = 0, pos = 0; i < texts.Count; pos += texts[i].Value.Length, i++)
        {
            starts[i] = pos;
        }
        int Block(int offset)
        {
            var k = Array.BinarySearch(starts, offset);
            if (k < 0)
            {
                k = ~k - 1;
            }
            // 空的块和后面的块起点相同：取最后一个（真正装着这个字的那块）
            while (k + 1 < starts.Length && starts[k + 1] == offset && texts[k].Value.Length == 0)
            {
                k++;
            }
            return Math.Max(0, k);
        }

        var touched = new HashSet<XElement>();
        // 从右往左换：左边各块的前半段在换右边时不受影响，原文里的位置依然对得上
        for (var m = matches.Count - 1; m >= 0; m--)
        {
            var s = matches[m];
            var e = s + find.Length;
            var i = Block(s);
            var j = Block(e - 1);
            var a = s - starts[i];
            var b = e - starts[j];
            if (i == j)
            {
                var v = texts[i].Value;
                texts[i].Value = v[..a] + replacement + v[b..];
            }
            else
            {
                texts[i].Value = texts[i].Value[..a] + replacement;
                for (var k = i + 1; k < j; k++)
                {
                    texts[k].Value = "";
                    touched.Add(texts[k]);
                }
                texts[j].Value = texts[j].Value[b..];
                touched.Add(texts[j]);
            }
            touched.Add(texts[i]);
        }
        foreach (var t in touched)
        {
            Preserve(t);
        }
        foreach (var t in touched.Where(t => t.Value.Contains('\n')).ToList())
        {
            SplitLines(t);
        }
        return matches.Count;
    }

    /// <summary>Word 里首尾有空格的字要标 xml:space="preserve"，否则空格会被吃掉。</summary>
    public static void Preserve(XElement t)
    {
        if (t.Name.Namespace == W)
        {
            var v = t.Value;
            if (v.Length > 0 && (char.IsWhiteSpace(v[0]) || char.IsWhiteSpace(v[^1])))
            {
                t.SetAttributeValue(Xml + "space", "preserve");
            }
        }
    }

    /// <summary>
    /// 换进去的字里有换行：Word 在同一块里插 w:br；PPT 的换行（a:br）只能放在块与块之间，
    /// 所以把这一块按行拆成几块，中间插 a:br，每块沿用原来的格式。
    /// </summary>
    public static void SplitLines(XElement t)
    {
        // Excel 的格子文字本身就能带换行，不用拆
        if (t.Name.Namespace != W && t.Name.Namespace != A)
        {
            return;
        }
        var lines = t.Value.Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 2)
        {
            return;
        }
        if (t.Name.Namespace == W)
        {
            t.Value = lines[0];
            Preserve(t);
            XElement last = t;
            foreach (var line in lines.Skip(1))
            {
                var br = new XElement(W + "br");
                var next = new XElement(W + "t", line);
                Preserve(next);
                last.AddAfterSelf(br, next);
                last = next;
            }
            return;
        }
        var run = t.Parent;
        if (run is null || run.Name != A + "r")
        {
            t.Value = string.Join(" ", lines);
            return;
        }
        t.Value = lines[0];
        var rPr = run.Element(A + "rPr");
        XElement after = run;
        foreach (var line in lines.Skip(1))
        {
            var br = new XElement(A + "br", rPr is null ? null : new XElement(rPr));
            var copy = new XElement(run);
            copy.Element(A + "t")!.Value = line;
            after.AddAfterSelf(br, copy);
            after = copy;
        }
    }
}
