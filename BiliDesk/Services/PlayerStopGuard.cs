using System;

namespace BiliDesk.Services;

/// <summary>
/// `_mp.Stop()` 的护栏(2026-12-16, issue #185)。
///
/// ★ 问题: `libvlc_media_player_stop` 内部是 `input_Close → vlc_join(输入线程)`,
///   只要那条 input 线程自己卡死了(issue #185 里是 `picture_pool_Wait`),
///   这个调用就**永不返回**。旧代码在 WPF UI 线程上直接调它, 于是整个窗口彻底无响应,
///   连关闭都要靠任务管理器强杀 —— 转储里 0 号线程正停在 `vlc_join`。
///
/// ★ 修法: Stop 一律丢到后台线程(Task), 并且等它有上限。
///   超时说明内核已经跑死: 记一个**锁存标记**, 之后不再尝试重建
///   (再调 Stop 只会再挂一条后台线程, Play 也不会被接受), 由 UI 给出
///   "请关闭此窗口后重新打开"的明确指引。关闭窗口本身走后台拆解, 不受影响。
///
/// ★ 为什么锁存而不是自动复位: 同一个 `MediaPlayer` 实例一旦卡死就再也回不来,
///   能真正恢复的只有"关掉播放器窗口重新打开"(会 new 一个 MediaPlayer)。
///   所以本对象只活在单个窗口里, 不需要复位接口。
///
/// ★ 为什么抽成纯逻辑类: 没有 WPF/LibVLC 依赖, 超时与锁存行为可以直接进单测
///   (见 BiliDesk.Tests/PlayerStopGuardTests)。
/// </summary>
public sealed class PlayerStopGuard
{
    /// <summary>等 Stop 返回的上限。正常实测约 1 秒(见 TeardownAndCloseAsync), 8 秒已经远超任何正常抖动。</summary>
    public const int DefaultTimeoutMs = 8_000;

    private volatile bool _kernelHung;

    /// <summary>等 Stop 返回的上限(毫秒)。单测可以调小, 生产用默认值。</summary>
    public int TimeoutMs { get; set; } = DefaultTimeoutMs;

    /// <summary>播放器内核是否已被判定无响应(Stop 超时过)</summary>
    public bool KernelHung => _kernelHung;

    /// <summary>还能不能再试一次重建(内核没跑死才行)</summary>
    public bool CanRebuild => !_kernelHung;

    /// <summary>Stop 超时了: 记下"内核无响应", 之后不再尝试重建</summary>
    public void NoteStopHung() => _kernelHung = true;

    /// <summary>把上限换算成 Task.Delay 需要的 TimeSpan(顺带兜住非法配置)</summary>
    public TimeSpan Timeout => TimeSpan.FromMilliseconds(Math.Max(1, TimeoutMs));
}
