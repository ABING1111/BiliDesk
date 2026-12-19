using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// UI 延迟滞后计算的契约。
///
/// 防回归: DispatcherTimer 的实际间隔总比设定值略长(哪怕每拍只多 1ms 调度延迟)。
///   若按期望值累加(<c>_expectedTimestamp += 间隔</c>), 误差会线性累积: 250ms 间隔、
///   每拍多 1ms, 5 分钟后滞后被顶到 5000ms 截断上限并永远报满值, 指标彻底失真。
///   因此锚点必须是"上一次 tick 的真实时刻"。这里用纯函数钉住两条性质:
///     ① 准时(甚至更早)触发 ⇒ 滞后为 0(不产生假噪声);
///     ② 长期运行时, 稳定的轻微调度误差不得累积。
/// </summary>
public class UiLatencyLagTests
{
    private const int Interval = 250;

    [Fact]
    public void 准时触发时滞后为零()
    {
        Assert.Equal(0, UiLatencyMonitor.ComputeLagMs(250, Interval));
    }

    [Fact]
    public void 提前触发时滞后为零而不是负数()
    {
        // WPF 的计时器会合并/补偿, 偶尔比"上一次 + 间隔"更早 —— 那是正常调度, 不是卡顿
        Assert.Equal(0, UiLatencyMonitor.ComputeLagMs(200, Interval));
        Assert.Equal(0, UiLatencyMonitor.ComputeLagMs(0, Interval));
    }

    [Fact]
    public void 卡顿按超出间隔的部分计量()
    {
        // 卡了 1 秒: 实际过了 1250ms ⇒ 滞后 1000ms
        Assert.Equal(1_000, UiLatencyMonitor.ComputeLagMs(1_250, Interval));
        // 轻微卡顿: 300ms ⇒ 50ms
        Assert.Equal(50, UiLatencyMonitor.ComputeLagMs(300, Interval));
    }

    [Fact]
    public void 非正间隔安全返回零()
    {
        Assert.Equal(0, UiLatencyMonitor.ComputeLagMs(10_000, 0));
        Assert.Equal(0, UiLatencyMonitor.ComputeLagMs(10_000, -1));
    }

    [Fact]
    public void 极端值不会溢出成负数()
    {
        var lag = UiLatencyMonitor.ComputeLagMs(double.MaxValue / 4, Interval);
        Assert.True(lag > 0, "极端挂起时滞后应当是大正数, 不能溢出成负数");
    }

    /// <summary>
    /// 这是本类最重要的用例: 模拟"每拍固定多 1ms 调度误差"跑 5000 拍(约 20 分钟),
    ///   断言滞后不累积。累加期望值的做法在第 5000 拍会报 5000ms(被截断上限),
    ///   正确做法每一拍都应该报 ~1ms。
    /// </summary>
    [Fact]
    public void 长期运行不会累积调度误差()
    {
        const double perTickErrorMs = 1.0;   // 每拍多 1ms(真实计时器常见量级)
        const int ticks = 5_000;             // 5000 × 250ms ≈ 20.8 分钟

        var lastLag = 0;
        for (var i = 0; i < ticks; i++)
        {
            // 正确算法: 每一拍都用"上一次的真实时刻"重新锚定 ⇒ 滞后恒为 ~1ms
            var elapsed = Interval + perTickErrorMs;
            lastLag = UiLatencyMonitor.ComputeLagMs(elapsed, Interval);
        }

        Assert.Equal(1, lastLag);

        // 对照: 如果像初版那样把"期望时刻"一路累加, 同样的误差会线性膨胀到上限。
        // (这里只演示错误算法的后果, 不依赖生产代码)
        var driftMs = perTickErrorMs * ticks;
        Assert.True(driftMs >= 5_000, "累加算法的漂移量应当足以顶到 5000ms 的截断上限");
    }

    [Fact]
    public void 真实卡顿仍能在无漂移的前提下被测到()
    {
        // 第 1 拍正常, 第 2 拍卡了 800ms, 第 3 拍又恢复正常 ——
        // 只有第 2 拍应当报出大滞后, 前后两拍都是 0。
        Assert.Equal(0, UiLatencyMonitor.ComputeLagMs(Interval, Interval));
        Assert.Equal(800, UiLatencyMonitor.ComputeLagMs(Interval + 800, Interval));
        Assert.Equal(0, UiLatencyMonitor.ComputeLagMs(Interval, Interval));
    }
}
