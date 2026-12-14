using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>2026-12-15, issue #171 的稳定性策略回归。</summary>
public class AudioPlaybackStabilityPolicyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(59_999)]
    [InlineData(-1)]
    public void 短暂停仍然直接恢复不重建(long pausedMs)
    {
        Assert.False(PauseResumeReloadPolicy.ShouldRebuild(pausedMs, false, false, false));
    }

    [Theory]
    [InlineData(60_000)]
    [InlineData(15 * 60_000)]
    public void 长暂停恢复时重建input(long pausedMs)
    {
        Assert.True(PauseResumeReloadPolicy.ShouldRebuild(pausedMs, false, false, false));
    }

    [Theory]
    [InlineData(true, false, false)]  // 直播
    [InlineData(false, true, false)]  // 听视频
    [InlineData(false, false, true)]  // 已播完
    public void 直播听视频已播完不走长暂停重建(bool live, bool listen, bool ended)
    {
        Assert.False(PauseResumeReloadPolicy.ShouldRebuild(15 * 60_000, live, listen, ended));
    }

    [Fact]
    public void 十二秒内四次原地跳转后下一次改走重建()
    {
        var p = new SeekStabilityPolicy();
        long t = 1_000;
        for (var i = 0; i < SeekStabilityPolicy.InPlaceSeeksBeforeRebuild; i++)
        {
            Assert.False(p.ShouldRebuildFresh(t));
            p.NoteInPlaceSeek(t);
            t += 1_000;
        }
        Assert.True(p.ShouldRebuildFresh(t));
    }

    [Fact]
    public void 窗口外的旧跳转不计入频繁()
    {
        var p = new SeekStabilityPolicy();
        long t = 1_000;
        for (var i = 0; i < 8; i++)
        {
            p.NoteInPlaceSeek(t);
            t += SeekStabilityPolicy.BurstWindowMs + 1;
        }
        // 最后一条刚好在窗口外被 prune, 计数回到 0
        Assert.Equal(0, p.InPlaceCount(t));
        Assert.False(p.ShouldRebuildFresh(t));
    }

    [Fact]
    public void 换片重建后清空频繁跳转计数()
    {
        var p = new SeekStabilityPolicy();
        long t = 0;
        for (var i = 0; i < SeekStabilityPolicy.InPlaceSeeksBeforeRebuild; i++) p.NoteInPlaceSeek(t += 10);
        Assert.True(p.ShouldRebuildFresh(t));
        p.Reset();
        Assert.False(p.ShouldRebuildFresh(t));
        Assert.Equal(0, p.InPlaceCount(t));
    }

    [Fact]
    public void 窗口边界_刚好等于窗口仍计入()
    {
        var p = new SeekStabilityPolicy();
        p.NoteInPlaceSeek(0);
        p.NoteInPlaceSeek(SeekStabilityPolicy.BurstWindowMs);
        Assert.Equal(2, p.InPlaceCount(SeekStabilityPolicy.BurstWindowMs));
        Assert.Equal(1, p.InPlaceCount(SeekStabilityPolicy.BurstWindowMs + 1));
    }
}
