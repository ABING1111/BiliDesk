using System;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// `_mp.Stop()` 的护栏(2026-12-16, issue #185)。
///
/// 锁住的是**锁存语义**: 超时一次就认定内核无响应, 之后不再尝试重建 ——
/// 否则每次心跳都会再挂一条后台线程去等一条永远退出不了的 input。
/// </summary>
public class PlayerStopGuardTests
{
    [Fact]
    public void 新护栏允许重建()
    {
        var guard = new PlayerStopGuard();
        Assert.False(guard.KernelHung);
        Assert.True(guard.CanRebuild);
    }

    [Fact]
    public void Stop超时后锁死不再重建()
    {
        var guard = new PlayerStopGuard();
        guard.NoteStopHung();
        Assert.True(guard.KernelHung);
        Assert.False(guard.CanRebuild);
        // 重复标记必须幂等(调用方可能连着超时两次)
        guard.NoteStopHung();
        Assert.False(guard.CanRebuild);
    }

    [Fact]
    public void 默认等八秒()
    {
        var guard = new PlayerStopGuard();
        Assert.Equal(8_000, guard.TimeoutMs);
        Assert.Equal(TimeSpan.FromSeconds(8), guard.Timeout);
    }

    [Fact]
    public void 非法超时值按一毫秒兜底()
    {
        // Task.Delay 不接受 0/负数的语义必须由这里挡住, 否则超时保护会直接失效
        var guard = new PlayerStopGuard { TimeoutMs = 0 };
        Assert.Equal(TimeSpan.FromMilliseconds(1), guard.Timeout);
        var negative = new PlayerStopGuard { TimeoutMs = -500 };
        Assert.Equal(TimeSpan.FromMilliseconds(1), negative.Timeout);
    }
}
