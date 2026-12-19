using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;
using BiliDesk.Views;
using BiliDesk.Views.Controls;
using BiliDesk.Views.Pages;

namespace BiliDesk;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _vm = App.MainVm;

    /// <summary>
    /// 已建好的页面实例(切换时保留状态)。
    ///
    /// ★ **用到才建**(2026-10-01): 以前构造窗口时把 11 个页面全 `new` 一遍, 实测这一笔要
    ///   **三百多毫秒**(首页单独就占 276ms —— 它 XAML 最重), 全部压在启动那一下、而用户
    ///   首屏只会看到首页。改成 `PageOf(key)` 惰性建: 启动只付首页那一笔, 其余摊到"用户真的
    ///   点进那个页面"的时刻。
    ///
    /// 安全前提(都成立才敢这么改):
    ///   · 每个页面都在自己的 `Loaded` 里拉数据, 构造时**不**发请求 ⇒ 晚建不会漏加载;
    ///   · 每个页面本来就是"实例长期缓存、状态保留" ⇒ 晚建不改变语义, 只是把"什么时候建"推后;
    ///   · `_pages` 只在本类里读写(见 PageOf), 没有别处遍历它。
    /// </summary>
    private readonly Dictionary<PageKey, FrameworkElement> _pages = new();

    /// <summary>
    /// 内嵌页的返回栈(2026-11-21)。
    ///
    /// ★ 原来内嵌层只有**一层**: UP 主页 → 合集详情 是直接替换 Content,
    ///   点返回就一路退到导航页 —— 用户的心智却是"回到刚才的 UP 主页"。
    ///   ⇒ 打开新内嵌页时把当前页压栈, 返回时先弹栈;
    ///   栈空了才真正收起内嵌层(露出导航页)。
    /// </summary>
    private readonly List<(FrameworkElement Page, string Title)> _embeddedHistory = new();

    /// <summary>返回栈上限: 防止"主页→详情→主页→…"无限点下去把页面对象全留在内存里。</summary>
    private const int MaxEmbeddedHistory = 10;

    private DispatcherTimer? _toastTimer;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        // 窗口几何记忆(2026-11-20, issue #98): 必须在 Show 之前套用 ——
        // 位置配合 WindowStartupLocation=Manual 才不会被 CenterScreen 覆盖。
        ApplyRememberedMainWindowPlacement();
        // 拖动/缩放停下来后再落盘(600ms 尾部防抖), 不在每个 LocationChanged 上写文件。
        SizeChanged += (_, _) => QueueMainWindowPlacementSave();
        LocationChanged += (_, _) => QueueMainWindowPlacementSave();

        // DataContext 在构造时就赋好了, 导航栏的 RadioButton 绑的就是 Current,
        // 所以高亮会停在启动项上(启动固定进首页)。

        _vm.PageChanged += OnPageChanged;
        Svc.Toast.Shown += ShowToast;
        // 鼠标侧键(拇指键) = 页面「返回 / 前进」。挂在窗口的隧道路由上, 不会被页面里的控件吃掉。
        PreviewMouseDown += OnPreviewMouseDown;

        // 分区面板: 3 列数据, 每列 10 个分区(来源与生成说明见 PartitionCatalog)
        PartitionCol0.ItemsSource = PartitionCatalog.Columns[0];
        PartitionCol1.ItemsSource = PartitionCatalog.Columns[1];
        PartitionCol2.ItemsSource = PartitionCatalog.Columns[2];

        Loaded += OnLoaded;

        // ★★ 失焦后的空闲回收(2026-11-09 内存优化): 用户切到别的窗口/最小化后,
        //   等 5 秒确认不是"快速 Alt-Tab 回来", 再做一次阻塞式 GC + 交还工作集。
        //   为什么需要: 任务管理器里的"内存"是工作集, .NET 回收对象后不会主动把空闲页
        //   还给系统 —— 不显式 EmptyWorkingSet, 数字会一直停在峰值附近, 这就是用户看到的
        //   "不看视频也 200~300MB、滑几下 400MB 不回落"。
        //   为什么是失焦而不是前台空闲: 前台时阻塞 GC 会让界面卡一下, 不值当; 后台时
        //   用户看不见, 代价为零。
        Deactivated += OnDeactivatedTrim;
        Activated += OnActivatedCancelTrim;

        // ★★ 前台长时间无输入也回收一次(2026-11-09): 用户开着窗口但不操作(看标题/离开座位),
        //   工作集同样会停在 200~300MB。这里按"最后一次鼠标/滚轮/键盘输入"计时, 45 秒没动
        //   就做一次与失焦相同的空闲回收。
        //   · 有输入就重置 ⇒ 正常浏览时永远不会触发;
        //   · 播放器开着时 RequestIdleRelease 内部会避让(见 Services.Playback.PlayerRuntime.HasLivePlayers);
        //   · 回收只是把空闲页交还系统, 不丢数据 —— 下次操作最多多一次软缺页。
        PreviewMouseDown += OnUserActivity;
        PreviewMouseWheel += OnUserActivity;
        PreviewKeyDown += OnUserActivity;
        // F5 = 刷新当前页面(2026-11-12 用户要求"所有的刷新绑定到 F5")
        PreviewKeyDown += OnRefreshKey;
        // Esc 关闭动态详情 / 评论输入面板(更靠内, 走隧道先处理)
        PreviewKeyDown += OnDynamicDetailKeyDown;
        // Esc = 返回上一级(2026-11-28)。必须用冒泡: 搜索框自己要处理 Esc, 见 OnBackKeyDown。
        KeyDown += OnBackKeyDown;
        Loaded += (_, _) => StartForegroundIdleTimer();
        Closed += (_, _) => _foregroundIdleTimer?.Stop();
    }

    // ------------------------------------------------------------ 前台空闲回收

    /// <summary>最后一次用户输入的时刻(<see cref="Environment.TickCount64"/>)。</summary>
    private long _lastInputTick = Environment.TickCount64;

    /// <summary>前台无输入多久之后回收。见构造函数里的说明。</summary>
    private const int ForegroundIdleMs = 45_000;

    private DispatcherTimer? _foregroundIdleTimer;

    private void OnUserActivity(object sender, InputEventArgs e)
        => _lastInputTick = Environment.TickCount64;

    // ------------------------------------------------------------ F5 刷新

    /// <summary>
    /// F5 = 刷新当前页面(2026-11-12 用户要求"所有的刷新绑定到 F5")。
    /// 优先走页面自己的 <see cref="IRefreshable"/>: 首页/关注/分区/我的页的刷新带
    /// "滚回顶部、短内容补页"等视图动作, 必须复用它们原来那条路径;
    /// 只绑了命令的页面(历史/收藏/稍后再看/缓存/消息/UP 主页)退化为执行刷新命令。
    /// 内嵌页(UP 主主页等)盖在 PageLayer 上时, 先刷它。
    ///
    /// ★ 2026-11-28: 快捷键可配置后, 这里不再写死 Key.F5, 而是查 ShortcutService 的映射。
    /// </summary>
    private void OnRefreshKey(object sender, KeyEventArgs e)
    {
        // 设置页正在录制新快捷键时, 不能把这次按键当成"刷新"用掉 ——
        // 用户完全可能把某个播放器动作改成 F5(主窗口的处理器比捕获框先收到隧道事件)。
        if (ShortcutBox.IsAnyCapturing) return;

        if (Svc.Shortcuts.Match(e) != ShortcutAction.Refresh) return;

        // 用户把刷新改成字母键后, 输入框里的正常打字不能被抢走。
        // 默认的 F5 是功能键, 保持"任何焦点下都能刷新"的原有手感。
        if (ShortcutService.RealKey(e) != Key.F5 && IsEditingText()) return;

        e.Handled = true;

        if (EmbeddedHost.Visibility == Visibility.Visible)
        {
            if (EmbeddedContent.Content is IRefreshable embeddedPage)
            {
                embeddedPage.Refresh();
                return;
            }
            TryRefreshByCommand(EmbeddedContent.Content as FrameworkElement);
            return;
        }

        if (_currentPage is IRefreshable page)
        {
            page.Refresh();
            return;
        }
        TryRefreshByCommand(_currentPage);
    }

    /// <summary>焦点是否在可编辑文本里(把刷新改成字母键后, 不能抢走正常打字)</summary>
    private static bool IsEditingText()
        => Keyboard.FocusedElement is TextBoxBase or PasswordBox;

    /// <summary>页面没有实现 <see cref="IRefreshable"/> 时: 直接执行 ViewModel 上的刷新命令。</summary>
    private static void TryRefreshByCommand(FrameworkElement? page)
    {
        var vm = page?.DataContext;
        if (vm == null) return;
        foreach (var name in new[] { "RefreshCommand", "ReloadCommand" })
        {
            if (vm.GetType().GetProperty(name)?.GetValue(vm) is not ICommand cmd) continue;
            if (cmd.CanExecute(null)) cmd.Execute(null);
            return;
        }
    }

    private void StartForegroundIdleTimer()
    {
        if (_foregroundIdleTimer != null) return;
        _foregroundIdleTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(15),
        };
        _foregroundIdleTimer.Tick += (_, _) =>
        {
            // 后台/最小化由 Deactivated 那条路负责, 这里只处理"窗口在前台但没人动"
            if (!IsActive || !IsVisible || WindowState != WindowState.Normal) return;
            if (Environment.TickCount64 - _lastInputTick < ForegroundIdleMs) return;
            // 正在看视频: 不做阻塞式 GC/交还工作集(会打断播放/渲染), 但也不能"完全不回收" ——
            // 连续看几小时内存只涨不落。播放期改走温和路径(后台并发回收, 不阻塞 UI),
            // 闸门见 MemoryTrimPolicy(2026-12-05)。
            if (Services.Playback.PlayerRuntime.HasLivePlayers)
            {
                MemoryTrim.RequestPlaybackTrim();
                return;
            }
            // ★ 2026-12-05: 这条路径跑在"窗口**还可见**、只是没人操作"的时刻 ——
            //   传 IsVisible 让 MemoryTrim 改走温和路径, 不在用户眼前做阻塞式 GC + 交还工作集
            //   (见 MemoryTrim.RequestIdleRelease 的 windowVisible 说明)。
            MemoryTrim.RequestIdleRelease(windowVisible: IsVisible);
        };
        _foregroundIdleTimer.Start();
    }

    /// <summary>失焦多久之后回收。见构造函数里的说明。</summary>
    private const int IdleTrimDelayMs = 5000;

    private DispatcherTimer? _idleTrimTimer;

    private void OnDeactivatedTrim(object? sender, EventArgs e)
    {
        _idleTrimTimer ??= CreateIdleTrimTimer();
        _idleTrimTimer.Stop();
        _idleTrimTimer.Start();
    }

    private void OnActivatedCancelTrim(object? sender, EventArgs e) => _idleTrimTimer?.Stop();

    private DispatcherTimer CreateIdleTrimTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(IdleTrimDelayMs),
        };
        t.Tick += (_, _) =>
        {
            t.Stop();
            // 期间可能又激活了(Alt-Tab 回来), 那就不要动
            if (IsActive) return;
            // 收进托盘(Hide(), 非最小化)时由 OnClosing 那条路负责; 最小化要继续往下面走 ——
            // 最小化窗口的 IsVisible 是 false, 不能把它当成"隐藏到托盘"跳过。
            if (!IsVisible && WindowState != WindowState.Minimized) return;
            // 正在看视频时不要做阻塞式 GC/交还工作集 —— 会打断播放/渲染。
            // ★ 2026-12-05: 但不能"完全不回收"(长时播放内存只涨不落) ⇒ 改走温和的播放期路径。
            if (Services.Playback.PlayerRuntime.HasLivePlayers)
            {
                MemoryTrim.RequestPlaybackTrim();
                return;
            }
            // ★ 2026-12-05: 失焦但窗口仍**在屏幕上**(用户只是切到别的窗口并排看)时,
            //   阻塞式回收仍然可能被看到 —— 交给 MemoryTrim 按可见性分流。
            //   真正的"完全看不见"(最小化 / 收进托盘)才走完整的阻塞式释放。
            MemoryTrim.RequestIdleRelease(windowVisible: IsVisible);
        };
        return t;
    }

    /// <summary>
    /// 取某个页面的实例, 没有就现建一个并缓存(见 _pages 的说明)。
    ///
    /// 页面的 DataContext 必须跟着实例一起建: 各页 VM 的构造里会订阅服务(搜索历史变更、
    /// 推荐算法变更…), 那些是"页面活着就一直听着"的, 分开建会让订阅时机变得难以推理。
    /// </summary>
    private FrameworkElement PageOf(PageKey key)
    {
        if (_pages.TryGetValue(key, out var cached)) return cached;

        FrameworkElement page = key switch
        {
            PageKey.Home => new HomePage { DataContext = new HomeViewModel() },
            PageKey.Follow => new FollowPage { DataContext = new FollowViewModel() },
            PageKey.Search => new SearchPage { DataContext = new SearchViewModel() },
            PageKey.History => new HistoryPage { DataContext = new HistoryViewModel() },
            PageKey.Favorites => new FavoritesPage { DataContext = new FavoritesViewModel() },
            PageKey.Settings => new SettingsPage { DataContext = new SettingsViewModel() },
            // 我的页(2026-09-26 新增): 个人资料 + 快捷入口 + 收藏夹卡片
            PageKey.Mine => new MinePage { DataContext = new MineViewModel() },
            // 这两个页面不在左侧导航栏上: 消息入口在首页右上角工具列, 离线缓存入口在「我的」页
            PageKey.Cache => new CachePage { DataContext = new CacheViewModel() },
            PageKey.Messages => new MessagesPage { DataContext = new MessagesViewModel() },
            // 分区页(也不在导航栏上): 入口是左上角 logo 的分区面板
            PageKey.Region => new RegionPage { DataContext = new RegionViewModel() },
            // 稍后再看(也不在导航栏上): 入口是「我的」页的快捷入口
            PageKey.WatchLater => new WatchLaterPage { DataContext = new WatchLaterViewModel() },
            // 我的订阅(也不在导航栏上): 入口是「我的」页的「我的订阅」/「查看更多」
            PageKey.Subscription => new SubscriptionPage { DataContext = new SubscriptionViewModel() },
            // 新增 PageKey 必须在这里显式接上; 别用兜底静默落到某一页
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "未知页面")
        };

        _pages[key] = page;
        return page;
    }

    /// <summary>
    /// 鼠标侧键 = 页面「返回 / 前进」(2026-11-29 用户要求: 侧键包含前进 + 返回页面)。
    ///
    /// 默认按键映射(用户确认的标准映射):
    ///   · 后侧键 XButton1 = 返回上一页;
    ///   · 前侧键 XButton2 = 前进到下一页。
    /// ★ 2026-12-15 起这两颗键可在设置里关闭或改成别的鼠标键(见 Helpers.SideKeyNavigationPolicy),
    ///   下面用 binding.IsBack / IsForward 判定, 不再写死 XButton1 / XButton2。
    /// 语义是**浏览器式页面历史**(见 MainViewModel / PageHistory): 主窗口里任何切页都会被记住,
    /// 返回能回到上一页(包括首页 / 设置等导航页), 前进能重做刚返回掉的那一页。
    ///
    /// 内层优先: 动态详情 / 分区面板 / 内嵌页(UP 主主页等)仍先由返回逐层收起 ——
    /// 前进**不进入**内层, 只在内层都收起后沿页面历史前进。
    ///
    /// 为什么用 PreviewMouseDown: 底部的按钮 / 滑块会吃掉普通 MouseDown, 隧道事件从根往下走,
    /// 挂 Preview 就一定先经过我们这里。
    /// </summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 侧键映射自 2026-12-15 起可在设置里关闭或改成别的鼠标键(见 Helpers.SideKeyNavigationPolicy)。
        // ★ 每次鼠标按下都现读配置: 用户改完设置立刻生效, 不需要重启/事件广播。
        var binding = SideKeyNavigationPolicy.Resolve(
            Svc.Settings.SideKeyNavigationEnabled,
            Svc.Settings.SideKeyBackButton,
            Svc.Settings.SideKeyForwardButton);
        if (!binding.Enabled) return;

        var button = ToSideKeyButton(e.ChangedButton);
        if (binding.IsBack(button))
        {
            if (TrySideBack()) e.Handled = true;
            return;
        }
        if (binding.IsForward(button))
        {
            if (TrySideForward()) e.Handled = true;
        }
    }

    /// <summary>WPF 鼠标键 → 侧键策略枚举(与 WPF 的换算只在这里做, 策略本身可单测)。</summary>
    private static SideKeyButton ToSideKeyButton(MouseButton button) => button switch
    {
        MouseButton.XButton1 => SideKeyButton.XButton1,
        MouseButton.XButton2 => SideKeyButton.XButton2,
        MouseButton.Middle => SideKeyButton.Middle,
        _ => SideKeyButton.None,
    };

    /// <summary>侧键「返回」: 先逐层收内层(动态详情 / 分区面板 / 内嵌页), 再退页面历史。</summary>
    private bool TrySideBack()
    {
        if (TryGoBackInnerLayers()) return true;
        var current = _vm.Current;
        return PageBackPolicy.IsChildPage(current)
            ? _vm.GoBackFromChild(current)
            : _vm.TryGoBack();
    }

    /// <summary>侧键「前进」: 内层可见时不吃(前进不进入内层), 否则沿页面历史前进。</summary>
    private bool TrySideForward()
    {
        if (_dynamicDetailOpen ||
            PartitionPanel.Visibility == Visibility.Visible ||
            EmbeddedHost.Visibility == Visibility.Visible)
            return false;
        return _vm.TryGoForward();
    }

    /// <summary>
    /// 收内层(由内到外): ①动态详情(评论输入面板先收面板) ②分区面板 ③内嵌页。
    /// 返回 true = 确实收掉了一层。Esc 与侧键返回共用。
    /// </summary>
    private bool TryGoBackInnerLayers()
    {
        if (_dynamicDetailOpen)
        {
            // 与 Esc 原本的处理一致: 评论输入面板开着时先收面板, 再按一次才关详情。
            if (DynamicDetailHost.IsComposerOpen) DynamicDetailHost.CloseComposer();
            else CloseDynamicDetail();
            return true;
        }

        // 分区面板压在内嵌页上面, 优先级更高(点开 logo 后它盖住整个内容区)。
        if (PartitionPanel.Visibility == Visibility.Visible)
        {
            HidePartition();
            return true;
        }

        if (EmbeddedHost.Visibility == Visibility.Visible)
        {
            GoBackEmbedded();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Esc = 返回上一级(2026-11-28, 语义保持不变): 内层 → 子页面来源页; 导航页不动作。
    ///
    /// ★ 与鼠标侧键**不再完全相同**(2026-11-29): 侧键还额外沿页面历史前进/后退,
    ///   Esc 仍只做"返回上一级" —— 用户没要求把 Esc 也变成浏览器后退, 保持原手感。
    /// </summary>
    /// <returns>true = 确实退了一层, 调用方据此决定吞不吞这次输入。</returns>
    private bool TryGoBackOneLevel()
    {
        if (TryGoBackInnerLayers()) return true;

        // ④ 子页面: 回到进入本页时的来源页(见 MainViewModel._origins 的说明)。
        var current = _vm.Current;
        if (!PageBackPolicy.IsChildPage(current)) return false;
        return _vm.GoBackFromChild(current);
    }

    /// <summary>
    /// Esc = 返回上一级(2026-11-28 用户要求, 走 <see cref="TryGoBackOneLevel"/>;
    /// 与鼠标侧键不同, Esc 不做浏览器式页面后退)。
    ///
    /// ★★ 必须挂**冒泡**的 KeyDown, 不能挂 PreviewKeyDown:
    ///   页面里的搜索框(TabSearchBox / SearchBox)自己就在 KeyDown 里处理 Esc(先清关键词、
    ///   空了才收圆)。隧道事件从窗口根往下走, 比搜索框先到 —— 用 Preview 会把那一层抢掉,
    ///   表现就是"在搜索框里按 Esc 直接被弹回上一页"。
    ///   挂冒泡后, 搜索框处理完把事件标记成已处理, 这里根本收不到; 正是想要的顺序。
    /// ★ 动态详情那层由 OnDynamicDetailKeyDown(Preview)接管(它更靠内), 这里再兜一次
    ///   防重复处理; 焦点在可编辑输入框里时 Esc 属于输入框自己(例如私信草稿), 一律放行。
    /// </summary>
    private void OnBackKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled) return;
        if (_dynamicDetailOpen) return;
        if (Keyboard.FocusedElement is TextBox { IsReadOnly: false }) return;
        if (TryGoBackOneLevel()) e.Handled = true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 主界面窗口记忆: 构造期的定位在 PerMonitorV2 高缩放下可能是偏的(与播放器同因),
        // 实体化后再套一次, 再按真实显示器做一次"副屏被拔"的可见性兜底。
        ReapplyRememberedMainPlacement();
        // 首次显示不播入场动画: 窗口刚出来, 再叠一层淡入会很怪。
        ShowPage(_vm.Current, animate: false);
        _ = (PageOf(PageKey.Home) as HomePage)?.Init();
        PrewarmLazyPages();
    }

    // ------------------------------------------------------------ 懒建页面预热

    /// <summary>
    /// 空闲预热「历史 / 收藏 / 稍后再看」三个懒建页面(2026-11-29)。
    ///
    /// ★ 为什么: 页面对象常驻 PageLayer、切页只切 Visibility, 于是"第一次进入"要付一次
    ///   `new XxxPage()` 的整页 XAML 解析(在点击线程上同步执行, 界面会卡一下), 之后命中
    ///   <see cref="_pages"/> 缓存就流畅了 —— 正是"首次卡、再进不卡"的根。
    ///   这里把这三个页面的构造提前到**应用空闲**时做(每次空闲只建一个, 错开峰值),
    ///   用户真正点击时直接命中缓存, 点击帧只剩"挂载 + 空墙布局"。
    ///
    /// ★ 只**构造**、不 `AttachPage`、不进可视树 ⇒ 不触发 Loaded、不发起任何网络请求。
    /// ★ 只预热用户点名的三页, 不扩大常驻内存面。
    /// ★ 用户若在预热前就点了某页, 走原懒建路径, 结果一致。
    /// </summary>
    private void PrewarmLazyPages()
    {
        var queue = new Queue<PageKey>();
        queue.Enqueue(PageKey.History);
        queue.Enqueue(PageKey.Favorites);
        queue.Enqueue(PageKey.WatchLater);
        PumpPrewarm(queue);
    }

    private void PumpPrewarm(Queue<PageKey> queue)
    {
        if (queue.Count == 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (queue.Count == 0) return;
            var key = queue.Dequeue();
            // 已建过(用户先点过)就跳过; 构造失败也绝不影响导航
            if (!_pages.ContainsKey(key))
            {
                try
                {
                    using (DiagnosticsState.BeginUiOperation("页面预热 " + key))
                    {
                        PageOf(key);
                    }
                }
                catch (Exception ex)
                {
                    App.ReportError(ex);
                }
            }
            // 剩余页面在下一个空闲帧继续, 避免一次性吃掉一整帧
            PumpPrewarm(queue);
        }));
    }

    /// <summary>
    /// 关闭键的行为。
    ///
    /// 默认(**关闭时最小化到托盘** 打开): 取消这次关闭, 把窗口藏进托盘, 进程继续跑 ——
    /// 双击托盘图标恢复, 退出走托盘右键菜单。设置里关掉这个开关就恢复成"关掉即退出"。
    ///
    /// 两种情况必须放行, 否则会卡死退出流程:
    ///   1. App.IsExiting(托盘菜单点「退出」/ 系统关机注销) —— 那是明确要退, 不能再拦;
    ///   2. 启动流程里尚未建好主窗口时的显式 Shutdown。
    ///
    /// ShutdownMode 保持 OnMainWindowClose 不变: 关闭键的语义由这里决定,
    /// 而"真的退出"那条路走 Application.Shutdown(), 两条线互不干扰。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // ★ 必须放在"关闭到托盘"分支之前: 那条路会 Cancel 这次关闭,
        //   用户的心智仍然是"我关了一次窗口", 位置应该被记住。
        SaveMainWindowPlacement();
        if (!App.IsExiting && Svc.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            // ★ 收进托盘 = 用户明确不看了: 立刻做一次"GC + 交还工作集"。
            //   窗口已经隐藏, 阻塞几十毫秒不会被看到; 否则托盘里的进程会一直占着
            //   一屏封面/卡片的工作集, 任务管理器里显得"关不掉"。
            //   正在播放视频时跳过 —— 阻塞式 GC 会让画面/声音抖一下。
            //   ★ 2026-12-05: 走到这里时窗口**已经 Hide()** 了(不可见), 所以显式传 false
            //     才是本意 —— 完整的阻塞式释放 + 交还工作集: 用户看不见, 数字也立刻回落。
            if (!Services.Playback.PlayerRuntime.HasLivePlayers) MemoryTrim.RequestIdleRelease(windowVisible: false);
            return;
        }
        base.OnClosing(e);
    }

    private void OnPageChanged()
    {
        // 任何一次导航都意味着"离开内嵌页" —— 点导航栏里的任意一项(包括当前项)都会回到导航页,
        // 所以这里先无条件关掉它, 不要去猜用户想不想要那个覆盖层留着。
        HideEmbedded();
        HidePartition();
        ShowPage(_vm.Current, animate: true);
    }

    /// <summary>
    /// 左侧导航栏的点击。
    /// 用 Click + Tag 而不是直接绑 Command: RadioButton 点自己时不会再触发 Checked(已经是选中态),
    /// 而"点当前项"是有意义的 —— 它要负责把内嵌的 UP 主主页收起来。Click 每次都会来。
    /// </summary>
    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PageKey key }) _vm.Navigate(key);
    }

    // ------------------------------------------------------------ 内嵌页(UP 主主页等)

    /// <summary>
    /// 在主窗口内容区里打开一个页面: 盖在导航页之上, 自带一条"返回"头。
    ///
    /// 用于 UP 主主页这类"从当前页面点进去、又要能退回来"的页面。
    /// 以前这里是 new 一个独立 Window —— 观感像换了另一个程序, 关掉时还容易连主界面一起关,
    /// 而且那个窗口不在导航体系里, 点哪都回不到刚才的位置。
    /// </summary>
    public void ShowEmbeddedPage(FrameworkElement page, string title)
    {
        if (page == null) return;

        // ★ 2026-12-09: 清掉正文链接可能留下的鼠标捕获。
        //   只读 RichTextBox 点击 @提及后, 捕获常常还留在原评论的文本框上; 打开内嵌页
        //   等于换了"当前操作对象", 这时不清掉, 之后点主窗口任何位置都会被重定向回那个链接,
        //   表现为"点哪又跳一次对方主页"、返回按钮也点不动(每次点击都在重新打开主页)。
        MouseCaptureGuard.ReleaseFromRichTextLinks();

        // ★ 先把当前内嵌页压栈(2026-11-21): 从 UP 主页点进合集详情后, 返回要回到 UP 主页,
        //   而不是一路退到导航页。只有"从导航页第一次打开"时才清空历史。
        if (EmbeddedHost.Visibility == Visibility.Visible &&
            EmbeddedContent.Content is FrameworkElement current)
        {
            _embeddedHistory.Add((current, EmbeddedTitle.Text));
            if (_embeddedHistory.Count > MaxEmbeddedHistory)
                _embeddedHistory.RemoveAt(0);   // 丢最旧的一层, 防止页面对象无限累积
        }
        else if (EmbeddedHost.Visibility != Visibility.Visible)
        {
            _embeddedHistory.Clear();
        }

        DisplayEmbeddedPage(page, title, animate: true);
    }

    /// <summary>
    /// 内嵌层当前显示的**就是**这个 UP 的主页。
    ///
    /// ★ 2026-12-09: 防"同一个主页被重复压栈"。点击 @提及/头像时若目标主页已经开着,
    ///   再 new 一个同样的 UserSpacePage 塞进内嵌层, 用户点一次「返回」只是回到另一份
    ///   一模一样的主页, 看起来像"返回没反应, 连点几下才退出去"。
    ///   调用方(NavigationDispatcher)据此直接复用现有页。
    /// </summary>
    public bool IsShowingUserSpace(long mid)
        => mid > 0
           && EmbeddedHost.Visibility == Visibility.Visible
           && EmbeddedContent.Content is UserSpacePage page
           && page.CurrentMid == mid;

    /// <summary>
    /// 内嵌页的「返回」: 有历史就弹回上一层, 没有才收起内嵌层露出导航页。
    /// 返回按钮与鼠标侧键都走这里(见 OnEmbeddedBackClick / OnPreviewMouseDown)。
    /// </summary>
    public void GoBackEmbedded()
    {
        if (_embeddedHistory.Count == 0)
        {
            HideEmbedded();
            return;
        }

        var last = _embeddedHistory[^1];
        _embeddedHistory.RemoveAt(_embeddedHistory.Count - 1);
        // 返回时不播入场动画: 上一页本来就"还在那里", 再淡入会显得像重新打开了一遍。
        DisplayEmbeddedPage(last.Page, last.Title, animate: false);
    }

    /// <summary>把指定页面放进内嵌层(不碰返回栈, 栈的入/出由调用方管理)。</summary>
    private void DisplayEmbeddedPage(FrameworkElement page, string title, bool animate)
    {
        // 先落定导航页/上一段内嵌页的 Claude 入场, 再准备新页。
        // 内嵌页会藏起整个 PageLayer, 不能让原页面停在内容半透明的中途。
        if (NavTransition.InFlight) NavTransition.FinishNow();
        NavTransition.PrepareIncoming(page);

        EmbeddedTitle.Text = title;
        EmbeddedContent.Content = page;

        // UP 主主页 / 番剧详情 / 合集详情 / 我的空间页的返回按钮放右上角
        // (2026-11-27、2026-11-28 用户要求): 标题仍在左, 返回贴右。
        // 按页面类型判断而不是按"谁调用了 ShowEmbeddedPage": 返回栈回弹的上一页也要还原同样的位置。
        var backOnRight = page is UserSpacePage or BangumiPage or SpaceCollectionPage or UserCenterPage
            or ArticlePage or ArticleCollectionPage;
        DockPanel.SetDock(EmbeddedBackButton, backOnRight ? Dock.Right : Dock.Left);
        EmbeddedTitle.Margin = backOnRight ? new Thickness(0) : new Thickness(14, 0, 0, 0);

        // 页面层整体藏起来(显示中的那一页保持原状, 收起内嵌页后立刻还原, 不必重新布局)
        PageLayer.Visibility = Visibility.Collapsed;
        EmbeddedHost.BeginAnimation(OpacityProperty, null);
        EmbeddedHost.Opacity = 1;
        EmbeddedHost.Visibility = Visibility.Visible;
        page.UpdateLayout();

        if (animate)
        {
            // 与导航页完全相同的 Claude 入场: 170ms 淡入 + 8px 上浮, 不再单独维护一套参数。
            NavTransition.Enter(page);
        }
        else
        {
            // 返回栈弹回时上一页仍保留原状, 不重播入场。
            NavTransition.Cancel();
            NavTransition.ResetVisual(page);
        }

        // 触发源可能在别的窗口上(例如在播放器里点了 UP 主头像)。
        // 那样页面虽然已经内嵌到主窗口, 用户却看不到 —— 所以这里主动把主窗口提到前面。
        // 只在"没最小化"的前提下 Activate, 不去动别人的窗口状态。
        if (!IsActive)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
    }

    /// <summary>关掉内嵌层, 露出之前的导航页。导航切换走这里, 返回走 <see cref="GoBackEmbedded"/>。</summary>
    public void HideEmbedded()
    {
        // 收起内嵌层 = 整段内嵌浏览结束, 历史一并清掉(下个入口重新开始)
        _embeddedHistory.Clear();
        // 收起时先取消内嵌页入场, 避免旧 Completed 回调在页面释放后继续改视觉状态。
        if (NavTransition.InFlight) NavTransition.FinishNow();
        if (EmbeddedHost.Visibility != Visibility.Visible) return;
        EmbeddedHost.BeginAnimation(OpacityProperty, null);
        EmbeddedHost.Opacity = 0;
        EmbeddedHost.Visibility = Visibility.Collapsed;
        // 释放页面对象: 下次点进来重新 new 一个, 顺带重新拉一次数据(而不是显示上次的旧资料)
        EmbeddedContent.Content = null;
        PageLayer.Visibility = Visibility.Visible;
        // 回来时把"离开期间变过的屏蔽条件"补刷掉(内嵌的 UP 主主页也一样)
        FilterService.Instance.RefreshPendingVisible();
    }

    private void OnEmbeddedBackClick(object sender, RoutedEventArgs e) => GoBackEmbedded();

    /// <summary>
    /// 切到「搜索」页并立刻用给定关键词搜一次(首页右上角搜索卡用)。
    ///
    /// 刻意不新开窗口: 搜索页本来就在左侧导航栏里, 走同一套切页逻辑 ——
    /// 用户之后从搜索页点别的导航项时, 位置关系仍然是熟悉的那一套。
    /// </summary>
    public void NavigateToSearch(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return;

        if (PageOf(PageKey.Search) is SearchPage page && page.DataContext is SearchViewModel vm)
        {
            // setter 会把"搜索历史条"收起来, 并顺带问一次联想词;
            // 但这次是"带着关键词跳过来", 卡片还没展开, 那次请求没有意义 —— 立刻清掉。
            // 用户之后聚焦搜索框时会按当前关键词重新请求。
            vm.Keyword = keyword.Trim();
            Svc.SearchSuggestions.Clear();
            _ = vm.SearchAsync();
        }

        _vm.Navigate(PageKey.Search);

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 切到「消息」页并直接打开与指定 UP 的私信会话(UP 主主页「私信」入口)。
    ///
    /// 与 <see cref="NavigateToSearch"/> 同一套路 —— 不新开窗口, 走导航栏那套切页。
    /// 先切页(同步上屏), 再把"要打开哪个会话"交给消息页的 VM:
    /// 会话列表还没加载过时由 VM 记下目标, LoadAsync 拉完会话后选中它。
    /// </summary>
    public void NavigateToMessageUser(long mid, string name = "", string face = "")
    {
        if (mid <= 0) return;

        _vm.Navigate(PageKey.Messages);
        if (PageOf(PageKey.Messages) is MessagesPage page &&
            page.DataContext is MessagesViewModel vm)
        {
            _ = vm.OpenConversationAsync(mid, name, face);
        }

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 切到某个分区页并加载数据。入口: 左上角 logo 的分区面板。
    /// 与 NavigateToSearch 同一套路 —— 不新开窗口, 走导航栏那套切页。
    /// 返回 Task 而不是 async void: 调用方(分区面板点击)不关心结果, 但异常必须能顺着
    /// Task 走, 而不是变成进程级未处理异常。
    ///
    /// ★★ 顺序必须是"**先切页, 再拉数据**"(2026-10-02 修, 用户报"第一次进分区页卡一秒才加载"):
    ///   原来的写法是 `await page.OpenAsync(...)` 之后才 `_vm.Navigate(PageKey.Region)` ——
    ///   于是整个网络请求(首次进某分区实测 ~1s)期间, 界面**还停在首页**、分区页压根没上屏,
    ///   用户看到的就是"点了没反应 / 卡了一秒", 然后页面突然跳出来。而分区页上那个
    ///   「正在加载…」转圈绑的是 `RegionViewModel.Loading`, 页面不上屏它永远没机会显示。
    ///   切开之后: 切页是同步的(立即上屏, 转圈开始转), 数据在后台填。
    ///   ★ 注意别把 await 挪回来"顺手"等待 —— 那样等于把上面这个 bug 再写一遍。
    /// </summary>
    public async Task NavigateToRegion(string name, int tid)
    {
        // 先去分区页(同步上屏) —— 转圈立刻可见, 不再有"点了卡一秒"的空白期
        _vm.Navigate(PageKey.Region);
        if (PageOf(PageKey.Region) is RegionPage page) await page.OpenAsync(name, tid);

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // ------------------------------------------------------------ 切页过渡

    /// <summary>切页过渡。导航页与内嵌页统一使用 Claude 风格, 见 <see cref="PageTransition"/>。</summary>
    private PageTransition? _navTransition;

    private PageTransition NavTransition => _navTransition ??= new PageTransition();

    /// <summary>当前可见页面。页面对象常驻 <see cref="PageLayer"/>，切页只切 Visibility。</summary>
    private FrameworkElement? _currentPage;

    /// <summary>
    /// 切换页面。
    ///
    /// ★★★ 2026-11-07 重做: 页面**不再摘出可视树**，全部常驻 PageLayer。
    ///   旧实现每次切页都把 ContentControl.Content 换掉，旧页一离开可视树就丢了布局状态；
    ///   首页是零虚拟化卡片墙，重新挂回时要重新测量/排布整棵树 —— 本机探针实测
    ///   430 张卡 89ms、830 张 176ms、1530 张 278ms，慢机器上就是用户报的"白屏一秒"。
    ///   现在旧页只是 Visibility.Collapsed（不渲染、不参与布局，但**布局状态保留**），
    ///   探针实测 830 张卡 Collapsed→Visible 的 UpdateLayout 只要 11ms。
    ///
    /// ★ 新页一定先在**旧页仍然完整可见**的时候完成布局，然后再播过渡；
    ///   所以无论页面多重建、第一次建页要多久，用户看到的都是旧页，不会出现白底。
    ///
    /// ★ 2026-12-05: 默认改为 Claude 网页式入场 —— 旧页保持完整, 新页在旧页遮挡下布局;
    ///   起播同一拍换页并显示新页底色, 内容在 170ms 内快速淡入 + 上浮 8px。
    ///   整段只有一层内容参与动画, 不叠化新旧页面, 也不做缩放/位图缓存。
    ///   内嵌页同样复用 <see cref="PageTransition.Enter"/>, 全应用只保留这一套切页动画。
    /// </summary>
    private void ShowPage(PageKey key, bool animate)
    {
        // 切页时详情遮罩必须收掉, 否则会盖在新页面上
        if (_dynamicDetailOpen) CloseDynamicDetail(immediate: true);

        // 在途过渡先立即落定, 再建页/换页: 否则"建一个很重的页面"会卡住正在跑的动画
        // (首次建页要解析整棵 XAML, 首页实测 ~360ms)。
        if (NavTransition.InFlight) NavTransition.FinishNow();

        // ★ 诊断标记(2026-11-28): 建页 + 整页布局是已知最慢的 UI 路径之一
        //   (首次建首页实测 ~360ms, 之后还有目标页的 UpdateLayout)。
        //   冻结看门狗靠这个标记判断 UI 线程卡在哪(见 DiagnosticsState.BeginUiOperation)。
        //   ★ 标记必须包住 **PageOf(真正建页)** —— 只包 ShowAnimated 的话,
        //     最慢的那一段(解析整棵 XAML)反而落在标记外面, 等于没测到。
        using var _pageScope = DiagnosticsState.BeginUiOperation("切换页面到 " + key);

        var target = PageOf(key);

        // 首次显示(窗口刚出来)不播过渡: 那时还没有"上一个页面"可淡出。
        if (!animate)
        {
            NavTransition.Cancel();
            ShowImmediately(target);
            return;
        }

        // 目标就是当前页: 直接返回, 免得"点当前导航项"白播一段动画。
        if (ReferenceEquals(_currentPage, target)) return;

        ShowAnimated(target);
    }

    /// <summary>不播过渡、立即显示某一页(首次显示 / 过渡被打断时的兜底)。</summary>
    private void ShowImmediately(FrameworkElement page)
    {
        AttachPage(page);
        foreach (var child in PageLayer.Children.OfType<FrameworkElement>())
        {
            if (!ReferenceEquals(child, page) && child.Visibility != Visibility.Collapsed)
                child.Visibility = Visibility.Collapsed;
        }

        // 页面本身与它的内容都复位成不透明 —— 上一次过渡被打断时内容可能停在 0。
        NavTransition.ResetVisual(page);
        page.Visibility = Visibility.Visible;
        page.IsHitTestVisible = true;
        Panel.SetZIndex(page, 1);
        _currentPage = page;
        // 这页离开期间屏蔽条件可能变过: 先把挂起的视图补刷掉, 再交还给渲染(同一拍, 不会闪旧内容)
        FilterService.Instance.RefreshPendingVisible();
        MemoryTrim.RequestTrim();
    }

    /// <summary>带 Claude 风格入场地切到某一页。见 <see cref="ShowPage"/> 的说明。</summary>
    private void ShowAnimated(FrameworkElement target)
    {
        AttachPage(target);

        var outgoing = _currentPage;
        if (outgoing == null || ReferenceEquals(outgoing, target))
        {
            ShowImmediately(target);
            return;
        }

        // ★ z 序必须在目标页 Visible **之前**摆好: 页面是按创建顺序加进 Children 的,
        //   新页面天然排在后面(更靠上)。若先 Visible 再设 ZIndex, 它会在 UpdateLayout 那一拍
        //   直接盖住旧页 —— 用户会看到一眼"还没排好的新页面"。
        Panel.SetZIndex(target, 1);
        Panel.SetZIndex(outgoing, 2);

        // 目标页先完成布局: 此刻旧页仍然完整地盖在上面, 这里花多少时间用户都看不到白底。
        // (之前显示过的页面是 Collapsed 回来的, 布局状态还在, 这一句通常只要十几毫秒。)
        // ★ 必须在 Visible **之前**把它整页置为不可见: 页面底色是半透明的, 以不透明状态
        //   上屏哪怕一帧, 也会和旧页底色叠成更深的一档(见 NavTransition.PrepareIncoming)。
        //   起播时策略会在同一拍点亮新页底色, 内容此时仍为 0, 不会与旧页内容重叠。
        NavTransition.PrepareIncoming(target);
        target.Visibility = Visibility.Visible;
        target.IsHitTestVisible = false;
        // 旧页还完整盖在上面, 这里补刷挂起的屏蔽视图 —— 花的时间藏在过渡里, 用户看不到
        FilterService.Instance.RefreshPendingVisible();
        target.UpdateLayout();

        // 旧页保持完整且锁定点击; 策略起播时换页, 新页内容再快速淡入。
        outgoing.Visibility = Visibility.Visible;
        outgoing.IsHitTestVisible = false;

        NavTransition.Run(outgoing, target,
            swap: () =>
            {
                // Claude 策略在起播同一拍调用: 旧页内容仍完整, 新页内容为 0;
                // 收起旧页后新页只有底色, 随后内容淡入, 不存在两页内容同屏的帧。
                outgoing.Visibility = Visibility.Collapsed;
                Panel.SetZIndex(target, 2);
                Panel.SetZIndex(outgoing, 0);
                _currentPage = target;
            },
            done: () =>
            {
                target.IsHitTestVisible = true;
                MemoryTrim.RequestTrim();
            });
    }

    /// <summary>
    /// 把页面挂进 PageLayer(只挂一次)。页面常驻, 切页只改 Visibility —— 布局状态必须留住。
    /// 初始为 Collapsed + Opacity 0: 既不会在切页动画里抢先露出来, 也不参与布局。
    /// </summary>
    private void AttachPage(FrameworkElement page)
    {
        if (ReferenceEquals(page.Parent, PageLayer)) return;
        page.Visibility = Visibility.Collapsed;
        page.Opacity = 0;
        page.IsHitTestVisible = false;
        Panel.SetZIndex(page, 0);
        PageLayer.Children.Add(page);
    }

    // ------------------------------------------------------------ 账户区

    /// <summary>
    /// 左下角的头像账户区已撤(2026-09-26 用户要求): 登录入口收进「我的」页。
    /// 未登录时的登录窗口改由 MinePage 的"去登录"按钮调 OpenLoginWindow()。
    /// </summary>

    /// <summary>
    /// 按夹打开收藏页: 切过去并直接选中那个夹(供"按夹跳转"的入口使用)。
    /// 与 NavigateToRegion 同一套路 —— 不新开窗口, 走导航栏那套切页。
    /// </summary>
    public void OpenFavFolder(FavFolder folder)
    {
        if (folder == null) return;
        if (PageOf(PageKey.Favorites) is FavoritesPage page && page.DataContext is FavoritesViewModel vm)
        {
            if (vm.Folders.Count > 0)
            {
                // 已经加载过: 直接选中(尽量用集合里的同一个实例, 保证 chip 高亮对得上)
                var target = vm.Folders.FirstOrDefault(f => f.Id == folder.Id) ?? folder;
                _ = vm.SelectFolderAsync(target);
            }
            else
            {
                // 首次还没加载: 挂到预留位, 让页面的 LoadAsync 完成后选它
                vm.PendingFolder = folder;
            }
        }
        _vm.Navigate(PageKey.Favorites);

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // ------------------------------------------------------------ 分区面板(点左上角 logo 展开)

    private bool _partitionOpen;

    /// <summary>
    /// 左上角 logo: 点它展开分区面板(2026-10-13 用户要求"改回左上角 logo 点击后显示分区,
    /// 一切与以前保持一致" —— 这一版与 2026-10-12 之前完全一致)。
    /// ★ 用 MouseLeftButtonUp 而不是 Click: logo 是 Border, 没有 Click 事件。
    /// </summary>
    private void OnBrandLogoClick(object sender, MouseButtonEventArgs e) => OpenPartition();

    /// <summary>
    /// 展开分区面板(2026-10-12: 入口从"左上角 logo"搬到了**首页右下角工具栏**)。
    ///
    /// ★ 面板**仍然留在窗口左上角**展开 —— 入口搬了, 但展开位置没跟着搬:
    ///   分区是"导航级"的菜单, 从右下角按钮长出一张贴着左上的大面板会很别扭;
    ///   而左上角正好是导航栏的位置, 面板从那儿长出来仍然贴着它。
    ///   (真正会读代码的人会问"为什么不跟着入口走", 所以在这里写明。)
    ///
    /// RenderTransformOrigin=0,0 意味着缩放锚点是面板左上角, 动画看起来就是"从左上角长出"。
    /// </summary>
    public void OpenPartition()
    {
        if (_partitionOpen) return;
        _partitionOpen = true;

        PartitionScrim.Visibility = Visibility.Visible;
        PartitionPanel.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PartitionScrim.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        PartitionPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        PartitionScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        PartitionScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    /// <summary>收起分区面板(带缩放回缩 + 淡出动画)</summary>
    private void ClosePartition()
    {
        if (!_partitionOpen) return;
        _partitionOpen = false;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            PartitionScrim.Visibility = Visibility.Collapsed;
            PartitionPanel.Visibility = Visibility.Collapsed;
        };
        PartitionScrim.BeginAnimation(OpacityProperty, fade);
        PartitionPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        PartitionScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, 0.9, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        PartitionScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, 0.9, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
    }

    /// <summary>立刻收起、不播动画 —— 导航切页 / 鼠标侧键返回这类"打断"场景用</summary>
    private void HidePartition()
    {
        if (!_partitionOpen) return;
        _partitionOpen = false;

        PartitionScrim.BeginAnimation(OpacityProperty, null);
        PartitionPanel.BeginAnimation(OpacityProperty, null);
        PartitionScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PartitionScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PartitionScrim.Opacity = 0;
        PartitionScrim.Visibility = Visibility.Collapsed;
        PartitionPanel.Opacity = 0;
        PartitionPanel.Visibility = Visibility.Collapsed;
        PartitionScale.ScaleX = 1;
        PartitionScale.ScaleY = 1;
    }

    private void OnPartitionScrimClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ClosePartition();
    }

    private void OnPartitionItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PartitionItem item }) return;
        e.Handled = true;
        ClosePartition();
        // 原生分区页(与首页同一套卡片墙), 不再落网页版
        _ = NavigateToRegion(item.Name, item.Tid);
    }

    // ------------------------------------------------------------ 动态详情(应用级遮罩)

    private bool _dynamicDetailOpen;
    private int _dynamicDetailAnimGen;
    private Point _dynamicDetailOrigin = new(0.5, 0.5);

    /// <summary>
    /// 打开动态详情。
    /// ★ 遮罩挂在 MainWindow 根 Grid 上(而不是 FollowPage 里), 所以左侧导航栏也会一起变暗;
    ///   面板居中、底色恒不透明(亚克力下也读得清)。
    /// ★ source = 触发它的动态卡: 打开时把缩放原点放到卡片中心, 动画看起来就是"从卡片长出来";
    ///   关闭时从同一个原点缩回去。source 为 null(或卡片已被虚拟化回收)时退化为居中缩放。
    /// </summary>
    public void ShowDynamicDetail(DynamicItem item, bool focusComments, FrameworkElement? source = null)
    {
        if (item == null) return;

        _dynamicDetailOpen = true;
        var gen = ++_dynamicDetailAnimGen;

        DynamicDetailHost.SetItem(item, focusComments);

        // 先取消上一轮关闭动画, 并把视觉状态复位到"隐藏但可见"的起点
        StopDynamicDetailAnimations();
        DynamicDetailOverlay.Visibility = Visibility.Visible;
        DynamicDetailOverlay.Opacity = 0;
        DynamicDetailPanel.Opacity = 0;
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        DynamicDetailScale.ScaleX = 1;
        DynamicDetailScale.ScaleY = 1;

        // 等布局完成后才知道面板真实位置/尺寸, 才能把缩放原点算成卡片在面板里的相对坐标
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_dynamicDetailOpen || gen != _dynamicDetailAnimGen) return;

            _dynamicDetailOrigin = ComputeDynamicDetailOrigin(source);
            DynamicDetailPanel.RenderTransformOrigin = _dynamicDetailOrigin;
            DynamicDetailScale.ScaleX = 0.16;
            DynamicDetailScale.ScaleY = 0.16;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            DynamicDetailOverlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            DynamicDetailPanel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            var scale = new DoubleAnimation(0.16, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease };
            DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }));
    }

    /// <summary>关闭动态详情。immediate=true 用于切页等打断场景(不播动画)。</summary>
    public void CloseDynamicDetail(bool immediate = false)
    {
        if (!_dynamicDetailOpen) return;
        _dynamicDetailOpen = false;
        var gen = ++_dynamicDetailAnimGen;

        if (immediate)
        {
            StopDynamicDetailAnimations();
            DynamicDetailOverlay.Visibility = Visibility.Collapsed;
            DynamicDetailOverlay.Opacity = 0;
            DynamicDetailPanel.Opacity = 1;
            DynamicDetailScale.ScaleX = 1;
            DynamicDetailScale.ScaleY = 1;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (gen != _dynamicDetailAnimGen || _dynamicDetailOpen) return;
            StopDynamicDetailAnimations();
            DynamicDetailOverlay.Visibility = Visibility.Collapsed;
            DynamicDetailOverlay.Opacity = 0;
            DynamicDetailPanel.Opacity = 1;   // 复位, 下次打开从 0 淡入
            DynamicDetailScale.ScaleX = 1;
            DynamicDetailScale.ScaleY = 1;
        };

        DynamicDetailOverlay.BeginAnimation(OpacityProperty, fade);
        DynamicDetailPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        var scale = new DoubleAnimation(1, 0.16, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void StopDynamicDetailAnimations()
    {
        DynamicDetailOverlay.BeginAnimation(OpacityProperty, null);
        DynamicDetailPanel.BeginAnimation(OpacityProperty, null);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DynamicDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    /// <summary>
    /// 计算"卡片中心"在详情面板内的相对坐标(RenderTransformOrigin)。
    /// ★ 用 RootGrid 当共同祖先: 卡片在 PageLayer 里、面板在根 Grid 上, 二者不是父子关系,
    ///   直接 TransformToAncestor(面板) 会抛异常。
    /// </summary>
    private Point ComputeDynamicDetailOrigin(FrameworkElement? source)
    {
        try
        {
            if (source == null || !source.IsLoaded) return new Point(0.5, 0.5);
            var panelW = DynamicDetailPanel.ActualWidth;
            var panelH = DynamicDetailPanel.ActualHeight;
            if (panelW <= 0 || panelH <= 0) return new Point(0.5, 0.5);

            var sourceCenter = source.TransformToAncestor(RootGrid)
                .Transform(new Point(source.ActualWidth / 2, source.ActualHeight / 2));
            var panelTopLeft = DynamicDetailPanel.TransformToAncestor(RootGrid)
                .Transform(new Point(0, 0));

            var ox = (sourceCenter.X - panelTopLeft.X) / panelW;
            var oy = (sourceCenter.Y - panelTopLeft.Y) / panelH;
            // 卡片在列表很左边/很下边时原点可能超出面板, 留一点余量即可, 不要拉得太夸张
            ox = Math.Clamp(ox, -0.4, 1.4);
            oy = Math.Clamp(oy, -0.4, 1.4);
            return new Point(ox, oy);
        }
        catch
        {
            return new Point(0.5, 0.5);
        }
    }

    private void OnDynamicDetailScrimClick(object sender, MouseButtonEventArgs e)
    {
        if (DynamicDetailPanel != null && DynamicDetailPanel.IsMouseOver) return;
        CloseDynamicDetail();
        e.Handled = true;
    }

    // ------------------------------------------------------------ 切换账号面板(2026-12-13)

    /// <summary>点遮罩空白处关闭。面板内部挂着另一个处理器, 会先把事件吃掉。</summary>
    private void OnAccountScrimClick(object sender, MouseButtonEventArgs e)
    {
        App.MainVm.AccountSwitch.Close();
        e.Handled = true;
    }

    private void OnAccountPanelClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>点某一行 = 切到那个账号(当前账号点一下等于关闭面板)。</summary>
    private void OnAccountRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountItem item }) return;
        var vm = App.MainVm.AccountSwitch;
        if (item.IsCurrent) { vm.Close(); return; }
        if (vm.SwitchAccountCommand.CanExecute(item)) vm.SwitchAccountCommand.Execute(item);
    }

    /// <summary>行尾的小叉: 从这台电脑移除(VM 内部有确认 + 当前账号拦截)。</summary>
    private void OnRemoveAccountClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: AccountItem entry }) return;
        var vm = App.MainVm.AccountSwitch;
        if (vm.RemoveAccountCommand.CanExecute(entry)) vm.RemoveAccountCommand.Execute(entry);
    }

    private void OnDynamicDetailCloseClick(object sender, RoutedEventArgs e) => CloseDynamicDetail();

    private void OnDynamicDetailKeyDown(object sender, KeyEventArgs e)
    {
        // 设置页录制快捷键时, Esc 用于取消录制, 不能顺手把动态详情关掉
        if (ShortcutBox.IsAnyCapturing) return;
        if (e.Key != Key.Escape || !_dynamicDetailOpen) return;
        if (DynamicDetailHost.IsComposerOpen)
        {
            DynamicDetailHost.CloseComposer();
        }
        else
        {
            CloseDynamicDetail();
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------ Toast

    private void ShowToast(string message)
    {
        // ★ 2026-11-04 (issue #38): 连续/并发的提示不能每次都从透明度 0 重播淡入 ——
        //   下载进度以前 1~2 秒刷一条, 每次都"透明 → 不透明", 看起来就是每 1% 闪一下。
        //   已经显示(含正在淡出)时只换文字并保持不透明; 只有从隐藏状态出现才做一次淡入。
        var appearing = Toast.Visibility != Visibility.Visible;
        Toast.BeginAnimation(OpacityProperty, null);   // 撤掉可能还没跑完的淡出
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;

        if (appearing)
        {
            // 基值 = 终值 + FillBehavior.Stop: 动画结束落回 1, 不会停在动画值上。
            Toast.Opacity = 1;
            Toast.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
                { FillBehavior = FillBehavior.Stop });
        }
        else
        {
            Toast.Opacity = 1;
        }

        // 复用同一个定时器而不是每条提示都 new 一个: 短时间连发多条提示时,
        // 每次 new 都会留下一个短命对象和一个挂在它身上的 Tick 委托(得等 GC 才解绑)。
        if (_toastTimer == null)
        {
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
            _toastTimer.Tick += OnToastTick;
        }
        _toastTimer.Stop();   // 重排: 新提示的存活时间从这一刻重新算
        _toastTimer.Start();
    }

    private void OnToastTick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        // 基值先归 0: 淡出结束(Stop)时直接落到 0, 不会闪回不透明。
        Toast.BeginAnimation(OpacityProperty, null);
        Toast.Opacity = 0;
        var a = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(280))
        { FillBehavior = FillBehavior.Stop };
        a.Completed += (_, _) => Toast.Visibility = Visibility.Collapsed;
        Toast.BeginAnimation(OpacityProperty, a);
    }

    // ------------------------------------------------------------ 窗口几何记忆(2026-11-20, issue #98)
    //
    // 播放器从 2026-11-03 起就有"记住窗口大小和位置", 主界面一直没有 —— 每次启动都要重新拖。
    // 这里复用播放器那套纯逻辑(Helpers/PlayerWindowPlacement): 夹取、可见性兜底、
    // DPI 二次定位都与播放器保持同一套规则, 不另写一份容易漂移的几何代码。
    //
    // ★ 只在**常规态**采几何: 最大化/最小化时 ActualWidth/Height 是屏幕尺寸,
    //   记下来下次启动就会"一打开就铺满"(用户没这么要求过)。
    // ★ 采几何走 600ms 尾部防抖: 拖动时 LocationChanged 每帧都来, 直接写盘会同步 I/O 卡住拖动。

    /// <summary>主界面窗口几何的落盘延迟(ms)。</summary>
    private const int MainPlacementSaveDelayMs = 600;

    /// <summary>记忆位置不可用时, 至少留多少可见面积(与播放器同一套救援标准)。</summary>
    private const double MainPlacementVisibleMinWidth = 160;
    private const double MainPlacementVisibleMinHeight = 120;

    private DispatcherTimer? _mainPlacementTimer;

    /// <summary>构造期套用的记忆位置(供 Loaded 时二次套用, 见 ReapplyRememberedMainPlacement)。</summary>
    private PlayerWindowPlacement.PlacementRect? _rememberedMainPlacement;

    /// <summary>首次布局 + 二次定位结束前不采几何 —— 那时读到的是默认居中/半成品布局。</summary>
    private bool _mainPlacementArmed;

    private void ApplyRememberedMainWindowPlacement()
    {
        if (!Svc.Settings.RememberMainWindowPlacement) return;

        var w = Svc.Settings.MainWindowWidth;
        var h = Svc.Settings.MainWindowHeight;
        if (w <= 0 || h <= 0) return;

        // 尺寸夹到当前主屏工作区: 用户换到更小的显示器/改过缩放后, 旧尺寸不能把窗口顶出屏幕。
        var maxW = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 32);
        var maxH = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        Width = Math.Clamp((double)w, MinWidth, maxW);
        Height = Math.Clamp((double)h, MinHeight, maxH);

        // 没记过位置 ⇒ 保持 XAML 的 CenterScreen, 只还原大小(与播放器一致)。
        if (Svc.Settings.MainWindowLeft is not { } left || Svc.Settings.MainWindowTop is not { } top) return;

        var virtualScreen = new PlayerWindowPlacement.PlacementRect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        var clamped = PlayerWindowPlacement.ClampToBounds(
            new PlayerWindowPlacement.PlacementRect(left, top, Width, Height),
            virtualScreen,
            MainPlacementVisibleMinWidth, MainPlacementVisibleMinHeight);

        // ★ 必须改 Manual: XAML 里是 CenterScreen, 不改的话 WPF 会用居中结果覆盖手写的 Left/Top。
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = clamped.Left;
        Top = clamped.Top;
        _rememberedMainPlacement = clamped;
    }

    /// <summary>
    /// 窗口实体化后按真实 DPI 再套一次位置(dotnet/wpf#4127: 构造期的 Left/Top 是按猜的 DPI 换算的),
    /// 然后按"离它最近的显示器"确认至少有一块可点面积, 最后才放开几何采集。
    /// </summary>
    private void ReapplyRememberedMainPlacement()
    {
        if (!Svc.Settings.RememberMainWindowPlacement)
        {
            _mainPlacementArmed = true;
            return;
        }

        if (_rememberedMainPlacement is { } target)
        {
            Left = target.Left;
            Top = target.Top;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            EnsureMainWindowVisible();
            _mainPlacementArmed = true;
        }));
    }

    /// <summary>
    /// 副屏被拔掉 / 显示器重新排列后, 记忆点可能落在虚拟桌面的"洞"里。
    /// 按真实显示器兜一次: 可见面积不足就把窗口居中到那块显示器的工作区。
    /// </summary>
    private void EnsureMainWindowVisible()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
            if (screen == null) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
            var work = new PlayerWindowPlacement.PlacementRect(
                screen.WorkingArea.Left / scaleX,
                screen.WorkingArea.Top / scaleY,
                screen.WorkingArea.Width / scaleX,
                screen.WorkingArea.Height / scaleY);
            var actual = new PlayerWindowPlacement.PlacementRect(Left, Top, ActualWidth, ActualHeight);
            if (PlayerWindowPlacement.IntersectionArea(actual, work)
                >= MainPlacementVisibleMinWidth * MainPlacementVisibleMinHeight) return;

            var w = Math.Min(actual.Width, work.Width);
            var h = Math.Min(actual.Height, work.Height);
            Width = w;
            Height = h;
            Left = work.Left + (work.Width - w) / 2;
            Top = work.Top + (work.Height - h) / 2;
        }
        catch
        {
            // 拿不到屏幕/窗口句柄时保持现状: 位置记忆失败不该影响启动。
        }
    }

    /// <summary>几何变化 → (重新)启动落盘定时器。首次定位/最大化期间由 <see cref="_mainPlacementArmed"/> 挡住。</summary>
    private void QueueMainWindowPlacementSave()
    {
        if (!_mainPlacementArmed) return;
        if (!Svc.Settings.RememberMainWindowPlacement) return;
        if (!IsLoaded || WindowState != WindowState.Normal) return;

        _mainPlacementTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(MainPlacementSaveDelayMs)
        };
        _mainPlacementTimer.Tick -= OnMainPlacementSaveTick;
        _mainPlacementTimer.Tick += OnMainPlacementSaveTick;
        _mainPlacementTimer.Stop();
        _mainPlacementTimer.Start();
    }

    private void OnMainPlacementSaveTick(object? sender, EventArgs e)
    {
        _mainPlacementTimer?.Stop();
        SaveMainWindowPlacement();
    }

    /// <summary>
    /// 把当前常规几何写进设置。关闭时(含"关闭到托盘")也会调用一次。
    /// ★ 只认常规态: 最大化/最小化/未布局时读到的是屏幕尺寸或 0, 存进去会变成坏配置。
    /// </summary>
    private void SaveMainWindowPlacement()
    {
        if (!Svc.Settings.RememberMainWindowPlacement) return;
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        if (!double.IsFinite(Left) || !double.IsFinite(Top)) return;

        var rect = new PlayerWindowPlacement.PlacementRect(Left, Top, ActualWidth, ActualHeight);
        if (!PlayerWindowPlacement.IsUsable(rect, 100, 100)) return;

        Svc.Settings.SetMainWindowPlacement(rect.Width, rect.Height, rect.Left, rect.Top);
    }
}
