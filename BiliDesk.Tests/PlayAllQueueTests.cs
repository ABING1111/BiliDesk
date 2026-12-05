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

    // ---------------------------------------------------------------- 「播放顺序」展示项

    [Fact]
    public void BuildItems_保持顺序并赋1起序号()
    {
        var a = new VideoItem { Bvid = "BV1", Title = "第一条", Cover = "c1", Duration = "01:02" };
        var b = new VideoItem { Bvid = "BV2", Title = "第二条", Cover = "c2", Duration = "03:04" };

        var items = PlayAllQueue.BuildItems(new[] { a, b });

        Assert.Equal(2, items.Count);
        Assert.Equal(1, items[0].Index);
        Assert.Equal("BV1", items[0].Bvid);
        Assert.Equal("第一条", items[0].Title);
        Assert.Equal("c1", items[0].Cover);
        Assert.Equal("01:02", items[0].Duration);
        Assert.Equal(2, items[1].Index);
        Assert.Equal("BV2", items[1].Bvid);
    }

    [Fact]
    public void BuildItems_跳过直播与空bvid_序号仍连续()
    {
        var video = new VideoItem { Bvid = "BV1", Title = "正常视频" };
        var live = new VideoItem { RoomId = 259, Title = "直播间" };
        var noBvid = new VideoItem { Bvid = "", Title = "失效视频" };
        var video2 = new VideoItem { Bvid = "BV2", Title = "正常视频2" };

        var items = PlayAllQueue.BuildItems(new[] { video, live, noBvid, video2 });

        Assert.Equal(2, items.Count);
        Assert.Equal(1, items[0].Index);
        Assert.Equal("BV1", items[0].Bvid);
        Assert.Equal(2, items[1].Index);
        Assert.Equal("BV2", items[1].Bvid);
    }

    [Fact]
    public void BuildItems_空源返回空()
    {
        Assert.Empty(PlayAllQueue.BuildItems(null));
        Assert.Empty(PlayAllQueue.BuildItems(new List<VideoItem>()));
    }
}
