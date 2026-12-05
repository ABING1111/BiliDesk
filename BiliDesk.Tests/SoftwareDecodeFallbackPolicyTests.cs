using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 硬解回退的恢复策略(2026-12-05)。
///
/// 锁住的核心契约: 强制软解**不是永久的** —— 稳定播放够久之后允许再试硬解,
/// 但次数有上限(否则会在"软解↔硬解"之间来回抖), 而且第一次冻结不占用重试额度。
/// </summary>
public class SoftwareDecodeFallbackPolicyTests
{
    [Fact]
    public void 没在软解时不需要恢复()
    {
        Assert.False(SoftwareDecodeFallbackPolicy.ShouldRestore(
            forceSoftwareDecode: false, stablePlayMs: long.MaxValue, retriesUsed: 0));
    }

    [Fact]
    public void 稳定播放不够久不恢复()
    {
        Assert.False(SoftwareDecodeFallbackPolicy.ShouldRestore(
            true, SoftwareDecodeFallbackPolicy.StablePlayMs - 1, 0));
        Assert.True(SoftwareDecodeFallbackPolicy.ShouldRestore(
            true, SoftwareDecodeFallbackPolicy.StablePlayMs, 0));
    }

    [Fact]
    public void 重试额度用完就永久软解()
    {
        Assert.True(SoftwareDecodeFallbackPolicy.ShouldRestore(
            true, SoftwareDecodeFallbackPolicy.StablePlayMs, SoftwareDecodeFallbackPolicy.MaxRetries - 1));
        Assert.False(SoftwareDecodeFallbackPolicy.ShouldRestore(
            true, SoftwareDecodeFallbackPolicy.StablePlayMs, SoftwareDecodeFallbackPolicy.MaxRetries));
        Assert.False(SoftwareDecodeFallbackPolicy.ShouldRestore(
            true, SoftwareDecodeFallbackPolicy.StablePlayMs, SoftwareDecodeFallbackPolicy.MaxRetries + 3));
    }

    [Fact]
    public void 只有恢复过之后再冻住才算重试失败()
    {
        // 第一次冻结是缺陷本身, 不该占用额度 —— 否则永远等不到"再试一次"
        Assert.False(SoftwareDecodeFallbackPolicy.ShouldCountRetryFailure(restoredSinceFallback: false));
        Assert.True(SoftwareDecodeFallbackPolicy.ShouldCountRetryFailure(restoredSinceFallback: true));
    }

    /// <summary>串起来跑一遍: 冻 → 稳 → 恢复 → 又冻 … 直到额度用完, 之后永久软解。</summary>
    [Fact]
    public void 完整状态机_最多恢复MaxRetries次()
    {
        var forceSoftware = false;
        var retriesUsed = 0;
        var restoredSinceFallback = false;
        var restoreCount = 0;

        for (var freeze = 0; freeze < 6; freeze++)
        {
            // 画面冻结 ⇒ 回退软解
            if (SoftwareDecodeFallbackPolicy.ShouldCountRetryFailure(restoredSinceFallback)) retriesUsed++;
            restoredSinceFallback = false;
            forceSoftware = true;

            // 之后稳定播放了 10 分钟 ⇒ 尝试恢复硬解
            if (SoftwareDecodeFallbackPolicy.ShouldRestore(
                    forceSoftware, SoftwareDecodeFallbackPolicy.StablePlayMs, retriesUsed))
            {
                forceSoftware = false;
                restoredSinceFallback = true;
                restoreCount++;
            }
        }

        Assert.Equal(SoftwareDecodeFallbackPolicy.MaxRetries, restoreCount);
        Assert.Equal(SoftwareDecodeFallbackPolicy.MaxRetries, retriesUsed);
        Assert.True(forceSoftware);   // 最后一次冻结后永久软解
    }
}
