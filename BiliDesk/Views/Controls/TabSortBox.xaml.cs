using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 搜索页左上角的可折叠排序(2026-12-04 用户要求"综合排序 / 最新发布默认收起, 参考设置页搜索按钮")。
///
/// 收起 = 一颗与类别胶囊等高的磨砂圆(排序图标); 点击后宽度动画展开成胶囊, 露出两枚胶囊 tab。
/// 收纳规则:
///   · 点了一枚 tab(不管是不是已选中的那枚)→ 停一下再收回, 让选中态的淡入看得见;
///   · 点页面其它地方(窗口级 PreviewMouseDown 监听) / 键盘焦点离开 / Esc → 立刻收回;
///   · 控件被隐藏(切到别的类别 / 离开页面)→ 收回, 免得下次露出来还是展开态。
///
/// 与 <see cref="TabSearchBox"/> 的分工: 那个是"输入关键词", 这里是"选一个枚举值" ——
/// 没有内容可丢, 所以不需要它那套"有内容时不收回"的规则。
/// </summary>
public partial class TabSortBox : UserControl
{
    private const int ExpandMs = 200;
    private const int CollapseMs = 160;
    private const int ContentFadeMs = 140;
    /// <summary>展开时内容晚这么多才淡入: 宽度先长出去一部分, 免得两枚 tab 一上来就顶出圆外。</summary>
    private const int ContentFadeDelayMs = 60;
    /// <summary>点完一枚 tab 后停这么久再收回 —— 选中胶囊的淡入(180ms)要看得见。</summary>
    private const int CollapseAfterPickMs = 200;

    private bool _expanded;

    /// <summary>
    /// 展开的那一拍先压住"失焦就收起"。
    ///
    /// ★ 为什么需要: 鼠标点开时, 点击的 OpenButton 会先拿到键盘焦点; Expand 里随即把它
    ///   Visibility=Collapsed, WPF 会把焦点移走 ⇒ LostKeyboardFocus 立刻触发 ⇒ 刚展开就被收起,
    ///   表现出来就是"点了没反应 / 只闪一下"(2026-12-04 用户报"点击后面板无法展开")。
    ///   OpenButton 现在已设 Focusable=False, 这条是双保险。
    /// </summary>
    private bool _ignoreFocusLoss;

    /// <summary>展开期间挂上去的窗口级"点外面就收起"监听(收起 / 卸载时必须退掉)。</summary>
    private Window? _hookedWindow;

    /// <summary>点完一枚 tab 后延迟收回的计时器。</summary>
    private DispatcherTimer? _collapseTimer;

    /// <summary>「综合排序」是否选中。宿主页面把它绑到 VM 的同名投影上。</summary>
    public static readonly DependencyProperty IsComprehensiveProperty = DependencyProperty.Register(
        nameof(IsComprehensive), typeof(bool), typeof(TabSortBox),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public bool IsComprehensive
    {
        get => (bool)GetValue(IsComprehensiveProperty);
        set => SetValue(IsComprehensiveProperty, value);
    }

    /// <summary>「最新发布」是否选中。</summary>
    public static readonly DependencyProperty IsLatestProperty = DependencyProperty.Register(
        nameof(IsLatest), typeof(bool), typeof(TabSortBox),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public bool IsLatest
    {
        get => (bool)GetValue(IsLatestProperty);
        set => SetValue(IsLatestProperty, value);
    }

    /// <summary>当前是否展开(只读, 给探针 / 调试看)。</summary>
    public bool IsExpanded => _expanded;

    /// <summary>
    /// 展开态的目标宽度(不启动动画也能问)。宿主页面用它预判"展开后会不会盖住搜索框",
    /// 从而决定要不要先把搜索框藏起来(见 SearchPage.OnSortPillExpandedChanged)。
    /// </summary>
    public double ExpandedWidth => MeasureExpandedWidth();

    /// <summary>展开 / 收起时触发(参数 = 是否已展开)。宿主页面据此让搜索框让位。</summary>
    public event EventHandler<bool>? ExpandedChanged;

    public TabSortBox()
    {
        InitializeComponent();

        // 收起态是"等高等宽的圆": 高度由宿主绑到类别胶囊, 宽度在量到高度后对齐。
        Loaded += (_, _) => { if (!_expanded) Width = CollapsedSize; };
        Unloaded += (_, _) =>
        {
            _collapseTimer?.Stop();
            DetachWindowHook();
        };
        // 高度跟着类别胶囊走(H 绑定变化)时, 收起态直径也要跟着变
        SizeChanged += (_, _) =>
        {
            if (!_expanded && Math.Abs(Width - CollapsedSize) > 0.5) Width = CollapsedSize;
        };
        // 被藏起来(切到别的类别 / 离开页面)时别留着展开态
        IsVisibleChanged += (_, e) => { if (e.NewValue is false) Collapse(); };
    }

    /// <summary>收起态直径 = 控件高度(= 类别胶囊高度)。未量到之前用 XAML 的 46 兜底。</summary>
    private double CollapsedSize => ActualHeight > 0.5 ? ActualHeight : (double.IsNaN(Height) ? 46 : Height);

    /// <summary>
    /// 展开后的目标宽度 = 两枚 tab 的自然宽度 + Shell 的左右描边。
    /// 量的是 ContentHost 自己(DesiredSize 含它的 Margin), 改文案 / 字号自动跟上, 不用写死常量。
    /// </summary>
    private double MeasureExpandedWidth()
    {
        ContentHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return ContentHost.DesiredSize.Width + 2;
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => Expand();

    /// <summary>展开成胶囊。公开是为了让宿主 / 探针能在不点鼠标的情况下驱动它。</summary>
    public void Expand()
    {
        if (_expanded) return;
        _expanded = true;
        _ignoreFocusLoss = true;   // 见字段说明: 展开这一拍别被"刚丢失焦点"误收起
        _collapseTimer?.Stop();

        OpenButton.Visibility = Visibility.Collapsed;
        SortGlyph.Visibility = Visibility.Collapsed;

        ContentHost.Visibility = Visibility.Visible;
        ContentHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ContentFadeMs))
            {
                BeginTime = TimeSpan.FromMilliseconds(ContentFadeDelayMs),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

        AnimateWidth(MeasureExpandedWidth(), ExpandMs);
        AttachWindowHook();
        ExpandedChanged?.Invoke(this, true);

        // 键盘焦点落到当前选中的那枚上, 之后方向键 / 空格直接切
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_expanded) { _ignoreFocusLoss = false; return; }
            (OptLatest.IsChecked == true ? OptLatest : OptComprehensive).Focus();
            _ignoreFocusLoss = false;
        }));
    }

    /// <summary>收回成圆。任何时刻都能调(展开途中也收得回去)。</summary>
    public void Collapse()
    {
        if (!_expanded) return;
        _expanded = false;
        _ignoreFocusLoss = false;
        _collapseTimer?.Stop();
        DetachWindowHook();

        // 焦点还在控件里(刚点完一枚 tab)就交出去 —— 马上要被隐藏的元素不能留着键盘焦点
        if (IsKeyboardFocusWithin) Keyboard.ClearFocus();

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(ContentFadeMs));
        fade.Completed += (_, _) =>
        {
            if (_expanded) return;   // 淡出途中又被点开了
            ContentHost.Visibility = Visibility.Collapsed;
            SortGlyph.Visibility = Visibility.Visible;
            OpenButton.Visibility = Visibility.Visible;
        };
        ContentHost.BeginAnimation(OpacityProperty, fade);

        AnimateWidth(CollapsedSize, CollapseMs);
        ExpandedChanged?.Invoke(this, false);
    }

    /// <summary>点了一枚 tab: 停一下再收回。点的是已选中的那枚也收(否则用户得再点一次外面)。</summary>
    private void OnOptionClick(object sender, RoutedEventArgs e)
    {
        if (!_expanded) return;
        _collapseTimer?.Stop();
        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(CollapseAfterPickMs) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer?.Stop();
            Collapse();
        };
        _collapseTimer.Start();
    }

    /// <summary>Esc 收回。焦点在控件里时, 搜索卡收不到这个键, 两边不会打架。</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_expanded) return;
        Collapse();
        e.Handled = true;
    }

    private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 展开那一拍: OpenButton 被收起会引发一次失焦, 不能当成"用户离开了"(见 _ignoreFocusLoss)
        if (_ignoreFocusLoss) return;
        // 焦点被**程序化清掉**不是"用户点到了别处": 搜索卡让位时会调 Keyboard.ClearFocus(),
        // 新焦点是 null, 那时收起会把用户刚要展开的排序胶囊自己关掉(探针偶发"没有展开")。
        if (e.NewFocus == null) return;
        // 焦点只是在两枚 tab 之间换手时不该收
        if (IsKeyboardFocusWithin) return;
        Collapse();
    }

    /// <summary>宽度动画。用 ActualWidth 当起点: 连续开合时从"当前画面上的宽度"接着走, 不跳。</summary>
    private void AnimateWidth(double to, int ms)
    {
        var from = ActualWidth > 0 ? ActualWidth : Width;
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        anim.Completed += (_, _) =>
        {
            BeginAnimation(WidthProperty, null);
            Width = to;
        };
        BeginAnimation(WidthProperty, anim);
    }

    private void AttachWindowHook()
    {
        var win = Window.GetWindow(this);
        if (win == null || ReferenceEquals(win, _hookedWindow)) return;
        DetachWindowHook();
        _hookedWindow = win;
        win.PreviewMouseDown += OnWindowMouseDown;
    }

    private void DetachWindowHook()
    {
        if (_hookedWindow == null) return;
        _hookedWindow.PreviewMouseDown -= OnWindowMouseDown;
        _hookedWindow = null;
    }

    /// <summary>点页面其它地方: 收回。</summary>
    private void OnWindowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_expanded || IsMouseOver) return;
        Collapse();
    }
}
