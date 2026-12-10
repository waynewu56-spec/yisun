namespace LaunchDeck.Services;

/// <summary>
/// 整理模式多选移动的纯布局：按原相对顺序抽出选中项，再在落点连续插入。
/// 不依赖 WPF，便于契约测试。
/// </summary>
public static class MultiSelectLayout
{
    /// <summary>
    /// 把 <paramref name="orderedMoving"/>（已按 slots 顺序）从列表抽出，
    /// 再以原列表中的 <paramref name="destAbs"/> 为落点连续插入；逐页压紧空洞。
    /// </summary>
    public static List<T> MoveBlock<T>(
        IReadOnlyList<T> slots,
        IReadOnlyList<T> orderedMoving,
        int destAbs,
        int pageSize,
        Func<T> createHole,
        Func<T, bool> isHole)
        where T : class
    {
        if (slots.Count == 0 || orderedMoving.Count == 0)
            return slots.ToList();

        pageSize = Math.Max(1, pageSize);
        var moveSet = new HashSet<T>(orderedMoving);
        destAbs = Math.Clamp(destAbs, 0, slots.Count);

        var removedBefore = 0;
        for (var i = 0; i < destAbs && i < slots.Count; i++)
        {
            if (moveSet.Contains(slots[i])) removedBefore++;
        }

        var remaining = new List<T>(slots.Count);
        foreach (var s in slots)
        {
            if (!moveSet.Contains(s)) remaining.Add(s);
        }

        var destAdj = Math.Clamp(destAbs - removedBefore, 0, remaining.Count);
        remaining.InsertRange(destAdj, orderedMoving);
        return PackPages(remaining, pageSize, createHole, isHole);
    }

    /// <summary>每页内把非空洞条目顶到页首，页尾补洞；裁掉末尾空洞页。</summary>
    public static List<T> PackPages<T>(
        List<T> slots,
        int pageSize,
        Func<T> createHole,
        Func<T, bool> isHole)
        where T : class
    {
        pageSize = Math.Max(1, pageSize);
        if (slots.Count == 0) return slots;

        var result = new List<T>(slots.Count);
        for (var start = 0; start < slots.Count; start += pageSize)
        {
            var end = Math.Min(slots.Count, start + pageSize);
            var solids = new List<T>(pageSize);
            for (var i = start; i < end; i++)
            {
                if (!isHole(slots[i])) solids.Add(slots[i]);
            }

            // 本页若全空且后面还有内容，仍保留一页空洞（中间空页）；末尾空页最后再裁
            var pageLen = end - start;
            result.AddRange(solids);
            for (var pad = solids.Count; pad < pageLen; pad++)
                result.Add(createHole());
        }

        while (result.Count > 0 && isHole(result[^1]))
            result.RemoveAt(result.Count - 1);

        // 若裁洞后最后一页不足 pageSize 但前面有完整页，保持紧凑即可
        return result;
    }
}
