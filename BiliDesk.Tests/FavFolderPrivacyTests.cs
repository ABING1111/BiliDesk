using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 收藏夹隐私位解析(attr 位掩码)。
///
/// 真实账号的取值: 默认收藏夹 attr=1, 私密的自建收藏夹 attr=23(10111b)。
/// attr bit0 = 私有收藏夹(1 私有 / 0 公开), bit1 = 是否为默认收藏夹(0 默认 / 1 其他)。
/// 旧实现拿 bit1((attr &amp; 2)) 当私密: 自建私密夹 23 恰好两位都置位, 看起来是对的,
/// 但默认收藏夹 attr=1 只有 bit0 置位, 会被错显成"公开" —— 本测试把口径钉在 bit0。
/// </summary>
public class FavFolderPrivacyTests
{
    [Theory]
    [InlineData(1, 1)]    // 默认收藏夹 attr=1: 私密 + 默认
    [InlineData(23, 1)]   // 私密的自建收藏夹 attr=23 (10111b)
    [InlineData(3, 1)]    // 私密(bit0=1) + 其他位
    [InlineData(0, 0)]    // 接口没给 attr: 按公开兜底
    [InlineData(2, 0)]    // 公开的非默认收藏夹(bit1=1, bit0=0)
    [InlineData(22, 0)]   // 公开的非默认 + 其他属性位
    public void 隐私只看attr第0位(long attr, int expected)
    {
        Assert.Equal(expected, FavFolder.PrivacyFromAttr(attr));
    }

    [Fact]
    public void 默认收藏夹的隐私文案按解析结果显示为私密()
    {
        var folder = new FavFolder
        {
            Title = "默认收藏夹",
            Privacy = FavFolder.PrivacyFromAttr(1),
        };

        Assert.Equal("私密", folder.PrivacyText);
    }

    [Fact]
    public void 公开收藏夹的隐私文案为公开()
    {
        var folder = new FavFolder
        {
            Title = "公开夹",
            Privacy = FavFolder.PrivacyFromAttr(2),
        };

        Assert.Equal("公开", folder.PrivacyText);
    }
}
