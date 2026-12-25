using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flyknit.Core.Memory;

namespace Flyknit.Core.Roaming;

/// <summary>
/// 长期记忆（docs/roaming.md 第二期）：一条一项。偏好槽位（语言、格式、保存位置……）按槽位做键（slot:&lt;槽位&gt;），
/// 一台电脑上改了说法就是这一项改了，另一台照着换；其余按内容的 ID。
/// 只带内容、来源、依据、置顶、槽位、有效期；用量、确认次数每台电脑自己算。写回走 <see cref="MemoryStore.ApplySynced"/>（密码类拒收、删过的不翻回来）。
/// </summary>
public sealed class MemoryRoamingSource : IRoamingSource
{
    public const string KindName = "memory";
    private const string SlotPrefix = "slot:";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly MemoryStore _store;

    public MemoryRoamingSource(MemoryStore store) => _store = store;

    public string Kind => KindName;

    private sealed record Wire(
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("origin")] string Origin,
        [property: JsonPropertyName("evidence")] string Evidence,
        [property: JsonPropertyName("pinned")] bool Pinned,
        [property: JsonPropertyName("slot")] string? Slot,
        [property: JsonPropertyName("valid_days")] int? ValidDays);

    public static string KeyOf(MemoryItem item) =>
        item.Kind == MemoryKind.Preference && item.Slot is { Length: > 0 } slot ? SlotPrefix + slot : item.Id;

    public IReadOnlyDictionary<string, string> Load()
    {
        var out_ = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in _store.List())
        {
            var key = KeyOf(item);
            if (out_.ContainsKey(key))
            {
                continue;
            }
            out_[key] = JsonSerializer.Serialize(new Wire(item.Kind.ToString().ToLowerInvariant(), item.Text, item.Origin, item.Evidence,
                item.Pinned, item.Kind == MemoryKind.Preference ? item.Slot : null, item.ValidDays), Json);
        }
        return out_;
    }

    public Task<bool> ApplyAsync(string name, string data, CancellationToken ct)
    {
        Wire? w;
        try
        {
            w = JsonSerializer.Deserialize<Wire>(data);
        }
        catch (JsonException)
        {
            return Task.FromResult(false);
        }
        if (w is null || w.Text is null || !Enum.TryParse<MemoryKind>(w.Kind, ignoreCase: true, out var kind))
        {
            return Task.FromResult(false);
        }
        // 键要和内容对得上：防止一项改写成别的槽位 / 别的条目
        var ok = name.StartsWith(SlotPrefix, StringComparison.Ordinal)
            ? kind == MemoryKind.Preference && w.Slot == name[SlotPrefix.Length..] && MemorySlots.Normalize(w.Slot) == w.Slot
            : MemoryStore.IdOf(w.Text) == name && (kind != MemoryKind.Preference || string.IsNullOrEmpty(w.Slot));
        if (!ok)
        {
            return Task.FromResult(false);
        }
        return Task.FromResult(_store.ApplySynced(new SyncedMemory(kind, w.Text, w.Origin ?? "", w.Evidence ?? "", w.Pinned, w.Slot, w.ValidDays)));
    }

    public bool Remove(string name)
    {
        var item = _store.List().FirstOrDefault(i => KeyOf(i) == name);
        return item is null || _store.Forget(item.Id) is not null;
    }
}
