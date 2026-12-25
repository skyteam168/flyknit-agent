using System.Security.Cryptography;
using Flyknit.Core.Assets;
using Flyknit.Core.Library;
using Flyknit.Core.Roaming;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>跨电脑同步第四期：模板（docs/roaming.md「模板」）。文件先传、按摘要核对，删除跟过去，文件丢了不删别人的。</summary>
public class TemplateRoamingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-tpl-roaming").FullName;

    public void Dispose()
    {
        // Windows 上连接池还占着 history.db，先放掉再删临时目录
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    /// <summary>照服务端的规矩：模板那一项要文件先传上来；文件按 SHA-256 存一份。</summary>
    private sealed class FakeServer : IRoamingServer, IRoamingFileServer
    {
        public bool Templates { get; set; } = true;
        public Dictionary<string, RoamingRemoteItem> Items { get; } = new();
        public Dictionary<string, byte[]> Files { get; } = new();
        public int Uploads { get; private set; }
        public int Downloads { get; private set; }

        public Task<RoamingState> GetRoamingAsync(CancellationToken ct) => Task.FromResult(new RoamingState
        {
            Enabled = true,
            Templates = Templates,
            Items = Items.Values.Where(i => Templates || i.Kind != "template")
                .Select(i => new RoamingRemoteItem { Kind = i.Kind, Name = i.Name, Data = i.Data, Digest = i.Digest, Deleted = i.Deleted }).ToList(),
        });

        public Task PutRoamingAsync(string kind, string name, string data, CancellationToken ct)
        {
            if (kind == "template")
            {
                Assert.True(Templates);
                var sha = System.Text.Json.JsonDocument.Parse(data).RootElement.GetProperty("sha256").GetString()!;
                if (!Files.ContainsKey(sha))
                {
                    throw new InvalidOperationException("模板文件还没传上来");
                }
            }
            Items[RoamingSync.Key(kind, name)] = new() { Kind = kind, Name = name, Data = data, Digest = RoamingSync.Digest(data) };
            return Task.CompletedTask;
        }

        public Task DeleteRoamingAsync(string kind, string name, CancellationToken ct)
        {
            if (Items.TryGetValue(RoamingSync.Key(kind, name), out var i))
            {
                i.Deleted = true;
                i.Data = "";
                i.Digest = "";
            }
            return Task.CompletedTask;
        }

        public Task<bool> HasRoamingFileAsync(string sha256, CancellationToken ct) => Task.FromResult(Files.ContainsKey(sha256));

        public async Task PutRoamingFileAsync(string sha256, string path, CancellationToken ct)
        {
            var bytes = await File.ReadAllBytesAsync(path, ct);
            Assert.Equal(sha256, Sha(bytes));
            Files[sha256] = bytes;
            Uploads++;
        }

        public Task<byte[]?> GetRoamingFileAsync(string sha256, CancellationToken ct)
        {
            Downloads++;
            return Task.FromResult(Files.TryGetValue(sha256, out var b) ? b : null);
        }
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record Pc(string Root, TemplateStore Templates, LibraryStore Library, TemplateRoamingSource Source, RoamingSync Sync);

    private Pc Make(string name, FakeServer server)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = Path.Combine(root, "history.db");
        var store = new ConversationStore(db);
        var library = new LibraryStore(db, Path.Combine(root, "library", "files"));
        var templates = new TemplateStore(store.ConnectionFactory, library);
        var source = new TemplateRoamingSource(templates, library, server, Path.Combine(root, "tmp"));
        var sync = new RoamingSync(server, new IRoamingSource[] { source }, Path.Combine(root, "roaming-state.json"));
        return new Pc(root, templates, library, source, sync);
    }

    private static AssetTemplate Save(Pc pc, string fileName, byte[] content, string name, string usage = "")
    {
        var path = Path.Combine(pc.Root, fileName);
        File.WriteAllBytes(path, content);
        var (t, message) = pc.Templates.Save(path, name, usage);
        Assert.True(t is not null, message);
        return t!;
    }

    [Fact]
    public async Task TemplateFollowsWithItsFileAndRenamingDoesNotReupload()
    {
        var server = new FakeServer();
        var desk = Make("desk", server);
        var lap = Make("lap", server);
        var content = "PK\u0003\u0004 周报模板"u8.ToArray();
        var t = Save(desk, "周报.docx", content, "周报模板", "每周五写周报时用");
        desk.Templates.Use(t.Id); // 用了几次每台电脑自己算

        var r = await desk.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal((1, 0), (r.Uploaded, r.Failed));
        Assert.Equal(1, server.Uploads);

        r = await lap.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal((1, 0), (r.Downloaded, r.Failed));
        var got = Assert.Single(lap.Templates.List());
        Assert.Equal((t.Id, "周报模板", "每周五写周报时用", "周报.docx", 0, true), (got.Id, got.Name, got.Usage, got.FileName, got.UsedCount, got.Exists));
        Assert.Equal(content, File.ReadAllBytes(lap.Library.Get(got.LibraryItemId)!.Path));

        // 两台再同步：不来回传
        Assert.Equal(0, (await desk.Sync.SyncAsync(CancellationToken.None)).Uploaded);
        Assert.Equal(0, (await lap.Sync.SyncAsync(CancellationToken.None)).Uploaded);

        // 笔记本上改名：只传那一项，文件不再传；台式机跟着改
        Assert.True(lap.Templates.Update(t.Id, "周报（新版）", "每周五"));
        Assert.Equal(1, (await lap.Sync.SyncAsync(CancellationToken.None)).Uploaded);
        Assert.Equal(1, server.Uploads);
        var downloads = server.Downloads;
        Assert.Equal(1, (await desk.Sync.SyncAsync(CancellationToken.None)).Downloaded);
        Assert.Equal(downloads, server.Downloads); // 文件没变，不用再下载
        var renamed = Assert.Single(desk.Templates.List());
        Assert.Equal(("周报（新版）", "每周五", 1), (renamed.Name, renamed.Usage, renamed.UsedCount));
    }

    [Fact]
    public async Task DeletionFollowsAndMissingFileIsRepairedNotDeleted()
    {
        var server = new FakeServer();
        var desk = Make("desk", server);
        var lap = Make("lap", server);
        var a = Save(desk, "报价单.xlsx", "报价"u8.ToArray(), "报价单");
        var b = Save(desk, "合同.pdf", "%PDF 合同"u8.ToArray(), "合同");
        await desk.Sync.SyncAsync(CancellationToken.None);
        await lap.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal(2, lap.Templates.List().Count);

        // 笔记本上「合同」的文件丢了（被人从磁盘上删了）：不能当成删了模板去删台式机的，而是重新拿下来
        File.Delete(lap.Library.Get(lap.Templates.Get(b.Id)!.LibraryItemId)!.Path);
        Assert.False(lap.Templates.Get(b.Id)!.Exists);
        var r = await lap.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal((0, 0), (r.Removed, r.Failed));
        Assert.True(lap.Templates.Get(b.Id)!.Exists);
        Assert.False(server.Items[RoamingSync.Key("template", b.Id)].Deleted);

        // 台式机删「报价单」：笔记本也删（资料库里那份进回收站）
        Assert.True(desk.Templates.Delete(a.Id));
        Assert.Equal(1, (await desk.Sync.SyncAsync(CancellationToken.None)).Removed);
        var itemOnLap = lap.Templates.Get(a.Id)!.LibraryItemId;
        Assert.Equal(1, (await lap.Sync.SyncAsync(CancellationToken.None)).Removed);
        Assert.Null(lap.Templates.Get(a.Id));
        Assert.NotNull(lap.Library.Get(itemOnLap)!.DeletedAt);
        Assert.Equal(new[] { b.Id }, lap.Templates.List().Select(t => t.Id));
    }

    [Fact]
    public async Task ServerSaysNoTemplatesSoNothingIsTouched()
    {
        var server = new FakeServer { Templates = false };
        var desk = Make("desk", server);
        Save(desk, "周报.docx", "x"u8.ToArray(), "周报");
        // 服务端那边已有的模板（IT 后来给这台关了）：不能当成本机删了
        server.Items[RoamingSync.Key("template", "tpl_0123456789ab")] = new() { Kind = "template", Name = "tpl_0123456789ab", Data = "{}", Digest = "d" };
        var r = await desk.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal((0, 0, 0), (r.Uploaded, r.Downloaded, r.Removed));
        Assert.Equal(0, server.Uploads);
        Assert.False(server.Items.Values.Single().Deleted);
        Assert.Single(desk.Templates.List());
    }

    [Theory]
    [InlineData("tpl_0123456789ab", "..\\..\\x.docx")]
    [InlineData("tpl_0123456789ab", "a/b.docx")]
    [InlineData("tpl_0123456789ab", "run.exe")]
    [InlineData("tpl_0123456789ab", "page.html")]
    [InlineData("../tpl", "ok.docx")]
    public async Task ForeignContentIsCheckedBeforeAnythingIsWritten(string id, string fileName)
    {
        var server = new FakeServer();
        var lap = Make("lap", server);
        var bytes = "evil"u8.ToArray();
        server.Files[Sha(bytes)] = bytes;
        var data = System.Text.Json.JsonSerializer.Serialize(new { name = "x", usage = "", file_name = fileName, sha256 = Sha(bytes), size = bytes.Length, created_at = "2026-12-01" });
        Assert.False(await lap.Source.ApplyAsync(id, data, CancellationToken.None));
        Assert.Empty(lap.Templates.List());
    }

    [Fact]
    public async Task FileThatDoesNotMatchItsDigestIsRejected()
    {
        var server = new FakeServer();
        var lap = Make("lap", server);
        var real = "真的"u8.ToArray();
        server.Files[Sha(real)] = "被换掉的内容"u8.ToArray();
        var data = System.Text.Json.JsonSerializer.Serialize(new { name = "x", usage = "", file_name = "a.docx", sha256 = Sha(real), size = real.Length, created_at = "2026-12-01" });
        Assert.False(await lap.Source.ApplyAsync("tpl_0123456789ab", data, CancellationToken.None));
        Assert.Empty(lap.Templates.List());
        Assert.False(Directory.Exists(Path.Combine(lap.Root, "tmp")) && Directory.EnumerateFileSystemEntries(Path.Combine(lap.Root, "tmp")).Any());
    }
}
