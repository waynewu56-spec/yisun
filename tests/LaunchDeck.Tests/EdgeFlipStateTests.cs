using System;
using LaunchDeck.Services;
using Xunit;

namespace LaunchDeck.Tests;

/// <summary>
/// v3.0.4（规则 R11/R12/R13）贴边翻页计时状态机契约：
/// 心跳自驱、双驱动幂等、连续翻页、动画暂停、冷却、离开清零。
/// </summary>
public class EdgeFlipStateTests
{
    private static readonly DateTime T0 = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void 停住不动靠心跳推进_到点自动翻页()
    {
        var s = new EdgeFlipState(dwellMs: 340, cooldownMs: 150);

        // 刚进入：只启动计时，不翻
        var enter = s.Sample(T0, atLeft: false, atRight: true, animating: false);
        Assert.False(enter.ShouldFlip);
        Assert.Equal(1, enter.Direction);

        // 之后没有任何"MouseMove"事件，只有心跳带 now 前进；进度单调增长
        var mid = s.Sample(T0.AddMilliseconds(170), false, true, false);
        Assert.True(mid.Progress > 0 && mid.Progress < 1);
        Assert.False(mid.ShouldFlip);

        var due = s.Sample(T0.AddMilliseconds(341), false, true, false);
        Assert.True(due.ShouldFlip);
    }

    [Fact]
    public void 同帧多次采样幂等_不会重置计时()
    {
        var s = new EdgeFlipState(dwellMs: 340, cooldownMs: 150);
        s.Sample(T0, false, true, false);

        // 心跳与 MouseMove 同帧重复采样：起点只在"刚进入"设一次
        var a = s.Sample(T0.AddMilliseconds(200), false, true, false);
        var b = s.Sample(T0.AddMilliseconds(200), false, true, false);
        Assert.Equal(a.Progress, b.Progress);
        Assert.False(b.ShouldFlip);

        // 起点没被第二次 Sample 重置：341ms 仍到点
        Assert.True(s.Sample(T0.AddMilliseconds(341), false, true, false).ShouldFlip);
    }

    [Fact]
    public void 连续翻页_翻后重新蓄力_再过一个dwell再翻()
    {
        var s = new EdgeFlipState(dwellMs: 340, cooldownMs: 150);
        s.Sample(T0, false, true, false);

        // 第一次到点
        Assert.True(s.Sample(T0.AddMilliseconds(341), false, true, false).ShouldFlip);
        // 刚翻完的下一帧：起点已重置，不翻
        Assert.False(s.Sample(T0.AddMilliseconds(360), false, true, false).ShouldFlip);
        // 再过 340ms（离开未发生）：第二次到点 —— R12 连续翻页
        Assert.True(s.Sample(T0.AddMilliseconds(700), false, true, false).ShouldFlip);
    }

    [Fact]
    public void 动画期间暂停计时_动画耗时不计入dwell()
    {
        var s = new EdgeFlipState(dwellMs: 340, cooldownMs: 150);
        s.Sample(T0, false, true, false);
        // 200ms 时开始翻页动画
        s.Sample(T0.AddMilliseconds(200), false, true, false);
        // 动画 300ms 期间多次心跳：起点被后移，不应到点
        Assert.False(s.Sample(T0.AddMilliseconds(300), false, true, true).ShouldFlip);
        Assert.False(s.Sample(T0.AddMilliseconds(400), false, true, true).ShouldFlip);
        Assert.False(s.Sample(T0.AddMilliseconds(500), false, true, true).ShouldFlip);
        // 动画结束后，按扣掉动画时长后的 dwell 继续：加 150ms（累计非动画 350ms）到点
        Assert.True(s.Sample(T0.AddMilliseconds(650), false, true, false).ShouldFlip);
    }

    [Fact]
    public void 离开边缘清零_冷却防止过快连翻()
    {
        var s = new EdgeFlipState(dwellMs: 100, cooldownMs: 150);
        s.Sample(T0, false, true, false);
        Assert.True(s.Sample(T0.AddMilliseconds(101), false, true, false).ShouldFlip);
        // dwell 很短（100ms）但冷却 150ms 生效：刚翻完 50ms 不到点翻第二次
        Assert.False(s.Sample(T0.AddMilliseconds(151), false, true, false).ShouldFlip);
        // 离开边缘：进度清零
        var left = s.Sample(T0.AddMilliseconds(200), atLeft: false, atRight: false, animating: false);
        Assert.Equal(0, left.Direction);
        Assert.Equal(0, left.Progress);
    }
}
