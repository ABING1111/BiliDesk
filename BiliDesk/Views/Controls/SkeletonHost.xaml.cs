using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 骨架屏宿主: 按 <see cref="Kind"/> 铺一屏占位块, 真数据到达时淡出。
///
/// 用法(页面里):
/// <code>
/// &lt;controls:SkeletonHost IsActive="{Binding ShowRecommendSkeleton}" Kind="Video" /&gt;
/// </code>
///
/// 时序(全部由 <see cref="SkeletonPolicy"/> 定, 有单测):
///   IsActive=true  → 等 120ms → 还是 true 才显形(短于 120ms 的加载根本看不到骨架);
///   IsActive=false → 120ms 淡出 → Collapsed + 停动效。
///
/// 本控件不判断"该不该显示"(那是 VM 的 ShowSkeleton 计算属性: 正在加载且一条内容都没有),
/// 只负责"被要求显示时怎么显示"。这样刷新时旧内容还在的场景不会误遮。
/// </summary>
public partial class SkeletonHost : UserControl
{
    /// <summary>是否要求显示骨架(由 VM 的 ShowXxxSkeleton 计算属性驱动)。</summary>
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(SkeletonHost),
        new PropertyMetadata(false, OnIsActiveChanged));

    /// <summary>占位版式类别。</summary>
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(SkeletonKind), typeof(SkeletonHost),
        new PropertyMetadata(SkeletonKind.Video, OnKindChanged));

    /// <summary>
    /// 单个占位块的高度(DIP), 只用来算"铺满一屏要几块"。
    /// 0 = 按 <see cref="Kind"/> 与当前封面高推算(默认路径)。极少数版式差异大的地方
    /// (比如播放器右侧窄栏的相关视频)可以显式给一个值, 避免算出过多占位块。
    /// </summary>
    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(SkeletonHost),
        new PropertyMetadata(0.0));

    /// <summary>
    /// 骨架在**流内**时占的高度(DIP)。0 = 不指定, 按内容自适应(叠加浮层用这个)。
    ///
    /// 为什么需要这个属性, 而不能直接在页面里写 <c>Height="260"</c>:
    /// 本控件的显隐开关是内层 <c>RootLayer</c>(见 SkeletonHost.xaml 的说明), 外层的
    /// <c>Height</c> 与显隐无关 —— 骨架收起了, 那 260px 仍会占着位置。
    /// 把高度下沉到 RootLayer 之后: 收起时 Collapsed 不参与布局 ⇒ 外层自然量到 0;
    /// 显形时 RootLayer 撑到 260 ⇒ 外层跟着变成 260。
    /// </summary>
    public static readonly DependencyProperty FillHeightProperty = DependencyProperty.Register(
        nameof(FillHeight), typeof(double), typeof(SkeletonHost),
        new PropertyMetadata(0.0, OnFillHeightChanged));

    /// <summary>显形延迟计时器(一次性)。</summary>
    private readonly DispatcherTimer _revealTimer;

    /// <summary>是否已经显形(决定"淡出"还是"直接收起")。</summary>
    private bool _revealed;

    /// <summary>Pulse 是否正在跑(StopPulse 要幂等, IsVisibleChanged 会重复触发)。</summary>
    private bool _pulseRunning;

    /// <summary>尺寸变化的合并标记: 拖动窗口时每帧都重建骨架是纯浪费。</summary>
    private bool _rebuildQueued;

    /// <summary>
    /// 下一次显形跳过 <see cref="SkeletonPolicy.RevealDelayMs"/> 延迟(一次性)。
    /// 给"明确整批换内容"的页面用(收藏页换夹/重载): 这类切换本就会展示加载态,
    /// 不需要防闪, 而且接口可能快于延迟、随后卡片容器生成又会阻塞 UI —— 延迟会让骨架压根来不及画出来。
    /// </summary>
    private bool _skipRevealDelayOnce;

    /// <summary>订阅了 Activated/Deactivated 的宿主窗口(Unloaded 时要解绑)。</summary>
    private Window? _window;

    public SkeletonHost()
    {
        InitializeComponent();

        _revealTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(SkeletonPolicy.RevealDelayMs),
        };
        _revealTimer.Tick += (_, _) =>
        {
            _revealTimer.Stop();
            Reveal();
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        // 盯 RootLayer 而不是 UserControl 自己的 IsVisibleChanged: 外层 Visibility 可能被页面
        // 绑在某个类别开关上(搜索页就是这样), 那时"骨架该不该呼吸"要跟着内层根元素走。
        // UserControl 被页面收起时 RootLayer 的 IsVisible 也会跟着变 false, 所以只听 RootLayer 就够;
        // 但 SizeChanged 仍要挂在 UserControl 上(它才是被拉伸的那个)。
        RootLayer.IsVisibleChanged += OnIsVisibleChanged;
        SizeChanged += OnSizeChanged;
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public SkeletonKind Kind
    {
        get => (SkeletonKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    /// <inheritdoc cref="FillHeightProperty"/>
    public double FillHeight
    {
        get => (double)GetValue(FillHeightProperty);
        set => SetValue(FillHeightProperty, value);
    }

    // ------------------------------------------------------------ 生命周期

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SkeletonHost host) return;
        if ((bool)e.NewValue) host.ScheduleReveal();
        else host.Hide();
    }

    /// <summary>把 <see cref="FillHeight"/> 落到 RootLayer 上(外层高度必须保持自适应, 见该属性的说明)。</summary>
    private static void OnFillHeightChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SkeletonHost host) return;
        var h = (double)e.NewValue;
        host.RootLayer.Height = h > 0 && !double.IsNaN(h) && !double.IsInfinity(h) ? h : double.NaN;
    }

    private static void OnKindChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SkeletonHost host) return;
        // 已经显形时换版式: 立刻按新 Kind 重建(不需要重新等 120ms —— 用户已经看到骨架了)
        if (host._revealed) host.RebuildPlaceholders();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _window = Window.GetWindow(this);
        if (_window != null)
        {
            _window.Activated += OnWindowActivated;
            _window.Deactivated += OnWindowDeactivated;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _revealTimer.Stop();
        StopPulse();
        if (_window != null)
        {
            _window.Activated -= OnWindowActivated;
            _window.Deactivated -= OnWindowDeactivated;
            _window = null;
        }
    }

    /// <summary>窗口重新拿到焦点: 骨架还该显示的话把呼吸接回去。</summary>
    private void OnWindowActivated(object? sender, EventArgs e) => StartPulse();

    /// <summary>窗口失焦(用户切到别的窗口/最小化): 停掉呼吸, 不在后台空转。</summary>
    private void OnWindowDeactivated(object? sender, EventArgs e) => StopPulse();

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            // 页面被切回来: 之前因为不可见而停掉的呼吸要接回去
            if (_revealed && IsActive) StartPulse();
        }
        else
        {
            StopPulse();
        }
    }

    /// <summary>可见性判据统一走 RootLayer(见构造函数里的说明)。</summary>
    private bool RootVisible => RootLayer.Visibility == Visibility.Visible && RootLayer.IsVisible;

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_revealed || _rebuildQueued) return;
        _rebuildQueued = true;
        // Background 优先级: 让布局/渲染先走完, 拖动窗口时只按"稳定后的尺寸"重建一次
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _rebuildQueued = false;
            if (!_revealed || !IsActive) return;
            RebuildPlaceholders();
        }));
    }

    // ------------------------------------------------------------ 显形 / 收起

    /// <summary>
    /// 立即显形(跳过 120ms 显形延迟); 当前 IsActive 还是 false 时,
    /// 下一次变 true 的那一刻直接显形(一次性)。
    /// </summary>
    public void RevealImmediately()
    {
        if (_revealed) return;
        if (!IsActive)
        {
            _skipRevealDelayOnce = true;
            return;
        }
        _skipRevealDelayOnce = false;
        _revealTimer.Stop();
        Reveal();
    }

    private void ScheduleReveal()
    {
        if (_revealed) return;
        if (_skipRevealDelayOnce)
        {
            _skipRevealDelayOnce = false;
            _revealTimer.Stop();
            Reveal();
            return;
        }
        _revealTimer.Stop();
        _revealTimer.Start();
    }

    private void Reveal()
    {
        if (_revealed || !IsActive) return;
        if (!RebuildPlaceholders()) return;

        _revealed = true;
        RootLayer.Visibility = Visibility.Visible;

        if (AnimateNow())
        {
            FadeLayer.BeginAnimation(UIElement.OpacityProperty, null);
            FadeLayer.Opacity = 0;
            FadeLayer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(
                0, 1, TimeSpan.FromMilliseconds(SkeletonPolicy.FadeOutMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }
        else
        {
            FadeLayer.BeginAnimation(UIElement.OpacityProperty, null);
            FadeLayer.Opacity = 1;
        }

        StartPulse();
    }

    private void Hide()
    {
        _revealTimer.Stop();

        if (!_revealed)
        {
            // 还没显形就被撤掉: 直接收起(计时器已停, 不会再有 Reveal)
            RootLayer.Visibility = Visibility.Collapsed;
            return;
        }

        _revealed = false;
        StopPulse();

        if (AnimateNow())
        {
            var anim = new DoubleAnimation(
                FadeLayer.Opacity, 0, TimeSpan.FromMilliseconds(SkeletonPolicy.FadeOutMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };
            anim.Completed += (_, _) =>
            {
                // 淡出期间可能又被要求显示: 那就别收, 让新的 Reveal 接管
                if (_revealed) return;
                RootLayer.Visibility = Visibility.Collapsed;
                FadeLayer.BeginAnimation(UIElement.OpacityProperty, null);
                FadeLayer.Opacity = 1;
            };
            FadeLayer.BeginAnimation(UIElement.OpacityProperty, anim);
        }
        else
        {
            // 减少动效: 瞬时切换, 连淡出都不做
            FadeLayer.BeginAnimation(UIElement.OpacityProperty, null);
            FadeLayer.Opacity = 1;
            RootLayer.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>当前该不该播动效(设置档位 × 系统「动画效果」)。</summary>
    private static bool AnimateNow()
        => SkeletonPolicy.ShouldAnimate(Svc.Settings.SkeletonMotionMode, SystemParameters.ClientAreaAnimation);

    // ------------------------------------------------------------ 动效

    private void StartPulse()
    {
        if (_pulseRunning) return;
        if (!_revealed || !IsActive || !RootVisible) return;

        if (!AnimateNow())
        {
            PulseLayer.BeginAnimation(UIElement.OpacityProperty, null);
            PulseLayer.Opacity = 1;
            return;
        }

        _pulseRunning = true;
        PulseLayer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(
            SkeletonPolicy.PulseMinOpacity, SkeletonPolicy.PulseMaxOpacity,
            TimeSpan.FromMilliseconds(SkeletonPolicy.PulsePeriodMs))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        });
    }

    private void StopPulse()
    {
        if (_pulseRunning)
        {
            _pulseRunning = false;
            PulseLayer.BeginAnimation(UIElement.OpacityProperty, null);
            PulseLayer.Opacity = 1;
            return;
        }
        // 没在跑也确保不留残留动画(切到 Never 档时靠这一句把上一轮的动画清掉)
        if (PulseLayer.HasAnimatedProperties)
        {
            PulseLayer.BeginAnimation(UIElement.OpacityProperty, null);
            PulseLayer.Opacity = 1;
        }
    }

    // ------------------------------------------------------------ 占位块构建

    /// <summary>按当前 Kind 与尺寸重建占位块。返回 false 表示"没有可画的东西"。</summary>
    private bool RebuildPlaceholders()
    {
        var kind = Kind;

        var wall = kind is SkeletonKind.Video or SkeletonKind.Poster;
        var rows = kind is SkeletonKind.ListRow or SkeletonKind.CommentRow or SkeletonKind.Lines;
        var header = kind == SkeletonKind.DetailHeader;
        var dynamicCards = kind == SkeletonKind.DynamicCard;
        var messageCards = kind is SkeletonKind.MessageSession or SkeletonKind.MessageThread
            or SkeletonKind.NotifyCard or SkeletonKind.FeedCard;

        WallHost.Visibility = wall ? Visibility.Visible : Visibility.Collapsed;
        RowHost.Visibility = rows ? Visibility.Visible : Visibility.Collapsed;
        HeaderHost.Visibility = header ? Visibility.Visible : Visibility.Collapsed;
        DynamicHost.Visibility = dynamicCards ? Visibility.Visible : Visibility.Collapsed;
        MessageHost.Visibility = messageCards ? Visibility.Visible : Visibility.Collapsed;

        // 详情页头是固定版式(与 BangumiPage 顶部同构), 只有一块, 不需要算数量
        if (header) return true;

        // 动态卡: 与 DynamicCard 同构的高卡, 按"卡片真实高度"决定铺几张(不是 84 那种扁行)
        if (dynamicCards)
        {
            DynamicHost.Children.Clear();
            var cardHeight = ItemHeight > 0 ? ItemHeight : EstimateDynamicCardHeight();
            var cardCount = SkeletonPolicy.PlaceholderCount(1, AvailableHeight(), cardHeight);
            for (var i = 0; i < cardCount; i++)
                DynamicHost.Children.Add(new SkeletonDynamicCard());
            return true;
        }

        // 私信 / 互动消息: 每种版式有自己的外边距与卡片度量, 见 BuildMessageKind
        if (messageCards)
        {
            BuildMessageKind(kind);
            return true;
        }

        if (wall)
        {
            var poster = kind == SkeletonKind.Poster;
            WallHost.ItemsPanel = (ItemsPanelTemplate)FindResource(
                poster ? "PosterWallTemplate" : "VideoWallTemplate");
            WallHost.ItemTemplate = (DataTemplate)FindResource(
                poster ? "PosterItemTemplate" : "VideoItemTemplate");

            // 列数必须与真实卡片墙同一份算法: FixedColumns(用户设置)优先, 否则按宽度算。
            // 与 CardWall.ColumnsFor 的区别只是这里能传海报的最小宽度。
            var columns = CardWall.FixedColumns > 0
                ? CardWall.FixedColumns
                : CardWall.ColumnsForWidth(AvailableWidth(), 0,
                    poster ? CardWall.PosterMinItemWidth : CardWall.MinItemWidth, CardWall.Gap);

            var count = SkeletonPolicy.PlaceholderCount(columns, AvailableHeight(), EstimateItemHeight(poster));
            WallHost.ItemsSource = Enumerable.Range(0, count).ToArray();
            return true;
        }

        RowHost.Children.Clear();
        var rowHeight = ItemHeight > 0 ? ItemHeight : EstimateRowHeight(kind);
        var rowCount = SkeletonPolicy.PlaceholderCount(1, AvailableHeight(), rowHeight);
        for (var i = 0; i < rowCount; i++)
            RowHost.Children.Add(kind == SkeletonKind.Lines ? BuildLine(i) : BuildRow(kind));
        return true;
    }

    /// <summary>评论 / 列表条目: 左块(头像或缩略图) + 右侧三行。</summary>
    private static SkeletonListRow BuildRow(SkeletonKind kind) => new()
    {
        AvatarOnly = kind == SkeletonKind.CommentRow,
        AvatarSize = kind == SkeletonKind.CommentRow ? 36 : 40,
    };

    /// <summary>
    /// 正文行: 一条不等宽的灰线。
    /// 用两列星号 Grid 而不是算具体宽度: 这样它会跟着宿主宽度自动伸缩,
    /// 不需要在 SizeChanged 里逐条重算宽度(那正是"拖动窗口时骨架抖"的来源)。
    /// </summary>
    private static Grid BuildLine(int index)
    {
        var factor = SkeletonPolicy.LineWidthFactor(index);
        var grid = new Grid { Margin = new Thickness(0, index == 0 ? 0 : 8, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(factor, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - factor, GridUnitType.Star) });

        var line = new Border();
        line.SetResourceReference(StyleProperty, "SkeletonLineStyle");
        Grid.SetColumn(line, 0);
        grid.Children.Add(line);
        return grid;
    }

    /// <summary>
    /// 私信与互动消息的专用版式。外层的 Margin 必须与页面 ScrollViewer 的 Padding /
    /// ListBox 的 Margin 对齐, 否则第一行灰块就会比真实内容偏几像素 ——
    /// 这正是"骨架和真实位置对不上"最容易被一眼看穿的地方。
    /// </summary>
    private void BuildMessageKind(SkeletonKind kind)
    {
        MessageHost.Children.Clear();
        MessageHost.Margin = kind switch
        {
            // 左栏 ListBox Margin=8,10,8,10
            SkeletonKind.MessageSession => new Thickness(8, 10, 8, 10),
            // 右栏 ScrollViewer Padding=20,14,20,14
            SkeletonKind.MessageThread => new Thickness(20, 14, 20, 14),
            // 通知卡片是会话区里居中的卡片, 同样按 ScrollViewer 的左右 20 / 上 14 摆位
            SkeletonKind.NotifyCard => new Thickness(20, 14, 20, 14),
            // 互动消息 ScrollViewer Padding=36,6,36,24
            SkeletonKind.FeedCard => new Thickness(36, 6, 36, 24),
            _ => new Thickness(0),
        };

        var rowHeight = ItemHeight > 0 ? ItemHeight : EstimateRowHeight(kind);
        var viewport = AvailableHeight() - MessageHost.Margin.Top - MessageHost.Margin.Bottom;
        var count = SkeletonPolicy.PlaceholderCount(1, viewport, rowHeight);
        for (var i = 0; i < count; i++)
            MessageHost.Children.Add(CreateMessageCard(kind));
    }

    private static FrameworkElement CreateMessageCard(SkeletonKind kind) => kind switch
    {
        SkeletonKind.MessageSession => new SkeletonMessageSessionRow(),
        SkeletonKind.MessageThread => new SkeletonMessageRow(),
        SkeletonKind.NotifyCard => new SkeletonNotifyCard(),
        SkeletonKind.FeedCard => new SkeletonFeedCard(),
        _ => new SkeletonListRow(),
    };

    /// <summary>
    /// 占位卡高度估算(只用于算"铺满一屏要几块", 不影响真实排版)。
    /// 加 95/68 是文字区: 视频卡是"两行标题 + 一行 meta", 海报卡是"标题 + 副标题"。
    /// 估算偏大只会少建一两块占位卡, 偏小才会多建 —— 所以这里刻意取偏大值。
    /// </summary>
    private double EstimateItemHeight(bool poster)
    {
        var cover = CardWall.GetCoverHeight(this);
        if (cover <= 0 || double.IsNaN(cover)) cover = 132;
        return poster ? cover + 68 : cover + 95;
    }

    private double EstimateRowHeight(SkeletonKind kind) => kind switch
    {
        SkeletonKind.CommentRow => 84,
        SkeletonKind.Lines => 27,
        // 私信会话行: 40 头像 + 上下各 7 内边距 = 54
        SkeletonKind.MessageSession => 54,
        // 私信气泡行: 元信息 16 + 气泡(16 内边距 + 两行 18 + 6 间距) = 74, 再加 2 行距
        SkeletonKind.MessageThread => 76,
        // 官方通知卡: 标题/正文 + 三条信息行 + 底部按钮 ≈ 203, 取 210 略偏大
        SkeletonKind.NotifyCard => 210,
        // 互动消息卡: 卡片 95 + 下外边距 10 = 105
        SkeletonKind.FeedCard => 105,
        _ => 76,
    };

    /// <summary>
    /// 动态卡占位块的高度估算(只用于算"铺满一屏要几张", 不影响真实排版)。
    ///
    /// 绝不能退回 <see cref="EstimateRowHeight"/> 那个 76/84: 动态卡是
    /// "外壳 + 头像行 + 整宽 16:9 封面 + 操作栏"的高卡, 实测 300~500+, 而扁行只有 84。
    /// 用 84 会算出"一屏十几张", 灰卡数量是真实卡的五六倍, 骨架消失时高度骤变。
    ///
    /// 逐项对应 SkeletonDynamicCard.xaml 的度量(改那边要同步这里):
    /// 上 padding 16 + 头像 40 + 封面之上间距 12 + 封面高 + 操作栏之上间距 14
    /// + 操作栏 20 + 下 padding 16 + 卡片下外边距 12。
    /// 宽度同样要减掉 DynamicHost 自己的外边距(4 + 20)才等于卡片可用宽度;
    /// MaxWidth=720 是封顶, 窗口很宽时卡片不再变宽(封面高度也就不再涨)。
    /// 封面一律按"有 16:9 封面"估: 纯文字动态落地后会比骨架矮, 属于刻意偏大 ——
    /// 估算偏大只会少建一两张, 偏小才会多建并溢出视口(与 EstimateItemHeight 同一取向)。
    /// </summary>
    private double EstimateDynamicCardHeight()
    {
        var hostWidth = AvailableWidth() - 24; // DynamicHost 的 4 + 20 外边距
        if (hostWidth <= 0 || double.IsNaN(hostWidth)) hostWidth = 720;

        var cardWidth = Math.Min(hostWidth, 720);   // DynamicCard 的 MaxWidth
        var coverWidth = Math.Max(cardWidth - 36, 1); // 左右各 18 的 Padding
        var coverHeight = Math.Min(coverWidth * 9 / 16, 405); // 与 FitVideoHost(host, 405) 同式同封顶

        return 16 + 40 + 12 + coverHeight + 14 + 20 + 16 + 12;
    }

    /// <summary>宿主可用宽度。首帧 ActualWidth 还是 0 时退回父元素宽度。</summary>
    private double AvailableWidth()
    {
        if (ActualWidth > 0) return ActualWidth;
        return Parent is FrameworkElement p && p.ActualWidth > 0 ? p.ActualWidth : 0;
    }

    /// <summary>可视高度(= 它自己所在的 Grid 行高, 也就是滚动区视口高)。</summary>
    private double AvailableHeight()
    {
        if (ActualHeight > 0) return ActualHeight;
        return Parent is FrameworkElement p && p.ActualHeight > 0 ? p.ActualHeight : 0;
    }
}
