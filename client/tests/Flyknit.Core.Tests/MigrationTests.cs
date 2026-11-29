using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Memory;
using Flyknit.Core.Migration;
using Flyknit.Core.Projects;
using Flyknit.Core.Scheduling;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 换电脑的迁移包：导出 → 加密 → 新电脑导入。删掉的对话不带、定时任务导入后关着、重复导入不出两份、
/// 密码不对 / 不是迁移包 / 被改过都打不开、IT 没开放时不能导出导入。
/// </summary>
public sealed class MigrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fk-migration-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private (ConversationStore Store, ProjectStore Projects, MemoryStore Memory) Machine(string name)
    {
        var db = Path.Combine(_dir, name, "history.db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        return (new ConversationStore(db), new ProjectStore(Path.Combine(_dir, name, "projects.json")), new MemoryStore(Path.Combine(_dir, name, "memory"), db));
    }

    private (ConversationStore Store, ProjectStore Projects, MemoryStore Memory) OldPc()
    {
        var old = Machine("old");
        var a = old.Store.Create(ConversationMode.Agent, "整理考勤", workspace: @"D:\AIWORK");
        old.Store.AddMessages(a.Id, new[] { ChatMessage.User("把考勤汇总一下"), ChatMessage.Assistant("好的，已经汇总到 考勤.xlsx") });
        var gone = old.Store.Create(ConversationMode.Chat, "删掉的对话");
        old.Store.AddMessages(gone.Id, new[] { ChatMessage.User("不要了") });
        old.Store.Delete(gone.Id);
        old.Store.Schedules.Save(new ScheduledTask { Name = "每天总结邮件", Instructions = "总结邮件", Enabled = true, NextRunAt = DateTimeOffset.Now.AddHours(1) });
        old.Projects.Add(new Project { Id = "pj_1", Name = "图传面板", Path = @"D:\proj\panel", References = new() { new ProjectReference { Path = @"D:\设计\web", Primary = true } } });
        old.Memory.Remember("员工习惯用 Excel 交周报");
        return old;
    }

    [Fact]
    public void EverythingMovesOverAndSchedulesArriveTurnedOff()
    {
        var old = OldPc();
        var content = MigrationPackage.Collect(old.Store.ConnectionFactory, old.Projects.All(), new[] { @"D:\AIWORK" }, includeMemory: true, "OLD-PC");
        var file = MigrationPackage.Seal(content, "factory2026");

        var fresh = Machine("new");
        var workspaces = new List<string>();
        var result = MigrationPackage.Import(MigrationPackage.Open(file, "factory2026"), fresh.Store.ConnectionFactory, fresh.Projects, ws => { workspaces.Add(ws); return true; });

        Assert.Equal(1, result.Conversations); // 删掉的不带
        Assert.Equal(2, result.Messages);
        var conv = fresh.Store.List().Single();
        Assert.Equal("整理考勤", conv.Title);
        Assert.Equal(@"D:\AIWORK", conv.Workspace);
        Assert.Equal(2, fresh.Store.GetMessages(conv.Id).Count);

        var schedule = fresh.Store.Schedules.List().Single();
        Assert.Equal("每天总结邮件", schedule.Name);
        Assert.False(schedule.Enabled); // 免得两台电脑重复跑
        Assert.Null(schedule.NextRunAt);

        var project = fresh.Projects.All().Single();
        Assert.Equal("图传面板", project.Name);
        Assert.Equal(@"D:\设计\web", project.References.Single().Path);

        Assert.Contains(fresh.Memory.List(), m => m.Text.Contains("Excel 交周报"));
        Assert.Equal(new[] { @"D:\AIWORK" }, workspaces);
    }

    [Fact]
    public void ImportingTwiceDoesNotDuplicate()
    {
        var old = OldPc();
        var file = MigrationPackage.Seal(MigrationPackage.Collect(old.Store.ConnectionFactory, old.Projects.All(), Array.Empty<string>(), false, "OLD"), "factory2026");
        var fresh = Machine("new");
        MigrationPackage.Import(MigrationPackage.Open(file, "factory2026"), fresh.Store.ConnectionFactory, fresh.Projects, _ => false);
        var again = MigrationPackage.Import(MigrationPackage.Open(file, "factory2026"), fresh.Store.ConnectionFactory, fresh.Projects, _ => false);
        Assert.Equal(0, again.Conversations + again.Messages + again.Schedules + again.Projects);
        Assert.True(again.Skipped >= 3);
        Assert.Single(fresh.Store.List());
        Assert.Single(fresh.Projects.All());
    }

    [Fact]
    public void MemoryOnlyMovesWhenAsked()
    {
        var old = OldPc();
        var content = MigrationPackage.Collect(old.Store.ConnectionFactory, old.Projects.All(), Array.Empty<string>(), includeMemory: false, "OLD");
        Assert.Equal(0, content.Memories);
        Assert.False(content.Tables.ContainsKey("memory_items"));
    }

    [Fact]
    public void WrongPasswordsTamperingAndOtherFilesAreRefused()
    {
        var old = OldPc();
        var file = MigrationPackage.Seal(MigrationPackage.Collect(old.Store.ConnectionFactory, old.Projects.All(), Array.Empty<string>(), false, "OLD"), "factory2026");
        Assert.Throws<MigrationException>(() => MigrationPackage.Open(file, "wrong-pass"));
        var tampered = file.ToArray();
        tampered[^5] ^= 0xFF;
        Assert.Throws<MigrationException>(() => MigrationPackage.Open(tampered, "factory2026"));
        Assert.Throws<MigrationException>(() => MigrationPackage.Open("PK\u0003\u0004 not a package"u8.ToArray(), "factory2026"));
        // 密码太短不让导出：文件里是聊天记录
        Assert.Throws<MigrationException>(() => MigrationPackage.Seal(new MigrationContent(), "123"));
        // 明文里看不到聊天内容
        Assert.DoesNotContain("考勤", System.Text.Encoding.UTF8.GetString(file));
    }

    [Fact]
    public void UnknownTablesInAPackageAreIgnored()
    {
        // 迁移包是员工拿来的文件：里面塞别的表（比如 task_grants、security_events）一律不碰
        var content = new MigrationContent();
        content.Tables["security_events"] = new() { new() { ["detail"] = JsonSerializer.SerializeToElement("伪造的记录"), ["created_at"] = JsonSerializer.SerializeToElement("2026-01-01") } };
        var fresh = Machine("new");
        MigrationPackage.Import(MigrationPackage.Open(MigrationPackage.Seal(content, "factory2026"), "factory2026"), fresh.Store.ConnectionFactory, fresh.Projects, _ => false);
        Assert.Empty(fresh.Store.ListSecurityEvents());
    }

    [Fact]
    public async Task TheFeatureNeedsITAndRecordsHistoryAndAudit()
    {
        var old = OldPc();
        var allowed = false;
        var audits = new List<string>();
        MigrationFeature Feature((ConversationStore Store, ProjectStore Projects, MemoryStore Memory) m, string history) =>
            new(m.Store.ConnectionFactory, m.Projects, () => allowed, history) { Audit = (a, s) => audits.Add(a + ":" + s), Machine = "OLD-PC" };
        var path = Path.Combine(_dir, "pkg.fkmig");
        var exporter = Feature(old, Path.Combine(_dir, "old-history.json"));

        Assert.Contains("IT", Prop<string>(exporter.Export("factory2026", false, path), "message"));
        Assert.False(File.Exists(path));
        allowed = true;
        Assert.True(Prop<bool>(exporter.Export("factory2026", false, path), "ok"));
        Assert.Contains("密码至少", Prop<string>(exporter.Export("123", false, path), "message")); // 密码太短

        var fresh = Machine("new");
        var importer = Feature(fresh, Path.Combine(_dir, "new-history.json"));
        Assert.False(Prop<bool>(importer.Import("wrong-pass", path), "ok"));
        Assert.True(Prop<bool>(importer.Import("factory2026", path), "ok"));
        var history = importer.History().Single();
        Assert.Equal("OLD-PC", history.FromMachine);
        Assert.Equal(1, history.Conversations);
        Assert.Contains(audits, a => a.StartsWith("export:"));
        Assert.Contains(audits, a => a.StartsWith("import:"));

        var status = await importer.HandleAsync("migration.status", new Flyknit.Core.Hosting.BridgeArgs(JsonSerializer.SerializeToElement(new { })), default);
        Assert.True(Prop<bool>(status!, "allowed"));
    }

    private static T Prop<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;
}
