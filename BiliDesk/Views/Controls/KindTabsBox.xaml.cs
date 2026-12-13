using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 搜索页左上角的可折叠「搜索分类」(2026-12-13 用户要求)。
///
/// 用户原话: "搜索页位置不够时, 把搜索分类也做成一个按钮而不是直接隐藏, 点击后展开。
///           展开位置不够就隐藏搜索框"。
///
/// 两种形态:
///   · <see cref="IsCompact"/> = false —— 全宽胶囊, 五枚类别 tab 直接可点(与改造前一样);
///   · <see cref="IsCompact"/> = true  —— 收成一颗与排序圆等高的磨砂圆(分类图标),
///     点击后宽度动画展开成胶囊露出五枚 tab, 选完 / 点外面 / 失焦 / Esc 收回。
///
/// ★ 改造前"位置不够"是直接把类别胶囊 <c>Visibility=Collapsed</c> —— 窄窗口下用户既看不到
///   当前类别、也切不了(2026-12-13 反馈)。收成一颗圆至少保住入口, 与排序圆并排也只占一颗圆的宽度。
/// ★ 展开时**左缘不动、向右长**(与 <see cref="TabSortBox"/> / <see cref="TabSearchBox"/> 同一套约定)。
///   展开后右缘若压到居中的搜索框, 由宿主页面把搜索框整个藏起来
///   (见 SearchPage.UpdateSearchCardForExpandedCapsules)。
/// ★ 内容(tab 行)由宿主通过 <see cref="Tabs"/> 传进来 —— 本控件不认 VM, 只认"一颗胶囊 + 折叠"。
/// </summary>
public partial class KindTabsBox : UserControl
{
    private const int ExpandMs = 200;
    private const int CollapseMs = 160;
    private const int ContentFadeMs = 140;
    /// <summary>展开时内容晚这么多才淡入: 宽度先长出去一部分, 免得 tab 一上来就顶出圆外。</summary>
    private const int ContentFadeDelayMs = 60;
    /// <summary>点完一枚 tab 后停这么久再收回 —— 选中胶囊的淡入(180ms)要看得见。</summary>
    private const int CollapseAfterPickMs = 200;

    /// <summary>ContentBorder 的内边距(XAML 里 Padding="5")。</summary>
    private const double ContentPadding = 5;

    /// <summary>ContentBorder 的描边(XAML 里 BorderThickness="1")。</summary>
    private const double ContentBorderThickness = 1;

    /// <summary>量不到内容时的兜底高度(SettingsTabStyle 内边距 20,8 实测胶囊约 44.5 高)。</summary>
    private const double FallbackHeight = 44.5;

    private bool _expanded;

    /// <summary>
    /// 展开的那一拍先压住"失焦就收起"。
    /// ★ 与 <see cref="TabSortBox"/> 同一个坑: 鼠标点开时 OpenButton 先拿到键盘焦点,
    ///   Expand 里随即把它 Visibility=Collapsed, WPF 会把焦点移走 ⇒ LostKeyboardFocus 立刻触发
    ///   ⇒ 刚展开就被收起(表现为"点了没反应")。OpenButton 已设 Focusable=False, 这是双保险。
    /// </summary>
    private bool _ignoreFocusLoss;

    /// <summary>展开期间挂上去的窗口级"点外面就收起"监听(收起 / 卸载时必须退掉)。</summary>
    private Window? _hookedWindow;

    /// <summary>点完一枚 tab 后延迟收回的计时器。</summary>
    private DispatcherTimer? _collapseTimer;

    /// <summary>缓存的全宽胶囊尺寸(收成圆钮后 ActualWidth 只有一颗圆, 靠它回答"放不放得下")。</summary>
    private Size _fullSize;

    /// <summary>防止 MeasureContent → 改 CapsuleHeight → ApplyMode → 再量 的重入。</summary>
    private bool _measuring;

    /// <summary>
    /// tab 行(五枚 RadioButton)。宿主用元素语法塞进来:
    /// <c>&lt;controls:KindTabsBox.Tabs&gt;&lt;StackPanel .../&gt;&lt;/controls:KindTabsBox.Tabs&gt;</c>
    /// </summary>
    public static readonly DependencyProperty TabsProperty = DependencyProperty.Register(
        nameof(Tabs), typeof(object), typeof(KindTabsBox), new PropertyMetadata(null));

    public object? Tabs
    {
        get => GetValue(TabsProperty);
        set => SetValue(TabsProperty, value);
    }

    /// <summary>
    /// 是否收成圆钮(宿主按"全宽胶囊放不放得下"决定)。切换时立即落位, 不带动画 ——
    /// 这是布局让位, 不是用户操作, 有动画反而像界面在抖。
    /// </summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(KindTabsBox),
        new PropertyMetadata(false, OnIsCompactChanged));

    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    /// <summary>
    /// 胶囊高度(也是收成圆钮时的直径)。由控件自己按内容自然高度写回(<see cref="MeasureContent"/>) ——
    /// 宿主的排序圆直接读它保持等高: 圆比胶囊大一圈会很明显(2026-12-04 在排序圆上踩过)。
    /// </summary>
    public static readonly DependencyProperty CapsuleHeightProperty = DependencyProperty.Register(
        nameof(CapsuleHeight), typeof(double), typeof(KindTabsBox),
        new PropertyMetadata(FallbackHeight, OnCapsuleHeightChanged));

    public double CapsuleHeight
    {
        get => (double)GetValue(CapsuleHeightProperty);
        set => SetValue(CapsuleHeightProperty, value);
    }

    /// <summary>当前是否展开(只读, 给宿主 / 探针看)。</summary>
    public bool IsExpanded => _expanded;

    /// <summary>
    /// 全宽胶囊的自然宽度(含内边距与描边)。宿主用它判断"放不放得下" ——
    /// 收成圆钮时 ActualWidth 只有一颗圆, 拿它去算会永远得出"放得下"。
    /// </summary>
    public double FullWidth => MeasureContent().Width;

    /// <summary>展开后的目标宽度 = 全宽胶囊宽度(收起是圆, 展开就是原来那颗胶囊)。</summary>
    public double ExpandedWidth => FullWidth;

    /// <summary>收起态的直径(= 圆钮大小)。</summary>
    public double CollapsedSize => CapsuleHeight > 0.5 ? CapsuleHeight : FallbackHeight;

    /// <summary>展开 / 收起时触发(参数 = 是否已展开)。宿主据此让搜索框让位。</summary>
    public event EventHandler<bool>? ExpandedChanged;

    public KindTabsBox()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            MeasureContent();   // 先把内容自然尺寸量出来, CapsuleHeight / FullWidth 才有值
            ApplyMode();
        };
        Unloaded += (_, _) =>
        {
            _collapseTimer?.Stop();
            DetachWindowHook();
        };
        // 被藏起来(切页 / 宿主收起)时别留着展开态
        IsVisibleChanged += (_, e) => { if (e.NewValue is false) Collapse(); };
    }

    private static void OnIsCompactChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((KindTabsBox)d).ApplyMode();

    private static void OnCapsuleHeightChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var box = (KindTabsBox)d;
        // 圆钮形态下直径要立刻跟上; 全宽形态高度本来就是内容撑的, 不用动。
        // ★ 测量过程中写回的这个值不要再触发一次 ApplyMode —— 那会在量到一半时改宽度。
        if (box._measuring) return;
        if (box.IsCompact && !box._expanded) box.ApplyMode();
    }

    /// <summary>
    /// 按当前形态落位: 全宽 = 让内容自己撑开(Width/Height = NaN); 圆钮 = 固定直径。
    /// 每次切换都先把展开态收掉 —— 从"展开的圆钮"直接切到全宽会留下一个错误的宽度。
    /// </summary>
    private void ApplyMode()
    {
        _expanded = false;
        _ignoreFocusLoss = false;
        _collapseTimer?.Stop();
        DetachWindowHook();
        Host.BeginAnimation(OpacityProperty, null);
        Host.Opacity = 0;

        // ★ 先清宽度动画再落本地值, 否则动画值(HoldEnd)会把这次赋值顶掉
        BeginAnimation(WidthProperty, null);

        if (IsCompact)
        {
            Height = CollapsedSize;
            Width = CollapsedSize;
            Host.Visibility = Visibility.Collapsed;
            KindGlyph.Visibility = Visibility.Visible;
            OpenButton.Visibility = Visibility.Visible;
        }
        else
        {
            Height = double.NaN;   // 高度交回内容(五枚 tab)
            Width = double.NaN;    // 宽度交回内容
            Host.Visibility = Visibility.Visible;
            Host.Opacity = 1;
            KindGlyph.Visibility = Visibility.Collapsed;
            OpenButton.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 量 tab 行的自然尺寸(不含外边距, 含内边距与描边)。顺手把 CapsuleHeight 同步成内容高度。
    /// ★ 必须先把 Host 切成 Hidden 再量: Collapsed 的元素被父级布局跳过, DesiredSize 可能还是 0,
    ///   而 Hidden 一定参与测量。方法内同步还原, 中间不会有布局跑进来。
    /// ★ 收成圆钮后内容一直是 Collapsed, 量不到就退回缓存值 —— 否则"放不放得下"会算出 0,
    ///   界面会在全宽与圆钮之间来回跳。
    /// </summary>
    private Size MeasureContent()
    {
        if (_measuring) return _fullSize;
        _measuring = true;
        var prev = Host.Visibility;
        try
        {
            Host.Visibility = Visibility.Hidden;
            Host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var w = Host.DesiredSize.Width + 2 * (ContentPadding + ContentBorderThickness);
            var h = Host.DesiredSize.Height + 2 * (ContentPadding + ContentBorderThickness);
            if (w > 0.5) _fullSize.Width = w;
            if (h > 0.5) _fullSize.Height = h;

            if (_fullSize.Height > 0.5 && Math.Abs(_fullSize.Height - CapsuleHeight) > 0.5)
                SetCurrentValue(CapsuleHeightProperty, _fullSize.Height);

            return _fullSize;
        }
        finally
        {
            Host.Visibility = prev;
            _measuring = false;
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => Expand();

    /// <summary>展开成胶囊。公开是为了让宿主 / 探针能在不点鼠标的情况下驱动它。</summary>
    public void Expand()
    {
        if (_expanded || !IsCompact) return;
        var target = ExpandedWidth;
        if (target <= 0.5) return;   // 还没量到内容宽度, 展成一个空胶囊没有意义

        _expanded = true;
        _ignoreFocusLoss = true;
        _collapseTimer?.Stop();

        OpenButton.Visibility = Visibility.Collapsed;
        KindGlyph.Visibility = Visibility.Collapsed;

        Host.Visibility = Visibility.Visible;
        Host.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ContentFadeMs))
            {
                BeginTime = TimeSpan.FromMilliseconds(ContentFadeDelayMs),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

        AnimateWidth(target, ExpandMs);
        AttachWindowHook();
        ExpandedChanged?.Invoke(this, true);

        // 键盘焦点落到当前选中的那枚上, 之后方向键 / 空格直接切
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_expanded) { _ignoreFocusLoss = false; return; }
            FocusCheckedTab();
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

        // 焦点还在控件里就交出去 —— 马上要被隐藏的元素不能留着键盘焦点
        if (IsKeyboardFocusWithin) Keyboard.ClearFocus();

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(ContentFadeMs));
        fade.Completed += (_, _) =>
        {
            if (_expanded) return;   // 淡出途中又被点开了
            Host.Visibility = Visibility.Collapsed;
            KindGlyph.Visibility = Visibility.Visible;
            OpenButton.Visibility = Visibility.Visible;
        };
        Host.BeginAnimation(OpacityProperty, fade);

        AnimateWidth(CollapsedSize, CollapseMs);
        ExpandedChanged?.Invoke(this, false);
    }

    /// <summary>
    /// 用户点了一枚类别 tab: 圆钮形态下停一下再收回(选中态的淡入要看得见)。
    /// 全宽形态下什么也不做 —— 那时没有可收的东西。
    /// </summary>
    public void NotifyTabPicked()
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

    /// <summary>把键盘焦点交给当前选中的那枚 tab(没有选中的就交给第一枚)。</summary>
    private void FocusCheckedTab()
    {
        if (Tabs is not DependencyObject root) return;
        RadioButton? first = null;
        var checkedOne = FindRadioButton(root, requireChecked: true, ref first);
        (checkedOne ?? first)?.Focus();
    }

    private static RadioButton? FindRadioButton(DependencyObject node, bool requireChecked, ref RadioButton? first)
    {
        if (node is RadioButton rb)
        {
            first ??= rb;
            if (!requireChecked || rb.IsChecked == true) return rb;
        }
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var found = FindRadioButton(VisualTreeHelper.GetChild(node, i), requireChecked, ref first);
            if (found != null) return found;
        }
        return null;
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
        // 焦点被**程序化清掉**(Keyboard.ClearFocus, 例如让搜索框给分类/排序胶囊让位时)不是
        // "用户点到了别处": 新焦点是 null, 这时收起会把用户刚要展开的胶囊自己关掉。
        if (e.NewFocus == null) return;
        // 焦点只是在几枚 tab 之间换手时不该收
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
