using Flyknit.Core.Context;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>审计 C-06：token 估算校准两个方向都校，往小更慢、有下限。</summary>
public class ContextCalibrationTests
{
    [Fact]
    public void UnderestimatesAreCorrectedAtOnce()
    {
        Assert.Equal(1.5, ContextManager.Calibrate(1.0, 1500, 1000), 3);
        Assert.Equal(3.0, ContextManager.Calibrate(1.0, 9000, 1000), 3);   // 上限 3 倍
    }

    [Fact]
    public void OverestimatesComeDownHalfWayEachTimeButNotBelowTheFloor()
    {
        // 以前最低只到 1.0：模型分词更省时一直估多，压缩线没到就压缩
        var c = ContextManager.Calibrate(1.0, 600, 1000);
        Assert.Equal(0.85, c, 3);                                          // 1.0 → 0.85（一半）
        c = ContextManager.Calibrate(c, 600, 1000);
        Assert.Equal(0.775, c, 3);
        for (var i = 0; i < 20; i++) c = ContextManager.Calibrate(c, 100, 1000);
        Assert.True(c >= ContextManager.MinCalibration - 1e-9);            // 不低于 0.7
        Assert.Equal(ContextManager.MinCalibration, c, 3);
    }

    [Fact]
    public void AfterBeingHighItComesDownGradually()
    {
        Assert.Equal(1.25, ContextManager.Calibrate(1.5, 1000, 1000), 3);  // 1.5 → 1.25，不是一下回到 1.0
    }
}
