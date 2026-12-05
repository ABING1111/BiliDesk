using System.Collections.Generic;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「播放全部」队列构造的纯逻辑(2026-12-06)。
///
/// 背景: 稍后再看 / 收藏夹的「播放全部」把整份清单交给播放器排队连播。清单里可能混着
/// 直播间条目(RoomId&gt;0)与失效视频(没有 bvid) —— 它们不能进队列, 否则播到那一条会
/// 直接失败、把整个连播卡死。这里钉住三条不变量: 保持顺序、跳过直播、跳过空 bvid。
/// </summary>
public class PlayAllQueueTests
{
    [Fact]
    public void Build_保持顺序并带出标题封面()
    {
        var a = new VideoItem { Bvid = "BV1", Title = "第一条", Cover = "c1" };
        var b = new VideoItem { Bvid = "BV2", Title = "第二条", Cover = "c2" };

        var queue = PlayAllQueue.Build(new[] { a, b });

        Assert.Equal(2, queue.Count);
        Assert.Same(a, queue[0]);
        Assert.Same(b, queue[1]);
    }

    [Fact]
    public void Build_跳过直播和空bvid()
    {
        var video = new VideoItem { Bvid = "BV1", Title = "正常视频" };
        var live = new VideoItem { RoomId = 259, Title = "直播间" };
        var noBvid = new VideoItem { Bvid = "", Title = "失效视频" };

        var queue = PlayAllQueue.Build(new[] { video, live, noBvid });

        Assert.Single(queue);
        Assert.Same(video, queue[0]);
    }

    [Fact]
    public void Build_空源返回空()
    {
        Assert.Empty(PlayAllQueue.Build(null));
        Assert.Empty(PlayAllQueue.Build(new List<VideoItem>()));
    }
}
