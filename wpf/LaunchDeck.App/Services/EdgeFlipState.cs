using System;

namespace LaunchDeck.Services;

/// <summary>
/// v3.0.4（规则 R11/R12/R13）：拖拽贴边翻页的计时状态机，不依赖 WPF，供契约测试。
///
/// R11：计时由固定心跳推进，不依赖鼠标是否继续移动 —— 所以 Sample 只看 (now, inZone)，
///      不看"这帧有没有 MouseMove"；只要 now 在走，dwell 就在走，到点自动翻。
/// R12：连续翻页 —— 翻页后不锁死（不是"离开再回来才重新武装"），而是把起点重置到 now
///      重新蓄力；额外用 CooldownMs 防止 dweller 参数调太小时翻得过快。
/// R13：DwellMs / CooldownMs 均为可配置常量。
///
/// 幂等性（方案 §4.5 step 2）：_dwellFrom 只在"从区外进入区内"的那一帧设置，
/// 心跳（40ms）与 MouseMove（每帧）即使同帧多次 Sample，也只会认第一次为"刚进入"，
/// 之后只是读同一个起点算 dwell，不会互相把计时重置掉。
/// </summary>
public sealed class EdgeFlipState
{
    /// <summary>默认蓄力时长（方案 R13：保持 340ms，可后续调 320）。</summary>
    public const int DefaultDwellMs = 340;

    /// <summary>连续翻页冷却（方案风险登记：防止一停就连翻过头）。</summary>
    public const int DefaultCooldownMs = 150;

    private bool _inside;
    private DateTime _dwellFrom = DateTime.MinValue;
    private DateTime _lastFlipAt = DateTime.MinValue;
    private DateTime _lastSampleAt = DateTime.MinValue;

    public int DwellMs { get; }
    public int CooldownMs { get; }

    public EdgeFlipState(int dwellMs = DefaultDwellMs, int cooldownMs = DefaultCooldownMs)
    {
        DwellMs = Math.Max(1, dwellMs);
        CooldownMs = Math.Max(0, cooldownMs);
    }

    /// <summary>本次采样结果：方向、光带进度、是否翻页。</summary>
    public readonly record struct SampleResult(int Direction, double Progress, bool ShouldFlip);

    /// <summary>
    /// 推进一次边缘计时。
    /// </summary>
    /// <param name="now">当前时刻（UTC）。</param>
    /// <param name="atLeft">指针是否进入左边缘感应区。</param>
    /// <param name="atRight">指针是否进入右边缘感应区。</param>
    /// <param name="animating">翻页动画是否进行中（期间暂停计时）。</param>
    public SampleResult Sample(DateTime now, bool atLeft, bool atRight, bool animating)
    {
        // 本次采样与上次之间的真实间隔。动画期间用把起点整体后移同样时长的方式"暂停计时"，
        // 这样动画耗时不计入 dwell；基于差值累加，双驱动同帧重复调用也不会多扣。
        var dt = _lastSampleAt == DateTime.MinValue ? TimeSpan.Zero : now - _lastSampleAt;
        if (dt < TimeSpan.Zero) dt = TimeSpan.Zero;
        _lastSampleAt = now;

        if (!atLeft && !atRight)
        {
            _inside = false;
            _dwellFrom = DateTime.MinValue;
            return new SampleResult(0, 0, false);
        }

        var dir = atLeft ? -1 : 1;
        if (!_inside)
        {
            // 只在"刚进入"时设起点 —— 心跳与 MouseMove 双驱动的幂等关键。
            _inside = true;
            _dwellFrom = now;
            return new SampleResult(dir, 0, false);
        }

        if (animating)
        {
            // R12：动画期间暂停计时，把起点后移本帧间隔（等效扣掉动画耗时）。
            _dwellFrom += dt;
        }

        var dwellMs = (now - _dwellFrom).TotalMilliseconds;
        var progress = Math.Clamp(dwellMs / DwellMs, 0, 1);

        if (dwellMs < DwellMs) return new SampleResult(dir, progress, false);

        // 冷却：翻页后即使 dwell 已满，也要再等 CooldownMs（默认 150ms < DwellMs 340ms，
        // 平常不生效；仅在把 DwellMs 调到很小时兜底，避免一停就连翻数页过头）。
        var sinceFlip = _lastFlipAt == DateTime.MinValue
            ? double.MaxValue
            : (now - _lastFlipAt).TotalMilliseconds;
        if (sinceFlip < CooldownMs) return new SampleResult(dir, progress, false);

        // 到点：翻页，起点重置到 now 重新蓄力（R12 连续翻页），光带进度归零。
        _dwellFrom = now;
        _lastFlipAt = now;
        return new SampleResult(dir, 0, true);
    }

    /// <summary>拖拽结束/取消：清空全部计时状态，下次进入重新蓄力。</summary>
    public void Reset()
    {
        _inside = false;
        _dwellFrom = DateTime.MinValue;
        _lastFlipAt = DateTime.MinValue;
        _lastSampleAt = DateTime.MinValue;
    }
}
