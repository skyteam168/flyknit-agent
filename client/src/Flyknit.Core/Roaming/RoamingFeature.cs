using System.Text.Json;
using Flyknit.Core.Hosting;

namespace Flyknit.Core.Roaming;

/// <summary>
/// 跨电脑同步的界面方法（功能模块，docs/extension-architecture.md、docs/roaming.md）：
/// - roaming.status → { allowed, enabled, devices, lastAt, uploaded, downloaded, removed, failed, error }；
/// - roaming.sync → 马上同步一次，回同样的状态；
/// - roaming.memory { on } → 员工自己勾 / 取消「同步长期记忆」（还要安全中心 roaming_memory 开着，服务端再判断一次）。
/// allowed 只看这台电脑的安全中心开关（界面显不显示）；真正能不能同步、和谁同步由服务端判断（enabled、devices）。
/// </summary>
public sealed class RoamingFeature : IBridgeModule
{
    private readonly RoamingSync _sync;
    private readonly Func<bool> _allowed;
    private readonly Func<bool> _memoryAllowed;
    private readonly string? _choiceFile;

    /// <param name="memoryAllowed">安全中心 roaming_memory 开没开（界面显不显示勾选框）。</param>
    /// <param name="choiceFile">员工自己的选择存在哪（只存一个开关，不是安全设置）。</param>
    public RoamingFeature(RoamingSync sync, Func<bool> allowed, Func<bool>? memoryAllowed = null, string? choiceFile = null)
    {
        _sync = sync;
        _allowed = allowed;
        _memoryAllowed = memoryAllowed ?? (() => false);
        _choiceFile = choiceFile;
    }

    /// <summary>这次同步要不要带上长期记忆：IT 允许 + 员工自己勾了。默认不带。</summary>
    public bool MemoryOn => _memoryAllowed() && MemoryChosen;

    /// <summary>员工自己勾没勾「同步长期记忆」。</summary>
    public bool MemoryChosen
    {
        get
        {
            try
            {
                return _choiceFile is not null && File.Exists(_choiceFile)
                    && JsonDocument.Parse(File.ReadAllText(_choiceFile)).RootElement.TryGetProperty("memory", out var v) && v.ValueKind == JsonValueKind.True;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public void ChooseMemory(bool on)
    {
        if (_choiceFile is null)
        {
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_choiceFile)!);
        File.WriteAllText(_choiceFile, JsonSerializer.Serialize(new { memory = on }));
    }

    /// <summary>同步完（本机有东西被改了）时通知宿主刷新技能列表等。</summary>
    public Action<RoamingResult>? Synced { get; set; }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "roaming.status", "roaming.sync", "roaming.memory" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "roaming.status":
                return Status();
            case "roaming.sync":
                return await SyncNowAsync(ct);
            case "roaming.memory":
                if (!_memoryAllowed())
                {
                    return Status();
                }
                ChooseMemory(args.Bool("on"));
                return await SyncNowAsync(ct);
            default:
                return null;
        }
    }

    /// <summary>开关开着才同步；关着什么都不做。</summary>
    public async Task<object> SyncNowAsync(CancellationToken ct)
    {
        if (_allowed())
        {
            var result = await _sync.SyncAsync(ct);
            if (result.Downloaded + result.Removed > 0)
            {
                Synced?.Invoke(result);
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
