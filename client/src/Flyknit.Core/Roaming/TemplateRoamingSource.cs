using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Flyknit.Core.Assets;
using Flyknit.Core.Library;

namespace Flyknit.Core.Roaming;

/// <summary>模板文件的服务端接口（FlyknitServerClient 实现；测试里换成假的）。</summary>
public interface IRoamingFileServer
{
    Task<bool> HasRoamingFileAsync(string sha256, CancellationToken ct);
    Task PutRoamingFileAsync(string sha256, string path, CancellationToken ct);
    /// <summary>服务端没有返回 null。</summary>
    Task<byte[]?> GetRoamingFileAsync(string sha256, CancellationToken ct);
}

/// <summary>
/// 我的模板（docs/roaming.md 第四期）：一个模板一项，键是模板编号（两台电脑上同一个模板编号相同）。
/// 这一项只带名字、用法、文件名、文件摘要和大小；文件本身推之前先传（<see cref="PrepareAsync"/>，服务端已经有的不重传），
/// 拿下来时按摘要下载、核对后收进资料库。用了几次每台电脑自己算。超过 <see cref="MaxBytes"/> 的模板只留在本机。
/// </summary>
public sealed partial class TemplateRoamingSource : IRoamingSource, IRoamingUploader, IRoamingPartial
{
    public const string KindName = "template";
    /// <summary>和服务端 roaming_file_service.MAX_FILE_BYTES 一致。</summary>
    public const long MaxBytes = 25L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly TemplateStore _templates;
    private readonly LibraryStore _library;
    private readonly IRoamingFileServer _server;
    private readonly string _tempRoot;

    public TemplateRoamingSource(TemplateStore templates, LibraryStore library, IRoamingFileServer server, string? tempRoot = null)
    {
        _templates = templates;
        _library = library;
        _server = server;
        _tempRoot = tempRoot ?? Path.Combine(Path.GetTempPath(), "flyknit-roaming");
    }

    public string Kind => KindName;

    private sealed record Wire(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("usage")] string Usage,
        [property: JsonPropertyName("file_name")] string FileName,
        [property: JsonPropertyName("sha256")] string Sha256,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("created_at")] string CreatedAt);

    [GeneratedRegex("^tpl_[0-9a-f]{12}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex ShaPattern();

    public IReadOnlyDictionary<string, string> Load()
    {
        var out_ = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in _templates.Rows())
        {
            if (!IdPattern().IsMatch(row.Id))
            {
                continue;
            }
            var item = _library.Get(row.LibraryItemId);
            var hash = item is { Managed: true, DeletedAt: null } ? _library.HashOf(item.Id) : null;
            // 文件不在了、太大、不是能存成模板的类型：这个模板这次不同步（Skipped 里报给 RoamingSync，不当成删了）
            if (item is null || hash is null || !File.Exists(item.Path) || item.Size <= 0 || item.Size > MaxBytes
                || !TemplateStore.Extensions.Contains(Path.GetExtension(row.FileName)))
            {
                continue;
            }
            out_[row.Id] = JsonSerializer.Serialize(new Wire(row.Name, row.Usage, row.FileName, hash, item.Size, row.CreatedAt), Json);
        }
        return out_;
    }

    /// <summary>不同步的模板的编号（本机有、但 Load 里没有的）：同步时这些不能当成「本机删了」。</summary>
    public IReadOnlySet<string> Skipped()
    {
        var synced = Load().Keys.ToHashSet(StringComparer.Ordinal);
        return _templates.Rows().Select(r => r.Id).Where(id => !synced.Contains(id)).ToHashSet(StringComparer.Ordinal);
    }

    public async Task PrepareAsync(string name, string data, CancellationToken ct)
    {
        var w = Parse(name, data) ?? throw new InvalidOperationException("模板内容不对");
        if (await _server.HasRoamingFileAsync(w.Sha256, ct))
        {
            return;
        }
        var row = _templates.Rows().FirstOrDefault(r => r.Id == name);
        var item = row.Id is null ? null : _library.Get(row.LibraryItemId);
        if (item is null || _library.HashOf(item.Id) != w.Sha256)
        {
            throw new InvalidOperationException("模板文件变了");
        }
        await _server.PutRoamingFileAsync(w.Sha256, item.Path, ct);
    }

    public async Task<bool> ApplyAsync(string name, string data, CancellationToken ct)
    {
        var w = Parse(name, data);
        if (w is null)
        {
            return false;
        }
        var row = _templates.Rows().FirstOrDefault(r => r.Id == name);
        if (row.Id is not null && _library.HashOf(row.LibraryItemId) == w.Sha256 && _library.Get(row.LibraryItemId) is { } have && File.Exists(have.Path))
        {
            return _templates.ApplySynced(name, w.Name, w.Usage, w.FileName, w.CreatedAt, filePath: null);
        }
        var bytes = await _server.GetRoamingFileAsync(w.Sha256, ct);
        if (bytes is null || bytes.LongLength != w.Size || Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != w.Sha256)
        {
            return false;
        }
        // 写到临时目录里再收进资料库（资料库复制一份自己保管），文件名用模板记的名字
        var dir = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, w.FileName);
            await File.WriteAllBytesAsync(path, bytes, ct);
            return _templates.ApplySynced(name, w.Name, w.Usage, w.FileName, w.CreatedAt, path);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 临时文件删不掉不影响同步
            }
        }
    }

    public bool Remove(string name)
    {
        if (_templates.Rows().All(r => r.Id != name))
        {
            return true;
        }
        return _templates.Delete(name);
    }

    /// <summary>外来的内容按不可信处理：编号、摘要、文件名（不许带路径）、类型、大小都要对。</summary>
    private static Wire? Parse(string name, string data)
    {
        Wire? w;
        try
        {
            w = JsonSerializer.Deserialize<Wire>(data);
        }
        catch (JsonException)
        {
            return null;
        }
        if (w is null || !IdPattern().IsMatch(name) || w.Sha256 is null || !ShaPattern().IsMatch(w.Sha256)
            || string.IsNullOrWhiteSpace(w.Name) || w.Usage is null || w.CreatedAt is null
            || w.Size <= 0 || w.Size > MaxBytes || string.IsNullOrWhiteSpace(w.FileName))
        {
            return null;
        }
        var fileName = w.FileName;
        if (fileName != Path.GetFileName(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.IndexOfAny(['/', '\\', ':']) >= 0 || fileName.Trim(' ', '.') != fileName.Trim()
            || !TemplateStore.Extensions.Contains(Path.GetExtension(fileName)))
        {
            return null;
        }
        return w;
    }
}
