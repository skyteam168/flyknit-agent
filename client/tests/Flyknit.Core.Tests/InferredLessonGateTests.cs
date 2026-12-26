using Flyknit.Core.Memory;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>审计 M-02：AI 推测的经验 / 教训只复盘出过一次时，不自动放进提示词。</summary>
public class InferredLessonGateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-lessongate").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private const string Lesson = "读取 ERP 导出的 xls 旧格式前要先另存为 xlsx";
    private const string Query = "帮我读一下 ERP 导出的 xls 报表";

    [Fact]
    public void ASingleInferredLessonIsNotInjectedUntilASecondReviewConfirmsIt()
    {
        var store = new MemoryStore(_dir);
        store.Save(MemoryKind.Lesson, Lesson, "reflect", origin: MemoryOrigin.Inferred, confidence: 0.9);

        Assert.DoesNotContain("另存为 xlsx", store.BuildPromptSection(Query));
        Assert.Contains(store.Search(Query), x => x.Item.Text == Lesson); // 主动查还能查到

        store.Save(MemoryKind.Lesson, Lesson, "reflect", origin: MemoryOrigin.Inferred, confidence: 0.9);
        Assert.Equal(2, store.List().Single(i => i.Text == Lesson).ProofCount);
        Assert.Contains("另存为 xlsx", store.BuildPromptSection(Query));
    }

    [Theory]
    [InlineData(MemoryOrigin.UserSaid)]
    [InlineData(MemoryOrigin.UserConfirmed)]
    [InlineData("")]
    public void LessonsFromTheEmployeeOrOldEntriesAreInjectedAsBefore(string origin)
    {
        var store = new MemoryStore(_dir);
        store.Save(MemoryKind.Lesson, Lesson, "reflect", origin: origin, evidence: origin.Length > 0 ? Lesson : "");
        Assert.Contains("另存为 xlsx", store.BuildPromptSection(Query));
    }

    [Fact]
    public void InferredFactsAndPreferencesAreNotAffected()
    {
        Assert.True(MemoryStore.Proven(new MemoryItem("a", MemoryKind.Fact, "x", null) { Origin = MemoryOrigin.UserSaid }));
        Assert.False(MemoryStore.Proven(new MemoryItem("b", MemoryKind.Lesson, "x", null) { Origin = MemoryOrigin.Inferred }));
        Assert.True(MemoryStore.Proven(new MemoryItem("c", MemoryKind.Lesson, "x", null) { Origin = MemoryOrigin.Inferred, Feedback = 1 }));
    }
}
