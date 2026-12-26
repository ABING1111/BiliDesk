using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 主进度条的平滑显示时钟(纯逻辑, 不依赖 WPF): 播放心跳每 ~500ms 给一个引擎确认位置,
/// 本类在两次心跳之间输出按墙钟连续推进的媒体时间(ms), 消除"半秒跳一格"的阶梯感。
///
/// 约定(改动前务必读):
///  1. 每一段的起点永远取**当前已输出的连续位置**(Evaluate 到此刻的值), 不是 confirmedMediaMs ——
///     这样引擎时钟块量化带来的小偏差(±几十~几百 ms)只改变这一小段的前进速度, 不会让位置瞬间回跳。
///  2. 段终点 = 本次确认位置 + 倍速 × 心跳间隔, 到点后若下一拍还没来则**停在段终点**不再外推 ——
///     网络卡顿/位置冻结时最多提前滑一个心跳的量就停住, 绝不会无限往前冲。
///  3. 正常前进段内 <see cref="Evaluate"/> 只进不退: 确认位置略落后于当前显示值时靠放慢/短暂停住吸收,
///     绝不让进度条在正常播放中自己倒退。
///  4. 偏差超过 <c>snapThresholdMs</c>(seek/重播/换片等突跳)或处于暂停(!isPlaying)时直接 Snap 对齐 ——
///     跳转必须立刻到位, 不能演成一段"扫过去"的假快进。
/// </summary>
public sealed class SmoothProgressClock
{
    private const double DefaultIntervalWallMs = 500;

    private double _startMs;
    private double _endMs;
    private double _durationWallMs = 1;
    private long _segmentStartWallMs;
    private double _valueMs;
    private bool _segmentActive;

    /// <summary>当前连续输出的媒体位置(ms, ≥ 0)。</summary>
    public double ValueMs => _valueMs;

    /// <summary>立即钉到指定媒体位置并停掉当前段(换片 / seek 钉值 / 暂停 / 拖动开始时调用)。</summary>
    public void Snap(double mediaMs, long wallMs)
    {
        mediaMs = SanitizeMediaMs(mediaMs);
        _startMs = mediaMs;
        _endMs = mediaMs;
        _valueMs = mediaMs;
        _segmentStartWallMs = wallMs;
        _durationWallMs = 1;
        _segmentActive = false;
    }

    /// <summary>
    /// 收到一次播放位置心跳: 锚定当前连续位置并开出通往下一次预计位置的新段; 暂停时直接钉到确认位置。
    /// </summary>
    /// <param name="confirmedMediaMs">心跳从引擎读到的确认媒体位置(ms)。</param>
    /// <param name="wallMs">本次心跳墙钟(Environment.TickCount64)。</param>
    /// <param name="intervalWallMs">当前心跳间隔(墙钟 ms)。</param>
    /// <param name="rate">当前播放倍速(内部夹在 0.25~8)。</param>
    /// <param name="isPlaying">引擎当前是否在播放。</param>
    /// <param name="snapThresholdMs">判为"突跳而非正常步进"的偏差阈值(ms)。</param>
    public double OnHeartbeat(double confirmedMediaMs, long wallMs, double intervalWallMs,
        double rate, bool isPlaying, double snapThresholdMs)
    {
        confirmedMediaMs = SanitizeMediaMs(confirmedMediaMs);
        if (double.IsNaN(intervalWallMs) || double.IsInfinity(intervalWallMs) || intervalWallMs < 50)
            intervalWallMs = DefaultIntervalWallMs;
        if (double.IsNaN(rate) || double.IsInfinity(rate) || rate <= 0) rate = 1.0;
        rate = Math.Clamp(rate, 0.25, 8.0);
        if (double.IsNaN(snapThresholdMs) || snapThresholdMs < 0) snapThresholdMs = 0;

        if (!isPlaying)
        {
            Snap(confirmedMediaMs, wallMs);
            return _valueMs;
        }

        // 先把上一段算到当前墙钟, 段起点接上当前输出值 —— 段与段之间位置零跳变。
        var current = Evaluate(wallMs);
        if (Math.Abs(confirmedMediaMs - current) > snapThresholdMs)
        {
            Snap(confirmedMediaMs, wallMs);
            return _valueMs;
        }

        _startMs = current;
        // 段终点不低于当前位置: 确认位置偶发偏小(引擎时钟粒度)时宁可短暂慢走/停住, 也不倒退。
        _endMs = Math.Max(current, confirmedMediaMs + rate * intervalWallMs);
        _segmentStartWallMs = wallMs;
        _durationWallMs = Math.Max(50, intervalWallMs);
        _segmentActive = true;
        return _valueMs;
    }

    /// <summary>推进并返回 wallMs 时刻的连续媒体位置(ms)。</summary>
    public double Evaluate(long wallMs)
    {
        if (!_segmentActive) return _valueMs;
        var t = (wallMs - _segmentStartWallMs) / _durationWallMs;
        if (t < 0) t = 0;
        if (t > 1) t = 1;
        _valueMs = _startMs + (_endMs - _startMs) * t;
        return _valueMs;
    }

    private static double SanitizeMediaMs(double mediaMs)
        => double.IsNaN(mediaMs) || double.IsInfinity(mediaMs) || mediaMs < 0 ? 0 : mediaMs;
}
