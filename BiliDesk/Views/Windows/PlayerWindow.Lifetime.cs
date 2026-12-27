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
using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : PlayerSurface
{

    /// <summary>
    /// 关闭请求统一入口(独立窗口的 Closing 与单窗口模式的关闭按钮共用)。
    /// 返回 false = 已取消本次同步关闭并转入后台拆解; true = 可以真正关闭/摘除视图。
    /// </summary>
    internal bool HandleClosingRequest(System.ComponentModel.CancelEventArgs e)
    {
        // 拆解已完成：放行真正的 Close()（宿主据此摘除视图/关窗）。
        if (_teardownDone) return true;
        // 已经进入后台拆解：再次 Esc/点 X/切模式触发的重复关闭请求只取消，绝不再起第二条拆解任务。
        if (_closing)
        {
            e.Cancel = true;
            return false;
        }

        // 内嵌全屏直接关闭: 先按正常路径退出全屏, 把主窗口状态/caption/底色还原,
        // 不能带着全屏态直接摘播放器。
        if (IsEmbeddedSurface && _isFullscreen)
        {
            BeginPlacementTransition();
            _isFullscreen = false;
            ApplyFullscreen(false);
        }

        // 必须在最前面: 下面会把全屏态(WindowStyle/WindowState)还原成普通窗口,
        // 之后再读几何就变成了还原后的值, 记忆会失效。
        SavePlayerWindowPlacement();

        // 先隐藏 -> 后台拆解 -> 再真正 Close:
        // LibVLC 的 Stop/Dispose 会阻塞等待解复用/解码线程退出(约 1 秒),
        // 在 UI 线程同步调用会让关闭卡顿。第一次关闭请求只置标志 + 隐藏窗口,
        // 慢的原生拆解丢到后台线程, 完成后回来真正 Close()。
        if (!_teardownDone)
        {
            e.Cancel = true;
            // 必须在 Stop() 之前抓取进度: 一旦拆解开始, EngineTimeMs 会归零/_mp 会被 Dispose,
            // 再取就只能拿到 0, 云端历史会丢位置。这里同步取好数值交给 fire-and-forget 任务。
            var finalAid = _aid;
            var finalCid = _currentCid;
            var finalBvid = _currentBvid;
            var finalProgressMs = 0L;
            var finalLength = 0L;
            try
            {
                if (_mpv != null)
                {
                    finalLength = EngineLengthMs;
                    var t = EngineTimeMs;
                    if (t > 0) finalProgressMs = t;
                }
            }
            catch { /* 播放器已失效 */ }
            var finalProgress = finalProgressMs / 1000;
            if (finalAid > 0 && finalCid > 0)
                _ = Svc.HistorySync.ReportNowAsync(finalAid, finalCid, finalProgress);
            // 本机进度也在 Stop() 之前抓取并落盘 —— 关窗后云端可能还要等一会儿,
            // 本机记录是"下次打开立刻续上"的兜底。
            Svc.PlaybackProgress.SaveNow(finalBvid, finalCid, finalProgressMs, finalLength,
                _isLive, _isLocalPlayback);

            _closing = true;
            CancelInfoScrollRestore();
            // 关闭后「播放页」按钮必须立刻收起(PlayerService 的 Closed 会再来一次兜底)。
            NotifyPlaybackStateChanged();

            // 直播弹幕: 立刻取消 WS 并退订事件 —— 关窗后后台线程不能再往队列/UI 里塞东西。
            // Dispose 只发取消信号、不等待, 不会拖慢关闭。
            StopLiveDanmaku();

            // 弹幕逐帧推进器订阅的是 CompositionTarget.Rendering —— 它是**静态**事件、
            // 不随窗口销毁, 所以必须显式解绑, 否则窗口关了渲染回调还在,
            // 回调里又摸 DanmakuCanvas —— 轻则空转, 重则已释放对象。
            StopDanmakuClock();

            // 立刻停掉声音: 真正的 Stop() 会阻塞约 1 秒, 只能丢到后台线程去做(见 TeardownAndCloseAsync),
            // 而 Hide() 之后窗口已经看不见了、音频却还在播, 听起来就是"关掉后余音半秒"。
            // Pause 非阻塞, 在 UI 线程当场生效; 位置必须在 `_closing = true` 之后、
            // DetachVideoOverlay 之前 —— 与上面读进度是同一个"拆解尚未开始"的安全窗口,
            // 再晚就有碰已释放原生指针的风险。
            // 不要再叠一句 `EngineMute = true`: LibVLCSharp 3.8 + 本机 libvlc 上
            // `MediaPlayer.Mute` 是不可靠读数(全新进程里第一个播放器读回就是 True,
            // 显式置 false 也改不动), 停声靠 Pause 就够了。
            try { EnginePause(); } catch { /* 已经停了/正在拆解 */ }

            _progressTimer?.Stop();
            StopSmoothProgressLoop();
            _kaomojiTimer?.Stop();
            // 手势定时器必须停掉: 它们可能在窗口已经关闭之后才 Tick, 而 Tick 里会去碰
            // 正在被 Dispose 的 _mp。访问已释放的原生指针不是托管异常, try/catch 拦不住,
            // 表现为进程级访问违例(0xc0000005)。反复"打开-关闭"时这几率会被放大。
            _longPressTimer?.Stop();
            _singleClickTimer?.Stop();
            // 长按快进也要收: 松手恢复速率的调用会碰 _mp, 而这时 _mp 可能正在 Dispose
            // (与上面两个手势定时器同理)
            StopFastForward();
            HideLocalToast();
            _controlsHideTimer?.Stop();
            StopVolumeOsd();
            StopSpeedOsd();
            // 拖动气泡: 关闭时若还挂着, 会跟着浮层窗口一起残留在屏幕上。
            HideProgressDragHint();
            HideVolumePctHint();
            // 关窗时若正按着进度条, 鼠标捕获也要放掉:
            // 浮层窗口会存活约 1 秒, 捕获留在上面的期间, 整个桌面上的点击都会被重定向给它。
            // 先清 _isSeeking 再释放: 释放会触发 LostMouseCapture → FinishProgressScrub,
            // 那时它看到"已经不在拖动"就直接返回, 不会去碰正在拆解的 _mp。
            _isSeeking = false;
            if (ProgressSlider != null && ProgressSlider.IsMouseCaptured)
                ProgressSlider.ReleaseMouseCapture();

            _listenSeeking = false;
            if (ListenProgressSlider != null && ListenProgressSlider.IsMouseCaptured)
                ListenProgressSlider.ReleaseMouseCapture();

            // 评论正文里的 @链接会留下鼠标捕获。窗口 Hide() 之后捕获仍在
            // 这段隐藏期(后台拆解约 1 秒)里有效, 此时点主窗口会被重定向回播放器里那条链接。
            // 关闭先从本窗口收掉, 不碰其它窗口正在进行的拖动。
            MouseCaptureGuard.ReleaseFrom(HostWindow);

            // 先把覆盖层摘掉再隐藏窗口, 否则底部控制栏会以残影形式留在屏幕上
            DetachVideoOverlay();

            // 独立窗口从全屏态直接关闭时, 先摘掉"无边框 + 最大化"这个组合。
            // 内嵌模式绝不能走这里: 窗口样式属于主窗口, 改坏会让主界面失去无边框自绘标题栏。
            if (!IsEmbeddedSurface && WindowStyle == WindowStyle.None)
            {
                try
                {
                    // 进全屏时 WS_CAPTION 被摘掉了(盖任务栏用, 见 ApplyFullscreenLayout):
                    // 这里要切成 SingleBorderWindow, 必须先把样式位补回来, 否则系统标题栏缺失。
                    DwmInterop.RestoreCaption(HostWindow);
                    WindowStyle = WindowStyle.SingleBorderWindow;
                    WindowState = WindowState.Normal;
                }
                catch { /* 已经处于不可切换状态, 忽略 */ }
            }

            // 立刻隐藏, 感知上就是"秒关"; 拆解过程在后台继续
            // (内嵌模式的 RequestHide 只收起播放器层, 不会隐藏主窗口)。
            Hide();

            _ = TeardownAndCloseAsync();
            return false;
        }

        return true;
    }

    /// <summary>
    /// 异步拆解原生资源后真正关闭窗口。
    /// WPF 控件(VideoView)必须在 UI 线程释放, 只有会阻塞的 LibVLC Stop/Dispose 放到后台线程。
    /// </summary>
    private async Task TeardownAndCloseAsync()
    {
        // 一开始就把引擎从字段上摘掉（局部变量持有）：拆解期间的心跳/回调/重复关闭看不到正在释放的原生对象。
        var engine = _mpv;
        _mpv = null;

        // 顺序：先在后台把 mpv 核心/事件线程/VO 收干净（quit → SHUTDOWN → terminate），
        // 再回 UI 线程销毁 HwndHost/覆盖层（不能在 VO 还挂在 wid 上时先毁宿主 HWND）。
        if (engine != null)
        {
            await Task.Run(() =>
            {
                try { engine.Dispose(); } catch { /* 拆解失败不拦关窗 */ }
            });
        }
        if (_closing)
        {
            // 回到 UI 线程释放控件（DependencyObject 只能在 UI 线程操作）
            try { VideoView.Content = null; } catch { }
            try { VideoView.Dispose(); } catch { }
        }

        _teardownDone = true;
        // 不依赖宿主是否还认这个旧视图：先自行通知 Closed（幂等），保证退订/注销/清资源一定发生一次。
        try { NotifyClosed(); } catch { /* 应用可能已在退出 */ }
        try { Close(); } catch { /* 应用可能已在退出 */ }
    }

    /// <summary>
    /// 单窗口关闭时进入休眠而不是销毁视图：停掉引擎/计时器/订阅外的播放状态，但保留整棵已模板化、
    /// 已渲染过的 PlayerWindow 视觉树。下次打开复用同一视图，避免每次新建 400KB XAML 后首帧布局/呈现卡顿。
    /// </summary>
    internal Task HibernateForReuseAsync()
    {
        if (_teardownDone) return Task.CompletedTask;
        // 无论宿主流程是否已经调用过，这里在置 _closing 之前再强制藏一次原生浮层（双保险）。
        try { SetOverlaySuppressed(true); } catch { }
        try { ApplyVideoOverlayVisibility(true); } catch { }
        // 休眠前把音量/倍速/进度等瞬态浮层全部收起并复位；只停 DispatcherTimer 不改
        // Visibility/Opacity，暖池复用重新显示覆盖层时它们会原样留在屏幕上。
        try { StopVolumeOsd(); } catch { }
        try { StopSpeedOsd(); } catch { }
        try { HideLocalToast(); } catch { }
        _isSeeking = false;
        try { HideProgressDragHint(); } catch { }
        try { HideVolumePctHint(); } catch { }
        _closing = true;
        // 作废所有在飞回调（旧详情/评论/自动连播/弹幕不能写进休眠视图）。
        _loadGen++;
        _mediaEpoch++;
        _upAvatarGen++;
        _upStatsGen++;
        _commentListVersion++;
        try { CancelRemuxPrefetch(); } catch { }
        try { CancelSponsorFetch(); } catch { }
        try { CancelSubtitleFetch(); } catch { }
        try { StopLiveDanmaku(); } catch { }
        try { StopDanmakuClock(); } catch { }
        try { HideLoading(); } catch { }
        try { StopAllTimers(); } catch { }

        var engine = _mpv;
        _mpv = null;
        _pendingPlay = null;
        if (_runtimeRegistered)
        {
            _runtimeRegistered = false;
            Services.Playback.PlayerRuntime.UnregisterPlayer();
        }
        if (engine == null) return Task.CompletedTask;
        return Task.Run(() => { try { engine.Dispose(); } catch { } });
    }

    /// <summary>从暖池恢复：只重置生命周期闸门/存活登记/进度计时，其余由新一次 PlayVideo 的 Reset/OnLoaded 重建。</summary>
    internal void ReviveFromHibernate()
    {
        _closing = false;
        _teardownDone = false;
        _pendingPlay = null;
        try { SetOverlaySuppressed(false); } catch { }
        if (!_runtimeRegistered)
        {
            _runtimeRegistered = true;
            Services.Playback.PlayerRuntime.RegisterPlayer();
        }
        _progressTimer?.Start();
    }

    /// <summary>
    /// 主窗口真正退出时的同步拆解路径: 进程不会等后台 Task, 必须在 UI 线程把原生引擎/浮层/
    /// 播放缓存直接释放干净。只允许 PlayerService 在应用退出流程调用一次。
    /// </summary>
    internal void ShutdownForExit()
    {
        if (_teardownDone) return;
        _closing = true;
        _teardownDone = true;
        FlushPlayerDebug();
        StopLiveDanmaku();
        StopDanmakuClock();
        StopAllTimers();
        try { HideLocalToast(); } catch { }
        try { HideProgressDragHint(); } catch { }
        try { HideVolumePctHint(); } catch { }
        try { DetachVideoOverlay(); } catch { }
        var engine = _mpv;
        _mpv = null;
        // 进程退出路径绝不能在 UI 线程等 mpv 终止（quit 异步，后台 dispose 不挡退出）
        if (engine != null)
        {
            try { engine.Command("quit"); } catch { }
            _ = Task.Run(() => { try { engine.Dispose(); } catch { } });
        }
        try { VideoView?.Dispose(); } catch { }
        var cache = _playCacheSession;
        _playCacheSession = null;
        if (cache != null) _ = Task.Run(() => { try { cache.Dispose(); } catch { } });
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        // 兜底: 正常路径已经在 OnClosing 里收过, 这里覆盖构造中途失败等非正常关闭路径。
        UnhookVideoOverlayLayoutSync();
        MouseCaptureGuard.ReleaseFrom(HostWindow);
        // 弹出式评论卡片是播放器的附属窗: 播放器关闭时一并关掉(owned 窗也会自动关, 这里显式兜底)
        CloseCommentCard();
        // 后台合流任务要停: 窗口都没了, 下完也没地方切(而且它还在往磁盘写)
        CancelRemuxPrefetch();
        // 全部定时器在这里统一停 —— 漏掉任何一个都会让整个窗口漏掉(见 StopAllTimers 的说明)
        StopAllTimers();
        // 睡眠定时是"本次播放"的截止时间, 窗口关闭即取消(不跨应用重启)。
        _sleepTimer.Cancel();
        StopVolumeOsd();
        StopSpeedOsd();
        HideLocalToast();
        HideProgressDragHint();
        HideVolumePctHint();
        // 正常路径下 _mp / VideoView 已在 TeardownAndCloseAsync 里释放过了,
        // 这里只兜底那些没走完正常关闭流程的情况(例如构造中途抛异常),
        // 避免对同一个 MediaPlayer 重复 Dispose。
        if (!_teardownDone)
        {
            var engine = _mpv;
            _mpv = null;
            // 拆解尚未完成就收到 Closed（异常/构造失败兜底）：不能在 UI 同步 Dispose（会等核心退出），
            // 丢后台收尾，绝不冻结关闭流程。
            if (engine != null)
                _ = Task.Run(() => { try { engine.Dispose(); } catch { } });
        }
        // 播放缓存(issue #67): 视频窗口关闭 = "整条视频结束", 清理放后台（含文件锁/递归删目录，不占 UI）。
        var cacheSession = _playCacheSession;
        _playCacheSession = null;
        if (cacheSession != null) _ = Task.Run(() => { try { cacheSession.Dispose(); } catch { /* 下次启动 Prune */ } });
        // 播放器窗口存活计数（供 MemoryTrim 避让）：与 [Mpv] 引擎的创建无关，窗口关掉就登记注销。
        if (_runtimeRegistered)
        {
            _runtimeRegistered = false;
            Services.Playback.PlayerRuntime.UnregisterPlayer();
        }
        Svc.Toast.Shown -= OnToast;
        Svc.Session.Changed -= UpdateButtonState;
        Svc.Session.Changed -= InvalidateFavFolderCache;
        Svc.Settings.DanmakuSettingsChanged -= OnDanmakuSettingsChanged;
        Helpers.UiFont.Changed -= OnUiFontChanged;
        Svc.Settings.TextScaleChanged -= OnTextScaleChanged;
        // 软件缩放: 信息栏列宽/窗口下限的重算订阅(issue #161)。不退订会让关闭过的窗口无法 GC。
        Svc.Settings.LayoutChanged -= OnLayoutChangedForInfoPanel;
        // 弹层开关的 IsOpen 订阅挂在进程级静态描述符上, 必须摘掉, 否则窗口无法 GC
        // (见 PlayerWindow.Controls.cs 的 _popupToggleHooks 说明)
        UnhookPopupToggles();
        // 跳过赞助片段: 退订 + 掐掉还没回来的查询
        Svc.Settings.SponsorBlockChanged -= OnSponsorSettingsChanged;
        Svc.Settings.RelatedVideosChanged -= OnRelatedVideosSettingChanged;
        // 自动连播: 退订 + 收掉倒计时(表已由 StopAllTimers 停过, 这里清状态)
        Svc.Settings.AutoPlayNextChanged -= OnAutoPlayNextSettingChanged;
        // 详情栏展开把手: 退订(纯显隐同步, 没有在途任务要收)
        Svc.Settings.InfoExpandGripChanged -= OnInfoExpandGripSettingChanged;
        Svc.Settings.VolumeNormalizationChanged -= OnVolumeNormalizationSettingChanged;
        // 播放器浮层配色: 退订(否则关闭过的窗口无法 GC, 与 ThemeChanged 那条同一个坑)
        Helpers.ThemeService.Instance.PlayerChromeChanged -= OnPlayerChromeChanged;
        CancelAutoPlayCountdown();
        // 字幕: 退订 + 掐掉还没回来的请求(在飞的下载不能留着写已关闭窗口的状态)
        Svc.Settings.SubtitleSettingsChanged -= OnSubtitleSettingsChanged;
        CancelSubtitleFetch();
        _subtitleTracks.Clear();
        _subtitleCues.Clear();
        CancelSponsorFetch();
        // 主动松掉"占地大"的那几处引用, 再请求一次回收 + 把空出来的物理页交还系统。
        // 顺序不能反: 先松引用, 紧接着那次回收才有东西可收 —— 对用户就是"关掉视频内存数字马上掉"。
        ReleaseHeavyContent();
        MemoryTrim.RequestTrimAndRelease();
        // 把焦点/激活权交还主窗口, 避免关闭后主界面不响应输入。
        // 但如果此刻已经有新的播放器窗口接管(_window 已指向别人), 就绝不能抢焦点 ——
        // 否则新窗口会被挤到后台, 看起来就像"点了视频又立刻退出了"。
        if (Svc.Player.IsCurrent(this))
        {
            try { (System.Windows.Application.Current?.MainWindow)?.Activate(); } catch { }
        }
        DetachHost();
    }

    /// <summary>
    /// 停掉本窗口拥有的全部 DispatcherTimer。
    ///
    /// 这是防内存泄漏的关键一步: DispatcherTimer 一旦 Start 就被 Dispatcher 长期持有,
    /// 而它的 Tick 委托几乎都捕获了 this —— 只要有一个还在跑, 整个已关闭的 PlayerWindow
    /// (连同它手里的弹幕列表、评论树、位图、整棵可视树)就永远回收不掉。
    /// 定时器清单由 <see cref="TimerFields"/> 反射收集, 新加的定时器会被自动停掉。
    /// </summary>
    private void StopAllTimers()
    {
        foreach (var f in TimerFields)
        {
            // 防御: 构造函数可能在某个定时器初始化之前就抛了(LibVLC 加载失败时), 所以取不到就跳过
            if (f.GetValue(this) is DispatcherTimer t) t.Stop();
        }
    }

    /// <summary>
    /// 本类(以及它的基类链上, 直到 <see cref="Window"/>)声明的全部 DispatcherTimer 字段。
    ///
    /// 按字段类型反射收集, 不按名字/白名单: 漏掉一个定时器就是泄漏一个窗口,
    /// 而按名字维护白名单迟早会漏(字段可能用全限定类型名声明)。
    /// 遍历基类链是防某个定时器挪到 FluentWindow 上后失效。
    /// 只扫一次(静态初始化), 运行期开销可忽略。
    /// </summary>
    private static readonly FieldInfo[] TimerFields = CollectTimerFields();

    private static FieldInfo[] CollectTimerFields()
    {
        var found = new List<FieldInfo>();
        for (var t = typeof(PlayerWindow); t != null && t != typeof(Window); t = t.BaseType)
        {
            found.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(f => typeof(DispatcherTimer).IsAssignableFrom(f.FieldType)));
        }
        return found.ToArray();
    }

    /// <summary>
    /// 关窗时主动松掉几处"占地大"的引用。
    ///
    /// 窗口整体被回收当然也能释放它们, 但那要等下一次 GC 真的跑到那个代;
    /// 这里先断开, 紧接着的那次 RequestTrimAndRelease 才有东西可收。
    /// 顺序上它是"先松手再回收"的前半截, 少了它回收基本收不到什么。
    /// </summary>
    private void ReleaseHeavyContent()
    {
        try { DanmakuCanvas?.Children.Clear(); } catch { }
        try { _danmaku.Clear(); } catch { }
        try { _danmakuRaw.Clear(); } catch { }
        _sponsorRaw = Array.Empty<SponsorSegment>();
        _sponsorActive = Array.Empty<SponsorSegment>();
        _sponsorHandled.Clear();
        if (CommentList != null) CommentList.ItemsSource = null;
        // 评论集合本身也要放掉: 关闭窗口时 ItemsSource 清空了, 但集合还拎着几十个
        // CommentItem(含 RichTextBox 用的富文本/图片), 不 clear 等于没松手。
        ResetCommentCardParts();
        _commentItems.Clear();
        _commentContentWindowTimer?.Stop();
        _commentContentWindowTimer = null;
        _commentCooldownTimer?.Stop();
        _commentCooldownTimer = null;
        // 封面/头像的 ImageBrush 也是"挂着位图"的引用, 一并放掉
        if (UpAvatarBox != null) UpAvatarBox.Background = null;
    }

    /// <summary>音频链路诊断是否已经记过(每个片源只记一次)</summary>
    private bool _audioStateLogged;

    /// <summary>
    /// 每个片源只在**第一次** Playing 时记一条音频链路状态。
    ///
    /// 为什么需要它: "画面正常但没有声音"这类问题离线复现不了 —— 是没挂上音轨、还是音量被
    /// 压到 0、还是走了单文件源, 只有起播那一刻的原生状态能回答。Playing 之后 aout 才建立,
    /// 所以这个时机是唯一能读到有意义数值的地方(起播前原生音量读回 -1)。
    /// 记一次就够: Playing 在缓冲/seek 后会反复触发, 每次都写会把日志冲掉。
    /// </summary>
    private void LogAudioStateOnce()
    {
        if (_audioStateLogged) return;
        _audioStateLogged = true;
        try
        {
            WritePlayerDebug(
                $"[Audio] bvid={_currentBvid} cid={_currentCid} qn={_currentQn} " +
                $"音轨数={EngineAudioTrackCount} 当前音轨={EngineAudioTrack} " +
                $"原生音量={EngineVolume} 应用音量={_volumeCache} " +
                $"独立音轨={(string.IsNullOrEmpty(_lastAudioUrl) ? "无(单文件源)" : "有")}\n");
        }
        catch { /* 诊断信息拿不到就算了, 绝不影响播放 */ }
    }

    /// <summary>诊断用: 描述手势层当前底色(纯黑 / 近透明 / 其它)</summary>
    private string DescribeVideoAreaBg()
    {
        if (VideoAreaRoot == null) return "(null)";
        return VideoAreaRoot.Background switch
        {
            SolidColorBrush sb => sb.Color.ToString(),
            null => "(none)",
            var b => b.GetType().Name,
        };
    }

    /// <summary>诊断用: 安全读一次播放位置(日志里不能因为异常就丢整条记录)</summary>
    private long SafeReadTime()
    {
        try
        {
            var t = EngineTimeMs;
            return (t < 0 || t > 24L * 3600 * 1000) ? -1 : t;
        }
        catch { return -1; }
    }

    /// <summary>
    /// 原生日志(选流/初始化环境/播放失败时的上下文, 写到数据目录 player-debug.txt,
    /// 超过 256KB 整份重来 —— 只保留最近一次播放的排查线索)。
    /// 不能写到 <c>AppContext.BaseDirectory</c>: 装进 Program Files 后该目录不可写。
    /// </summary>
    private static void WritePlayerDebug(string content)
    {
        if (string.IsNullOrEmpty(content)) return;
        PlayerDebugQueue.Enqueue(content);
        // 惰性启动唯一的后台写线程：起播关键路径只做一次入队，不再在 UI 线程锁文件+同步 AppendAllText。
        if (Interlocked.Exchange(ref _playerDebugWriterStarted, 1) == 0)
            _ = Task.Run(PlayerDebugWriterLoop);
    }

    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> PlayerDebugQueue = new();
    private static int _playerDebugWriterStarted;

    private static async Task PlayerDebugWriterLoop()
    {
        while (true)
        {
            try
            {
                await Task.Delay(250).ConfigureAwait(false);
                var sb = new System.Text.StringBuilder(4096);
                while (sb.Length < 64 * 1024 && PlayerDebugQueue.TryDequeue(out var line))
                    sb.Append(line);
                if (sb.Length > 0) AppendPlayerDebug(sb.ToString());
            }
            catch { /* 日志线程不能影响应用 */ }
        }
    }

    /// <summary>诊断导出/退出前把内存里排队的日志立即落盘（不在正常起播路径调用）。</summary>
    internal static void FlushPlayerDebug()
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            while (PlayerDebugQueue.TryDequeue(out var line)) sb.Append(line);
            if (sb.Length > 0) AppendPlayerDebug(sb.ToString());
        }
        catch { /* 静默 */ }
    }

    private static void AppendPlayerDebug(string content)
    {
        try
        {
            var path = Path.Combine(AppPaths.DataDir, "player-debug.txt");
            // 只在后台写线程/诊断 flush 里执行；保留 256KB 上限与整份重来规则。
            var bytes = System.Text.Encoding.UTF8.GetByteCount(content);
            lock (PlayerDebugGate)
            {
                if (_playerDebugBytes < 0)
                {
                    try
                    {
                        var f = new FileInfo(path);
                        _playerDebugBytes = f.Exists ? f.Length : 0;
                    }
                    catch { _playerDebugBytes = 0; }
                }

                if (_playerDebugBytes + bytes > PlayerDebugMaxBytes)
                {
                    try { File.Delete(path); } catch { /* 删不掉就继续追加, 下次再试 */ }
                    _playerDebugBytes = 0;
                }

                File.AppendAllText(path, content);
                _playerDebugBytes += bytes;
            }
        }
        catch { /* 静默 */ }
    }

    /// <summary>写 player-debug.txt 的闸门: 多个播放器窗口可能同时写同一个文件。</summary>
    private static readonly object PlayerDebugGate = new();

    /// <summary>
    /// 当前 player-debug.txt 的字节数(**内存计数**, -1 = 还没探过真实长度)。
    /// 见 <see cref="WritePlayerDebug"/> 里为什么不能每次去问文件系统。
    /// </summary>
    private static long _playerDebugBytes = -1;

    /// <summary>player-debug.txt 的上限: 超过就整份重来(只保留最近一次播放的排查线索)。</summary>
    private const long PlayerDebugMaxBytes = 256 * 1024;
}
