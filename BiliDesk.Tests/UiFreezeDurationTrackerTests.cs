using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 冻结**真实持续时长**追踪的契约(2026-12-05 新增)。
///
/// ★ 为什么这条契约必须钉住(本机 errors.txt 实测):
///   修复前, 74 条冻结报告里每一句都是"无响应约 5.1 秒" —— 那恒等于判定阈值
///   (5000ms + 一次 200ms 探测分段), 不是真实时长。冻 5 秒和冻 60 秒在日志里
///   完全无法区分, 于是没法判断"这次是轻微卡顿还是用户以为死机了"。
///
/// ★ 这里锁住三条最容易写错的规则:
///   ① 跨探测轮次要**累计**, 不能每轮重新计时(一次 90s 的冻结会跨过至少两轮);
///   ② 没上报过的轻微卡顿不许写日志(否则一天几十条噪声);
///   ③ 恢复后必须复位, 下一场冻结从头计时。
/// </summary>
public class UiFreezeDurationTrackerTests
{
    [Fact]
    public void 初始状态没有在追踪()
    {
        var t = new UiFreezeDurationTracker();
        Assert.False(t.IsTracking);
        Assert.Equal(0, t.ReportedMs);
    }

    [Fact]
    public void 开始之后按真实时间累计()
    {
        var t = new UiFreezeDurationTracker();
        t.Begin(1_000);
        Assert.True(t.IsTracking);

        var ms = t.NoteReport(1_000 + 8_400);
        Assert.Equal(8_400, ms);
        Assert.Equal(8_400, t.ReportedMs);
    }

    [Fact]
    public void 跨轮次重复Begin不重置开始时刻()
    {
        // ★ 这是本类存在的理由: 探测每轮最多等 60s, 一次 90s 的冻结会跨轮。
        //   如果第二轮又 Begin 一次就重新计时, 报出来的时长会被腰斩。
        var t = new UiFreezeDurationTracker();
        t.Begin(1_000);
        var first = t.NoteReport(1_000 + 6_000);
        Assert.Equal(6_000, first);

        // 第二轮探测开始(冻结仍在持续)
        t.Begin(1_000 + 61_000);
        var second = t.NoteReport(1_000 + 90_000);

        Assert.Equal(90_000, second);          // 仍是"从最初开始"算起
        Assert.True(second > first);
    }

    [Fact]
    public void 恢复时报告实际总时长并复位()
    {
        var t = new UiFreezeDurationTracker();
        t.Begin(1_000);
        t.NoteReport(1_000 + 5_100);

        var reported = t.OnRecovered(1_000 + 12_500, out var totalMs);

        Assert.True(reported);                 // 之前上报过 ⇒ 调用方该补一条"冻结结束"
        Assert.Equal(12_500, totalMs);
        Assert.False(t.IsTracking);            // 复位了
        Assert.Equal(0, t.ReportedMs);
    }

    [Fact]
    public void 没上报过的轻微卡顿不写日志()
    {
        // 冻结没越过阈值 ⇒ 调用方从没调过 NoteReport ⇒ 恢复时不该说要写日志
        var t = new UiFreezeDurationTracker();
        t.Begin(1_000);

        var reported = t.OnRecovered(1_000 + 800, out var totalMs);

        Assert.False(reported);
        Assert.Equal(800, totalMs);            // 时长本身仍然算得出来(调用方可以自己决定用途)
        Assert.False(t.IsTracking);
    }

    [Fact]
    public void 恢复后下一场冻结从头计时()
    {
        var t = new UiFreezeDurationTracker();
        t.Begin(1_000);
        t.NoteReport(1_000 + 6_000);
        t.OnRecovered(1_000 + 6_500, out _);

        // 又卡了一次
        t.Begin(100_000);
        var ms = t.NoteReport(100_000 + 7_200);
        Assert.Equal(7_200, ms);               // 不含上一场的任何时间
    }

    [Fact]
    public void 没有开始就恢复时安全返回()
    {
        var t = new UiFreezeDurationTracker();
        var reported = t.OnRecovered(5_000, out var totalMs);
        Assert.False(reported);
        Assert.Equal(0, totalMs);
    }

    [Fact]
    public void 时钟倒退时时长夹到零而不是负数()
    {
        // TickCount64 单调递增, 但接口是公开的, 别让负数漏到日志里
        var t = new UiFreezeDurationTracker();
        t.Begin(10_000);
        var ms = t.NoteReport(9_000);
        Assert.Equal(0, ms);
    }

    [Fact]
    public void 显式复位清空一切()
    {
        var t = new UiFreezeDurationTracker();
        t.Begin(1_000);
        t.NoteReport(1_000 + 6_000);

        t.Reset();

        Assert.False(t.IsTracking);
        Assert.Equal(0, t.ReportedMs);
        // 复位之后恢复不该再报"冻结结束"
        Assert.False(t.OnRecovered(20_000, out _));
    }
}
