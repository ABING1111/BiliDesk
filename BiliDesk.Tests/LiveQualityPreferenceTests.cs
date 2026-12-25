using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 直播默认清晰度换算。
///
/// 实测登录态下 qn=0 服务端只给 400(蓝光), 显式 qn=10000 才给 10000(原画);
/// 自动档必须换算成原画, 用户手动选的档位则原样请求。
/// </summary>
public class LiveQualityPreferenceTests
{
    [Fact]
    public void 自动档请求原画()
    {
        Assert.Equal(10000, LiveQualityPreference.RequestQn(LiveQualityPreference.AutoQn));
        Assert.Equal(10000, LiveQualityPreference.RequestQn(0));
    }

    [Theory]
    [InlineData(80)]
    [InlineData(150)]
    [InlineData(250)]
    [InlineData(400)]
    [InlineData(20000)]
    [InlineData(30000)]
    public void 手动档原样请求(int qn)
    {
        Assert.Equal(qn, LiveQualityPreference.RequestQn(qn));
    }

    [Fact]
    public void 负数按自动档处理()
    {
        Assert.Equal(LiveQualityPreference.OriginalQn, LiveQualityPreference.RequestQn(-1));
    }
}
