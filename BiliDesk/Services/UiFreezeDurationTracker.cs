using System;

namespace BiliDesk.Services;

/// <summary>
/// 一场 UI 冻结的**真实持续时长**追踪(2026-12-05 新增)。
///
/// ★★★ 为什么必须有它(本机 errors.txt 实测):
///   看门狗已经能判定"UI 线程卡住了", 但报告里那句"无响应约 5.1 秒"**不是真实时长** ——
///   5.1s 恒等于 <see cref="UiFreezePolicy.DefaultThresholdMs"/>(5000) + 一次 200ms 的探测分段,
///   也就是"刚越过阈值的那一拍"。冻 5 秒和冻 60 秒在日志里长得一模一样。
///   ⇒ 于是无法回答最基本的问题: 这次是"轻微卡顿"还是"用户以为死机了"?
///     而这两者的处理优先级完全不同。
///
/// ★ 为什么不能直接在看门狗里记一个开始时刻:
///   探测是**分段等**的(每 200ms 醒一次), 而每一轮的等待上限是 60 秒
///   (<see cref="UiFreezeWatchdog"/> 的 ProbeWaitCapMs)。一次 90 秒的冻结会跨过至少两轮探测,
///   如果只在一轮内记时刻, 第二轮的"开始时刻"会被重置 ⇒ 报出来的时长又变短了。
///   ⇒ 所以状态必须**跨轮次**存活, 由本类持有; 只有"确认 UI 线程重新响应"才收尾。
///
/// ★ 纯逻辑(不碰 Dispatcher/时钟): 时长由调用方把 `Environment.TickCount64` 传进来,
///   这样"跨轮次累计""只判一次""恢复后复位"三条规则都能单测 ——
///   而真冻住 UI 线程这件事在单测里根本复现不了(见 <see cref="UiFreezePolicy"/> 的同类说明)。
/// </summary>
public sealed class UiFreezeDurationTracker
{
    /// <summary>当前这场冻结是从什么时候开始的(0 = 当前没有在追踪)。</summary>
    private long _startedAt;

    /// <summary>这场冻结是否已经上报过(没上报就不必再报"冻结结束")。</summary>
    private bool _reported;

    /// <summary>这场冻结已经报出去的时长(毫秒); 0 = 还没有报告过。</summary>
    private long _reportedMs;

    /// <summary>当前是否正在追踪一场冻结。</summary>
    public bool IsTracking => _startedAt != 0;

    /// <summary>这一场冻结已经上报过的时长(毫秒); 0 = 没有。</summary>
    public long ReportedMs => _reportedMs;

    /// <summary>
    /// 记录"冻结从这一刻开始"。重复调用**不会**重置开始时刻 —— 见类注释里跨轮次的说明。
    /// </summary>
    /// <param name="nowTick">当前时刻(<see cref="Environment.TickCount64"/>)</param>
    public void Begin(long nowTick)
    {
        if (_startedAt != 0) return;   // 已经在追踪: 保住最早的开始时刻
        _startedAt = nowTick;
        _reported = false;
        _reportedMs = 0;
    }

    /// <summary>
    /// 冻结仍在持续, 且这一刻要上报一次。返回**从开始到现在的总时长**(毫秒)。
    ///
    /// ★ 与 <see cref="UiFreezePolicy"/> 的分工: 那边管"该不该报"(阈值 + 一场只报一次),
    ///   这边管"这场到底多长了"。所以调用方应当在 policy 判出 Report 时调它。
    /// ★ 重复调用会返回**更大**的时长(冻结在持续), 并刷新 <see cref="ReportedMs"/> ——
    ///   调用方据此决定要不要补一条"仍在持续"的记录(默认只报第一次)。
    /// </summary>
    /// <param name="nowTick">当前时刻(<see cref="Environment.TickCount64"/>)</param>
    public long NoteReport(long nowTick)
    {
        if (_startedAt == 0) Begin(nowTick);
        _reported = true;
        _reportedMs = Elapsed(nowTick);
        return _reportedMs;
    }

    /// <summary>
    /// UI 线程**重新响应**了: 收尾这场冻结。
    ///
    /// 返回 true 表示"这一场之前确实上报过", 调用方据此补一条"冻结结束 + 实际持续多久";
    /// 返回 false 表示根本没上报过(轻微卡顿, 没越过阈值), 不该写日志。
    /// 无论哪种情况, 追踪状态都会被复位, 下一场冻结从头计时。
    /// </summary>
    /// <param name="nowTick">当前时刻(<see cref="Environment.TickCount64"/>)</param>
    /// <param name="totalMs">这场冻结的真实总时长(毫秒)</param>
    public bool OnRecovered(long nowTick, out long totalMs)
    {
        if (_startedAt == 0)
        {
            totalMs = 0;
            return false;
        }

        totalMs = Elapsed(nowTick);
        var wasReported = _reported;
        Reset();
        return wasReported;
    }

    /// <summary>强制复位(进程退出 / 看门狗停止时调)。</summary>
    public void Reset()
    {
        _startedAt = 0;
        _reported = false;
        _reportedMs = 0;
    }

    /// <summary>
    /// 从开始到 <paramref name="nowTick"/> 的时长(毫秒)。
    /// ★ 夹到 0 以上: TickCount64 单调递增, 但测试会传入任意值, 别让负数漏出去。
    /// </summary>
    private long Elapsed(long nowTick)
    {
        var ms = nowTick - _startedAt;
        return ms > 0 ? ms : 0;
    }
}
