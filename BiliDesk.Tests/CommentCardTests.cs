using System.Collections.Generic;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 弹出式评论卡片的纯逻辑(2026-12-04)。
///
/// 覆盖两件事:
///   ① 评论图片 → 动态图片网格的映射(保序 / 过滤空地址 / 宽高兜底);
///   ② 覆盖窗与播放器的几何贴合、可用高度、最小化判定。
/// </summary>
public class CommentCardTests
{
    [Fact]
    public void 图片映射_保序且三档地址一致()
    {
        var pictures = new List<CommentPicture>
        {
            new() { Url = "https://a/1.jpg", Width = 800, Height = 600 },
            new() { Url = "https://a/2.jpg", Width = 400, Height = 700 },
        };

        var images = CommentCardImages.ToDynamicImages(pictures);

        Assert.Equal(2, images.Count);
        Assert.Equal("https://a/1.jpg", images[0].Url);
        Assert.Equal("https://a/1.jpg", images[0].ThumbUrl);
        Assert.Equal("https://a/1.jpg", images[0].DetailUrl);
        Assert.Equal("https://a/2.jpg", images[1].Url);
        Assert.Equal(400, images[1].Width);
        Assert.Equal(700, images[1].Height);
    }

    [Fact]
    public void 图片映射_过滤空地址()
    {
        var pictures = new List<CommentPicture>
        {
            new() { Url = "" },
            new() { Url = "https://a/ok.jpg", Width = 10, Height = 10 },
            new() { Url = null! },
        };

        var images = CommentCardImages.ToDynamicImages(pictures);

        Assert.Single(images);
        Assert.Equal("https://a/ok.jpg", images[0].Url);
    }

    [Fact]
    public void 图片映射_宽高缺失时保持0由网格兜底()
    {
        var pictures = new List<CommentPicture> { new() { Url = "https://a/x.jpg", Width = 0, Height = 0 } };

        var images = CommentCardImages.ToDynamicImages(pictures);

        Assert.Single(images);
        Assert.Equal(0, images[0].Width);
        Assert.Equal(0, images[0].Height);
    }

    [Fact]
    public void 空集合不显示图片网格()
    {
        Assert.False(CommentCardImages.HasVisibleImages(null));
        Assert.False(CommentCardImages.HasVisibleImages(new List<CommentPicture>()));
        Assert.True(CommentCardImages.HasVisibleImages(
            new List<CommentPicture> { new() { Url = "https://a/x.jpg" } }));
    }

    [Fact]
    public void 覆盖矩形_与播放器完全重合()
    {
        var (x, y, w, h) = CommentCardPlacement.Overlay(120, 80, 1280, 760);

        Assert.Equal(120, x);
        Assert.Equal(80, y);
        Assert.Equal(1280, w);
        Assert.Equal(760, h);
    }

    [Fact]
    public void 覆盖矩形_宽高不为负()
    {
        var (_, _, w, h) = CommentCardPlacement.Overlay(0, 0, -50, -10);

        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }

    [Fact]
    public void 卡片最大高度_扣掉上下留白()
    {
        Assert.Equal(760 - CommentCardPlacement.EdgePadding * 2,
            CommentCardPlacement.CardMaxHeight(760));
    }

    [Fact]
    public void 卡片最大高度_极小窗口不为负()
    {
        Assert.Equal(0, CommentCardPlacement.CardMaxHeight(10));
    }

    [Fact]
    public void 最小化或不可见时_判定为不可用()
    {
        Assert.True(CommentCardPlacement.OwnerUsable(isVisible: true, isMinimized: false));
        Assert.False(CommentCardPlacement.OwnerUsable(isVisible: true, isMinimized: true));
        Assert.False(CommentCardPlacement.OwnerUsable(isVisible: false, isMinimized: false));
    }

    [Fact]
    public void 客户区换算_按DPI缩放还原为DIP()
    {
        // 125% 缩放:客户区左上角物理 (200,120), 尺寸物理 2400x1500 ⇒ DIP (160,96) 1920x1200
        var (x, y, w, h) = CommentCardPlacement.OverlayFromClient(
            200, 120, 2400, 1500, dpiScaleX: 1.25, dpiScaleY: 1.25);

        Assert.Equal(160, x, 3);
        Assert.Equal(96, y, 3);
        Assert.Equal(1920, w, 3);
        Assert.Equal(1200, h, 3);
    }

    [Fact]
    public void 客户区换算_缩放非法时按1处理且宽高不为负()
    {
        var (x, y, w, h) = CommentCardPlacement.OverlayFromClient(
            -6, -6, -100, -50, dpiScaleX: 0, dpiScaleY: -1);

        Assert.Equal(-6, x);
        Assert.Equal(-6, y);
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }
}
