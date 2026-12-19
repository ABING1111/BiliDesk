using System;

namespace BiliDesk.Services;

/// <summary>UI 线程冻结时看门狗该做什么(见 <see cref="UiFreezePolicy"/>)</summary>
public enum UiFreezeAction
{
    /// <summary>一切正常(或者已经报告过了, 别刷屏)</summary>
    None,

    /// <summary>确认冻结: 把现场写进日志</summary>
    Report,
}

/// <summary>
/// "UI 线程卡住"的判定。
///
/// 原生崩溃(libvlc 里的 0xc0000005)靠崩溃转储抓(见 <see cref="CrashDumpService"/>);
/// UI 线程死锁/长时间阻塞时窗口还在但点了没反应, 被强杀后 .NET 异常处理器没机会跑、
/// errors.txt 也是空的, 只能由后台线程定期向 UI 线程派空操作并计时来发现。
///
/// 纯逻辑类: 阈值、锁存(同一场冻结只报一次)、恢复判定都与 WPF 无关, 便于单测。
/// 判定模型: 看门狗派空操作后分段等待, 每 200ms 醒一次累计"未响应时长", 越过阈值立即报告
/// (此时 UI 线程仍卡着, "当时在做的那件事"的标记还在); 操作真正完成后才由
/// <see cref="OnResponsive"/> 解锁。入参是累计未响应时长而非单趟往返耗时,
/// 不能靠"传个小数字给 Tick"顺带解锁, 否则探测轮次一换(每轮最多等一分钟)锁存就被误清、一次长冻结重复报。
/// </summary>
public sealed class UiFreezePolicy
{
    /// <summary>累计未响应超过这个值(毫秒)就认定 UI 线程被卡住。</summary>
    public const long DefaultThresholdMs = 5_000;

    private readonly long _thresholdMs;
    private bool _reported;

    public UiFreezePolicy(long thresholdMs = DefaultThresholdMs)
        => _thresholdMs = thresholdMs > 0 ? thresholdMs : DefaultThresholdMs;

    /// <summary>当前是否已经报告过这一场冻结</summary>
    public bool Reported => _reported;

    /// <summary>
    /// 观察一次采样: UI 线程还没响应, 累计未响应 <paramref name="unresponsiveMs"/> 毫秒。
    /// </summary>
    /// <param name="unresponsiveMs">从派发那次操作起, 累计等了多久还没回来</param>
    public UiFreezeAction Tick(long unresponsiveMs)
    {
        if (unresponsiveMs < _thresholdMs) return UiFreezeAction.None;

        // 已经报过了就别再报: 冻住 30 秒不该在日志里写 30 条。
        if (_reported) return UiFreezeAction.None;

        _reported = true;
        return UiFreezeAction.Report;
    }

    /// <summary>
    /// UI 线程响应了 —— 冻结结束, 解锁。
    ///
    /// 必须解锁: 否则一天里卡三次只有第一次会被记录, 而"第几次卡"是判断是否稳定复现的关键信息。
    /// 只在操作真的完成时调(看门狗知道这件事); 不能用"传个小数字给 Tick"顺带解锁,
    /// 否则探测轮次一换就会误清锁存, 一次长冻结会重复报。
    /// </summary>
    public void OnResponsive() => _reported = false;
}
