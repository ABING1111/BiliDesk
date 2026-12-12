using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 滚轮弹簧平滑的**纯逻辑**测试(2026-12-12 全面重构滚轮平滑)。
/// 只覆盖不碰 WPF 的数学: 弹簧解析解(收敛/单调/无回弹/帧率无关)与一次输入的
/// 目标/速度决策(累加/反向/边界夹取)。真实滚动区的接线由 UI 探针覆盖。
/// </summary>
public class WheelScrollPhysicsTests
{
    // ---------------- 参数常量: 与目标手感绑定 ----------------

    [Fact]
    public void 弹簧参数未被改动()
    {
        Assert.Equal(1.0, WheelScrollPhysics.Mass);
        Assert.Equal(1600.0, WheelScrollPhysics.Stiffness);
        Assert.Equal(1.3, WheelScrollPhysics.DampingRatio);
        // c = ratio · 2·√(m·k) = 1.3 · 2 · 40 = 104
        Assert.Equal(104.0, WheelScrollPhysics.Damping, 6);
    }

    [Theory]
    [InlineData(0, 250)]     // 老配置缺字段(反序列化成 0) => 回落默认
    [InlineData(50, 100)]    // 低于下限 => 夹到下限(只有 ≤0 才回落默认)
    [InlineData(100, 100)]
    [InlineData(250, 250)]
    [InlineData(500, 500)]
    [InlineData(900, 500)]
    public void 每格距离百分比夹取(int input, int expected)
    {
        Assert.Equal(expected, WheelScroll.ClampPercent(input));
    }

    [Fact]
    public void 距离范围常量绑定设置页滑杆()
    {
        // 滑杆 Minimum/Maximum 直接绑这两个常量, 改动等于悄悄改可调范围 —— 用测试钉住。
        Assert.Equal(100, WheelScroll.MinPercent);
        Assert.Equal(500, WheelScroll.MaxPercent);
        Assert.Equal(250, WheelScroll.DefaultPercent);
    }

    // ---------------- 弹簧解析解 ----------------

    [Fact]
    public void 过阻尼从静止出发_单调逼近且不越过目标()
    {
        // 误差 -120(当前比目标小 120px), 速度 0, 过阻尼弹簧应单调把误差拉回 0。
        double error = -120, velocity = 0;
        var previousAbs = Math.Abs(error);
        const double dt = 1.0 / 60.0;

        for (var i = 0; i < 60; i++)   // 1 秒足够收敛
        {
            WheelScrollPhysics.Step(error, velocity, dt, out error, out velocity);
            var abs = Math.Abs(error);
            Assert.True(abs <= previousAbs + 1e-9,
                $"第 {i} 帧误差没有单调收敛: {previousAbs} -> {abs}");
            previousAbs = abs;
            // 过阻尼(无回弹): 误差绝不会越过目标跑到正侧。
            Assert.True(error <= 1e-6, $"过阻尼越过目标: error={error}");
        }

        Assert.True(Math.Abs(error) < 0.5, $"1 秒后仍未落位: {error}");
    }

    [Fact]
    public void 过阻尼半程时间落在合理区间()
    {
        // 实测: dt=0.05s 时约走完 50%。框一个宽范围(45%~70%)钉住"柔和但跟手"。
        WheelScrollPhysics.Step(-120, 0, 0.05, out var error, out _);
        var covered = (120.0 - Math.Abs(error)) / 120.0;
        Assert.InRange(covered, 0.45, 0.70);
    }

    [Fact]
    public void 解析解与帧率无关()
    {
        // 同样 0.2 秒, 一大步 vs 200 个 1ms 小步, 结果应几乎一致(线性系统的流性质)。
        WheelScrollPhysics.Step(-120, 0, 0.2, out var bigError, out var bigVelocity);

        double error = -120, velocity = 0;
        for (var i = 0; i < 200; i++)
            WheelScrollPhysics.Step(error, velocity, 0.001, out error, out velocity);

        Assert.Equal(bigError, error, 6);
        Assert.Equal(bigVelocity, velocity, 6);
    }

    [Fact]
    public void 零时间步不改变状态()
    {
        WheelScrollPhysics.Step(-50, 120, 0, out var error, out var velocity);
        Assert.Equal(-50, error);
        Assert.Equal(120, velocity);
    }

    [Fact]
    public void 从目标上静止出发保持不动()
    {
        WheelScrollPhysics.Step(0, 0, 1.0 / 60.0, out var error, out var velocity);
        Assert.Equal(0, error, 9);
        Assert.Equal(0, velocity, 9);
    }

    // ---------------- 一次输入的 目标/速度 决策 ----------------

    [Fact]
    public void 同向连滚_在旧目标上累加并保留速度()
    {
        // 当前 50, 已朝下滚到目标 240(还剩 190), 速度 300; 再来一格 +120。
        WheelScrollPhysics.Retarget(50, 240, 300, 120, 0, 5000,
            out var target, out var velocity);
        Assert.Equal(360, target);      // 240 + 120
        Assert.Equal(300, velocity);    // 速度保留 => 弹簧带着惯性继续追
    }

    [Fact]
    public void 反向滚动_丢弃余量并把速度清零()
    {
        // 正在向下滚(剩余 +190, 速度 +300), 突然向上(-120): 立即换向, 不走回弹。
        WheelScrollPhysics.Retarget(50, 240, 300, -120, 0, 5000,
            out var target, out var velocity);
        Assert.Equal(0, velocity);          // 速度清零
        Assert.Equal(0, target);            // 50 - 120 = -70 夹到 0
    }

    [Fact]
    public void 速度方向与输入相反_视为反向()
    {
        // 当前没有剩余距离, 但速度是向上(-500), 新输入向下(+120) => 反向。
        WheelScrollPhysics.Retarget(100, 100, -500, 120, 0, 5000,
            out var target, out var velocity);
        Assert.Equal(0, velocity);
        Assert.Equal(220, target);
    }

    [Fact]
    public void 目标夹在可滚范围内()
    {
        WheelScrollPhysics.Retarget(900, 900, 0, 200, 0, 1000,
            out var target, out var velocity);
        Assert.Equal(1000, target);   // 1100 被夹到 max
        Assert.Equal(0, velocity);

        WheelScrollPhysics.Retarget(10, 10, 0, -200, 0, 1000,
            out var target2, out _);
        Assert.Equal(0, target2);     // -190 被夹到 min
    }
}
