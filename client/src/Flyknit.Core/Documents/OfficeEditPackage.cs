using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Flyknit.Core.Preview.Pptx;

namespace Flyknit.Core.Documents;

/// <summary>
/// 改已有 Office 文件用的包：按只读方式打开原文件，改过的 XML 部件记下来，保存时把原包逐个条目抄一遍、
/// 只换改过的部件。没动的部件（图片、样式、宏、图表、自定义 XML）原样照抄，所以格式不会丢。
/// 读 XML 用 <see cref="OoxmlPackage"/>（禁 DTD、单个部件有大小上限、保留空白）。
/// </summary>
internal sealed class OfficeEditPackage : IDisposable
{
    /// <summary>原文件上限。几十 MB 以上的 Office 文件多半是嵌了视频，整份读进内存不划算。</summary>
    public const long MaxFileBytes = 60L * 1024 * 1024;

    private readonly ZipArchive _zip;
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deleted = new(StringComparer.OrdinalIgnoreCase);

    private OfficeEditPackage(ZipArchive zip)
    {
        _zip = zip;
        Package = new OoxmlPackage(zip);
    }

    public OoxmlPackage Package { get; }

    public static OfficeEditPackage Open(byte[] bytes) =>
        new(new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read));

    /// <summary>可改的 XML（同一个部件每次拿到的是同一份，改了要 <see cref="Touch"/>）。</summary>
    public XDocument? Xml(string part) => _deleted.Contains(part) ? null : Package.Xml(part);

    public void Touch(string part) => _dirty.Add(part);

    public void Delete(string part) => _deleted.Add(part);

    public bool Changed => _dirty.Count > 0 || _deleted.Count > 0;

    public byte[] Save()
    {
        using var output = new MemoryStream();
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in _zip.Entries)
            {
                if (_deleted.Contains(entry.FullName))
                {
                    continue;
                }
                var copy = target.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                copy.LastWriteTime = entry.LastWriteTime;
                using var to = copy.Open();
                if (_dirty.Contains(entry.FullName) && Package.Xml(entry.FullName) is { } doc)
                {
                    using var writer = XmlWriter.Create(to, new XmlWriterSettings
                    {
                        Encoding = new UTF8Encoding(false),
                        Indent = false,
                        OmitXmlDeclaration = doc.Declaration is null,
                    });
                    doc.Save(writer);
                }
                else
                {
                    using var from = entry.Open();
                    from.CopyTo(to);
                }
            }
        }
        return output.ToArray();
    }

    public void Dispose() => _zip.Dispose();
}
