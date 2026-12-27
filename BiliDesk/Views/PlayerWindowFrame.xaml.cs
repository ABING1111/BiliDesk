using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BiliDesk.Helpers;

namespace BiliDesk.Views;

/// <summary>
/// 独立播放器窗口外壳: 只承载 <see cref="PlayerWindow"/> 视图并实现窗口级宿主契约。
/// 单窗口模式不会创建本类; 两种模式共享同一份播放器逻辑, 避免行为分叉。
/// </summary>
public partial class PlayerWindowFrame : FluentWindow, IPlayerSurfaceHost
{
    public PlayerWindow View { get; }

    public PlayerWindowFrame() : this(new PlayerWindow()) { }

    public PlayerWindowFrame(PlayerWindow view)
    {
        InitializeComponent();
        // 独立播放窗口同样可能把焦点交给窗口自身/普通容器（非文本元素）：
        // 拼音模式下按 F/空格 须直接走快捷键，不能进屏幕左上角的拼写候选。
        ImeGuard.Attach(this);
        // 外壳背景在构造期就给主题实色(不等到 SourceInitialized 的 ApplyChrome),
        // 配合视图初始的不透明加载遮罩, 独立窗口首帧不会闪系统默认白底。
        try
        {
            Background = (Brush)FindResource(ThemeService.Instance.IsDark ? "WindowSolidDarkBrush" : "WindowSolidLightBrush");
        }
        catch { /* SourceInitialized 的 ApplyChrome 还会再兜一次 */ }
        View = view;
        // 独立窗口只缩信息栏: 视图自己把 InfoPanel 登记进 UiScale, 外壳整窗不参与缩放。
        Content = view;
        view.AttachHost(this);
        if (view.StartupLocation == WindowStartupLocation.Manual)
            WindowStartupLocation = WindowStartupLocation.Manual;

        SourceInitialized += (_, _) => View.NotifySourceInitialized();
        Deactivated += (_, _) => View.NotifyDeactivated();
        LocationChanged += (_, _) => View.NotifyLocationChanged();
    }

    protected override FrameworkElement? ScaleRoot => null;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        View.NotifyStateChanged();
    }

    protected override void OnModalResizeStarted()
    {
        base.OnModalResizeStarted();
        View.NotifyModalResizeStarted();
    }

    protected override void OnModalMoveResizeEnded()
    {
        base.OnModalMoveResizeEnded();
        View.NotifyModalMoveResizeEnded();
    }

    protected override void OnWindowStateTransitionStarting()
    {
        base.OnWindowStateTransitionStarting();
        View.NotifyWindowStateTransitionStarting();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        View.HandleClosingRequest(e);
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        View.NotifyClosed();
        base.OnClosed(e);
    }

    // ------------------------------------------------------------ IPlayerSurfaceHost: 独立窗口实现

    public Window HostWindow => this;
    public bool IsEmbedded => false;
    public IntPtr HostHandle => new WindowInteropHelper(this).Handle;

    public string SurfaceTitle
    {
        get => Title;
        set => Title = value ?? "";
    }

    public double SurfaceLeft { get => Left; set => Left = value; }
    public double SurfaceTop { get => Top; set => Top = value; }
    public double SurfaceWidth { get => Width; set => Width = value; }
    public double SurfaceHeight { get => Height; set => Height = value; }
    public double SurfaceMinWidth { get => MinWidth; set => MinWidth = value; }
    public double SurfaceMinHeight { get => MinHeight; set => MinHeight = value; }
    public WindowState SurfaceState { get => WindowState; set => WindowState = value; }
    public WindowStyle SurfaceStyle { get => WindowStyle; set => WindowStyle = value; }
    public bool SurfaceTopmost { get => Topmost; set => Topmost = value; }
    public Rect SurfaceRestoreBounds => RestoreBounds;

    public new bool MaximizeCoversTaskbar { get => base.MaximizeCoversTaskbar; set => base.MaximizeCoversTaskbar = value; }
    public new bool SuppressAcrylicActivationSwap { get => base.SuppressAcrylicActivationSwap; set => base.SuppressAcrylicActivationSwap = value; }
    public new bool BackdropSuspended => base.BackdropSuspended;
    public new bool IsBackdropMaterialActive => base.IsBackdropMaterialActive;
    public new void SetBackdropSuspended(bool suspended) => base.SetBackdropSuspended(suspended);
    public new void ApplyChrome() => base.ApplyChrome();

    public bool IsSurfaceVisibleToUser => IsVisible && WindowState != WindowState.Minimized;
    public void RequestShow(PlayerSurface view)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        Activate();
    }

    public void RequestHide(PlayerSurface view) => Hide();
    public void RequestClose(PlayerSurface view) => Close();
}
