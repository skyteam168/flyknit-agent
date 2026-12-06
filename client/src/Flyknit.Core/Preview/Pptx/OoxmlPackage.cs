using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Flyknit.Core.Preview.Pptx;

/// <summary>
/// 读 Office 包（zip）里的部件和关系。只读、带缓存；XML 禁止 DTD（防实体炸弹），单个部件有大小上限（防 zip 炸弹）。
/// 空白文字节点要保留：幻灯片里只有一个空格的文字段（a:t " "）是有意义的。
/// </summary>
internal sealed class OoxmlPackage
{
    public static readonly XNamespace PackageRels = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>单个 XML 部件解压后的上限。正常的幻灯片几百 KB，几十 MB 的只可能是坏文件或炸弹。</summary>
    public const long MaxXmlBytes = 40L * 1024 * 1024;

    private readonly ZipArchive _zip;
    private readonly Dictionary<string, XDocument?> _xml = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyDictionary<string, Rel>> _rels = new(StringComparer.OrdinalIgnoreCase);

    public OoxmlPackage(ZipArchive zip) => _zip = zip;

    public sealed record Rel(string Id, string Type, string Target, bool External)
    {
        /// <summary>按关系类型的结尾判断（transitional / strict 两套命名空间都认）。</summary>
        public bool Is(string typeSuffix) => Type.EndsWith("/" + typeSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public ZipArchiveEntry? Entry(string part) => _zip.GetEntry(part.TrimStart('/'));

    public bool Exists(string part) => Entry(part) is not null;

    public XDocument? Xml(string? part)
    {
        if (string.IsNullOrEmpty(part))
        {
            return null;
        }
        if (_xml.TryGetValue(part, out var cached))
        {
            return cached;
        }
        XDocument? doc = null;
        var entry = Entry(part);
        if (entry is not null && entry.Length <= MaxXmlBytes)
        {
            try
            {
                using var stream = entry.Open();
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreWhitespace = false,
                });
                doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            }
            catch (Exception)
            {
                doc = null;
            }
        }
        _xml[part] = doc;
        return doc;
    }

    /// <summary>读二进制部件（图片），超过上限返回 null。</summary>
    public byte[]? Bytes(string part, long max)
    {
        var entry = Entry(part);
        if (entry is null || entry.Length > max)
        {
            return null;
        }
        try
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                // 声明的大小可能是假的：边读边数
                if (ms.Length + n > max)
                {
                    return null;
                }
                ms.Write(buffer, 0, n);
            }
            return ms.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public IReadOnlyDictionary<string, Rel> Rels(string part)
    {
        if (_rels.TryGetValue(part, out var cached))
        {
            return cached;
        }
        var map = new Dictionary<string, Rel>(StringComparer.Ordinal);
        var dir = Dir(part);
        var name = part[(part.LastIndexOf('/') + 1)..];
        var relsPart = (dir.Length > 0 ? dir + "/" : "") + "_rels/" + name + ".rels";
        var xml = Xml(relsPart);
        if (xml?.Root is { } root)
        {
            foreach (var r in root.Elements(PackageRels + "Relationship"))
            {
                var id = (string?)r.Attribute("Id");
                var target = (string?)r.Attribute("Target");
                if (id is null || target is null)
                {
                    continue;
                }
                var external = string.Equals((string?)r.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);
                map[id] = new Rel(id, (string?)r.Attribute("Type") ?? "", external ? target : Resolve(dir, target), external);
            }
        }
        _rels[part] = map;
        return map;
    }

    /// <summary>某个部件里 r:id 指向的部件路径；外部链接（网址）一律不认。</summary>
    public string? Target(string part, string? id) =>
        id is not null && Rels(part).TryGetValue(id, out var rel) && !rel.External ? rel.Target : null;

    /// <summary>第一个指定类型的关系目标（幻灯片 → 版式、版式 → 母版、母版 → 主题）。</summary>
    public string? TargetOfType(string part, string typeSuffix) =>
        Rels(part).Values.FirstOrDefault(r => !r.External && r.Is(typeSuffix))?.Target;

    public static string Dir(string part)
    {
        var i = part.LastIndexOf('/');
        return i < 0 ? "" : part[..i];
    }

    /// <summary>相对路径按 zip 内的路径解析（纯字符串处理，和操作系统无关，也出不了包）。</summary>
    public static string Resolve(string baseDir, string target)
    {
        target = target.Replace('\\', '/');
        var stack = new List<string>();
        if (!target.StartsWith('/'))
        {
            stack.AddRange(baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }
        foreach (var seg in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
            {
                continue;
            }
            if (seg == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                continue;
            }
            stack.Add(Uri.UnescapeDataString(seg));
        }
        return string.Join('/', stack);
    }
}
