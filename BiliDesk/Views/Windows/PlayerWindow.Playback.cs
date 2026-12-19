using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_mp == null) return;

        // 已经播完了: 按播放键就是"重播"。LibVLC 到 EOF 之后直接 Play() 有时不会回到开头,
        // 显式把时间归零最稳。
        if (_ended)
        {
            _ = RestartFromBeginningAsync();
            return;
        }

        if (_mp.IsPlaying)
        {
            _mp.Pause();
            // 记下暂停起点: Paused 事件还没派发到 UI 线程时这里先落账, 长暂停恢复判定不会漏。
            _pausedAtTick = Environment.TickCount64;
            UpdatePlayButton();
            // 暂停是一次"自然的段落结束", 补报一次让云端记录的进度与用户当下的位置一致
            // (否则用户看到一半暂停去网页端, 只能续播到最多 15 秒前的旧位置)
            SyncProgressNow();
            return;
        }

        // ★★ 2026-12-15(issue #171 第 2 条): 长时间暂停(默认 ≥60s)后, 不再直接 _mp.Play()。
        //   libvlc 3.0.24 的 d3d11va 输出池会被暂停帧占满, 直接恢复只会声音继续、画面冻死,
        //   之后拖进度条也救不回来。重建一条新 input(与原视频同一条可靠路径)才能彻底复位。
        var pausedFor = _pausedAtTick > 0 ? Environment.TickCount64 - _pausedAtTick : 0;
        if (SafePlayerState() == VLCState.Paused &&
            PauseResumeReloadPolicy.ShouldRebuild(pausedFor, _isLive, _isListenMode, _ended))
        {
            _pausedAtTick = 0;
            // 注意: 这里还没调 Play —— CurrentPlaybackMs() 读到的仍是暂停时的那一刻。
            _ = ResumeAfterLongPauseAsync(CurrentPlaybackMs(), pausedFor);
            return;
        }

        try { _mp.Play(); } catch { /* 原生对象可能刚好失效 */ }
        _pausedAtTick = 0;
        UpdatePlayButton();

        // 播放若没被接受/还在缓冲中, 同样补报一次当前进度。
        if (!_mp.IsPlaying) SyncProgressNow();
    }

    /// <summary>
    /// 长暂停后的恢复(2026-12-15, issue #171 第 2 条): 重建 Media 并在目标位置起播。
    ///
    /// 为什么不直接 `_mp.Play()`: 见 <see cref="PauseResumeReloadPolicy"/> 的说明。
    /// 复用 RecoverFromFrozenVoutAsync 同一套模式: 先做地址保鲜(暂停十几分钟后 playurl 可能已过期),
    /// 再走 RebuildMediaAndSeek(它内部用 :start-time 定位, 新 input 的音视频一起从目标点起步)。
    /// </summary>
    private async Task ResumeAfterLongPauseAsync(long posMs, long pausedForMs)
    {
        if (_closing || _mp == null || _longPauseResumeInFlight) return;
        var gen = _loadGen;
        _longPauseResumeInFlight = true;
        try
        {
            WriteLibVLCDebug(
                $"[Resume] 长暂停 {pausedForMs / 1000}s → 重建 input 从 {posMs}ms 恢复 " +
                $"(state={SafePlayerState()} softDecode={PlaybackCompatibility.ForceSoftwareDecode})\n");
            ShowLoading(ResumeRecoveringText);
            ClearSeekWatchdog(hideBuffering: false);
            if (ShouldRefreshUrlBeforeRebuild())
            {
                await RefreshPlayUrlAsync();
                if (_closing || gen != _loadGen) return;
            }
            if (_closing || gen != _loadGen) return;
            var target = posMs > 0 ? posMs : (_lastKnownMs > 0 ? _lastKnownMs : 0);
            // 新 input 的统计从 0 开始: 下一拍检测器要重新取基线, 不能拿旧 input 的计数比。
            _lastVoutSampleAt = -1;
            _lastAudioSampleAt = -1;
            await RebuildMediaAndSeek(target, loadingText: ResumeRecoveringText, retryOnFailure: true);
        }
        catch (Exception ex)
        {
            WriteLibVLCDebug($"[Resume] 长暂停恢复异常: {ex}\n");
        }
        finally
        {
            _longPauseResumeInFlight = false;
        }
    }

    /// <summary>长暂停恢复时的加载文案(同时用作日志标签)。</summary>
    private const string ResumeRecoveringText = "正在恢复播放…";

    /// <summary>
    /// 从头重播(播完之后点播放键 / 点遮罩上的「重播」)。
    ///
    /// 这里**不能**只写 `_mp.Time = 0; _mp.Play();` —— 那正是"点了重播没反应"的根因:
    /// LibVLC 到 EOF 之后, 那条 input 已经结束了, 对它发 seek 和 play 都会被丢掉
    /// (状态已经是 Ended, 不再处理控制指令)。所以必须**重新丢一条 Media 进去**,
    /// 让 LibVLC 起一个全新的 input —— 和"点另一个视频"走的是同一条路, 那条路一直是好的。
    ///
    /// 三个来源分别重建: 直播重新拉流、本地文件用 FromPath、在线视频重建音视频组合
    /// (DASH 的音轨是 input-slave 挂上去的, 不带上它重播就只有画面没有声音)。
    /// </summary>
    private async Task RestartFromBeginningAsync()
    {
        if (_closing || _mp == null) return;
        // ★ 用户明确要重播: 把自动连播的倒计时收掉 —— 否则几秒后它又把画面换走,
        //   用户会以为"点重播没反应, 自己跳去别的视频了"。(那一条仍留在队列里。)
        CancelAutoPlayCountdown();
        // 用户明确要从头重播: 删除本机进度, 否则下次打开又跳回旧位置。
        if (!_isLive && !_isLocalPlayback)
            Svc.PlaybackProgress.MarkCompleted(_currentBvid, _currentCid);
        try
        {
            // ★ 先把"能不能重播"验完, 再动界面状态(2026-10-17 修"点重播黑屏"):
            //   早退发生在验完之后 —— 原来先清 `_ended` / 收起 EndOverlay 再验地址,
            //   于是地址取不到(直播失效、本地文件已被删)时直接 return:
            //   遮罩已经收起、"重播"按钮也没了, 手势层又还压着 EOF 那层不透明黑
            //   (见 OnEndReached), 而新 input 永远不会起来 ⇒ 屏幕上一片死黑,
            //   连重试的入口都没有。验不过就什么都不改, 让用户还能再点一次。
            if (_isLive)
            {
                // 直播没有"从头"的概念: 重新连一次拿一条新的流地址
                // (LoadLiveAsync 自己会重置遮罩与加载提示, 所以这里先不管本地状态)
                _ = LoadLiveAsync(_liveRoomId);
                return;
            }

            if (_isLocalPlayback)
            {
                var path = _lastPlayUrl;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                EnterReplayState();
                ShowLoading("正在重新播放…");
                // ★★★ 2026-11-19(issue #88「点重播偶尔失效」): EOF 后那条 input 停在 ENDED,
                //   LibVLC 3 会**直接忽略** play()。必须先 Stop, 与切清晰度/重建/换片同一条规则。
                // ★ 2026-12-16(issue #185): 但仍不能同步 Stop —— 内核卡死时用户点"重播"不该把窗口冻住。
                if (!await StopPlayerGuardedAsync("重播(本地文件)"))
                {
                    ShowFail(PlayerKernelHungText);
                    return;
                }
                if (_closing) return;
                var local = new Media(_libVLC, path, FromType.FromPath);
                PlayMedia(local);
            }
            else
            {
                var url = _lastPlayUrl;
                if (string.IsNullOrEmpty(url)) return;
                EnterReplayState();
                // 给个加载提示: 重播要重新拉一次流, 几秒内不会有画面 ——
                // 没有提示的话用户会以为"点了没反应"(这正是之前那版的观感)。
                // 遮罩由 Playing 事件负责收起。
                ShowLoading("正在重新播放…");
                // ★★★ 2026-11-19(issue #88「点重播偶尔失效」): 必须先 Stop —— EOF 后的
                //   input 已结束, 直接 play() 会被 LibVLC 忽略(与重建/切清晰度同一条规则)。
                // ★ 2026-12-16(issue #185): 同上, 走后台 + 超时, 别让"重播"变成"冻住"。
                if (!await StopPlayerGuardedAsync("重播(远端流)"))
                {
                    ShowFail(PlayerKernelHungText);
                    return;
                }
                if (_closing) return;
                // ★ 聆听态下重播仍然只拉音轨: 重播是"再听一遍", 不该突然开始下视频。
                if (_isListenMode && !string.IsNullOrEmpty(_listenAudioUrl))
                    PlayMedia(BuildMedia(_listenAudioUrl!, null));
                else
                    PlayMedia(BuildMedia(url, _lastAudioUrl));
            }

            // ★★ 2026-10-17 删掉这里的 `MarkSeekIssued(0)`(重播曾报"无限缓冲 + 音频重复")。
            //   它是个**假跳转**: 重播并不需要 seek(新 Media 本来就从 0 开始), 却让看门狗
            //   以为"有一次跳到 0 的 seek 还没确认", 于是:
            //     ① 2.5s 内没到位就走重建分支 → RebuildMediaAndSeek(0) → **又建一次 Media**,
            //        第二次重新拉流 ⇒ 用户看到"进度条在跑、画面却一直缓冲"(无限缓冲);
            //     ② 两次 input 的音轨叠在一起 ⇒ "音频重复播放"。
            //   重播只需要把进度条/时间归零, 不需要任何 seek 机制。
            if (_progressTimer != null) _progressTimer.Interval = ProgressTickIdle;
            _pendingSeekMs = -1;
            _seekObservedMs = -1;
            _anchorMs = -1;
            _displayedMs = -1;
            UpdatePlayButton();
        }
        catch { /* 播放器可能已失效 */ }
    }

    /// <summary>
    /// 真正要起播一个新 input 了, 才把"已播完"这套状态收掉。
    ///
    /// ★★★ 2026-10-17 重播黑屏**真正的修法**在这里(前几次都修错了地方):
    ///   EOF 时 <see cref="OnEndReached"/> 把手势层压成不透明黑, 用来盖住已被拆掉的
    ///   vout HWND 露出的白底。**重播根本不需要那层黑** —— 新 input 的 vout 建好之前
    ///   只有几百毫秒, 而且那种情况下露出的是"背景白", 由 <see cref="LoadingOverlay"/>
    ///   (重播时已经显示"正在重新播放…")全程盖着, 手势层压根不必参与。
    ///   ⇒ 所以在**起播之前**就把手势层还原。原先指望 `Playing`/`Vout` 事后揭幕,
    ///   两者都不可靠: EOF 刻意不调 `_mp.Stop()`(见 OnEndReached), 那条 input 的 vout
    ///   可能并未被销毁, `Vout` 因而不发; 而 `Playing` 在 EOF→新 input 的状态切换里
    ///   也可能不再触发一次。结果黑层就永久留下了 —— 而它在 vout HWND **之上**,
    ///   于是"幕布后面视频正常播放"(用户原话)。
    ///   ★ 也解释了"双击全屏后恢复": 全屏必然重建 vout, 顺带把黑幕撤掉了。
    /// </summary>
    private void EnterReplayState()
    {
        _ended = false;
        HideEndPage();
        // 重播是同一片源的全新 input: 自救计数清零, 之后遇到提前 EOF 仍能续播
        _eofResumeCount = 0;
        _lastEofResumeMs = 0;
        _eofFallbackToStartTried = false;
        // 重播是新 input: ":start-time 没定位"的补救预算与"当前 input 是怎么造的"都作废
        _startTimeRebuildRetried = false;
        _rebuiltViaStartTime = false;
        // 重播本来就是从头播: 任何残留的"起播后恢复进度"都必须作废。
        _resumeAfterSwitchMs = 0;
        _resumeByStartTime = false;
        _resumeIsSeekTarget = false;
        // "播完后的跳转"那个闸一并清掉: 重播之后用户又能正常拖进度条了。
        // (不清的话, 上一次"播完后点进度条"留下的闸会挡住之后的正常跳转。)
        _seekAfterEndedGuard = false;
        // 揭掉 EOF 那层黑(见上面说明: 重播期间不需要它, 遮罩由 LoadingOverlay 负责)
        if (_eofBlackActive)
        {
            RestoreVideoAreaBackground();
            WriteLibVLCDebug("[Replay] 起播前揭掉 EOF 黑层\n");
        }
    }
    private void OnReplayClick(object sender, RoutedEventArgs e) => _ = RestartFromBeginningAsync();

    /// <summary>强制上报一次当前进度(暂停 / 关闭窗口 / seek 确认落地时用), 绕过节流间隔判断</summary>
    /// <param name="seekConfirmed">
    /// true = 调用方刚刚确认 seek **真的落地**了, 此刻 _mp.Time 是画面位置而不是受理回执,
    /// 因此可以无视"等待确认/宽限期"这两道闸。默认 false(暂停等常规路径)。
    /// </param>
    private void SyncProgressNow(bool seekConfirmed = false)
    {
        if (_closing || _mp == null) return;
        if (_aid <= 0 || _currentCid <= 0) return;
        // ★ 跳转还没确认时 _mp.Time 只是受理回执, 不是真实进度(见 MaybeSyncProgress)。
        if (!seekConfirmed &&
            (_pendingSeekMs >= 0 || Environment.TickCount64 < _seekGraceUntil)) return;
        var progressMs = _mp.Time;
        var progressSec = progressMs / 1000;
        // 暂停/拖动是"自然的段落结束", 本机记录也立即落盘。
        Svc.PlaybackProgress.SaveNow(_currentBvid, _currentCid, progressMs, _mp.Length,
            _isLive, _isLocalPlayback);
        _ = Svc.HistorySync.ReportNowAsync(_aid, _currentCid, progressSec);
    }

    private void UpdatePlayButton()
    {
        if (_closing || BtnPlay == null) return;
        // 标准语义: 正在播放时显示"暂停"图标(双竖条), 停止/暂停时显示"播放"图标(三角)
        // 用矢量 Path 而非字体图标, 彻底避免字体缺失时显示为方块的问题
        // ★ 2026-12-13: 填充色跟着 PlayerChrome 走(控制栏有深浅两套配色), 见 PlayerChromeBrush()。
        var iconBrush = PlayerChromeBrush("PlayerChromeTextPrimaryBrush", Brushes.White);
        BtnPlay.Content = _mp.IsPlaying ? CreatePauseIcon(iconBrush) : CreatePlayIcon(iconBrush);
        UpdateListenPlayButton();
        // 主窗口的「播放页」按钮靠这条通知切换声波律动(暂停时停在静态高度)。
        // 它只在值真的变了时才发事件, 所以放在这里不会跟着进度心跳反复触发。
        NotifyPlaybackStateChanged();
    }

    /// <summary>
    /// 播放/暂停图标。填充色由调用方给: 控制栏那颗跟 PlayerChrome 走,
    /// 「听视频」覆盖层里那颗永远是白(那块底恒为深色, 见 UpdateListenPlayButton)。
    /// </summary>
    private static System.Windows.Shapes.Path CreatePlayIcon(Brush fill)
    {
        var geo = System.Windows.Media.Geometry.Parse("M 7,4 L 18,11 L 7,18 Z");
        geo.Freeze();
        return new System.Windows.Shapes.Path
        {
            Data = geo,
            Fill = fill,
            Width = 15,
            Height = 15,
            Stretch = System.Windows.Media.Stretch.Uniform
        };
    }

    /// <inheritdoc cref="CreatePlayIcon"/>
    private static System.Windows.Shapes.Path CreatePauseIcon(Brush fill)
    {
        var geo = System.Windows.Media.Geometry.Parse("M 5,4 L 9,4 L 9,18 L 5,18 Z M 12,4 L 16,4 L 16,18 L 12,18 Z");
        geo.Freeze();
        return new System.Windows.Shapes.Path
        {
            Data = geo,
            Fill = fill,
            Width = 15,
            Height = 15,
            Stretch = System.Windows.Media.Stretch.Uniform
        };
    }

    /// <summary>
    /// 当前播放位置(毫秒): 字幕、章节等"跟随播放位置"的纯显示共用这一处。
    ///
    /// ★ 只认合法的正数(0 与 libvlc 过渡期报的溢出值都不采信): 0 既可能是"真的在片头",
    ///   也可能是换清晰度/重建那一瞬的过渡值, 直接采信会让字幕/章节回跳到开头。
    ///   读不到时退回 <see cref="_lastKnownMs"/> —— 它由 TimeChanged 维护(只收合法值),
    ///   EOF 之后 `_mp.Time` 归零时也靠它停在结尾(见该字段的说明)。
    /// ★ 原生读取可能刚好失效(重建/释放), 所有访问都包在 try 里。
    /// </summary>
    private long CurrentPlaybackMs()
    {
        try
        {
            if (_mp != null)
            {
                var t = _mp.Time;
                if (t > 0 && t < 24L * 3600 * 1000) return t;
            }
        }
        catch
        {
            // 播放器正在重建/释放: 退回最后一次已知位置
        }
        return _lastKnownMs > 0 ? _lastKnownMs : 0;
    }

    private void UpdateProgressUi()
    {
        if (_closing || _mp == null) return;

        // ★ 累计稳定播放时长(够久就允许撤销"强制软解", 见 NoteStablePlayback)。
        //   放在最前面: 它与看门狗/跳转无关, 每拍都要跑。
        NoteStablePlayback();

        // ★ 播放期内存回收(2026-12-05): 粗节拍, 每分钟最多检查一次。
        MaybeRequestPlaybackTrim();

        // ★★ 2026-12-15(issue #171 第 3 条): pending 期间被合并的连发目标, 在这里等静默期到点后
        //   一次性提交。必须放在看门狗之前: 提交之后这一拍要按新目标重新看门狗。
        if (_queuedSeekMs >= 0) FlushQueuedSeek();

        // ★ 直播弹幕时钟(2026-11-13, 2026-11-17 改为纯墙钟):
        //   直播的时间轴按块上报、带抖动、缓冲后会前跳, 每 500ms 拿它硬拽一次基准,
        //   表现就是弹幕"匀速走一小段再突然跳一截"(卡顿)。所以直播的标定路由
        //   CalibrateDanmakuClock 内的 `_dmClockLive` 直接短路 —— 不靠"DispatchDanmaku
        //   早退"来挡(2026-11-21 校准已从那里挪到 OnTimeChanged, 与弹幕开关无关)。
        //   直播弹幕是"到达即显示", 没有时间轴语义, 只要一个单调平滑的墙钟就够。
        //   ★ 这里只负责暂停/恢复的冻结(见 SetDanmakuClockRunning 的说明), 恢复后从冻结处续跑。
        if (_isLive)
        {
            try { SetDanmakuClockRunning(_mp.IsPlaying); }
            catch { /* 原生对象可能已失效 */ }
        }

        // 宽限期(SeekGraceMs): 这段时间内不回写进度条。等待期已由下面的看门狗分支挡住,
        // 这里只作为"看门狗提前放行"时的兜底 —— 见 SeekGraceMs 的说明。
        var inSeekGrace = Environment.TickCount64 < _seekGraceUntil;

        // ---- 画面输出冻结检测(2026-11-22, issue #119): 音频在走、vout 不出帧 ----
        // ★ 必须放在跳转看门狗的 `return` 之前: 暂停/拖动/等待 seek 的拍子也要喂给
        //   policy(它会走“不合格 → 清冻结窗口”的分支), 否则暂停时间会被算进 4 秒冻结。
        UpdateVoutFreezeDetector(inSeekGrace);

        // ---- 音频卡顿 / 掉线检测(2026-11-29): 视频在走、音频却卡/没了 ----
        // 同样必须在跳转看门狗的 `return` 之前: 拖动的拍子要喂给 policy 清窗口。
        UpdateAudioHealthDetector(inSeekGrace);

        // ★ 2026-12-16: 这两个"每次心跳都要跑"的恢复必须放在下面跳转看门狗的 return 之前,
        //   否则一旦进入 pending 等待分支就整段被跳过。配合"Length<=0 时看门狗不能静默停摆"
        //   (见下一个 if), 保证 MuteForSeek 打的 seek 静音不会因为 pending 永不清而永久无声。
        // ★ seek 后音量写回被 aout 就绪窗口吞掉的延迟补写(没排队时零开销)
        RestoreVolumeWhenReady();
        // ★ seek 静音"该恢复却没恢复"的兜底(2026-12-05, issue #150): 防音量被永久钉在 0。
        EnforceSeekMuteRecovery();

        // ★★ 2026-12-16: LibVLC 的 Length 在聆听态音轨单流 / 起播过渡期会读回 0, 原来看门狗
        //   条件含 `_mp.Length > 0`, 于是整段看门狗被静默跳过 —— `_pendingSeekMs` 永远不会被清,
        //   `_seekMuteSavedVolume` 也就永远等不到 ClearSeekWatchdog → RestoreVolumeAfterSeek,
        //   表现正是"声音突然没了(音量钉在 0), 拖一下进度条/重建 input 才回来"。
        //   时长读不回时无法判定落点, 但超过确认上限必须放弃 pending 并恢复音量。
        if (_pendingSeekMs >= 0 && !_isSeeking && !_ended && _mp.Length <= 0)
        {
            var nowNoLength = Environment.TickCount64;
            if (nowNoLength - _seekIssuedAt >= SeekConfirmTimeoutMs)
            {
                WriteLibVLCDebug(
                    $"[Seek] 时长未知(Length<=0)导致看门狗无法确认落地, " +
                    $"超时({SeekConfirmTimeoutMs}ms) → 清理 pending 并恢复音量\n");
                ClearSeekWatchdog();
            }
        }

        // ---- 跳转看门狗: 目标迟迟没到位就重发 seek, 等待久了给缓冲提示 ----
        if (_pendingSeekMs >= 0 && !_isSeeking && !_ended && _mp.Length > 0)
        {
            var now = Environment.TickCount64;

            // ⚠ 这里踩过一个很隐蔽的坑(2026-09-25 实测):
            // LibVLC 的 Time **在 seek 指令发出的那一刻就跳成目标值**(实测 100ms 内),
            // 而此时的画面还冻在旧位置 —— 真正恢复画面要 0.4s(单文件)到 1.4s(DASH 双流)。
            // 所以"Time 接近目标"根本不能单独作为到位依据: 看门狗会在第一个心跳就判成功,
            // 后果有两个 ——
            //   1. 重发 seek 的分支永远不会执行(丢掉的 seek 没人救);
            //   2. "正在缓冲"提示永远不会弹(因为立刻就 return 了), 用户只能对着冻住的画面干等。
            // 正确的判据是"位置落在目标附近 **并且相对上一次观察真的动过**", 那才代表画面回来了。
            var time = _mp.Time;
            var settled = IsSeekSettled(time, _pendingSeekMs, _seekObservedMs, !_mp.IsPlaying);

            // ★★ 2026-10-17 大修: 原来的判据只要求"远离起点 + 远离目标", 没有**上界**,
            //   结果把"seek 彻底失效、位置回到片子开头"误判成"落地但偏早", 于是收手不重试 ——
            //   这正是用户报的"拉过去又跳回去、画面卡住"(探针 bd-probe-seekstick 实测):
            //     拖到 329s → 落在 5.1s, 拖到 724s → 落在 11.1s, 拖到 988s → 落在 200s。
            //   而 `_seekFromMs` 当时是 3.4s / 8.9s / 198s, 用 `> 1500ms` 判"远离起点"轻而易举
            //   就成立 ⇒ 立刻被当成"落地偏早"认账。**判据缺的是"离目标不能太远"这个上界。**
            //
            //   真实"落地偏早"(DASH 分片边界)的偏差是**秒级**: 实测 60s→55.2s(4.8s)、
            //   150s→145.7s(4.3s); 而这次失效的偏差是 324s / 713s / 788s —— 差两个数量级。
            //   所以判据取"偏早不超过目标的 1/8 且不超过 30s": 正常偏早(几秒)仍被认账,
            //   跳到开头/跳到很远的地方则一律判为"没落地", 交给看门狗重发。
            //
            // ★ 为什么上界要用**相对目标的比例**而不是固定值: 目标可能在 5 分钟处也可能在
            //   20 分钟处, 固定 30s 对短跳转太松(5s 目标偏 25s = 完全跑偏却仍认账)。
            var earlyBy = _pendingSeekMs - time;                 // >0 表示落在目标之前
            var earlyUpper = Math.Min(SeekLandingMaxEarlyMs,
                                      Math.Max(SeekLandingMinEarlyMs, _pendingSeekMs / 8));
            var farFromBoth = _seekFromMs >= 0 &&
                              Math.Abs(time - _seekFromMs) > SeekLandingToleranceMs &&
                              Math.Abs(time - _pendingSeekMs) > SeekConfirmWindowMs;
            // ★ 只接受"落在目标之前、且偏早幅度在合理范围内"; 落在目标**之后**超窗也不算
            //   (那同样是跑偏, 该重试)
            var withinEarlyBand = earlyBy > SeekConfirmWindowMs && earlyBy <= earlyUpper;
            var landedElsewhere = farFromBoth && withinEarlyBand &&
                                  _seekElsewhereSeenMs >= 0 && time != _seekElsewhereSeenMs;
            _seekElsewhereSeenMs = farFromBoth ? time : -1;

            // ★★★ "落点弹回起点"的提前重建(2026-10-31 引入, 2026-11-05 修误判):
            //   DASH 双流上远跳偶尔整体失效, 落点直接弹回片子开头(或某个离目标极远的分片)。
            //   这种落点距目标分钟级, settled/landedElsewhere 都判不上, 只能干等
            //   3.5s×3 轮重发 + 一次重建 —— 期间进度条钉在目标、画面停在开头。
            //   ⇒ 判定"弹到天边去了"后直接重建, 不再走无意义的重发。
            //
            //   ★★ 但"弹回"必须**持续** <see cref="SeekBounceConfirmMs"/> 才作数:
            //   原来用"连续两次心跳(≈200ms)采样值不同"当判据, 会把 libvlc 受理 seek 后
            //   "先冲过目标、再回退 1.5s 慢慢爬回"的正常过渡误判成弹回 —— 重建 Media 又打断
            //   正在恢复的 input, 表现为用户报的"一直闪正在缓冲, 最后回到开头"。
            if (!settled && !landedElsewhere && farFromBoth && !_seekRebuildTried)
            {
                if (_seekBounceSeenMs < 0)
                {
                    _seekBounceSeenMs = time;
                    _seekBounceAt = now;
                }
                else if (now - _seekBounceAt >= SeekBounceConfirmMs)
                {
                    _seekRebuildTried = true;
                    var bounceTarget = _pendingSeekMs;
                    var bounceFrom = _seekFromMs;
                    // ★ 先换文案再清看门狗: ClearSeekWatchdog 默认会淡出遮罩, 紧跟着
                    //   RebuildMediaAndSeek 又淡入 —— 中间那 170ms 就是用户看到的"闪屏"。
                    //   保持遮罩可见、只换文案, 整个重建过程一张遮罩盖到底。
                    ShowLoading("正在跳转…");
                    ClearSeekWatchdog(hideBuffering: false);
                    WriteLibVLCDebug(
                        $"[Seek] 落点弹回别处(time={time}ms target={bounceTarget}ms from={bounceFrom}ms) → 重建 Media\n");
                    _ = RebuildMediaAndSeek(bounceTarget);
                    return;
                }
            }
            else
            {
                _seekBounceSeenMs = -1;
                _seekBounceAt = -1;
            }

            var prevObserved = _seekObservedMs;
            _seekObservedMs = time;

            // ★★★ 2026-11-29 (一): :start-time 重建"起播后位置一直停在片头"的就地纠正。
            //   真实片源实测(BV1pB15zkET9, LibVLC 3.0.24): 带 input-slave 音轨的远端 fMP4 上,
            //   :start-time 起播后位置仍停在 0、要 ~10.5s 才真正跳到目标; 而**在同一个 input 上
            //   补一次 Time=目标**, 位置会立刻 ACK 到目标, 画面恢复也提前到 ~2~7s。
            //   与其干等到超时再整条重建(还可能先被判"没落地"而反复重建), 不如在这里直接补一次。
            //   预算一次(复用 _startTimeRebuildRetried), 防"补了还不动"时每个心跳都补。
            if (!settled && !landedElsewhere &&
                StartTimeLocatePolicy.ShouldApplyFallbackWhileSeeking(
                    rebuiltViaStartTime: _rebuiltViaStartTime,
                    alreadyRetried: _startTimeRebuildRetried,
                    seekTargetMs: _pendingSeekMs,
                    positionMs: time,
                    seekAgeMs: now - _seekIssuedAt,
                    isLive: _isLive,
                    isLocal: _isLocalPlayback,
                    hasSource: !string.IsNullOrEmpty(_lastPlayUrl)))
            {
                _startTimeRebuildRetried = true;
                WriteLibVLCDebug(
                    $"[Seek] :start-time 定位未生效(位置停在 {time}ms, 目标 {_pendingSeekMs}ms) → 就地补发 Time=目标\n");
                try { _mp.Time = _pendingSeekMs; } catch { }
                MarkSeekIssued(_pendingSeekMs);
                return;
            }

            // ★★★ 2026-11-29 (二): "seek 已受理、位置已 ACK 到目标, 只是画面还没恢复"要耐心等。
            //   ★ 这条必须放在重发/重建分支之前: 位置钉在目标附近时 farFromBoth 恒为 false,
            //     旧代码会一路落到"超时 → 重发 → 重建", 而重建把位置打回 0 —— 正是用户报的
            //     "长视频拖进度条回到初始位置"。实测远端 fMP4 一次深跳要 6~10s 甚至更久才出帧,
            //     期间 Time 会原地不动; 只要它没离开目标附近, 就只亮"正在缓冲"、绝不动 input。
            var pinnedNearTarget = Math.Abs(time - _pendingSeekMs) <= SeekSettledToleranceMs;
            // "没有真正前进": 只看几十毫秒内的原生读数抖动。★ 不能放宽到 100ms —— 等待期心跳是
            // 100ms 一跳, 正常 1x 播放恰好每拍前进 ~100ms, 放宽会把"已经在正常播放"误判成冻结。
            var frozenSinceLastBeat = prevObserved >= 0 && Math.Abs(time - prevObserved) <= 15;
            if (!settled && !landedElsewhere && pinnedNearTarget && frozenSinceLastBeat)
            {
                var landingWait = now - _seekIssuedAt;
                if (landingWait <= SeekLandingPatienceMs)
                {
                    // 超过 900ms 还没恢复才亮缓冲提示; 等待期间不重发 seek、不重建 Media ——
                    // 重发会把已经开始的 Range 抓取打回, 重建会让整条 input 从 0 重来。
                    if (landingWait > SeekBufferingDelayMs &&
                        LoadingOverlay != null && LoadingText != null &&
                        LoadingOverlay.Visibility == Visibility.Collapsed &&
                        !_isLive && !_isLocalPlayback)
                    {
                        ShowLoading(BufferingText);
                    }
                    return;
                }

                // 耐心耗尽仍无画面: 只允许"正常起播 + 设 Time"重建一次(不再用 :start-time),
                // 仍不行就如实放弃(停在目标刻度), 绝不把用户送回片头。
                var patienceTarget = _pendingSeekMs;
                if (!_seekRebuildTried && !_isReliableSeekSource && !string.IsNullOrEmpty(_lastPlayUrl))
                {
                    _seekRebuildTried = true;
                    WriteLibVLCDebug(
                        $"[Seek] 目标处等待 {landingWait}ms 仍无画面(time={time}ms target={patienceTarget}ms) → 正常起播重建\n");
                    ShowLoading("正在跳转…");
                    ClearSeekWatchdog(hideBuffering: false);
                    _ = RebuildMediaAndSeek(patienceTarget, startTimeLocate: false);
                }
                else
                {
                    ClearSeekWatchdog();
                }
                return;
            }

            if (settled || landedElsewhere)
            {
                ClearSeekWatchdog();
                // 跳转**确认落地**后补报一次: 位置是真的, 可以立刻写本机/云端
                // (以前是在松手那一刻用受理回执报, 会写出一条从没播放过的进度)。
                SyncProgressNow(seekConfirmed: true);
            }
            else if (now >= _seekDeadline)
            {
                if (_seekRetries < SeekRetryMax)
                {
                    // seek 指令被 LibVLC 丢了: 重发一次(重发后位置会被重新 ack, 观察值也要清)
                    _seekRetries++;
                    _seekDeadline = now + SeekConfirmTimeoutMs;
                    _seekIssuedAt = now;
                    _seekObservedMs = -1;
                    _seekBounceSeenMs = -1;
                    _seekBounceAt = -1;
                    try { _mp.Time = _pendingSeekMs; } catch { }
                }
                else if (!_seekRebuildTried && !_isReliableSeekSource &&
                         !string.IsNullOrEmpty(_lastPlayUrl))
                {
                    // ★★★ 2026-10-17 手术: 重发也救不回来时**重建一次**, 而不是收手。
                    //
                    //   实测(探针 bd-probe-muxed5, DASH+slave): 同一路连跳 90%/55%/80%
                    //   全部被 libvlc 丢掉(偏差 -1180s/-590s/-910s), 而"重发"实测同样无效
                    //   —— 那条 input 的解复用器已经认死了, 再发几次 Time 都一样。
                    //   重建 = 起一条全新 input, 这正是"换片/切清晰度"那条一直好用的路。
                    //
                    //   只对**不可靠源**做: 可靠源(合流单流)本就一发到位, 真走到这里
                    //   说明是网络卡顿, 重建只会白白打断播放。
                    _seekRebuildTried = true;
                    var target = _pendingSeekMs;
                    ShowLoading("正在跳转…");
                    ClearSeekWatchdog(hideBuffering: false);
                    _ = RebuildMediaAndSeek(target);
                }
                else
                {
                    ClearSeekWatchdog();
                }
            }
            else if (now - _seekIssuedAt > SeekBufferingDelayMs &&
                     LoadingOverlay != null && LoadingText != null &&
                     LoadingOverlay.Visibility == Visibility.Collapsed &&
                     !_isLive && !_isLocalPlayback)
            {
                // 跳转后迟迟不到位: 与其让用户对着冻住的老画面干等, 不如把"视频开头那套"
                // 加载动画(转圈 + 颜文字)搬出来说清楚"在缓冲"。
                ShowLoading(BufferingText);
            }

            // 等待期间不回写进度条(目标位置已由 MarkSeekIssued 钉住), 时间文字同理
            return;
        }

        // ---- 播放中途卡顿(网络缓冲)检测: 与"跳转"无关, 纯播放中卡住 ----
        UpdateStallDetector(inSeekGrace);

        if (_mp.Length > 0 && !inSeekGrace)
        {
            // ★ 进度条与时间文字必须同源(2026-10-01, 用户截图 24:43/24:49 实锤"进度条卡在
            //   最右端但时间还剩 6 秒"): 以前进度条用 `_mp.Position`, 时间文字用 `_mp.Time`。
            //   尾部解复用把较短的那路流(DASH 的音轨)读完时, Position 会先飘到 ~1.0 而
            //   Time 还在走 —— 两源一错位, 进度条就"提前满格卡住"。统一从 Time 派生后
            //   两者的行为永远一致(播完钉满格的规则不变)。
            // Slider 0-1000, 按比例(_updatingSlider 防止回写触发 ValueChanged 造成 seek 循环)
            var ms = _ended ? _mp.Length : GetDisplayedTimeMs(_mp.Length);
            var pos = ms / (double)_mp.Length; // 0.0~1.0
            if (_ended) pos = 1;
            if (!_isSeeking)
            {
                _updatingSlider = true;
                ProgressSlider.Value = pos * 1000;
                _updatingSlider = false;
            }
            TimeText.Text = $"{FormatClock(TimeSpan.FromMilliseconds(ms))} / " +
                            $"{FormatClock(TimeSpan.FromMilliseconds(_mp.Length))}";
        }
    }

    // --- 尾部进度外推(输入停滞、解码缓冲还在播的那几秒) ---
    // DASH 双流在结尾会出现"Time 停滞几秒"的窗口: 输入线程在等另一路流/最后分片,
    // 而解码缓冲里的内容还在正常播。此时若如实显示, 进度条和时间会冻在最后 5~6 秒
    // (用户报的"进度条最后五秒卡住不动")。尾部(剩余 < TailQuietZoneMs)改用
    // "锚点 + 墙钟 × 倍速"外推显示; 走出尾部或 EOF(钉满格)时自动归位。
    // 中间卡住仍如实显示, 那是真缓冲, 骗用户没有意义。
    //
    // ★★ 外推的触发判据是"真实读数没追上显示值", **不是**"Time 一格不动"(2026-10-01
    //   第二次返工的教训): 第一版只认 Time 完全冻结, 但实测尾部停滞时时钟常常**每跳
    //   挪几十毫秒**—— 每次都算"在走", 外推永远不启动, 进度条就以 ~6% 的速度龟速爬,
    //   看起来照样是卡死。锚点方案对"完全冻结"和"龟速蠕动"一视同仁。
    /// <summary>外推锚点: 最后一次确认"真实读数追上显示"的位置(-1 = 尚未建立)。</summary>
    private long _anchorMs = -1;
    /// <summary>锚点对应的墙钟(毫秒, Environment.TickCount64)。</summary>
    private long _anchorWall;
    /// <summary>
    /// 上一次**显示**的进度。尾部只进不退的钳制基准(见 GetDisplayedTimeMs);
    /// seek / 换片时归零, 否则"从结尾往回跳转"会被钳在旧位置上。
    /// </summary>
    private long _displayedMs = -1;

    /// <summary>取"应该显示的播放位置": 正常时就是 _mp.Time; 尾部按"锚点 + 墙钟×倍速"外推。</summary>
    private long GetDisplayedTimeMs(long lengthMs)
    {
        var t = _mp.Time;
        var wall = Environment.TickCount64;

        // 非尾部 / 暂停: 如实显示, 锚点对齐当下(暂停时不积累外推量, 恢复后从暂停点继续)
        if (!_mp.IsPlaying || lengthMs - t >= TailQuietZoneMs)
        {
            _anchorMs = t;
            _anchorWall = wall;
            _displayedMs = t;
            return t;
        }

        long shown;
        if (t > _displayedMs)
        {
            // 真实读数追上/超过显示值: 以真实为准, 抬锚
            _anchorMs = t;
            _anchorWall = wall;
            shown = t;
        }
        else
        {
            // 真实读数落后(停滞/龟速/时钟回跳): 从锚点按墙钟外推, 封顶在片尾
            if (_anchorMs < 0) { _anchorMs = t; _anchorWall = wall; }
            var rate = _mp.Rate;
            if (rate <= 0) rate = 1.0f;
            shown = Math.Min(_anchorMs + (long)((wall - _anchorWall) * rate), lengthMs);
        }

        // ★ 只进不退: 时钟重锚/回跳不让显示跟着倒。真正允许倒退的路径
        //   (用户拖进度条、点重播、换片)都会先归零 _displayedMs / _anchorMs。
        if (_displayedMs >= 0 && shown < _displayedMs)
            shown = _displayedMs;
        _displayedMs = shown;
        return shown;
    }

    /// <summary>
    /// 播放器时间标签的时钟格式: 不足一小时用 mm:ss, **满一小时用 h:mm:ss**。
    /// ★ 之前恒用 mm:ss, 一个多小时的视频总时长"1:13:25"会被截成"01:13"(用户截图实锤:
    ///   播到 46:52 时右侧显示 01:13) —— TimeSpan 的 "mm" 格式符**不会进位到小时**,
    ///   它只是"分钟位的两位数字"。小时位要显式给, B 站的样式是"1:13:25"(小时不补零)。
    /// </summary>
    private static string FormatClock(TimeSpan t)
        => t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes:D2}:{t.Seconds:D2}";

    /// <summary>
    /// 判断一次跳转是不是**真的**到位了(画面回来了), 而不是只收到了 LibVLC 的"已受理"回执。
    ///
    /// 为什么需要这么拧巴的判据(2026-09-25 真机实测得出来):
    ///   LibVLC 的 Time 在 seek 指令发出的那一刻就跳成目标值 —— 实测发出后 100ms 内返回
    ///   60000ms(正好等于目标), 而画面要到 380ms(单文件源)~1410ms(DASH 双流)后才动。
    ///   换句话说"Time 接近目标"只是一张回执, 完全没有画面信息。
    ///   老代码只看这个, 于是看门狗每个跳转都在第一跳就判成功, 连带两个后果:
    ///     ① 重发 seek 的分支永远走不到 —— 被丢掉的 seek 没人救;
    ///     ② "正在缓冲"提示永远弹不出来 —— 用户只能对着冻住的画面干等(这正是"拖进度条卡"
    ///        最难受的那部分: 不是慢, 是没有任何反馈)。
    ///
    /// 所以判据改成"接近目标 **并且** 相对上一次观察真的动过"。
    /// 唯一的例外是暂停态: 暂停时位置本来就不前进, 而 VLC 已经按目标解出了那一帧,
    /// 这时"接近目标"就是完整的到位信号(不加这条, 暂停中拖进度条会白弹一个缓冲提示)。
    /// </summary>
    /// <param name="timeMs">本次观察到的播放位置(毫秒)</param>
    /// <param name="targetMs">跳转目标(毫秒)</param>
    /// <param name="observedMs">上一次观察到的位置, -1 = 还没观察过</param>
    /// <param name="paused">播放器当前是否处于暂停/停止态</param>
    private static bool IsSeekSettled(long timeMs, long targetMs, long observedMs, bool paused)
    {
        // ★ 2026-11-05: 容差从 900ms 放宽到 3s。libvlc 受理 seek 后 Time 会先冲过目标、
        //   再回退 ~1.5s 逐步爬回; 900ms 会把这个正常过渡误判成"没到位", 进而触发弹回重建。
        if (Math.Abs(timeMs - targetMs) > SeekSettledToleranceMs) return false;
        if (paused) return true;
        return observedMs >= 0 && timeMs != observedMs;
    }

    /// <summary>跳转确认到位(或放弃重试)后收尾: 关掉"正在缓冲"提示, 清掉待确认目标</summary>
    /// <param name="hideBuffering">
    /// 是否顺手收起"正在缓冲…"遮罩。重建 Media 前要传 false —— 由调用方先换成
    /// "正在跳转…"并让同一张遮罩盖到新 input 起播, 避免淡出/淡入造成的闪屏。
    /// </param>
    private void ClearSeekWatchdog(bool hideBuffering = true)
    {
        _pendingSeekMs = -1;
        _seekObservedMs = -1;
        _seekFromMs = -1;
        _seekElsewhereSeenMs = -1;
        _seekBounceSeenMs = -1;
        _seekBounceAt = -1;
        // 还有合并后的目标在排队时不能把心跳放慢, 否则它要等 500ms 才提交(静默期是 200ms)。
        if (_progressTimer != null)
            _progressTimer.Interval = _queuedSeekMs >= 0 ? ProgressTickSeeking : ProgressTickIdle;
        // 卡顿检测的基线也归零: 上一个心跳的参照是"seek 之前的位置", 留着会让落地后的
        // 第一跳被误算成"推进了一大步"(或反过来), 与随后的 2s 冷却一起避免提示闪跳。
        _stallLastMs = -1;
        _stallTicks = 0;
        RestoreVolumeAfterSeek();
        if (hideBuffering) HideBufferingIfShown();
        // ★ 2026-10-31: 到位这一刻正是"音轨偶发没跟上"的暴露点, 顺手做一次自愈检查
        //   (见 HealAudioIfDead —— 命中才动作, 不命中零开销)。
        HealAudioIfDead("seek-settled");
    }

    // ------------------------------------------------------------ seek 后音频自愈

    /// <summary>音频自愈检查的宽限期(毫秒): 重建 Media / 长按快进恢复 1x 之后,
    /// aout 重建与音轨枚举都需要一点时间, 立刻检查必然误报。</summary>
    private const int AudioHealGraceMs = 1500;

    /// <summary>上次音频自愈检查的时刻(TickCount64), 用于实现"每个检查点只查一次"。</summary>
    private long _audioHealCheckAt = -1;

    /// <summary>
    /// seek / 长按快进之后音轨偶发静默的兜底自愈。
    ///
    /// ★★★ 症状(2026-10-31 用户报"长视频快进后有时没声音"): 画面正常、时间在走,
    ///   但就是没声。实测机理是 libvlc 在 seek/变速时重建音频输出, 偶发地**把选中的
    ///   音轨丢回"无轨道"**(AudioTrack 变 -1, 音轨数明明 >0) —— 这是库的内部竞态,
    ///   离线无法稳定复现, 但恢复动作本身是幂等且无害的。
    ///
    /// 检查判据(三个条件同时成立才动手, 宁可漏报不可误伤):
    ///   ① 在播放且不在拖动/等待 seek —— 排除过渡期;
    ///   ② 距上次检查超过宽限期 —— 避免对同一次过渡反复操作;
    ///   ③ 音轨数 >0 而 AudioTrack == -1 —— "有轨道却没选"就是那个竞态的指纹。
    /// 修复动作 = 从 AudioTrackDescription 里挑一条**真实的音轨 ID** 选回来(跳过 -1 Disable;
    /// 之前正在播的优先)。★ 不能写死 0(2026-12-16 实测): libvlc_audio_set_track 的参数是
    /// track ID 不是下标; 视频+音频输入里视频 ES 占 0、音频 ES 是 **1**, SetAudioTrack(0)
    /// 恒返回 false, 等于"自愈"一次都没成功过。只打一次日志, 避免刷爆 vlc-debug.txt。
    /// </summary>
    /// <param name="why">调用点标签, 进诊断日志</param>
    private void HealAudioIfDead(string why)
    {
        if (_closing || _mp == null) return;
        var now = Environment.TickCount64;
        if (_audioHealCheckAt >= 0 && now - _audioHealCheckAt < AudioHealGraceMs) return;
        _audioHealCheckAt = now;
        try
        {
            // 拖动中/等待 seek 确认期间音轨本来就处于切换途中, 不检查
            if (!_mp.IsPlaying || _isSeeking || _pendingSeekMs >= 0) return;
            if (_mp.AudioTrackCount <= 0) return;          // 本来就没有音轨(纯视频/直播占位), 无事可做
            if (_mp.AudioTrack != -1) return;              // 音轨选着呢, 一切正常
            var targetId = ResolveRecoverableAudioTrackId();
            if (targetId < 0) return;                      // 描述里没有任何真实音轨可选
            var ok = _mp.SetAudioTrack(targetId);
            WriteLibVLCDebug(
                $"[Audio] 自愈: 检出音轨掉线({why}, tracks={_mp.AudioTrackCount}) → SetAudioTrack({targetId})={ok}\n");
        }
        catch { /* 播放器已失效就算了 */ }
    }

    /// <summary>
    /// 取当前媒体可用的真实音轨 ID(优先 <paramref name="preferredId"/>, 否则描述里第一条 &gt;=0 的)。
    /// 读不到返回 -1。★ 这就是 2026-12-16 修掉「SetAudioTrack(0) 恒失败」的入口:
    /// AudioTrackDescription 实测为 <c>[-1:Disable, 1:Track 1]</c>, 真实音轨 ID 是 1。
    /// </summary>
    private int ResolveRecoverableAudioTrackId(int preferredId = AudioTrackSelection.DisableTrackId)
    {
        try
        {
            if (_mp == null) return AudioTrackSelection.DisableTrackId;
            var descriptions = _mp.AudioTrackDescription;
            if (descriptions == null || descriptions.Length == 0)
                return AudioTrackSelection.DisableTrackId;
            var ids = new List<int>(descriptions.Length);
            foreach (var d in descriptions) ids.Add(d.Id);
            return AudioTrackSelection.Pick(ids, preferredId);
        }
        catch
        {
            return AudioTrackSelection.DisableTrackId;
        }
    }

    // ------------------------------------------------------------ seek 静音

    /// <summary>跳转发出: 静音(记住原音量)。连续拖动时已静音则只更新心跳, 不覆盖原值。</summary>
    private void MuteForSeek()
    {
        if (_closing || _mp == null || _seekMuteSavedVolume >= 0) return;
        try
        {
            // 读权威值而不是原生 _mp.Volume: aout 未就绪时原生读回 -1, 会被 "v<=0" 误判成
            // "本来就静音" 而跳过, 恢复点也就不会把音量补写回 aout(见 _volumeCache 的说明)
            var v = _volumeCache;
            if (v <= 0) return;   // 本来就静音, 无事可做
            _seekMuteSavedVolume = v;
            _mp.Volume = 0;
        }
        catch { /* 播放器已失效就算了 */ }
    }

    /// <summary>画面确认到位(或放弃/换片/播完): 恢复跳转前的音量。
    ///
    /// ★★ 2026-10-31 补"写回被吞"的兜底: aout 未就绪时 libvlc_audio_set_volume 是
    ///   **静默丢弃**的(反编译 3.8.0 确认 setter 不看返回值), 而 seek 到位的那一刻
    ///   新 input 的 aout 可能刚好还没建好 —— 写回丢了, aout 就绪后音量停在 0,
    ///   表现就是"快进过去画面正常但一直没声"。所以写回后要读一次原生值核对,
    ///   读不回(-1)或没写上(≠v)就交给 <see cref="RestoreVolumeWhenReady"/> 延迟补写。</summary>
    private void RestoreVolumeAfterSeek()
    {
        if (_seekMuteSavedVolume < 0) return;
        var v = _seekMuteSavedVolume;
        _seekMuteSavedVolume = -1;
        _volumeCache = v;   // 静音期间滚轮/滑块一直在改权威值, 恢复时对齐一次, 防止两条账本漂移
        try
        {
            if (_mp == null) return;
            _mp.Volume = v;
            var applied = _mp.Volume;   // aout 未就绪时读回 -1
            if (applied != v)
            {
                _volumeRestoreDeadline = Environment.TickCount64 + VolumeRestoreTimeoutMs;
                WriteLibVLCDebug($"[Audio] 音量写回未生效(applied={applied}, want={v}) → 稍后补写\n");
            }
        }
        catch { }
    }

    /// <summary>音量补写的最长等待(毫秒): 超过就放弃(避免无限期挂着)。</summary>
    private const int VolumeRestoreTimeoutMs = 8000;

    /// <summary>音量补写的截止时刻(>0 表示有补写在排队, 见 RestoreVolumeWhenReady)。</summary>
    private long _volumeRestoreDeadline;

    /// <summary>补写已重试的次数(每次心跳 +1, 夹在超时内; 日志防刷)。</summary>
    private int _volumeRestoreTries;

    /// <summary>
    /// 心跳里调: seek 后音量写回被 aout 就绪窗口"吞掉"时的延迟补写。
    /// 只在 <see cref="_volumeRestoreDeadline"/> 排了队时才干活, 平时零开销。
    /// 超时放弃时按权威值再硬写一次 —— 哪怕这次仍被丢弃, 下一次 Playing/调音量也会对齐。
    /// </summary>
    private void RestoreVolumeWhenReady()
    {
        if (_volumeRestoreDeadline <= 0 || _closing || _mp == null) return;
        var now = Environment.TickCount64;
        try
        {
            var v = _volumeCache;
            if (v <= 0) { _volumeRestoreDeadline = 0; return; }   // 用户自己静音了, 收队
            if (_seekMuteSavedVolume >= 0) return;                // 新一轮 seek 静音接管了, 让位
            _mp.Volume = v;
            var applied = _mp.Volume;
            if (applied == v)
            {
                WriteLibVLCDebug($"[Audio] 音量补写成功(第{_volumeRestoreTries + 1}次尝试, v={v})\n");
                _volumeRestoreDeadline = 0;
                _volumeRestoreTries = 0;
                return;
            }
        }
        catch { _volumeRestoreDeadline = 0; _volumeRestoreTries = 0; return; }

        if (now >= _volumeRestoreDeadline)
        {
            // 超时: 别再耗着, 直接按权威值硬写一次然后收队(playing 事件还会再补一轮)
            try { _mp.Volume = _volumeCache; } catch { }
            WriteLibVLCDebug($"[Audio] 音量补写超时放弃(tried={_volumeRestoreTries + 1})\n");
            _volumeRestoreDeadline = 0;
            _volumeRestoreTries = 0;
            return;
        }
        _volumeRestoreTries++;
    }

    /// <summary>
    /// seek 静音"该恢复却没恢复"的心跳兜底(2026-12-05, issue #150)。
    ///
    /// ★ 正常路径由 <see cref="ClearSeekWatchdog"/> → <see cref="RestoreVolumeAfterSeek"/> 成对恢复;
    ///   但只要有一条路径把 <c>_seekMuteSavedVolume</c> 设上却没走到 ClearSeekWatchdog
    ///   (例如某次重建的 Playing 没来 / seek 看门狗因 <c>_mp.Length</c> 暂时为 0 而停摆),
    ///   音量就会**永久钉在 0**: 画面正常、听不到声, 而且用户拖音量条也会被
    ///   <c>OnVolumeChanged</c>/<c>SetVolume</c> 里"seek 静音期间不许出声"的分支再写回 0 ——
    ///   正是用户报的"调音量无效"。这里给一个和看门狗无关的兜底: 只要已经**没有待确认的 seek**
    ///   (<c>_pendingSeekMs &lt; 0</c>)却仍处于静音态并持续一小会儿, 就强行恢复。
    ///
    /// ★★ 2026-12-16: 再补一条与 pending / <c>_isSeeking</c> 解耦的硬上限
    ///   <see cref="SeekMuteHardCapMs"/> —— 原先只认 `_pendingSeekMs &lt; 0`, 一旦 pending 卡住
    ///   (Length 读回 0 / 用户按住进度条未松手), 这条兜底自己也被堵死。超过硬上限后无论
    ///   pending 是否还在都恢复音量: 宁可声音先于画面, 也不能让用户一直对着无声画面。
    /// </summary>
    private const long SeekMuteHardCapMs = 10_000;

    private void EnforceSeekMuteRecovery()
    {
        if (_closing || _mp == null) return;
        var now = Environment.TickCount64;
        var hardCap = _seekMuteSavedVolume >= 0 && _seekIssuedAt >= 0
                      && now - _seekIssuedAt >= SeekMuteHardCapMs;
        var stuck = _seekMuteSavedVolume >= 0 && _pendingSeekMs < 0 && !_isSeeking && !_ended;
        if (!stuck && !hardCap)
        {
            _seekMuteStuckSince = -1;
            return;
        }
        if (!hardCap)
        {
            if (_seekMuteStuckSince < 0)
            {
                _seekMuteStuckSince = now;
                return;
            }
            if (now - _seekMuteStuckSince < 1_500) return;
        }
        WriteLibVLCDebug(
            $"[Audio] seek 静音超过上限仍未恢复(pending={_pendingSeekMs}, saved={_seekMuteSavedVolume}, " +
            $"hardCap={hardCap}) → 强制恢复音量\n");
        _seekMuteStuckSince = -1;
        RestoreVolumeAfterSeek();
    }

    // ------------------------------------------------------------ 倍速切换与"松手后静音"
    //
    // ★★★ 2026-10-16 定稿(实测见 .probes/bd-probe-rateguard2, 前面两次结论都有偏差, 以本条为准):
    //
    //  现象: 长按 2x 松手后, 会听到一小段"没有声音"。
    //
    //  根因: **libvlc 在 SetRate 生效时会丢弃整个音频输出缓冲**, 原生日志:
    //          playback way too late (~529-655ms): flushing buffers
    //        官方 flush 定义 = "discard all pending buffers and stop playback as soon as
    //        possible" ⇒ 待播音频被整体丢掉, 要重填才恢复出声。
    //        ★ 这是 **VLC 自身行为**, 不是本项目的代码 bug(探针裸调 libvlc 也复现)。
    //
    //  ★★ 但**这个代价比之前估计的小得多**: 真正的停顿只有 **0.25~0.5s**
    //     (base 变体两次实测: 停顿 0.25s / 0.50s, 松手后吞吐比 1.12 / 0.79)。
    //     曾经记成"约 2 秒"是**误读**: 松手瞬间 OS 缓冲里还排着已解码音频, 它仍以
    //     **2 倍速**播完(实测按住期间吞吐 = 正常 1x 的 3.4 倍)⇒ 听感像"还在快进",
    //     等它播空才轮到那一小段静音。**静音本身只有零点几秒。**
    //
    //  ★★★ 三个"缓解"手段全都**实测更糟**, 已被否掉(别再想):
    //    · 松手前先压音量再改 rate  → 停顿拉长到 2.25s, 吞吐比 0.01
    //    · 按住期间全程静音          → 停顿 2.00s, 吞吐比 0.27
    //    · 松手不改 rate 只补一次 seek → 停顿 1.50s
    //    ⇒ 什么都不做(base)就是最优。**不要去"治"那 0.3 秒。**
    //
    //  ★ 早期逐一实测过、确认**无效**的参数(别再重复): `--network-caching` 1000/3000/5000/6000、
    //    `--no-audio-time-stretch`(libvlc 级与 media 级; 该选项不生效, scaletempo 照旧加载)、
    //    `--aout=mmdevice / directsound / waveout / afile / amem`、`--clock-jitter=0`、
    //    `--clock-synchro=0`、Pause/Play 包住 SetRate、分两步换速率(flush 翻倍)、
    //    SetRate 后补 seek(flush 暴增)、Stop + 重建 Media(更差)、先压音量再 SetRate(同前)。
    //  ★ 也扫过 libvlccore/libvlc 的选项表: **没有**能调 aout 缓冲深度的开关
    //    (--audio-buffer / --aout-buffer / --mmdevice-buffer 等全部不存在)。
    //
    //  ⇒ 结论: 长按快进就用 SetRate。顺滑度是它天生就有的(与倍速按钮同款),
    //    代价只有松手后零点几秒静音 —— 换 seek 式反而会把顺滑度整个丢掉(实测用户反馈"画面和音频均卡顿")。
    //
    //  ★ 2026-12-15 (issue #171 复测): 用 WASAPI loopback 录"实际听到的输出", 裸 libvlc + mmdevice,
    //    1x→2x→1x: any 两次缺口 570/580ms, speex 560/590ms ⇒ 与重采样器无关, 换掉 speex 也治不了这 0.57s。
    //    所以本次只加了"倍速没变就别再调 SetRate"(ApplyPlaybackRate), 去掉重复点同档位的白丢缓冲;
    //    真正的变速仍保留 VLC 原生代价。


    /// <summary>当前遮罩是不是我们自己弹的"正在缓冲"/"正在重连"(据此判断能不能收掉)</summary>
    private bool IsShowingBuffering()
        => LoadingOverlay != null && LoadingText != null &&
           LoadingOverlay.Visibility == Visibility.Visible &&
           IsStallOverlayText(LoadingText.Text);

    /// <summary>
    /// 这两条文案都是"卡顿"这套机制自己弹的: 普通缓冲与"网络卡顿，正在重连…"。
    /// 收遮罩、遮罩安全网、文案升级都以它为准 —— 别去动"正在切换清晰度…"那些有自己生命周期的提示。
    /// </summary>
    private static bool IsStallOverlayText(string? text)
        => text == BufferingText || text == StallReconnectingText;

    /// <summary>
    /// 收起"正在缓冲"遮罩 —— **只收这一种**。
    /// 不能直接 HideLoading(): 此刻遮罩上可能写着"正在切换清晰度…""正在获取播放地址…",
    /// 那些有自己的生命周期, 被这里顺手收掉就会露出后面的黑屏。
    /// </summary>
    private void HideBufferingIfShown()
    {
        if (_closing) return;
        if (IsShowingBuffering()) HideLoading();
    }

    // --- 播放中途卡顿检测 ---
    // 在每 500ms 一次的进度刷新里比较 _mp.Time 有没有推进: 连续几个心跳原地不动就是卡住了。
    //
    // 为什么不用 LibVLC 的 Buffering 事件: 它在正常播放时也会频繁给到 100, 在部分片源上
    // 又长期给不满 100 —— 拿它当"该不该提示"的依据很容易把提示卡在屏上收不掉。
    // 用"播放位置有没有推进"这个客观事实判断: 最多漏报(极少数片源 Time 会假性前进),
    // 不会误报, 而且位置一动就自动恢复。
    //
    // 这个检测同时覆盖了"快进后卡住"和"看着看着网络卡住"两种情况 —— 用户感知都是同一件事。
    private long _stallLastMs = -1;
    private int _stallTicks;

    /// <summary>连续几次心跳没推进才算卡顿(2 * 500ms ≈ 1 秒, 正常的缓冲抖动不会被判成卡顿)</summary>
    private const int StallTicksToReport = 2;

    /// <summary>判定"没推进"的阈值(毫秒): 500ms 的心跳间隔下正常播放至少推进几百毫秒</summary>
    private const long StallIdleToleranceMs = 60;

    private void UpdateStallDetector(bool inSeekGrace)
    {
        if (_closing || _mp == null) return;

        // 直播/本地文件没有"缓冲卡顿"这回事; 播完了也不算
        if (_isLive || _isLocalPlayback || _ended)
        {
            EndStallWatch();
            return;
        }

        // 暂停/停止/出错: 位置本来就不动, 不是网络卡顿。
        // ★★ 2026-11-14(issue #81): 这里以前是 `!_mp.IsPlaying` 就直接 return(既不清计数
        //   也不收遮罩), 于是 LibVLC 一旦翻成 buffering/stopped, 那张"正在缓冲…"就永久挂在
        //   屏幕上 —— 用户看到的就是"卡在正在缓冲"。现在按**播放器状态**分流:
        //   暂停/停止是正常态, Playing/Buffering 才是可疑态(继续观察)。
        // ★★★ 这里**只能**清位置基线, 绝不能重置自愈预算: 自愈重建走的正是
        //   Stop() → Opening → Playing, 途中状态必然不是 Playing。把预算一起清了
        //   就会变成"重建 → 归零 → 再重建"的无限循环(与 _seekRebuildTried 同一个坑)。
        var state = SafePlayerState();
        if (state != VLCState.Playing && state != VLCState.Buffering)
        {
            ClearStallBaseline();
            // 遮罩只在"确定不会自己起来"的状态下收: 暂停/出错/已结束。
            // Stopped/Opening 是重建途中的过渡态, 遮罩必须继续盖着(否则用户看到的是一块黑屏)。
            if (state == VLCState.Paused || state == VLCState.Error || state == VLCState.Ended)
                HideBufferingIfShown();
            return;
        }

        // 起播/重建过渡期拿不到时长: 既判不了"剩余多少", 也判不了卡顿。
        // 同样只清基线(不清预算), 原因见上面那段。
        if (_mp.Length <= 0)
        {
            ClearStallBaseline();
            return;
        }

        // ★ 起播阶段(这条 input 还从来没产生过时间推进)不参与自愈:
        //   "打开视频一直转圈"属于加载链的问题(它有失败提示/重试), 而 10 秒以上的慢起播
        //   在弱网下是常态 —— 这时候重建 input 只会把正在灌的缓冲全部丢掉, 越救越慢。
        //   ★ 已经自愈重建过则例外: 否则重建后卡在 0 会永远等不到"放弃"那一步。
        if (_lastKnownMs <= 0 && _stallPolicy.Rebuilds == 0)
        {
            ClearStallBaseline();
            return;
        }

        // 拖动/跳转宽限期内同理 —— 都不算卡顿
        // ★ 2026-10-16: 这里**不再**豁免长按快进。那条豁免是 seek 式方案加的(那时我们自己
        //   每 400ms 发一次 seek, 位置会一阵阵停住)。改回 SetRate 后位置照常推进
        //   (只是快 2 倍)—— 与"倍速按钮 2x"完全同款, 那个从来没豁免过。
        //   留着反而会掩盖长按期间真实的卡顿。
        if (_isSeeking || inSeekGrace || _pendingSeekMs >= 0)
        {
            ClearStallBaseline();
            return;
        }

        // ★ 2026-11-05: 刚发过 seek 的 2 秒内不参与"中途卡顿"判定。
        //   seek 落地后解码器/音频输出都要重启, 这段短暂停顿属于"跳转尾巴";
        //   它已经由 seek 看门狗统一负责提示, 两套逻辑抢同一张遮罩就是用户看到的闪烁。
        //   ★ 只清位置基线、**不重置自愈预算**: 卡顿自愈的重建本身就会打 MarkSeekIssued,
        //     把预算一起清了就会"重建 → 归零 → 再重建"无限循环。
        if (_seekIssuedAt >= 0 &&
            Environment.TickCount64 - _seekIssuedAt < 2_000)
        {
            ClearStallBaseline();
            return;
        }

        // ★ 结尾豁免(2026-10-01, 用户实测"长视频最后五秒弹'正在缓冲'"): 剩余不足
        // TailQuietZoneMs 时不再报缓冲。DASH 音视频是两路独立流, 长度略有差异,
        // 短的那路数据先耗尽时 Time 会停几秒等另一路 —— 这是"快播完了"的正常形态,
        // 不是网络卡顿(三分钟以下的视频走本地合流单文件没有双流, 所以从来不出这个提示)。
        // 就算真是网络慢, 结尾几秒也没有"等它缓冲好"的价值, EndReached 马上会来收场。
        // ★ 2026-11-14: 尾部也不做自愈 —— 只有几秒了, 重建一次(必然黑屏缓冲一趟)比少几秒更糟。
        var now = _mp.Time;
        var remainingMs = _mp.Length - now;
        if (remainingMs < TailQuietZoneMs)
        {
            _stallTicks = 0;
            _stallLastMs = now;
            _stallPolicy.Reset();
            HideBufferingIfShown();
            return;
        }

        if (_stallLastMs >= 0 && Math.Abs(now - _stallLastMs) < StallIdleToleranceMs)
        {
            _stallTicks++;
            if (_stallTicks >= StallTicksToReport && LoadingOverlay != null &&
                LoadingOverlay.Visibility != Visibility.Visible &&
                // 失败遮罩(含"自动重连失败，请点重试")已经在屏幕上时不要再弹缓冲遮罩
                (FailOverlay == null || FailOverlay.Visibility != Visibility.Visible))
            {
                // 遮罩上已经有别的内容(切清晰度等)就不抢, 免得把对方的文案顶掉
                ShowLoading(BufferingText);
                // 给 BufferPolicy 记一笔(按 CDN host 归因): 同一线路 60s 内卡 2 次,
                // 后续媒体自动加深 1s 预读 —— 只影响下一条, 不动当前在播的源。
                // ★ 用"真正在拉的那条流": 聆听态是音轨 host, 拿视频地址归因会记错 CDN。
                BufferPolicy.ReportStall(CurrentMediaUrl);
                // 诊断: 用户报"卡住"时, 这行能说明是"位置冻住了"(而不是没起播)
                WriteLibVLCDebug(
                    $"[Stall] 播放位置冻结 pos={now}ms listen={_isListenMode} " +
                    $"host={HostOf(CurrentMediaUrl)}\n");
            }

            // ---- 卡顿自愈(2026-11-14, issue #81) ----
            // 位置冻结得够久就重建一次 input —— 这正是用户手动"切一下听视频"做的事。
            // 决策(阈值/退避/上限)全在 StallRecoveryPolicy, 这里只负责执行动作。
            // ★ 正在换清晰度时不算"可救": 那条路自己会重建 input, 两边一起动手会互相打断。
            // 2026-12-15: 三条自愈(卡顿/画面冻结/音频健康)必须互斥 —— 同时重建两条 input
            // 会互相把对方的 Stop/Play 顶掉, 原来"越修越乱"的一部分就来自这里。
            var recoverable = !_stallRecoveryInFlight && !_voutRecoveryInFlight
                              && !_audioRecoveryInFlight && !_switchingQuality;
            var action = _stallPolicy.Tick(Environment.TickCount64, frozen: true, recoverable: recoverable);
            HandleStallAction(action, now);
            return;
        }

        // 位置推进了 -> 卡顿结束。只收我们自己弹的那张遮罩
        _stallLastMs = now;
        _stallTicks = 0;
        _stallPolicy.OnAdvance();
        HideBufferingIfShown();
    }

    /// <summary>
    /// 位置基线归零(下一次心跳重新取参照), 但**保留**自愈预算与退避。
    /// 用在暂停/拖动/刚 seek 完这些"暂时判断不了"的窗口里 —— 见 StallRecoveryPolicy.OnUnfrozen。
    /// </summary>
    private void ClearStallBaseline()
    {
        _stallTicks = 0;
        _stallLastMs = -1;
        _stallPolicy.OnUnfrozen();
    }

    /// <summary>卡顿这段彻底结束(暂停 / 停止 / 播完 / 换片): 基线、预算、遮罩一起收。</summary>
    private void EndStallWatch()
    {
        _stallTicks = 0;
        _stallLastMs = -1;
        _stallPolicy.Reset();
        HideBufferingIfShown();
    }

    // ------------------------------------------------------------ 画面输出冻结的自愈
    //
    // ★★★ 2026-11-22(issue #119): 现有卡顿自愈只看 `_mp.Time` 是否冻结, 而这里
    //   音频时钟一直在走, Time 正常推进 —— 所以那套永远不会触发。改用
    //   `MediaStats.DisplayedPictures`(vout 真正出帧的次数)判定画面是否还活着。
    //   阈值与预算全在 Services/VoutFreezePolicy.cs, 这里只负责采样与执行动作。

    /// <summary>
    /// 每个心跳(实际降到 1 秒一次)采样一次 DisplayedPictures, 交给 policy 判定。
    /// ★ 只在"播放器可见且激活"时判定: 窗口最小化/被切走时 DWM 可能本来就停止呈现,
    ///   那不是故障; 误判会导致后台听视频被无谓重建。
    /// </summary>
    private void UpdateVoutFreezeDetector(bool inSeekGrace)
    {
        if (_closing || _mp == null) return;

        // 直播/聆听/播完没有“画面输出”语义: 直接清窗口, 不采样。
        if (_isLive || _isListenMode || _ended)
        {
            _voutPolicy.OnCannotSample();
            return;
        }

        // 心跳平时 500ms; 这里降频到 1 秒。seek 等待期的 100ms 心跳也不加采样。
        var now = Environment.TickCount64;
        if (_lastVoutSampleAt >= 0 && now - _lastVoutSampleAt < VoutSampleIntervalMs) return;
        _lastVoutSampleAt = now;

        var eligible =
            _mp.IsPlaying
            && !_isSeeking && _pendingSeekMs < 0 && !inSeekGrace
            && !_switchingQuality && !_stallRecoveryInFlight && !_voutRecoveryInFlight
            && !_audioRecoveryInFlight
            // 拖窗口边缘 / 全屏切换的尺寸重协商期间 vout 本来就可能短暂不出帧, 不算故障。
            && !_modalResizeInProgress && !_placementSettling
            && (LoadingOverlay == null || LoadingOverlay.Visibility != Visibility.Visible)
            && IsVisible && WindowState != WindowState.Minimized
            // 主窗口或覆盖层窗口激活都算“用户正在看”; 后台/被遮挡时不判定。
            && (IsActive || _overlayKeyboardWindow?.IsActive == true);

        if (!eligible)
        {
            // 用 false 走 policy 的“暂停时间不计时”分支。这里传 0 只是占位,
            // 下一拍合格时会拿到真实计数并重新取基线。
            _voutPolicy.Tick(now, 0, 0, eligible: false);
            return;
        }

        var displayed = ReadDisplayedPictures();
        if (displayed < 0)
        {
            _voutPolicy.OnCannotSample();
            return;
        }

        var posMs = CurrentPlaybackMs();
        var action = _voutPolicy.Tick(now, displayed, posMs, eligible: true);

        if (_voutPolicy.StatsUnavailable && !_voutStatsUnavailableLogged)
        {
            _voutStatsUnavailableLogged = true;
            WriteLibVLCDebug(
                $"[Vout] 未收到 DisplayedPictures 增长, 统计可能不可用, 暂不自动恢复 " +
                $"pos={posMs}ms display={displayed}\n");
        }

        switch (action)
        {
            case VoutFreezeAction.Recover:
                WriteLibVLCDebug(
                    $"[Vout] 画面停止出帧: 第{_voutPolicy.Recoveries}次自动恢复 " +
                    $"pos={posMs}ms display={displayed} listen={_isListenMode} " +
                    $"softDecode={PlaybackCompatibility.ForceSoftwareDecode}\n");
                _ = RecoverFromFrozenVoutAsync(posMs);
                break;

            case VoutFreezeAction.GiveUp:
                if (_voutGiveUpToasted) break;
                _voutGiveUpToasted = true;
                WriteLibVLCDebug(
                    $"[Vout] 自动恢复放弃(已恢复 {_voutPolicy.Recoveries} 次) pos={posMs}ms " +
                    $"display={displayed}\n");
                Svc.Toast.Show(PlaybackCompatibility.ForceSoftwareDecode
                    ? "画面仍未恢复，请拖动进度条或重新打开视频"
                    : "画面仍未恢复，可在 设置 → 兼容性 关闭硬件解码后重试");
                break;
        }
    }

    /// <summary>读 `MediaStats.DisplayedPictures`; 拿不到返回 -1(原生对象可能正在拆解)。</summary>
    private int ReadDisplayedPictures()
    {
        try
        {
            // `_mp.Media` 每次都会 retain 一份原生引用, 必须 using 掉;
            // 每秒一次的包装分配可以忽略, 但不能泄漏原生 media。
            using var media = _mp?.Media;
            if (media == null) return -1;
            return media.Statistics.DisplayedPictures;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 画面冻结自愈: 把当前 input 用**软件解码**在原地重建, 从当前位置接上。
    ///
    /// ★ 为什么直接软解而不是先 seek 试一下: 这个故障的根因是 d3d11va 输出视图池耗尽,
    ///   原位置 seek 并不能释放那些视图(用户实测拖进度条也救不回来); 只有重建 input
    ///   才会新建解码器与 vout 池。软解同时避免新 input 再踩同一个池缺陷。
    /// ★ 地址保鲜复用卡顿自愈那套: 若暂停期间 playurl 已过期, 不先重取地址的话
    ///   重建会 403, 画面还是回不来。
    /// </summary>
    private async Task RecoverFromFrozenVoutAsync(long posMs)
    {
        if (_closing || _mp == null || _voutRecoveryInFlight
            || _audioRecoveryInFlight || _stallRecoveryInFlight) return;

        var gen = _loadGen;
        _voutRecoveryInFlight = true;
        try
        {
            // 先切软解: RebuildMediaAndSeek → PlayMedia 会读到这个标记。
            PlaybackCompatibility.UseSoftwareDecode();
            ShowLoading(VoutRecoveringText);
            ClearSeekWatchdog(hideBuffering: false);

            if (ShouldRefreshUrlBeforeRebuild())
            {
                await RefreshPlayUrlAsync();
                if (_closing || gen != _loadGen) return;
                // 重取期间用户拖了进度条/发起了新跳转: 让位给 seek 看门狗。
                if (_isSeeking || _pendingSeekMs >= 0) return;
            }

            await RebuildMediaAndSeek(posMs, loadingText: VoutRecoveringText,
                retryOnFailure: true);
            // 新 input 的统计从 0 开始, 下一拍立即重新取基线。
            _lastVoutSampleAt = -1;
        }
        catch (Exception ex)
        {
            WriteLibVLCDebug($"[Vout] 自愈异常: {ex}\n");
        }
        finally
        {
            _voutRecoveryInFlight = false;
        }
    }

    /// <summary>本片是否已经记录过“拿不到画面统计”(只记一次, 免得日志每秒一行)</summary>
    private bool _voutStatsUnavailableLogged;

    /// <summary>播放期内存回收的检查节拍: 每分钟最多一次(闸门本身还有 256MB/5 分钟, 见 MemoryTrimPolicy)。</summary>
    private const int PlaybackTrimCheckIntervalMs = 60_000;

    /// <summary>上一次检查播放期内存回收的时刻(0 = 还没检查过)。</summary>
    private long _lastPlaybackTrimCheck;

    /// <summary>
    /// 播放期间定期请求一次**温和**内存回收(后台并发, 不阻塞 UI, 不交还工作集)。
    ///
    /// ★ 为什么需要: 原来只要有播放器窗口活着, 主窗口那两条空闲回收路径就 `return`
    ///   —— 连续看几小时视频/直播时内存只涨不落。这里补一条播放期路径, 闸门(256MB + 5 分钟冷却)
    ///   见 <see cref="MemoryTrimPolicy"/>, 不会因为"回收太勤"跟解码/渲染抢 CPU。
    /// </summary>
    private void MaybeRequestPlaybackTrim()
    {
        var now = Environment.TickCount64;
        if (_lastPlaybackTrimCheck != 0 && now - _lastPlaybackTrimCheck < PlaybackTrimCheckIntervalMs) return;
        _lastPlaybackTrimCheck = now;
        MemoryTrim.RequestPlaybackTrim();
    }

    // ------------------------------------------------------------ 软解回退的恢复(2026-12-05)

    /// <summary>这一片/这一场已经稳定播放了多久(毫秒); 换片清零。</summary>
    private long _vodStableMs;

    /// <summary>上一拍的时间戳(用来算这一拍过了多久, 暂停期间的间隔不会被算进去)。</summary>
    private long _vodStableLastTick;

    /// <summary>
    /// 累计"已经稳定播了多久", 够久就允许把强制软解撤掉、回到硬解。
    ///
    /// ★ 为什么需要: <see cref="PlaybackCompatibility"/> 原来一旦因为画面冻结切到软解就
    ///   **永不复位** —— 一次偶发冻结之后, 这个进程里所有视频(尤其 4K/HEVC)全程软解,
    ///   长时间播放时 CPU 长期高占用。判据与重试上限见 <see cref="SoftwareDecodeFallbackPolicy"/>。
    /// ★ 点播与直播都累计: 画面冻结自愈在两条路上都会触发(见 UpdateVoutFreezeDetector),
    ///   只给点播恢复就等于直播仍然永久软解。
    /// ★ 只在真的在播、且不在自愈/跳转中时累计; 暂停与缓冲不计入。
    /// ★ 恢复只影响**之后新建的 Media**(重建 / 切清晰度 / 下一条视频 / 直播重连),
    ///   不会去动正在播的 input。
    /// </summary>
    private void NoteStablePlayback()
    {
        if (_mp == null) return;

        var now = Environment.TickCount64;
        var delta = _vodStableLastTick > 0 ? now - _vodStableLastTick : 0;
        _vodStableLastTick = now;

        if (_voutRecoveryInFlight || _isSeeking) return;
        bool playing;
        try { playing = _mp.IsPlaying; } catch { return; }
        if (!playing) return;

        _vodStableMs += delta;
        if (_vodStableMs < SoftwareDecodeFallbackPolicy.StablePlayMs) return;

        if (PlaybackCompatibility.TryRestoreHardwareDecoding(_vodStableMs))
        {
            WriteLibVLCDebug(
                $"[Vout] 稳定播放 {_vodStableMs / 60_000} 分钟 → 撤销强制软解, 之后新建 Media 回到硬解" +
                $"(已用重试 {PlaybackCompatibility.RetriesUsed}/{SoftwareDecodeFallbackPolicy.MaxRetries})\n");
        }
    }

    // ------------------------------------------------------------ 音频卡顿 / 掉线的自愈

    /// <summary>
    /// 每个心跳(降频到 1 秒)采样一次音频 MediaStats, 交给 <see cref="AudioHealthPolicy"/> 判定。
    ///
    /// ★ 为什么放在心跳里而不是用 LibVLC 的音频事件: `MediaStats` 是**累计计数**,
    ///   只有按固定节奏比对差值才能看出"还在不在推进 / 有没有在丢", 事件里拿不到这种趋势。
    /// </summary>
    private void UpdateAudioHealthDetector(bool inSeekGrace)
    {
        if (_closing || _mp == null) return;

        var now = Environment.TickCount64;
        if (_lastAudioSampleAt >= 0 && now - _lastAudioSampleAt < AudioSampleIntervalMs) return;
        _lastAudioSampleAt = now;

        // 顺带补一次"音轨被丢回 -1"的心跳检查: 以前只在 seek 落地 / 长按快进结束时查,
        // 若播放中途偶发掉轨(库内部竞态), 用户会一直没声音直到下一次拖动。
        // HealAudioIfDead 自身带 1.5s 宽限与"只在播放态查"的闸, 每秒调一次零开销。
        HealAudioIfDead("heartbeat");

        // 直播是单流、缓冲语义不同, 不纳入(直播卡顿由直播重连负责)。
        if (_isLive)
        {
            _audioPolicy.OnCannotSample();
            _audioOutagePolicy.Suspend();
            return;
        }

        // 统一采一次原生读数(AudioTrackCount / Volume 都是纯原生, 包在 try 里防拆解)。
        // ★ Volume 在**没有 aout 时返回 -1** —— 这是"音频输出还在不在"的指纹(见 Controls.cs)。
        var trackCount = 0;
        var audioTrack = -1;
        var nativeVolume = -1;
        var playing = false;
        var rate = 1.0f;
        try
        {
            trackCount = _mp.AudioTrackCount;
            audioTrack = _mp.AudioTrack;   // -1 = 音轨被丢回"没选"(issue #150 现场: 重选还失败)
            nativeVolume = _mp.Volume;
            playing = _mp.IsPlaying;
            rate = _mp.Rate;
        }
        catch { /* 原生对象可能正在拆解 */ }

        var hasAudio = false;
        try { hasAudio = trackCount > 0 && audioTrack != -1; }
        catch { /* 原生对象可能正在拆解 */ }

        // ★★ 2026-12-16: 原生音量与权威值漂移校正。
        //   aout 未就绪时 libvlc_audio_set_volume 会被静默丢弃(Playing 时原生音量=-1 很常见),
        //   等 aout 真正建好后可能停在旧值/0, 表现就是"画面正常却没声/音量不对", 直到下一次
        //   seek 触发 RestoreVolumeAfterSeek 才恢复。这里每秒核对一次: 只要 aout 存在
        //   (Volume>=0)、没有 seek 静音在途、用户不是故意静音(权威值 >0), 就把原生音量拉回
        //   权威值并读回确认; 写入仍失败就下一拍继续, 不再依赖 8 秒补写窗口是否恰好命中。
        if (nativeVolume >= 0 && _volumeCache > 0 && _seekMuteSavedVolume < 0
            && !_isSeeking && _pendingSeekMs < 0 && !inSeekGrace)
        {
            if (nativeVolume != _volumeCache)
            {
                try
                {
                    _mp.Volume = _volumeCache;
                    var reconciled = _mp.Volume;
                    if (reconciled == _volumeCache)
                        WriteLibVLCDebug(
                            $"[Audio] 原生音量漂移已校正(native={nativeVolume}, want={_volumeCache})\n");
                }
                catch { /* 原生对象可能正在拆解, 下一拍再试 */ }
            }
        }

        // 允许判定的条件: 正在播 + 不在任何"过渡/别的自愈"里 + 正常速率。
        // ★ SetRate 会让 libvlc 丢掉整个音频输出缓冲(见 Playback 里倍速那段的实测),
        //   长按倍速/非 1x 期间必然出现 LostAudioBuffers 增长 —— 不排除会天天误判。
        // ★ 抽成 baseEligible: 音频掉线兜底(不看 hasAudio)也复用它。
        var baseEligible = false;
        try
        {
            baseEligible = playing
                           && !_isSeeking && _pendingSeekMs < 0 && !inSeekGrace
                           && !_switchingQuality && !_stallRecoveryInFlight && !_voutRecoveryInFlight
                           && !_audioRecoveryInFlight && !_isFastForwarding
                           && Math.Abs(rate - 1.0f) < 0.01f
                           && !_ended;
        }
        catch { baseEligible = false; }

        // ★ 2026-12-16: 掉线兜底(AudioOutagePolicy)看的不是缓冲区计数, 不需要被"非 1x 倍速"
        //   排除 —— 原来复用 baseEligible 导致用户开 1.25x/1.5x/2x 时音轨掉线/音量消失也永不
        //   自愈(HealAudioIfDead 只救 AudioTrack==-1, 救不了 aout 消失/音轨数归零)。
        //   3 秒持续阈值足够过滤变速瞬间的 aout 抖动。
        var outageEligible = false;
        try
        {
            outageEligible = playing
                             && !_isSeeking && _pendingSeekMs < 0 && !inSeekGrace
                             && !_switchingQuality && !_stallRecoveryInFlight && !_voutRecoveryInFlight
                             && !_audioRecoveryInFlight && !_isFastForwarding
                             && !_ended;
        }
        catch { outageEligible = false; }

        // ---- 第一层: MediaStats 音频计数(卡顿 / 输出卡住) ----
        var stats = ReadAudioStats();
        if (stats != null)
        {
            var s = stats.Value;
            var eligible = hasAudio && baseEligible;
            var action = _audioPolicy.Tick(now, eligible, hasAudio,
                s.DecodedAudio, s.PlayedBuffers, s.LostBuffers, s.MediaMs);

            // 统计拿不到时只记一次日志(多半是 input-slave 的音频不进 Media 统计): 事后能确认
            // "看门狗不是没发现问题, 而是根本没有数据", 不会误以为它失灵。
            if (_audioPolicy.StatsUnavailable && !_audioStatsUnavailableLogged)
            {
                _audioStatsUnavailableLogged = true;
                WriteLibVLCDebug(
                    $"[AudioHealth] 未收到音频计数增长, 统计可能不可用, 暂不自动恢复 " +
                    $"pos={s.MediaMs}ms decoded={s.DecodedAudio} played={s.PlayedBuffers} lost={s.LostBuffers}\n");
            }

            if (action != AudioHealthAction.None)
            {
                ExecuteAudioHealthAction(action, s.MediaMs,
                    s.DecodedAudio, s.PlayedBuffers, s.LostBuffers);
                return;   // 本拍只做一个动作, 别和掉线兜底叠出两条重建
            }
        }
        else
        {
            _audioPolicy.OnCannotSample();
        }

        // ---- 第二层(2026-12-05, issue #150): 与 MediaStats 无关的 aout/音轨掉线兜底 ----
        // ★ 即使上面拿不到统计(最常见于 input-slave), 这一层也能靠 AudioTrackCount/Volume 发现
        //   "曾经有过音频、后来 aout 没了", 从而自动恢复, 而不是永久无声。也正因为如此,
        //   它必须放在"stats == null 直接 return"之外 —— 那正是需要它的时刻。
        var outage = _audioOutagePolicy.Tick(now, outageEligible, trackCount, audioTrack, nativeVolume);
        if (outage != AudioOutageAction.None)
            ExecuteAudioOutageAction(outage, trackCount, audioTrack, nativeVolume);
    }

    /// <summary>执行 MediaStats 音频看门狗给出的动作(日志/诊断与历史行为一致)。</summary>
    private void ExecuteAudioHealthAction(AudioHealthAction action, long posMs,
        int decoded, int played, int lost)
    {
        switch (action)
        {
            case AudioHealthAction.SoftReset:
                WriteLibVLCDebug(
                    $"[AudioHealth] 检出音频异常({_audioPolicy.LastProblem}): " +
                    $"第{_audioPolicy.SoftResets}次重选音轨 pos={posMs}ms " +
                    $"decoded={decoded} played={played} lost={lost} " +
                    $"rate={SafeRate()} listen={_isListenMode} " +
                    $"{AudioOutputProfile.Describe(VlcCore.CurrentAudioResampler())}\n");
                DiagnosticsState.Note($"音频自愈: 重选音轨(第 {_audioPolicy.SoftResets} 次)");
                if (!PerformAudioSoftReset())
                {
                    // ★ 2026-12-16: 廉价手段失败(例如输入线程/轨道列表正处于过渡态)不能收手等
                    //   AudioOutagePolicy 3 秒后再动 —— 立刻走重建 input, 与用户拖进度条触发
                    //   缓冲重建等价, 避免音轨停在 -1 的几秒无声。
                    DiagnosticsState.Note("音频自愈: 重选音轨失败，立即重建 input");
                    _ = RecoverFromAudioAsync(posMs);
                }
                break;

            case AudioHealthAction.Rebuild:
                WriteLibVLCDebug(
                    $"[AudioHealth] 音频异常未恢复: 第{_audioPolicy.Rebuilds}次重建 input " +
                    $"pos={posMs}ms decoded={decoded} played={played} " +
                    $"lost={lost} listen={_isListenMode} url={HostOf(CurrentMediaUrl)} " +
                    $"{AudioOutputProfile.Describe(VlcCore.CurrentAudioResampler())}\n");
                DiagnosticsState.Note($"音频自愈: 重建 input(第 {_audioPolicy.Rebuilds} 次)");
                _ = RecoverFromAudioAsync(posMs);
                break;

            case AudioHealthAction.GiveUp:
                if (_audioGiveUpToasted) break;
                _audioGiveUpToasted = true;
                WriteLibVLCDebug(
                    $"[AudioHealth] 自动恢复放弃(已重建 {_audioPolicy.Rebuilds} 次) pos={posMs}ms " +
                    $"decoded={decoded} played={played} lost={lost}\n");
                DiagnosticsState.Note("音频自愈放弃");
                // 兼容模式 = 不强制 speex。speex 同时兼作 VLC 的时钟漂移补偿器, 在蓝牙/HDMI/USB
                // 这类独立时钟端点上一卡一卡(见 VlcCore.BuildCoreArguments 的长注释)。给用户一条可操作的出路。
                Svc.Toast.Show("音频持续卡顿，可在 设置 → 音频重采样 改为「兼容模式」后重新打开视频");
                break;
        }
    }

    /// <summary>执行"aout/音轨掉线"兜底给出的动作(2026-12-05, issue #150)。</summary>
    private void ExecuteAudioOutageAction(AudioOutageAction action, int trackCount, int audioTrack,
        int nativeVolume)
    {
        switch (action)
        {
            case AudioOutageAction.SoftReset:
                WriteLibVLCDebug(
                    $"[AudioOutage] 音频掉线(第{_audioOutagePolicy.SoftResets}次): 重选音轨 " +
                    $"tracks={trackCount} track={audioTrack} volume={nativeVolume} pos={CurrentPlaybackMs()}ms " +
                    $"listen={_isListenMode} {AudioOutputProfile.Describe(VlcCore.CurrentAudioResampler())}\n");
                DiagnosticsState.Note($"音频掉线自愈: 重选音轨(第 {_audioOutagePolicy.SoftResets} 次)");
                if (!PerformAudioSoftReset())
                {
                    DiagnosticsState.Note("音频掉线自愈: 重选音轨失败，立即重建 input");
                    _ = RecoverFromAudioAsync(CurrentPlaybackMs());
                }
                break;

            case AudioOutageAction.Rebuild:
                var pos = CurrentPlaybackMs();
                WriteLibVLCDebug(
                    $"[AudioOutage] 音频掉线未恢复(第{_audioOutagePolicy.Rebuilds}次): 重建 input " +
                    $"tracks={trackCount} track={audioTrack} volume={nativeVolume} pos={pos} " +
                    $"url={HostOf(CurrentMediaUrl)} {AudioOutputProfile.Describe(VlcCore.CurrentAudioResampler())}\n");
                DiagnosticsState.Note($"音频掉线自愈: 重建 input(第 {_audioOutagePolicy.Rebuilds} 次)");
                _ = RecoverFromAudioAsync(pos);
                break;

            case AudioOutageAction.GiveUp:
                if (_audioOutageGiveUpToasted) break;
                _audioOutageGiveUpToasted = true;
                WriteLibVLCDebug(
                    $"[AudioOutage] 自动恢复放弃(已重建 {_audioOutagePolicy.Rebuilds} 次) " +
                    $"tracks={trackCount} track={audioTrack} volume={nativeVolume}\n");
                DiagnosticsState.Note("音频掉线自愈放弃");
                Svc.Toast.Show("音频仍未恢复，请拖动进度条或重新打开视频");
                break;
        }
    }

    /// <summary>读音频相关 MediaStats; 拿不到返回 null(原生对象可能正在拆解 / 没有媒体)。</summary>
    private (int DecodedAudio, int PlayedBuffers, int LostBuffers, long MediaMs)? ReadAudioStats()
    {
        try
        {
            using var media = _mp?.Media;
            if (media == null) return null;
            var st = media.Statistics;
            long mediaMs;
            try { mediaMs = _mp!.Time; } catch { mediaMs = _lastKnownMs; }
            if (mediaMs < 0 || mediaMs >= 24L * 3600 * 1000) mediaMs = _lastKnownMs;
            return (st.DecodedAudio, st.PlayedAudioBuffers, st.LostAudioBuffers, mediaMs);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>当前播放速率(读不到按 1.0; 只用于日志)。</summary>
    private float SafeRate()
    {
        try { return _mp?.Rate ?? 1.0f; } catch { return 1.0f; }
    }

    /// <summary>
    /// 廉价音频重建: 重新选择音轨。`libvlc_audio_set_track` 对**同一个** id 是空操作,
    /// 所以先取消选择(-1)再选回 —— 这会重建 aout 的协商, 相当于用户"拖一下进度条"
    /// 触发的那次音频重同步, 但不动 input、不动播放位置。
    ///
    /// ★★★ 2026-12-16 修「自动重选音轨把声音彻底关掉」:
    ///   这里原来写死 <c>SetAudioTrack(0)</c> 当"第一条音轨"。但 LibVLC 的
    ///   libvlc_audio_set_track 收的是 **track ID**(audio-es 的 i_id), 不是 0 基下标:
    ///   B 站 DASH 双流与普通 MP4 都是视频 ES 占 ID 0、音频 ES 占 **ID 1**
    ///   (AudioTrackDescription 实测 <c>[-1:Disable, 1:Track 1]</c>)。
    ///   结果 SetAudioTrack(-1) 成功把音轨禁用, SetAudioTrack(0) 因 ID 不存在返回 false,
    ///   音轨就永久停在 -1 = 彻底无声(画面/时间/音量都正常), 直到重建 input 才恢复 ——
    ///   也就是用户报的"突然没声音, 拖一下进度条触发缓冲后才恢复"。
    ///   现在改成选回当前真实 track ID; 失败时用回读值核对并立即返回 false 交给重建兜底。
    /// </summary>
    /// <returns>true = 音轨已恢复选中; false = 没恢复, 调用方应立即重建 input</returns>
    private bool PerformAudioSoftReset()
    {
        try
        {
            if (_mp == null) return false;
            var trackCount = _mp.AudioTrackCount;
            if (trackCount <= 0) return false;

            var current = _mp.AudioTrack;
            // 优先选回正在播的那条; 若已经是 -1(掉线态)则按描述列表挑第一条真实音轨。
            var targetId = current >= 0 ? current : ResolveRecoverableAudioTrackId();
            if (targetId < 0) return false;

            if (current >= 0)
            {
                try { _mp.SetAudioTrack(AudioTrackSelection.DisableTrackId); } catch { }
            }
            var ok = false;
            try { ok = _mp.SetAudioTrack(targetId); } catch { }
            if (!ok)
            {
                // 个别情况下第一次会撞上过渡期: 用同一个真实 ID 再试一次并核对回读值
                try { ok = _mp.SetAudioTrack(targetId); } catch { }
            }
            var applied = -2;
            try { applied = _mp.AudioTrack; } catch { }
            if (!ok || applied < 0)
            {
                WriteLibVLCDebug(
                    $"[Audio] 重选音轨失败(tracks={trackCount} current={current} target={targetId} " +
                    $"ok={ok} applied={applied}) → 交给重建兜底\n");
                return false;
            }
            return true;
        }
        catch
        {
            return false;   /* 播放器已失效就算了, 交给重建兜底 */
        }
    }

    /// <summary>
    /// 音频自愈: 重建一条全新 input, 从当前位置接上 —— 等价于用户「退出视频重新进入」。
    /// 复用 <see cref="RebuildMediaAndSeek"/> 那条最成熟的重建路径(含地址保鲜、Stop 规则、
    /// 聆听态选音轨)。不能走 stallRecovery=true: 那会把失败文案说成"网络卡顿", 会误导用户。
    /// </summary>
    private async Task RecoverFromAudioAsync(long posMs)
    {
        if (_closing || _mp == null || _audioRecoveryInFlight
            || _voutRecoveryInFlight || _stallRecoveryInFlight) return;
        var gen = _loadGen;
        _audioRecoveryInFlight = true;
        try
        {
            ShowLoading(AudioRecoveringText);
            ClearSeekWatchdog(hideBuffering: false);

            // 地址过期时重建必 403 —— 与卡顿自愈/画面冻结自愈同一套保鲜逻辑。
            if (ShouldRefreshUrlBeforeRebuild())
            {
                await RefreshPlayUrlAsync();
                if (_closing || gen != _loadGen) return;
                if (_isSeeking || _pendingSeekMs >= 0) return;
            }

            var resume = posMs > 0 ? posMs : (_lastKnownMs > 0 ? _lastKnownMs : 0);
            await RebuildMediaAndSeek(resume, loadingText: AudioRecoveringText, retryOnFailure: true);
            // 新 input 的统计从 0 开始, 下一拍立即重新取基线。
            _lastAudioSampleAt = -1;
        }
        catch (Exception ex)
        {
            WriteLibVLCDebug($"[AudioHealth] 自愈异常: {ex}\n");
        }
        finally
        {
            _audioRecoveryInFlight = false;
        }
    }

    /// <summary>把一次跳转记下来: 打上宽限期, 并立刻把进度条/时间钉到目标位置</summary>
    private void MarkSeekIssued(long targetMs)
    {
        var now = Environment.TickCount64;
        _seekGraceUntil = now + SeekGraceMs;
        _seekIssuedAt = now;
        _lastSeekTargetMs = targetMs;
        MuteForSeek();
        // 启动/重置跳转看门狗: 超过 SeekConfirmTimeoutMs 还没回到目标附近就重发 seek
        _pendingSeekMs = targetMs;
        // 记下"跳转前的位置"给看门狗判"是不是真的丢了"(见 _seekFromMs 的说明)。
        // ★ 必须在这里取: 调用方通常已经先设过 `_mp.Time = target`, 那个属性读回来的是受理回执
        //   (= 目标值), 拿它当起点会让"落地偏早"永远判不出来。
        _seekFromMs = _lastKnownMs > 0 ? _lastKnownMs : -1;
        _seekRetries = 0;
        _seekDeadline = now + SeekConfirmTimeoutMs;
        // 观察值清空: 第一个心跳拿到的会是"目标值本身"(那是 LibVLC 的 ack, 不是画面), 不能当作推进
        _seekObservedMs = -1;
        _seekElsewhereSeenMs = -1;
        _seekBounceSeenMs = -1;
        _seekBounceAt = -1;
        _ended = false;
        // ★ "播完后的跳转"那个闸在这里清掉: 它只用来挡**同一次点击**的第二条路
        //   (ValueChanged + Thumb.DragCompleted)。新 input 已经起播, 后续的拖动是
        //   正常的 seek, 不该再被这个闸拦住。
        _seekAfterEndedGuard = false;
        // 进度外推的锚点与显示钳制基线作废: 不作废的话, 跳转落地后可能外推出凭空进度,
        // 往回拖进度条也无法倒着显示
        _anchorMs = -1;
        _displayedMs = -1;
        HideEndPage();
        // 等待期把心跳调密, 好让缓冲提示与到位判定都及时(见 ProgressTickSeeking 的说明)
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickSeeking;

        ShowSeekTargetUi(targetMs);
    }

    /// <summary>把进度条/时间文案钉到目标位置(只改 UI, 不碰原生 player)。</summary>
    private void ShowSeekTargetUi(long targetMs)
    {
        if (_totalMs <= 0) return;
        _updatingSlider = true;
        ProgressSlider.Value = Math.Clamp(targetMs * 1000.0 / _totalMs, 0, 1000);
        _updatingSlider = false;
        TimeText.Text = $"{FormatClock(TimeSpan.FromMilliseconds(targetMs))} / " +
                        $"{FormatClock(TimeSpan.FromMilliseconds(_totalMs))}";
    }

    /// <summary>
    /// 跳到评论 / 弹幕里的一个「空降时间点」(2026-12-12)。
    ///
    /// ★ 统一入口: 评论区的可点时间点与弹幕点击都走这里 —— 否则"直播不能跳"、
    ///   "还没拿到时长"这些闸门会在两处各写一遍, 迟早分叉。
    /// ★ 直播没有"按时间点跳转"这回事(时间轴不是从 0 开始、也不可 seek), 直接提示。
    /// ★ 超出视频长度的时间点不夹到结尾: 那会让用户莫名其妙看到"已播完"页面,
    ///   不如明说这个时间点不存在(评论区里写错时间/写的是别的视频的时间并不少见)。
    /// </summary>
    public void SeekToTimestamp(long milliseconds)
    {
        if (_closing || _mp == null || milliseconds < 0) return;

        if (_isLive)
        {
            Svc.Toast.Show("直播中不能按时间点跳转");
            return;
        }

        var length = _mp.Length;
        if (length <= 0)
        {
            // 时长还没回来(详情/起播未完成): seek 发出去也只会被丢弃, 给个提示更诚实
            Svc.Toast.Show("视频还没准备好, 请稍后再试");
            return;
        }
        if (milliseconds >= length)
        {
            Svc.Toast.Show("这个时间点超出了视频长度");
            return;
        }

        SeekTo(milliseconds);
    }

    /// <summary>
    /// 统一的 seek 发起入口 —— **所有跳转都必须走这里**(拖进度条 / 方向键 / 快进快退 /
    /// 点击轨道 / 跳过推广片段)。
    ///
    /// ★★★ 曾经为什么需要这么多补偿(2026-10-17 已全部删除, 这里是结论留档):
    ///   当年以为根因是"libvlc 对 frag-MP4 的 seek 有单次跳跃距离上限", 于是叠了
    ///   分段跳(每段 ≤150s)、重建补跳(最多 20 次、要求连续 3 次稳住)、看门狗重发。
    ///   探针 bd-probe-muxed5 实测否掉了这个前提 —— DASH 双流连发三次同一个 Time,
    ///   落点**完全一样**(偏差 -1180s/-590s/-910s 稳定复现), 说明不是"距离太大"而是
    ///   这条 input 的解复用器**认死了**, 补偿只能把一次跳换成多次跳, 中途照样丢。
    ///
    ///   真正的根因是 **`input-slave` 音轨**这个组合: 去掉它(改用 durl 合流单流)之后,
    ///   seek 一次到位, 于是整套补偿就没有存在意义了(见 BuildMedia 与 ApiClient)。
    /// </summary>
    private void SeekTo(long targetMs)
    {
        if (_closing || _mp == null) return;
        var length = _mp.Length;
        if (length <= 0) return;
        targetMs = Math.Clamp(targetMs, 0, Math.Max(0, length - 500));

        var cur = _lastKnownMs > 0 ? _lastKnownMs : 0;

        // ★★ 2026-11-05: 同一次点击会被**两条路**各发一次 ——
        //   ValueChanged(点击轨道时 WPF 先把值挪到点击点) + Thumb.DragCompleted
        //   (WPF 把点击轨道也当成一次拖动)。第二条到达时第一条的 seek 还在飞,
        //   再设一次 Time 会把 libvlc 的解复用器打断, 正是"点一下进度条却无限缓冲"的放大器。
        //   目标相同(±到位窗口)且上一次还没收尾 ⇒ 直接忽略。
        if (_pendingSeekMs >= 0 &&
            Math.Abs(_pendingSeekMs - targetMs) <= SeekConfirmWindowMs)
        {
            // 用户又点回了 pending 的目标: 丢掉此前排队的更远目标, 进度条弹回 pending 位置。
            if (_queuedSeekMs >= 0)
            {
                _queuedSeekMs = -1;
                _queuedSeekQuietUntil = 0;
                ShowSeekTargetUi(_pendingSeekMs);
            }
            return;
        }

        // 已经在目标上(或只差 250ms): 没必要为一次"点在滑块上"启动整轮 seek。
        if (_pendingSeekMs < 0 && Math.Abs(cur - targetMs) < 250)
        {
            // 若有更早排队的目标, 这次"点回原处"也应把它撤掉 —— 否则静默期一到还是会跳走。
            _queuedSeekMs = -1;
            _queuedSeekQuietUntil = 0;
            return;
        }

        // ★★ 2026-12-15(issue #171 第 3 条): 上一次 seek 还在飞时, **不要立刻再写一次 Time**。
        //   原来每个方向键(±5s)与 pending 目标都差 5s > SeekConfirmWindowMs(900ms), 于是连按
        //   5 下就是 5 次叠加的原地 seek —— 每次都在打断 libvlc 的解复用/时钟同步, 正是
        //   "快进回退几次后画面跳帧、声音抽搐"的触发方式。这里把新目标排进静默期队列,
        //   200ms 没有更新的目标才提交最后一次; 中途所有目标都被吸收掉了。
        //   注意: 方向键的基准值也必须跟着排队目标走(见 SeekRelative), 否则连按会原地踏步。
        if (_pendingSeekMs >= 0 && !_ended)
        {
            QueueSeek(targetMs);
            return;
        }

        _queuedSeekMs = -1;
        _queuedSeekQuietUntil = 0;
        CommitSeek(targetMs);
    }

    /// <summary>
    /// 真正提交一次跳转: 复位本次跳转的预算, 再决定"原地 seek"还是"重建 input"。
    /// 无 pending 时的直接跳转由 <see cref="SeekTo"/> 调; pending 期间被合并的目标等
    /// 静默期结束后由 <see cref="FlushQueuedSeek"/> 调。
    /// </summary>
    private void CommitSeek(long targetMs)
    {
        if (_closing || _mp == null) return;

        // ★ 用户**主动**发起了一次新跳转 ⇒ 重建预算复位(新的一次该再给一次机会)。
        //   只在这里复位, 不在 MarkSeekIssued 里 —— 见 _seekRebuildTried 的说明。
        _seekRebuildTried = false;
        _eofSeekRebuildTried = false;
        _eofFallbackToStartTried = false;
        // ★★★ 2026-11-29: `:start-time` 失败的补救预算也必须**按每次用户跳转**复位。
        //   它原来只在换片时清 —— 于是同一条长视频里第一次拖动能靠它救回来, 第二次拖动
        //   预算已经用掉, 就只能走到 RestartFromStart(表现为"又回到开头")。
        //   这是"修了好几轮仍不彻底"的直接原因之一: 预算按片而非按次。
        _startTimeRebuildRetried = false;
        _rebuiltViaStartTime = false;

        // ★★★ 2026-11-05 修「播完 → 点进度条 → 画面全黑、重播按钮消失、没有画面」。
        //   已结束的 input 上发 seek 是**无效操作**: libvlc 只把 Time 改成目标值当回执,
        //   不重建 input、不重建 vout(探针 bd-probe-eofseek 实测 state 恒为 Ended、
        //   vout=0、位置不动)。而 MarkSeekIssued 会顺手把"重播页"收起来 ⇒ 屏幕上只剩黑。
        //   ⇒ 这条路必须**重建 Media**, 与"点重播"同一条路。
        //   判据用 `_ended`(我们自己的播完标记), 不用 `_mp.State`: 直播/本地文件也可能
        //   停在别的状态, 但它们根本不会走到这里(进度条对直播是禁用的)。
        //
        // ★ `_seekAfterEndedGuard` 挡住**同一次点击的第二条路**(ValueChanged +
        //   Thumb.DragCompleted): 第一条已经重建过了, 第二条若再对刚起播的新 input
        //   发一次 seek, 就会把它的解复用器打断(表现: 又要缓冲一次)。
        if (_seekAfterEndedGuard)
        {
            WriteLibVLCDebug("[Seek] 播完后的跳转已处理过, 忽略重复触发的那条\n");
            return;
        }
        if (_ended)
        {
            _seekAfterEndedGuard = true;
            // ★ 用户在「已播完」页面拖了进度条 = 他要继续看这一条, 不是想换下一条。
            //   立刻收掉自动连播倒计时(它那条仍留在队列里, 下次播完还会再提示)。
            CancelAutoPlayCountdown();
            WriteLibVLCDebug($"[Seek] 已播完, 进度条跳转 → 重建 Media(目标 {targetMs}ms)\n");
            _ = RebuildMediaAndSeek(targetMs);
            return;
        }

        // ★★ 2026-12-15(issue #171 第 3 条): 频繁原地 seek 的止血阀, 见 SeekStabilityPolicy。
        //   只对挂了 input-slave 的源(DASH 双流 / 听视频音轨单流)启用; 单文件合流源原地 seek
        //   实测稳定, 不必付重建的代价。窗口内累计到阈值后, 这一次跳转改用全新 input。
        var now = Environment.TickCount64;
        if (!_isReliableSeekSource && _seekStormPolicy.ShouldRebuildFresh(now))
        {
            _seekStormPolicy.Reset();
            WriteLibVLCDebug(
                $"[Seek] {SeekStabilityPolicy.BurstWindowMs / 1000}s 内已原地跳转 " +
                $"{SeekStabilityPolicy.InPlaceSeeksBeforeRebuild} 次 → 重建 input 到 {targetMs}ms\n");
            ClearSeekWatchdog(hideBuffering: false);
            _ = RebuildMediaAndSeek(targetMs, loadingText: "正在跳转…", retryOnFailure: true);
            return;
        }

        // 可靠路(单文件合流)与 DASH 普通路现在是同一条: 写一次 Time, 剩下的交给通用看门狗。
        // (2026-10-17 的手术结论仍适用: 不再做分段补跳/连续补发; DASH 远跳的补偿由看门狗超时后
        //  的 RebuildMediaAndSeek 兜底。)
        try { _mp.Time = targetMs; } catch { }
        MarkSeekIssued(targetMs);
        if (!_isReliableSeekSource) _seekStormPolicy.NoteInPlaceSeek(now);
    }

    /// <summary>
    /// 把 pending 期间到来的新目标压进队列: 从最后一笔算起静默 <see cref="SeekCoalesceQuietMs"/> 毫秒,
    /// 期间没有更新的目标, 才由进度心跳的 <see cref="FlushQueuedSeek"/> 提交最后那个。
    /// 只更新 UI 预览, 不碰原生 player, 也不重置当前 pending 的看门狗。
    /// </summary>
    private void QueueSeek(long targetMs)
    {
        _queuedSeekMs = targetMs;
        _queuedSeekQuietUntil = Environment.TickCount64 + SeekCoalesceQuietMs;
        ShowSeekTargetUi(targetMs);
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickSeeking;
    }

    /// <summary>静默期到点后提交合并后的最终目标(由进度心跳调用)。</summary>
    private void FlushQueuedSeek()
    {
        if (_closing || _mp == null) { _queuedSeekMs = -1; return; }
        if (_queuedSeekMs < 0) return;
        var now = Environment.TickCount64;
        if (now < _queuedSeekQuietUntil) return;
        var target = _queuedSeekMs;
        _queuedSeekMs = -1;
        _queuedSeekQuietUntil = 0;
        var length = _mp.Length;
        if (length <= 0) return;
        target = Math.Clamp(target, 0, Math.Max(0, length - 500));
        WriteLibVLCDebug($"[Seek] 连发合并后的最终目标 {target}ms\n");
        CommitSeek(target);
    }

    /// <summary>
    /// 当前片源的 seek 是否"一发就准"(单文件合流, 无 input-slave)。
    ///
    /// 由 <see cref="BuildMedia"/> 在建 Media 时顺带置位 —— 判定依据是"远端分片流":
    /// 挂了 input-slave 的 DASH 双流、以及「听视频」的音轨单流都是**分片 fMP4**
    /// (远跳不可靠), 只有 durl 合流单流与本地文件是普通 MP4(可靠)。
    /// </summary>
    private bool _isReliableSeekSource = true;

    /// <summary>
    /// 重建 Media 后跳到目标 —— **看门狗放弃时的兜底**(不是长跳的常规路径)。
    ///
    /// ★ 这就是"换片/切清晰度"那条路: 丢一条全新的 Media 进去, 起播后立刻设目标。
    ///   实测落点偏差 416ms(见探针 I 段)。音轨 slave 与主输入**一起新建**,
    ///   不存在"slave 远跳掉线"的状态。
    ///
    /// ★★★ 2026-10-31 补 `Stop()`(修"打开长视频黑屏 / 拖进度条程序卡死"):
    ///   这条路径原先**漏了 Stop**。它此前只在看门狗彻底放弃时才走到, 而那种时刻旧
    ///   input 往往已经死了(seek 失败 → 状态回落), 所以 `play()` 还能被接受, 一直没暴露。
    ///   一旦让它承接更常见的情形, 就会踩中 LibVLC 3 的硬规则:
    ///   **已有 input 在播时 `play()` 被直接忽略**(返回值 false, 见 SwitchQualityAsync 的同款
    ///   注释) ⇒ 新 Media 根本没起播, 画面被 ShowLoading 遮着 ⇒ **黑屏**;
    ///   而 `_resumeAfterSwitchMs` 永远等不到 Playing, 那次跳转的恢复也一并丢失。
    ///   ⇒ 必须先 Stop 再 Play(与换片/切清晰度/重播那几条路完全一致)。
    ///   ★ 代价: `Stop()` 会阻塞约 1 秒(见 TeardownAndCloseAsync 的实测)。这条路径本来就
    ///     已经压着"正在跳转…"遮罩, 用户感知是"缓冲了一下", 可接受; 但**绝不能让它在
    ///     常规操作里反复触发** —— 那才会变成"卡死"。这正是长跳不再一律走这里的理由。
    /// </summary>
    /// <param name="stallRecovery">
    /// 这次重建是不是"播放中途卡顿自愈"发起的。失败时的收尾不同:
    /// 卡顿自愈要引导用户点「重试」, 而不是退回"已播完/重播"态(那会误导成片子看完了)。
    /// </param>
    /// <param name="startTimeLocate">
    /// 是否用 Media 的 <c>:start-time</c> 在 open 阶段定位(默认)。
    /// ★ 2026-11-20: 传 false 表示"正常起播, 起播后再设 Time" —— 这是
    ///   <c>:start-time</c> 在某些线路上定位失效时的兜底(见 HandleEndReached 里那段)。
    /// </param>
    private async Task RebuildMediaAndSeekCore(long targetMs, bool stallRecovery = false,
        string loadingText = "正在跳转…", bool retryOnFailure = false,
        bool startTimeLocate = true)
    {
        if (_closing) return;

        // ★ 诊断标记(2026-12-05): 重建 Media 要建新 input、重新拉流、重新建解码器 ——
        //   是跳转/自愈路径里最重的一步, 也是最容易"看起来卡住"的地方。
        //   冻结看门狗靠这个标记判断"卡在哪"(见 DiagnosticsState.BeginUiOperation)。
        using var _rebuildScope = DiagnosticsState.BeginUiOperation("重建 Media");

        // ★ 2026-11-05: 这条重建可能是因为"在已结束的 input 上点了进度条"
        //   (见 SeekTo 里 _ended 的分支)。那种情况下必须先收掉"已播完"这套状态:
        //   否则 EndOverlay(重播页)还挂着, 用户看到的是"遮罩上盖着遮罩"。
        //   _ended 由 Playing 事件起播后自然清掉(见 MarkSeekIssued), 这里先清一次,
        //   保证"重播按钮消失"与"画面回来"是同步的。
        _ended = false;
        HideEndPage();

        // ★ 2026-11-19: 目标是 0(重播/兜底从头)时, 旧 seek 的 pending 必须彻底清掉 ——
        //   否则新 input 一开播就会被旧看门狗当成"还在等目标", 既不再落库进度,
        //   又可能把刚起来的画面重新 seek 走。
        if (targetMs <= 0) ClearSeekWatchdog(hideBuffering: false);

        if (_isLocalPlayback)
        {
            var path = _lastPlayUrl;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                // 地址没了(文件被删): 什么都做不了, 但**别把重播入口也弄丢** ——
                // 让用户还能看到"已播完"并点重播重试。
                if (retryOnFailure) ShowFail("播放中断，请点击重试");
                else RestoreEndedOverlay();
                return;
            }
            ShowLoading(loadingText);
            _resumeAfterSwitchMs = targetMs;
            _resumeByStartTime = false;   // 本地文件走原来的"起播后设 Time"
            _rebuiltViaStartTime = false;
            // 这是用户明确的跳转目标: Playing 里不要按"续播"规则把它归零(见 _resumeIsSeekTarget)
            _resumeIsSeekTarget = true;
            // ★★★ 2026-12-16(issue #185): Stop 绝不能留在 UI 线程上 —— 旧 input 卡死时
            //   `vlc_join` 永不返回, 整个窗口就冻住了(见 RebuildMediaAndSeek 的说明)。
            if (!await StopPlayerGuardedAsync("重建 input(本地文件)"))
            {
                _resumeAfterSwitchMs = 0;
                _resumeIsSeekTarget = false;
                ShowFail(PlayerKernelHungText);
                return;
            }
            if (_closing) return;

            if (!PlayMedia(new Media(_libVLC, path, FromType.FromPath)))
            {
                _resumeAfterSwitchMs = 0;
                _resumeIsSeekTarget = false;
                WriteLibVLCDebug("[Seek] 重建后 play() 未被接受(本地文件)\n");
                if (retryOnFailure) ShowFail("播放中断，请点击重试");
                else RestoreEndedOverlay();
            }
            return;
        }

        var url = _lastPlayUrl;
        if (string.IsNullOrEmpty(url))
        {
            // 地址没了(直播失效/切走了): 同样别把重播入口弄丢
            if (stallRecovery) ShowFail("播放地址已失效, 请点击重试重新获取");
            else if (retryOnFailure) ShowFail("播放中断，请点击重试");
            else RestoreEndedOverlay();
            return;
        }

        // ★★★ 2026-11-14(issue #81): 聆听态必须用**音轨地址**重建。
        //   原来固定拿 `_lastPlayUrl`(视频流)再传 `audioUrl: null`, 于是聆听态下一旦
        //   走重建(卡顿自愈 / seek 看门狗), 就会建出一条"只有画面没有声音"的 input ——
        //   而顶栏还写着"正在聆听"。这和 EnterListenMode/重播/切清晰度的约定相反。
        var audioForRebuild = _isListenMode ? null : _lastAudioUrl;
        var urlForRebuild = _isListenMode && !string.IsNullOrEmpty(_listenAudioUrl)
            ? _listenAudioUrl!
            : url;
        WriteLibVLCDebug(
            $"[Seek] 重建 Media url={(urlForRebuild == url ? "video" : "listen-audio")} " +
            $"audio={(!string.IsNullOrEmpty(audioForRebuild) ? "slave" : "none")} " +
            $"stall={stallRecovery} start-time={targetMs}ms\n");
        ShowLoading(loadingText);
        // ★ 重建前把"最后已知位置"清掉: 它记的是**旧 input** 的位置(比如 72 万 ms),
        //   留着的话补跳会拿它当"当前位置"算出荒谬的下一段(2026-10-17 实测踩到)。
        _lastKnownMs = 0;
        // 起播后由 Playing 事件读到这个值并**只打看门狗、不再二次设 Time**
        // (原因见 _resumeByStartTime 的说明)。
        _resumeAfterSwitchMs = targetMs;
        _resumeByStartTime = startTimeLocate;
        // ★ 2026-11-20: 记下"这条 input 是靠 :start-time 定位的"。它没生效时
        //   (见 _startTimeRebuildRetried) 下一次自救必须换策略, 不能再走同一条路。
        _rebuiltViaStartTime = startTimeLocate;
        // 这是用户明确的跳转目标: Playing 里不要按"续播"规则把它归零(见 _resumeIsSeekTarget)
        _resumeIsSeekTarget = true;
        // ★★ 必须先 Stop: LibVLC 3 里已有 input 在播时 play() 会被**直接忽略**
        //    —— 漏掉这一步就是"黑屏 + 恢复进度丢失"(见方法说明)。
        // ★ 2026-11-05: 播完之后那条 input 已经停在 ENDED(EOF 时刻意不 Stop),
        //   `play()` 同样会被忽略 —— 探针 bd-probe-eofseek 实测: 不 Stop 时新 Media
        //   根本起不来(state 恒为 Ended、vout=0), 于是"画面全黑、没有画面"。
        //   ⇒ 播完后的跳转必须 Stop 掉那条死 input, 与上面那条路完全一致。
        // ★★★ 2026-12-16(issue #185): 同上 —— Stop 走后台 + 超时。这正是卡死现场
        //   ("卡顿自愈: 重建 input(第 1 次)"): 软解 HEVC 占满 picture_pool 后 input 线程出不来,
        //   原来那行同步 Stop 直接把 UI 线程钉在 `vlc_join` 上, 只能强杀进程。
        if (!await StopPlayerGuardedAsync(stallRecovery ? "卡顿自愈重建" : "重建 input(远端流)"))
        {
            _resumeAfterSwitchMs = 0;
            _resumeByStartTime = false;
            _resumeIsSeekTarget = false;
            ShowFail(PlayerKernelHungText);
            return;
        }
        if (_closing) return;
        // ★ 2026-11-05: 重建时把目标交给 **Media 的 :start-time** —— 让解复用器在 open
        //   阶段直接定位, 而不是"从 0 起播后再设一次 Time"。实测(探针 bd-probe-seekmode):
        //   起播即落在目标附近(偏差 ~1.8s)且位置持续推进, 比"Playing 里的二次 seek"稳,
        //   后者在 input 尚未稳定的窗口里设 Time 会再次落回开头 —— 正是用户报的"回到 8 秒"。
        // ★ 2026-11-20: startTimeLocate=false 时**不传** :start-time, 让 input 正常起播,
        //   起播后由 Playing 事件里的 `_mp.Time = resumeTarget` 完成定位(见 Fields 里
        //   _startTimeRebuildRetried 的说明)。
        if (!PlayMedia(BuildMedia(urlForRebuild, audioForRebuild,
                startTimeLocate ? targetMs : 0)))
        {
            _resumeAfterSwitchMs = 0;
            _resumeByStartTime = false;
            _resumeIsSeekTarget = false;
            WriteLibVLCDebug("[Seek] 重建后 play() 未被接受(远端流)\n");
            // 起播没被接受 ⇒ 屏幕上不会有画面。此时必须把"重播"入口还回去,
            // 否则用户面对的是"遮罩收掉了但什么都没有"(这正是本次要修的那个症状)。
            // ★ 卡顿自愈发起的重建: 退回"已播完"是误导(用户会以为片子看完了),
            //   应该给出可重试的失败态。
            if (stallRecovery) ShowFail("网络卡顿，自动重连失败，请检查网络后重试");
            else if (retryOnFailure) ShowFail("播放中断，请点击重试");
            else RestoreEndedOverlay();
        }
    }

    /// <summary>
    /// 重建一条全新 input 并跳到 <paramref name="targetMs" />(唯一入口, 闸门在这里)。
    ///
    /// ★★★ 2026-12-16(issue #185"高核数 CPU 软解 HEVC 触发 picture_pool_Wait 死锁, 卡顿自愈
    ///   在 UI 线程同步 Stop() 导致程序永久卡死"): 本方法原来就地调用 `_mp.Stop()`,
    ///   于是只要那条 input 自己卡死(软解把画面池占满), `vlc_join` 就永不返回,
    ///   而它又跑在 WPF UI 线程上 —— 整个窗口冻死, 只能强杀进程。
    ///   现在: ① 主体改成 async, Stop 走 <see cref="StopPlayerGuardedAsync"/> 在后台等并有超时;
    ///        ② 只允许一条重建在跑(Stop 那一秒里窗口是活的, 心跳/遮罩回退可能再叫一次);
    ///        ③ 内核已判定无响应时直接给失败态, 不再无畏地再挂一条后台线程。
    /// </summary>
    private async Task RebuildMediaAndSeek(long targetMs, bool stallRecovery = false,
        string loadingText = "正在跳转…", bool retryOnFailure = false,
        bool startTimeLocate = true)
    {
        if (_closing) return;

        // 内核已经跑死(上一次 Stop 超时): 重建救不回来 —— 只有关掉窗口重开才会 new 一个 MediaPlayer。
        if (!_stopGuard.CanRebuild)
        {
            WriteLibVLCDebug("[Seek] 播放器内核无响应, 跳过重建\n");
            ShowFail(PlayerKernelHungText);
            return;
        }

        if (_rebuildInFlight)
        {
            // 丢一次重建是安全的: 遮罩还盖着, 卡顿自愈/seek 看门狗下一拍会重新判断。
            WriteLibVLCDebug($"[Seek] 上一次重建尚未结束, 忽略这次(target={targetMs}ms stall={stallRecovery})\n");
            return;
        }

        _rebuildInFlight = true;
        try
        {
            await RebuildMediaAndSeekCore(targetMs, stallRecovery, loadingText,
                retryOnFailure, startTimeLocate);
        }
        finally
        {
            _rebuildInFlight = false;
        }
    }

    /// <summary>
    /// 重建失败时把"已播完"那套界面状态还回去 —— 让用户还能看到重播按钮并重试。
    ///
    /// ★ 2026-11-05: 这是"播完点进度条"那条路的**兜底**。正常情况下重建成功,
    ///   画面回来、重播页收起; 但若地址失效/播放没被接受, 就会出现
    ///   "遮罩没了、按钮也没了、什么都没有" —— 与用户报的症状一模一样。
    ///   ⇒ 失败时宁可退回"已播完"态(有按钮可点), 也不要留一个死界面。
    /// </summary>
    private void RestoreEndedOverlay()
    {
        if (_closing) return;
        _ended = true;
        // ★ 自动连播(2026-11-19): 退回"已播完"态时收起倒计时胶囊。
        //   倒计时那块在用户拖进度条时已经被 CancelAutoPlayCountdown 收了状态,
        //   但胶囊可见性还停在倒计时态 —— 不切回来的话用户会看到「0 秒后自动播放」。
        //   播完页本身仍然显示(ShowEndPage 内部保证), 内容与上次一致, 不必重排网格。
        ShowEndNormalState();
        // 播完页的遮罩是半透明的, 底下是 EOF 黑层 —— 那层黑此刻正好盖住被拆掉的
        // vout 露出的白底, 所以不用额外处理。
        // ★ 闸要放开: 退回"已播完"态是让用户**再试一次**, 不能把他锁在"点进度条没反应"里。
        _seekAfterEndedGuard = false;
        // 任何残留遮罩都收掉: 若停在"正在跳转…", 它会在半透明的已播完遮罩后面继续转圈。
        HideLoading();
        WriteLibVLCDebug("[Seek] 重建失败 → 退回「已播完」态(保留重播入口)\n");
    }

    /// <summary>
    /// 进度条值变化。
    ///
    /// ★ 2026-11-20 起"按下/拖动/松手"由 PlayerWindow.Controls.cs 全权接管
    ///   (见 OnProgressSliderPreviewMouseDown / FinishProgressScrub), 本处理器只剩两个职责:
    ///     ① 拖动期间**一个 seek 都不发**(拖动中反复 seek 会打断解复用器 → 无限缓冲);
    ///     ② 非拖动的程序化改动(心跳回写 / seek 钉值)不碰气泡。
    ///   ★ 正常操作下它**不会再**触发跳转 —— 拖动写 Value 走的是 _updatingSlider 闸门,
    ///     松手那次 seek 由 FinishProgressScrub 显式发出。这里保留兜底: 若哪天有别的路径
    ///     直接改 Value(键盘/脚本), 行为与旧版一致(直接跳)。
    /// </summary>
    private void OnProgressValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // ★ 底部进度线(控制栏收起时)必须放在所有 early return **之前**:
        //   心跳回写时 _updatingSlider=True, 下面会直接 return; 但那一刻 Value 已经变了,
        //   这条线要跟着走, 否则控制栏收起后进度会停在旧位置。
        //   animate:true = 正常播放的一个心跳步进做 500ms 匀速补间; 跳转/暂停/隐藏会自动瞬切。
        UpdateMiniProgressFill(e.NewValue, animate: true);
        if (_closing || _mp == null || _updatingSlider) return;

        // 拖动中: 只更新气泡, 不发 seek。气泡通常已由 TrackProgressFromPointer 更新过,
        // 这里补一次是为了"拖动中别的地方改了 Value"这类边界不至于没有反馈。
        if (_isSeeking)
        {
            if (_progressDragMoved) UpdateProgressDragHint(e.NewValue);
            return;
        }

        // ★ 非拖动的程序化回写(心跳/seek 钉值)不该赶走悬停气泡: 悬停时气泡显示的是
        //   **鼠标位置**的时间, 跟播放进度无关; 而且此时气泡如果是悬停亮起的,
        //   这里若把它藏掉, 用户会发现气泡"自己灭了"。程序化改动不碰气泡。
        if (_mp.Length <= 0) return;

        // 用 Time(毫秒) 而不是 Position(0~1 的浮点): 位置量本身就是毫秒,
        // 少一层换算, 短视频(6 秒时 0.001 只代表 6ms)上也不会被"变化太小"的过滤挡掉。
        var targetMs = (long)Math.Round(e.NewValue / 1000.0 * _mp.Length);
        // ★ 这里读 _lastKnownMs 而不是 _mp.Time: seek 受理后 _mp.Time 已经是**目标值**,
        //   用它判"已在附近"等于永远成立, 同一次点击的第二条 seek 就挡不住。
        var currentMs = _lastKnownMs > 0 ? _lastKnownMs : _mp.Time;
        if (Math.Abs(currentMs - targetMs) < 250) return; // 已经在目标附近, 不必发跳转
        SeekTo(targetMs);
    }

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        var epoch = _mediaEpoch;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || epoch != _mediaEpoch) return;
            // 只接受合法时长: 过渡期(重建/停止)可能报 0, 覆盖掉接口给的 timelength 后,
            // EOF 判定会失去"片尾"基准, 把假 EOF 误判成播完。
            if (e.Length <= 0) return;
            _totalMs = e.Length;
            UpdateTotalDurationText();
            // 总时长变了 ⇒ 章节刻度的比例要重算(2026-11-21)。真实流长常与接口给的
            // timelength 差几毫秒到几秒, 刻度必须按**同一个** total 画才不会与气泡/进度条错位。
            RenderChapterMarks();
            // 视频加载完成、真实时长已知: 若光标正停在进度条上, 立刻按新时长重画气泡+缩略图。
            // 否则"加载中就把指针放到进度条"的情形会停在旧的/空的状态, 要再动一下鼠标才恢复。
            RefreshProgressHintAtPointerIfHovering();
        }));
    }

    /// <summary>上一次 TimeChanged 的位置(遮罩安全网用来判"位置真的在推进")。-1 = 还没收到。</summary>
    private long _lastLoadingRevealMs = -1;

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        // ★ 2026-11-19: 旧 input 的时间戳不能在换片后才派发到 UI —— 否则会把新片的
        //   _lastKnownMs 改成上一条的位置, 续播/EOF 判定全部跟着错。
        var epoch = _mediaEpoch;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || epoch != _mediaEpoch) return;
            // 记下最后已知位置: EOF 之后 _mp.Time 会归零(那条 input 已结束),
            // "提前结束自救"只能靠这里留底
            //
            // ★ 只收**合法值**: libvlc 在 input 重建 / 分段 seek 途中会报出 -1 或
            //   超大值(实测读到 18446744073709551 —— ulong 溢出), 一旦写进 _lastKnownMs,
            //   依赖它的分段跳/看门狗就会算出一个荒谬的目标(2026-10-17 修 seek 时踩到)。
            if (e.Time >= 0 && e.Time < 24L * 3600 * 1000)
                _lastKnownMs = e.Time;
            // ★ EOF 黑层: 能收到时间推进 = 视频正在出帧, 这一刻撤掉最准。
            //   不能只靠 Playing 事件 —— 进全屏时视频本来就在播, Playing 不会再来一次。
            RestoreVideoAreaBackground();
            // ★★ 2026-10-31 遮罩安全网(修"打开长视频黑屏"的兜底):
            //   "正在跳转…""正在缓冲视频…"这类遮罩**只由 Playing 事件收掉**。万一那次
            //   play() 没被接受(或被 LibVLC 直接忽略), Playing 永远不来, 遮罩就一直盖着
            //   画面 —— 用户看到的就是"黑屏"(其实背后可能已经在播)。
            //   这里加一道客观判据: **位置真的在推进**(连续两次 TimeChanged 且值在涨)说明
            //   画面已经在出帧, 遮罩没有存在意义, 强制收起。
            //   ★ 只收"跳转/缓冲"这一类, 不动"正在切换清晰度""正在获取播放地址" ——
            //     那些是加载链自己的生命周期(见 HideBufferingIfShown 的同款约定)。
            if (e.Time >= 0 && e.Time != _lastLoadingRevealMs)
            {
                if (_lastLoadingRevealMs >= 0 && e.Time > _lastLoadingRevealMs &&
                    LoadingOverlay != null && LoadingOverlay.Visibility == Visibility.Visible &&
                    LoadingText != null &&
                    (IsStallOverlayText(LoadingText.Text) ||
                     LoadingText.Text.StartsWith("正在跳转", StringComparison.Ordinal)))
                {
                    HideLoading();
                }
                _lastLoadingRevealMs = e.Time;
            }
            // ★ 这里**不**调 UpdateProgressUi —— 进度条与跳转看门狗的唯一心跳是 _progressTimer。
            //   曾经这里也在调, 于是进度 UI 有两个时钟: 等待期定时器 100ms 一跳, 而 TimeChanged
            //   会在两跳之间插进来。这不只是重复干活 —— 看门狗判"落地但偏早"要求
            //   **连续两次心跳**都成立(见 UpdateProgressUi), 那道闸的用意是挡掉 input 重启
            //   那一瞬的过渡位置; 双时钟会把"两次采样"压到 1ms 内, 过渡值照样骗过它,
            //   后果是 seek 静音提前解除、缓冲提示提前消失(画面没回来声音先到)。
            //   定时器全程在跑(构造里 Start, 等待期 100ms / 平时 500ms), 少这一个调用不丢刷新。
            // ★★★ 2026-11-21: 弹幕时钟的校准放在这里, 不再放在 DispatchDanmaku 里 ——
            //   那个方法第一句就是 `if (!_danmakuOn ...) return;`, 关掉弹幕之后时钟永远
            //   得不到校准、停在 0; 字幕曾经借这个时钟取时间, 于是"关弹幕看网课"就表现为
            //   字幕一直停在第一句(见 RefreshSubtitleNow 的说明)。
            //   校准只取决于"媒体时间推进", 与弹幕开关无关, 所以在 TimeChanged 里无条件做。
            //   ★ 用事件自带的 e.Time 而不是再读一次 _mp.Time: 同一个值, 少一次原生读取。
            if (e.Time >= 0 && e.Time < 24L * 3600 * 1000)
                CalibrateDanmakuClock(e.Time / 1000.0);

            DispatchDanmaku();
            // 字幕同样要在这对齐一次(2026-11-15): 心跳是 100ms 粒度, seek 后靠 TimeChanged
            // 立即把字幕切到新位置 —— 否则拖完进度条字幕还会挂在旧画面上最多 100ms。
            RefreshSubtitleNow();
            MaybeSyncProgress();
        }));
    }

    /// <summary>
    /// 播放中周期上报进度到云端历史。
    /// 节流逻辑全部在 HistorySyncService 里, 这里只是"到点就报"。
    /// 两个额外的守卫:
    ///   - 只在真正处于播放态时上报(暂停/拖动时不报, 避免上报错误的中间进度);
    ///   - 拖动进度条期间(_isSeeking)跳过, 松手后下一次心跳自然会带上新位置。
    /// 整个调用是 fire-and-forget: 上报失败绝不能影响播放。
    /// </summary>
    private void MaybeSyncProgress()
    {
        if (_closing || _mp == null) return;
        if (!_mp.IsPlaying || _isSeeking) return;
        // ★★★ 2026-11-19(issue #93 "播放记录对不上"): seek 刚发出时 LibVLC 会把 Time
        //   立刻改成**目标值**(受理回执), 但它并不代表画面真的到了那里。把这个值写进
        //   本机/云端记录, 就得到一条"用户从没看过"的进度; 下次打开又从坏位置续播,
        //   形成"每次打开都提示已播完"的循环。等待确认期间一律不落库。
        if (_pendingSeekMs >= 0 || Environment.TickCount64 < _seekGraceUntil) return;
        if (_aid <= 0 || _currentCid <= 0) return;

        var progressSec = _mp.Time / 1000;
        // 本机进度: 比云端 15 秒上报更细, 关闭/崩溃后也能续播。
        Svc.PlaybackProgress.MaybeSave(_currentBvid, _currentCid, _mp.Time, _mp.Length,
            _isLive, _isLocalPlayback);

        // ShouldReport 内部已含"未登录不上报"的语义(ReportHistoryAsync 会静默跳过),
        // 这里先做一次本地判断, 避免无意义地起 Task。
        if (!Svc.HistorySync.ShouldReport(_aid, _currentCid, progressSec)) return;

        _ = Svc.HistorySync.ReportAsync(_aid, _currentCid, progressSec);
    }

    private void UpdateTotalDurationText()
    {
        if (_closing || _totalMs <= 0) return;
        TimeText.Text = $"00:00 / {FormatClock(TimeSpan.FromMilliseconds(_totalMs))}";
    }

    /// <summary>
    /// 播放结束。LibVLC 官方警告: 绝不能在其事件回调线程里直接调 Stop()(必死锁),
    /// 必须异步派发到 UI 线程执行, 且 Stop 包 try/catch(状态竞争时可能抛异常)
    /// </summary>
    /// <summary>
    /// 播完了。**刻意不调用 `_mp.Stop()`**:
    /// Stop 会把视频输出整个拆掉, 那个 HWND 就成一块没有内容的空白面 —— 浅色界面下看着
    /// 就是"整块全白"(用户报的就是这个)。停在那里不动、上面盖一层遮罩, 既挡住空白,
    /// 又能顺手给出"重播"入口; 下次播放走 RestartFromBeginningAsync 把时间归零。
    ///
    /// LibVLC 官方警告: 绝不能在其事件回调线程里直接操作播放器(必死锁), 所以这里依旧
    /// 异步派发到 UI 线程。
    /// </summary>
    private void OnEndReached(object? sender, EventArgs e)
    {
        // ★ 2026-11-19(issue #88 的"偶现"): 事件在 LibVLC 线程触发, 派发到 UI 时可能已经换片。
        //   记下触发那一刻的 Media 代次, 派发体里比对不上就直接丢弃 —— 旧 input 的 EOF
        //   绝不能把刚起来的新片盖成「已播完」。
        var epoch = _mediaEpoch;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || epoch != _mediaEpoch) return;
            HandleEndReached();
        }));
    }

    private void HandleEndReached()
    {
        // 已经在「已播完」态: 重复的 EOF 事件(同一条 input 可能补发)不再处理,
        // 否则会在重播页上又触发一次重建/续播。
        if (_ended) return;

        // ★★★ 2026-12-03(issue #146「看直播时明明没播完却弹出已播完」):
        //   直播的 EndReached 不是"播完了" —— B 站直播是长时间 FLV 长连接, 断流 /
        //   CDN 节点轮换 / 转播切源都会让 libvlc 发一次 EOF, 而这一场其实还在继续。
        //   这条分支只做自动重连, 永远不进下面的「已播完」路径。
        if (_isLive)
        {
            HandleLiveEndReached();
            return;
        }

        // ★★★ 2026-11-20: `:start-time` 重建"起播了却没定位"的兜底。
        //
        //   现象(用户报"长视频拖进度条回到开头, 时好时坏"): 重建后画面起来了,
        //   但位置**始终停在 0 附近**, 紧接着 EOF。libvlc 原生日志是
        //   `stream 0 ... partial file` —— 解复用器没能在 open 阶段定位到目标。
        //   实测(见 .probes/bd-probe-vlcseek): 换过 host 的 fMP4 流上,
        //   mirroraliov / estgoss 的成功率是 **0/5**, 而 mirrorali / mirrorhw /
        //   mirrorbd 是 5/5。当次选到哪条线路, 决定了这次拖进度条灵不灵 ——
        //   这正是"时好时坏"的来源。
        //
        //   救法: 同一条路再走一次只会同样失败, 所以换成"**正常起播 + 设 Time**"
        //   (实测该路径在上述失败线路上能成功)。预算只给一次, 防死循环。
        if (StartTimeLocatePolicy.ShouldRetryWithoutStartTime(
                rebuiltViaStartTime: _rebuiltViaStartTime,
                alreadyRetried: _startTimeRebuildRetried,
                lastSeekTargetMs: _lastSeekTargetMs,
                lastKnownMs: _lastKnownMs,
                isLive: _isLive,
                isLocal: _isLocalPlayback,
                hasSource: !string.IsNullOrEmpty(_lastPlayUrl)))
        {
            _startTimeRebuildRetried = true;
            WriteLibVLCDebug(
                $"[EndReached] :start-time 定位没生效(pos={_lastKnownMs}ms " +
                $"target={_lastSeekTargetMs}ms) → 改用「正常起播 + 设 Time」重试\n");
            _ended = false;
            ShowLoading("正在跳转…");
            ClearSeekWatchdog(hideBuffering: false);
            _ = RebuildMediaAndSeek(_lastSeekTargetMs, startTimeLocate: false);
            return;
        }

        // ---- 提前结束(假 EOF)的处置 ----
        // 远端流可能在离结尾还很远时 EOF(网络截断 / 服务端只给到某一段 / seek 甩到流尾),
        // 这类事件绝不能当成"播完了"。具体走哪条路交给 PlaybackEndPolicy:
        //   · 位置真的在片尾 / 时长未知 → Finished;
        //   · 有未落地的 seek → 重建到目标(只给一次预算);
        //   · 普通提前 EOF → 从最后已知位置续播(最多 3 次, 防止无限重建);
        //   · 都接不上 → 兜底从头起播一次; 仍失败 → 失败重试态。
        //   (直播在上面就已经单独分流走了, 不会走到这里。)
        // 以前这里直接按"有没有独立音轨"决定救不救, 单文件源(durl/合流)会被漏掉,
        // 而且预算用完后一律显示「已播完」—— 那正是 issue #88/#93 的主要症状。
        //
        // 长度基准仍用 **_mp.Length**(LibVLC 实际解封装出的时长), 而不是接口 timelength:
        // 后者常比流长几秒, 按它判断会把"正常播完"误判成提前结束, 触发一次无谓回跳。
        var effectiveTotalMs = _mp.Length > 0 ? _mp.Length : _totalMs;
        var seekAgeMs = _seekIssuedAt >= 0
            ? Environment.TickCount64 - _seekIssuedAt
            : long.MaxValue;
        var seekLooksUnlanded = _lastSeekTargetMs >= 0 &&
                                seekAgeMs <= SeekEofRecoverWindowMs &&
                                Math.Abs(_lastKnownMs - _lastSeekTargetMs) > SeekEofRecoverMinMissMs;
        // ★★★ 2026-11-19(issue #88 / #93): 到底是不是"播完了"由 PlaybackEndPolicy 统一裁决。
        //   核心约束: **位置还在中间时绝不返回 Finished** —— 以前"重建预算用完"就直接
        //   显示已播完, 正是用户报的"拖动进度条/从历史打开长视频后直接显示已播完"。
        var canResumeFromPosition = !_isLive &&
                                    _lastKnownMs > 0 &&
                                    _lastKnownMs - _lastEofResumeMs >= EofResumeMinAdvanceMs &&
                                    !string.IsNullOrEmpty(_lastPlayUrl);
        var action = PlaybackEndPolicy.Decide(
            posMs: _lastKnownMs,
            durationMs: effectiveTotalMs,
            isLive: _isLive,
            seekPending: _pendingSeekMs >= 0,
            seekLooksUnlanded: seekLooksUnlanded,
            seekRebuildTried: _eofSeekRebuildTried,
            canResume: canResumeFromPosition,
            resumeCount: _eofResumeCount,
            resumeMax: EofResumeMax,
            restartFromStartTried: _eofFallbackToStartTried,
            hasPlayableSource: !string.IsNullOrEmpty(_lastPlayUrl),
            liveReconnectCount: _liveReconnectAttempts,
            liveReconnectMax: LiveReconnectMaxAttempts);

        WriteLibVLCDebug(
            $"[EndReached] action={action} pos={_lastKnownMs}ms length={effectiveTotalMs}ms " +
            $"pending={_pendingSeekMs} target={_lastSeekTargetMs} unlanded={seekLooksUnlanded} " +
            $"resume={_eofResumeCount}/{EofResumeMax} fallback={_eofFallbackToStartTried}\n");

        switch (action)
        {
            case PlaybackEndAction.ReconnectLive:
            {
                // 防御性分支: 正常路径已在 HandleEndReached 顶部按 _isLive 分流。
                _ = ReconnectLiveAsync();
                return;
            }

            case PlaybackEndAction.RebuildSeek:
            {
                var target = _pendingSeekMs >= 0 ? _pendingSeekMs : _lastSeekTargetMs;
                _ended = false;
                _eofSeekRebuildTried = true;
                WriteLibVLCDebug(
                    $"[EndReached] 疑似远跳假EOF(target={target}ms time={_lastKnownMs}ms " +
                    $"pending={_pendingSeekMs}) → 重建 Media 续跳\n");
                // ★ 先换文案再清看门狗并保持遮罩可见: 避免淡出/淡入造成闪屏。
                ShowLoading("正在跳转…");
                ClearSeekWatchdog(hideBuffering: false);
                _ = RebuildMediaAndSeek(target);
                return;
            }

            case PlaybackEndAction.ResumeFromPosition:
            {
                _eofResumeCount++;
                _lastEofResumeMs = _lastKnownMs;
                var resume = _lastKnownMs;
                WriteLibVLCDebug(
                    $"[EndReached] 提前 EOF → 从 {resume}ms 续播(第{_eofResumeCount}次)\n");
                ShowLoading("正在继续播放…");
                // 起播后由 Playing 事件恢复到断点(见 _resumeAfterSwitchMs 那套机制)
                _resumeAfterSwitchMs = resume;
                _resumeByStartTime = false;
                // ★★★ 必须先 Stop: EOF 后那条 input 停在 ENDED, 直接 play() 会被忽略
                //   (与 RebuildMediaAndSeek 同一条 LibVLC 规则) —— 否则自救只是白转圈。
                try { _mp.Stop(); } catch { }
                // ★ 2026-11-14(issue #81): 聆听态只能续音轨。原来无条件用
                //   BuildMedia(_lastPlayUrl, _lastAudioUrl) —— 在聆听态下会把"视频+音轨"
                //   整个塞回来(画面突然复活、还多拉一路视频流)。与 EnterListenMode /
                //   RebuildMediaAndSeek 的约定保持一致。
                try
                {
                    if (_isListenMode && !string.IsNullOrEmpty(_listenAudioUrl))
                        PlayMedia(BuildMedia(_listenAudioUrl!, null));
                    else
                        PlayMedia(BuildMedia(_lastPlayUrl!, _lastAudioUrl));
                }
                catch { }
                return;
            }

            case PlaybackEndAction.RestartFromStart:
            {
                _eofFallbackToStartTried = true;
                _ended = false;
                WriteLibVLCDebug("[EndReached] 续播/重建都接不上 → 兜底从头起播\n");
                Svc.Toast.Show("无法从上次位置继续播放，已从头开始");
                ClearSeekWatchdog(hideBuffering: false);
                _ = RebuildMediaAndSeek(0, loadingText: "正在重新播放…", retryOnFailure: true);
                return;
            }

            case PlaybackEndAction.Fail:
            {
                _ended = false;
                CancelAutoPlayCountdown();
                ClearSeekWatchdog(hideBuffering: false);
                RestoreVolumeAfterSeek();
                HideLoading();
                WriteLibVLCDebug("[EndReached] 提前结束且无法自救 → 失败重试态(不显示已播完)\n");
                // 先把真实位置落库: 点「重试」/下次打开能从断点接上, 而不是从头。
                if (_lastKnownMs > 0 && !_isLive && !_isLocalPlayback)
                    Svc.PlaybackProgress.SaveNow(_currentBvid, _currentCid,
                        _lastKnownMs, effectiveTotalMs, false, false);
                ShowFail("播放中断，请点击重试");
                return;
            }
        }

        // ================= 真的播完了 =================
        _ended = true;
        RestoreVolumeAfterSeek();   // 播完若还挂在 seek 静音里, 立刻恢复(重播/下一条别哑)
        // ★ 收掉所有残留遮罩: 以前只收"正在缓冲…", 若停在"正在跳转…"就会在
        //   半透明的「已播完」后面继续转圈(issue #88 截图)。
        HideLoading();
        EndStallWatch();
        // ★ 把手势层切成不透明黑(2026-10-01, 用户报"浅色全屏全白/深色一层阴影遮罩"):
        //   EOF 后 vout 被拆掉, 视频 HWND 露出**默认白底** —— 它在所有 WPF 元素之上
        //   (airspace), RootGrid 切黑盖不住它。表现就是: 浅色主题全屏一块纯白;
        //   深色主题上半透明的"重播"遮罩(#CC000000)盖在白底上 = "一层阴影遮罩"。
        //   手势层在覆盖窗口(VideoView.Content)里, 位于 HWND **之上**, 切黑才真的盖得住。
        //   ★ 2026-11-03: 这是**唯一**还压黑手势层的路径。resize/最大化/全屏的白闪已改为
        //     在原生宿主窗口上根治(见 VideoBackdropInterop.EnsureLetterboxVideoHost), 不再压黑布。
        //     所以这里只需记一个 `_eofBlackActive`, 起播时由 RestoreVideoAreaBackground() 撤掉。
        WriteLibVLCDebug(
            $"[EndReached] 压黑手势层 time={_lastKnownMs} bgBefore={DescribeVideoAreaBg()}\n");
        VideoAreaRoot.Background = Brushes.Black;
        _eofBlackActive = true;
        // 播完了: 跳转看门狗必须收掉 —— 它在外面的条件是 !_ended, 留着 _pendingSeekMs >= 0
        // 会让卡顿检测被永久跳过(那个判断里也有 _pendingSeekMs >= 0), 之后重播的卡顿就不再提示了。
        _pendingSeekMs = -1;
        _seekObservedMs = -1;
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickIdle;
        // 字幕必须藏: 播完页下面还挂着最后一行字幕, 起重播后又会闪出旧文本
        HideSubtitleLayer();
        // 播完页(2026-12-05): 统一入口 —— 顺带收控制栏、恢复光标、按片源类型切完整/简易态。
        ShowEndPage();
        // 进度条钉在满格 + 时间显示成总时长, 否则 Position 可能报 0, 看起来像"回到开头了"
        UpdateProgressUi();
        UpdatePlayButton();

        // 播到结尾也算一次"自然的段落结束", 把进度补报到云端(下次能从结尾续上)。
        // 注意不能用 _mp.Time —— EOF 之后它已经归零, 会把云端进度错误地报成 0;
        // 用 TimeChanged 留底的 _lastKnownMs 才是真实看完的位置。
        // ★ 本机记录在看完时删除: 下次打开这条视频应该从头开始, 而不是一进去就播完。
        Svc.PlaybackProgress.MarkCompleted(_currentBvid, _currentCid);
        if (_aid > 0 && _currentCid > 0)
            _ = Svc.HistorySync.ReportNowAsync(_aid, _currentCid, _lastKnownMs / 1000);

        // ★ 自动连播(2026-11-19): 有下一条就起 5 秒倒计时, 没有就保持「已播完 + 重播」。
        //   放在最后: 上面那条 MarkCompleted / 历史补报说的是**这一条**播完了, 必须先落库,
        //   否则换片之后这些状态就跟着新视频走了。
        TryStartAutoPlayCountdown();
    }

}
