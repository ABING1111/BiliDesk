using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.Services.Playback;
using BiliDesk.Views.Controls;

namespace BiliDesk.Views;

public partial class PlayerWindow
{
    // ------------------------------------------------------------ libmpv 播放引擎

    /// <summary>本窗口唯一的 libmpv 引擎（替代 LibVLCSharp 的 MediaPlayer）。宿主 HWND 建好后惰性创建。</summary>
    private MpvPlayerEngine? _mpv;

    /// <summary>本轮引擎创建失败（如 libmpv-2.dll 缺失）：本轮内不再反复重试；下次 PlayMedia 会复位重试。</summary>
    private bool _mpvCreationFailed;

    /// <summary>最近一次引擎创建失败的异常摘要（用于失败遮罩给出可操作的提示）。</summary>
    private string? _mpvInitError;

    /// <summary>宿主窗口尚未就绪时先挂起的起播请求；窗口 Loaded 后兑现。</summary>
    private MpvPlaybackRequest? _pendingPlay;

    /// <summary>是否已在 <see cref="PlayerRuntime"/> 登记本窗口（构造末尾登记、OnClosed 注销）。</summary>
    private bool _runtimeRegistered;

    private enum PlayerEngineState
    {
        None,
        Opening,
        Buffering,
        Playing,
        Paused,
        Ended,
        Error,
    }

    /// <summary>
    /// 一次起播请求：媒体源 + 起始秒（仅远端流）+ 可选 Referer（直播用）。
    /// 取代 LibVLC 的 <c>Media</c>（构造即绑定引擎与一堆 VLC 专属选项）。
    /// </summary>
    private sealed record MpvPlaybackRequest(MpvMediaSource Source, double StartSeconds = 0, string? Referrer = null,
        IReadOnlyDictionary<string, string>? ExtraOptions = null);

    // ---------- 快照读取器（供 26 个 partial 的播放逻辑使用；全部基于 MpvPlayerEngine.Snapshot）

    private MpvPlaybackSnapshot? EngineSnapshot
    {
        get
        {
            var e = _mpv;
            if (e == null) return null;
            try { return e.Snapshot; }
            catch { return null; }
        }
    }

    /// <summary>播放位置(毫秒)：不可用返回 -1。赋值为绝对跳转（精确到帧）。</summary>
    private long EngineTimeMs
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null || double.IsNaN(s.TimePos) || double.IsInfinity(s.TimePos)) return -1;
            return (long)Math.Round(s.TimePos * 1000.0);
        }
        set
        {
            var e = _mpv;
            if (e == null || value < 0) return;
            try { e.Seek(value / 1000.0, exact: true); } catch { }
        }
    }

    /// <summary>总时长(毫秒)：未知/直播返回 0。</summary>
    private long EngineLengthMs
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null) return 0;
            var d = s.Duration;
            return double.IsFinite(d) && d > 0 ? (long)Math.Round(d * 1000.0) : 0;
        }
    }

    /// <summary>
    /// 是否真的在出帧/出声（对应旧 <c>MediaPlayer.IsPlaying</c>）。
    /// mpv 的 <c>core-idle</c> 在暂停、缓冲等待、seek 重配与空闲时都为 true，正好等价于 LibVLC
    /// 的 "只有 Playing 才算"。文件未加载/已结束同样为 false。
    /// </summary>
    private bool EngineIsPlaying
    {
        get
        {
            var s = EngineSnapshot;
            return s != null && s.FileLoaded && !s.FileEnded && !s.Paused && !s.CoreIdle && !s.EofReached;
        }
    }

    /// <summary>播放速率（对应旧 <c>MediaPlayer.Rate</c>；未知按 1.0）。</summary>
    private float EngineRate
    {
        get
        {
            var r = EngineSnapshot?.Speed ?? 1.0;
            return (float)(double.IsFinite(r) && r > 0 ? r : 1.0);
        }
    }

    private void SetEngineRate(double rate)
    {
        try { _mpv?.SetSpeed(rate); } catch { }
    }

    /// <summary>
    /// 音量 0-100；有音频链路时返回当前值，没有音频输出/音轨时返回 -1
    /// （沿用旧 LibVLC "aout 未就绪读回 -1" 的判据，AudioOutagePolicy 依赖它）。
    /// </summary>
    private int EngineVolume
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null) return -1;
            if (string.IsNullOrEmpty(s.CurrentAo) && string.IsNullOrEmpty(s.AudioCodec)) return -1;
            return (int)Math.Round(s.Volume);
        }
        set
        {
            try { _mpv?.SetVolume(Math.Clamp(value, 0, 100)); } catch { }
        }
    }

    private bool EngineMute
    {
        get => EngineSnapshot?.Mute ?? false;
        set
        {
            try { _mpv?.SetMute(value); } catch { }
        }
    }

    /// <summary>
    /// 音轨数（兼容旧 LibVLC 口径：有真实音轨时 = 真实音轨数 + 1 个 Disable 项，纯视频为 0）。
    /// AudioOutagePolicy 的 "trackCount &gt; 1 且未选中" 判据按这个口径写的，别改成纯真实数。
    /// 只读事件线程缓存的快照，不调 mpv_get_property —— 加载期调原生接口会等核心锁、卡住 UI。
    /// </summary>
    private int EngineAudioTrackCount
    {
        get
        {
            var n = EngineSnapshot?.AudioTrackIds.Count ?? 0;
            return n <= 0 ? 0 : n + 1;
        }
    }

    /// <summary>当前选中的音频 track id（未选/禁用返回 -1）。读观察到的 aid 快照，不碰原生接口。</summary>
    private int EngineAudioTrack
    {
        get
        {
            var aid = EngineSnapshot?.AudioTrackId;
            if (string.IsNullOrWhiteSpace(aid) || string.Equals(aid, "no", StringComparison.OrdinalIgnoreCase))
                return -1;
            return int.TryParse(aid!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 0
                ? id : -1;
        }
    }

    /// <summary>可恢复音轨 ID 列表（含 -1 Disable 哨兵，供 AudioTrackSelection.Pick 使用）。</summary>
    private List<int> EngineAudioTrackIds()
    {
        var ids = new List<int> { AudioTrackSelection.DisableTrackId };
        if (EngineSnapshot?.AudioTrackIds is { } tracks)
            foreach (var id in tracks) ids.Add(id);
        return ids;
    }

    /// <summary>选音轨：id &lt; 0 表示禁用（aid=no）。异步保序下发，不再在 UI 同步回读 aid。</summary>
    private bool EngineSetAudioTrack(int id)
    {
        var e = _mpv;
        if (e == null) return false;
        try
        {
            var wire = id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture);
            return e.SetAudioTrack(wire) >= 0;
        }
        catch { return false; }
    }

    private PlayerEngineState EngineState
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null) return _mpvCreationFailed ? PlayerEngineState.Error : PlayerEngineState.None;
            if (s.FileEnded)
                return s.EndReason == MpvEndReason.Error ? PlayerEngineState.Error : PlayerEngineState.Ended;
            if (!s.FileLoaded) return PlayerEngineState.Opening;
            if (s.Paused) return PlayerEngineState.Paused;
            if (s.EofReached) return PlayerEngineState.Ended;
            if (s.PausedForCache || s.CoreIdle) return PlayerEngineState.Buffering;
            return PlayerEngineState.Playing;
        }
    }

    private void EnginePlay()
    {
        try { _mpv?.Play(); } catch { }
    }

    private void EnginePause()
    {
        try { _mpv?.Pause(); } catch { }
    }

    private void EngineStop()
    {
        try { _mpv?.Stop(); } catch { }
    }

    // ---------- 引擎生命周期

    /// <summary>
    /// 宿主 HWND 就绪后创建引擎（只建一次）。窗口构造期 HwndHost 还没建窗口 ⇒ 返回 null，
    /// 调用方把起播请求挂起到 <see cref="_pendingPlay"/>，等 OnLoaded 再兑现。
    /// </summary>
    private MpvPlayerEngine? EnsureMpvEngine()
    {
        if (_mpv != null) return _mpv;
        if (_closing || _mpvCreationFailed) return null;

        var host = VideoView is MpvVideoView mv ? mv.HostHandle : IntPtr.Zero;
        if (host == IntPtr.Zero) return null;

        try
        {
            _mpvInitError = null;
            var engine = new MpvPlayerEngine(new MpvEngineConfig
            {
                WindowHandle = host,
                HardwareDecoding = true,
                HardwareDecodingMode = MpvOptionsBuilder.DefaultHwdec,
                Vo = MpvOptionsBuilder.VoGpuNext,
                Ao = "wasapi",
                LogLevel = "no",
            });
            _mpv = engine;
            HookMpvEvents(engine);
            engine.OperationFailed += msg =>
            {
                try { WritePlayerDebug(msg + "\n"); } catch { }
            };
            var failures = engine.OptionFailures;
            WritePlayerDebug(
                $"[mpv] engine initialized host=0x{host.ToInt64():X} optionFailures=[{string.Join("; ", failures)}]\n");
            // 构造期设过 _volumeCache；引擎此时才真正存在，补一次。
            engine.SetVolume(_volumeCache);
            engine.SetMute(false);
            ApplyVolumeNormalizationSetting(engine);
            return engine;
        }
        catch (Exception ex)
        {
            _mpvCreationFailed = true;
            _mpvInitError = ex is DllNotFoundException
                ? "缺少播放内核 libmpv-2.dll 或其依赖，请确认它与程序在同一目录后点击重试"
                : "播放内核初始化失败：" + ex.Message;
            WritePlayerDebug($"[mpv] engine init failed: {ex}\n");
            return null;
        }
    }

    /// <summary>引擎创建失败时的用户可读提示（供失败遮罩与挂起请求共用）。</summary>
    private string MpvInitFailText => _mpvInitError ?? "播放器初始化失败";

    /// <summary>把设置里的「音量均衡」应用到指定引擎(建引擎与改设置共用一条路径)。</summary>
    private void ApplyVolumeNormalizationSetting(MpvPlayerEngine engine)
    {
        try
        {
            var enabled = Svc.Settings.VolumeNormalization;
            var rc = engine.SetVolumeNormalization(enabled);
            WritePlayerDebug($"[Audio] volume-normalization={enabled} rc={rc}\n");
        }
        catch (Exception ex)
        {
            // 滤镜链异常只记日志, 不能反过来影响正常出声
            WritePlayerDebug($"[Audio] volume-normalization 切换异常: {ex.Message}\n");
        }
    }

    /// <summary>设置页「音量均衡」变更: 已打开的播放器立即切换滤镜, 不中断当前播放。</summary>
    private void OnVolumeNormalizationSettingChanged()
    {
        if (_closing || _mpv == null) return;
        ApplyVolumeNormalizationSetting(_mpv);
    }

    /// <summary>窗口加载完成时调用：建引擎并兑现加载前挂起的起播请求。</summary>
    private void InitMpvOnLoaded()
    {
        EnsureMpvEngine();
        var pending = _pendingPlay;
        if (pending == null) return;
        _pendingPlay = null;
        if (_closing) return;
        if (EnsureMpvEngine() == null)
        {
            if (_mpvCreationFailed) ShowFail(MpvInitFailText);
            return;
        }
        PlayMedia(pending);
    }

    /// <summary>Hook 引擎事件并映射到旧的播放逻辑（原 Ctor 里的 LibVLC 事件处理）。</summary>
    private void HookMpvEvents(MpvPlayerEngine engine)
    {
        engine.LogLine += line =>
        {
            try { WritePlayerDebug("[mpv] " + line + "\n"); } catch { }
        };
        engine.PlaybackRestart += () =>
        {
            var epoch = _mediaEpoch;
            try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnMpvPlaybackRestart(epoch))); } catch { }
        };
        engine.EndFile += info =>
        {
            var epoch = _mediaEpoch;
            try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnMpvEndFile(info, epoch))); } catch { }
        };
        engine.VideoReconfig += () =>
        {
            // 原生窗口操作统一回 UI 线程做：本回调跑在 mpv 事件线程上，绝不在跨线程这里
            // 直接找 HWND / 改窗口类背景（事件线程后续还要处理 Load/EndFile 等关键事件）。
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_closing) return;
                    try
                    {
                        var hwnd = FindVideoStaticWindow();
                        if (hwnd != IntPtr.Zero) VideoBackdropInterop.PaintClassBackgroundLetterbox(hwnd);
                    }
                    catch { }
                    RestoreVideoAreaBackground();
                    StartVideoBackdropFix();
                }));
            }
            catch { }
        };
        engine.SnapshotChanged += snap =>
        {
            try { OnMpvSnapshotChanged(snap); } catch { }
        };
    }

    // ---------- 快照 → 旧事件语义

    private long _mpvLastTimeDispatchTick;
    private long _mpvLastDispatchedMs = -1;
    private long _mpvLastDurationMs = -1;
    private bool _mpvPauseObserved;

    /// <summary>
    /// 上一次快照里"真的在出帧/出声"的口径(<see cref="SnapshotIsPlaying"/>)。
    ///
    /// 盯"快照口径的播放态"翻转, 而不是只在 paused=true 的上升沿刷新。
    /// 解除暂停时 mpv 的 PLAYBACK_RESTART 可能早于 pause / core-idle 属性在快照里翻转,
    /// <see cref="OnMpvPlaybackRestart"/> 当场读 EngineIsPlaying 会读到旧的 Paused=true
    /// ⇒ 按钮仍显示播放三角。不论事件与属性谁先到, 落定后都会再刷一次播放键。
    /// </summary>
    private bool _mpvPlayingObserved;

    /// <summary>与 <see cref="EngineIsPlaying"/> 同一判据的快照版本(事件线程用, 不反向读引擎)。</summary>
    private static bool SnapshotIsPlaying(MpvPlaybackSnapshot snap)
        => snap.FileLoaded && !snap.FileEnded && !snap.Paused && !snap.CoreIdle && !snap.EofReached;

    /// <summary>在引擎事件线程上运行：从快照变化里提取 暂停沿 / 播放态 / 时长变化 / 节流后的时间推进。</summary>
    private void OnMpvSnapshotChanged(MpvPlaybackSnapshot snap)
    {
        // 暂停沿（旧 LibVLC Paused 事件）。
        var paused = snap.Paused;
        if (paused && !_mpvPauseObserved)
        {
            var epoch = _mediaEpoch;
            try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnMpvPaused(epoch))); } catch { }
        }
        _mpvPauseObserved = paused;

        // 播放/暂停态翻转(上升沿与下降沿都算): 回 UI 线程刷新播放键/聆听键。
        var playing = SnapshotIsPlaying(snap);
        if (playing != _mpvPlayingObserved)
        {
            _mpvPlayingObserved = playing;
            var epoch = _mediaEpoch;
            try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnMpvPlayingStateChanged(playing, epoch))); } catch { }
        }

        // 时长变化（旧 LengthChanged）。
        if (double.IsFinite(snap.Duration) && snap.Duration > 0)
        {
            var durMs = (long)Math.Round(snap.Duration * 1000.0);
            if (durMs != _mpvLastDurationMs)
            {
                _mpvLastDurationMs = durMs;
                var epoch = _mediaEpoch;
                try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnMpvLengthChanged(durMs, epoch))); } catch { }
            }
        }

        // 时间推进（旧 TimeChanged）：约 5Hz 节流；seek/跨段跳变立即派发。
        if (double.IsFinite(snap.TimePos) && snap.TimePos >= 0 && !snap.FileEnded)
        {
            var ms = (long)Math.Round(snap.TimePos * 1000.0);
            var now = Environment.TickCount64;
            var jumped = _mpvLastDispatchedMs < 0 || Math.Abs(ms - _mpvLastDispatchedMs) > 800
                         || ms < _mpvLastDispatchedMs;
            if (jumped || now - _mpvLastTimeDispatchTick >= 180)
            {
                _mpvLastTimeDispatchTick = now;
                _mpvLastDispatchedMs = ms;
                var epoch = _mediaEpoch;
                try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnMpvTimeChanged(ms, epoch))); } catch { }
            }
        }
    }

    private void ResetMpvTimeTrackingForLoad()
    {
        _mpvLastTimeDispatchTick = 0;
        _mpvLastDispatchedMs = -1;
        _mpvLastDurationMs = -1;
        // 新 input: 上一条的暂停/播放沿记录作废, 否则新片的首个快照可能被当成"没有变化"。
        _mpvPauseObserved = false;
        _mpvPlayingObserved = false;
    }

    /// <summary>快照口径的播放态变了(UI 线程): 重画播放键并同步弹幕时钟走时开关。</summary>
    private void OnMpvPlayingStateChanged(bool playing, int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        SetDanmakuClockRunning(playing);
        UpdatePlayButton();
    }

    /// <summary>旧 Paused 事件（UI 线程）。</summary>
    private void OnMpvPaused(int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        _pausedAtTick = Environment.TickCount64;
        // 弹幕时钟跟着视频冻结/解冻（视频暂停时弹幕不动）。
        try { SetDanmakuClockRunning(EngineIsPlaying); } catch { }
        UpdatePlayButton();
        // 播完页可见时不唤出控制栏。
        if (!_endPageVisible)
        {
            ShowControls();
            // 全屏下暂停也允许"鼠标静止后自动收起": 点暂停后指针不动, 控制栏不该永久压在画面上。
            // 非全屏暂停不满足 ShouldHideControls, StartControlsHideCountdown 会直接保持计时器停止。
            StartControlsHideCountdown();
        }
    }

    /// <summary>旧 Playing 事件（UI 线程）：mpv 的 PLAYBACK_RESTART（起播/seek 落地/解除暂停）。</summary>
    private void OnMpvPlaybackRestart(int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        TraceOpenMark("playback-restart");
        // 起播/恢复成功 —— 清掉长暂停计时与在途标记。
        _pausedAtTick = 0;
        _longPauseResumeInFlight = false;
        // 首帧耗时（从 PlayMedia 算起）。
        if (_playWatch != null)
        {
            WritePlayerDebug($"[Timing] first-frame={_playWatch.ElapsedMilliseconds}ms\n");
            _playWatch = null;
        }
        // 补写应用侧记住的音量（本机无 aout 时旧内核会吞写入；mpv 侧同样每次起播对齐一次）。
        EngineVolume = _volumeCache;
        EngineMute = false;
        // 本片有音频输出时告知掉线看门狗。
        if (EngineVolume >= 0) _audioOutagePolicy.NoteAoutReady();
        LogAudioStateOnce();

        // 续播位置先按真实流长校验/夹取，再决定要不要 seek（旧 issue #88/#93 的假 EOF 防线）。
        var resumeTarget = _resumeAfterSwitchMs;
        var resumeByStartTime = _resumeByStartTime;
        var resumeIsSeekTarget = _resumeIsSeekTarget;
        _resumeAfterSwitchMs = 0;
        _resumeByStartTime = false;
        _resumeIsSeekTarget = false;
        var effectiveLength = EngineLengthMs;
        if (effectiveLength <= 0) effectiveLength = _totalMs;

        if (resumeTarget > 0 && effectiveLength <= 0)
        {
            WritePlayerDebug($"[Resume] 时长未知, 跳过续播 pos={resumeTarget}ms\n");
            resumeTarget = 0;
        }
        else if (resumeTarget > 0 && resumeIsSeekTarget &&
                 resumeTarget > Math.Max(0, effectiveLength - ResumePolicy.TailGuardMs))
        {
            var seekUpper = Math.Max(0, effectiveLength - 500);
            var clampedSeek = Math.Min(resumeTarget, seekUpper);
            WritePlayerDebug(
                $"[Seek] 跳转目标在片尾附近 {resumeTarget}→{clampedSeek}ms " +
                $"length={effectiveLength}ms → 只夹取, 不从头播\n");
            resumeTarget = clampedSeek;
        }
        else if (resumeTarget > 0 && !ResumePolicy.IsResumable(resumeTarget, effectiveLength))
        {
            WritePlayerDebug(
                $"[Resume] 跳过续播 pos={resumeTarget}ms length={effectiveLength}ms (片尾/越界)\n");
            if (!_isLive && !_isLocalPlayback)
                Svc.PlaybackProgress.MarkCompleted(_currentBvid, _currentCid);
            resumeTarget = 0;
        }
        else if (resumeTarget > 0)
        {
            var clamped = ResumePolicy.ClampResumeMs(resumeTarget, effectiveLength);
            if (clamped != resumeTarget)
            {
                WritePlayerDebug(
                    $"[Resume] 夹取续播位置 {resumeTarget}→{clamped}ms length={effectiveLength}ms\n");
                resumeTarget = clamped;
            }
        }

        var willResumeSeek = resumeTarget > 0;
        if (!willResumeSeek) HideLoading();
        RestoreVideoAreaBackground();
        WritePlayerDebug(
            $"\n[Playing] eofBlack={_eofBlackActive} ended={_ended} " +
            $"bg={DescribeVideoAreaBg()} time={SafeReadTime()} state={EngineState}\n");
        StartVideoBackdropFix();
        UpdatePlayButton();
        if (_isLive) StartLiveDanmakuClock();
        if (_isLive) NoteLivePlaying();
        StartControlsHideCountdown();
        if (_isListenMode)
        {
            UpdateListenLabel();
            StartListenWave();
        }
        if (resumeTarget > 0)
        {
            if (!resumeByStartTime) { EngineTimeMs = resumeTarget; }
            ShowLoading(BufferingText);
            MarkSeekIssued(resumeTarget);
        }
        // _resumeAfterSwitchMs / _resumeByStartTime 已在上面取出并清零。
    }

    /// <summary>旧 EncounteredError 事件（UI 线程）。</summary>
    private void OnMpvEncounteredError(int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        WritePlayerDebug(
            $"\n[EncounteredError] bvid={_currentBvid} cid={_currentCid} lastUrl={_lastPlayUrl}\n");
        DiagnosticsState.Note($"播放出错 bvid={_currentBvid}");
        if (TryAutoRecoverFromError()) return;
        HideLoading();
        FailOverlay.Visibility = Visibility.Visible;
        FailText.Text = "视频播放出错, 请检查网络或尝试其他清晰度";
    }

    /// <summary>mpv EndFile → 旧 EndReached（eof）/ EncounteredError（error）；stop/quit 静默忽略。</summary>
    private void OnMpvEndFile(MpvEndFileInfo info, int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        if (info.Reason == MpvEndReason.Eof)
        {
            // 旧 LibVLC 在 EOF 时 Paused 与 EndReached 一起到；补一次暂停沿，冻结弹幕时钟/切播放图标。
            OnMpvPaused(epoch);
            HandleEndReached();
        }
        else if (info.Reason == MpvEndReason.Error)
        {
            OnMpvEncounteredError(epoch);
        }
    }
}
