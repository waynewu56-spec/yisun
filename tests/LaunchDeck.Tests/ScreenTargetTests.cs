using LaunchDeck.Services;
using Xunit;

namespace LaunchDeck.Tests;

/// <summary>
/// v3.0.0（需求①）：目标屏选择契约。
///
/// 全部喂构造出来的 <see cref="MonitorInfo"/>，不依赖真实多屏环境 ——
/// CI 上只有一块虚拟屏，但"鼠标在哪块屏 → 唤起哪块屏"这条判定必须可回归。
/// </summary>
public class ScreenTargetTests
{
    private static MonitorInfo Primary() => new(1, @"\\.\DISPLAY1", true, 0, 0, 1920, 1080, 1.0);

    /// <summary>上下叠放（用户场景）：主屏在上 1920×1080@100，副屏在下 2560×1440@125</summary>
    private static MonitorInfo Below() => new(2, @"\\.\DISPLAY2", false, 0, 1080, 2560, 1440, 1.25);

    /// <summary>左右并排 + 副屏在左（负坐标）：主屏 1920@100，副屏在左 1920@150</summary>
    private static MonitorInfo LeftSide() => new(2, @"\\.\DISPLAY2", false, -1920, 0, 1920, 1080, 1.5);

    private static List<MonitorInfo> Stacked() => new() { Primary(), Below() };

    [Fact]
    public void 鼠标在副屏时命中副屏()
    {
        var m = ScreenTarget.FromPoint(Stacked(), 100, 1200);
        Assert.NotNull(m);
        Assert.Equal(2, m!.Value.Index);
    }

    [Fact]
    public void 鼠标在主屏时命中主屏()
    {
        var m = ScreenTarget.FromPoint(Stacked(), 100, 100);
        Assert.NotNull(m);
        Assert.Equal(1, m!.Value.Index);
    }

    [Fact]
    public void 鼠标在副屏左上角一像素内也算副屏()
    {
        // 边界闭合规则：x ∈ [X, Right)，y ∈ [Y, Bottom)
        Assert.Equal(2, ScreenTarget.FromPoint(Stacked(), 0, 1080)!.Value.Index);
    }

    [Fact]
    public void 屏外坐标回落最近屏()
    {
        // 负坐标（副屏在左侧的布局之外）→ 取最近的一块，而不是 null
        var m = ScreenTarget.FromPoint(Stacked(), -400, 1200);
        Assert.NotNull(m);
        Assert.Equal(2, m!.Value.Index);   // 副屏从 y=1080 起，比主屏近
    }

    [Fact]
    public void 副屏在左侧时负坐标也能命中()
    {
        var monitors = new List<MonitorInfo> { Primary(), LeftSide() };
        var m = ScreenTarget.FromPoint(monitors, -100, 500);
        Assert.Equal(2, m!.Value.Index);
    }

    [Fact]
    public void 跟随鼠标策略解出鼠标所在屏且不标记回落()
    {
        var m = ScreenTarget.Resolve(ScreenTarget.FollowMouse, Stacked(), 100, 1200, out var fellBack);
        Assert.Equal(2, m!.Value.Index);
        Assert.False(fellBack);
    }

    [Fact]
    public void 固定屏策略与鼠标位置无关()
    {
        var m = ScreenTarget.Resolve("2", Stacked(), 100, 100, out var fellBack);
        Assert.Equal(2, m!.Value.Index);
        Assert.False(fellBack);
    }

    [Fact]
    public void 固定的屏已断连时回落主屏并标记回落()
    {
        var onlyPrimary = new List<MonitorInfo> { Primary() };
        var m = ScreenTarget.Resolve("2", onlyPrimary, 100, 100, out var fellBack);
        Assert.Equal(1, m!.Value.Index);
        Assert.True(fellBack);
    }

    [Fact]
    public void 没有屏信息时返回空而不是抛异常()
    {
        var m = ScreenTarget.Resolve(ScreenTarget.FollowMouse, new List<MonitorInfo>(), 0, 0, out var fellBack);
        Assert.Null(m);
        Assert.False(fellBack);
        Assert.Null(ScreenTarget.FromPoint(new List<MonitorInfo>(), 0, 0));
        Assert.Null(ScreenTarget.Primary(new List<MonitorInfo>()));
        Assert.Equal("", ScreenTarget.Signature(new List<MonitorInfo>()));
    }

    [Theory]
    [InlineData(null, "mouse")]
    [InlineData("", "mouse")]
    [InlineData("   ", "mouse")]
    [InlineData("mouse", "mouse")]
    [InlineData("MOUSE", "mouse")]
    [InlineData("1", "1")]
    [InlineData(" 3 ", "3")]
    [InlineData("0", "mouse")]
    [InlineData("10", "mouse")]
    [InlineData("-1", "mouse")]
    [InlineData("abc", "mouse")]
    [InlineData("never", "mouse")]
    public void 配置值规范化收敛到鼠标或屏号(string? input, string expect)
    {
        Assert.Equal(expect, ScreenTarget.NormalizeChoice(input));
    }

    [Fact]
    public void 屏号只认一到九()
    {
        Assert.True(ScreenTarget.TryParseIndex("1", out var one));
        Assert.Equal(1, one);
        Assert.True(ScreenTarget.TryParseIndex("9", out var nine));
        Assert.Equal(9, nine);
        Assert.False(ScreenTarget.TryParseIndex("0", out _));
        Assert.False(ScreenTarget.TryParseIndex("10", out _));
        Assert.False(ScreenTarget.TryParseIndex("", out _));
        Assert.False(ScreenTarget.TryParseIndex(null, out _));
    }

    [Fact]
    public void DIP换成按每块屏自己的DPI()
    {
        var below = Below();
        // 2560 物理 @125% = 2048 DIP；决不能拿主屏的 1.0 去算（那就是"用主屏参数算副屏"的老 bug）
        Assert.Equal(2048, below.DipW, 3);
        Assert.Equal(1152, below.DipH, 3);
        Assert.Equal(1920, Primary().DipW, 3);
    }

    [Fact]
    public void 屏幕指纹随屏数与几何变化()
    {
        var two = ScreenTarget.Signature(Stacked());
        var one = ScreenTarget.Signature(new List<MonitorInfo> { Primary() });
        var wider = ScreenTarget.Signature(new List<MonitorInfo> { Primary(), Below() with { Width = 1920 } });

        Assert.NotEqual(one, two);
        Assert.NotEqual(two, wider);
        // 同一份配置必须给出同一个指纹（否则每次唤起都会重弹引导）
        Assert.Equal(two, ScreenTarget.Signature(Stacked()));
    }

    [Fact]
    public void 矩形包含判定左闭右开()
    {
        var p = Primary();
        Assert.True(p.Contains(0, 0));
        Assert.True(p.Contains(1919, 1079));
        Assert.False(p.Contains(1920, 1079));
        Assert.False(p.Contains(0, 1080));
    }

    [Fact]
    public void 真实枚举至少给出一块屏且主屏为1号()
    {
        var monitors = ScreenTarget.Enumerate();
        Assert.NotEmpty(monitors);
        Assert.Equal(1, monitors[0].Index);
        // CI 上没有主屏标记时按第一块兜底，不能返回 null
        Assert.NotNull(ScreenTarget.Primary(monitors));
    }
}
