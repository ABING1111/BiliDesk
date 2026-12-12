using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 弹幕逐帧"要不要写"的纯逻辑断言(2026-12-12 渲染压力优化)。
/// ★ 被测对象是不依赖 WPF 的纯函数(Helpers/DanmakuFramePolicy)。
/// </summary>
public class DanmakuFramePolicyTests
{
    [Fact]
    public void 位置变了就要写()
    {
        Assert.True(DanmakuFramePolicy.ShouldWritePosition(100, 100.5));
    }

    [Fact]
    public void 位置没变就不写()
    {
        Assert.False(DanmakuFramePolicy.ShouldWritePosition(100, 100));
    }

    [Fact]
    public void 亚像素抖动不写_但一像素的位移要写()
    {
        // 阈值 0.01px: 浮点噪声跳过, 真实位移照写。
        Assert.False(DanmakuFramePolicy.ShouldWritePosition(100, 100 + DanmakuFramePolicy.PositionEpsilon / 2));
        Assert.True(DanmakuFramePolicy.ShouldWritePosition(100, 101));
    }

    [Fact]
    public void 不透明度没变就不写_固定弹幕淡出前就是这样()
    {
        // 固定弹幕在淡出之前 FixedOpacity 恒为 1.0 ⇒ 乘完用户基线是常数 ⇒ 每帧白写。
        var baseline = 0.8;
        var before = DanmakuFramePolicy.FixedOpacity(1.0, 6.0, baseline);
        var after = DanmakuFramePolicy.FixedOpacity(1.5, 6.0, baseline);
        Assert.Equal(before, after, 6);
        Assert.False(DanmakuFramePolicy.ShouldWriteOpacity(before, after));
    }

    [Fact]
    public void 淡出阶段的不透明度要写()
    {
        var baseline = 1.0;
        var before = DanmakuFramePolicy.FixedOpacity(5.0, 6.0, baseline);
        var after = DanmakuFramePolicy.FixedOpacity(5.6, 6.0, baseline);
        Assert.True(DanmakuFramePolicy.ShouldWriteOpacity(before, after));
    }

    [Fact]
    public void 固定弹幕的不透明度必须乘用户基线()
    {
        // ★ 与"用户不透明度"设置叠加: 基线 0.8 时全不透明阶段就是 0.8, 不是 1.0。
        Assert.Equal(0.8, DanmakuFramePolicy.FixedOpacity(1.0, 6.0, 0.8), 6);
    }

    [Fact]
    public void 到寿命终点就是Finished()
    {
        var action = DanmakuFramePolicy.Decide(6.0, 6.0, isFixed: false, current: 0, next: 0);
        Assert.Equal(DanmakuFramePolicy.FrameAction.Finished, action);
    }

    [Fact]
    public void 滚动弹幕位置变了就写()
    {
        var action = DanmakuFramePolicy.Decide(1.0, 6.0, isFixed: false, current: 100, next: 90);
        Assert.Equal(DanmakuFramePolicy.FrameAction.WritePosition, action);
    }

    [Fact]
    public void 滚动弹幕位置没变就什么都不写()
    {
        var action = DanmakuFramePolicy.Decide(1.0, 6.0, isFixed: false, current: 100, next: 100);
        Assert.Equal(DanmakuFramePolicy.FrameAction.NoChange, action);
    }

    [Fact]
    public void 固定弹幕只看不透明度_不看位置()
    {
        var action = DanmakuFramePolicy.Decide(1.0, 6.0, isFixed: true, current: 0.8, next: 0.8);
        Assert.Equal(DanmakuFramePolicy.FrameAction.NoChange, action);
    }

    [Fact]
    public void 阈值必须小到肉眼不可见()
    {
        // 位置阈值 < 0.1px, 不透明度阈值 < 0.01 —— 跳过写入不可能被察觉。
        Assert.True(DanmakuFramePolicy.PositionEpsilon < 0.1);
        Assert.True(DanmakuFramePolicy.OpacityEpsilon < 0.01);
    }
}