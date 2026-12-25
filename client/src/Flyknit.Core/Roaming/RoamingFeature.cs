using System.Text.Json;
using Flyknit.Core.Hosting;

namespace Flyknit.Core.Roaming;

/// <summary>
/// 跨电脑同步的界面方法（功能模块，docs/extension-architecture.md、docs/roaming.md）：
/// - roaming.status → { allowed, enabled, devices, lastAt, uploaded, downloaded, removed, failed, error }；
/// - roaming.sync → 马上同步一次，回同样的状态；
/// - roaming.memory { on } → 员工自己勾 / 取消「同步长期记忆」（还要安全中心 roaming_memory 开着，服务端再判断一次）；
/// - roaming.chats { on } → 员工自己取消 / 恢复「同步对话记录」（IT 打开 roaming_chats 后默认同步）。
/// 模板（第四期）随第一期那套一起同步，IT 打开 roaming_templates 就同步，没有员工自己的勾选框。
/// allowed 只看这台电脑的安全中心开关（界面显不显示）；真正能不能同步、和谁同步由服务端判断（enabled、devices）。
/// </summary>
public sealed class RoamingFeature : IBridgeModule
{
    private readonly RoamingSync _sync;
    private readonly Func<bool> _allowed;
    private readonly Func<bool> _memoryAllowed;
    private readonly string? _choiceFile;
    private readonly ChatRoamingSync? _chats;
    private readonly Func<bool> _chatsAllowed;

    /// <param name="memoryAllowed">安全中心 roaming_memory 开没开（界面显不显示勾选框）。</param>
    /// <param name="choiceFile">员工自己的选择存在哪（只存一个开关，不是安全设置）。</param>
    /// <param name="chats">对话记录同步（第三期）；null = 这个宿主不同步对话。</param>
    /// <param name="chatsAllowed">安全中心 roaming_chats 开没开。</param>
    public RoamingFeature(RoamingSync sync, Func<bool> allowed, Func<bool>? memoryAllowed = null, string? choiceFile = null,
        ChatRoamingSync? chats = null, Func<bool>? chatsAllowed = null)
    {
        _sync = sync;
        _allowed = allowed;
        _memoryAllowed = memoryAllowed ?? (() => false);
        _choiceFile = choiceFile;
        _chats = chats;
        _chatsAllowed = chatsAllowed ?? (() => false);
    }

    /// <summary>这次同步要不要带上对话记录：IT 允许 + 员工没取消（默认同步）。</summary>
    public bool ChatsOn => _chats is not null && _allowed() && _chatsAllowed() && ChatsChosen;

    /// <summary>员工有没有取消「同步对话记录」（没选过 = 同步）。</summary>
    public bool ChatsChosen => ReadChoice("chats") ?? true;

    /// <summary>对话同步后本机有对话被改了：宿主刷新对话列表。</summary>
    public Action<IReadOnlyList<string>>? ChatsChanged { get; set; }

    /// <summary>界面上显不显示「模板也会同步」：安全中心 roaming_templates 开着、个人资产也开着（宿主给）。</summary>
    public Func<bool> TemplatesAllowed { get; init; } = () => false;

    /// <summary>这次同步要不要带上长期记忆：IT 允许 + 员工自己勾了。默认不带。</summary>
    public bool MemoryOn => _memoryAllowed() && MemoryChosen;

    /// <summary>员工自己勾没勾「同步长期记忆」。</summary>
    public bool MemoryChosen => ReadChoice("memory") ?? false;

    public void ChooseMemory(bool on) => WriteChoice("memory", on);

    public void ChooseChats(bool on) => WriteChoice("chats", on);

    private bool? ReadChoice(string key)
    {
        try
        {
            if (_choiceFile is not null && File.Exists(_choiceFile)
                && JsonDocument.Parse(File.ReadAllText(_choiceFile)).RootElement.TryGetProperty(key, out var v)
                && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return v.ValueKind == JsonValueKind.True;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private void WriteChoice(string key, bool on)
    {
        if (_choiceFile is null)
        {
            return;
        }
        var choices = new Dictionary<string, bool>();
        foreach (var k in new[] { "memory", "chats" })
        {
            if (ReadChoice(k) is { } v)
            {
                choices[k] = v;
            }
        }
        choices[key] = on;
        Directory.CreateDirectory(Path.GetDirectoryName(_choiceFile)!);
        File.WriteAllText(_choiceFile, JsonSerializer.Serialize(choices));
    }

    /// <summary>同步完（本机有东西被改了）时通知宿主刷新技能列表等。</summary>
    public Action<RoamingResult>? Synced { get; set; }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "roaming.status", "roaming.sync", "roaming.memory", "roaming.chats" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "roaming.status":
                return Status();
            case "roaming.sync":
                return await SyncNowAsync(ct, manual: true);
            case "roaming.memory":
                if (!_memoryAllowed())
                {
                    return Status();
                }
                ChooseMemory(args.Bool("on"));
                return await SyncNowAsync(ct);
            case "roaming.chats":
                if (_chats is null || !_chatsAllowed())
                {
                    return Status();
                }
                ChooseChats(args.Bool("on"));
                return await SyncNowAsync(ct, manual: true);
            default:
                return null;
        }
    }

    /// <summary>开关开着才同步；关着什么都不做。</summary>
    /// <param name="manual">员工点了「立即同步」：对话一次多处理几批（第一次打开时可能有几百个）。后台定时同步只处理一批。</param>
    public async Task<object> SyncNowAsync(CancellationToken ct, bool manual = false)
    {
        if (_allowed())
        {
            var result = await _sync.SyncAsync(ct);
            if (result.Downloaded + result.Removed > 0)
            {
                Synced?.Invoke(result);
            }
            if (ChatsOn)
            {
                for (var round = 0; round < (manual ? 5 : 1); round++)
                {
                    var chats = await _chats!.SyncAsync(ct);
                    if (chats.Changed.Count > 0)
                    {
                        ChatsChanged?.Invoke(chats.Changed);
                    }
                    if (!chats.More)
                    {
                        break;
                    }
                }
            }
        }
        return Status();
    }

    public object Status()
    {
        var last = _allowed() ? _sync.Last : null;
        return new
        {
            allowed = _allowed(),
            memoryAllowed = _allowed() && _memoryAllowed(),
            memory = MemoryChosen,
            chatsAllowed = _chats is not null && _allowed() && _chatsAllowed(),
            chats = ChatsChosen,
            templatesAllowed = _allowed() && TemplatesAllowed(),
            chatResult = ChatsOn && _chats!.Last is { Enabled: true } c
                ? new { uploaded = c.Uploaded, downloaded = c.Downloaded, removed = c.Removed, failed = c.Failed, more = c.More, error = c.Error ?? "" }
                : null,
            enabled = last?.Enabled ?? false,
            devices = last?.Devices ?? Array.Empty<string>(),
            lastAt = last is null ? null : _sync.LastAt?.ToString("O"),
            uploaded = last?.Uploaded ?? 0,
            downloaded = last?.Downloaded ?? 0,
            removed = last?.Removed ?? 0,
            failed = last?.Failed ?? 0,
            error = last?.Error ?? "",
        };
    }
}
