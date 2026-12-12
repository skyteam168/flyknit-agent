using Flyknit.Core.Hosting;

namespace Flyknit.Core.Security;

/// <summary>
/// 「自动审核」的界面桥模块（权限菜单里的开关）：IT 在安全中心打开 auto_review 后员工才能打开；
/// 打开以后本来要弹窗的确认先交给 AI 审核员（<see cref="ActionReview"/>）。IT 关掉时开关自动失效（员工的选择保留，不生效）。
/// </summary>
public sealed class AutoReviewFeature : IBridgeModule
{
    private readonly Func<bool> _allowed;
    private readonly Func<bool> _get;
    private readonly Action<bool> _set;

    public AutoReviewFeature(Func<bool> allowed, Func<bool> get, Action<bool> set)
    {
        _allowed = allowed;
        _get = get;
        _set = set;
    }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "review.get", "review.set" };

    /// <summary>这一刻要不要给任务配审核员：IT 允许而且员工打开了。</summary>
    public bool Active => _allowed() && _get();

    public Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        var allowed = _allowed();
        if (method == "review.set")
        {
            if (!allowed)
            {
                return Task.FromResult<object?>(new { ok = false, allowed = false, on = false });
            }
            _set(args.Bool("on"));
        }
        return Task.FromResult<object?>(new { ok = true, allowed, on = allowed && _get() });
    }
}
