using System.Collections.Generic;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 音轨 ID 选择逻辑(2026-12-16, 修「自动重选音轨把声音彻底关掉」)。
///
/// 锁住 LibVLC 3.0.24 的真实契约: AudioTrackDescription 长这样 [-1:Disable, 1:Track 1],
/// 视频 ES 占 ID 0、音频 ES 占 ID 1 —— 选回音轨必须挑真实 ID, 不能写死 0/-1。
/// </summary>
public class AudioTrackSelectionTests
{
    [Fact]
    public void 普通视频加音频时选回真实音轨ID1而不是0()
    {
        // 实测 libvlc 3.0.24: 普通 MP4 与 DASH 双流(:input-slave)都是 [-1, 1]。
        var ids = new[] { -1, 1 };

        Assert.Equal(1, AudioTrackSelection.Pick(ids));
        Assert.Equal(1, AudioTrackSelection.Pick(ids, 1));
    }

    [Fact]
    public void 优先选回之前正在播的音轨()
    {
        // 多音轨片源: 用户之前在播 1, 掉线后应选回 1 而不是第一条(0)。
        var ids = new[] { -1, 0, 1, 2 };

        Assert.Equal(1, AudioTrackSelection.Pick(ids, 1));
        Assert.Equal(2, AudioTrackSelection.Pick(ids, 2));
    }

    [Fact]
    public void 偏好不在列表时退回第一条真实音轨()
    {
        var ids = new[] { -1, 1, 2 };

        Assert.Equal(1, AudioTrackSelection.Pick(ids, preferredId: 99));
        Assert.Equal(1, AudioTrackSelection.Pick(ids, AudioTrackSelection.DisableTrackId));
    }

    [Fact]
    public void 禁用哨兵与负数永远不作为候选()
    {
        var ids = new[] { -1, -5, 3 };

        Assert.Equal(3, AudioTrackSelection.Pick(ids));
        Assert.Equal(3, AudioTrackSelection.Pick(ids, -1));
    }

    [Fact]
    public void 没有真实音轨时返回负一()
    {
        Assert.Equal(-1, AudioTrackSelection.Pick(null));
        Assert.Equal(-1, AudioTrackSelection.Pick(new[] { -1 }));
        Assert.Equal(-1, AudioTrackSelection.Pick(new int[0]));
        Assert.Equal(-1, AudioTrackSelection.Pick(new[] { -1 }, preferredId: 0));
    }

    [Fact]
    public void 纯视频没有任何音轨描述时不会误选()
    {
        // 纯视频(没有 audio ES) AudioTrackDescription 为空/只有 Disable:
        // 这时不能返回 0 去"选"一个不存在的音轨。
        Assert.Equal(-1, AudioTrackSelection.Pick(new List<int> { -1 }));
    }
}
