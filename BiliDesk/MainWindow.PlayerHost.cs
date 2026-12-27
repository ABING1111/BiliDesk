using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using BiliDesk.Services;
using BiliDesk.Views;

namespace BiliDesk;

/// <summary>
/// 单窗口模式: 主窗口作为 <see cref="PlayerWindow"/> 视图的内嵌宿主。
/// 播放器层 PlayerHost 固定在 OuterRoot 里, 不随全屏/小窗/切页更换父容器,
/// 避免 HwndHost 重建原生句柄。播放器业务代码仍只通过 IPlayerSurfaceHost 与这里交互。
/// </summary>
public partial class MainWindow : IPlayerSurfaceHost
{
    private PlayerWindow? _embeddedView;
    private bool _embeddedMiniActive;
    private WindowState _miniSavedWindowState = WindowState.Normal;
    private Rect _miniSavedNormalRect;
    private double _miniSavedCaptionHeight = 20;
    private double _mainBaseMinWidth = 840;
    private double _mainBaseMinHeight = 660;
    private string _embeddedSurfaceTitle = "";
    private double _embeddedMinWidth = 840;
    private double _embeddedMinHeight = 600;
    private double _embeddedWidth = double.NaN;
    private double _embeddedHeight = double.NaN;
    private double _embeddedLeft;
    private double _embeddedTop;
    private bool _embeddedTopmostSaved;
    private bool _savedMainTopmost;
    private bool _embeddedReturnToPlayer;
    private bool _suppressMainPlacementForPlayerChrome;
    /// <summary>启动预热/暖池停放期间：视图在 RootGrid 下层完成模板化渲染，但绝不能显示视频浮层或算作前台可见。</summary>
    private bool _warmParked;

    /// <summary>内嵌播放器全屏/小窗借用主窗口期间, 主窗口自己的几何记忆暂停, 不把全屏或小窗几何写进设置。</summary>
    internal bool IsMainPlacementSuppressedForPlayer =>
        _suppressMainPlacementForPlayerChrome || _embeddedMiniActive || _embeddedView?.IsFullscreenActive == true;

    /// <summary>软件缩放只作用于主界面 RootGrid; 播放器自己只缩放 InfoPanel, 不能双重缩放。</summary>
    protected override FrameworkElement? ScaleRoot => RootGrid;

    // 主窗口的拖动/缩放与标题栏系统命令同样驱动内嵌播放器的材质避让与几何稳定期。
    protected override void OnModalResizeStarted()
    {
        base.OnModalResizeStarted();
        if (_embeddedView != null && PlayerHost.Visibility == Visibility.Visible)
            _embeddedView.NotifyModalResizeStarted();
    }

    protected override void OnModalMoveResizeEnded()
    {
        base.OnModalMoveResizeEnded();
        if (_embeddedView != null && PlayerHost.Visibility == Visibility.Visible)
            _embeddedView.NotifyModalMoveResizeEnded();
    }

    protected override void OnWindowStateTransitionStarting()
    {
        base.OnWindowStateTransitionStarting();
        _embeddedView?.NotifyWindowStateTransitionStarting();
    }

    public Window HostWindow => this;
    bool IPlayerSurfaceHost.IsEmbedded => true;
    IntPtr IPlayerSurfaceHost.HostHandle => new WindowInteropHelper(this).Handle;

    string IPlayerSurfaceHost.SurfaceTitle
    {
        get => _embeddedSurfaceTitle;
        set => _embeddedSurfaceTitle = value ?? "";
    }

    // 小窗期间主窗口本身就是那颗 16:9 小窗: 播放器的窗口几何直接读写主窗口真实几何;
    // 常规内嵌态仍只记字段, 不把独立播放器默认的 1280×760 套到主窗口上。
    double IPlayerSurfaceHost.SurfaceLeft
    {
        get => _embeddedMiniActive ? Left : _embeddedLeft;
        set { if (_embeddedMiniActive) Left = value; else _embeddedLeft = value; }
    }

    double IPlayerSurfaceHost.SurfaceTop
    {
        get => _embeddedMiniActive ? Top : _embeddedTop;
        set { if (_embeddedMiniActive) Top = value; else _embeddedTop = value; }
    }

    double IPlayerSurfaceHost.SurfaceWidth
    {
        get => _embeddedMiniActive
            ? (ActualWidth > 0 ? ActualWidth : Width)
            : (PlayerHost.ActualWidth > 0 ? PlayerHost.ActualWidth : ActualWidth);
        set { if (_embeddedMiniActive) Width = value; else _embeddedWidth = value; }
    }

    double IPlayerSurfaceHost.SurfaceHeight
    {
        get => _embeddedMiniActive
            ? (ActualHeight > 0 ? ActualHeight : Height)
            : (PlayerHost.ActualHeight > 0 ? PlayerHost.ActualHeight : ActualHeight);
        set { if (_embeddedMiniActive) Height = value; else _embeddedHeight = value; }
    }

    double IPlayerSurfaceHost.SurfaceMinWidth
    {
        get => _embeddedMinWidth;
        set
        {
            _embeddedMinWidth = value;
            if (_embeddedMiniActive || IsEmbeddedPlayerForeground) MinWidth = value;
        }
    }

    double IPlayerSurfaceHost.SurfaceMinHeight
    {
        get => _embeddedMinHeight;
        set
        {
            _embeddedMinHeight = value;
            if (_embeddedMiniActive || IsEmbeddedPlayerForeground) MinHeight = value;
        }
    }
    WindowState IPlayerSurfaceHost.SurfaceState { get => WindowState; set => WindowState = value; }
    WindowStyle IPlayerSurfaceHost.SurfaceStyle { get => WindowStyle; set { /* 主窗口边框始终归主窗口自己管理 */ } }
    bool IPlayerSurfaceHost.SurfaceTopmost
    {
        get => Topmost;
        // 原主界面本来就置顶时, 播放器取消置顶只是取消"播放器加的置顶", 不能把主界面原来的置顶一起抹掉。
        set => Topmost = value || (_embeddedTopmostSaved && _savedMainTopmost);
    }
    Rect IPlayerSurfaceHost.SurfaceRestoreBounds => RestoreBounds;

    bool IPlayerSurfaceHost.MaximizeCoversTaskbar
    {
        get => MaximizeCoversTaskbar;
        set
        {
            MaximizeCoversTaskbar = value;
            if (value)
            {
                _suppressMainPlacementForPlayerChrome = true;
            }
            else
            {
                // 退全屏的状态还原在同一个调用栈里同步完成; 等这一轮消息收尾再恢复主窗口几何采集。
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (_embeddedView is not { IsFullscreenActive: true })
                        _suppressMainPlacementForPlayerChrome = false;
                }));
            }
        }
    }
    bool IPlayerSurfaceHost.SuppressAcrylicActivationSwap { get => SuppressAcrylicActivationSwap; set => SuppressAcrylicActivationSwap = value; }
    bool IPlayerSurfaceHost.BackdropSuspended => BackdropSuspended;
    bool IPlayerSurfaceHost.IsBackdropMaterialActive => IsBackdropMaterialActive;
    void IPlayerSurfaceHost.SetBackdropSuspended(bool suspended) => SetBackdropSuspended(suspended);
    void IPlayerSurfaceHost.ApplyChrome() => ApplyChrome();

    bool IPlayerSurfaceHost.IsSurfaceVisibleToUser =>
        !_warmParked && IsVisible && WindowState != WindowState.Minimized && PlayerHost.Visibility == Visibility.Visible;

    void IPlayerSurfaceHost.RequestShow(PlayerSurface view)
    {
        if (view is PlayerWindow player) Svc.Player.ShowEmbeddedPlayer(player, restoreMini: true);
    }

    void IPlayerSurfaceHost.RequestHide(PlayerSurface view)
    {
        if (view is not PlayerWindow player || !ReferenceEquals(_embeddedView, player)) return;
        CancelPlayerOpenTransition();
        if (_embeddedMiniActive) ExitEmbeddedMiniHost(foreground: false);
        else
        {
            PlayerHost.Visibility = Visibility.Collapsed;
            ResetPlayerHostLayout();
            RestoreMainBaseMinSize();
            RootGrid.Visibility = Visibility.Visible;
        }
        player.NotifySurfaceVisibilityChanged(false);
        Svc.Player.NotifyPresentationChanged();
    }

    void IPlayerSurfaceHost.RequestClose(PlayerSurface view)
    {
        if (view is PlayerWindow player) Svc.Player.CloseEmbeddedPlayer(player);
    }

    // ------------------------------------------------------------ 供 PlayerService 使用的宿主入口

    internal bool IsEmbeddedPlayerForeground =>
        _embeddedView != null && PlayerHost.Visibility == Visibility.Visible && !_embeddedMiniActive;

    internal bool IsEmbeddedMiniActive => _embeddedMiniActive;
    internal bool HasEmbeddedPlayer(PlayerWindow view) => ReferenceEquals(PlayerHost.Content, view);
    internal PlayerWindow? EmbeddedPlayer => _embeddedView;

    internal void ShowEmbeddedPlayer(PlayerWindow view)
    {
        _warmParked = false;
        PlayerHost.IsHitTestVisible = true;
        if (!_embeddedTopmostSaved)
        {
            _savedMainTopmost = Topmost;
            _embeddedTopmostSaved = true;
        }
        if (RootGrid.Visibility == Visibility.Visible && !_embeddedMiniActive)
        {
            _mainBaseMinWidth = MinWidth;
            _mainBaseMinHeight = MinHeight;
        }

        var wasForeground = PlayerHost.Visibility == Visibility.Visible &&
                            RootGrid.Visibility == Visibility.Collapsed && !_embeddedMiniActive;
        // PlayerService.Play 可能已经提前把封面展开动画跑起来了: 这时保留过渡窗口继续跑,
        // 只把真实播放器切到它下面初始化与呈现; 其他重入路径才取消旧动画重来。
        var keepEarlyTransition = _playerRevealOverlay != null && !wasForeground && !_embeddedMiniActive;
        if (!keepEarlyTransition) CancelPlayerOpenTransition();
        if (!ReferenceEquals(_embeddedView, view))
        {
            _embeddedView = view;
            // 暖视图已经挂在同一宿主且做过内嵌准备：复用时不重复 Attach/Prepare（省一轮几何/宿主状态同步）。
            if (!view.IsAttachedTo(this))
            {
                view.AttachHost(this);
                // 视图构造期已按"独立窗口"记下了待兑现的最大化状态; 内嵌主窗口时绝不能把它兑现到主窗口上。
                view.PrepareForEmbeddedHost();
            }
            PlayerHost.Content = view;
        }
        // 从主界面(含后台播放唤回/内嵌页返回)进入播放器时播卡片展开动画;
        // 已在前台/从内嵌小窗还原不重复播。过渡层盖在上方, 真实播放器在下方完成布局与加载遮罩首帧。
        if (!wasForeground && !_embeddedMiniActive)
        {
            if (keepEarlyTransition)
            {
                RevealEmbeddedPlayerForeground(view, wasForeground);
                return;
            }
            if (TryBeginPlayerOpenTransition(view))
            {
                RevealEmbeddedPlayerForeground(view, wasForeground);
                // 直接恢复已存在视图的路径: 视图已经在下方, 趁封面缩放的后段把真实顶栏/右栏淡入替换骨架。
                _ = CrossfadeRevealChromeToRealViewAsync(90, 180);
                return;
            }
        }
        RevealEmbeddedPlayerForeground(view, wasForeground);
    }

    /// <summary>把播放器层切到主窗口前台(布局/显隐/焦点)。打开动画会把这一步推迟到快照盖住窗口之后再调用。</summary>
    private void RevealEmbeddedPlayerForeground(PlayerWindow view, bool wasForeground)
    {
        _embeddedMiniActive = false;
        ResetPlayerHostLayout();
        RestorePlayerMinSize();
        RootGrid.Visibility = Visibility.Collapsed;
        PlayerHost.Visibility = Visibility.Visible;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        view.NotifySurfaceVisibilityChanged(true);
        Activate();
        // 焦点原先可能停在已被收起的主页面控件上; 不把键盘焦点交给播放器视图, 空格/方向键/F 都会失效。
        if (!wasForeground)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (ReferenceEquals(_embeddedView, view) && IsEmbeddedPlayerForeground)
                    view.Focus();
            }));
        }
        Svc.Player.NotifyPresentationChanged();
    }

    internal void BackgroundEmbeddedPlayer(PlayerWindow view)
    {
        if (!ReferenceEquals(_embeddedView, view)) return;
        CancelPlayerOpenTransition();
        if (_embeddedMiniActive)
        {
            ExitEmbeddedMiniHost(foreground: false);
        }
        else
        {
            PlayerHost.Visibility = Visibility.Collapsed;
            ResetPlayerHostLayout();
            RestoreMainBaseMinSize();
            RootGrid.Visibility = Visibility.Visible;
            view.NotifySurfaceVisibilityChanged(false);
        }
        Svc.Player.NotifyPresentationChanged();
    }

    /// <summary>后台播放器被「播放页」/ 内部返回唤回前台。返回 false 表示当前没有可唤回的内嵌会话。</summary>
    internal bool TryShowBackgroundEmbeddedPlayer()
    {
        if (_embeddedView == null || Svc.Player.EmbeddedViewOrNull is not { } view || !ReferenceEquals(view, _embeddedView))
            return false;
        Svc.Player.ShowEmbeddedPlayer(view, restoreMini: true);
        return true;
    }

    /// <summary>启动预热：把 PlayerWindow 挂在主界面下层真实渲染一次（用户看到的是不透明 RootGrid），
    /// 首次点击直接复用同一视图，把 430KB XAML 的模板展开/首次布局/首帧渲染成本移出点击路径。</summary>
    internal void ParkWarmPlayer(PlayerWindow view)
    {
        _embeddedView = null;
        _embeddedMiniActive = false;
        _warmParked = true;
        PlayerHost.Content = view;
        PlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        PlayerHost.VerticalAlignment = VerticalAlignment.Stretch;
        PlayerHost.Width = double.NaN;
        PlayerHost.Height = double.NaN;
        PlayerHost.Margin = new Thickness(0);
        PlayerHost.IsHitTestVisible = false;
        PlayerHost.Visibility = Visibility.Visible;
        Panel.SetZIndex(PlayerHost, -1);
        RootGrid.Visibility = Visibility.Visible;
        // ForegroundWindow 是独立原生浮层 HWND，RootGrid 盖不住它：预热期间必须显式藏掉，
        // 等真正的 ShowEmbeddedPlayer 把 _warmParked 清掉后再由 Reveal 显示。
        view.NotifySurfaceVisibilityChanged(false);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_warmParked && ReferenceEquals(PlayerHost.Content, view))
                view.NotifySurfaceVisibilityChanged(false);
        }));
    }

    /// <summary>单窗口关闭时把已休眠视图从宿主摘下（不触发 Closed/销毁），保留对象给下次打开复用。</summary>
    internal void HibernateEmbeddedPlayer(PlayerWindow view)
    {
        _warmParked = false;
        var ownsHost = ReferenceEquals(PlayerHost.Content, view);
        var wasCurrent = ReferenceEquals(_embeddedView, view) || ownsHost;
        if (wasCurrent) CancelPlayerOpenTransition();
        if (ownsHost && _embeddedMiniActive)
            ExitEmbeddedMiniHost(foreground: false);
        try { view.NotifySurfaceVisibilityChanged(false); } catch { }
        if (ownsHost)
        {
            PlayerHost.Content = null;
            PlayerHost.Visibility = Visibility.Collapsed;
            ResetPlayerHostLayout();
            RestoreMainBaseMinSize();
            RootGrid.Visibility = Visibility.Visible;
        }
        if (ReferenceEquals(_embeddedView, view))
        {
            _embeddedView = null;
            _embeddedMiniActive = false;
            if (_embeddedTopmostSaved)
            {
                _embeddedTopmostSaved = false;
                Topmost = _savedMainTopmost;
            }
        }
        Svc.Player.NotifyPresentationChanged();
    }

    /// <summary>视图完成原生拆解后, 由 PlayerService 调用: 摘掉内容、恢复主界面、恢复主窗口置顶状态。</summary>
    internal void FinishEmbeddedPlayerClose(PlayerWindow view)
    {
        var ownsHost = ReferenceEquals(PlayerHost.Content, view);
        var wasCurrent = ReferenceEquals(_embeddedView, view) || ownsHost;
        // 旧视图拆解收尾不能取消新会话正在跑的入场过渡。
        if (wasCurrent) CancelPlayerOpenTransition();
        // 兜底: 若视图在小窗态被直接摘除而未经 RequestHide, 先把主窗口几何/边框还原回去。
        if (ownsHost && _embeddedMiniActive)
            ExitEmbeddedMiniHost(foreground: false);
        if (ownsHost)
        {
            PlayerHost.Content = null;
            PlayerHost.Visibility = Visibility.Collapsed;
            ResetPlayerHostLayout();
            RestoreMainBaseMinSize();
            RootGrid.Visibility = Visibility.Visible;
        }
        if (ReferenceEquals(_embeddedView, view))
        {
            _embeddedView = null;
            _embeddedMiniActive = false;
            if (_embeddedTopmostSaved)
            {
                _embeddedTopmostSaved = false;
                Topmost = _savedMainTopmost;
            }
            // 已经切到独立窗口/新内嵌会话时，宿主显隐归新路径或主界面自己管。
            if (!ownsHost && PlayerHost.Content == null)
            {
                PlayerHost.Visibility = Visibility.Collapsed;
                ResetPlayerHostLayout();
                RestoreMainBaseMinSize();
                RootGrid.Visibility = Visibility.Visible;
            }
        }
        view.NotifyClosed();
        Svc.Player.NotifyPresentationChanged();
    }

    private void ResetPlayerHostLayout()
    {
        _embeddedMiniActive = false;
        PlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        PlayerHost.VerticalAlignment = VerticalAlignment.Stretch;
        PlayerHost.Width = double.NaN;
        PlayerHost.Height = double.NaN;
        PlayerHost.Margin = new Thickness(0);
        Panel.SetZIndex(PlayerHost, 70);
    }

    private void RestorePlayerMinSize()
    {
        MinWidth = _embeddedMinWidth;
        MinHeight = _embeddedMinHeight;
    }

    private void RestoreMainBaseMinSize()
    {
        MinWidth = _mainBaseMinWidth;
        MinHeight = _mainBaseMinHeight;
    }

    // ------------------------------------------------------------ 内嵌小窗(主窗口自身缩成 16:9 置顶小窗, 不建第二个顶层窗口)
    //
    // 不改 PlayerHost 父容器(避免 HwndHost / mpv wid 重建): 进入小窗时把主界面 RootGrid 整个收起,
    // 让 PlayerHost 铺满主窗口, 再把主窗口自身缩成目标 16:9 矩形、置顶、关掉 WindowChrome 顶部 Caption 区。
    // 这样小窗就是一颗真正的桌面悬浮窗: 可以用 SetWindowPos 拖到任意位置(不被主界面范围夹住)、浮在别的窗口上面,
    // 主界面仍与小窗共用同一个 HWND。退出小窗时按快照还原主窗口的常规矩形、最大化状态、最小尺寸与置顶。

    internal void EnterEmbeddedMiniHost(Rect rect)
    {
        CancelPlayerOpenTransition();
        if (!_embeddedMiniActive)
        {
            CaptureNormalMainPlacement();
            _miniSavedWindowState = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            var rb = RestoreBounds;
            _miniSavedNormalRect = _miniSavedWindowState == WindowState.Maximized && rb.Width > 0 && rb.Height > 0
                ? rb
                : new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);

            var chrome = WindowChrome.GetWindowChrome(this);
            if (chrome != null)
            {
                _miniSavedCaptionHeight = chrome.CaptionHeight;
                // 顶部 20px Caption 会吃掉自绘拖动带的鼠标消息并触发双击最大化; 小窗里拖动由小窗拖动带负责。
                chrome.CaptionHeight = 0;
            }
        }

        // 先置位再改几何: 小窗期间主窗口的 SizeChanged/LocationChanged/StateChanged 一律不进主界面位置记忆。
        _embeddedMiniActive = true;
        _mainPlacementTimer?.Stop();

        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        MinWidth = Math.Min(_embeddedMinWidth, rect.Width);
        MinHeight = Math.Min(_embeddedMinHeight, rect.Height);

        PlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        PlayerHost.VerticalAlignment = VerticalAlignment.Stretch;
        PlayerHost.Width = double.NaN;
        PlayerHost.Height = double.NaN;
        PlayerHost.Margin = new Thickness(0);
        Panel.SetZIndex(PlayerHost, 70);

        Width = rect.Width;
        Height = rect.Height;
        Left = rect.X;
        Top = rect.Y;

        RootGrid.Visibility = Visibility.Collapsed;
        PlayerHost.Visibility = Visibility.Visible;
        if (_embeddedView != null) _embeddedView.NotifySurfaceVisibilityChanged(true);
        Svc.Player.NotifyPresentationChanged();
    }

    internal void ExitEmbeddedMiniHost(bool foreground)
    {
        if (_embeddedMiniActive)
        {
            // 还原全程保持 _embeddedMiniActive=true, 主窗口几何采集一直关到最后一步。
            _mainPlacementTimer?.Stop();
            var restoreRect = _miniSavedNormalRect;
            var restoreState = _miniSavedWindowState;

            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;

            var chrome = WindowChrome.GetWindowChrome(this);
            if (chrome != null) chrome.CaptionHeight = _miniSavedCaptionHeight;

            PlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            PlayerHost.VerticalAlignment = VerticalAlignment.Stretch;
            PlayerHost.Width = double.NaN;
            PlayerHost.Height = double.NaN;
            PlayerHost.Margin = new Thickness(0);
            Panel.SetZIndex(PlayerHost, 70);

            if (foreground) RestorePlayerMinSize();
            else RestoreMainBaseMinSize();

            if (restoreRect.Width > 0 && restoreRect.Height > 0)
            {
                Width = restoreRect.Width;
                Height = restoreRect.Height;
                Left = restoreRect.X;
                Top = restoreRect.Y;
            }
            if (restoreState == WindowState.Maximized)
                WindowState = WindowState.Maximized;

            _embeddedMiniActive = false;
            EnsureMainWindowVisible();
        }

        _embeddedMiniActive = false;
        if (foreground)
        {
            RootGrid.Visibility = Visibility.Collapsed;
            PlayerHost.Visibility = Visibility.Visible;
            RestorePlayerMinSize();
            if (_embeddedView != null) _embeddedView.NotifySurfaceVisibilityChanged(true);
        }
        else
        {
            PlayerHost.Visibility = Visibility.Collapsed;
            RootGrid.Visibility = Visibility.Visible;
            RestoreMainBaseMinSize();
            if (_embeddedTopmostSaved) Topmost = _savedMainTopmost;
            if (_embeddedView != null) _embeddedView.NotifySurfaceVisibilityChanged(false);
        }
        Svc.Player.NotifyPresentationChanged();
    }

    /// <summary>托盘「显示主界面」入口: 若正停在小窗, 先退出小窗再把播放器转后台, 露出主界面页面。</summary>
    internal void RestoreMainUiFromMini()
    {
        if (!_embeddedMiniActive || _embeddedView == null) return;
        _embeddedView.ExitMiniWindowForRestore();
        if (_embeddedView != null && !_embeddedMiniActive)
            BackgroundEmbeddedPlayer(_embeddedView);
    }

    // ------------------------------------------------------------ 播放器打开内嵌页 / 返回

    /// <summary>ShowEmbeddedPage 开头调用: 若当前是播放器前景, 让播放器转入后台并记下"返回时回到播放器"。</summary>
    private void PrepareEmbeddedPageOverPlayer()
    {
        if (IsEmbeddedPlayerForeground && _embeddedView != null)
        {
            BackgroundEmbeddedPlayer(_embeddedView);
            _embeddedReturnToPlayer = true;
        }
    }

    /// <summary>内嵌页返回栈为空时: 如果它最初是从播放器点进来的, 回到仍存活的内嵌播放器。</summary>
    private bool TryReturnToEmbeddedPlayer()
    {
        if (!_embeddedReturnToPlayer) return false;
        if (!TryShowBackgroundEmbeddedPlayer()) return false;
        _embeddedReturnToPlayer = false;
        return true;
    }

    private void ClearEmbeddedReturnToPlayer() => _embeddedReturnToPlayer = false;

    /// <summary>主界面快捷键/侧键: 播放器前景或小窗时由播放器视图处理, 主窗口必须让路。</summary>
    internal bool ShouldSkipMainWindowInput =>
        _embeddedView != null && PlayerHost.Visibility == Visibility.Visible;
}
