using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Services;

namespace BiliDesk.Views;

/// <summary>
/// 播放器视图的宿主契约。独立窗口模式由 <see cref="PlayerWindowFrame"/> 实现,
/// 单窗口模式由 <see cref="MainWindow"/> 实现 —— 播放器业务代码只认这一层,
/// 不再直接依赖 WPF Window 的句柄/状态/生命周期。
/// </summary>
public interface IPlayerSurfaceHost
{
    Window HostWindow { get; }
    bool IsEmbedded { get; }
    IntPtr HostHandle { get; }

    string SurfaceTitle { get; set; }
    double SurfaceLeft { get; set; }
    double SurfaceTop { get; set; }
    double SurfaceWidth { get; set; }
    double SurfaceHeight { get; set; }
    double SurfaceMinWidth { get; set; }
    double SurfaceMinHeight { get; set; }
    WindowState SurfaceState { get; set; }
    WindowStyle SurfaceStyle { get; set; }
    bool SurfaceTopmost { get; set; }
    Rect SurfaceRestoreBounds { get; }

    bool MaximizeCoversTaskbar { get; set; }
    bool SuppressAcrylicActivationSwap { get; set; }
    bool BackdropSuspended { get; }
    bool IsBackdropMaterialActive { get; }
    void SetBackdropSuspended(bool suspended);
    void ApplyChrome();

    bool IsSurfaceVisibleToUser { get; }
    void RequestShow(PlayerSurface view);
    void RequestHide(PlayerSurface view);
    void RequestClose(PlayerSurface view);
}

/// <summary>
/// 播放器视图基类(UserControl): 独立窗口与内嵌主窗口两种宿主共用同一份播放器界面与逻辑。
///
/// 为什么从 Window 改成 UserControl:
///   WPF 的 Window 不能被放进另一棵可视树, 若沿用 Window + SetParent 只是把两个顶层窗
///   硬拼成一个, 全屏/最大化/关闭拆解/任务栏语义都会继续互相打架。真正单窗口要求播放器
///   本身就是主窗口界面的一部分, 只把原生视频宿主与覆盖层挂在主窗口 HWND 下。
///
/// 这里集中提供原 PlayerWindow 用到的窗口级门面(WindowState/Topmost/Close 等),
/// 所有实际动作转发给 <see cref="IPlayerSurfaceHost"/>。两种宿主:
///   · <see cref="PlayerWindowFrame"/>: 原独立播放窗口, 行为保持不变;
///   · <see cref="MainWindow"/>: 单窗口模式, 播放器层固定在主窗口内, 不建第二个顶层窗口。
/// </summary>
public abstract class PlayerSurface : UserControl, IWindowStateTransitionAware
{
    private IPlayerSurfaceHost? _host;
    private string _surfaceTitle = "BiliDesk 播放器";
    private double _pendingLeft = double.NaN;
    private double _pendingTop = double.NaN;
    private double _pendingWidth = double.NaN;
    private double _pendingHeight = double.NaN;
    private double _pendingMinWidth = 840;
    private double _pendingMinHeight = 600;
    private WindowState _pendingState = WindowState.Normal;
    private WindowStyle _pendingStyle = WindowStyle.None;
    private bool _pendingTopmost;
    private WindowStartupLocation _pendingStartup = WindowStartupLocation.CenterScreen;

    protected PlayerSurface()
    {
        UiTextScale.EnsureInitialized();
        ImeGuard.Attach(this);
        Focusable = true;
        FontFamily = UiFont.Current;
        SetResourceReference(FontSizeProperty, UiTextScale.BaseKey);
        // 构造时就给视图实色底: 独立窗口 Show() 到首次 Loaded/ApplyChrome 之间不能露默认白底。
        ApplySurfaceBackgroundChrome();
        Loaded += OnSurfaceLoaded;
        Unloaded += OnSurfaceUnloaded;
        UiFont.Changed += OnSurfaceUiFontChanged;
    }

    /// <summary>当前宿主; 尚未挂载时为 null(独立模式构造期会先记下几何, 挂载后落到窗口上)。</summary>
    protected IPlayerSurfaceHost? SurfaceHost => _host;
    public bool IsEmbeddedSurface => _host is { IsEmbedded: true };
    public bool IsStandaloneSurface => _host is { IsEmbedded: false };
    public Window HostWindow => _host?.HostWindow ?? throw new InvalidOperationException("播放器视图尚未挂载宿主窗口");
    public Window? HostWindowOrNull => _host?.HostWindow;
    public IntPtr HostHandle => _host?.HostHandle ?? IntPtr.Zero;
    public bool IsActive => _host?.HostWindow.IsActive == true;

    /// <summary>本视图参与软件缩放的根元素; 播放器只缩右侧信息栏, 由派生类覆写。</summary>
    protected virtual FrameworkElement? ScaleRoot => null;

    public void AttachHost(IPlayerSurfaceHost host)
    {
        if (ReferenceEquals(_host, host)) return;
        _host = host;
        if (double.IsFinite(_pendingWidth)) host.SurfaceWidth = _pendingWidth;
        if (double.IsFinite(_pendingHeight)) host.SurfaceHeight = _pendingHeight;
        if (double.IsFinite(_pendingLeft)) host.SurfaceLeft = _pendingLeft;
        if (double.IsFinite(_pendingTop)) host.SurfaceTop = _pendingTop;
        host.SurfaceMinWidth = _pendingMinWidth;
        host.SurfaceMinHeight = _pendingMinHeight;
        host.SurfaceTitle = _surfaceTitle;
        host.SurfaceStyle = _pendingStyle;
        host.SurfaceState = _pendingState;
        host.SurfaceTopmost = _pendingTopmost;
        host.HostWindow.Deactivated += OnHostDeactivated;
        host.HostWindow.StateChanged += OnHostStateChanged;
        host.HostWindow.LocationChanged += OnHostLocationChanged;
        host.HostWindow.DpiChanged += OnHostDpiChanged;
        if (host.HostWindow.IsLoaded || host.HostHandle != IntPtr.Zero)
            Dispatcher.BeginInvoke(new Action(NotifySourceInitialized));
    }

    private void OnHostDeactivated(object? sender, EventArgs e) => NotifyDeactivated();
    private void OnHostStateChanged(object? sender, EventArgs e) => NotifyStateChanged();
    private void OnHostLocationChanged(object? sender, EventArgs e) => LocationChanged?.Invoke(this, EventArgs.Empty);
    private void OnHostDpiChanged(object sender, DpiChangedEventArgs e) => DpiChanged?.Invoke(this, e);

    internal bool IsAttachedTo(IPlayerSurfaceHost host) => ReferenceEquals(_host, host);

    internal void NotifySourceInitialized() => SourceInitialized?.Invoke(this, EventArgs.Empty);
    internal void NotifyDeactivated() => Deactivated?.Invoke(this, EventArgs.Empty);
    internal void NotifyStateChanged() => NotifyWindowStateChanged();
    internal void NotifyLocationChanged() => LocationChanged?.Invoke(this, EventArgs.Empty);
    private bool _closedNotified;

    /// <summary>Closed 只触发一次：旧内嵌视图被新会话顶替后，拆解完成与宿主 Close 可能先后各通知一次。</summary>
    internal void NotifyClosed()
    {
        if (_closedNotified) return;
        _closedNotified = true;
        Closed?.Invoke(this, EventArgs.Empty);
    }
    internal void NotifyWindowStateTransitionStarting() => OnWindowStateTransitionStarting();
    internal void NotifyModalResizeStarted() => OnModalResizeStarted();
    internal void NotifyModalMoveResizeEnded() => OnModalMoveResizeEnded();

    public event EventHandler? SourceInitialized;
    public event EventHandler? Deactivated;
    public event EventHandler? Closed;
    public event EventHandler? LocationChanged;
    public event EventHandler<DpiChangedEventArgs>? DpiChanged;

    protected virtual void NotifyWindowStateChanged() { }
    protected virtual void OnModalResizeStarted() { }
    protected virtual void OnModalMoveResizeEnded() { }
    protected virtual void OnWindowStateTransitionStarting() { }
    void IWindowStateTransitionAware.OnWindowStateTransitionStarting() => OnWindowStateTransitionStarting();

    // ------------------------------------------------------------ 窗口级门面

    public string Title
    {
        get => _host?.SurfaceTitle ?? _surfaceTitle;
        set
        {
            _surfaceTitle = value ?? "";
            if (_host != null) _host.SurfaceTitle = _surfaceTitle;
        }
    }

    /// <summary>独立窗口的几何(隐藏 FrameworkElement 的同名布局属性): 视图自身始终拉伸填满宿主。</summary>
    public new double Width
    {
        get => _host?.SurfaceWidth ?? _pendingWidth;
        set { _pendingWidth = value; if (_host != null) _host.SurfaceWidth = value; }
    }

    public new double Height
    {
        get => _host?.SurfaceHeight ?? _pendingHeight;
        set { _pendingHeight = value; if (_host != null) _host.SurfaceHeight = value; }
    }

    public new double MinWidth
    {
        get => _host?.SurfaceMinWidth ?? _pendingMinWidth;
        set { _pendingMinWidth = value; if (_host != null) _host.SurfaceMinWidth = value; }
    }

    public new double MinHeight
    {
        get => _host?.SurfaceMinHeight ?? _pendingMinHeight;
        set { _pendingMinHeight = value; if (_host != null) _host.SurfaceMinHeight = value; }
    }

    public double Left
    {
        get => _host?.SurfaceLeft ?? _pendingLeft;
        set { _pendingLeft = value; if (_host != null) _host.SurfaceLeft = value; }
    }

    public double Top
    {
        get => _host?.SurfaceTop ?? _pendingTop;
        set { _pendingTop = value; if (_host != null) _host.SurfaceTop = value; }
    }

    public WindowState WindowState
    {
        get => _host?.SurfaceState ?? _pendingState;
        set { _pendingState = value; if (_host != null) _host.SurfaceState = value; }
    }

    public WindowStyle WindowStyle
    {
        get => _host?.SurfaceStyle ?? _pendingStyle;
        set { _pendingStyle = value; if (_host != null) _host.SurfaceStyle = value; }
    }

    public bool Topmost
    {
        get => _host?.SurfaceTopmost ?? _pendingTopmost;
        set { _pendingTopmost = value; if (_host != null) _host.SurfaceTopmost = value; }
    }

    public WindowStartupLocation WindowStartupLocation
    {
        get => _pendingStartup;
        set => _pendingStartup = value;
    }

    public WindowStartupLocation StartupLocation => _pendingStartup;

    public Rect RestoreBounds => _host?.SurfaceRestoreBounds
        ?? new Rect(double.IsNaN(_pendingLeft) ? 0 : _pendingLeft,
                    double.IsNaN(_pendingTop) ? 0 : _pendingTop,
                    double.IsFinite(_pendingWidth) ? _pendingWidth : 1280,
                    double.IsFinite(_pendingHeight) ? _pendingHeight : 760);

    public void Close() => _host?.RequestClose(this);
    public void Show() => _host?.RequestShow(this);
    public void Hide() => _host?.RequestHide(this);
    public void Activate() => _host?.RequestShow(this);

    // ------------------------------------------------------------ FluentWindow 能力转发

    internal bool MaximizeCoversTaskbar
    {
        get => _host?.MaximizeCoversTaskbar ?? false;
        set { if (_host != null) _host.MaximizeCoversTaskbar = value; }
    }

    internal bool SuppressAcrylicActivationSwap
    {
        get => _host?.SuppressAcrylicActivationSwap ?? false;
        set { if (_host != null) _host.SuppressAcrylicActivationSwap = value; }
    }

    internal bool BackdropSuspended => _host?.BackdropSuspended ?? false;
    internal bool IsBackdropMaterialActive => _host?.IsBackdropMaterialActive ?? false;
    internal void SetBackdropSuspended(bool suspended) => _host?.SetBackdropSuspended(suspended);

    internal void ApplyChrome()
    {
        _host?.ApplyChrome();
        ApplySurfaceBackgroundChrome();
    }

    private void ApplySurfaceBackgroundChrome()
    {
        try
        {
            Background = (Brush)FindResource(ThemeService.Instance.IsDark ? "WindowSolidDarkBrush" : "WindowSolidLightBrush");
        }
        catch { /* 资源还没就绪时保持当前底色 */ }
    }

    /// <summary>内嵌模式下宿主隐藏(切页/最小化/托盘), 覆盖层 HWND 必须跟着明确藏掉。</summary>
    internal bool IsSurfaceShownToUser => _host?.IsSurfaceVisibleToUser ?? IsVisible;

    // ------------------------------------------------------------ 生命周期辅助

    private void OnSurfaceLoaded(object? sender, RoutedEventArgs e)
    {
        FontFamily = UiFont.Current;
        SetResourceReference(FontSizeProperty, UiTextScale.BaseKey);
        var root = ScaleRoot;
        if (root != null) UiScale.Register(root);
        ApplySurfaceBackgroundChrome();
    }

    private void OnSurfaceUnloaded(object? sender, RoutedEventArgs e)
    {
        UiScale.Unregister(ScaleRoot);
    }

    private void OnSurfaceUiFontChanged() => FontFamily = UiFont.Current;

    /// <summary>拆解结束、宿主已可摘除本视图时调用: 释放公共订阅(各业务 partial 在 Closed 里退自己的)。</summary>
    internal void DetachHost()
    {
        var host = _host;
        if (host != null)
        {
            host.HostWindow.Deactivated -= OnHostDeactivated;
            host.HostWindow.StateChanged -= OnHostStateChanged;
            host.HostWindow.LocationChanged -= OnHostLocationChanged;
            host.HostWindow.DpiChanged -= OnHostDpiChanged;
        }
        UiFont.Changed -= OnSurfaceUiFontChanged;
        UiScale.Unregister(ScaleRoot);
    }
}
