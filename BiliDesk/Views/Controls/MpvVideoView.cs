using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using BiliDesk.Helpers;

namespace BiliDesk.Views.Controls;

/// <summary>
/// libmpv 的视频宿主控件（替代 LibVLCSharp.WPF.VideoView）。
///
/// 结构（与旧 VideoView 同款 airspace 方案，PlayerWindow 的既有集成逻辑才能平移）：
///   · 本控件自己是 <see cref="HwndHost"/>：在 WPF 树里是一块原生子窗口（类名 "Static"，由
///     <see cref="BuildWindowCore"/> 创建）。把 <see cref="HostHandle"/> 作为 mpv 的 wid 传进去，
///     mpv 会在这个窗口下面再建自己的渲染子窗口；
///   · XAML 的 <see cref="Content"/>（弹幕层 + 控制栏 + 遮罩）被搬进一个独立的透明 WPF 顶层窗口
///     <see cref="ForegroundWindow"/>，用屏幕坐标铺在视频区之上（原生 HWND 盖不住 WPF 元素，
///     所以反过来让浮层窗口盖在视频 HWND 上面）。
///   · 浮层窗口自己会跟随 VideoView 的位置/大小；一旦被外部 SetParent 成主窗口的子 HWND
///     （PlayerWindow 的 IntegrateVideoOverlayIntoWindow 就是这么做的），检测到有父窗口后
///     本控件就不再动它的几何，交给主窗口按布局坐标同步。
///
/// 与 LibVLCSharp 的区别：
///   · 不引用 LibVLC / 任何媒体库；只负责"给 mpv 一个 HWND + 给浮层一个宿主窗口"；
///   · 浮层窗口里没有库自己的对齐订阅（不需要再反射拆除），几何同步只此一处；
///   · 没有 MediaPlayer 属性：由上层（PlayerWindow）拿 <see cref="HostHandle"/> 初始化 MpvPlayerEngine。
/// </summary>
[ContentProperty(nameof(Content))]
public sealed class MpvVideoView : HwndHost, IDisposable
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;

    private IntPtr _hwnd;
    private Window? _overlay;
    private UIElement? _content;
    private bool _loaded;
    private bool _ownerAssigned;
    private bool _disposed;
    private double _lastLeft = double.NaN, _lastTop = double.NaN, _lastW = double.NaN, _lastH = double.NaN;

    /// <summary>暖池预热期间禁止显示浮层窗口：避免视图 Loaded 时把 ForegroundWindow 弹到主界面上。</summary>
    internal bool SuppressOverlayShow { get; set; }

    /// <summary>原生宿主窗口句柄（传给 mpv 的 <c>wid</c>）。窗口未建好时是 <see cref="IntPtr.Zero"/>。</summary>
    public IntPtr HostHandle => _hwnd;

    /// <summary>承载弹幕/控制栏的透明浮层窗口；创建前或释放后为 null。</summary>
    public Window? ForegroundWindow => _overlay;

    /// <summary>浮层窗口里显示的内容（XAML 的直接子元素）。</summary>
    public UIElement? Content
    {
        get => _content;
        set
        {
            if (ReferenceEquals(_content, value)) return;
            var old = _content;
            _content = value;
            if (value != null) EnsureOverlay();
            if (_overlay != null)
            {
                if (old != null && ReferenceEquals(_overlay.Content, old)) _overlay.Content = null;
                if (value != null)
                {
                    TryAssignOwner(_overlay);
                    AttachContentToOverlay();
                }
                if (value != null) TryShowOverlayIfReady();
            }
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwnd = CreateWindowEx(0, "Static", "", WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0, 0, 0, 0, hwndParent.Handle, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("MpvVideoView: 创建原生宿主窗口失败。");
        // 系统 "Static" 窗口的默认类背景是白色: HwndHost 一挂上来就会先刷一帧白底,
        // 打开/关闭播放器(以及加载遮罩淡入、宿主重排)时视频区就会闪出一整块白色页面。
        // 必须在返回句柄前就把宿主窗口(和 HwndHost 父窗口)的类背景刷治成近黑底 ——
        // 不能等 Loaded 回调或首帧/Vout 再补, 那时白底已经画到屏幕上了。
        // 这里只能改类背景刷, 不能在这里子类化窗口过程: HwndHost 随后还会用自己的
        // HwndSubclass 包一层, 提前子类化会让两层的 previous 互相指向对方, 形成递归;
        // 细粒度子类化交给 Loaded 之后的 VideoBackdropInterop.EnsureLetterboxVideoHost。
        VideoBackdropInterop.PaintClassBackgroundLetterbox(_hwnd);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero && IsWindow(hwnd.Handle))
        {
            try { DestroyWindow(hwnd.Handle); } catch { }
        }
        _hwnd = IntPtr.Zero;
        DisposeOverlay();
    }

    public MpvVideoView()
    {
        Loaded += OnViewLoaded;
        Unloaded += OnViewUnloaded;
        IsVisibleChanged += OnViewIsVisibleChanged;
        LayoutUpdated += OnViewLayoutUpdated;
        SizeChanged += OnViewSizeChanged;
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        _loaded = true;
        EnsureOverlay();
        if (_content != null) AttachContentToOverlay();
        if (_overlay != null) TryAssignOwner(_overlay);
        TryShowOverlayIfReady();
        UpdateOverlayBounds(force: true);
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
    }

    private void OnViewIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_disposed || _overlay == null) return;
        if (IsOverlayReparented()) return; // 集成进 PlayerWindow 之后由它管显隐
        if (IsVisible) EnsureOverlayShown();
        else HideOverlay();
    }

    private void OnViewLayoutUpdated(object? sender, EventArgs e) => UpdateOverlayBounds(force: false);

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverlayBounds(force: true);

    private void EnsureOverlay()
    {
        if (_disposed || _overlay != null) return;
        var w = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            // 独立存在期间（尚未被 PlayerWindow 集成为子 HWND）必须盖在主窗口之上：
            // 光靠 Owner 在部分 Z 序下仍会落到主窗口后面（wpfvideoprobe 实测 WindowFromPoint 命中主窗口），
            // Topmost 与旧 LibVLCSharp ForegroundWindow 的顶层浮层语义一致；集成成 WS_CHILD 后不再影响。
            Topmost = true,
            Title = "BiliDesk Overlay",
            Focusable = true,
        };
        // 浮层窗口自己会抢焦点(点击视频区/弹幕输入区): 非文本焦点必须关 IME，
        // 否则拼音模式下 F/空格 会变成屏幕左上角拼写候选而不是全屏/暂停。
        ImeGuard.Attach(w);
        try
        {
            if (!ReferenceEquals(Window.GetWindow(this), w)) TryAssignOwner(w);
        }
        catch { /* Owner 设置失败时退化为无主浮层，仍可工作 */ }
        w.IsVisibleChanged += (_, _) =>
        {
            if (ReferenceEquals(_overlay, w) && w.IsVisible) UpdateOverlayBounds(force: true);
        };
        _overlay = w;
    }

    /// <summary>给浮层设 Owner（只设一次；主窗口尚未显示时 WPF 也允许先挂 Owner）。</summary>
    private void TryAssignOwner(Window overlay)
    {
        if (_ownerAssigned || _disposed) return;
        try
        {
            var owner = Window.GetWindow(this);
            if (owner == null || ReferenceEquals(owner, overlay)) return;
            overlay.Owner = owner;
            _ownerAssigned = true;
        }
        catch { /* 保持无主浮层 */ }
    }

    /// <summary>控件已 Loaded 且可见才真正 Show 浮层；未就绪时由 Loaded/IsVisibleChanged 补齐。</summary>
    private void TryShowOverlayIfReady()
    {
        if (SuppressOverlayShow) return;
        if (_disposed || _overlay == null || _content == null || !_loaded || !IsVisible) return;
        EnsureOverlayShown();
    }

    private void AttachContentToOverlay()
    {
        if (_overlay == null || _content == null) return;
        if (!ReferenceEquals(_overlay.Content, _content)) _overlay.Content = _content;
    }

    private void EnsureOverlayShown()
    {
        if (_overlay == null || _disposed || SuppressOverlayShow) return;
        if (IsOverlayReparented())
        {
            if (!_overlay.IsVisible) _overlay.Show();
            return;
        }
        if (!_overlay.IsVisible)
        {
            _lastLeft = _lastTop = _lastW = _lastH = double.NaN;
            UpdateOverlayBounds(force: true);
            _overlay.Show();
            UpdateOverlayBounds(force: true);
        }
    }

    private void HideOverlay()
    {
        if (_overlay == null) return;
        try { if (_overlay.IsVisible) _overlay.Hide(); } catch { }
    }

    private bool IsOverlayReparented()
    {
        if (_overlay == null) return false;
        try
        {
            var hwnd = new WindowInteropHelper(_overlay).Handle;
            return hwnd != IntPtr.Zero && GetParent(hwnd) != IntPtr.Zero;
        }
        catch { return false; }
    }

    /// <summary>
    /// 未被集成时按屏幕坐标把浮层铺到本控件上。集成（SetParent 成子窗口）之后本方法自动让位。
    /// </summary>
    private void UpdateOverlayBounds(bool force)
    {
        if (_disposed || _overlay == null || !_loaded || !IsVisible) return;
        if (IsOverlayReparented()) return;
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0) return;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            if (dpi.DpiScaleX <= 0 || dpi.DpiScaleY <= 0) return;
            var screen = PointToScreen(new Point(0, 0));
            var left = screen.X / dpi.DpiScaleX;
            var top = screen.Y / dpi.DpiScaleY;
            var w = ActualWidth;
            var h = ActualHeight;
            if (!force
                && Math.Abs(left - _lastLeft) < 0.4 && Math.Abs(top - _lastTop) < 0.4
                && Math.Abs(w - _lastW) < 0.4 && Math.Abs(h - _lastH) < 0.4)
                return;
            _lastLeft = left;
            _lastTop = top;
            _lastW = w;
            _lastH = h;
            _overlay.Left = left;
            _overlay.Top = top;
            _overlay.Width = w;
            _overlay.Height = h;
        }
        catch { /* 可视树/窗口正在切换时下一拍再同步 */ }
    }

    /// <summary>释放浮层窗口与内容（PlayerWindow 关闭路径调用；可重复调用）。</summary>
    public new void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeOverlay();
        try { base.Dispose(); } catch { }
        GC.SuppressFinalize(this);
    }

    private void DisposeOverlay()
    {
        var w = _overlay;
        _overlay = null;
        if (w == null) return;
        try
        {
            if (w.Content is UIElement ui && ReferenceEquals(ui, _content)) w.Content = null;
        }
        catch { }
        try { w.Close(); } catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
