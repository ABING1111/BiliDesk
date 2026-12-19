using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace BiliDesk.Helpers;

/// <summary>
/// 卡片墙"铺满宽度"的规则：按容器实际宽度算出一行放几张、每张多宽，让卡片**随窗口大小一起变**，
/// 而不是固定 236 宽、右边空一截（或塞不下就换行）。
///
/// ## 挂在哪儿
/// 挂在卡片墙的 `<see cref="WrapPanel"/>` 上（`helpers:CardWall.Enable="True"`）。
/// 挂 WrapPanel 而不是 ItemsControl，是因为 WrapPanel 的 `ActualWidth` 正好就是"能摆卡片的宽度"，
/// 而它又是卡片的直接父级 —— 算出来的值写在**可继承的附加属性**上，卡片直接就能读到，不用逐级绑定。
///
/// ## 为什么要有迟滞
/// 卡片墙在 ScrollViewer 里、滚动条是 Auto：一旦内容超过一屏，竖向滚动条出现，
/// WrapPanel 的可用宽度会**突然少 17px**。按"算出来是几列就几列"的写法，这一下可能正好踩过列数阈值，
/// 于是"刚开始滚动，整墙从 4 列跳成 3 列" —— 非常难看。
/// 所以列数带死区（<see cref="Dead"/>）：已经在 N 列的，得真的窄出去 24px 才降到 N-1 列。
///
/// ## 与 VideoCard 的耦合（改一处要改两处）
/// 卡片自己的外边距是 `Margin="10,12"`（左右各 10）。<see cref="Gap"/> 必须等于这个水平外边距之和，
/// 否则"每行正好 N 张"就不成立。探针里有一条断言钉着这个关系。
/// </summary>
public static class CardWall
{
    /// <summary>
    /// 每张卡片占的横向**额外**空档 = VideoCard 的左右外边距之和(10 + 10)。
    /// 桌面端取 20: 与参考客户端的视频网格桌面间距(20px)一致, 卡片之间的留白更均匀。
    /// </summary>
    public const double Gap = 20;

    /// <summary>
    /// 视频卡(横封面)一列至少这么宽。低于它就减一列 —— 这个值决定了"窗口多大时是几列"。
    /// 取 260: 与参考客户端的响应式视频网格同一档(它的最小视频卡宽就是 260),
    /// 效果是"卡片更大、每行更少", 标题两行也不至于被挤断。
    /// </summary>
    public const double MinItemWidth = 260;

    /// <summary>
    /// 海报卡(竖封面, 如番剧/合集, 墙上传了 <c>Aspect="0.75"</c>)一列的最小宽度。
    /// ★ 故意比视频卡小: 竖封面按宽度算出来的高度本来就大(3:4), 用 260 会让每行只剩一两张、
    ///   海报大得离谱。220 与改动前的海报密度基本一致, 只把间距换成新的 20。
    /// </summary>
    public const double PosterMinItemWidth = 220;

    /// <summary>
    /// 窄窗口下的"保底列数"阈值(与参考客户端一致): 可用宽度能放下两/三张最小卡时,
    /// 不允许退化成一张卡撑满整行。数值是"卡片内容最小宽"(不含间隔)。
    /// </summary>
    private const double MinColumnsCardWidth = 140;
    /// <inheritdoc cref="MinColumnsCardWidth"/>
    private const double ThreeColumnsCardWidth = 160;

    /// <summary>自动列数的上限。超宽屏也不无限加: 再多列, 卡片会窄到标题只剩几个字。</summary>
    public const int MaxAutoColumns = 12;

    /// <summary>
    /// 用户指定的**固定列数**(0 = 自动, 按宽度算)。设置页"首页显示列数"写这里。
    ///
    /// ★ 语义: 指定了就**不按宽度算**(也不再走迟滞) —— 用户要的是"就是这几列",
    ///   而不是"尽量几列"。窗口太窄放不下时由 <see cref="ApplyTo"/> 的槽宽兜底(卡片会被压窄,
    ///   但列数不变), 这比"悄悄变成别的列数"更符合用户预期。
    /// ★ 它是**全局静态**的: 所有卡片页共用同一套列数(用户 2026-10-06 选定"所有卡片页统一")。
    ///   改完必须让所有已存在的墙立刻重算, 见 <see cref="RefreshAll"/>。
    /// </summary>
    public static int FixedColumns { get; private set; }

    /// <summary>固定列数的可选范围(设置页滑杆与夹取共用这一处)</summary>
    public const int FixedColumnsMin = 2;
    /// <inheritdoc cref="FixedColumnsMin"/>
    public const int FixedColumnsMax = 8;

    /// <summary>设置固定列数(0 = 恢复自动)。越界值会被夹到 <see cref="FixedColumnsMin"/>~<see cref="FixedColumnsMax"/>。</summary>
    public static void SetFixedColumns(int columns)
    {
        var v = columns <= 0 ? 0 : Math.Clamp(columns, FixedColumnsMin, FixedColumnsMax);
        if (FixedColumns == v) return;
        FixedColumns = v;
        RefreshAll();
    }

    /// <summary>把所有已挂 Enable 的墙立刻按新列数重算一遍(切列数时要立即看到效果)</summary>
    public static void RefreshAll()
    {
        System.Collections.Generic.List<FrameworkElement> alive;
        lock (_walls)
        {
            // 顺手清掉已经死掉的弱引用, 免得集合随页面切换无限增长
            _walls.RemoveAll(w => !w.TryGetTarget(out _));
            alive = _walls
                .Select(w => w.TryGetTarget(out var t) ? t : null)
                .Where(t => t != null)
                .Select(t => t!)
                .ToList();
        }

        foreach (var wall in alive)
        {
            if (!wall.IsLoaded) continue;
            RefreshNow(wall);
        }
    }

    /// <summary>已挂 Enable 的墙(弱引用集合: 页面会被销毁, 不能把它们钉住)</summary>
    private static readonly System.Collections.Generic.List<WeakReference<FrameworkElement>> _walls = new();

    /// <summary>列数的迟滞死区(折算成卡片宽度)。见类型注释里"滚动条"那段</summary>
    private const double Dead = 24;

    /// <summary>
    /// 每列预留的取整余量(DIP)。见 <see cref="Update"/> 里的说明 —— 专门用来吸收
    /// <c>UseLayoutRounding</c> 在非整数 DPI 下给每张卡带来的 &lt;0.5 DIP 放大。
    /// </summary>
    private const double RoundSlack = 1.0;

    /// <summary>
    /// 挂到卡片墙的 WrapPanel 上。**不挂就完全不参与**：卡片仍按设计宽度 236 排。
    /// </summary>
    public static readonly DependencyProperty EnableProperty =
        DependencyProperty.RegisterAttached(
            "Enable", typeof(bool), typeof(CardWall),
            new PropertyMetadata(false, OnEnableChanged));

    public static bool GetEnable(DependencyObject d) => (bool)d.GetValue(EnableProperty);
    public static void SetEnable(DependencyObject d, bool value) => d.SetValue(EnableProperty, value);

    /// <summary>
    /// 每张卡片应有的宽度。**Inherits** —— 写在 WrapPanel 上，卡片直接继承到。
    /// 默认值就是设计值，所以没挂 Enable 的列表行为与从前完全一致。
    /// </summary>
    public static readonly DependencyProperty ItemWidthProperty =
        DependencyProperty.RegisterAttached(
            "ItemWidth", typeof(double), typeof(CardWall),
            new FrameworkPropertyMetadata(236.0, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetItemWidth(DependencyObject d) => (double)d.GetValue(ItemWidthProperty);

    /// <summary>
    /// 封面高度。跟着宽度按 16:9 走 —— 否则卡片变宽了封面还是 132 高，画面会被拉扁。
    /// 同样 Inherits，同样默认设计值。
    /// </summary>
    public static readonly DependencyProperty CoverHeightProperty =
        DependencyProperty.RegisterAttached(
            "CoverHeight", typeof(double), typeof(CardWall),
            new FrameworkPropertyMetadata(132.0, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetCoverHeight(DependencyObject d) => (double)d.GetValue(CoverHeightProperty);

    /// <summary>
    /// 墙的**内容宽高比**(宽 ÷ 高)。默认 16/9 —— 视频封面是横的。
    ///
    /// 番剧海报是竖的(3/4), 所以那面墙挂 <c>Aspect="0.75"</c>:
    /// <see cref="ApplyTo"/> 里的封面高度是按这个比算出来的, 卡片只管读 CoverHeight。
    ///
    /// ★ 为什么把它做成墙上的附加属性, 而不是让海报卡自己按宽度算高度:
    ///   海报卡在 XAML 里拿不到"我这一列有多宽"(那是 WrapPanel 算完才写下的继承属性),
    ///   而 CoverHeight 正是为此存在的继承属性。多一个 Aspect 只是把同一个算式参数化,
    ///   两类卡片共用同一套"按宽度铺满"的逻辑, 不用各写一份。
    /// </summary>
    public static readonly DependencyProperty AspectProperty =
        DependencyProperty.RegisterAttached(
            "Aspect", typeof(double), typeof(CardWall),
            new PropertyMetadata(16.0 / 9.0));

    public static double GetAspect(DependencyObject d) => (double)d.GetValue(AspectProperty);
    public static void SetAspect(DependencyObject d, double value) => d.SetValue(AspectProperty, value);

    /// <summary>上次算出来的列数(迟滞要用它当起点; 0 = 还没算过)</summary>
    private static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.RegisterAttached("Columns", typeof(int), typeof(CardWall),
            new PropertyMetadata(0));

    /// <summary>
    /// 当前列数(只读)。卡片墙面板用它判断"折行还成不成立"(见 CardWallPanel.WrapStillFits)。
    ///
    /// ★ 判据必须用**目标值 + 列数**这种"全墙唯一"的量, 不能用各孩子**实际**的宽度:
    ///   渐进泵跑到一半时墙是"一半新一半旧"的, 那些宽度算出来的是中间态的折行,
    ///   会把"折行已经坏了"误判成没坏(实测: 省下 1/3 CPU 却换来 15 次 ±237px 上下横跳)。
    /// </summary>
    public static int GetColumns(DependencyObject d) => (int)d.GetValue(ColumnsProperty);

    private static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el) return;
        if ((bool)e.NewValue)
        {
            el.SizeChanged += OnWallSizeChanged;
            lock (_walls) _walls.Add(new WeakReference<FrameworkElement>(el));
        }
        else
        {
            el.SizeChanged -= OnWallSizeChanged;
            lock (_walls)
            {
                _walls.RemoveAll(w => !w.TryGetTarget(out var t) || ReferenceEquals(t, el));
            }
        }
        Update(el);
    }

    private static void OnWallSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement el) return;

        // ★★ 只有**窗口**的宽度变了才算"用户在缩放"(高度变化不算 —— 滚动加载会让内容一变高,
        //   那是正常的列表增长, 不是 resize)。墙自己的宽度变化还有一大类来源是**页面内部版式**:
        //   竖向滚动条出现/消失(约 18px, 见 ScrollBarAutoHide)、导航栏 Compact 档 72→60 的动画、
        //   页面内边距按档位切换 —— 这些必须当帧收敛, 不能进"缩放中"状态, 见 WindowResized。
        //   所有墙共用一个"缩放进行中"状态, 供卡片墙面板暂缓收敛、供各页面的自动加载闸门暂缓补页。
        //   ★ 0 → 实际宽度是**首次布局**, 不是用户缩放: 不能置位, 否则 `IsResizing` 会白挂
        //     220ms(这期间面板不收敛、页面不自动补页)。
        //   ★ 这一句同时负责**播种**窗口宽度(每次都读一次), 所以不受上面两个条件限制。
        var windowResized = WindowResized(el);
        if (e.WidthChanged && e.PreviousSize.Width > 0.5 && windowResized) NotifyLayoutResize();

        Update(el);
    }

    // ------------------------------------------------------------ 缩放状态(全局)

    /// <summary>
    /// 现在是不是"窗口正在改大小"。
    ///
    /// ★★★ 为什么需要它(2026-11-09 修"缩放窗口时卡片抽搐 + 自动下滑加载"):
    ///   窗口一改尺寸, WPF 会连续发 SizeChanged/ScrollChanged。原来的两条路径都会**逐帧**
    ///   干活:
    ///     · <see cref="CardWallPanel"/> 每帧刷新可见带 + 排一批卡片收敛 + 调锚点补偏移;
    ///     · 各页面的 <c>ScrollChanged</c> 只要看到"离底很近 / 内容不满一屏"就拉下一页 ——
    ///       而 resize 的中间态里 ScrollableHeight 是按新宽度重算的, 旧 VerticalOffset 会让
    ///       这两个判据临时为真 ⇒ 连续自动加载。
    ///   现在统一用一个"缩放进行中"的闸: 页面暂停自动加载; 模态拖动时面板暂停重排, 尺寸稳定
    ///   <see cref="ResizeSettleMs"/> 毫秒后发一次 <see cref="ResizeSettled"/>, 由面板
    ///   **一次性**收敛。用户看到的才是"松手后重排一次", 而不是每帧抽一下。
    ///   (最大化/还原这种非模态的一次性宽度跳变不走"等 settle": 见 CardWallPanel.OnWallResized,
    ///    它当帧 ConvergeForResize, 否则旧卡宽会先折成错误列数 —— 先 5 列再 4 列。)
    ///
    /// ★ 只认**宽度**变化: 卡片墙的高度会随滚动加载不断长, 把高度也当 resize 的话,
    ///   用户在正常翻页时会一直被当成"正在缩放", 收敛和自动加载都被冻结。
    ///
    /// ★★★ 而且只认**宿主窗口**的宽度变化(2026-11-21 修用户报"第一次进入卡片页只排 3 列,
    ///   一秒后瞬间跳回 4 列"): 墙自己的宽度还会因为**页面内部版式**变化 —— 竖向滚动条出现
    ///   占了约 18px、导航栏收窄、页面内边距切档。把它们也当缩放, 首屏卡片就会按**旧槽宽**
    ///   折行(每行少一张), 一直停在错误的列数上, 直到 220ms 后 settle 才一次性跳回来。
    ///   判据见 <see cref="WindowResized"/> / <see cref="ResizeSignal"/>。
    /// </summary>
    public static bool IsResizing { get; private set; }

    /// <summary>尺寸稳定(距最后一次宽度变化超过 <see cref="ResizeSettleMs"/>)时触发一次。</summary>
    public static event Action? ResizeSettled;

    /// <summary>距最后一次宽度变化多久算"稳定"。见 <see cref="IsResizing"/>。</summary>
    private const int ResizeSettleMs = 220;

    private static DispatcherTimer? _settleTimer;

    /// <summary>
    /// 最近一次"由卡片墙自己发起的滚动"的时刻(<see cref="Environment.TickCount64"/>)。
    ///
    /// ★ 用途: 各页面的自动加载闸门要忽略这种滚动。它只是 <see cref="CardWallPanel"/>
    ///   为了在重排后把可见区钉回原位, 不是用户想往下翻 —— 如果按它判"到底了",
    ///   缩放窗口/收敛卡片时会莫名其妙多加载一页(2026-11-09 用户报的"自己下滑加载")。
    /// </summary>
    private static long _lastProgrammaticScrollTick;

    /// <summary>最近 <paramref name="windowMs"/> 毫秒内有没有卡片墙发起的滚动。</summary>
    public static bool WasProgrammaticScroll(int windowMs = 250)
    {
        var t = Interlocked.Read(ref _lastProgrammaticScrollTick);
        return t != 0 && Environment.TickCount64 - t < windowMs;
    }

    /// <summary>卡片墙在调用 ScrollToVerticalOffset 之前调一次(见 EndAnchor)。</summary>
    internal static void MarkProgrammaticScroll()
        => Interlocked.Exchange(ref _lastProgrammaticScrollTick, Environment.TickCount64);

    /// <summary>
    /// 墙的宽度变了 —— 这次变化是不是**宿主窗口**改大小引起的？
    ///
    /// ★★★ 2026-11-21(用户报"第一次进入有视频卡片的页面, 卡片墙少一列, 一秒后瞬间跳回来"):
    ///   首屏数据是分帧填进来的(DeferredFill 24 张/帧)。第一帧内容不足一屏 ⇒ 竖向滚动条不出现;
    ///   第一批卡进场后内容超一屏 ⇒ 滚动条出现, 它**占布局宽度**(约 18px, 见 ScrollBarAutoHide)
    ///   ⇒ 墙被压窄。旧写法把这一下当成"用户在缩放窗口" ⇒ 进 IsResizing ⇒ 面板只登记
    ///   `_resizePending` 不收敛, 卡片继续按旧槽宽折行 ⇒ **每行少一张**, 直到 220ms 后 settle
    ///   才一次性收敛(用户看到的就是"先 3 列, 过一秒啪地变回 4 列")。
    ///   判据换成"窗口宽度有没有变"之后, 滚动条这类内部变化走的是 `OnWallResized` 的当帧收敛,
    ///   中间态一帧都不会被渲染 —— 首屏第一眼就是对的列数。
    ///
    /// ★ 每次 SizeChanged 都调一次(不只是窗口变了的时候): 顺手把当前窗口宽度播种/更新到墙上,
    ///   下次比较才有基准。写的是非继承的附加属性, 不会引起布局失效。
    /// ★ 拿不到窗口(离屏探针/测试宿主): 返回 true, 保持旧行为 —— 宁可多等一次 settle,
    ///   也不要在没有判据的情况下当帧重排整墙。
    /// </summary>
    internal static bool WindowResized(FrameworkElement wall)
    {
        var window = Window.GetWindow(wall);
        if (window == null) return true;

        var width = window.ActualWidth;
        if (double.IsNaN(width) || width <= 0) return false;

        var last = (double)wall.GetValue(LastWindowWidthProperty);
        wall.SetValue(LastWindowWidthProperty, width);
        return ResizeSignal.IsWindowWidthChange(last, width);
    }

    /// <summary>上一次看到的宿主窗口宽度(只记账, 见 <see cref="WindowResized"/>)。0 = 还没播种。</summary>
    private static readonly DependencyProperty LastWindowWidthProperty =
        DependencyProperty.RegisterAttached("LastWindowWidth", typeof(double), typeof(CardWall),
            new PropertyMetadata(0.0));

    /// <summary>
    /// 墙的宽度变了(窗口缩放 / 系统最大化动画 / 拖动窗口边缘)。
    /// 由 <see cref="OnWallSizeChanged"/> 与 <see cref="CardWallPanel"/> 的 SizeChanged 调用。
    /// </summary>
    internal static void NotifyLayoutResize()
    {
        IsResizing = true;
        // 拖动边缘时由 WM_EXITSIZEMOVE 明确结束(见 NotifyModalResize), 不能靠计时器 ——
        // 否则用户拖到一半停住 220ms, 卡片会在拖动过程中突然收敛一次, 反而更抽。
        if (_modalResizing)
        {
            // ★ 兜底: 万一拖动的窗口在拖动中途被关掉(EXITSIZEMOVE 永远不会来),
            //   不能让 _modalResizing 永久为 true —— 那会把所有卡片墙和自动加载一起冻住。
            //   每次宽度变化都续期, 连续拖动不会误触发; 真的停手 5 秒才强制收尾。
            StartModalSafetyTimer();
            return;
        }
        RestartSettleTimer();
    }

    /// <summary>拖动中途窗口被销毁时的安全收尾(见 <see cref="NotifyLayoutResize"/>)。</summary>
    private static void StartModalSafetyTimer()
    {
        _modalSafetyTimer ??= CreateModalSafetyTimer();
        _modalSafetyTimer.Stop();
        _modalSafetyTimer.Start();
    }

    private static void StopModalSafetyTimer() => _modalSafetyTimer?.Stop();

    private static DispatcherTimer? _modalSafetyTimer;

    private static DispatcherTimer CreateModalSafetyTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!_modalResizing) return;
            _modalResizing = false;
            SettleResize();
        };
        return t;
    }

    private static void RestartSettleTimer()
    {
        _settleTimer ??= CreateSettleTimer();
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private static void StopSettleTimer()
    {
        _settleTimer?.Stop();
    }

    private static DispatcherTimer CreateSettleTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(ResizeSettleMs),
        };
        t.Tick += (_, _) =>
        {
            t.Stop();
            SettleResize();
        };
        return t;
    }

    /// <summary>结束这一轮缩放, 并通知所有卡片墙"可以一次性收敛了"。</summary>
    private static void SettleResize()
    {
        if (!IsResizing) return;
        IsResizing = false;
        try { ResizeSettled?.Invoke(); }
        catch (Exception ex) { App.ReportError(ex); }
    }

    /// <summary>
    /// 立刻按**当前**宽度重算一次目标尺寸。
    ///
    /// ★★ 为什么需要它(2026-10-01, 用户报的"卡片抽动很明显"的根): 正常重算挂在墙的 SizeChanged 上,
    ///   而 WPF 的 SizeChanged 是**布局走完之后**才发的 —— `FluentWindow.OnStateChanged` 里那次
    ///   UpdateLayout 之后, 本类的目标值还是**按旧窗口宽度**算出来的旧值。于是"按目标收敛可视区"
    ///   一个孩子都没有可收敛的(探针实测 `收敛=0`), 随后渐进的 PumpStep 才把**整墙含视野上方**
    ///   按 16 张一批收敛(150 张要 10 批、600ms), 而卡片高度随宽度变 ⇒ 可见区被一批批顶走。
    ///   在这里强制重算一次, 过渡期的"一次性收敛"才真的收敛得动。
    ///
    /// ★★ 它**绕过拖动期间的合流节流**(2026-10-01): 节流会让目标值最多滞后 120ms, 而折行是按孩子
    ///   当前宽度算的 —— 滞后期间窗口已经变了上百像素, 一行里最后那张就塞不下、掉到下一行,
    ///   下一拍又跳回来(用户看到的"可见内容一行一行上下跳")。调用方(卡片墙面板)会在同一次布局
    ///   更新里把可见带的孩子切过去, 中间态一帧都不会被渲染。
    /// </summary>
    public static void RefreshNow(FrameworkElement wall) => ApplyNow(wall);

    /// <summary>
    /// 按**布局约束宽度**算一次目标尺寸, 不看节流、也不用等 SizeChanged。
    ///
    /// ★★★ 用于**首次测量**(见 <see cref="CardWallPanel.MeasureOverride"/>): 那一刻墙还没有
    ///   `ActualWidth`(SizeChanged 要等整轮布局走完才发), 孩子的本地覆盖值会被钉成继承来的
    ///   **设计值 236** —— 它比"按墙宽算出的槽宽"大, 于是首帧每行少一张, 随后才由渐进泵纠正。
    ///   用测量时拿到的约束宽度先把目标算出来, 首帧就是对的列数。
    /// ★ 只由冷启动那条路调用(调用方保证这面墙还没算过目标值), 所以不会绕过拖动期间的节流。
    /// </summary>
    internal static void ApplyForConstraint(FrameworkElement wall, double availableWidth)
    {
        if (double.IsNaN(availableWidth) || double.IsInfinity(availableWidth) || availableWidth <= 0) return;
        ApplyTo(wall, availableWidth);
    }

    /// <summary>按当前实际宽度算一次并写下去, 不看 <see cref="NotifyModalResize"/> 的节流开关。</summary>
    private static void ApplyNow(FrameworkElement wall)
    {
        var avail = wall.ActualWidth;
        if (double.IsNaN(avail) || avail <= 0) return;
        ApplyTo(wall, avail);
    }

    private static void Update(FrameworkElement wall)
    {
        var avail = wall.ActualWidth;
        // 首次布局前是 0：这时算出来的列数没有意义，等真布局跑完再算
        if (double.IsNaN(avail) || avail <= 0) return;

        // ★★ 拖动窗口边缘时的**合流**(见 NotifyModalResize)。这里必须直接 return:
        //    一旦往下算, SetValue 打的是**可继承**属性 ⇒ 整棵子树失效 ⇒ 全墙卡片重新测量,
        //    而拖动期间 WM_SIZE 每帧都来 —— 那就是"拖边缘一卡一卡"的来源。
        if (_modalResizing)
        {
            EnsureThrottleTimer();
            return;
        }

        ApplyTo(wall, avail);
    }

    /// <summary>
    /// 真正算一次并写下去。`avail` 由调用方给, 免得节流补算时又读一次可能已经变了的宽度。
    /// </summary>
    private static void ApplyTo(FrameworkElement wall, double avail)
    {
        // 内容宽高比要先取: 视频卡(16:9)与海报卡(3:4)的"最小列宽"不同 —— 竖封面用视频卡
        // 的 260 会大得离谱, 所以海报墙用 <see cref="PosterMinItemWidth"/>。比值非法退回 16/9。
        var aspect = GetAspect(wall);
        if (double.IsNaN(aspect) || aspect <= 0.01) aspect = 16.0 / 9.0;
        var wide = aspect >= 1.0;   // 16:9 / 1.6 这类横封面 = 视频卡; 0.75 这类竖封面 = 海报卡

        var minItem = wide ? MinItemWidth : PosterMinItemWidth;
        var cols = FixedColumns > 0
            ? FixedColumns
            : ColumnsForWidth(avail, (int)wall.GetValue(ColumnsProperty), minItem, Gap);
        wall.SetValue(ColumnsProperty, cols);

        // ★ 槽位宽必须**向下取整**, 而且还要留出**取整余量**。
        //
        // 两个都是"每行少一张"的直接原因, 实测踩过(用户截图: 窗口缩到最小宽度后只排 3 张,
        // 右边空一大块):
        //   ① 向上取整: cols 个槽位加起来超过 avail, WrapPanel 就把最后一张挤到下一行;
        //   ② **UseLayoutRounding**(主窗口开着) + 125% 缩放: 每一张卡的实际占位会被按**设备像素**
        //      取整放大最多 0.4 DIP(230 DIP → 287.5 设备px → 288 → 230.4 DIP)。4 张就是 1.6 DIP,
        //      而 `floor(avail/cols)` 只留了 `avail - cols*slot` 那点余量(实测只有 1 DIP) ⇒ 正好被吃掉。
        // 所以按**每列 1 DIP** 预留: 最多损失 cols 个 DIP(肉眼不可辨), 换"算几列就真的排几列"。
        var slot = Math.Floor((avail - cols * RoundSlack) / cols);
        var item = Math.Max(80.0, slot - Gap);

        // 封面高度 = 卡宽 ÷ 内容宽高比。默认 16/9; 番剧海报墙传 0.75 得到 3:4。
        var cover = Math.Round(item / aspect);

        // 值真的变了才写。拖动窗口时 SizeChanged 每帧都进来，而宽度大部分时候没变到"跨过整数像素"，
        // 无条件 SetValue 会让这个可继承属性每帧都广播一次子树。
        if (Math.Abs(GetItemWidth(wall) - item) > 0.01) wall.SetValue(ItemWidthProperty, item);
        if (Math.Abs(GetCoverHeight(wall) - cover) > 0.01) wall.SetValue(CoverHeightProperty, cover);
    }

    // ------------------------------------------------------------ 拖动缩放时的重算节流

    /// <summary>拖动期间最多这么久重算一次。见 <see cref="NotifyModalResize"/></summary>
    private const int ThrottleMs = 120;

    /// <summary>用户是否正拖着窗口边缘(Win32 的模态缩放循环)</summary>
    private static bool _modalResizing;

    /// <summary>
    /// 当前是不是"拖着窗口边缘"的模态缩放(见 <see cref="_modalResizing"/>)。
    /// ★ 与 <see cref="IsResizing"/> 的区别: 后者还包含最大化/还原这种**一次性**的尺寸跳变。
    ///   一次性跳变必须当帧做 ConvergeForResize(否则旧卡宽会在新墙宽下先折成错误列数);
    ///   模态拖动每帧都在变, 不能逐帧做整段收敛(会重新变成"拖边缘很卡")。
    /// </summary>
    internal static bool IsModalResizing => _modalResizing;

    /// <summary>拖动期间的合流计时器(到点后把所有墙的目标值补算一遍)</summary>
    private static DispatcherTimer? _throttleTimer;

    /// <summary>
    /// 由 `FluentWindow` 在 `WM_ENTERSIZEMOVE` / `WM_EXITSIZEMOVE` 时调用。
    ///
    /// 拖动期间把重算**合流到 ~120ms 一次**, 松手时立刻补算收尾。这样拖动过程里列数仍然会变
    /// (有反馈、不是冻住), 但不会每帧推翻整墙卡片的测量。
    /// 非拖动场景(启动、切页、最大化)完全不受影响 —— 那些本来就是一次性的, 照样立刻算。
    /// </summary>
    public static void NotifyModalResize(bool entering)
    {
        _modalResizing = entering;

        if (entering)
        {
            // 拖动期间所有墙都进入"缩放中": 面板暂停收敛, 页面暂停自动加载。
            IsResizing = true;
            StopSettleTimer();
            StartModalSafetyTimer();
            return;
        }

        // 松手: 先收掉定时器, 再立刻把所有墙的目标值补算一遍(不靠定时器, 免得最后一下要等 120ms),
        // 然后结束缩放状态 —— 面板收到 ResizeSettled 后一次性收敛可见带。
        StopModalSafetyTimer();
        StopThrottleTimer();
        FlushPending();
        SettleResize();
    }

    private static void EnsureThrottleTimer()
    {
        if (_throttleTimer != null) return;
        _throttleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ThrottleMs) };
        _throttleTimer.Tick += (_, _) =>
        {
            StopThrottleTimer();
            FlushPending();
        };
        _throttleTimer.Start();
    }

    private static void StopThrottleTimer()
    {
        _throttleTimer?.Stop();
        _throttleTimer = null;
    }

    /// <summary>把攒下的最后一次算掉。攒着的墙可能已经不在可视树上了(切页), 那就读不到宽度、直接跳过。</summary>
    private static void FlushPending()
    {
        // ★ 遍历**所有**墙, 不能只补最后那面(2026-11-09): 拖动时每面墙的 SizeChanged 都会
        //   走进 Update, 但 _modalResizing 让它们只登记不计算, 只记住最后一个的话,
        //   其余墙的目标尺寸会停在旧值, 切回那些 tab 时宽度是错的。这里统一补算。
        List<FrameworkElement> walls;
        lock (_walls)
        {
            _walls.RemoveAll(w => !w.TryGetTarget(out _));
            walls = _walls
                .Select(w => w.TryGetTarget(out var t) ? t : null)
                .Where(t => t != null)
                .Select(t => t!)
                .ToList();
        }

        foreach (var wall in walls)
        {
            var avail = wall.ActualWidth;
            if (double.IsNaN(avail) || avail <= 0) continue;
            ApplyTo(wall, avail);
        }
    }

    /// <summary>
    /// 按可用宽度算列数(视频卡口径)。用户指定了固定列数时直接返回它, 不参与迟滞。
    /// 其余情况转 <see cref="ColumnsForWidth"/> —— 见那里对"响应式网格 + 保底列数 + 迟滞"的说明。
    ///
    /// ★ 保留这个两参重载是为了兼容既有探针/调用点(它们只关心视频卡口径)。
    /// </summary>
    public static int ColumnsFor(double avail, int current)
        => FixedColumns > 0 ? FixedColumns : ColumnsForWidth(avail, current, MinItemWidth, Gap);

    /// <summary>
    /// 纯逻辑(无副作用): 给定可用宽度 / 当前列数 / 最小卡宽 / 卡片间隔, 算列数。
    ///
    /// 口径对齐参考客户端的"响应式视频网格":
    ///   · 列数 ≈ 可用宽度 ÷ (最小卡宽 + 间隔), 卡片再把剩余宽度**均分铺满**;
    ///   · **保底列数**: 窄到只放得下一张时也至少给 2~3 列, 不让一张卡撑满整行(手机/小窗观感);
    ///   · **迟滞**(<see cref="Dead"/>): 已是 N 列时, 要真的窄出 24px 才减、真的富余 24px 才加。
    ///     这是为了吸收"竖向滚动条出现/消失约 18px"——否则刚滚动整墙就少一列、再滚又跳回来。
    /// </summary>
    public static int ColumnsForWidth(double avail, int current, double minItem, double gap)
    {
        if (double.IsNaN(avail) || avail <= 0) return 1;

        // 保底列数(与参考客户端同档): 能放下三张最小卡就给 3 列, 两张给 2 列, 否则 1 列。
        var minColumns = avail >= 3 * ThreeColumnsCardWidth + 2 * gap
            ? 3
            : avail >= 2 * MinColumnsCardWidth + gap
                ? 2
                : 1;

        int n;
        if (current > 0 && current <= MaxAutoColumns)
        {
            // 带迟滞: 从"当前列数"出发逐列增减, 而不是直接按公式重算 —— 公式重算没有记忆,
            // 滚动条那 18px 会把整墙来回抖一列。
            n = current;
            while (n > 1 && avail / n - gap < minItem - Dead) n--;          // 挤不下就减
            while (n < MaxAutoColumns && avail / (n + 1) - gap >= minItem + Dead) n++;  // 有富余就加
        }
        else
        {
            // 能放几张(与参考客户端同一公式): N 张卡 + (N-1) 个间隔 <= 可用宽度。
            // 注意这里补一个 gap 再除, 而不是直接除 —— 卡片的外边距模型把"两端半间隔"也算进了
            // 每张卡里, 直接除会在阈值附近少算一列(实测 1119px 本该 4 列却算成 3 列)。
            n = (int)Math.Floor((avail + gap) / (minItem + gap));
        }

        if (n < minColumns) n = minColumns;   // 保底列数优先(窄窗口宁可卡片小一点)
        return Math.Clamp(n, 1, MaxAutoColumns);
    }
}
