using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class SmoothProgressClockTests
{
    private const long BaseWall = 1_000_000;

    [Fact]
    public void 稳态1倍速_两次心跳之间连续匀速且无累计滞后()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(10_000, BaseWall);

        // 连走 6 拍(每 500ms 一拍, 1x, 总长不影响纯时钟)
        for (var i = 0; i < 6; i++)
        {
            clock.OnHeartbeat(10_000 + i * 500, BaseWall + i * 500, 500, 1.0, true, 2000);
            Assert.Equal(10_000 + i * 500, clock.Evaluate(BaseWall + i * 500), 6);
            Assert.Equal(10_000 + i * 500 + 250, clock.Evaluate(BaseWall + i * 500 + 250), 6);
            Assert.Equal(10_000 + (i + 1) * 500, clock.Evaluate(BaseWall + (i + 1) * 500), 6);
        }
    }

    [Fact]
    public void 多倍速下段内按倍速推进()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(20_000, BaseWall);
        clock.OnHeartbeat(20_000, BaseWall, 500, 2.0, true, 4000);

        Assert.Equal(20_000, clock.Evaluate(BaseWall), 6);
        Assert.Equal(20_500, clock.Evaluate(BaseWall + 250), 6);
        Assert.Equal(21_000, clock.Evaluate(BaseWall + 500), 6);
    }

    [Fact]
    public void 暂停后不再推进且钉在确认位置()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(5_000, BaseWall);
        clock.OnHeartbeat(5_000, BaseWall, 500, 1.0, true, 2000);
        clock.OnHeartbeat(5_200, BaseWall + 300, 500, 1.0, false, 2000);

        Assert.Equal(5_200, clock.Evaluate(BaseWall + 300), 6);
        Assert.Equal(5_200, clock.Evaluate(BaseWall + 10_000), 6);
    }

    [Fact]
    public void 网络卡顿位置停住_最多滑到段终点即停且不倒退()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(8_000, BaseWall);
        clock.OnHeartbeat(8_000, BaseWall, 500, 1.0, true, 2000);
        // 500ms 时引擎真实位置卡在 8000 没动
        clock.OnHeartbeat(8_000, BaseWall + 500, 500, 1.0, true, 2000);

        Assert.Equal(8_500, clock.Evaluate(BaseWall + 500), 6);
        Assert.Equal(8_500, clock.Evaluate(BaseWall + 800), 6);
        Assert.Equal(8_500, clock.Evaluate(BaseWall + 5_000), 6);
    }

    [Fact]
    public void 引擎时钟块量化小幅回落_正常播放中始终只进不退且连续无阶跃()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(0, BaseWall);
        double prev = clock.ValueMs;

        // 模拟引擎每 600ms 才更新一次读数(500ms 心跳里经常读到偏小值)
        for (var i = 0; i < 30; i++)
        {
            var confirmed = Math.Floor(i * 500 / 600.0) * 600;
            var now = BaseWall + i * 500L;
            clock.OnHeartbeat(confirmed, now, 500, 1.0, true, 3000);
            for (var step = 0; step <= 10; step++)
            {
                var v = clock.Evaluate(now + step * 50L);
                Assert.True(v >= prev - 1e-6, $"播放中出现回退: {prev} -> {v}");
                prev = v;
            }
        }
    }

    [Fact]
    public void 大偏差跳转直接Snap不扫过去()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(10_000, BaseWall);
        clock.OnHeartbeat(10_000, BaseWall, 500, 1.0, true, 2000);

        clock.OnHeartbeat(60_000, BaseWall + 100, 500, 1.0, true, 2000);

        // Snap 直接落在目标并停住等下一拍确认, 不扫过去也不自走
        Assert.Equal(60_000, clock.Evaluate(BaseWall + 100), 6);
        Assert.Equal(60_000, clock.Evaluate(BaseWall + 600), 6);
    }

    [Fact]
    public void 心跳晚点时的相位差分摊到下一拍且位置无跳变()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(0, BaseWall);
        clock.OnHeartbeat(0, BaseWall, 500, 1.0, true, 2000);

        // 下一拍晚了 40ms 才到(wall=540), 确认位置 540ms
        clock.OnHeartbeat(540, BaseWall + 540, 500, 1.0, true, 2000);

        // 段起点必须接上 500ms 段终点(=500), 不能跳到 540
        Assert.Equal(500, clock.Evaluate(BaseWall + 540), 6);
        Assert.Equal(1040, clock.Evaluate(BaseWall + 1040), 6);
    }

    [Fact]
    public void 异常输入不产生NaN或负值()
    {
        var clock = new SmoothProgressClock();
        clock.Snap(double.NaN, BaseWall);
        clock.OnHeartbeat(double.PositiveInfinity, BaseWall + 100, double.NaN, double.NaN, true, double.NaN);
        var v = clock.Evaluate(BaseWall + 400);
        Assert.False(double.IsNaN(v) || double.IsInfinity(v));
        Assert.True(v >= 0);
    }
}
