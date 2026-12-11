using LaunchDeck.Models;

namespace LaunchDeck.Services;

/// <summary>
/// v3.0.4（规则 R8/R9）：拖拽期间"被拖条目在网格中不可见"的可重放状态，不依赖 WPF，供契约测试。
///
/// R8：这是一份**持续状态**，不是拖起时的一次性赋值；图块任何重建（翻页三槽复用、
///     RefreshAfterStructureChange、抖动重播）之后都要能按这份状态重新施加，直到松手/取消。
/// R9：同一条目任意时刻只能有一个可见实例 —— 网格图块 opacity=0（或半透明）时
///     才由 DragLayer 幽灵代表它，两者不得并存。
///
/// 用引用相等比较：AppEntry 是 sealed class，默认即为引用相等，这里显式要求，避免将来
/// 给 AppEntry 加值相等后把"同名不同实例"错判成同一条。
/// </summary>
public sealed class DragHiddenState
{
    private readonly Dictionary<AppEntry, double> _items = new(ReferenceEqualityComparer.Instance);

    /// <summary>主拖项（单选时唯一条目 / 多选时的主拖项）的目标透明度：完全隐藏。</summary>
    public const double PrimaryOpacity = 0.0;

    /// <summary>多选整组时其余选中项的目标透明度：半透明提示"会被一起带走"（v3.0.4 保留该既有视觉，不改 0）。</summary>
    public const double GroupOpacity = 0.28;

    public int Count => _items.Count;

    /// <summary>
    /// 开始一次拖拽：清空上一次残留，按"主拖项 + 可选整组"重设应隐藏条目。
    /// 多选时主拖项用 <see cref="PrimaryOpacity"/>，其余用 <see cref="GroupOpacity"/>。
    /// </summary>
    public void Begin(AppEntry primary, IReadOnlyList<AppEntry>? group = null)
    {
        _items.Clear();
        if (primary is null) return;
        if (group is not { Count: > 1 })
        {
            _items[primary] = PrimaryOpacity;
            return;
        }
        foreach (var e in group)
            _items[e] = ReferenceEquals(e, primary) ? PrimaryOpacity : GroupOpacity;
    }

    /// <summary>该条目拖拽期间应施加的目标透明度。</summary>
    public bool TryGetOpacity(AppEntry entry, out double opacity)
        => _items.TryGetValue(entry, out opacity);

    /// <summary>当前所有应隐藏条目（供 ApplyDragHiddenVisual 重放）。</summary>
    public IEnumerable<KeyValuePair<AppEntry, double>> Entries => _items;

    /// <summary>松手/取消：解除隐藏状态。</summary>
    public void Clear() => _items.Clear();
}
