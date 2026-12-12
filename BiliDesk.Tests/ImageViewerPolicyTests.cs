using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 图片查看器的纯规则(2026-12-12 重写):
///   ① 公共 CDN 的预览地址只在条件全部满足时才拼接 —— 签名/已变换/GIF 等拼错会 404;
///   ② 原图与显示解码的双层上限(32 MiB / 64M 像素、8192 边长 / 16M 像素);
///   ③ 百分比以"实际像素"为 100%, 不是以"适应窗口"为 100%。
/// </summary>
public class ImageViewerPolicyTests
{
    [Theory]
    [InlineData("http://i0.hdslb.com/bfs/new_dyn/image.jpg",
        "https://i0.hdslb.com/bfs/new_dyn/image.jpg@1280w_1280h_0e.jpg")]
    [InlineData("https://album.biliimg.com/bfs/article/cover.PNG",
        "https://album.biliimg.com/bfs/article/cover.PNG@1280w_1280h_0e.jpg")]
    [InlineData("https://i1.hdslb.com/bfs/archive/a.jpeg",
        "https://i1.hdslb.com/bfs/archive/a.jpeg@1280w_1280h_0e.jpg")]
    [InlineData("https://i2.hdslb.com/bfs/face/a.webp",
        "https://i2.hdslb.com/bfs/face/a.webp@1280w_1280h_0e.jpg")]
    [InlineData("https://hdslb.com/x.png",
        "https://hdslb.com/x.png@1280w_1280h_0e.jpg")]
    public void 公共图床生成1280档预览地址(string source, string expected)
    {
        Assert.Equal(expected, ImageViewerPolicy.PreviewUrl(source));
        Assert.True(ImageViewerPolicy.HasPreview(source));
    }

    [Theory]
    [InlineData("https://i0.hdslb.com/image.png?signature=example")]   // 签名不能动
    [InlineData("https://i0.hdslb.com/image.png#part")]                // 片段
    [InlineData("https://i0.hdslb.com/image.gif")]                     // GIF 不缩
    [InlineData("https://i0.hdslb.com/image.png@400w.jpg")]            // 已带档位
    [InlineData("https://example.test/image.png")]                     // 非图床
    [InlineData("https://hdslb.com.example.test/image.png")]           // 后缀骗不过
    [InlineData("https://other.biliimg.com/image.png")]                // 只认 album.biliimg.com
    [InlineData("https://message.biliimg.com/image.png")]              // 私信图床不拼
    [InlineData("https://user@i0.hdslb.com/image.png")]                // userinfo
    [InlineData("https://i0.hdslb.com:8443/image.png")]                 // 非默认端口
    [InlineData("https://www.bilibili.com/image.png")]                 // 网页不拼
    [InlineData("file:///image.png")]                                  // 非 http(s)
    [InlineData("")]
    [InlineData(null)]
    public void 条件不满足时原样返回(string? source)
    {
        var result = ImageViewerPolicy.PreviewUrl(source);
        if (source is null)
            Assert.Equal("", result);
        else
            Assert.Equal(source, result);

        Assert.False(ImageViewerPolicy.HasPreview(source));
    }

    [Fact]
    public void 尺寸边界_单边与总像素()
    {
        Assert.True(ImageViewerPolicy.AcceptsDimensions(1, 1));
        Assert.True(ImageViewerPolicy.AcceptsDimensions(262144, 1));
        Assert.False(ImageViewerPolicy.AcceptsDimensions(262145, 1));
        Assert.False(ImageViewerPolicy.AcceptsDimensions(0, 10));
        Assert.False(ImageViewerPolicy.AcceptsDimensions(10, 0));

        // 8192 × 8192 恰好等于 64M 像素(6711 万), 是允许的上边界
        Assert.True(ImageViewerPolicy.AcceptsDimensions(8192, 8192));
        Assert.False(ImageViewerPolicy.AcceptsDimensions(8193, 8192));
    }

    [Fact]
    public void 显示解码宽度同时受边长与像素约束()
    {
        // 本来就不大: 不降采样
        Assert.Equal(0, ImageViewerPolicy.DisplayDecodeWidth(1000, 800));
        // 恰好 16M 像素: 也不需要
        Assert.Equal(0, ImageViewerPolicy.DisplayDecodeWidth(4096, 4096));
        // 64M 像素: 缩到 4096 宽(16M 像素)
        Assert.Equal(4096, ImageViewerPolicy.DisplayDecodeWidth(8192, 8192));
        Assert.Equal(4096, ImageViewerPolicy.DisplayDecodeWidth(16384, 16384));
        // 超长图: 由边长约束卡到 8192 档
        Assert.InRange(ImageViewerPolicy.DisplayDecodeWidth(20000, 1000), 8191, 8192);
        // 非法尺寸不试着解码
        Assert.Equal(0, ImageViewerPolicy.DisplayDecodeWidth(0, 800));
    }

    [Fact]
    public void 百分比以实际像素为100()
    {
        Assert.Equal(40, ImageViewerPolicy.ZoomPercent(1, 400, 1000), 3);
        Assert.Equal(100, ImageViewerPolicy.ZoomPercent(2, 500, 1000), 3);
        // 布局还没量出来时退回变换系数, 至少显示不是 NaN
        Assert.Equal(100, ImageViewerPolicy.ZoomPercent(1, 0, 1000), 3);
        Assert.Equal(100, ImageViewerPolicy.ZoomPercent(1, 400, 0), 3);
        Assert.Equal(0, ImageViewerPolicy.ZoomPercent(-1, 400, 1000), 3);
    }
}
