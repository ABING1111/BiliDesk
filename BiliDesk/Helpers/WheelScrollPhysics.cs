using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 滚轮平滑用的**弹簧物理**(纯计算, 不碰 WPF, 便于单测)。
///
/// 模型: 把滚动偏移看成一个质量块, 用一根弹簧把它拉向目标偏移:
///   m·x″ + c·x′ + k·x = 0,   x = 当前位置 - 目标位置
/// 参数取 mass=1, stiffness=1600, damping ratio=1.3(过阻尼)。
/// 过阻尼意味着"没有回弹": 一格滚轮的距离会被柔和地加速、再柔和地减速到目标,
/// 全程单调逼近, 不会越过目标再弹回来。
///
/// ★ 用解析解, 不用"每帧乘一个系数"的离散近似:
///   同一个 (位置, 速度) 状态, 无论 60Hz / 144Hz 还是掉帧, 经过同样的真实时间
///   都得到同样的结果 —— 手感与帧率无关。
/// </summary>
public static class WheelScrollPhysics
{
    /// <summary>质量(mass)。与 stiffness/damping 一起决定弹簧的固有频率。</summary>
    public const double Mass = 1.0;

    /// <summary>刚度(stiffness)。越大追得越急。</summary>
    public const double Stiffness = 1600.0;

    /// <summary>
    /// 阻尼比(damping ratio)。1 = 临界阻尼; &gt;1 过阻尼(收尾更缓、无回弹); &lt;1 有弹性回弹。
    /// 1.3 是"柔和但跟手"的甜点: 一格约 0.2~0.3 秒落位, 连滚时带着速度顺滑续走。
    /// </summary>
    public const double DampingRatio = 1.3;

    /// <summary>阻尼系数 c = ratio · 2·√(m·k)。由上面三个常量推出, 不要单独改。</summary>
    public static double Damping => DampingValue;

    private static readonly double DampingValue =
        DampingRatio * 2.0 * Math.Sqrt(Mass * Stiffness);

    /// <summary>
    /// 把状态 (位置误差, 速度) 沿真实时间 <paramref name="dt"/> 推进, 求弹簧系统的**解析解**。
    /// 三种阻尼情况都实现(默认参数落在"过阻尼"分支, 但比例可调后另两支也要正确)。
    /// </summary>
    /// <param name="error">当前位置减去目标位置(0 表示已在目标上)。</param>
    /// <param name="velocity">当前位置的变化速度(px/s; 正方向 = 误差增大, 即远离目标)。</param>
    /// <param name="dt">本帧经过的真实时间(秒, &gt;0)。</param>
    /// <param name="newError">推进后的位置误差。</param>
    /// <param name="newVelocity">推进后的速度。</param>
    public static void Step(double error, double velocity, double dt,
        out double newError, out double newVelocity)
    {
        if (dt <= 0)
        {
            newError = error;
            newVelocity = velocity;
            return;
        }

        var c = DampingValue;
        var cmk = c * c - 4.0 * Mass * Stiffness;

        if (Math.Abs(cmk) < 1e-9)
        {
            // 临界阻尼: x = (C1 + C2·t)·e^{r·t}
            var r = -c / (2.0 * Mass);
            var c2 = velocity - r * error;
            var e = Math.Exp(r * dt);
            newError = (error + c2 * dt) * e;
            newVelocity = (c2 + r * (error + c2 * dt)) * e;
        }
        else if (cmk > 0)
        {
            // 过阻尼: 两个实根(本类默认参数就是这一支)
            var sq = Math.Sqrt(cmk);
            var r1 = (-c - sq) / (2.0 * Mass);
            var r2 = (-c + sq) / (2.0 * Mass);
            var c2 = (velocity - r1 * error) / (r2 - r1);
            var c1 = error - c2;
            var e1 = Math.Exp(r1 * dt);
            var e2 = Math.Exp(r2 * dt);
            newError = c1 * e1 + c2 * e2;
            newVelocity = c1 * r1 * e1 + c2 * r2 * e2;
        }
        else
        {
            // 欠阻尼(仅当 ratio<1 时出现): 带阻尼的振荡
            var alpha = -c / (2.0 * Mass);
            var w = Math.Sqrt(-cmk) / (2.0 * Mass);
            var c1 = error;
            var c2 = (velocity - alpha * error) / w;
            var e = Math.Exp(alpha * dt);
            var cos = Math.Cos(w * dt);
            var sin = Math.Sin(w * dt);
            newError = e * (c1 * cos + c2 * sin);
            newVelocity = e * ((alpha * c1 + c2 * w) * cos + (alpha * c2 - c1 * w) * sin);
        }
    }

    /// <summary>
    /// 一次滚轮输入之后的新目标与新速度(纯逻辑, 便于单测)。
    ///
    /// 契约:
    ///   · 同向连滚: 在旧目标上继续累加距离, 并**保留当前速度** —— 弹簧带着惯性继续追,
    ///     不重启动画、不积压队列, 连滚时速度平滑叠加而不是每次重新起步。
    ///   · 反向滚动: 丢掉还没走完的余量、把速度清零, 直接从当前位置朝反方向起新的一段 ——
    ///     用户反手时立刻响应, 但位置依旧走曲线(不会"啪"地反向跳)。
    ///   · 结果夹在 [min,max] 内; 到边界后不再产生距离。
    /// </summary>
    public static void Retarget(
        double current, double target, double velocity, double delta,
        double min, double max,
        out double newTarget, out double newVelocity)
    {
        var remaining = target - current;
        var deltaSign = Sign(delta);
        var reversing =
            (velocity != 0 && deltaSign != Sign(velocity)) ||
            (Math.Abs(remaining) > 0.01 && deltaSign != Sign(remaining));

        newVelocity = reversing ? 0 : velocity;
        newTarget = Math.Clamp(reversing ? current + delta : target + delta, min, max);
    }

    private static int Sign(double value) => value > 0 ? 1 : value < 0 ? -1 : 0;
}
