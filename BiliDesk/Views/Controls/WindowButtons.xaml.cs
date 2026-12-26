using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BiliDesk.Helpers;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 窗口右上角的三个自绘按钮(最小化 / 最大化还原 / 关闭), 46×44 方形悬停块 + 20×20 线性图标。
///
/// 用法: 窗口设 WindowStyle=None + WindowChrome, 在标题栏右侧放一个 &lt;controls:WindowButtons/&gt;。
/// 最大化状态与图标由它自己跟随窗口的 StateChanged 维护, 宿主不用管。
/// 颜色通过 <see cref="IconBrush"/> / <see cref="HoverBrush"/> 传进来:
/// 浅色顶栏用主题文字色, 播放器那种深色顶栏直接传白色。
/// </summary>
public partial class WindowButtons : UserControl
{
    public static readonly DependencyProperty IconBrushProperty = DependencyProperty.Register(
        nameof(IconBrush), typeof(Brush), typeof(WindowButtons), new PropertyMetadata(null));

    public static readonly DependencyProperty HoverBrushProperty = DependencyProperty.Register(
        nameof(HoverBrush), typeof(Brush), typeof(WindowButtons), new PropertyMetadata(null));

    public Brush? IconBrush
    {
        get => (Brush?)GetValue(IconBrushProperty);
        set => SetValue(IconBrushProperty, value);
    }

    public Brush? HoverBrush
    {
        get => (Brush?)GetValue(HoverBrushProperty);
        set => SetValue(HoverBrushProperty, value);
    }

    public WindowButtons()
    {
        InitializeComponent();
        // 默认值走资源引用(跟随深浅色主题); 宿主显式设了值就会覆盖掉它
        SetResourceReference(IconBrushProperty, "TextPrimaryBrush");
        SetResourceReference(HoverBrushProperty, "ControlFillHoverBrush");
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private Window? _win;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _win = Window.GetWindow(this);
        if (_win == null) return;
        _win.StateChanged += OnWindowStateChanged;
        UpdateMaxGlyph();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_win != null) _win.StateChanged -= OnWindowStateChanged;
        _win = null;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateMaxGlyph();

    /// <summary>最大化时图标变成"还原"(两个方框错开), 提示语也跟着换</summary>
    private void UpdateMaxGlyph()
    {
        var maximized = _win?.WindowState == WindowState.Maximized;
        // 两个几何都在 XAML 里: 单方框 = 最大化, 双方框 = 还原
        MaxGlyph.Data = (Geometry?)FindResource(
            maximized ? "CaptionRestoreGeometry" : "CaptionMaximizeGeometry");
        BtnMax.ToolTip = maximized ? "向下还原" : "最大化";
    }

    private void OnMinClick(object sender, RoutedEventArgs e)
    {
        if (_win == null) return;
        NotifyStateTransitionStarting();
        _win.WindowState = WindowState.Minimized;
    }

    private void OnMaxClick(object sender, RoutedEventArgs e)
    {
        if (_win == null) return;
        NotifyStateTransitionStarting();
        _win.WindowState = _win.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        UpdateMaxGlyph();
    }

    /// <summary>
    /// 改 WindowState 之前先通知宿主(播放器用它进入几何稳定期)。
    /// 顺序不能反: 还原最大化时 WPF 先发 SizeChanged/LocationChanged、后发 StateChanged,
    /// 晚一步置位就会把中间态当成常规几何(见 IWindowStateTransitionAware 的说明)。
    /// </summary>
    private void NotifyStateTransitionStarting()
        => (_win as IWindowStateTransitionAware)?.OnWindowStateTransitionStarting();

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        // 单窗口模式: 顶栏的关闭键只退出播放器会话, 不能把整个主窗口一起关掉/收进托盘。
        if (CloseOverride != null) { CloseOverride(); return; }
        _win?.Close();
    }

    /// <summary>非空时接管关闭键(单窗口模式下由播放器视图用来只关播放器、不动主窗口)。</summary>
    public Action? CloseOverride { get; set; }
}
