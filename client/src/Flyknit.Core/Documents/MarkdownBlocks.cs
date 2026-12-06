using System.Text;
using System.Text.RegularExpressions;

namespace Flyknit.Core.Documents;

/// <summary>
/// 把 AI 写的 Markdown 拆成 <see cref="DocModel"/> 的块，交给 <see cref="DocxWriter"/> 写 Word。
/// 只认办公文档常用的那些：标题、段落、有序 / 无序列表（可嵌套）、引用、代码块、表格、分隔线、单独一行的图片，
/// 行内的粗体、斜体、删除线、行内代码、链接。认不出的照原文当段落，不丢内容。
/// （界面导出 Word 用的是 markdown-it 在界面那边拆好的块，不走这里。）
/// </summary>
public static partial class MarkdownBlocks
{
    public static DocModel Parse(string markdown, string title = "")
    {
        var doc = new DocModel { Title = title };
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var para = new List<string>();
        var listSeq = 0;
        string? listId = null;

        void FlushPara()
        {
            if (para.Count > 0)
            {
                doc.Blocks.Add(new DocBlock { Type = "paragraph", Runs = Inline(string.Join("\n", para)) });
                para.Clear();
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                FlushPara();
                // 空行后面如果还是列表项，算同一个列表（编号接着数）；否则列表结束
                if (!(i + 1 < lines.Length && ListItem().IsMatch(lines[i + 1])))
                {
                    listId = null;
                }
                continue;
            }

            // 代码块
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                FlushPara();
                listId = null;
                var fence = trimmed[..3];
                var code = new StringBuilder();
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith(fence, StringComparison.Ordinal); i++)
                {
                    code.Append(lines[i]).Append('\n');
                }
                doc.Blocks.Add(new DocBlock { Type = "code", Text = code.ToString() });
                continue;
            }

            // 标题
            var heading = Heading().Match(trimmed);
            if (heading.Success)
            {
                FlushPara();
                listId = null;
                doc.Blocks.Add(new DocBlock { Type = "heading", Level = heading.Groups[1].Length, Runs = Inline(heading.Groups[2].Value.TrimEnd('#', ' ')) });
                continue;
            }

            // 分隔线
            if (Rule().IsMatch(trimmed))
            {
                FlushPara();
                listId = null;
                doc.Blocks.Add(new DocBlock { Type = "hr" });
                continue;
            }

            // 单独一行的图片：![说明](地址)
            var image = ImageLine().Match(trimmed);
            if (image.Success)
            {
                FlushPara();
                listId = null;
                doc.Blocks.Add(new DocBlock { Type = "image", Text = image.Groups[2].Value.Trim().Trim('<', '>'), Runs = Inline(image.Groups[1].Value) });
                continue;
            }

            // 表格：| a | b | 下一行是 |---|---|
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && TableSeparator().IsMatch(lines[i + 1].Trim()))
            {
                FlushPara();
                listId = null;
                var rows = new List<List<List<DocRun>>> { Cells(trimmed) };
                for (i += 2; i < lines.Length && lines[i].Trim().StartsWith('|'); i++)
                {
                    rows.Add(Cells(lines[i].Trim()));
                }
                i--;
                doc.Blocks.Add(new DocBlock { Type = "table", Header = true, Rows = rows });
                continue;
            }

            // 引用（连续几行 > 合成一段）
            if (trimmed.StartsWith('>'))
            {
                FlushPara();
                listId = null;
                var quote = new List<string>();
                for (; i < lines.Length && lines[i].Trim().StartsWith('>'); i++)
                {
                    quote.Add(lines[i].Trim()[1..].TrimStart());
                }
                i--;
                doc.Blocks.Add(new DocBlock { Type = "quote", Runs = Inline(string.Join("\n", quote)) });
                continue;
            }

            // 列表项：缩进 2～4 个空格算一级
            var item = ListItem().Match(line);
            if (item.Success)
            {
                FlushPara();
                listId ??= "l" + ++listSeq;
                var indent = item.Groups[1].Value.Replace("\t", "    ").Length;
                doc.Blocks.Add(new DocBlock
                {
                    Type = "list",
                    ListId = listId,
                    Ordered = char.IsDigit(item.Groups[2].Value[0]),
                    Level = Math.Min(indent / 2, 8),
                    Runs = Inline(item.Groups[3].Value),
                });
                continue;
            }

            listId = null;
            para.Add(trimmed);
        }
        FlushPara();
        return doc;
    }

    private static List<List<DocRun>> Cells(string row)
    {
        var inner = row.Trim();
        if (inner.StartsWith('|'))
        {
            inner = inner[1..];
        }
        if (inner.EndsWith('|') && !inner.EndsWith("\\|", StringComparison.Ordinal))
        {
            inner = inner[..^1];
        }
        return SplitCells(inner).Select(c => Inline(c.Trim().Replace("\\|", "|"))).ToList();
    }

    private static IEnumerable<string> SplitCells(string inner)
    {
        var start = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '|' && (i == 0 || inner[i - 1] != '\\'))
            {
                yield return inner[start..i];
                start = i + 1;
            }
        }
        yield return inner[start..];
    }

    /// <summary>行内格式：**粗体** / __粗体__、*斜体* / _斜体_、~~删除线~~、`代码`、[文字](链接)。</summary>
    public static List<DocRun> Inline(string text)
    {
        var runs = new List<DocRun>();
        var buf = new StringBuilder();
        bool bold = false, italic = false, strike = false;

        void Flush()
        {
            if (buf.Length > 0)
            {
                runs.Add(new DocRun { Text = buf.ToString(), Bold = bold, Italic = italic, Strike = strike });
                buf.Clear();
            }
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && "\\`*_~[]()#|!>".Contains(text[i + 1]))
            {
                buf.Append(text[++i]);
                continue;
            }
            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    runs.Add(new DocRun { Text = text[(i + 1)..end], Code = true, Bold = bold, Italic = italic });
                    i = end;
                    continue;
                }
            }
            if (c == '[')
            {
                var link = Link().Match(text, i);
                if (link.Success && link.Index == i)
                {
                    Flush();
                    runs.Add(new DocRun { Text = link.Groups[1].Value, Link = link.Groups[2].Value, Bold = bold, Italic = italic });
                    i += link.Length - 1;
                    continue;
                }
            }
            if ((c == '*' || c == '_') && i + 1 < text.Length && text[i + 1] == c)
            {
                if (bold || text.IndexOf(new string(c, 2), i + 2, StringComparison.Ordinal) > 0)
                {
                    Flush();
                    bold = !bold;
                    i++;
                    continue;
                }
            }
            else if (c == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                if (strike || text.IndexOf("~~", i + 2, StringComparison.Ordinal) > 0)
                {
                    Flush();
                    strike = !strike;
                    i++;
                    continue;
                }
            }
            else if (c == '*' || c == '_' && (i == 0 || !char.IsLetterOrDigit(text[i - 1])))
            {
                // 单个 * / _：成对出现才当斜体（snake_case、2*3 这类原样保留）
                if (italic || text.IndexOf(c, i + 1) > i + 1)
                {
                    Flush();
                    italic = !italic;
                    continue;
                }
            }
            buf.Append(c);
        }
        Flush();
        return runs;
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(\*\s*){3,}$|^(-\s*){3,}$|^(_\s*){3,}$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^!\[([^\]]*)\]\(([^)]+)\)$")]
    private static partial Regex ImageLine();

    [GeneratedRegex(@"^\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?$")]
    private static partial Regex TableSeparator();

    [GeneratedRegex(@"^([ \t]*)([-*+]|\d{1,3}[.)])\s+(.*)$")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex Link();
}
