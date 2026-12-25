using System.Text.Json;
using System.Text.Json.Serialization;
using Flyknit.Core.Storage;

namespace Flyknit.Core.Roaming;

public sealed class ChatIndexItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("digest")] public string Digest { get; set; } = "";
    [JsonPropertyName("deleted")] public bool Deleted { get; set; }
}

public sealed class ChatIndex
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("items")] public List<ChatIndexItem> Items { get; set; } = new();
}

/// <summary>服务端说「另一台电脑刚改过」（base 对不上）。下次同步会先拉下来合并。</summary>
public sealed class ChatConflictException : Exception
{
    public ChatConflictException() : base("另一台电脑刚改过这个对话") { }
}

/// <summary>对话记录同步要用的服务端接口（FlyknitServerClient 实现；测试里换成假的）。</summary>
public interface IChatRoamingServer
{
    Task<ChatIndex> GetChatIndexAsync(CancellationToken ct);
    /// <summary>拿一个对话；没有返回 null，墓碑返回 (\"\", true)。</summary>
    Task<(string Data, bool Deleted)?> GetChatAsync(string id, CancellationToken ct);
    /// <summary>写一个对话，返回新的摘要。base 对不上抛 <see cref="ChatConflictException"/>。</summary>
    Task<string> PutChatAsync(string id, string data, string baseDigest, CancellationToken ct);
    Task DeleteChatAsync(string id, CancellationToken ct);
}

public sealed record ChatSyncResult(bool Enabled, int Uploaded, int Downloaded, int Removed, int Failed, bool More, string? Error = null)
{
    public static readonly ChatSyncResult Off = new(false, 0, 0, 0, 0, false);

    /// <summary>本机有对话被改了（界面要刷新列表）。</summary>
    public IReadOnlyList<string> Changed { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 对话记录跨电脑同步（docs/roaming.md「对话记录」）。一个对话一份快照，三方比对：
/// 本机现在的指纹（<see cref="ConversationStore.SyncMarkers"/>）、服务端的摘要、上次同步好时的两样（本机 chat-roaming-state.json）。
/// <list type="bullet">
/// <item>只有一边变了：照这边改另一边（新加、改了、放进回收站都跟过去，另一台放回收站不彻底删）；</item>
/// <item>两边都变了：**不覆盖**，把服务端那份拉下来，本机多出来的消息接在后面，写回本机再带 base 传上去——谁的消息都不丢；</item>
/// <item>一边删了、另一边又改过：改过的赢（员工还要这个对话）；</item>
/// <item>正在跑的对话这一轮不碰；一次最多处理 <see cref="Batch"/> 个，剩下的下次（第一次打开时可能有几百个）。</item>
/// </list>
/// </summary>
public sealed class ChatRoamingSync
{
    public const int Batch = 40;

    private readonly IChatRoamingServer _server;
    private readonly ConversationStore _store;
    private readonly string _stateFile;
    private readonly Func<string, bool> _busy;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ChatRoamingSync(IChatRoamingServer server, ConversationStore store, string stateFile, Func<string, bool>? busy = null)
    {
        _server = server;
        _store = store;
        _stateFile = stateFile;
        _busy = busy ?? (_ => false);
    }

    public ChatSyncResult? Last { get; private set; }

    /// <summary>上次同步好时：服务端的摘要（空 = 那时服务端没有 / 是墓碑）、本机的指纹（空 = 那时本机没有 / 在回收站）。</summary>
    public sealed class Entry
    {
        [JsonPropertyName("d")] public string Digest { get; set; } = "";
        [JsonPropertyName("m")] public string Marker { get; set; } = "";
    }

    public async Task<ChatSyncResult> SyncAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct))
        {
            return Last ?? ChatSyncResult.Off;
        }
        try
        {
            return Last = await SyncCoreAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>两边都改过时：服务端的为底，本机多出来的消息按本机的顺序接在后面。标题等字段以服务端为准。</summary>
    public static ChatSnapshot Merge(ChatSnapshot remote, ChatSnapshot local)
    {
        var have = remote.Messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var merged = JsonSerializer.Deserialize<ChatSnapshot>(ConversationStore.SerializeSnapshot(remote))!;
        merged.Messages.AddRange(local.Messages.Where(m => !have.Contains(m.Id)));
        if (string.CompareOrdinal(local.UpdatedAt, merged.UpdatedAt) > 0)
        {
            merged.UpdatedAt = local.UpdatedAt;
        }
        return merged;
    }

    private async Task<ChatSyncResult> SyncCoreAsync(CancellationToken ct)
    {
        ChatIndex index;
        try
        {
            index = await _server.GetChatIndexAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ChatSyncResult(Last?.Enabled ?? false, 0, 0, 0, 0, false, ex.Message);
        }
        if (!index.Enabled)
        {
            return ChatSyncResult.Off;
        }

        var state = LoadState();
        var local = _store.SyncMarkers();
        var remote = index.Items.Where(i => !string.IsNullOrEmpty(i.Id)).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        int up = 0, down = 0, removed = 0, failed = 0, ops = 0;
        var changed = new List<string>();
        var more = false;
        string? error = null;

        foreach (var id in local.Keys.Union(remote.Keys).Union(state.Keys).ToList())
        {
            if (_busy(id))
            {
                continue;
            }
            local.TryGetValue(id, out var l);
            remote.TryGetValue(id, out var r);
            state.TryGetValue(id, out var s);
            var localExists = l is { Deleted: false };
            var remoteExists = r is { Deleted: false };
            var localMarker = l?.Marker ?? "";
            var localChanged = s is null ? localExists : localMarker != s.Marker;
            var remoteChanged = s is null ? remoteExists : (remoteExists ? r!.Digest : "") != s.Digest;
            if (!localChanged && !remoteChanged)
            {
                continue;
            }
            if (!localExists && !remoteExists)
            {
                // 两边都没有了（都删了、回收站清掉了）：记一下就行，不用联网
                if (l is null && r is null)
                {
                    state.Remove(id);
                }
                else
                {
                    state[id] = new Entry { Digest = "", Marker = localMarker };
                }
                continue;
            }
            if (ops >= Batch)
            {
                more = true;
                break;
            }
            ops++;
            try
            {
                if (localChanged && !remoteChanged)
                {
                    if (localExists)
                    {
                        var digest = await PushAsync(id, remoteExists ? r!.Digest : "", ct);
                        if (digest is null)
                        {
                            failed++;
                            continue;
                        }
                        state[id] = new Entry { Digest = digest, Marker = localMarker };
                        up++;
                    }
                    else
                    {
                        await _server.DeleteChatAsync(id, ct);
                        state[id] = new Entry { Digest = "", Marker = localMarker };
                        removed++;
                    }
                }
                else if (!localChanged || !localExists)
                {
                    // 只有服务端变了，或者本机删了但另一台又改过（改过的赢）
                    if (remoteExists)
                    {
                        var snapshot = await PullAsync(id, ct);
                        if (snapshot is null)
                        {
                            failed++;
                            continue;
                        }
                        _store.ApplySnapshot(snapshot);
                        state[id] = new Entry { Digest = r!.Digest, Marker = MarkerOf(id) };
                        changed.Add(id);
                        down++;
                    }
                    else
                    {
                        _store.TrashFromSync(id);
                        state[id] = new Entry { Digest = "", Marker = MarkerOf(id) };
                        changed.Add(id);
                        removed++;
                    }
                }
                else if (!remoteExists)
                {
                    // 另一台删了、本机又改过：本机的传回去
                    var digest = await PushAsync(id, "", ct);
                    if (digest is null)
                    {
                        failed++;
                        continue;
                    }
                    state[id] = new Entry { Digest = digest, Marker = localMarker };
                    up++;
                }
                else
                {
                    // 两边都改过：合并，谁的消息都不丢
                    var theirs = await PullAsync(id, ct);
                    var mine = _store.ExportSnapshot(id);
                    if (theirs is null || mine is null)
                    {
                        failed++;
                        continue;
                    }
                    var merged = Merge(theirs, mine);
                    _store.ApplySnapshot(merged);
                    changed.Add(id);
                    down++;
                    var digest = r!.Digest;
                    if (merged.Messages.Count != theirs.Messages.Count)
                    {
                        digest = await PushAsync(id, r.Digest, ct);
                        if (digest is null)
                        {
                            failed++;
                            continue;
                        }
                        up++;
                    }
                    state[id] = new Entry { Digest = digest, Marker = MarkerOf(id) };
                }
            }
            catch (ChatConflictException)
            {
                failed++; // 另一台刚改过：下次先合并
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                error = ex.Message;
            }
        }
        SaveState(state);
        return new ChatSyncResult(true, up, down, removed, failed, more, error) { Changed = changed };
    }

    private string MarkerOf(string id) => _store.SyncMarkers().TryGetValue(id, out var m) ? m.Marker : "";

    private async Task<string?> PushAsync(string id, string baseDigest, CancellationToken ct)
    {
        var snapshot = _store.ExportSnapshot(id);
        if (snapshot is null)
        {
            return null;
        }
        return await _server.PutChatAsync(id, ConversationStore.SerializeSnapshot(snapshot), baseDigest, ct);
    }

    private async Task<ChatSnapshot?> PullAsync(string id, CancellationToken ct)
    {
        var got = await _server.GetChatAsync(id, ct);
        if (got is not { Deleted: false } found)
        {
            return null;
        }
        var snapshot = ConversationStore.ParseSnapshot(found.Data);
        // 只认 ID 对得上的（服务端也查过，不信它再查一遍）
        return snapshot is not null && snapshot.Id == id ? snapshot : null;
    }

    private Dictionary<string, Entry> LoadState()
    {
        try
        {
            if (File.Exists(_stateFile))
            {
                return JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_stateFile)) ?? new();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new Dictionary<string, Entry>(StringComparer.Ordinal);
    }

    private void SaveState(Dictionary<string, Entry> state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
        var tmp = _stateFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state));
        File.Move(tmp, _stateFile, overwrite: true);
    }
}
