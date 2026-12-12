using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 私信页离屏降级窗口的纯逻辑断言(2026-12-12 渲染压力优化)。
/// ★ 被测对象是不依赖 WPF 的纯函数(Helpers/MessageWindow), 与评论区的
///   CommentWindow 同一套写法 —— 界面层只负责调用。
/// </summary>
public class MessageVisibilityPolicyTests
{
    // ------------------------------------------------------------ 可见带判定

    [Fact]
    public void 视口内的消息必须立刻恢复()
    {
        // 视口高 600, 消息在 100..200(完全在视口里)
        Assert.True(MessageWindow.ShouldRestoreNow(100, 200, 600));
    }

    [Fact]
    public void 视口上方的消息也要恢复_直到越过余量()
    {
        // 余量 = 600 * 0.15 = 90 ⇒ 上边界 -90
        Assert.True(MessageWindow.ShouldRestoreNow(-80, 20, 600));
    }

    [Fact]
    public void 刚越过恢复余量的消息不立刻恢复()
    {
        // 下边界 = 600 * 1.15 = 690 ⇒ 700 已经越过
        Assert.False(MessageWindow.ShouldRestoreNow(700, 800, 600));
    }

    [Fact]
    public void 视口高度为零时不做任何判定()
    {
        // 视口还没量出来(首屏那一拍)时, 不能凭猜测释放/恢复。
        Assert.False(MessageWindow.ShouldRestoreNow(0, 100, 0));
        Assert.False(MessageWindow.ShouldPrefetch(0, 100, 0));
        Assert.False(MessageWindow.ShouldRelease(0, 100, 0));
    }

    // ------------------------------------------------------------ 释放带判定

    [Fact]
    public void 离视口超过一屏的消息才释放()
    {
        // 释放带 = 600 * 1.0 ⇒ 上边界 -600 / 下边界 1200
        Assert.True(MessageWindow.ShouldRelease(-700, -650, 600));   // 上方远超一屏
        Assert.True(MessageWindow.ShouldRelease(1300, 1400, 600));  // 下方远超一屏
    }

    [Fact]
    public void 还在释放带内的消息不释放()
    {
        Assert.False(MessageWindow.ShouldRelease(-500, -100, 600));
        Assert.False(MessageWindow.ShouldRelease(100, 300, 600));
        Assert.False(MessageWindow.ShouldRelease(700, 900, 600));    // 超出恢复带但没超释放带
    }

    [Fact]
    public void 释放带必须比恢复带宽_否则会刚补上又被放掉()
    {
        // 这是本策略的核心不变量: 释放阈值 > 恢复阈值。
        Assert.True(MessageWindow.ReleaseScreens > MessageWindow.VisibleMarginScreens);
        Assert.True(MessageWindow.ReleaseScreens > MessageWindow.PrefetchScreens);
    }

    // ------------------------------------------------------------ 边界带

    [Fact]
    public void 边界带随视口高度线性变化()
    {
        Assert.Equal(-90, MessageWindow.RestoreNowTop(600), 3);
        Assert.Equal(690, MessageWindow.RestoreNowBottom(600), 3);
        Assert.Equal(-600, MessageWindow.ReleaseTop(600), 3);
        Assert.Equal(1200, MessageWindow.ReleaseBottom(600), 3);
    }

    [Fact]
    public void 预取带按滚动方向偏置_前进方向留得更多()
    {
        // 向下滚(direction=+1): 下方留 PrefetchAheadScreens, 上方只留 Behind
        var downTop = MessageWindow.DirectionalPrefetchTop(600, 1);
        var downBottom = MessageWindow.DirectionalPrefetchBottom(600, 1);
        Assert.Equal(-600 * MessageWindow.PrefetchBehindScreens, downTop, 3);
        Assert.Equal(600 * (1 + MessageWindow.PrefetchAheadScreens), downBottom, 3);

        // 向上滚(direction=-1): 上方留 Ahead, 下方只留 Behind
        var upTop = MessageWindow.DirectionalPrefetchTop(600, -1);
        var upBottom = MessageWindow.DirectionalPrefetchBottom(600, -1);
        Assert.Equal(-600 * MessageWindow.PrefetchAheadScreens, upTop, 3);
        Assert.Equal(600 * (1 + MessageWindow.PrefetchBehindScreens), upBottom, 3);

        // 方向未知: 对称
        Assert.Equal(-600 * MessageWindow.PrefetchScreens, MessageWindow.DirectionalPrefetchTop(600, 0), 3);
    }

    // ------------------------------------------------------------ 高度冻结

    [Fact]
    public void 冻结高度就是释放前的真实高度()
    {
        Assert.Equal(120, MessageWindow.FrozenHeight(120), 3);
    }

    [Fact]
    public void 还没排版出高度时不冻结()
    {
        // 返回 -1 表示"不要冻结" —— 高度拿不到就宁可不降级, 也不能瞎猜一个高度
        // (猜错会让 ExtentHeight 变化, 前插锚点补偿就失真)。
        Assert.Equal(-1, MessageWindow.FrozenHeight(0), 3);
        Assert.Equal(-1, MessageWindow.FrozenHeight(-5), 3);
    }

    [Fact]
    public void 预估高度在排版前给一个下界()
    {
        Assert.Equal(MessageWindow.MinEstimatedHeight, MessageWindow.EstimateHeight(0), 3);
        Assert.Equal(200, MessageWindow.EstimateHeight(200), 3);
    }
}