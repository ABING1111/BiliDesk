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

    // ------------------------------------------------------------------
    // 2026-11-29 补: 接口 index[0] 是哨兵(恒为0), 第 k 格对应 index[k+1]。
    // 不去掉它会帧号错位、且末尾越界到雪碧图的黑空格(用户报"最后几秒缩略图是黑色")。
    // ------------------------------------------------------------------

    [Fact]
    public void 去掉哨兵后逐帧时间与格数一致()
    {
        // 真实接口 aid=80433022 的原始 index 形态: 首项是哨兵 0
        var raw = new[] { 0, 0, 5, 11, 17, 23, 29 };
        var frames = VideoThumbnailMap.FrameTimestamps(raw);
        Assert.Equal(new[] { 0, 5, 11, 17, 23, 29 }, frames);
        Assert.Equal(raw.Length - 1, frames.Count);
    }

    [Fact]
    public void 空或仅哨兵时没有可用帧()
    {
        Assert.Empty(VideoThumbnailMap.FrameTimestamps(null));
        Assert.Empty(VideoThumbnailMap.FrameTimestamps(new List<int>()));
        Assert.Empty(VideoThumbnailMap.FrameTimestamps(new[] { 0 }));
    }

    [Fact]
    public void 末尾时间落到最后一个有效格而不是黑空格()
    {
        // 模拟真实短片: 原始 index 含哨兵, 去哨兵后 32 帧(0..211 秒), 10×10 一张图。
        // 雪碧图第 32 格起是黑空格; 旧实现(不去哨兵)会把末尾落到第 32 格 = 黑。
        var index = new int[33];
        index[0] = 0; // 哨兵
        var times = new[]
        {
            0, 5, 11, 17, 23, 29, 34, 39, 46, 53, 61, 67, 72, 78, 84, 90,
            95, 101, 114, 120, 125, 132, 138, 143, 156, 163, 175, 180, 186, 193, 201, 211
        };
        for (var i = 0; i < times.Length; i++) index[i + 1] = times[i];

        var frames = VideoThumbnailMap.FrameTimestamps(index);
        Assert.Equal(32, frames.Count);

        // 指针停在 212 秒(超过最后一帧 211 秒) → 应取最后一格(下标 31)
        var last = VideoThumbnailMap.FrameIndexAt(212, frames);
        Assert.Equal(31, last);
        Assert.True(VideoThumbnailMap.TryLocate(last, 10, 10, 1, out var s, out var c, out var r));
        Assert.Equal((0, 1, 3), (s, c, r)); // 第 31 格 = 第 4 行第 2 列, 真实画面

        // 对照: 旧实现直接索引含哨兵的原始数组会得到 32 —— 那正是雪碧图里的第一个黑格
        Assert.Equal(32, VideoThumbnailMap.FrameIndexAt(212, index));
    }

    [Fact]
    public void 多图长视频末尾落到最后一张图的有效格()
    {
        // 3 张图 10×10, 去哨兵后 213 帧(格 0..212), 最后一张图只有前 14 格有效。
        var frames = new int[213];
        for (var i = 0; i < frames.Length; i++) frames[i] = i * 6;

        var last = VideoThumbnailMap.FrameIndexAt(frames[^1] + 100, frames);
        Assert.Equal(212, last);
        Assert.True(VideoThumbnailMap.TryLocate(last, 10, 10, 3, out var s, out var c, out var r));
        Assert.Equal((2, 2, 1), (s, c, r)); // 全局第 212 格 = 第 3 张图内 pos12 = 第1行第2列
        Assert.Equal(213, frames.Length);
    }
}
