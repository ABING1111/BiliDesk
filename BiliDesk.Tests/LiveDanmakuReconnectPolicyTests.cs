using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 直播弹幕重连预算(2026-12-05)。
///
/// 锁住的核心契约: **预算会回满** —— 原来 attempt 只增不减, 一场几小时的直播累计断线
/// 超过 3 次弹幕就永久停了(而且界面毫无提示)。稳定连接够久之后必须把预算清零,
/// 同时"连上就断"的抖动仍然要被预算拦住, 不能变成无限重连。
/// </summary>
public class LiveDanmakuReconnectPolicyTests
{
    [Fact]
    public void 预算用尽才放弃()
    {
        Assert.False(LiveDanmakuReconnectPolicy.ShouldGiveUp(0));
        Assert.False(LiveDanmakuReconnectPolicy.ShouldGiveUp(LiveDanmakuReconnectPolicy.MaxReconnect - 1));
        Assert.True(LiveDanmakuReconnectPolicy.ShouldGiveUp(LiveDanmakuReconnectPolicy.MaxReconnect));
        Assert.True(LiveDanmakuReconnectPolicy.ShouldGiveUp(LiveDanmakuReconnectPolicy.MaxReconnect + 5));
    }

    [Fact]
    public void 稳定连接够久才回满预算()
    {
        Assert.False(LiveDanmakuReconnectPolicy.ShouldResetBudget(0));
        Assert.False(LiveDanmakuReconnectPolicy.ShouldResetBudget(
            LiveDanmakuReconnectPolicy.StableResetMs - 1));
        Assert.True(LiveDanmakuReconnectPolicy.ShouldResetBudget(
            LiveDanmakuReconnectPolicy.StableResetMs));
        Assert.True(LiveDanmakuReconnectPolicy.ShouldResetBudget(
            LiveDanmakuReconnectPolicy.StableResetMs * 10));
    }

    [Fact]
    public void 退避逐级拉长且越界不抛()
    {
        Assert.Equal(2_000, LiveDanmakuReconnectPolicy.BackoffFor(0));
        Assert.Equal(5_000, LiveDanmakuReconnectPolicy.BackoffFor(1));
        Assert.Equal(10_000, LiveDanmakuReconnectPolicy.BackoffFor(2));
        // 预算被改大 / 计数异常时钉在最后一档, 不抛异常
        Assert.Equal(10_000, LiveDanmakuReconnectPolicy.BackoffFor(99));
        // 负数按第一次处理
        Assert.Equal(2_000, LiveDanmakuReconnectPolicy.BackoffFor(-1));
    }

    /// <summary>
    /// 把主循环的状态机照抄一遍跑: 抖动型(每次都撑不过稳定阈值)必须被预算拦住,
    /// 稳定型(偶尔断一次)必须能一直救回来 —— 这正是"长时间看直播"的两条真实场景。
    /// </summary>
    [Fact]
    public void 抖动连接会被预算拦住而稳定连接可以一直救()
    {
        // ---- 抖动: 每次只活 5 秒 ⇒ 预算不回满, 第 4 次失败后放弃 ----
        var attempt = 0;
        var gaveUpAfter = -1;
        for (var round = 0; round < 20; round++)
        {
            if (LiveDanmakuReconnectPolicy.ShouldResetBudget(5_000)) attempt = 0;
            if (LiveDanmakuReconnectPolicy.ShouldGiveUp(attempt)) { gaveUpAfter = round; break; }
            attempt++;
        }
        Assert.Equal(LiveDanmakuReconnectPolicy.MaxReconnect, gaveUpAfter);

        // ---- 稳定: 每次活 10 分钟 ⇒ 断多少次都还能继续重连 ----
        attempt = 0;
        var survived = 0;
        for (var round = 0; round < 50; round++)
        {
            if (LiveDanmakuReconnectPolicy.ShouldResetBudget(600_000)) attempt = 0;
            if (LiveDanmakuReconnectPolicy.ShouldGiveUp(attempt)) break;
            attempt++;
            survived++;
        }
        Assert.Equal(50, survived);
    }
}
