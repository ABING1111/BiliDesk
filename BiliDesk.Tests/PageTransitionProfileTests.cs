using BiliDesk.Helpers;

namespace BiliDesk.Tests;

/// <summary>全应用唯一切页参数的纯数据契约测试(不依赖 WPF/STA)。</summary>
public class PageTransitionProfileTests
{
    [Fact]
    public void Claude切页保持170ms与8px轻位移()
    {
        var profile = PageTransitionProfile.Claude;

        Assert.Equal(170, profile.DurationMs);
        Assert.Equal(8, profile.EnterOffsetPx);
    }

    [Fact]
    public void 参数适合高频切页_不做长入场或大位移()
    {
        var profile = PageTransitionProfile.Claude;

        Assert.InRange(profile.DurationMs, 100, 200);
        Assert.InRange(profile.EnterOffsetPx, 4, 12);
    }
}
