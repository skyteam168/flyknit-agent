using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml.Linq;

namespace Flyknit.Core.Preview.Pptx;

/// <summary>画好的一页：Html 是一份完整的网页（界面放进没有脚本的沙箱 iframe），Text / Notes 给改动对比和搜索用。</summary>
public sealed record PptxSlide(int Number, string Title, string Text, string Notes, bool Hidden, string Html);

/// <param name="Images">页面里的图片只写占位符（fkimg-N-），真正的 data URI 在这里各存一份：
/// 母版上的 logo / 背景图每页都有，按页内联会把同一张图重复几十遍塞进消息。界面显示前替换回去。</param>
public sealed record PptxDeck(double Width, double Height, IReadOnlyList<PptxSlide> Slides, bool Truncated, bool ImagesSkipped,
    IReadOnlyDictionary<string, string> Images);

/// <summary>
/// 把 .pptx 画成网页，让预览和 PowerPoint 里看到的一样：按每个形状在页面上的位置摆放，继承母版 / 版式的
/// 背景、占位符位置和文字样式，画出形状轮廓、填充、线条、图片、表格、组合和 SmartArt。
///
/// 长度一律换算成「页面宽度的百分之几」（CSS 的 cqw），所以同一份网页放大缩小都不变形，不需要脚本。
/// 输出的网页只有我们自己拼的标签：文字全部转义，颜色只会是 #rrggbb / rgba()，字体名过滤掉引号等字符，
/// 图片只用 data: 地址（页面的 CSP 只放行 data: 图片和内联样式）。
///
/// 画不到的（图表画成占位框、EMF / WMF 图片、艺术字效果、动画）会有差别，界面上始终能「用默认应用打开」。
/// </summary>
public static class PptxRenderer
{
    public const long DefaultWidth = 12192000;
    public const long DefaultHeight = 6858000;

    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static PptxDeck? Render(ZipArchive zip, int maxSlides, CancellationToken ct)
    {
        var pkg = new OoxmlPackage(zip);
        const string presPart = "ppt/presentation.xml";
        var pres = pkg.Xml(presPart)?.Root;
        double w = DefaultWidth, h = DefaultHeight;
        if (pres?.Element(P + "sldSz") is { } size)
        {
            w = Math.Max(Num(size, "cx", DefaultWidth), 1);
            h = Math.Max(Num(size, "cy", DefaultHeight), 1);
        }

        // 页的顺序以 presentation.xml 的列表为准（文件名的编号和放映顺序不一定一样）
        var parts = new List<string>();
        if (pres?.Element(P + "sldIdLst") is { } list)
        {
            foreach (var id in list.Elements(P + "sldId"))
            {
                if (pkg.Target(presPart, id.Attribute(R + "id")?.Value) is { } target && pkg.Exists(target))
                {
                    parts.Add(target);
                }
            }
        }
        if (parts.Count == 0)
        {
            parts = zip.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase)
                            && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => SlideRenderer.NumberIn(e.Name))
                .Select(e => e.FullName)
                .ToList();
        }
        if (parts.Count == 0)
        {
            return null;
        }

        var shared = new DeckShared(pkg, w, h, pres?.Element(P + "defaultTextStyle"));
        var slides = new List<PptxSlide>();
        var truncated = parts.Count > maxSlides;
        var number = 0;
        foreach (var part in parts.Take(maxSlides))
        {
            ct.ThrowIfCancellationRequested();
            number++;
            slides.Add(new SlideRenderer(shared, part, number).Render());
        }
        return new PptxDeck(w, h, slides, truncated, shared.Images.Skipped, shared.Images.Uris);
    }

    internal static double Num(XElement? e, string attr, double def = 0) =>
        double.TryParse(e?.Attribute(attr)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
}

/// <summary>整份演示文稿共用的东西：包、页面尺寸、默认文字样式、表格样式、图片额度。</summary>
internal sealed class DeckShared
{
    public DeckShared(OoxmlPackage pkg, double w, double h, XElement? defaultTextStyle)
    {
        Pkg = pkg;
        W = w;
        H = h;
        DefaultTextStyle = defaultTextStyle;
        Images = new ImageBudget(pkg);
        TableStyles = pkg.Xml("ppt/tableStyles.xml")?.Root;
    }

    public OoxmlPackage Pkg { get; }
    public double W { get; }
    public double H { get; }
    public XElement? DefaultTextStyle { get; }
    public XElement? TableStyles { get; }
    public ImageBudget Images { get; }
    public Dictionary<string, DrawingTheme> Themes { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 图片转成 data: 地址。单张、整份都有上限（整份文稿的预览要一次交给界面），超了的画成灰框。
/// 浏览器画不了的格式（EMF / WMF / TIFF）也画成灰框。
/// </summary>
internal sealed class ImageBudget
{
    public const long MaxImageBytes = 8L * 1024 * 1024;
    public const long MaxTotalBytes = 30L * 1024 * 1024;

    private readonly OoxmlPackage _pkg;
    private readonly Dictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _uris = new(StringComparer.Ordinal);
    private long _total;

    /// <summary>占位符 → data URI。占位符只有字母数字和横线，放进 HTML 属性、CSS url() 都不用转义。</summary>
    public IReadOnlyDictionary<string, string> Uris => _uris;

    public static string Token(int n) => $"fkimg-{n}-";

    public ImageBudget(OoxmlPackage pkg) => _pkg = pkg;

    public bool Skipped { get; private set; }

    /// <summary>图片部件 → 页面里用的占位符；读不了、太大、超总量返回 null（画灰框）。</summary>
    public string? DataUri(string part)
    {
        if (_cache.TryGetValue(part, out var cached))
        {
            return cached;
        }
        string? uri = null;
        var mime = Mime(part);
        if (mime is not null)
        {
            var bytes = _pkg.Bytes(part, MaxImageBytes);
            if (bytes is null || _total + bytes.Length > MaxTotalBytes)
            {
                Skipped = true;
            }
            else
            {
                _total += bytes.Length;
                uri = Token(_uris.Count + 1);
                _uris[uri] = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            }
        }
        _cache[part] = uri;
        return uri;
    }

    public static string? Mime(string part) => Path.GetExtension(part).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" or ".jfif" => "image/jpeg",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        _ => null,
    };
}
