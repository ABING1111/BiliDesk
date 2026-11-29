using BiliDesk.Views.Pages;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 卡片墙「分帧追加」批量策略的纯函数测试(2026-11-29)。
///
/// ★ 从 DeferredFill 的自适应逻辑里抽出来就是为了能单测: 这段策略决定了滚动加载时
///   每帧补几张卡, 调错(比如永远不降批)会让弱机器/Debug 构建下滑时卡顿。
/// </summary>
public class DeferredFillBatchTests
{
    [Fact]
    public void 初始批量在上下限之间()
    {
        Assert.InRange(DeferredFillBatch.Start, DeferredFillBatch.Min, DeferredFillBatch.Max);
    }

    [Fact]
    public void 帧间隔过长时对半降批且不低于下限()
    {
        Assert.Equal(DeferredFillBatch.Start / 2, DeferredFillBatch.Next(DeferredFillBatch.Start, 41));
        Assert.Equal(DeferredFillBatch.Min, DeferredFillBatch.Next(DeferredFillBatch.Min, 999));
    }

    [Fact]
    public void 帧间隔宽裕时逐张加回且不超过上限()
    {
        Assert.Equal(DeferredFillBatch.Start + 1, DeferredFillBatch.Next(DeferredFillBatch.Start, 10));
        Assert.Equal(DeferredFillBatch.Max, DeferredFillBatch.Next(DeferredFillBatch.Max, 1));
    }

    [Fact]
    public void 帧间隔正常时保持不变()
    {
        var batch = (DeferredFillBatch.Min + DeferredFillBatch.Max) / 2;
        Assert.Equal(batch, DeferredFillBatch.Next(batch, 20));
        Assert.Equal(batch, DeferredFillBatch.Next(batch, 40));
    }
}
