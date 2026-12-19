using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 视频卡片: 入场淡入上浮动画 + 悬停放大 + 点击播放。
///
/// 版式(2026-09-26 用户改版): 卡片**只含封面**(四角圆角), 标题/UP 主/日期挪到封面下方。
/// 于是两道动画分挂两处:
///   · 入场淡入上浮 → 最外层 Root(封面和文字一起进场);
///   · 悬停放大     → 封面 CoverCard(放大文字会让下面两行互相挤压, 没有意义)。
/// 两者都是 RenderTransform, 不参与布局, 缩放不会把周围的卡片挤开。
///
/// ★ 2026-11-28(历史页): 封面底部加观看进度条、右下角时长变成"已看 / 总长"、
///   第二行右端显示"今天 14:30"式观看时间。三样都**由数据驱动**
///   (VideoItem.ProgressRatio / DurationBadgeText / ViewTimeText, 只有云端历史会填),
///   其它页面取到的都是空值/0, 卡片外观与改前完全一致 —— 这个卡片全站共用, 改它必须保持这条。
/// </summary>
public partial class VideoCard : UserControl, IVideoPreviewTarget
{
    private TranslateTransform _trans = null!;
    private ScaleTransform _coverScale = null!;
    private bool _entered;

    /// <summary>
    /// 本次左键手势是否**从这张卡片上按下**。
    ///
    /// ★★★ 为什么必须有它(2026-11-06 修 issue #50):
    ///   卡片的打开动作挂在 MouseLeftButtonUp 上, 而 WPF 的 Up 是**按抬起时的坐标重新命中测试**
    ///   派发的, 不要求同一个元素先收到 Down。窗口最大化/页面重排之后, 同一个屏幕坐标可能
    ///   落到另一张卡片的封面上, 它会收到一个"没有配对 Down"的 Up 并直接开始播放。
    ///   有了这道闸, 只有"在这张卡片上按下、也在这张卡片上抬起"才算点击。
    ///   ★ 播放器视频区已经在用同一套判据(见 PlayerWindow.OnVideoAreaMouseLeftUp 的
    ///     _videoGestureActive), 这里是列表侧的对应实现。
    /// </summary>
    private bool _pressInside;

    /// <summary>
    /// 已经"亮过相"的视频条目。
    ///
    /// ★ 为什么需要它(2026-10-02 修"切 tab 卡片闪几下"): 入场动画(360ms 淡入+上浮)挂在
    ///   <see cref="OnLoaded"/> 上, 而切 tab 会把**整墙卡片销毁再重建** —— 每个 VideoCard 实例
    ///   都是新的, `_entered` 也会重置, 于是每次切 tab 一百多张卡同时重播一遍 360ms 入场动画,
    ///   和封面的异步回填叠在一起, 就是用户报的"切 tab 闪几下"。
    ///   但条目本身(VideoItem)在切 tab 时是**同一份对象**(ObservableCollection 没换)——
    ///   用 ConditionalWeakTable 记"这条已经亮过相", 换 tab 回来就直接落位、不再重播。
    ///   ★ ConditionalWeakTable 的键是弱引用: 刷新换了一批新 VideoItem 时, 旧条目被 GC、
    ///   表项自动清掉, 新一批照常播入场动画(那才是真正的"新内容第一次亮相")。
    /// </summary>
    private static readonly ConditionalWeakTable<VideoItem, object?> _seenItems = new();

    /// <summary>
    /// 标记"这一条是**滚动加载追加**进来的, 不要播入场淡入"。
    ///
    /// ★ 2026-11-14(用户报"往下滑到未加载内容卡 1 秒"): 一页 20~30 张卡片同时起
    ///   160ms 的 Opacity 动画, 合成器就要同时混合这么多动画层 —— 那一下的卡顿有相当一部分
    ///   来自这里。而这些卡片是用户**盯着列表往下滑**时补进来的, 本来也不该再演一次入场;
    ///   首屏/切 tab 那批(真正的"第一次亮相")仍然照旧播。
    ///
    /// 实现上复用 <see cref="_seenItems"/>: OnLoaded 见到"已亮过相"就只落位、不动画。
    /// 类型不是 <see cref="VideoItem"/> 的(番剧海报卡等)直接忽略 —— 那些卡片自己决定入场。
    /// </summary>
    internal static void MarkNoEntranceAnimation(object? item)
    {
        // 幂等: 卡片墙分帧追加时, reset 后可能对同一条 VideoItem 再打一次标,
        // 而 ConditionalWeakTable.Add 遇到已存在的键会抛异常。
        if (item is VideoItem vi && !_seenItems.TryGetValue(vi, out _)) _seenItems.Add(vi, null);
    }

    /// <summary>
    /// 页面可以往卡片右键菜单里追加自己的菜单项(如收藏页的"移出收藏")。
    /// 用 ObservableCollection 而不是普通 List: 菜单项可能在页面加载后动态增删,
    /// 集合同知能让菜单自动刷新。
    /// </summary>
    public static readonly DependencyProperty ExtraMenuItemsProperty = DependencyProperty.Register(
        nameof(ExtraMenuItems), typeof(System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>),
        typeof(VideoCard), new PropertyMetadata(null, OnExtraMenuItemsChanged));

    public System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>? ExtraMenuItems
    {
        get => (System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>?)GetValue(ExtraMenuItemsProperty);
        set => SetValue(ExtraMenuItemsProperty, value);
    }

    private static void OnExtraMenuItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not VideoCard card) return;
        card.RebuildExtraMenuItems(
            e.NewValue as System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>);
    }

    // 当前插进 ContextMenu 的"额外项壳", 重建时先整体摘掉
    private readonly List<MenuItem> _extraMenuShells = new();
    private System.Collections.Specialized.INotifyCollectionChanged? _extraSource;

    /// <summary>
    /// 卡片右键菜单。**第一次右键时才创建**(2026-11-09 内存优化)。
    ///
    /// ★ 为什么改成懒建: 以前菜单写在 XAML 的 &lt;UserControl.ContextMenu&gt; 里, 每张卡片
    ///   实例化时就把整棵菜单树(约 10 个 MenuItem + 图标 TextBlock + 分隔线)一起建好。
    ///   卡片墙零虚拟化 + 无限滚动, 滚几百条就是几百套完整菜单 —— 而其中绝大多数卡片
    ///   用户**一次右键都不会点**。这笔常驻内存完全是浪费。
    ///   现在只在真的弹出右键菜单时建一次, 之后复用。
    /// </summary>
    private ContextMenu? _menu;

    private Separator? _extraSeparator;
    private MenuItem? _downloadVideoMenu;
    private MenuItem? _watchLaterMenu;

    /// <summary>
    /// 把页面给的菜单项定义插进卡片右键菜单。
    /// ★ 必须在 code-behind 里动态插, 不能用 XAML 里嵌 ItemsControl + ItemTemplate 的写法:
    ///   ContextMenu 是 MenuBase, 会把 ItemsControl **本身**当做一个 item 包进 MenuItem 壳,
    ///   集合为空的页面(首页等)菜单底部就会多出一个 14px 高、可悬停发灰的空块(探针渲染实锤)。
    /// CommandParameter 绑到卡片 DataContext(= 被右键的那条 VideoItem), 和旧模板行为一致;
    /// 绑定 Source 直接指向卡片本身 —— 菜单弹出在别处, AncestorType 解析不到卡片会失效。
    /// </summary>
    private void RebuildExtraMenuItems(System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>? items)
    {
        if (_extraSource != null)
            _extraSource.CollectionChanged -= OnExtraSourceChanged;
        _extraSource = items;
        // 订阅统一在这里挂(ApplyExtraMenuItems 只负责插条目, 不碰订阅):
        // 两边都挂的话, 菜单建好之后再来一次重建就会重复订阅, 一次增删触发多次重建。
        if (items != null) items.CollectionChanged += OnExtraSourceChanged;

        // 菜单还没建(这张卡从没被右键过): 只记住来源, 第一次弹菜单时会按它建。
        if (_menu == null) return;

        ApplyExtraMenuItems(_menu, items);
    }

    /// <summary>
    /// 把 <paramref name="items"/> 对应的菜单壳插到 <paramref name="menu"/> 末尾。
    ///
    /// ★★ 目标菜单必须由调用方**显式传入**, 不能在里面读 <see cref="_menu"/>:
    ///   首次弹菜单时 <see cref="BuildMenu"/> 还没返回、_menu 仍是 null, 在里面读它就直接
    ///   早退 —— 表现就是收藏/稍后再看页的「移出收藏 / 移出稍后再看」永远不出现在右键菜单里
    ///   (issue #84)。菜单项本身在定义集合里, 集合有内容但一个都插不进去。
    /// </summary>
    private void ApplyExtraMenuItems(
        ContextMenu menu,
        System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>? items)
    {
        foreach (var shell in _extraMenuShells)
            menu.Items.Remove(shell);
        _extraMenuShells.Clear();

        if (_extraSeparator == null)
        {
            _extraSeparator = new Separator { Visibility = Visibility.Collapsed };
            menu.Items.Add(_extraSeparator);
        }

        if (items == null || items.Count == 0)
        {
            // 没有额外项时藏起分隔线, 否则菜单底部会多出一条悬空的分隔
            _extraSeparator.Visibility = Visibility.Collapsed;
            return;
        }

        _extraSeparator.Visibility = Visibility.Visible;
        foreach (var def in items)
        {
            var shell = new MenuItem();
            shell.SetBinding(MenuItem.HeaderProperty, new System.Windows.Data.Binding(nameof(BiliDesk.Models.CardMenuItem.Header)) { Source = def });
            shell.SetBinding(MenuItem.CommandProperty, new System.Windows.Data.Binding(nameof(BiliDesk.Models.CardMenuItem.Command)) { Source = def });
            shell.SetBinding(MenuItem.CommandParameterProperty, new System.Windows.Data.Binding("DataContext") { Source = this });
            var icon = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BiliDesk.Models.CardMenuItem.Glyph)) { Source = def });
            shell.Icon = icon;
            menu.Items.Add(shell);
            _extraMenuShells.Add(shell);
        }
    }

    /// <summary>第一次需要右键菜单时构造一次(见 <see cref="_menu"/> 的说明)。</summary>
    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("预览封面", "\uE8B9", OnPreviewCover));
        menu.Items.Add(MakeMenuItem("下载封面到本地", "\uE896", OnDownloadCover));
        menu.Items.Add(new Separator());
        _downloadVideoMenu = MakeMenuItem("下载视频到本地", "\uE896", OnDownloadVideo,
            "可选清晰度与保存位置");
        menu.Items.Add(_downloadVideoMenu);
        menu.Items.Add(new Separator());
        _watchLaterMenu = MakeMenuItem("加入稍后再看", "\uE7C1", OnAddWatchLater);
        menu.Items.Add(_watchLaterMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("屏蔽此 UP 主", "\uE77B", OnBlockUp,
            "所有列表里都不再显示这个 UP 主"));
        menu.Items.Add(MakeMenuItem("屏蔽此标题", "\uE7BA", OnBlockTitle,
            "只隐藏标题完全相同的这一条"));
        _extraSeparator = new Separator { Visibility = Visibility.Collapsed };
        menu.Items.Add(_extraSeparator);

        // ★ 把 menu 显式传进去: 这时 _menu 还是 null(本方法还没返回), 让 ApplyExtraMenuItems
        //   自己读 _menu 会直接早退, 收藏/稍后再看的「移出」项就永远进不了菜单(issue #84)。
        ApplyExtraMenuItems(menu, _extraSource as System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>);
        return menu;
    }

    private static MenuItem MakeMenuItem(string header, string glyph, RoutedEventHandler onClick, string? toolTip = null)
    {
        var item = new MenuItem { Header = header };
        if (!string.IsNullOrEmpty(toolTip)) item.ToolTip = toolTip;
        item.Icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        item.Click += onClick;
        return item;
    }

    /// <summary>
    /// 右键菜单即将弹出: 首次建菜单, 并按当前这条视频(直播/普通)修正两个条目的显隐。
    ///
    /// ★★★ 首次右键必须**自己把菜单弹出来**(2026-11-16 修 issue #84 的"要点两下"):
    ///   菜单是懒建的, 第一次右键时 <see cref="ContextMenu"/> 还是 null。而 WPF 的
    ///   <c>ContextMenuService</c> 是以 **class handler** 注册的, 执行顺序在实例 handler **之前** ——
    ///   它那一趟去取菜单时还是 null, 于是 `e.TargetElement` 没被设置; 等本方法把菜单挂上,
    ///   弹出流程已经走完(源码里拿到 null 的 TargetElement 就直接 return)。
    ///   结果就是"第一次右键只是把菜单建好挂上, 第二次才弹"。
    ///   所以首次建菜单这一趟要 e.Handled + 手动 IsOpen, 补上 WPF 跳过的那一步。
    ///
    /// ★ 为什么旧注释写的是"不要手动 IsOpen": 那时菜单在 XAML 里预建、从构造起就挂在元素上,
    ///   class handler 每次都能取到菜单, WPF 自己弹得出来, 手动再弹反而是干扰。
    ///   改成懒建(见 <see cref="_menu"/>)之后前提就不成立了。
    /// </summary>
    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var firstTime = _menu == null;
        _menu ??= BuildMenu();

        var isLive = DataContext is VideoItem { IsLive: true };
        var isArticle = DataContext is VideoItem { IsArticle: true };
        if (_downloadVideoMenu != null)
            _downloadVideoMenu.Visibility = isLive || isArticle ? Visibility.Collapsed : Visibility.Visible;
        if (_watchLaterMenu != null)
            _watchLaterMenu.Visibility = isLive || isArticle ? Visibility.Collapsed : Visibility.Visible;

        ContextMenu = _menu;

        // 第一次: WPF 已经错过了取菜单的时机, 这一下自己弹(见方法头部的时序说明)
        if (firstTime) OpenMenuSelf(_menu, e);
    }

    /// <summary>
    /// 懒建菜单的"首次弹出": 标记事件已处理, 并按触发方式摆位后打开。
    /// 键盘触发(Shift+F10)时 CursorLeft 是 -1, 用 Center 而不是 MousePoint —— 否则会弹到鼠标
    /// 上次停留的位置, 与用户按键盘的位置毫无关系。
    /// </summary>
    private void OpenMenuSelf(ContextMenu menu, ContextMenuEventArgs e)
    {
        e.Handled = true;
        menu.PlacementTarget = this;
        menu.Placement = e.CursorLeft >= 0
            ? System.Windows.Controls.Primitives.PlacementMode.MousePoint
            : System.Windows.Controls.Primitives.PlacementMode.Center;
        menu.IsOpen = true;
    }

    private void OnExtraSourceChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        RebuildExtraMenuItems(sender as System.Collections.ObjectModel.ObservableCollection<BiliDesk.Models.CardMenuItem>);
    }

    /// <summary>
    /// 是否处于"可选中"模式(列表编辑模式)。
    /// 打开后: 封面左上角出现选中圆标, 且**点击卡片变成切换选中**而不是播放。
    /// 默认 false —— 卡片在首页/搜索/收藏等所有地方都在用, 这个开关必须是显式打开的。
    /// </summary>
    public static readonly DependencyProperty SelectableProperty = DependencyProperty.Register(
        nameof(Selectable), typeof(bool), typeof(VideoCard), new PropertyMetadata(false));

    public bool Selectable
    {
        get => (bool)GetValue(SelectableProperty);
        set => SetValue(SelectableProperty, value);
    }

    public VideoCard()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        // 右键菜单改成"第一次右键时才建"(见 _menu 的说明)。
        ContextMenuOpening += OnContextMenuOpening;
        // 卡片被复用/换数据时清掉手势标记: 列表容器回收时旧的一次 Down 可能没有配对的 Up,
        // 不清的话下一条视频会带着上一张卡片的"已按下"状态, 一个漏进来的 Up 就能误播。
        DataContextChanged += (_, _) =>
        {
            _pressInside = false;
            // 换数据 = 这张卡已经不再代表刚才那条视频, 预览必须收掉(否则旧画面会贴到新条目上)。
            VideoPreviewService.Instance.Leave(this);
        };
        // 卡片被虚拟化/切页销毁时也要收预览: 否则隐藏的卡片会继续在后台解码耗流量。
        Unloaded += (_, _) => VideoPreviewService.Instance.Leave(this);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_entered) return;
        _entered = true;

        // 「稍后再看」按钮状态: 订阅全局集合 + 首次需要时拉一次服务端列表
        HookLaterState();
        _ = WatchLaterState.EnsureLoadedAsync();
        RefreshLaterState();

        // 入场位移挂最外层(封面与文字一起上浮); 悬停缩放单独挂封面, 两者互不覆盖
        _trans = new TranslateTransform(0, 18);
        _coverScale = new ScaleTransform(1, 1);
        Root.RenderTransform = _trans;
        CoverCard.RenderTransform = _coverScale;
        CoverCard.RenderTransformOrigin = new Point(0.5, 0.5);

        // ★ 切 tab 重建的卡片**不播入场动画**(见 _seenItems 的说明): 直接落位。
        if (DataContext is VideoItem item && _seenItems.TryGetValue(item, out _))
        {
            _trans.Y = 0;
            Opacity = 1;
            return;
        }
        if (DataContext is VideoItem item2) _seenItems.Add(item2, null);

        // 入场: 只做一次**很快**的淡入(不再上浮)。原来 360ms 淡入 + 18px 上浮, 首屏/切 tab/进分区
        // 一次生成几十上百张卡同时播, 合成器一帧要混合几十个动画层 —— 用户报的"闪几下 / 第一秒卡顿"
        // 有一半来自这里。砍到 160ms 纯淡入: 观感仍是"柔和出现", 但动画负担降到原来的 1/4 以下
        // (时长减半 + 去掉位移那条动画通道)。
        Opacity = 0;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        _trans.Y = 0;
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        AnimateCoverScale(1.04);
        ShowLaterBar(true);
        StartPreviewHover();
    }

    /// <summary>
    /// 鼠标在卡片上**真的移动**过之后再预热 LibVLC(见 VlcCore.PrewarmOnDemand)。
    ///
    /// ★ 为什么不用 MouseEnter: 窗口刚出现时如果鼠标正好停在某张卡上, WPF 会补一个
    ///   MouseEnter —— 那不是用户想看的信号, 却会立刻把 LibVLC 的 ~28MB 常驻内存拉起来。
    ///   MouseMove 只由真实移动触发, 是更可靠的"意图"判据。
    /// </summary>
    private void OnHoverMove(object sender, MouseEventArgs e)
    {
        if (_prewarmRequested) return;
        _prewarmRequested = true;
        Services.Playback.PlayerRuntime.PrewarmOnDemand();
    }

    private bool _prewarmRequested;

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        // 按下后拖出卡片, 这一次抬起不再算点击(否则松手时如果恰好又滑回封面会误播)
        _pressInside = false;
        AnimateCoverScale(1);
        ShowLaterBar(false);
        // 移开就收掉预览(待生效的防抖与正在播的都算)
        VideoPreviewService.Instance.Leave(this);
    }

    // ------------------------------------------------------------ 悬停自动预览(2026-12-01)

    /// <summary>
    /// 悬停开始: 交给进程级 <see cref="VideoPreviewService"/> 排一个"停留一会儿再起播"的防抖任务。
    /// 编辑模式(Selectable)下点卡片是勾选而不是播放, 预览只会碍事, 直接不做。
    /// </summary>
    private void StartPreviewHover()
    {
        if (Selectable) return;
        if (DataContext is not VideoItem v) return;
        if (!VideoPreviewPolicy.IsPreviewable(v, Selectable)) return;
        VideoPreviewService.Instance.Hover(this, v);
    }

    void IVideoPreviewTarget.OnPreviewStarted(WriteableBitmap frame) => ShowPreview(frame);

    void IVideoPreviewTarget.OnPreviewEnded() => HidePreview();

    /// <summary>预览是锦上添花: 取流失败就安静地保持封面, 不弹提示、不打扰用户。</summary>
    void IVideoPreviewTarget.OnPreviewFailed() { }

    /// <summary>
    /// 贴预览画面并淡入(与卡片其它淡入保持同一节奏)。
    /// ★ 位图交给 Border 的 ImageBrush 显示(而不是 Image.Source): 这样预览画面跟着封面的圆角一起裁,
    ///   不会在四角露出方角。WriteableBitmap 原地更新时 ImageBrush 会自动重绘, 不必每帧换 Source。
    /// ★ 已经可见时不再重播淡入: vout 中途重建会让服务换一张新位图并再通知一次,
    ///   从 0 再淡入会闪一下。
    /// </summary>
    private void ShowPreview(WriteableBitmap frame)
    {
        if (PreviewBox == null || PreviewBrush == null) return;
        var wasVisible = PreviewBox.Visibility == Visibility.Visible;
        PreviewBrush.ImageSource = frame;
        PreviewBox.Visibility = Visibility.Visible;
        if (wasVisible) return;
        PreviewBox.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>收起预览: 松掉位图引用(位图由服务侧会话持有, 这里只是不再画它)。</summary>
    private void HidePreview()
    {
        if (PreviewBox == null || PreviewBrush == null) return;
        PreviewBox.BeginAnimation(UIElement.OpacityProperty, null);
        PreviewBox.Opacity = 1;
        PreviewBrush.ImageSource = null;
        PreviewBox.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------ 「稍后再看」状态

    private bool _laterHooked;

    /// <summary>订阅全局「稍后再看」集合(卡片被虚拟化回收时在 Unloaded 里摘掉)。</summary>
    private void HookLaterState()
    {
        if (_laterHooked) return;
        _laterHooked = true;
        WatchLaterState.Changed += OnLaterStateChanged;
        DataContextChanged += OnLaterDataContextChanged;
        Unloaded += OnLaterUnloaded;
    }

    private void OnLaterUnloaded(object sender, RoutedEventArgs e)
    {
        WatchLaterState.Changed -= OnLaterStateChanged;
        DataContextChanged -= OnLaterDataContextChanged;
        Unloaded -= OnLaterUnloaded;
        _laterHooked = false;
    }

    /// <summary>全局集合变了(任一卡片增删/整表重载): 所有卡片同步图标。</summary>
    private void OnLaterStateChanged() => RefreshLaterState();

    private void OnLaterDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => RefreshLaterState();

    /// <summary>
    /// 已加入 = 对勾 + 强调色底; 未加入 = 旗帜图标 + 半透明黑底。
    /// 判定用 item.Aid —— 解析侧已按接口 aid / bvid 换算兜底(见 VideoItem.ResolveAid),
    /// 热门/排行这类页不再是恒 0, 否则按钮永远不亮(2026-11-15 用户报的问题)。
    /// </summary>
    private void RefreshLaterState()
    {
        var item = DataContext as VideoItem;
        var inList = item != null && WatchLaterState.Contains(item.Aid);

        if (LaterIcon != null) LaterIcon.Text = inList ? "\uE73E" : "\uE7C1";
        if (LaterLabelText != null) LaterLabelText.Text = inList ? "从稍后再看移除" : "稍后再看";
        if (LaterButton != null)
        {
            LaterButton.Background = inList
                ? (TryFindResource("AccentBrush") as Brush ?? LaterNormalBrush)
                : LaterNormalBrush;
        }
    }

    /// <summary>未加入时的底色(半透明黑), 与 XAML 初始值一致。</summary>
    private static readonly Brush LaterNormalBrush = new SolidColorBrush(Color.FromArgb(0xB3, 0, 0, 0));

    /// <summary>左键在卡片上按下: 记下"这一次手势是我的"。Up 命中测试换了目标也不会误认。</summary>
    private void OnCardPress(object sender, MouseButtonEventArgs e) => _pressInside = true;

    /// <summary>
    /// 消费一次有效点击。返回 false = 这个 Up 没有配对的 Down(标题栏/浮层/最大化重排漏进来的),
    /// 调用方直接丢弃。
    /// </summary>
    private bool TakePress()
    {
        if (!_pressInside) return false;
        _pressInside = false;
        return true;
    }

    /// <summary>悬停放大(作用在封面卡片上, 用户要求"放大效果不要删")</summary>
    private void AnimateCoverScale(double zoom)
    {
        if (_coverScale == null) return;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var ms = TimeSpan.FromMilliseconds(180);
        _coverScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(_coverScale.ScaleX, zoom, ms) { EasingFunction = ease });
        _coverScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(_coverScale.ScaleY, zoom, ms) { EasingFunction = ease });
    }

    // ------------------------------------------------------------ 右上角「稍后再看」悬浮按钮

    /// <summary>
    /// 悬停封面时淡入右上角的「稍后再看」按钮(2026-11-12 用户要求, 参考 B 站客户端)。
    /// 直播卡片没有这个动作, 直接不显示; 隐藏时同时收起文字标签, 避免下次进来残留。
    /// </summary>
    private void ShowLaterBar(bool show)
    {
        if (show && DataContext is VideoItem { IsLive: true } or VideoItem { IsArticle: true }) show = false;

        LaterBar.IsHitTestVisible = show;
        LaterBar.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        if (!show) ShowLaterLabel(false);
    }

    /// <summary>悬停按钮时展开「稍后再看」文字(与 B 站客户端的悬停提示一致)。</summary>
    private void ShowLaterLabel(bool show)
        => LaterLabel.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(120)));

    private void OnLaterButtonEnter(object sender, MouseEventArgs e) => ShowLaterLabel(true);

    private void OnLaterButtonLeave(object sender, MouseEventArgs e) => ShowLaterLabel(false);

    /// <summary>
    /// 点悬浮按钮 = 加入稍后再看。
    /// ★ 必须 e.Handled = true: 按钮在 CoverCard 的 Grid 里, 不拦的话 Up 会冒泡到封面,
    ///   被 OnClick 当成"点开视频"(用户点的明明是稍后再看)。
    /// </summary>
    private void OnAddWatchLaterClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ToggleWatchLaterAsync().Forget();
    }

    /// <summary>打开这条视频。封面与标题是两个入口, 逻辑共用一份。</summary>
    private void OpenVideo()
    {
        // 点开 = 这一条的预览到此为止: 先收掉预览层(播放器窗口要复用同一套 LibVLC 资源),
        // 再走原来的打开流程。
        VideoPreviewService.Instance.Leave(this);

        if (DataContext is not VideoItem v) return;

        // 编辑模式下点击 = 勾选/取消勾选, 不再播放。
        // 这里直接改 IsSelected 而不是绑一个 CheckBox: 卡片的点击目标就是整卡,
        // 没必要再叠一个只有右下角能点的小方块。
        if (Selectable)
        {
            v.IsSelected = !v.IsSelected;
            return;
        }

        // 专栏条目(搜索/历史)走阅读页, 没有 bvid, 不能交给播放器。
        if (v.IsArticle)
        {
            new NavigationDispatcher(Window.GetWindow(this)).OpenArticle(v.ArticleId, v.Title);
            return;
        }

        // 直播间走另一条路: 拉直播流地址后交给播放器, 没有弹幕/点赞/进度上报
        if (v.IsLive)
        {
            Svc.Player.PlayLive(v.RoomId, v.Title);
            return;
        }

        Svc.Player.PlayVideo(v.Bvid, v.Title);
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (!TakePress()) return;   // 没有配对 Down 的 Up, 丢弃(见 _pressInside)
        OpenVideo();
    }

    /// <summary>点封面下方的标题 → 与点封面一样打开视频</summary>
    private void OnTitleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (!TakePress()) return;
        OpenVideo();
    }

    /// <summary>
    /// 点封面下方的 UP 主名 → 进 TA 的个人主页。
    /// 走的是和"播放器里点 UP 主头像 / 评论头像"完全相同的一条路(NavigationDispatcher):
    /// 在主窗口内容区盖一层带返回按钮的主页, 不另开独立窗口。
    ///
    /// ★ 列表没给 OwnerMid 时**先补查一次视频详情**(与 OnAddWatchLater 同款), 而不是直接弹提示:
    ///   提示等于"这条路走不通", 而详情接口几乎总能给出 owner.mid, 用户点一下就进去了。
    /// ★ async 方法 + Forget: await 期间卡片可能被虚拟化回收, 异常不冒全局弹框。
    /// </summary>
    private void OnAuthorClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (!TakePress()) return;
        OpenAuthorSpaceAsync().Forget();
    }

    private async System.Threading.Tasks.Task OpenAuthorSpaceAsync()
    {
        if (DataContext is not VideoItem v) return;

        var mid = v.OwnerMid;
        if (mid <= 0 && !string.IsNullOrEmpty(v.Bvid))
        {
            var (_, _, vd) = await Svc.Api.GetVideoAsync(v.Bvid);
            mid = vd?.OwnerMid ?? 0;
        }
        if (mid <= 0)
        {
            // 连详情都拿不到(例如动态里的部分转发), 给个明确反馈而不是毫无反应
            Svc.Toast.Show("没拿到 UP 主的 UID, 打不开主页");
            return;
        }
        new NavigationDispatcher(Window.GetWindow(this)).OpenUserSpace(mid.ToString());
    }

    // ------------------------------------------------------------ 右键菜单

    private VideoItem? Current => DataContext as VideoItem;

    // "查看封面大图"曾按用户要求移除(2026-09-26), 2026-10-31 预览窗重写后按新要求加回
    // (OnPreviewCover); MediaActions.ShowImage 同时被头像/私信图片预览使用。

    private void OnDownloadCover(object sender, RoutedEventArgs e)
    {
        var v = Current;
        if (v == null) return;
        MediaActions.SaveImageAsync(v.Cover, v.Title).Forget();
    }

    /// <summary>预览封面大图(2026-10-31 加回): 与"下载封面"同一个 Cover URL。</summary>
    private void OnPreviewCover(object sender, RoutedEventArgs e)
    {
        var v = Current;
        if (v == null) return;
        MediaActions.ShowImage(v.Cover, v.Title, Window.GetWindow(this));
    }

    private void OnDownloadVideo(object sender, RoutedEventArgs e)
    {
        var v = Current;
        if (v == null || string.IsNullOrEmpty(v.Bvid)) return;
        // 列表页的卡片没有 cid, 由 DownloadActions 补查详情后弹选择窗
        // (清晰度 + 保存位置, 用户 2026-11-14 要求)
        DownloadActions.ShowAndDownloadAsync(
            v.Bvid, 0, v.Title, QualityPreference.RequestQn(Svc.Settings.PreferredQualityQn),
            Window.GetWindow(this), v.Cover).Forget();
    }

    /// <summary>
    /// 一键屏蔽这个 UP 主(精确同名 + UID)。规则是全局的, 所有已接入屏蔽的列表立刻生效。
    /// </summary>
    private void OnBlockUp(object sender, RoutedEventArgs e)
    {
        var v = Current;
        if (v == null) return;

        var author = (v.Author ?? "").Trim();
        if (author.Length == 0 && v.OwnerMid <= 0)
        {
            Svc.Toast.Show("这条没有 UP 主信息，屏蔽不了");
            return;
        }

        FilterService.Instance.BlockUp(author, v.OwnerMid);
        var label = author.Length > 0 ? author : $"UID {v.OwnerMid}";
        Svc.Toast.Show($"已屏蔽 UP 主「{label}」，可在首页「屏蔽」面板撤销");
    }

    /// <summary>
    /// 一键屏蔽这个标题(**完全相同**才隐藏)。只挡这一条, 同 UP 的其它视频不受影响。
    /// </summary>
    private void OnBlockTitle(object sender, RoutedEventArgs e)
    {
        var v = Current;
        if (v == null) return;

        var title = (v.Title ?? "").Trim();
        if (title.Length == 0) return;

        FilterService.Instance.BlockTitle(title);
        Svc.Toast.Show("已屏蔽这条视频，可在首页「屏蔽」面板撤销");
    }

    /// <summary>
    /// 把这条视频加进 B 站账号的「稍后再看」。
    ///
    /// 接口只认 avid。以前"搜索/推荐这类列表不下发 avid"要补查详情, 现在解析侧
    ///   已按接口 aid / bvid 换算兜底(见 VideoItem.ResolveAid), ResolveAidAsync 只在
    ///   两者都拿不到时才真正打一次 view 接口。
    /// 服务端对"已经在列表里"再调一次是幂等的(code 0), 所以不需要先去查列表。
    ///
    /// ★ 用 async 方法体 + Forget 而不是 async void: await 期间卡片可能已被虚拟化回收
    ///   (DataContext 换人), 异常也不再冒全局弹框。
    /// </summary>
    private void OnAddWatchLater(object sender, RoutedEventArgs e) => AddWatchLaterAsync().Forget();

    private async System.Threading.Tasks.Task AddWatchLaterAsync()
    {
        var v = Current;
        if (v == null || string.IsNullOrEmpty(v.Bvid)) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("稍后再看需要先登录");
            return;
        }

        var aid = await ResolveAidAsync(v);
        if (aid <= 0)
        {
            Svc.Toast.Show("没拿到这条视频的 avid, 加不了");
            return;
        }

        var (ok, err) = await Svc.Api.AddWatchLaterAsync(aid);
        if (ok) WatchLaterState.Set(aid, true);
        Svc.Toast.Show(ok ? "已加入稍后再看" : "加入失败: " + (err ?? "未知错误"));
    }

    /// <summary>
    /// 悬浮按钮: 在「加入」和「移除」之间切换(2026-11-12 用户要求)。
    /// 状态以 <see cref="WatchLaterState"/> 为准; 成功后本地立即反映并广播给所有卡片,
    /// 服务端列表才是持久化来源 —— 下次启动重新拉一次, 与账号完全一致。
    /// </summary>
    private async System.Threading.Tasks.Task ToggleWatchLaterAsync()
    {
        var v = Current;
        if (v == null || string.IsNullOrEmpty(v.Bvid)) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("稍后再看需要先登录");
            return;
        }

        var aid = await ResolveAidAsync(v);
        if (aid <= 0)
        {
            Svc.Toast.Show("没拿到这条视频的 avid, 操作不了");
            return;
        }

        if (WatchLaterState.Contains(aid))
        {
            var (ok, err) = await Svc.Api.RemoveWatchLaterAsync(aid);
            if (ok)
            {
                WatchLaterState.Set(aid, false);
                Svc.Toast.Show("已从稍后再看移除");
            }
            else
            {
                Svc.Toast.Show("移除失败: " + (err ?? "未知错误"));
            }
        }
        else
        {
            var (ok, err) = await Svc.Api.AddWatchLaterAsync(aid);
            if (ok)
            {
                WatchLaterState.Set(aid, true);
                Svc.Toast.Show("已加入稍后再看");
            }
            else
            {
                Svc.Toast.Show("加入失败: " + (err ?? "未知错误"));
            }
        }
    }

    /// <summary>
    /// 列表没下发 avid(搜索等页面)时补一次: 先按 bvid **本地换算**(热门/排行这些页
    ///   解析侧已经兜过底, 一般走不到这里), 换不出来再补查一次视频详情。
    /// </summary>
    private static async System.Threading.Tasks.Task<long> ResolveAidAsync(VideoItem v)
    {
        var aid = VideoItem.ResolveAid(v.Aid, v.Bvid);
        if (aid > 0)
        {
            v.Aid = aid;   // 回填, 免得同一条反复换算(与 FavoritesViewModel.EnsureAidAsync 同款)
            return aid;
        }
        if (string.IsNullOrEmpty(v.Bvid)) return 0;
        var (_, _, vd) = await Svc.Api.GetVideoAsync(v.Bvid);
        return vd?.Aid ?? 0;
    }
}