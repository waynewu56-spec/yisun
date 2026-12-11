using LaunchDeck.Services;
using Xunit;

namespace LaunchDeck.Tests;

/// <summary>
/// v3.0.3（规则 R5/R6/R7）入夹"所见即所得"契约：
/// 邻格文件夹不得被误收；图块外扩带 ≤12px 且不超过格短边 25%。
/// </summary>
public class FolderDropPolicyTests
{
    [Fact]
    public void 落点在普通图标格时_邻格文件夹绝不入夹()
    {
        // R7：落点是普通图标 A、邻格是文件夹 B —— 无论 B 是否存在，都不得改成入夹
        var landedOnPlainIcon = true;
        var neighborIsFolder = true;

        Assert.False(FolderDropPolicy.AllowNeighborFolderCapture(landedOnPlainIcon, neighborIsFolder));
        Assert.False(FolderDropPolicy.AllowNeighborFolderCapture(landedOnPlainIcon, false));
    }

    [Fact]
    public void 图块外扩带_12px内命中_超出不入夹()
    {
        // 图块本体 60×60，位于 (100,100)
        const double left = 100, top = 100, w = 60, h = 60;
        var expand = FolderDropPolicy.EffectiveExpandPx(cellShortSide: 96); // min(12, 96*0.25=24) = 12

        Assert.Equal(12, expand);
        // 图块中心 → 命中
        Assert.True(FolderDropPolicy.IsInTileBand(130, 130, left, top, w, h, expand));
        // 右外扩 12px 边界上 → 命中（含边界）
        Assert.True(FolderDropPolicy.IsInTileBand(172, 130, left, top, w, h, expand));
        // 右外扩 16px → 超出，不入夹（隔了一格的位置）
        Assert.False(FolderDropPolicy.IsInTileBand(176, 130, left, top, w, h, expand));
        // 上外扩 13px → 超出
        Assert.False(FolderDropPolicy.IsInTileBand(130, 87, left, top, w, h, expand));
    }

    [Fact]
    public void 外扩带上限不超过格短边四分之一()
    {
        // 密集模式：格短边 40px → 25% = 10px，外扩须从 12 收窄到 10
        Assert.Equal(10, FolderDropPolicy.EffectiveExpandPx(cellShortSide: 40));
        // 常规模式：格短边 96px → 25% = 24px > 12，取 12
        Assert.Equal(12, FolderDropPolicy.EffectiveExpandPx(cellShortSide: 96));
        // 非法尺寸 → 0，不外扩
        Assert.Equal(0, FolderDropPolicy.EffectiveExpandPx(cellShortSide: 0));

        // 外扩为 0 时，落在图块外即不入夹
        Assert.False(FolderDropPolicy.IsInTileBand(170, 130, 100, 100, 60, 60, 0));
        // 图块尺寸无效（≤0）时一律 false —— 看不见的目标不可入夹
        Assert.False(FolderDropPolicy.IsInTileBand(130, 130, 100, 100, 0, 60, 12));
    }
}
