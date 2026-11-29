using System.Collections.Generic;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 进度条画面预览的换算逻辑(2026-11-29)。
///
/// 数据来自 B 站 videoshot 雪碧图: 一张图是 10×10 网格, index[] 给出每帧起始秒。
/// 这里穷举"时间→帧→图/列/行→裁剪矩形"的边界 —— 一旦算错, 表现是
/// "指针在 12:34、预览却是别的时刻", 或者更隐蔽的"长视频只显示开头/缩放后裁歪"。
/// </summary>
public class VideoThumbnailMapTests
{
    private static readonly int[] Index = { 0, 0, 5, 11, 17, 23, 29 };

    [Fact]
    public void 空时间表没有可用帧()
    {
        Assert.Equal(-1, VideoThumbnailMap.FrameIndexAt(10, null));
        Assert.Equal(-1, VideoThumbnailMap.FrameIndexAt(10, new List<int>()));
    }

    [Fact]
    public void 片头命中零秒段()
    {
        // Index 前两帧都是 0 秒(实测首帧常见 [0,0,…]): 二分落到最后一个相等项(下标 1),
        // 内容与第 0 帧相同, 预览无差异。负时间同样按片头处理。
        Assert.Equal(1, VideoThumbnailMap.FrameIndexAt(0, Index));
        Assert.Equal(1, VideoThumbnailMap.FrameIndexAt(-5, Index));
    }

    [Fact]
    public void 精确命中该帧()
    {
        // 5 秒正好是第 2 帧(下标 2)的起点
        Assert.Equal(2, VideoThumbnailMap.FrameIndexAt(5, Index));
        Assert.Equal(3, VideoThumbnailMap.FrameIndexAt(11, Index));
    }

    [Fact]
    public void 两帧之间取前一帧的floor()
    {
        // 8 秒落在 [5,11) → 第 2 帧; 而不是"取最近的 11"
        Assert.Equal(2, VideoThumbnailMap.FrameIndexAt(8, Index));
        // 16.9 秒落在 [11,17) → 第 3 帧
        Assert.Equal(3, VideoThumbnailMap.FrameIndexAt(16.9, Index));
    }

    [Fact]
    public void 超过最后时间取最后一帧()
    {
        Assert.Equal(6, VideoThumbnailMap.FrameIndexAt(1000, Index));
    }

    [Fact]
    public void 重复时间戳落到最后一个相等项但仍属该段()
    {
        // 前两帧都是 0 秒: 0~4 秒都算第 1 个"0 秒段", 二分返回下标 1(内容相同, 无碍)
        Assert.Equal(1, VideoThumbnailMap.FrameIndexAt(0, Index));
        Assert.Equal(1, VideoThumbnailMap.FrameIndexAt(4, Index));
    }

    [Fact]
    public void 定位到第一张图的网格坐标()
    {
        Assert.True(VideoThumbnailMap.TryLocate(0, 10, 10, 1, out var s0, out var c0, out var r0));
        Assert.Equal((0, 0, 0), (s0, c0, r0));

        Assert.True(VideoThumbnailMap.TryLocate(9, 10, 10, 1, out var s1, out var c1, out var r1));
        Assert.Equal((0, 9, 0), (s1, c1, r1));

        Assert.True(VideoThumbnailMap.TryLocate(10, 10, 10, 1, out var s2, out var c2, out var r2));
        Assert.Equal((0, 0, 1), (s2, c2, r2));

        Assert.True(VideoThumbnailMap.TryLocate(99, 10, 10, 1, out var s3, out var c3, out var r3));
        Assert.Equal((0, 9, 9), (s3, c3, r3));
    }

    [Fact]
    public void 长视频跨多张雪碧图定位()
    {
        // 第 100 帧是第二张图的 (0,0)
        Assert.True(VideoThumbnailMap.TryLocate(100, 10, 10, 2, out var s, out var c, out var r));
        Assert.Equal((1, 0, 0), (s, c, r));

        // 第 205 帧 = 第二张图第 5 格 (col5,row0)
        Assert.True(VideoThumbnailMap.TryLocate(205, 10, 10, 3, out var s2, out var c2, out var r2));
        Assert.Equal((2, 5, 0), (s2, c2, r2));
    }

    [Fact]
    public void 帧下标超出实际图数时不定位()
    {
        Assert.False(VideoThumbnailMap.TryLocate(100, 10, 10, 1, out _, out _, out _));
        Assert.False(VideoThumbnailMap.TryLocate(-1, 10, 10, 1, out _, out _, out _));
        Assert.False(VideoThumbnailMap.TryLocate(0, 0, 10, 1, out _, out _, out _));
    }

    [Fact]
    public void 原尺寸裁剪矩形按格累加()
    {
        // 160×90 的格子, 10×10 网格 → 位图 1600×900, sx=sy=1
        Assert.True(VideoThumbnailMap.TryCropRect(2, 3, 10, 10, 160, 90, 1600, 900,
            out var x, out var y, out var w, out var h));
        Assert.Equal((320, 270, 160, 90), (x, y, w, h));
    }

    [Fact]
    public void 雪碧图被降采样解码时按比例裁剪()
    {
        // 480×270 的格子, 10×10 → 理论 4800×2700, 但 CoverLoader 会降到 4096 档 → 4096×2304
        // 此时 sx=4096/4800≈0.8533, 第 (1,2) 格应从 (409,461) 左右开始, 尺寸约 410×230。
        Assert.True(VideoThumbnailMap.TryCropRect(1, 2, 10, 10, 480, 270, 4096, 2304,
            out var x, out var y, out var w, out var h));
        // sx=sy=4096/4800≈0.853333; (1,2) 格 → x≈409.6→410, y≈460.8→461, 尺寸≈410×230
        Assert.Equal((410, 461, 410, 230), (x, y, w, h));
        Assert.True(x >= 0 && y >= 0 && x + w <= 4096 && y + h <= 2304);
    }

    [Fact]
    public void 裁剪矩形不越出位图边界()
    {
        Assert.True(VideoThumbnailMap.TryCropRect(9, 9, 10, 10, 160, 90, 1600, 900,
            out var x, out var y, out var w, out var h));
        Assert.True(x + w <= 1600 && y + h <= 900);
        Assert.True(x >= 0 && y >= 0 && w > 0 && h > 0);
    }

    [Fact]
    public void 协议相对地址补成https()
    {
        Assert.Equal("https://i0.hdslb.com/bfs/videoshot/1.jpg",
            VideoThumbnailMap.NormalizeSpriteUrl("//i0.hdslb.com/bfs/videoshot/1.jpg"));
        Assert.Equal("https://i0.hdslb.com/bfs/videoshot/1.jpg",
            VideoThumbnailMap.NormalizeSpriteUrl("https://i0.hdslb.com/bfs/videoshot/1.jpg"));
        Assert.Equal("", VideoThumbnailMap.NormalizeSpriteUrl(null));
        Assert.Equal("", VideoThumbnailMap.NormalizeSpriteUrl("   "));
    }
}
