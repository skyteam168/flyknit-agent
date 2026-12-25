namespace Flyknit.Core.Context;

/// <summary>
/// 自动压缩线：多少 token 时把较早的对话压成摘要。
/// IT 在安全中心定「自动」用多少（context_compact_at）和员工最多能选到多少（context_compact_max），
/// 员工在「会话信息」里自己选；单位都是万 token。
/// </summary>
public static class CompactLine
{
    /// <summary>员工可以选的压缩线（万 token）。0 = 自动（用 IT 定的）。</summary>
    public static readonly int[] Choices = { 0, 10, 20, 40, 60, 80 };

    /// <summary>IT 没配时「自动」用的压缩线（万）。</summary>
    public const int DefaultAutoWan = 20;

    /// <summary>IT 没配时员工最多能选到的压缩线（万）。</summary>
    public const int DefaultMaxWan = 80;

    /// <summary>
    /// 算出实际的压缩线（token），0 = 按模型上下文长度的比例（老办法）。
    /// </summary>
    /// <param name="chosenWan">员工选的（万），0 = 自动。</param>
    /// <param name="autoWan">IT 定的「自动」（万），0 = 按模型上下文长度的比例。</param>
    /// <param name="maxWan">员工最多能选到的（万），0 = 不让员工自己选。「自动」也不超过它。</param>
    public static int Resolve(int chosenWan, int autoWan, int maxWan)
    {
        chosenWan = Math.Max(0, chosenWan);
        autoWan = Math.Max(0, autoWan);
        maxWan = Math.Max(0, maxWan);
        var wan = chosenWan > 0 && maxWan > 0 ? Math.Min(chosenWan, maxWan) : autoWan;
        if (maxWan > 0 && (wan == 0 || wan > maxWan))
        {
            wan = maxWan;
        }
        return (int)Math.Min(int.MaxValue, wan * 10_000L);
    }

    /// <summary>员工这次能选的档位（不超过 IT 上限；IT 不让选时只有「自动」）。</summary>
    public static IReadOnlyList<int> Allowed(int maxWan) =>
        maxWan <= 0 ? new[] { 0 } : Choices.Where(c => c <= maxWan).ToArray();
}
