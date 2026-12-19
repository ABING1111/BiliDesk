using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 弹幕运动数学: 位移、透明度、泳道高与时钟外推/校准的纯函数。
///
/// 弹幕位移与透明度完全由视频时钟算出(见 PlayerWindow.OnDanmakuRendering), 不走 WPF 动画 ——
/// 视频暂停时媒体时间不前进, 弹幕自然停住。算式抽成纯函数, 可脱离播放器窗口单独测试。
/// </summary>
public static class DanmakuMotion
{
    /// <summary>
    /// 滚动弹幕当前的横坐标。
    ///
    /// <paramref name="canvasWidth"/> 画布宽; <paramref name="width"/> 本条弹幕宽;
    /// <paramref name="elapsed"/> 自上屏起经过的**媒体**秒数; <paramref name="totalSeconds"/> 横穿总时长。
    ///
    /// 起点是画布右缘之外(canvasWidth), 终点是 -width —— 即右边缘刚好完全离开左侧。
    /// 线性: 弹幕必须匀速, 任何缓动都会看起来忽快忽慢。
    /// </summary>
    public static double RollingX(double canvasWidth, double width, double elapsed, double totalSeconds)
    {
        if (totalSeconds <= 0) return canvasWidth;
        if (elapsed <= 0) return canvasWidth;
        var p = Math.Min(1.0, elapsed / totalSeconds);
        return canvasWidth - p * (canvasWidth + width);
    }

    /// <summary>
    /// 固定弹幕(顶部/底部)当前的不透明度。
    ///
    /// 前 (total-淡出) 秒保持全不透明, 最后 <paramref name="fadeSeconds"/> 秒线性淡出(默认 0.6 秒)。
    /// </summary>
    public static double FixedOpacity(double elapsed, double totalSeconds, double fadeSeconds = 0.6)
    {
        if (elapsed <= 0) return 1.0;
        if (elapsed >= totalSeconds) return 0.0;
        var fadeStart = Math.Max(0, totalSeconds - fadeSeconds);
        if (elapsed < fadeStart) return 1.0;
        return Math.Max(0, 1.0 - (elapsed - fadeStart) / fadeSeconds);
    }

    /// <summary>这条弹幕是否已经到点、该从画布上摘掉了</summary>
    public static bool IsFinished(double elapsed, double totalSeconds) => elapsed >= totalSeconds;

    // ------------------------------------------------------------ 速度/字号/不透明度档位

    /// <summary>
    /// 速度档位的上下界(闭区间)。0 = 最慢, <see cref="MaxSpeedLevel"/> = 最快。
    /// 与 SettingsStore.DanmakuSpeedLevel 的夹取范围保持一致。
    /// </summary>
    public const int MinSpeedLevel = 0;
    public const int MaxSpeedLevel = 4;

    /// <summary>各档的中文文案(0→最慢 … 4→最快), 设置页与播放器共用。</summary>
    public static readonly string[] SpeedLevelLabels = { "慢", "较慢", "适中", "较快", "极快" };

    /// <summary>滚动弹幕横穿屏幕的时长(秒), 按速度档位索引, 档位越大越快。</summary>
    private static readonly double[] ScrollSecondsByLevel = { 12.0, 10.0, 8.0, 6.5, 5.0 };

    /// <summary>固定弹幕停留时长(秒), 按速度档位索引。滚动快则固定久一点才不至于一闪而过。</summary>
    private static readonly double[] FixedSecondsByLevel = { 6.0, 5.0, 4.0, 3.5, 3.0 };

    /// <summary>
    /// 把速度档位换算成滚动弹幕横穿时长(秒)。
    /// 越界先夹再索引: 配置可能被手改成 -3 或 99, 直接当下标会抛 IndexOutOfRange。
    /// </summary>
    public static double ScrollSeconds(int level)
        => ScrollSecondsByLevel[Clamp(level, MinSpeedLevel, MaxSpeedLevel)];

    /// <summary>把速度档位换算成固定弹幕停留时长(秒)。越界同样先夹。</summary>
    public static double FixedSeconds(int level)
        => FixedSecondsByLevel[Clamp(level, MinSpeedLevel, MaxSpeedLevel)];

    /// <summary>该档位的文案; 越界返回中间档的文案(与上面的夹取保持一致)。</summary>
    public static string SpeedLabel(int level) => SpeedLevelLabels[Clamp(level, MinSpeedLevel, MaxSpeedLevel)];

    /// <summary>
    /// 不透明度百分比 → alpha(0~1)。返回的是"基线 alpha":
    /// 固定弹幕的淡出是乘在这个基线上的(见 <see cref="FixedOpacity"/> 的调用方)。
    /// </summary>
    public static double OpacityFromPercent(int percent) => Math.Clamp(percent, 0, 100) / 100.0;

    /// <summary>
    /// 字号百分比 → 实际字号。
    /// <paramref name="baseSize"/> 是基准字号(现在 24)。越界先夹, 免得 0 号字看不见 / 3000 号字铺满屏。
    /// </summary>
    public static double FontSizeFromPercent(int percent, double baseSize)
        => baseSize * Math.Clamp(percent, 20, 400) / 100.0;

    /// <summary>夹取到 [min, max]。</summary>
    private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

    // ------------------------------------------------------------ 泳道高

    /// <summary>
    /// 泳道高系数(纯文字, 无底衬): 字号 × 1.5。
    /// 数值不能动, 否则关闭胶囊底衬时的观感会变。
    /// </summary>
    public const double LaneRatio = 1.5;

    /// <summary>
    /// 泳道高系数(带胶囊底衬): 字号 × 1.9。
    /// 胶囊比纯文字上下各多出内边距(见 PlayerWindow 里的 DanmakuPillPadding), 字号 × 1.5
    /// 容不下, 泳道必须跟着长高, 否则相邻胶囊会上下压在一起。
    /// </summary>
    public const double PillLaneRatio = 1.9;

    /// <summary>
    /// 单条泳道的高度(像素)。字号与泳道高必须联动, 否则弹幕会上下叠在一起。
    /// </summary>
    /// <param name="fontSize">实际字号</param>
    /// <param name="pill">是否带胶囊底衬</param>
    public static double LaneHeight(double fontSize, bool pill)
        => fontSize * (pill ? PillLaneRatio : LaneRatio);

    // ------------------------------------------------------------ 弹幕时钟外推

    /// <summary>
    /// 由"校准点 + 墙钟流逝"外推出当前媒体时间(秒)。
    ///
    /// 必须乘倍速: 弹幕时钟靠 Stopwatch 外推, 只在约 4Hz 的 TimeChanged 上被校准回真实媒体时间。
    /// 媒体时间在 2 倍速下走得比墙钟快一倍, 不乘倍速时外推值持续落后, 每约 250ms 被校准强行拉回,
    /// 表现为弹幕走一段突然跳一截。倍速越大越明显(0.5x 则相反)。
    /// </summary>
    /// <param name="baseMediaSeconds">上次校准到的媒体时间(秒)</param>
    /// <param name="wallSeconds">自那次校准起, 墙钟流逝的秒数</param>
    /// <param name="rate">当前播放倍速(1.0 = 原速)。&lt;=0 的脏值按 1.0 处理。</param>
    public static double Extrapolate(double baseMediaSeconds, double wallSeconds, double rate)
        => baseMediaSeconds + wallSeconds * (rate > 0 ? rate : 1.0);

    // ------------------------------------------------------------ 时钟校准

    /// <summary>
    /// 把"外推值"向"实测值"收敛, 并返回应该采用的新基准。
    ///
    /// 不直接赋值(= 硬校准): 外推与校准源之间总有相位差(事件排队、倍速切换、缓冲),
    /// 每次硬拽一下就是"匀速走一段 → 跳一截"。
    /// 小偏差按 <paramref name="gain"/> 收敛(位置连续), 大偏差直接对齐 ——
    /// 拖进度条/换片这种位置本来就该突变的场景必须立刻纠偏。
    /// </summary>
    /// <param name="current">当前外推值(秒)</param>
    /// <param name="measured">实测媒体时间(秒)</param>
    /// <param name="tolerance">小于这个偏差就当作噪声, 不收敛(秒)</param>
    /// <param name="gain">每次校准吃掉偏差的比例(0~1)</param>
    /// <param name="snapThreshold">超过这个偏差视为 seek, 直接对齐(秒)</param>
    public static double Calibrate(double current, double measured,
        double tolerance = 0.02, double gain = 0.25, double snapThreshold = 1.5)
    {
        if (double.IsNaN(measured) || double.IsInfinity(measured)) return current;

        var delta = measured - current;
        var abs = Math.Abs(delta);

        // 大偏差: 这是 seek / 换片 / 长时间卡顿后的重新对齐, 慢慢爬会让弹幕错位好几秒
        if (abs >= snapThreshold) return measured;
        // 噪声: 别为了几毫秒去动基准, 那只会把平滑的位移搅出细碎抖动
        if (abs <= tolerance) return current;

        var g = gain <= 0 ? 1.0 : (gain >= 1 ? 1.0 : gain);
        return current + delta * g;
    }
}

