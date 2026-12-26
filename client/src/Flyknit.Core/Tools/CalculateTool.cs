using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Security;

namespace Flyknit.Core.Tools;

/// <summary>
/// 算术计算：加减乘除、括号、round。只算数，不执行代码、不读写文件、不联网，所以不用确认。
///
/// 为什么要有：长任务评测 A 题（72 份班报统计 12 台机器的产量）连续几轮的失败，都是模型拿几百个数字心算出错
/// ——有一次逐天笔记一个数都没抄错，只是最后加总时一台机器少加了 826；有的不让写脚本，也没别的办法算。
/// 用 decimal 算，几百个整数相加不会有浮点误差。
/// </summary>
public sealed class CalculateTool : ITool
{
    public const int MaxLength = 20_000;

    public string Name => "calculate";

    public string Description =>
        "精确计算算术表达式：+ - * / 和括号，round(x, 小数位)。统计、加总、算比例时用它，不要心算。"
        + "一次可以写很长的式子（例如把笔记里一台机器每天的数字全部相加）。数字里不要带千位逗号。";

    public JsonObject Parameters => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["expression"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "算术表达式，例如 736+704+899 或 round(900/20217*100, 2)",
            },
            ["label"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "可选：这是在算什么（例如「01 号机总产量」），结果里原样带回，方便核对",
            },
        },
        ["required"] = new JsonArray("expression"),
    };

    public PolicyDecision Assess(JsonElement args, ToolContext ctx) => PolicyDecision.Auto();

    public string Describe(JsonElement args) => args.Str("label") is { Length: > 0 } label ? $"计算：{label}" : "计算";

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var expr = args.Str("expression");
        var label = args.Str("label").Trim();
        try
        {
            var (value, terms) = Evaluate(expr);
            var text = Format(value);
            var head = label.Length > 0 ? $"{label} = {text}" : $"= {text}";
            // 带上一共加了几项：模型核对「是不是每份都算进去了」时有个数可以对
            return Task.FromResult(ToolResult.Success(terms > 1 ? $"{head}（式子里共 {terms} 个数）" : head));
        }
        catch (FormatException e)
        {
            return Task.FromResult(ToolResult.Fail("算不了：" + e.Message));
        }
        catch (DivideByZeroException)
        {
            return Task.FromResult(ToolResult.Fail("算不了：除数是 0"));
        }
        catch (OverflowException)
        {
            return Task.FromResult(ToolResult.Fail("算不了：数字太大"));
        }
    }

    /// <summary>算一个表达式，同时数出里面有几个数字。</summary>
    public static (decimal Value, int Terms) Evaluate(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new FormatException("表达式是空的");
        }
        if (expression.Length > MaxLength)
        {
            throw new FormatException($"表达式太长（超过 {MaxLength} 个字符），分几次算");
        }
        var p = new Parser(Normalize(expression));
        var v = p.ParseExpression();
        p.SkipSpaces();
        if (!p.AtEnd)
        {
            throw new FormatException($"第 {p.Pos + 1} 个字符「{p.Current}」看不懂");
        }
        return (v, p.Numbers);
    }

    /// <summary>结果去掉多余的 0：20217.000 → 20217，4.4500 → 4.45。</summary>
    public static string Format(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>中文输入法常见的全角符号换成半角。</summary>
    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '＋' => '+',
                '－' or '−' => '-',
                '×' or '＊' => '*',
                '÷' or '／' => '/',
                '（' => '(',
                '）' => ')',
                '，' => ',',
                '．' => '.',
                >= '０' and <= '９' => (char)('0' + (c - '０')),
                _ => c,
            });
        }
        return sb.ToString();
    }

    /// <summary>递归下降：expr = term (('+'|'-') term)*；term = factor (('*'|'/') factor)*；factor = 数字 | (expr) | -factor | round(expr, n)。</summary>
    private sealed class Parser(string s)
    {
        private int _depth;
        // 正在读 round 的第一个参数：这里的逗号是参数分隔（round(x,2)），不是千位逗号。
        // 万一真是千位逗号（round(20,217/3, 2)），会落到「小数位要写 0 到 20 的整数」报错，不会悄悄算错
        private int _roundArgs;
        public int Pos;
        public int Numbers;

        public bool AtEnd => Pos >= s.Length;
        public char Current => AtEnd ? '\0' : s[Pos];

        public void SkipSpaces()
        {
            while (!AtEnd && char.IsWhiteSpace(s[Pos]))
            {
                Pos++;
            }
        }

        public decimal ParseExpression()
        {
            var v = ParseTerm();
            while (true)
            {
                SkipSpaces();
                if (Current == '+')
                {
                    Pos++;
                    v += ParseTerm();
                }
                else if (Current == '-')
                {
                    Pos++;
                    v -= ParseTerm();
                }
                else
                {
                    return v;
                }
            }
        }

        private decimal ParseTerm()
        {
            var v = ParseFactor();
            while (true)
            {
                SkipSpaces();
                if (Current == '*')
                {
                    Pos++;
                    v *= ParseFactor();
                }
                else if (Current == '/')
                {
                    Pos++;
                    var d = ParseFactor();
                    if (d == 0)
                    {
                        throw new DivideByZeroException();
                    }
                    v /= d;
                }
                else
                {
                    return v;
                }
            }
        }

        private decimal ParseFactor()
        {
            SkipSpaces();
            // 括号套太深就不算了：防止恶意的超长嵌套把栈打爆
            if (++_depth > 200)
            {
                throw new FormatException("括号套得太深");
            }
            try
            {
                if (Current == '-')
                {
                    Pos++;
                    return -ParseFactor();
                }
                if (Current == '+')
                {
                    Pos++;
                    return ParseFactor();
                }
                if (Current == '(')
                {
                    Pos++;
                    var v = ParseExpression();
                    Expect(')');
                    return v;
                }
                if (string.Compare(s, Pos, "round", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    Pos += 5;
                    SkipSpaces();
                    Expect('(');
                    _roundArgs++;
                    decimal v;
                    try
                    {
                        v = ParseExpression();
                    }
                    finally
                    {
                        _roundArgs--;
                    }
                    var digits = 0;
                    SkipSpaces();
                    if (Current == ',')
                    {
                        Pos++;
                        var d = ParseExpression();
                        if (d != decimal.Truncate(d) || d < 0 || d > 20)
                        {
                            throw new FormatException("round 的小数位要写 0 到 20 的整数");
                        }
                        digits = (int)d;
                    }
                    Expect(')');
                    // 四舍五入（和员工手算、Excel 的 ROUND 一致），不是银行家舍入
                    return Math.Round(v, digits, MidpointRounding.AwayFromZero);
                }
                return ParseNumber();
            }
            finally
            {
                _depth--;
            }
        }

        private decimal ParseNumber()
        {
            SkipSpaces();
            var start = Pos;
            while (!AtEnd && (char.IsAsciiDigit(s[Pos]) || s[Pos] == '.'))
            {
                Pos++;
            }
            if (Pos > start && s.AsSpan(start, Pos - start).Count('.') > 1)
            {
                throw new FormatException($"「{s[start..Pos]}」不是一个数");
            }
            if (Pos == start)
            {
                throw new FormatException(AtEnd ? "式子没写完" : $"第 {Pos + 1} 个字符「{Current}」看不懂");
            }
            if (_roundArgs == 0 && !AtEnd && s[Pos] == ',' && Pos + 1 < s.Length && char.IsAsciiDigit(s[Pos + 1]))
            {
                throw new FormatException("数字里不要带千位逗号（例如 20,217 写成 20217）");
            }
            if (!AtEnd && s[Pos] == '%')
            {
                throw new FormatException("不认识 %，百分比写成 /100");
            }
            Numbers++;
            return decimal.Parse(s.AsSpan(start, Pos - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        }

        private void Expect(char c)
        {
            SkipSpaces();
            if (Current != c)
            {
                throw new FormatException(AtEnd ? $"式子没写完，缺「{c}」" : $"第 {Pos + 1} 个字符应该是「{c}」");
            }
            Pos++;
        }
    }
}
