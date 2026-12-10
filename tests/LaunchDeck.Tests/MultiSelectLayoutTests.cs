using LaunchDeck.Services;
using Xunit;

namespace LaunchDeck.Tests;

public class MultiSelectLayoutTests
{
    private static string Hole() => "_";
    private static bool IsHole(string s) => s == "_";

    [Fact]
    public void MoveBlock_抽出选中项并在落点连续插入_保持相对顺序()
    {
        // pageSize=4：A B C D | E F
        var slots = new List<string> { "A", "B", "C", "D", "E", "F" };
        var moving = new List<string> { "B", "D" }; // slots 顺序

        var result = MultiSelectLayout.MoveBlock(slots, moving, destAbs: 4, pageSize: 4, Hole, IsHole);

        // 抽出 B、D 后剩余 A C E F；落点 4 前有 2 个选中 → destAdj=2
        // remaining 插入前：[A,C,E,F]，在 2 插入 → A C B D E F
        Assert.Equal(new[] { "A", "C", "B", "D", "E", "F" }, result);
    }

    [Fact]
    public void MoveBlock_同页前移_不打乱未选项()
    {
        var slots = new List<string> { "A", "B", "C", "D" };
        var moving = new List<string> { "C", "D" };

        var result = MultiSelectLayout.MoveBlock(slots, moving, destAbs: 0, pageSize: 4, Hole, IsHole);

        Assert.Equal(new[] { "C", "D", "A", "B" }, result);
    }

    [Fact]
    public void MoveBlock_跨页移动后逐页压紧()
    {
        // 两页，pageSize=3：A B C | D E F；移动 A,C 到第二页起点
        var slots = new List<string> { "A", "B", "C", "D", "E", "F" };
        var moving = new List<string> { "A", "C" };

        var result = MultiSelectLayout.MoveBlock(slots, moving, destAbs: 3, pageSize: 3, Hole, IsHole);

        // 抽出后 remaining = B D E F；dest 前有 2 个选中 → destAdj=1
        // Insert at 1 → B A C D E F；压紧后无洞
        Assert.Equal(new[] { "B", "A", "C", "D", "E", "F" }, result);
        Assert.DoesNotContain("_", result);
    }

    [Fact]
    public void MoveBlock_空选中返回副本()
    {
        var slots = new List<string> { "A", "B" };
        var result = MultiSelectLayout.MoveBlock(slots, Array.Empty<string>(), 1, 4, Hole, IsHole);
        Assert.Equal(slots, result);
        Assert.False(ReferenceEquals(slots, result));
    }
}
