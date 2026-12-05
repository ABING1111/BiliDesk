using System.Collections.Generic;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 直播线路轮换(2026-12-05)。
///
/// 锁住的核心契约: 断流重连时**优先换一条 host 不同的线路** ——
/// 原来每次都取 url_info[0], 线路劣化时重连还是撞回同一条, 于是反复断流。
/// </summary>
public class LiveUrlRotationTests
{
    private const string A = "https://cn-a.bilivideo.com/live/1.flv?expires=1";
    private const string A2 = "https://cn-a.bilivideo.com/live/1.flv?expires=2";
    private const string B = "https://cn-b.bilivideo.com/live/1.flv?expires=1";
    private const string C = "https://cn-c.bilivideo.com/live/1.flv?expires=1";

    [Fact]
    public void 取host()
    {
        Assert.Equal("cn-a.bilivideo.com", LiveUrlRotation.HostOf(A));
        Assert.Equal("", LiveUrlRotation.HostOf(""));
        Assert.Equal("", LiveUrlRotation.HostOf(null));
        Assert.Equal("", LiveUrlRotation.HostOf("不是地址"));
    }

    [Fact]
    public void 同host判定_解析不出时按不同处理()
    {
        Assert.True(LiveUrlRotation.SameHost(A, A2));
        Assert.False(LiveUrlRotation.SameHost(A, B));
        // 解析不出 host 不能当成"同一条线路", 否则会误判成"没有别的线路可换"
        Assert.False(LiveUrlRotation.SameHost("垃圾", "垃圾2"));
        Assert.False(LiveUrlRotation.SameHost(A, null));
    }

    [Fact]
    public void 轮换下标回绕()
    {
        Assert.Equal(1, LiveUrlRotation.NextIndex(0, 3));
        Assert.Equal(0, LiveUrlRotation.NextIndex(2, 3));
        Assert.Equal(0, LiveUrlRotation.NextIndex(0, 0));
        Assert.Equal(0, LiveUrlRotation.NextIndex(-1, 1));
    }

    [Fact]
    public void 优先挑host不同的候选()
    {
        var candidates = new List<string> { A, A2, B };
        // 当前在 A, 从下标 1 开始找 ⇒ A2 同 host 跳过, 命中 B
        Assert.Equal(2, LiveUrlRotation.FindAlternateIndex(candidates, A, 1));
        // 从下标 0 开始也一样
        Assert.Equal(2, LiveUrlRotation.FindAlternateIndex(candidates, A, 0));
    }

    [Fact]
    public void 全都同host时返回负一()
    {
        var candidates = new List<string> { A, A2 };
        Assert.Equal(-1, LiveUrlRotation.FindAlternateIndex(candidates, A, 0));
        Assert.Equal(-1, LiveUrlRotation.FindAlternateIndex(new List<string>(), A, 0));
    }

    [Fact]
    public void 起点越界也能回绕着找()
    {
        var candidates = new List<string> { A, B, C };
        // 起点 5 ⇒ 5 % 3 = 2 ⇒ 先看 C
        Assert.Equal(2, LiveUrlRotation.FindAlternateIndex(candidates, A, 5));
        // 起点为负也不能抛
        Assert.Equal(1, LiveUrlRotation.FindAlternateIndex(candidates, A, -2));
    }
}
