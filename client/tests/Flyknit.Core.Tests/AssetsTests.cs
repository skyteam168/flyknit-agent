using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Assets;
using Flyknit.Core.Commands;
using Flyknit.Core.Hosting;
using Flyknit.Core.Insights;
using Flyknit.Core.Library;
using Flyknit.Core.Memory;
using Flyknit.Core.Migration;
using Flyknit.Core.Projects;
using Flyknit.Core.Skills;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 个人资产（docs/personal-assets.md）：我的模板、本周新攒下的、换电脑一起带走。
/// 全用真的会话库、资料库、技能目录和迁移包，不打桩。
/// </summary>
public sealed class AssetsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fk-assets-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private sealed record Pc(string Root, ConversationStore Store, LibraryStore Library, TemplateStore Templates, SlashCommandStore Commands,
        string Learned, MemoryStore Memory, ProjectStore Projects);

    private Pc Machine(string name)
    {
        var root = Path.Combine(_dir, name);
        var db = Path.Combine(root, "history.db");
        Directory.CreateDirectory(root);
        var store = new ConversationStore(db);
        var library = new LibraryStore(db, Path.Combine(root, "library", "files"));
        return new Pc(root, store, library, new TemplateStore(store.ConnectionFactory, library), new SlashCommandStore(Path.Combine(root, "commands.json")),
            Path.Combine(root, "skills", "learned"), new MemoryStore(Path.Combine(root, "memory"), db), new ProjectStore(Path.Combine(root, "projects.json")));
    }

    private string File(string name, string text = "内容")
    {
        var path = Path.Combine(_dir, "work", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text + name);
        return path;
    }

    private static BridgeArgs Args(object o) => new(JsonSerializer.SerializeToElement(o));

    // ---------- 我的模板 ----------

    [Fact]
    public void SavingATemplateKeepsAPrivateCopyThatSurvivesTheOriginal()
    {
        var pc = Machine("a");
        var original = File("报价单.xlsx");
        var (t, message) = pc.Templates.Save(original, null, "外贸报价时用，换客户名和单价");
        Assert.Equal("", message);
        Assert.NotNull(t);
        Assert.Equal("报价单", t!.Name); // 没起名就用文件名
        Assert.Equal("sheet", t.Kind);
        Assert.True(t.Exists);

        // 原文件删了，模板照样能用：用的是资料库里的那份
        System.IO.File.Delete(original);
        var item = pc.Templates.Use(t.Id);
        Assert.NotNull(item);
        Assert.True(item!.Managed);
        Assert.True(System.IO.File.Exists(item.Path));
        Assert.StartsWith(Path.Combine(pc.Root, "library"), item.Path);
        var after = pc.Templates.Get(t.Id)!;
        Assert.Equal(1, after.UsedCount);
        Assert.NotNull(after.LastUsedAt);

        Assert.True(pc.Templates.Update(t.Id, "报价单（美元）", "美元报价"));
        Assert.Equal("报价单（美元）", pc.Templates.Get(t.Id)!.Name);
        Assert.False(pc.Templates.Update(t.Id, "  ", "名字不能空"));
    }

    [Fact]
    public void OnlyOfficeTextAndImageFilesCanBeTemplates()
    {
        var pc = Machine("a");
        Assert.Null(pc.Templates.Save(File("run.exe"), "x", "").Template);
        Assert.Null(pc.Templates.Save(File("page.html"), "x", "").Template);
        Assert.Null(pc.Templates.Save(File("go.ps1"), "x", "").Template);
        Assert.Contains("不在", pc.Templates.Save(Path.Combine(_dir, "nope.docx"), "x", "").Message);
        Assert.NotNull(pc.Templates.Save(File("周报.docx"), "x", "").Template);
        Assert.Single(pc.Templates.List());
    }

    [Fact]
    public void SameFileTwiceIsOneTemplate()
    {
        var pc = Machine("a");
        var path = File("周报.docx");
        var a = pc.Templates.Save(path, "周报", "").Template!;
        var b = pc.Templates.Save(path, "又一次", "").Template!;
        Assert.Equal(a.Id, b.Id);
        Assert.Single(pc.Templates.List());
    }

    [Fact]
    public void DeletingATemplateTrashesOnlyItsOwnCopy()
    {
        var pc = Machine("a");
        // 这个文件本来就在资料库里（AI 生成时收进来的），存成模板时按内容去重会拿到同一条
        var shared = File("共用.pptx");
        var existing = pc.Library.Add(shared, "output", copy: true)!;
        var t1 = pc.Templates.Save(shared, "汇报", "").Template!;
        Assert.Equal(existing.Id, t1.LibraryItemId);
        Assert.True(pc.Templates.Delete(t1.Id));
        Assert.Null(pc.Library.Get(existing.Id)!.DeletedAt); // 资料库里原来那份不动

        var t2 = pc.Templates.Save(File("只给模板.docx"), "通知", "").Template!;
        Assert.True(pc.Templates.Delete(t2.Id));
        Assert.NotNull(pc.Library.Get(t2.LibraryItemId)!.DeletedAt); // 为模板复制的那份进回收站（能还原）
        Assert.Empty(pc.Templates.List());
        Assert.False(pc.Templates.Delete("tpl_nope"));
    }

    [Fact]
    public void TemplateWhoseFileWasDeletedCannotBeUsed()
    {
        var pc = Machine("a");
        var t = pc.Templates.Save(File("周报.docx"), "周报", "").Template!;
        pc.Library.Delete(new[] { t.LibraryItemId }); // 员工在资料库里删了
        Assert.False(pc.Templates.Get(t.Id)!.Exists);
        Assert.Null(pc.Templates.Use(t.Id));
    }

    [Fact]
    public void FeatureDoesNothingWhenSwitchedOff()
    {
        var pc = Machine("a");
        var on = false;
        var feature = new AssetsFeature(pc.Templates, () => on);
        Assert.Null(feature.HandleAsync("assets.templates", Args(new { }), default).Result);
        var save = JsonSerializer.Serialize(feature.HandleAsync("assets.saveTemplate", Args(new { path = File("a.docx") }), default).Result);
        Assert.Contains("\"ok\":false", save);
        Assert.Empty(pc.Templates.List());

        on = true;
        save = JsonSerializer.Serialize(feature.HandleAsync("assets.saveTemplate", Args(new { path = File("a.docx"), name = "通知", usage = "发通知" }), default).Result);
        Assert.Contains("\"ok\":true", save);
        var id = pc.Templates.List().Single().Id;
        var used = JsonSerializer.Serialize(feature.HandleAsync("assets.useTemplate", Args(new { id }), default).Result,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"localPath\":", used);
        Assert.Contains("\"usedCount\":1", used);
    }

    // ---------- 本周新攒下的 ----------

    [Fact]
    public void NewAssetsCountsOnlyThisWeek()
    {
        var pc = Machine("a");
        var monday = WeeklyReports.WeekStartOf(DateTime.Now);
        var open = pc.Store.ConnectionFactory;
        AssetsLog.Record(open, AssetsLog.Command, new[] { "周报", "报价" }, new DateTimeOffset(monday.AddHours(10)));
        AssetsLog.Record(open, AssetsLog.Command, new[] { "周报" }, new DateTimeOffset(monday.AddDays(1))); // 同名只算一条
        AssetsLog.Record(open, AssetsLog.Command, new[] { "旧的" }, new DateTimeOffset(monday.AddDays(-2)));
        AssetsLog.Record(open, AssetsLog.Skill, new[] { "erp-install" }, new DateTimeOffset(monday.AddDays(2)));
        pc.Templates.Save(File("周报.docx"), "周报", "");
        pc.Memory.Remember("周报用 Excel 交");

        using var c = open();
        var saved = AssetsLog.Between(c, monday, monday.AddDays(7));
        Assert.Equal(new NewAssets(2, 1, 1, 1), saved);
        Assert.Equal(5, saved.Total);
        // 上周只有「旧的」那一条
        Assert.Equal(new NewAssets(1, 0, 0, 0), AssetsLog.Between(c, monday.AddDays(-7), monday));
        // 周报带上这一行
        Assert.Equal(saved, WeeklyReports.Build(c, monday).Saved);
    }

    [Fact]
    public void OnlyNewCommandNamesCount()
    {
        Assert.Equal(new[] { "报价" }, AssetsLog.Added(new[] { "周报" }, new[] { "周报", "报价", "报价" }));
        Assert.Empty(AssetsLog.Added(new[] { "周报", "报价" }, new[] { "周报" })); // 删掉的不算
    }

    [Fact]
    public void EmptyDatabaseHasNoNewAssets()
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_dir, "empty.db")}");
        c.Open();
        Assert.Equal(new NewAssets(0, 0, 0, 0), AssetsLog.Between(c, DateTime.Today, DateTime.Today.AddDays(7)));
    }

    // ---------- 换电脑一起带走 ----------

    private const string Body = "1. 打开 ERP 安装包\n2. 一路下一步\n3. 登录测试账号确认能用";

    private MigrationFeature Migration(Pc pc) => new(pc.Store.ConnectionFactory, pc.Projects, () => true, Path.Combine(pc.Root, "migration-history.json"))
    {
        CollectAssets = () => AssetsBundles.Collect(pc.Commands, pc.Learned, pc.Templates, pc.Library),
        ImportAssets = b => AssetsBundles.Import(b, pc.Commands, pc.Learned, pc.Templates, pc.Library, Path.Combine(pc.Root, "tmp")),
    };

    [Fact]
    public void CommandsTemplatesAndLearnedSkillsMoveToTheNewPc()
    {
        var old = Machine("old");
        Assert.Null(old.Commands.Save(new[]
        {
            new SlashCommand { Name = "周报", Title = "写周报", Template = "按模板写本周质检周报" },
            new SlashCommand { Name = "报价", Title = "报价", Template = "按客户做报价单" },
        }));
        var ledger = new LearnedSkills(old.Learned, Path.Combine(old.Root, "history.db"));
        Assert.Equal("erp-install", ledger.Propose("erp-install", "安装 ERP 客户端", Body));
        var skillFile = Path.Combine(old.Learned, "erp-install", "SKILL.md");
        LearnedSkills.SetStatus(skillFile, LearnedSkillStatus.Active); // 旧电脑上已经转正
        old.Templates.Save(File("报价单.xlsx"), "报价单", "换客户名和单价");

        var package = Path.Combine(_dir, "move.fkmig");
        var exported = JsonSerializer.Serialize(Migration(old).Export("factory2026", memory: false, package));
        Assert.Contains("\"commands\":2", exported);
        Assert.Contains("\"templates\":1", exported);
        Assert.Contains("\"skills\":1", exported);

        var fresh = Machine("new");
        // 新电脑上已经有一条同名的：不覆盖
        Assert.Null(fresh.Commands.Save(new[] { new SlashCommand { Name = "周报", Title = "我的", Template = "新电脑上自己写的" } }));
        var imported = JsonSerializer.Serialize(Migration(fresh).Import("factory2026", package));
        Assert.Contains("\"Commands\":1", imported);
        Assert.Contains("\"Templates\":1", imported);
        Assert.Contains("\"Skills\":1", imported);

        var commands = fresh.Commands.Load();
        Assert.Equal("新电脑上自己写的", commands.Single(c => c.Name == "周报").Template);
        Assert.Contains(commands, c => c.Name == "报价");

        var t = fresh.Templates.List().Single();
        Assert.Equal("报价单", t.Name);
        Assert.Equal("换客户名和单价", t.Usage);
        Assert.True(t.Exists);
        Assert.StartsWith(Path.Combine(fresh.Root, "library"), fresh.Templates.Use(t.Id)!.Path);

        // 技能：在新电脑上先试用，用成功一次才转正
        var skill = SkillCatalog.TryParse(Path.Combine(fresh.Learned, "erp-install", "SKILL.md"), SkillSource.Learned);
        Assert.NotNull(skill);
        Assert.Equal(LearnedSkillStatus.Candidate, LearnedSkillStatus.Of(skill!));

        // 再导一次：都已经有了，全跳过
        var again = JsonSerializer.Serialize(Migration(fresh).Import("factory2026", package));
        Assert.Contains("\"Commands\":0", again);
        Assert.Contains("\"Templates\":0", again);
        Assert.Contains("\"Skills\":0", again);
        Assert.Single(fresh.Templates.List());
    }

    [Fact]
    public void ForgedPackageCannotWriteOutsideOrSmuggleScripts()
    {
        var fresh = Machine("new");
        var bundle = new AssetsBundle
        {
            Commands =
            {
                new SlashCommand { Name = "bad name with spaces", Template = "x" },
                new SlashCommand { Name = "btw", Template = "自带指令名" },
                new SlashCommand { Name = "ok", Template = "" },
                null!,
            },
            Skills =
            {
                new BundledSkill { Name = "../../evil", Content = "---\nname: evil\nsource: learned\n---\nhi" },
                new BundledSkill { Name = "not-learned", Content = "---\nname: not-learned\n---\n自己写的技能不收" },
                new BundledSkill { Name = "Upper", Content = "---\nname: Upper\nsource: learned\n---\nx" },
            },
            Templates =
            {
                new BundledTemplate { Name = "x", FileName = "run.exe", Data = new byte[] { 1, 2, 3 } },
                new BundledTemplate { Name = "y", FileName = @"..\..\escape.docx", Data = "doc"u8.ToArray() },
                new BundledTemplate { Name = "z", FileName = "empty.docx", Data = Array.Empty<byte>() },
            },
        };
        var r = AssetsBundles.Import(bundle, fresh.Commands, fresh.Learned, fresh.Templates, fresh.Library, Path.Combine(fresh.Root, "tmp"));

        Assert.Equal(0, r.Commands);
        Assert.Equal(0, r.Skills);
        Assert.Equal(1, r.Templates); // 只剩文件名部分「escape.docx」，存进资料库，写不到别处
        Assert.Equal(9, r.Skipped);
        Assert.Empty(fresh.Commands.Load());
        Assert.False(Directory.Exists(Path.Combine(_dir, "evil")));
        Assert.False(Directory.Exists(fresh.Learned) && Directory.EnumerateDirectories(fresh.Learned).Any());
        Assert.False(System.IO.File.Exists(Path.Combine(fresh.Root, "escape.docx")));
        Assert.StartsWith(Path.Combine(fresh.Root, "library"), fresh.Templates.Use(fresh.Templates.List().Single().Id)!.Path);
    }

    [Fact]
    public void OldPackagesWithoutAssetsStillImport()
    {
        var old = Machine("old");
        old.Store.Create(ConversationMode.Chat, "旧版本导出的");
        var content = MigrationPackage.Collect(old.Store.ConnectionFactory, old.Projects.All(), Array.Empty<string>(), false, "OLD");
        Assert.Null(content.Assets); // 没接 CollectAssets 就和以前一样
        var package = Path.Combine(_dir, "old.fkmig");
        System.IO.File.WriteAllBytes(package, MigrationPackage.Seal(content, "factory2026"));

        var fresh = Machine("new");
        var imported = JsonSerializer.Serialize(Migration(fresh).Import("factory2026", package));
        Assert.Contains("\"Conversations\":1", imported);
        Assert.Contains("\"Commands\":0", imported);
    }
}
