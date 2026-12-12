using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Tests;

/// <summary>
/// 卡片悬停预览的纯策略测试。数值语义(防抖/循环/缓存)是产品行为, 改之前先改这里。
/// </summary>
public class VideoPreviewPolicyTests
{
    [Fact]
    public void NormalVideo_IsPreviewable()
    {
        var item = new VideoItem { Bvid = "BV1xx411c7mD", Title = "t" };
        Assert.True(VideoPreviewPolicy.IsPreviewable(item, selectable: false));
    }

    [Fact]
    public void NullItem_NotPreviewable()
        => Assert.False(VideoPreviewPolicy.IsPreviewable(null, selectable: false));

    [Fact]
    public void LiveRoom_NotPreviewable()
    {
        // 直播间没有 bvid, 即便误填了也不该预览(直播是长连接, 另走直播流)
        var item = new VideoItem { RoomId = 12345, Bvid = "" };
        Assert.False(VideoPreviewPolicy.IsPreviewable(item, selectable: false));
    }

    [Fact]
    public void MissingBvid_NotPreviewable()
    {
        var item = new VideoItem { Bvid = "  " };
        Assert.False(VideoPreviewPolicy.IsPreviewable(item, selectable: false));
    }

    [Fact]
    public void SelectableMode_NotPreviewable()
    {
        // 列表编辑模式: 点卡片是勾选, 不预览
        var item = new VideoItem { Bvid = "BV1xx411c7mD" };
        Assert.False(VideoPreviewPolicy.IsPreviewable(item, selectable: true));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(VideoPreviewPolicy.LoopAfterMs - 1, false)]
    [InlineData(VideoPreviewPolicy.LoopAfterMs, true)]
    [InlineData(VideoPreviewPolicy.LoopAfterMs + 1, true)]
    public void ShouldLoop_AtLoopPoint(long positionMs, bool expected)
        => Assert.Equal(expected, VideoPreviewPolicy.ShouldLoop(positionMs));

    [Theory]
    [InlineData(0, false)]
    [InlineData(VideoPreviewPolicy.MaxPlayMs - 1, false)]
    [InlineData(VideoPreviewPolicy.MaxPlayMs, true)]
    public void ShouldAutoStop_AtMaxLifetime(long elapsedMs, bool expected)
        => Assert.Equal(expected, VideoPreviewPolicy.ShouldAutoStop(elapsedMs));

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, VideoPreviewPolicy.FirstFrameTimeoutMs - 1, false)]
    [InlineData(false, VideoPreviewPolicy.FirstFrameTimeoutMs, true)]
    [InlineData(true, 999_999, false)]   // 已经有帧, 再久也不算"没出来"
    public void FirstFrameTimedOut_OnlyWhenNoFrameAndOverTimeout(bool hasFrame, long elapsedMs, bool expected)
        => Assert.Equal(expected, VideoPreviewPolicy.FirstFrameTimedOut(hasFrame, elapsedMs));

    [Fact]
    public void Cache_ZeroTimestampIsNeverFresh()
        => Assert.False(VideoPreviewPolicy.IsCacheFresh(1_000, 0, 10_000));

    [Fact]
    public void Cache_FreshWithinTtl()
        => Assert.True(VideoPreviewPolicy.IsCacheFresh(5_000, 1_000, 10_000));

    [Fact]
    public void Cache_StaleAfterTtl()
        => Assert.False(VideoPreviewPolicy.IsCacheFresh(20_000, 1_000, 10_000));

    [Fact]
    public void Cache_FutureTimestampTreatedAsStale()
        => Assert.False(VideoPreviewPolicy.IsCacheFresh(500, 1_000, 10_000));

    [Theory]
    [InlineData(1920, 1080, 480, 270)]   // 横屏 16:9: 宽边贴满
    [InlineData(360, 640, 270, 480)]     // 竖屏 9:16: 高边贴满, 不再被拉成横屏
    [InlineData(640, 360, 480, 270)]     // 横屏
    [InlineData(500, 500, 480, 480)]     // 正方形
    [InlineData(100, 400, 120, 480)]     // 细长竖屏
    public void FitFrame_PreservesAspectWithinMaxBox(int sw, int sh, int expectedW, int expectedH)
    {
        var (w, h) = VideoPreviewPolicy.FitFrame(sw, sh);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
        Assert.True(w <= VideoPreviewPolicy.FrameMaxWidth);
        Assert.True(h <= VideoPreviewPolicy.FrameMaxHeight);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(-1, -1)]
    public void FitFrame_InvalidSource_ReturnsZero(int sw, int sh)
        => Assert.Equal((0, 0), VideoPreviewPolicy.FitFrame(sw, sh));
}
