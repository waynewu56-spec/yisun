using LaunchDeck.Models;
using LaunchDeck.Services;
using Xunit;

namespace LaunchDeck.Tests;

/// <summary>
/// v3.0.4（规则 R8/R9）拖拽隐藏状态可重放契约：
/// 翻页/结构重建后，仍能从状态里重放出"同一条目只有一个可见实例"。
/// </summary>
public class DragHiddenStateTests
{
    private static AppEntry App(string target) => new()
    {
        Kind = "win32",
        Target = target,
    };

    [Fact]
    public void 单拖_只有主拖项被登记为完全隐藏()
    {
        var state = new DragHiddenState();
        var a = App("a");
        var b = App("b");

        state.Begin(a);

        Assert.Equal(1, state.Count);
        Assert.True(state.TryGetOpacity(a, out var op));
        Assert.Equal(DragHiddenState.PrimaryOpacity, op);
        Assert.False(state.TryGetOpacity(b, out _));
    }

    [Fact]
    public void 多选整组_主拖项全隐_其余半透明()
    {
        var state = new DragHiddenState();
        var a = App("a");
        var b = App("b");
        var c = App("c");

        state.Begin(a, new[] { a, b, c });

        Assert.Equal(3, state.Count);
        Assert.True(state.TryGetOpacity(a, out var opA));
        Assert.Equal(DragHiddenState.PrimaryOpacity, opA);
        Assert.True(state.TryGetOpacity(b, out var opB));
        Assert.Equal(DragHiddenState.GroupOpacity, opB);
        Assert.True(state.TryGetOpacity(c, out var opC));
        Assert.Equal(DragHiddenState.GroupOpacity, opC);
    }

    [Fact]
    public void 翻页重建后重放_状态不变_松手清空()
    {
        var state = new DragHiddenState();
        var a = App("a");
        var b = App("b");
        state.Begin(a, new[] { a, b });

        // 模拟多次重建：每次重放都从同一份状态读，不因"刷回 1"而丢失
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(2, state.Count);
            Assert.True(state.TryGetOpacity(a, out var opA));
            Assert.True(state.TryGetOpacity(b, out var opB));
            Assert.Equal(DragHiddenState.PrimaryOpacity, opA);
            Assert.Equal(DragHiddenState.GroupOpacity, opB);
        }

        state.Clear();
        Assert.Equal(0, state.Count);
        Assert.False(state.TryGetOpacity(a, out _));
        Assert.False(state.TryGetOpacity(b, out _));
    }

    [Fact]
    public void 引用相等_同名不同实例不算同一条()
    {
        var state = new DragHiddenState();
        var a1 = App("same-target");
        var a2 = App("same-target"); // 同 Target 不同实例

        state.Begin(a1);

        Assert.True(state.TryGetOpacity(a1, out _));
        Assert.False(state.TryGetOpacity(a2, out _));
    }
}
