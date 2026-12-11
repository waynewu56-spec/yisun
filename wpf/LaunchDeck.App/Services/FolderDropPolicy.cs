namespace LaunchDeck.Services;

/// <summary>
/// v3.0.3（规则 R5/R6/R7）：入夹"所见即所得"判定的纯几何/决策逻辑，不依赖 WPF，供契约测试。
///
/// R5：只允许四条"用户已看见反馈"的入夹路径（合并预览 / 掀开 / 图块本体命中 / 展开卡片），
///     禁止落点在普通图标格时靠"左右邻格扫描"把文件夹当落点。
/// R6：文件夹图块间隙容错从"整格"收窄为"图块外接框外扩 ≤ 12px"，且不得超过格短边 25%。
/// R7：普通图标之间的落点恒定执行插入顺延/换位，任何情况下不得因邻格有文件夹改成入夹。
/// </summary>
public static class FolderDropPolicy
{
    /// <summary>图块外接框允许的外扩带宽（DIP）。</summary>
    public const double TileExpandPx = 12.0;

    /// <summary>外扩带宽上限占格短边的比例（方案 §4.4 注：不得超过 25%）。</summary>
    public const double MaxExpandRatioOfCellShortSide = 0.25;

    /// <summary>实际生效的外扩带宽：12px 与"格短边 25%"取小者，且不为负。</summary>
    public static double EffectiveExpandPx(double cellShortSide)
        => Math.Min(TileExpandPx, Math.Max(0, cellShortSide) * MaxExpandRatioOfCellShortSide);

    /// <summary>
    /// 落点 (px,py) 是否落在图块外接框 (left,top,width,height) 外扩 expand 之内（含边界）。
    /// 图块尺寸无效（≤0）时一律 false，即"看不见的目标不可入夹"。
    /// </summary>
    public static bool IsInTileBand(
        double px, double py,
        double left, double top, double width, double height,
        double expand)
    {
        if (width <= 0 || height <= 0) return false;
        var e = Math.Max(0, expand);
        return px >= left - e && px <= left + width + e
            && py >= top - e && py <= top + height + e;
    }

    /// <summary>
    /// R7 契约：落点在普通图标格时，邻格是否为文件夹都不得改成入夹（恒 false）。
    /// 保留显式签名是为了让"邻格文件夹不被误收"成为可断言的契约，而非散落在 WPF 私有方法里。
    /// </summary>
    public static bool AllowNeighborFolderCapture(bool landedOnPlainIcon, bool neighborIsFolder)
        => false;
}
