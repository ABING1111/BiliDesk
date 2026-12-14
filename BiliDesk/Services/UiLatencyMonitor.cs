using System;
using System.Diagnostics;
using System.Windows.Threading;

namespace BiliDesk.Services;

/// <summary>
/// UI 线程延迟的常驻监控(2026-12-05 新增)。
///
/// ★ 原理: 用一个 <see cref="DispatcherTimer"/> 以固定间隔排队, 然后比较
///   "**应该**触发的时刻"与"**实际**触发的时刻" —— 差值就是 UI 线程被占用的时长。
///   这是 WPF 里最廉价、最不侵入的"界面到底卡不卡"的度量: 不需要改任何业务代码,
///   也不需要像 <see cref="UiFreezeWatchdog"/> 那样从后台线程派发(那个要跨线程等待)。
///
/// ★ 与 <see cref="UiFreezeWatchdog"/> 的分工:
///   · 看门狗抓的是**灾难**(>5s 冻结, 用户以为死机), 采样稀疏, 带现场快照;
///   · 本类抓的是**日常手感**(几十毫秒的持续卡顿), 高频采样, 只出统计。
///   两者互补: 一个回答"有没有出事", 一个回答"平时顺不顺"。
///
/// ★ 为什么用 Background 优先级: 用 Normal/Render 的话, 计时器自己会插到业务消息前面,
///   反而**制造**延迟(还会污染自己的测量)。Background 意味着"等 UI 线程空下来" ——
///   恰恰是我们要测的东西。
///
/// ★ 为什么间隔取 250ms: 太密(如 16ms)自己就成了负担, 也会让日志/统计暴涨;
///   太疏(如 5s)则抓不到几秒级的卡顿。250ms 在"够灵敏"与"几乎无开销"之间。
///
/// ★ 开销: 每次 tick 只做一次 <see cref="Stopwatch.GetTimestamp"/> 差值 + 一次数组自增。
///   实测可以忽略(见 <see cref="UiLatencyStats"/> 的直方图设计)。
/// </summary>
public sealed class UiLatencyMonitor
{
    /// <summary>采样间隔(毫秒)。见类注释里为什么是 250。</summary>
    private const int SampleIntervalMs = 250;

    /// <summary>多久汇报一次(毫秒)。1 分钟: 足够平滑, 又不至于让日志太长。</summary>
    private const int ReportIntervalMs = 60_000;

    /// <summary>
    /// p95 超过这个值才额外记一条事件流水(毫秒)。
    ///
    /// ★ 为什么要这道闸: 每分钟无条件写一条 Note 会让"最近事件"环形缓冲(300 条)
    ///   全被这类例行汇报占满 —— 真出问题时反而看不到业务事件了。
    ///   ⇒ 状态值(<see cref="DiagnosticsState.Set"/>)每分钟都更新(覆盖写, 不占流水),
    ///     只有"明显变差"才追加一条流水。
    /// </summary>
    private const int SlowP95Ms = 100;

    private readonly DispatcherTimer _timer;
    private readonly UiLatencyStats _stats = new();
    private readonly object _gate = new();

    /// <summary>
    /// 上一次 tick 的**期望**触发时刻(Stopwatch 时间戳); 0 = 还没开始。
    ///
    /// ★★★ 2026-12-05 修: 这个值必须**锚定到真实时刻后重新夹回**, 不能一路累加下去。
    ///   初版写的是 <c>_expectedTimestamp += 间隔</c>(纯累加), 而 DispatcherTimer 的实际
    ///   间隔总会比设定值略长(哪怕每拍只多 1ms 的调度延迟) —— 误差会**线性累积**:
    ///   250ms 间隔、每拍多 1ms, 5 分钟后滞后就被顶到 5000ms 的截断上限, 此后**永远报满值**,
    ///   指标彻底失真(而且看起来"一直很卡", 会把人引向完全错误的方向)。
    ///   现在每次都用"真实 now"把期望值拉回来, 只保留一个间隔的相位:
    ///   单次卡顿仍然能被量到(那一刻 now 明显超前), 但不会跨拍累积。
    /// </summary>
    private long _expectedTimestamp;

    /// <summary>上一次汇报的时刻(Stopwatch 时间戳)。</summary>
    private long _lastReportTimestamp;

    /// <summary>累计采样次数(诊断用)。</summary>
    private long _sampleCount;

    /// <summary>累计观测到的最大延迟(毫秒, 跨汇报周期保留)。</summary>
    private int _worstMs;

    /// <summary>
    /// 滞后超过这个值(毫秒)才做归因: 记下"这一分钟最长一帧当时在做什么"。
    /// ★ 为什么需要: 汇总行只有 p50/p95/max —— 知道"卡了 1.9 秒"，但不知道卡在哪。
    ///   实测(2026-12-15, 播放器起播 + 评论列表渲染) max=1924ms，只看汇总行无法定位，
    ///   只能去抓 dmp。归因直接复用 <see cref="DiagnosticsState.BeginUiOperation"/> 的标记，
    ///   不额外抓栈、不加开销。
    /// </summary>
    private const int AttributeLagMs = 800;

    /// <summary>本汇报周期内最长一帧的滞后(毫秒)与当时的 UI 操作标记。</summary>
    private int _minuteWorstMs;
    private string _minuteWorstLabel = "";

    /// <summary>是否启用。环境变量 <c>BILIDESK_NO_UI_LATENCY=1</c> 可关闭(与其它诊断开关同风格)。</summary>
    public static bool Enabled { get; } =
        Environment.GetEnvironmentVariable("BILIDESK_NO_UI_LATENCY") != "1";

    public UiLatencyMonitor(Dispatcher dispatcher)
    {
        // ★ Background: 见类注释。计时器自己的 Tick 不该抢在业务消息前面。
        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(SampleIntervalMs), DispatcherPriority.Background,
            OnTick, dispatcher);
        _timer.Stop();
    }

    /// <summary>最近一分钟的统计快照(给"导出诊断报告"用)。</summary>
    public string LastMinuteSummary
    {
        get { lock (_gate) return _stats.Describe(); }
    }

    /// <summary>累计观测到的最差延迟(毫秒)。</summary>
    public int WorstMs => Volatile.Read(ref _worstMs);

    /// <summary>累计采样次数。</summary>
    public long SampleCount => Interlocked.Read(ref _sampleCount);

    /// <summary>启动监控。</summary>
    public void Start()
    {
        if (!Enabled) return;
        var now = Stopwatch.GetTimestamp();
        _expectedTimestamp = now;
        _lastReportTimestamp = now;
        _timer.Start();
    }

    /// <summary>停止监控(进程退出时调)。</summary>
    public void Stop()
    {
        _timer.Stop();
        _expectedTimestamp = 0;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var freq = (double)Stopwatch.Frequency;

        // ---- 1. 量这一次的滞后 ----
        if (_expectedTimestamp != 0)
        {
            // ★★★ 关键: 用"距**上一次真实 tick** 过了多久"来算滞后, 而不是
            //   "距上一次**期望**时刻过了多久"。见字段上的说明 ——
            //   纯累加期望值会让计时器自身的调度误差线性累积, 几分钟后指标永远报满值。
            var elapsedMs = (now - _expectedTimestamp) / TicksPerMs;
            var lagMs = ComputeLagMs(elapsedMs, SampleIntervalMs);

            if (lagMs > 0)
            {
                // ★ 上限截断: 进程被挂起(睡眠/休眠/调试器断点)会让滞后变成几分钟,
                //   那不是"UI 卡顿", 会彻底带偏统计。超过 5 秒的样本按 5 秒记 ——
                //   反正那种量级已经由 UiFreezeWatchdog 单独抓了。
                var clamped = Math.Min(lagMs, 5_000);
                lock (_gate) _stats.Add(clamped);
                Interlocked.Increment(ref _sampleCount);
                if (clamped > Volatile.Read(ref _worstMs))
                    Volatile.Write(ref _worstMs, clamped);

                // ★ 长帧归因: 记下这一分钟里最长那一帧当时挂着的标记(从外到内)。
                if (clamped >= AttributeLagMs && clamped > _minuteWorstMs)
                {
                    _minuteWorstMs = clamped;
                    var active = DiagnosticsState.ActiveUiOperations;
                    _minuteWorstLabel = active.Count == 0
                        ? "(无标记 — 需要在这条路径上补 BeginUiOperation)"
                        : string.Join(" › ", active);
                }
            }

            // ★ 重新锚定到**这一次的真实时刻**(防漂移的关键一行)。
            _expectedTimestamp = now;
        }
        else
        {
            _expectedTimestamp = now;
        }

        // ---- 2. 到点汇报 ----
        if (now - _lastReportTimestamp < (long)(ReportIntervalMs / 1000.0 * freq)) return;
        _lastReportTimestamp = now;
        Report();
    }

    /// <summary>Stopwatch 时间戳 → 毫秒 的换算系数(只在算滞后时用)。</summary>
    private static readonly double TicksPerMs = Stopwatch.Frequency / 1000.0;

    /// <summary>
    /// 由"距上一次 tick 过了多久"算出 UI 滞后(毫秒)。
    ///
    /// ★ 抽成**纯函数**的理由: 这里曾经有过一个很隐蔽的漂移 bug(见 <see cref="_expectedTimestamp"/>)
    ///   —— 纯累加期望值会让计时器自身的调度误差线性累积, 几分钟后滞后恒为上限。
    ///   把它抽出来才能用单测钉住"长时间运行不会漂移"这条性质。
    ///
    /// ★ 语义:
    ///   · 实际间隔 ≤ 设定间隔 ⇒ 没有滞后(计时器准时甚至更早, 记 0);
    ///   · 实际间隔 > 设定间隔 ⇒ 差值就是那次 UI 占用。
    /// </summary>
    /// <param name="elapsedMs">距上一次 tick 的真实毫秒数</param>
    /// <param name="intervalMs">计时器的设定间隔(毫秒)</param>
    /// <returns>滞后毫秒数(≥0)</returns>
    public static int ComputeLagMs(double elapsedMs, int intervalMs)
    {
        if (intervalMs <= 0) return 0;
        var lag = elapsedMs - intervalMs;
        if (lag <= 0) return 0;
        // 超过 int 范围的值(极端挂起)直接夹住, 避免溢出成负数
        return lag >= int.MaxValue ? int.MaxValue : (int)Math.Round(lag);
    }

    /// <summary>汇报最近一分钟的统计, 然后清空(让下一分钟独立统计)。</summary>
    private void Report()
    {
        string summary;
        int p95;
        lock (_gate)
        {
            summary = _stats.Describe();
            p95 = _stats.Percentile(0.95);
            _stats.Reset();
        }

        // ★ 状态项(覆盖写): 每分钟都更新, 但不占"最近事件"环形缓冲。
        // ★ 把"最长一帧当时在做什么"拼进摘要: 汇总行从"知道卡了多久"升级到"知道卡在哪"。
        if (_minuteWorstMs >= AttributeLagMs)
        {
            summary += $" [最长一帧 {_minuteWorstMs}ms @ {_minuteWorstLabel}]";
            _minuteWorstMs = 0;
            _minuteWorstLabel = "";
        }

        DiagnosticsState.Set("UI 延迟(最近1分钟)", summary);

        // ★ 只有明显变差才追加流水, 免得把真实现场挤出 300 条容量。
        if (p95 >= SlowP95Ms)
            DiagnosticsState.Note($"[UI 延迟] 最近一分钟偏慢: {summary}");
    }
}
