using System;
using System.Threading.Tasks;
using BiliDesk.Services;
using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow
{
    // ------------------------------------------------------------ 停流护栏(2026-12-16, issue #185)
    //
    // ★★★ 为什么这一小段值得单独成文件:
    //   `EngineStop()` 会阻塞到 LibVLC 的 input 线程真正退出(`input_Close → vlc_join`)。
    //   只要那条线程自己卡住了(issue #185: 软解 HEVC 把 picture_pool 占满,
    //   worker 全堵在 `picture_pool_Wait`), Stop 就**永不返回** —— 在 UI 线程上调它
    //   等于把整个窗口钉死, 用户连关闭都要靠任务管理器(见转储里 0 号线程停在 vlc_join)。
    //   所以: 重建路径上的 Stop 一律走这里(后台线程 + 超时 + 锁存), 绝不留在 UI 线程。

    /// <summary>停流护栏: 等 Stop 返回的上限, 超时即判定内核无响应(见 <see cref="PlayerStopGuard"/>)。</summary>
    private readonly PlayerStopGuard _stopGuard = new();

    /// <summary>
    /// 是否已经有一次重建在跑。
    /// ★ 重建改成 async 之后, Stop 那 1 秒是"窗口活着"的 1 秒 —— 期间心跳、进度条、
    ///   遮罩回退都可能再叫一次重建。两条重建交错会把 Media/续播位置互相覆盖, 所以只放一条进来。
    /// </summary>
    private bool _rebuildInFlight;

    /// <summary>内核无响应时给用户看的唯一一句话(不要自己另编, 改这里就够)。</summary>
    private const string PlayerKernelHungText = "播放器内核无响应，请关闭此窗口后重新打开";

    /// <summary>
    /// 后台停流, 并给等待设上限。返回 false = 内核已无响应(调用方必须**放弃**本次重建)。
    ///
    /// ★ 为什么不是简单 `await Task.Run(() => EngineStop())`: 那样 UI 确实不冻了, 但当前
    ///   这条 await 会永远挂着, 调用链(遮罩、续播状态、重建闸门)全部停在半路 ——
    ///   用户看到的是永久转圈。给等待封顶之后我们还能体面收场: 换失败态 + 明确指引。
    /// ★ 超时后**不要**再调 `EnginePlay()`: 旧 input 还活着(它只是卡死), play() 会被直接忽略;
    ///   更糟的是 libvlc 内部还会为了新 input 再抢一次同一把锁。
    /// </summary>
    private async Task<bool> StopPlayerGuardedAsync(string reason)
    {
        var mp = _mpv;
        if (mp == null) return true;

        // 已经判定跑死: 别再挂一条后台线程, 也别让调用方以为"停成功了"。
        if (!_stopGuard.CanRebuild)
        {
            WritePlayerDebug($"[Stop] 内核已判定无响应, 跳过 Stop({reason})\n");
            return false;
        }

        var stopTask = Task.Run(() =>
        {
            try { mp.Stop(); } catch { /* 已停/未起播/正在拆解 */ }
        });

        // 默认在 UI 线程继续(调用方紧接着要动 _mp.Play 和 WPF 控件)。
        var finished = await Task.WhenAny(stopTask, Task.Delay(_stopGuard.Timeout));
        if (!ReferenceEquals(finished, stopTask))
        {
            _stopGuard.NoteStopHung();
            WritePlayerDebug(
                $"[Stop] ★ Stop() 超过 {_stopGuard.TimeoutMs}ms 未返回({reason}) — " +
                "input 线程疑似卡在 picture_pool_Wait, 判定播放器内核无响应, 本次重建放弃\n");
            DiagnosticsState.Note("播放器内核无响应(Stop 超时)");
            return false;
        }

        // Stop 自己抛异常时 Task 正常完成, 这里不做额外判断: 旧 input 已经不在了。
        return true;
    }
}
