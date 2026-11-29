using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「滚动到底自动加载」闸门的冷却语义(2026-11-29, 修"搜索页下滑刷新要等一秒才自动刷新")。
///
/// 核心: <see cref="AutoLoadThrottle.TryEnter"/> 的冷却用于防同一批 ScrollChanged 连发多页;
/// 但用户**主动滚动**时必须能立刻兑现(<see cref="AutoLoadThrottle.NotifyUserScroll"/> 清冷却),
/// 否则滑到底会被上一轮补页的 500ms 冷却挡住, 观感就是"等一秒/再滑一下才加载"。
/// </summary>
public class AutoLoadThrottleTests
{
    [Fact]
    public void 首次可进入_紧接的第二次被冷却挡下()
    {
        var t = new AutoLoadThrottle();
        Assert.True(t.TryEnter());
        Assert.False(t.TryEnter());   // 紧接着: 冷却中
    }

    [Fact]
    public void 用户主动滚动后冷却立即清零()
    {
        var t = new AutoLoadThrottle();
        Assert.True(t.TryEnter());        // 触发一次, 进入冷却
        Assert.False(t.TryEnter());       // 冷却挡住
        t.NotifyUserScroll();             // 用户真滚了一下
        Assert.True(t.TryEnter());        // 应立刻放行
    }
}
