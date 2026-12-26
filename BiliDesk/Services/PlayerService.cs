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
        int page = 0)
        => Play(title, win => win.PlayVideo(bvid, bangumi, page));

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

    private void Play(string? title, Action<PlayerWindow> start)
    {
        // 单窗口内嵌模式: 先跑一段 UI 空闲的封面展开动画(不让构造播放器的同步重活把它卡在半路),
        // 展开到位后用静帧过渡层盖住视频区再构造/挂载播放器, 首帧渲染完成后撤掉过渡层。
        var main = MainWindowOrNull;
        if (Helpers.SingleWindowModePolicy.ShouldUseEmbeddedSurface(
                Svc.Settings.SingleWindowMode, main is { IsLoaded: true }) && main != null)
        {
            if (_playStartPending) main.CancelPlayerOpenTransition();
            if (main.TryBeginPlayerOpenTransitionEarly())
            {
                var gen = ++_playStartGen;
                _playStartPending = true;
                _ = PlayAfterExpandTransitionAsync(gen, main, title, start);
                return;
            }
        }

        main?.CancelPlayerOpenTransition();
        _playStartGen++;
        _playStartPending = false;
        ExecutePlayStart(title, start);
    }

    private async System.Threading.Tasks.Task PlayAfterExpandTransitionAsync(
        int gen, MainWindow main, string? title, Action<PlayerWindow> start)
    {
        try
        {
            // 第一段: UI 线程空闲, 让封面平滑放大到视频区(不在缩放中途插入 400ms 的构造阻塞)。
            await main.WaitForPlayerOpenExpandAsync();

            if (gen != _playStartGen) return; // 被更新的点击取代, 不执行旧起播
            _playStartPending = false;
            if (App.IsExiting || main.Dispatcher.HasShutdownStarted || !main.IsLoaded)
            {
                main.CancelPlayerOpenTransition();
                return;
            }

            // 第二段: 过渡层以铺满视频区的近黑卡片静帧盖在上面, 下面创建/挂载播放器并起播。
            ExecutePlayStart(title, start);

            // 真实视图就位后, 把真实的顶栏 + 右栏按 1:1 静止快照交叉渐变替换骨架占位(工具列不缩放),
            // 等渐变完成、下方真实播放器首帧也已渲染后再撤过渡层, 避免信息栏突然蹦出来。
            await main.CrossfadeRevealChromeToRealViewAsync(0, 170);
            await main.Dispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.Loaded);
            if (gen == _playStartGen) main.CancelPlayerOpenTransition();
        }
        catch
        {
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
            win = new PlayerWindow();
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
        return win;
    }

    private PlayerWindow? CreateEmbedded(MainWindow main)
    {
        PlayerWindow win;
        try
        {
            win = new PlayerWindow();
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

    /// <summary>内嵌模式关闭请求: 第一次进入后台拆解, 拆解完成后摘除播放器层并通知视图 Closed。</summary>
    public void CloseEmbeddedPlayer(PlayerWindow view)
    {
        if (!_embedded || !ReferenceEquals(_window, view)) return;
        var args = new CancelEventArgs();
        if (!view.HandleClosingRequest(args)) return;
        var main = MainWindowOrNull;
        if (main != null) main.FinishEmbeddedPlayerClose(view);
        else view.NotifyClosed();
    }

    /// <summary>主窗口真正关闭/退出时同步释放内嵌播放器的原生资源(进程退出不等待异步拆解)。</summary>
    public void CloseEmbeddedForExit()
    {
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
