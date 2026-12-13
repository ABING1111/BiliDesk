using BiliDesk.Utils;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 正文链接 → 应用内播放 的解析规则。
///
/// ★ 关键不变量:
///   ① 只认 B 站自己的域名 —— 别的站点哪怕路径长得一样也不碰;
///   ② BV / av / ep / ss / 直播间各自落到正确的目标类型, 分P 序号不能丢;
///   ③ 认不出来的返回 false(由调用方回落浏览器), 绝不猜。
/// </summary>
public class BiliLinkParserTests
{
    // ------------------------------------------------------------ 普通视频

    [Theory]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD", "BV1xx411c7mD", 0)]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD/", "BV1xx411c7mD", 0)]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD?spm_id_from=333", "BV1xx411c7mD", 0)]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD?p=2", "BV1xx411c7mD", 2)]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD/?p=12&vd_source=x", "BV1xx411c7mD", 12)]
    [InlineData("https://m.bilibili.com/video/BV1xx411c7mD", "BV1xx411c7mD", 0)]
    [InlineData("http://bilibili.com/video/BV1xx411c7mD", "BV1xx411c7mD", 0)]
    public void 视频链接解析出bvid与分P(string url, string bvid, int page)
    {
        Assert.True(BiliLinkParser.TryParse(url, out var target));
        Assert.Equal(BiliMediaKind.Video, target.Kind);
        Assert.Equal(bvid, target.Bvid);
        Assert.Equal(page, target.Page);
    }

    [Fact]
    public void av链接本地换算成bvid()
    {
        Assert.True(BiliLinkParser.TryParse("https://www.bilibili.com/video/av170001", out var target));
        Assert.Equal(BiliMediaKind.Video, target.Kind);
        Assert.Equal(UrlParser.AvToBv(170001), target.Bvid);
    }

    [Fact]
    public void 分P序号非法时按首个P处理()
    {
        Assert.True(BiliLinkParser.TryParse("https://www.bilibili.com/video/BV1xx411c7mD?p=0", out var target));
        Assert.Equal(0, target.Page);

        Assert.True(BiliLinkParser.TryParse("https://www.bilibili.com/video/BV1xx411c7mD?p=abc", out target));
        Assert.Equal(0, target.Page);
    }

    // ------------------------------------------------------------ 番剧

    [Theory]
    [InlineData("https://www.bilibili.com/bangumi/play/ep733316", 733316)]
    [InlineData("https://www.bilibili.com/bangumi/play/ep733316?from_spmid=x", 733316)]
    public void 番剧单集链接(string url, long epId)
    {
        Assert.True(BiliLinkParser.TryParse(url, out var target));
        Assert.Equal(BiliMediaKind.BangumiEpisode, target.Kind);
        Assert.Equal(epId, target.EpId);
    }

    [Fact]
    public void 番剧整季链接()
    {
        Assert.True(BiliLinkParser.TryParse("https://www.bilibili.com/bangumi/play/ss28747", out var target));
        Assert.Equal(BiliMediaKind.BangumiSeason, target.Kind);
        Assert.Equal(28747, target.SeasonId);
    }

    // ------------------------------------------------------------ 直播

    [Theory]
    [InlineData("https://live.bilibili.com/22603245", 22603245)]
    [InlineData("https://live.bilibili.com/22603245?broadcast_type=0", 22603245)]
    [InlineData("https://live.bilibili.com/blanc/22603245", 22603245)]
    public void 直播间链接(string url, long roomId)
    {
        Assert.True(BiliLinkParser.TryParse(url, out var target));
        Assert.Equal(BiliMediaKind.Live, target.Kind);
        Assert.Equal(roomId, target.RoomId);
    }

    // ------------------------------------------------------------ 短链

    [Theory]
    [InlineData("https://b23.tv/abc123", true)]
    [InlineData("https://bili2233.cn/BV1xx411c7mD", true)]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD", false)]
    [InlineData("https://example.com/b23.tv", false)]
    public void 短链识别(string url, bool expected)
        => Assert.Equal(expected, BiliLinkParser.IsShortLink(url));

    [Fact]
    public void 短链不直接解析成媒体目标()
    {
        Assert.False(BiliLinkParser.TryParse("https://b23.tv/abc123", out _));
    }

    // ------------------------------------------------------------ 不该命中

    [Theory]
    [InlineData("https://example.com/video/BV1xx411c7mD")]     // 别的站点
    [InlineData("https://notbilibili.com/video/BV1xx411c7mD")] // 后缀撞名
    [InlineData("https://www.bilibili.com/read/cv12345")]      // 专栏
    [InlineData("https://space.bilibili.com/12345")]           // UP 空间
    [InlineData("https://www.bilibili.com/")]                  // 首页
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("")]
    [InlineData(null)]
    public void 非媒体链接不命中(string? url)
        => Assert.False(BiliLinkParser.TryParse(url, out _));
}
