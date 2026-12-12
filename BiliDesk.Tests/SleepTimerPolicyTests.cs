using System;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 睡眠定时纯逻辑: 范围校验、剩余时间、到点判定、取消与时钟回拨。
/// 播放器窗口只按 IsDue 暂停, 所以这些边界必须在单测里钉死。
/// </summary>
public class SleepTimerPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 22, 0, 0, DateTimeKind.Local);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1440, true)]
    [InlineData(1441, false)]
    [InlineData(-5, false)]
    public void 分钟数范围校验(int minutes, bool expected)
        => Assert.Equal(expected, SleepTimerPolicy.IsValidMinutes(minutes));

    [Fact]
    public void 未启动时没有剩余时间()
    {
        var timer = new SleepTimerPolicy();
        Assert.False(timer.Active);
        Assert.Null(timer.Remaining(Now));
        Assert.False(timer.IsDue(Now));
    }

    [Fact]
    public void 启动后按分钟倒数()
    {
        var timer = new SleepTimerPolicy();
        Assert.True(timer.Start(Now, 30));

        Assert.True(timer.Active);
        Assert.Equal(TimeSpan.FromMinutes(30), timer.Remaining(Now));
        Assert.Equal(TimeSpan.FromMinutes(10), timer.Remaining(Now.AddMinutes(20)));
        Assert.False(timer.IsDue(Now.AddMinutes(29)));
    }

    [Fact]
    public void 到点后只触发一次并保留结束标记()
    {
        var timer = new SleepTimerPolicy();
        timer.Start(Now, 1);

        Assert.True(timer.IsDue(Now.AddMinutes(1)));
        Assert.True(timer.Elapsed);
        Assert.False(timer.Active);
        Assert.False(timer.IsDue(Now.AddMinutes(2)));

        timer.AcknowledgeElapsed();
        Assert.False(timer.Elapsed);
    }

    [Fact]
    public void 重新设置会清掉结束标记()
    {
        var timer = new SleepTimerPolicy();
        timer.Start(Now, 1);
        timer.IsDue(Now.AddMinutes(2));

        timer.Start(Now.AddMinutes(3), 15);
        Assert.False(timer.Elapsed);
        Assert.True(timer.Active);
        Assert.Equal(TimeSpan.FromMinutes(15), timer.Remaining(Now.AddMinutes(3)));
    }

    [Fact]
    public void 取消后不再到点()
    {
        var timer = new SleepTimerPolicy();
        timer.Start(Now, 5);
        timer.Cancel();

        Assert.False(timer.Active);
        Assert.False(timer.IsDue(Now.AddHours(1)));
        Assert.Null(timer.Remaining(Now));
    }

    [Fact]
    public void 非法分钟数不改变已有定时()
    {
        var timer = new SleepTimerPolicy();
        timer.Start(Now, 10);

        Assert.False(timer.Start(Now, 0));
        Assert.False(timer.Start(Now, 5000));
        Assert.Equal(TimeSpan.FromMinutes(10), timer.Remaining(Now));
    }

    [Fact]
    public void 时钟回拨时剩余时间按截止时间重算()
    {
        var timer = new SleepTimerPolicy();
        timer.Start(Now, 20);

        // 回拨 5 分钟: 剩余时间应变成 25 分钟, 而不是停在 15 分钟
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining(Now.AddMinutes(-5)));
    }
}
