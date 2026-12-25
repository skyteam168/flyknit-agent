using Flyknit.Core.Hosting;

namespace Flyknit.Core.Roaming;

/// <summary>
/// 跨电脑同步的界面方法（功能模块，docs/extension-architecture.md、docs/roaming.md）：
/// - roaming.status → { allowed, enabled, devices, lastAt, uploaded, downloaded, removed, failed, error }；
/// - roaming.sync → 马上同步一次，回同样的状态。
/// allowed 只看这台电脑的安全中心开关（界面显不显示）；真正能不能同步、和谁同步由服务端判断（enabled、devices）。
/// </summary>
public sealed class RoamingFeature : IBridgeModule
{
    private readonly RoamingSync _sync;
    private readonly Func<bool> _allowed;

    public RoamingFeature(RoamingSync sync, Func<bool> allowed)
    {
        _sync = sync;
        _allowed = allowed;
    }

    /// <summary>同步完（本机有东西被改了）时通知宿主刷新技能列表等。</summary>
    public Action<RoamingResult>? Synced { get; set; }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "roaming.status", "roaming.sync" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct) => method switch
    {
        "roaming.status" => Status(),
        "roaming.sync" => await SyncNowAsync(ct),
        _ => null,
    };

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
