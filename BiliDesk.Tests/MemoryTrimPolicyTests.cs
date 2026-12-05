using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放期内存回收闸门(2026-12-05)。
///
/// 锁住的核心契约: 播放期间**允许**回收(原来有播放器活着就完全 return, 长时播放内存只涨不落),
/// 但必须够保守 —— 256MB 涨幅 + 5 分钟冷却, 免得"回收太勤"跟解码/渲染抢 CPU。
/// </summary>
public class MemoryTrimPolicyTests
{
    private const long Now = 1_000_000_000;

    [Fact]
    public void 从没回收过且没有基线时放行()
    {
        // 启动阶段没有基线, 不该被闸门挡住(与温和路径的约定一致)
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(Now, lastTrimTick: 0, privateBytes: 0, baselineBytes: 0));
    }

    [Fact]
    public void 涨幅不够不回收()
    {
        var baseline = 500L * 1024 * 1024;
        Assert.False(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, 0, baseline + MemoryTrimPolicy.PlaybackThresholdBytes - 1, baseline));
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, 0, baseline + MemoryTrimPolicy.PlaybackThresholdBytes, baseline));
    }

    [Fact]
    public void 冷却期内不回收()
    {
        var baseline = 500L * 1024 * 1024;
        var grown = baseline + MemoryTrimPolicy.PlaybackThresholdBytes * 2;

        // 距上次回收不到 5 分钟: 再怎么涨也不收
        Assert.False(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, Now - MemoryTrimPolicy.PlaybackCooldownMs + 1, grown, baseline));
        // 刚好满冷却: 放行
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, Now - MemoryTrimPolicy.PlaybackCooldownMs, grown, baseline));
    }

    [Fact]
    public void 拿不到内存数字时放行()
    {
        // privateBytes / baseline 拿不到(返回 0)时按"不知道"处理, 不因为读不到而永久不回收
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(Now, 0, privateBytes: 0, baselineBytes: 12345));
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(Now, 0, privateBytes: 12345, baselineBytes: 0));
    }

    [Fact]
    public void 内存比基线还低时不回收()
    {
        // 回收之后内存掉回基线以下: 差值为负, 不该触发
        Assert.False(MemoryTrimPolicy.ShouldPlaybackTrim(Now, 0, 100L * 1024 * 1024, 500L * 1024 * 1024));
    }
}
