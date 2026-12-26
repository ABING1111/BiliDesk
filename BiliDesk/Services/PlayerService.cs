using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using BiliDesk.Models;
using BiliDesk.Views;

namespace BiliDesk.Services;

/// <summary>
/// 播放器会话管理(libmpv 内核): 全应用同时只有一个播放会话。
/// 默认开启「单窗口模式」, 把同一个 <see cref="PlayerWindow"/> 视图挂进
/// <see cref="MainWindow"/> 的播放器层, 不再创建任何独立播放器顶层窗口;
/// 关闭该设置后改用独立 <see cref="PlayerWindowFrame"/> 窗口。
/// </summary>
public class PlayerService
{
    private PlayerWindow? _window;
    private PlayerWindowFrame? _frame;
    private bool _embedded;
    private int _playStartGen;
    private bool _playStartPending;
    private PlaybackPrefetchSession? _activePrefetch;
    private PlayerWindow? _warmEmbedded;
    private Task? _warmHibernateTask;

    /// <summary>播放器状态/宿主要变化/前台可见性变了。主窗口「播放页」入口订阅它。</summary>
    public event Action? StateChanged;

    /// <summary>当前是否持有一个可以唤回的播放器会话(已开始关闭的不算)。</summary>
    public bool HasPlayer => _window is { IsClosing: false };

    /// <summary>当前会话是否为单窗口内嵌模式。</summary>
    public bool IsEmbeddedMode => _embedded && _window is { IsClosing: false };

    /// <summary>内嵌播放器当前是否正在主窗口前景显示(不是后台播放, 也不是内嵌小窗)。</summary>
    public bool IsEmbeddedPlayerForeground => IsEmbeddedMode && MainWindowOrNull?.IsEmbeddedPlayerForeground == true;

    internal PlayerWindow? EmbeddedViewOrNull => IsEmbeddedMode ? _window : null;

    /// <summary>播放器是否存在且真的在播放。低频读取, 不要放在逐帧路径里。</summary>
    public bool IsPlaying => HasPlayer && _window!.IsPlaying;

    public string? CurrentTitle
    {
        get
        {
            var title = _window?.Title;
            if (string.IsNullOrWhiteSpace(title)) return null;
            if (title == "BiliDesk 播放器") return null;

            const string suffix = " - BiliDesk";
            return title.EndsWith(suffix, StringComparison.Ordinal)
                ? title[..^suffix.Length]
                : title;
        }
    }

    public bool IsCurrent(PlayerWindow window) => ReferenceEquals(_window, window);

    public void PlayVideo(string bvid, string? title = null, BiliDesk.Models.BangumiPlaylist? bangumi = null,
        int page = 0, BiliDesk.Models.VideoItem? seed = null)
    {
        // 点击瞬间(T=0)就开始详情/取流预取，与封面展开、视图构造、mpv 初始化并行；旧点击的预取作废。
        if (string.IsNullOrWhiteSpace(bvid))
        {
            Play(title, win => win.PlayVideo(bvid, bangumi, page, seed, null), null);
            return;
        }
        // 全链路诊断从点击这一刻起算（旧 [Timing] 从 LoadVideoAsync 才起，漏掉了入场与构造耗时）。
        PlayerWindow.TraceOpenStart("entry", bvid);
        _activePrefetch?.Cancel();
        var prefetch = PlaybackPrefetchSession.Start(bvid, page, bangumi, seed);
        _activePrefetch = prefetch;
        PlayerWindow.TraceOpenMark("prefetch-started");
        Play(title, win => win.PlayVideo(bvid, bangumi, page, seed, prefetch), prefetch);
    }

    public void PlayAll(IReadOnlyList<VideoItem> videos)
    {
        if (videos == null || videos.Count == 0) return;
        var title = string.IsNullOrWhiteSpace(videos[0].Title) ? null : videos[0].Title;
        Play(title, win => win.PlayAll(videos));
    }

    public void PlayVideoAndFocusComment(string bvid, long commentRpid, long rootRpid, string? title = null)
        => Play(title, win => win.PlayVideoAndFocusComment(bvid, commentRpid, rootRpid));

    public void PlayLive(long roomId, string? title = null)
        => Play(title, win => win.PlayLive(roomId, title));

    public void PlayLocalFile(string path, string? title = null)
        => Play(title, win => win.PlayLocalFile(path));

    public void PlayDownloadedFile(string path, string? title = null)
        => Play(title, win => win.PlayDownloadedFile(path));

    /// <summary>
    /// 把已有播放器叫回前台(「播放页」按钮的唯一动作)。
    /// 内嵌模式: 收起主界面/内嵌页, 把播放器层重新显示并激活主窗口; 若在小窗里先还原。
    /// 独立模式: 还原最小化 + Activate + SetForegroundWindow。
    /// </summary>
    public void ActivateCurrent()
    {
        var win = _window;
        if (win == null || win.IsClosing) return;

        try
        {
            if (_embedded)
            {
                var main = MainWindowOrNull;
                if (main == null) return;
                ShowEmbeddedPlayer(win, restoreMini: true);
                var mainHwnd = new WindowInteropHelper(main).Handle;
                if (mainHwnd != IntPtr.Zero) SetForegroundWindow(mainHwnd);
                return;
            }

            if (_frame == null) return;
            _frame.RequestShow(win);
            var hwnd = new WindowInteropHelper(_frame).Handle;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
        }
        catch
        {
            // 会话正在拆解时可能已经不可用 —— 用户再点一次即可
        }
    }

    private MainWindow? MainWindowOrNull
        => SvcWindow.Main ?? Application.Current?.MainWindow as MainWindow;

    private void Play(string? title, Action<PlayerWindow> start, PlaybackPrefetchSession? prefetch = null)
    {
        if (prefetch == null)
        {
            _activePrefetch?.Cancel();
            _activePrefetch = null;
        }
        // 单窗口内嵌模式: 先跑一段封面展开动画(此时预取网络已在飞)，展开到位后构造/挂载播放器，
        // 过渡覆盖层只做短淡出露出真实视图，不再截整窗位图。
        var main = MainWindowOrNull;
        if (Helpers.SingleWindowModePolicy.ShouldUseEmbeddedSurface(
                Svc.Settings.SingleWindowMode, main is { IsLoaded: true }) && main != null)
        {
            if (_playStartPending) main.CancelPlayerOpenTransition();
            if (main.TryBeginPlayerOpenTransitionEarly())
            {
                var gen = ++_playStartGen;
                _playStartPending = true;
                PlayerWindow.TraceOpenMark("expand-start");
                _ = PlayAfterExpandTransitionAsync(gen, main, title, start, prefetch);
                return;
            }
        }

        main?.CancelPlayerOpenTransition();
        _playStartGen++;
        _playStartPending = false;
        ExecutePlayStart(title, start);
    }

    private async System.Threading.Tasks.Task PlayAfterExpandTransitionAsync(
        int gen, MainWindow main, string? title, Action<PlayerWindow> start,
        PlaybackPrefetchSession? prefetch)
    {
        try
        {
            // 第一段: 只让封面平滑展开(UI 空闲)，详情/取流由预取会话在后台并行跑。
            await main.WaitForPlayerOpenExpandAsync();
            // 暖视图上一次休眠的引擎还没拆完时，等它几十毫秒（动画已盖住界面）再复用同一视图。
            if (_warmHibernateTask is { IsCompleted: false } pendingWarm)
            {
                try { await pendingWarm; } catch { }
                if (gen != _playStartGen) { prefetch?.Cancel(); return; }
            }
            PlayerWindow.TraceOpenMark("expand-done");

            if (gen != _playStartGen)
            {
                prefetch?.Cancel();
                return; // 被更新的点击取代, 不执行旧起播
            }
            _playStartPending = false;
            if (App.IsExiting || main.Dispatcher.HasShutdownStarted || !main.IsLoaded)
            {
                prefetch?.Cancel();
                main.CancelPlayerOpenTransition();
                return;
            }

            // 第二段: 骨架覆盖层仍盖着旧页面，下面创建/挂载播放器并起播；真实视图挂载后
            // 只做短淡出露出真实视图（种子信息/骨架已在期间就位），不截任何位图。
            ExecutePlayStart(title, start);
            PlayerWindow.TraceOpenMark("surface-attached");

            await main.CrossfadeRevealChromeToRealViewAsync(0, 120);
            await main.Dispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.Loaded);
            if (gen == _playStartGen) main.CancelPlayerOpenTransition();
            PlayerWindow.TraceOpenMark("overlay-revealed");
        }
        catch
        {
            prefetch?.Cancel();
            try { main.CancelPlayerOpenTransition(); } catch { }
        }
    }

    private void ExecutePlayStart(string? title, Action<PlayerWindow> start)
    {
        var win = GetOrCreateSurface();
        if (win == null) return;

        start(win);
        if (!string.IsNullOrEmpty(title)) win.Title = title + " - BiliDesk";
        StateChanged?.Invoke();
    }

    private PlayerWindow? GetOrCreateSurface()
    {
        var main = MainWindowOrNull;
        var wantEmbedded = Helpers.SingleWindowModePolicy.ShouldUseEmbeddedSurface(
            Svc.Settings.SingleWindowMode, main is { IsLoaded: true });

        if (wantEmbedded)
        {
            if (_window is { IsClosing: false } reuse && _embedded && ReferenceEquals(main!.EmbeddedPlayer, reuse))
            {
                ShowEmbeddedPlayer(reuse, restoreMini: true);
                return reuse;
            }
            if (_window != null) CloseForModeSwitch();
            // 暖视图池：优先复用上一次关闭后休眠的同一 PlayerWindow（已模板化/已渲染过）。
            if (_warmEmbedded is { } warm)
            {
                _warmEmbedded = null;
                _window = warm;
                _frame = null;
                _embedded = true;
                warm.ReviveFromHibernate();
                PlayerWindow.TraceOpenMark("warm-reuse");
                main!.ShowEmbeddedPlayer(warm);
                return warm;
            }
            return CreateEmbedded(main!);
        }

        if (_window is { IsClosing: false } reuseStandalone && !_embedded &&
            _frame is { IsLoaded: true } frame)
        {
            frame.RequestShow(reuseStandalone);
            return reuseStandalone;
        }
        if (_window != null) CloseForModeSwitch();
        return CreateStandalone();
    }

    private void CloseForModeSwitch()
    {
        // 旧会话进入 _closing 后立刻不可复用; 完整原生拆解在后台完成。
        // 它的 Closed/FinishEmbeddedPlayerClose 都带引用判等, 不会动到随后创建的新会话。
        try { _window?.Close(); } catch { }
    }

    private PlayerWindow? CreateStandalone()
    {
        PlayerWindow win;
        PlayerWindowFrame frame;
        try
        {
            PlayerWindow.TraceOpenMark("ctor-start");
            win = new PlayerWindow();
            PlayerWindow.TraceOpenMark("ctor-done");
            frame = new PlayerWindowFrame(win);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            Svc.Toast.Show("播放器初始化失败: " + ex.Message);
            return null;
        }

        WireSession(win, embedded: false);
        _window = win;
        _frame = frame;
        _embedded = false;
        frame.Show();
        PlayerWindow.TraceOpenMark("attached");
        return win;
    }

    private PlayerWindow? CreateEmbedded(MainWindow main)
    {
        PlayerWindow win;
        try
        {
            PlayerWindow.TraceOpenMark("ctor-start");
            win = new PlayerWindow(embeddedHint: true);
            PlayerWindow.TraceOpenMark("ctor-done");
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            Svc.Toast.Show("播放器初始化失败: " + ex.Message);
            return null;
        }

        WireSession(win, embedded: true);
        _window = win;
        _frame = null;
        _embedded = true;
        main.ShowEmbeddedPlayer(win);
        PlayerWindow.TraceOpenMark("attached");
        return win;
    }

    private void WireSession(PlayerWindow win, bool embedded)
    {
        win.PlaybackStateChanged += () =>
        {
            if (ReferenceEquals(_window, win)) StateChanged?.Invoke();
        };

        win.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_window, win)) return;
            _window = null;
            _frame = null;
            _embedded = false;
            StateChanged?.Invoke();
        };
    }

    /// <summary>内嵌宿主把播放器切到后台/小窗/还原后通知「播放页」按钮刷新显隐。</summary>
    public void NotifyPresentationChanged() => StateChanged?.Invoke();

    /// <summary>内嵌模式: 把播放器层重新显示到主窗口前台(必要时先退出内嵌小窗)。</summary>
    public void ShowEmbeddedPlayer(PlayerWindow view, bool restoreMini)
    {
        if (!_embedded || !ReferenceEquals(_window, view) || view.IsClosing) return;
        var main = MainWindowOrNull;
        if (main == null || !main.HasEmbeddedPlayer(view)) return;
        if (restoreMini && view.IsMiniWindowActive) view.ExitMiniWindowForRestore();
        main.ShowEmbeddedPlayer(view);
        StateChanged?.Invoke();
    }

    /// <summary>启动预热一个已挂载且渲染过的内嵌 PlayerWindow，供首次打开直接复用；失败静默回退普通创建。</summary>
    internal void PrewarmEmbeddedView()
    {
        if (!Svc.Settings.SingleWindowMode || _warmEmbedded != null || _window != null) return;
        var main = MainWindowOrNull;
        if (main == null || !main.IsLoaded) return;
        try
        {
            PlayerWindow.TraceOpenStart("prewarm", "(startup)");
            var view = new PlayerWindow(embeddedHint: true);
            view.AttachHost(main);
            view.PrepareForEmbeddedHost();
            main.ParkWarmPlayer(view);
            view.ParkPrewarmed();
            _warmEmbedded = view;
            _warmHibernateTask = Task.CompletedTask;
            PlayerWindow.TraceOpenMark("prewarm-mounted");
        }
        catch (Exception ex)
        {
            PlayerWindow.TraceOpenMark("prewarm-failed " + ex.GetType().Name + ": " + ex.Message);
            _warmEmbedded = null;
            _warmHibernateTask = null;
        }
    }

    /// <summary>拆解完成后的关窗请求：即使新会话已接管播放器字段，也必须把旧视图从宿主清理并让它走完 Closed（幂等）。</summary>
    public void CloseEmbeddedPlayer(PlayerWindow view)
    {
        if (view == null) return;
        var main = MainWindowOrNull;
        // 单窗口普通关闭：休眠保留视图进暖池，下次打开复用；只在当前会话、主窗口正常且没退出时走这条。
        if (main != null && Svc.Settings.SingleWindowMode && !App.IsExiting
            && _embedded && ReferenceEquals(_window, view) && !view.IsClosing)
        {
            _window = null;
            _frame = null;
            _embedded = false;
            _warmEmbedded = view;
            _warmHibernateTask = view.HibernateForReuseAsync();
            main.HibernateEmbeddedPlayer(view);
            StateChanged?.Invoke();
            return;
        }
        var args = new CancelEventArgs();
        if (!view.HandleClosingRequest(args)) return;
        if (main != null) main.FinishEmbeddedPlayerClose(view);
        else view.NotifyClosed();
    }

    /// <summary>主窗口真正关闭/退出时同步释放内嵌播放器的原生资源(进程退出不等待异步拆解)。</summary>
    public void CloseEmbeddedForExit()
    {
        if (_warmEmbedded is { } warm)
        {
            _warmEmbedded = null;
            _warmHibernateTask = null;
            try { warm.ShutdownForExit(); } catch { }
        }
        if (!_embedded || _window == null) return;
        var win = _window;
        try
        {
            win.ShutdownForExit();
            if (ReferenceEquals(_window, win))
            {
                var main = MainWindowOrNull;
                _window = null;
                _embedded = false;
                if (main != null) main.FinishEmbeddedPlayerClose(win);
                else win.NotifyClosed();
            }
        }
        catch { /* 退出路径不再抛 */ }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
