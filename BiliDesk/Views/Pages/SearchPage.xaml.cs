using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 搜索页。
///
/// 页面上只有一个搜索入口: 浮在正上方中间的那张搜索卡(2026-09-26 用户要求
/// "搜索改成主页那种样式, 固定在正上方中间位置, 不会平移, 但有展开动画")。
/// 它与首页 SearchCard 是同一套视觉、同一套展开动作, 差别只有两点:
///
///   ① 位置固定 —— 卡片是 HorizontalAlignment=Center, 所以宽度 440→520 时布局自己会
///      继续保持居中, **完全没有位移补偿**。首页那张卡要从右上角"飞"到页面正中, 才有
///      关键帧 + PanXFor 那套推导。这里只需要动 Width / Height。
///   ② 触发方式 —— 这里**聚焦输入框**就展开、焦点离开就收起(用户定); 首页是点一下那条灰框。
///
/// 展开露出的内容只有「搜索历史」(用户定), 页面原先那条独立的历史条已挪进内容框。
/// </summary>
public partial class SearchPage : UserControl, IRefreshable
{
    // 尺寸与时长都和首页搜索卡保持一致: 两处的观感必须是一个东西, 改这里时建议两边一起看。
    private const double SearchBoxW = 440;
    private const double SearchBoxH = 48;
    private const double SearchCardW = 520;
    /// <summary>搜索框与内容框之间的间隙(XAML 里内容框的 Margin 上边距同值)</summary>
    private const double SearchContentGap = 10;
    /// <summary>内容四周的余量: 免得"刚好放满"因为 1px 取整就冒出滚动条</summary>
    private const double SearchCardSlack = 8;
    private const int SearchExpandMs = 340;
    /// <summary>收起时先让内容淡出, 这段之后尺寸才开始缩 —— 反过来能看见内容被挤扁</summary>
    private const int SearchFadeOutMs = 90;
    private const int SearchCollapseMs = 300;
    /// <summary>历史增删后, 已展开卡片改高度的时长</summary>
    private const int SearchResizeMs = 220;
    /// <summary>聚焦时粉色描边淡入的最终不透明度(2026-09-26 起是描边、不再是光晕)</summary>
    private const double SearchRingOpacity = 1.0;

    /// <summary>卡片处于"打开"状态(含正在展开的那一段)</summary>
    private bool _open;
    /// <summary>正在收起: 这时不再接受"再展开", 免得从半路折返出怪动作</summary>
    private bool _closing;
    /// <summary>展开动画已结束(之后才允许按内容量改高度)</summary>
    private bool _ready;
    /// <summary>展开途中历史变了: 记下来, 等动画收尾再重新量一次高度</summary>
    private bool _needRemeasure;

    private SearchViewModel? Vm => DataContext as SearchViewModel;

    /// <summary>
    /// 视频/番剧结果卡片墙的分帧填充器(2026-11-29): 把"一次布局生成整页卡片(最贵的是标题
    /// 换行排版 + 同时起二十多张入场动画)"拆成每帧小批。搜索一次 20 条、翻页再 20 条,
    /// 不拆的话"新卡片出现那一下"就是一次可感知的卡顿(用户报"新卡片出现时会卡顿")。
    /// 与首页/历史/稍后再看同一套。
    /// </summary>
    private DeferredFill? _videoFill;
    private DeferredFill? _bangumiFill;

    /// <summary>分帧填充每帧首批生成多少张(与首页 <c>FillChunkSize</c> 同量级)。</summary>
    private const int FillChunkSize = 24;

    public SearchPage()
    {
        InitializeComponent();

        // 排序胶囊展开/收起时, 让搜索框让位(见 UpdateSearchCardForExpandedCapsules)
        SortPill.ExpandedChanged += OnSortPillExpandedChanged;
        // 分类胶囊点开后同样可能压到搜索框(2026-12-13 用户要求"展开位置不够就隐藏搜索框")
        KindTabs.ExpandedChanged += OnKindTabsExpandedChanged;
        // 排序圆的直径跟着分类胶囊的高度走(两者等高才对得齐, 见 SyncSortPillHeight)
        KindTabs.SizeChanged += (_, _) => UpdateFilterRowVisibility();
        Loaded += (_, _) => { SyncSortPillHeight(); UpdateFilterRowVisibility(); };
        // 展开态下窗口变窄 / 变宽: 重新判一次"还装不装得下", 装不下就继续藏搜索框
        SizeChanged += (_, _) =>
        {
            UpdateFilterRowVisibility();
            UpdateSearchCardForExpandedCapsules();
        };

        // 历史增删(自己搜一次 / 点掉一条 / 清空)都会改变展开高度, 也可能让历史变空。
        // 服务是单例, 页面实例在导航缓存里长住, 所以这里不需要退订。
        Svc.SearchHistory.Items.CollectionChanged += (_, _) => ScheduleHeightSync();
        // 联想词到货 / 加载态与错误态变化同样会改变内容高度。
        Svc.SearchSuggestions.Changed += ScheduleHeightSync;

        // DataContext 是外面赋进来的, 构造时还拿不到 VM; 换 VM 就当作"换了一次展示", 把卡片收回原位。
        DataContextChanged += (_, e) =>
        {
            ResetCard();
            // 换 DataContext = 换数据源/集合: 旧填充器绑在旧集合上, 作废重建。
            _videoFill?.Dispose();
            _videoFill = null;
            _bangumiFill?.Dispose();
            _bangumiFill = null;
            // 搜索结果也纳入全局屏蔽。以前只挂了首页/收藏/历史, 在搜索页怎么屏蔽都不生效。
            if (e.NewValue is SearchViewModel vm)
            {
                FilterService.Instance.Attach(vm.Results, isActive: () => IsVisible);
                // 卡片墙分帧挂载(只建一次, 页面常驻)。DeferredFill 会读默认 CollectionView,
                // 所以上面挂的全局屏蔽仍然生效。
                _videoFill = new DeferredFill(VideoResultsList, vm.Results, FillChunkSize);
                _videoFill.Start();
                _bangumiFill = new DeferredFill(BangumiResultsList, vm.BangumiResults, FillChunkSize);
                _bangumiFill.Start();
                // ★ 换了一次搜索内容(新一次搜索 / 换类别): 连续补页额度重开,
                //   并把结果区滚回顶部 —— 否则偏移停在上一次的位置, 新结果更短就被夹到底部,
                //   反复命中"内容不足一屏"就是用户看到的"不断下拉刷新"。
                vm.ScrollToTopRequested -= OnScrollToTopRequested;
                vm.ScrollToTopRequested += OnScrollToTopRequested;
                // 排序圆随"已搜过视频"出现 / 消失, 这一行的显隐要跟着重算
                vm.PropertyChanged -= OnVmPropertyChanged;
                vm.PropertyChanged += OnVmPropertyChanged;
            }
            else if (e.OldValue is SearchViewModel old)
            {
                old.ScrollToTopRequested -= OnScrollToTopRequested;
                old.PropertyChanged -= OnVmPropertyChanged;
            }
        };
        // 屏蔽筛掉一批结果后, 结果区可能不够一屏: 主动补下一页(滚动事件不会因此触发)
        FilterService.Instance.Changed += OnFilterApplied;
        // ★ 切到别的页时收起搜索卡: 页面常驻 PageLayer 后导航不再触发 Unloaded,
        //   挂 IsVisibleChanged 才能收到"离开页面"的信号(焦点丢失 + 卡片应收起)。
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
            {
                // 页面常驻 PageLayer、切回来时不一定再发 ScrollChanged —— 按当前偏移补一次按钮状态
                BtnTopRefresh.UpdateForOffset(ResultScroll);
                // 切走时 ResetCard 可能没机会在隐藏状态下重新布局, 切回来按当前宽度重判筛选行
                UpdateFilterRowVisibility();
                return;
            }
            ResetCard();
            // 分类圆钮 / 排序圆同理: 离开页面时收起来, 切回来不会还挂着展开的胶囊
            KindTabs.Collapse();
            SortPill.Collapse();
            RestoreSearchCard();
        };
    }

    // ------------------------------------------------------------ 左上角筛选行: 分类胶囊 / 排序圆的让位

    /// <summary>
    /// 分类胶囊的高度。排序圆的直径要跟它一致 —— 2026-12-04 用户反馈"圆比胶囊大一圈"。
    /// 值由 <see cref="Controls.KindTabsBox"/> 自己按内容自然高度算好(CapsuleHeight),
    /// 收成圆钮时也是同一个值, 所以两者永远等高。
    /// </summary>
    private double CapsuleHeight => KindTabs.CapsuleHeight > 0.5 ? KindTabs.CapsuleHeight : 44.5;

    /// <summary>让排序圆的直径 = 分类胶囊的高度, 收起/展开、宽窄切换、切页回来都调它。</summary>
    private void SyncSortPillHeight()
    {
        var hgt = CapsuleHeight;
        if (hgt > 0.5) SortPill.Height = hgt;
    }

    /// <summary>防止 UpdateFilterRowVisibility 改形态 → 触发 SizeChanged → 再进来。</summary>
    private bool _updatingFilterRow;

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchViewModel.ShowVideoSort))
        {
            UpdateFilterRowVisibility();
            return;
        }
        // 输入框有词/没词会在「联想词」与「搜索历史」之间切换, 卡片高度要跟着重算。
        if (e.PropertyName is nameof(SearchViewModel.Keyword)
            or nameof(SearchViewModel.ShowSearchSuggestions)
            or nameof(SearchViewModel.ShowSearchHistory))
            ScheduleHeightSync();
    }

    /// <summary>
    /// 决定左上角这一行里**分类胶囊**摊开还是收成圆钮, 以及排序圆还留不留。
    ///
    /// ★★ 2026-12-13 用户要求: "搜索页位置不够时, 把搜索分类也做成一个按钮而不是直接隐藏,
    ///   点击后展开。展开位置不够就隐藏搜索框"。
    ///   改造前这里是 <c>KindTabs.Visibility = Collapsed</c> —— 窄窗口下分类整个消失, 用户既看不到
    ///   当前类别也切不了。现在改成 <see cref="Controls.KindTabsBox.IsCompact"/>:
    ///   放不下就收成一颗与排序圆等高的圆钮(常驻, 永远不消失), 点开才长成整条胶囊。
    ///
    /// 判据(<see cref="SearchFilterRowPolicy"/>, 纯函数有单测):
    ///   ① 整条胶囊 + 排序圆都放得下 ⇒ 摊开;
    ///   ② 放不下 ⇒ 分类收圆钮;
    ///   ③ 圆钮 + 排序圆在最窄窗口里也挤 ⇒ 把**排序圆**让掉(排序只在视频类别下有意义,
    ///      优先级低于分类)。这是唯一会"消失"的东西, 且收起的是排序而不是分类。
    ///   容差 4px: 原设计里分类胶囊本来就会和搜索框擦边 1~2px(一直如此), 不能因此就收成圆钮。
    /// ★ 2026-12-10: 搜索卡自身也会从 440 展开到 520, 左缘左移 40px。判断时必须用
    ///   <see cref="GetSearchLeftForFilterLayout"/> 的**目标左缘**, 且搜索卡开始展开时重判一次 ——
    ///   否则"收起放得下、展开放不下"的窗口宽度里, 圆钮会被展开后的搜索框压住。
    /// </summary>
    private void UpdateFilterRowVisibility()
    {
        if (_updatingFilterRow || !SearchCard.IsLoaded) return;
        var searchLeft = GetSearchLeftForFilterLayout();
        if (searchLeft <= SearchFilterRowPolicy.LeftMargin) return;   // 布局还没跑完

        _updatingFilterRow = true;
        try
        {
            // ★ 读 SortPill 自己的 Visibility(绑定结果是 VM.ShowVideoSort): 那是"想不想显示",
            //   这里只决定"放不放得下"。★ 不要直接读 Vm.ShowVideoSort —— 探针会绕过绑定直接把
            //   SortPill 置为 Visible 来模拟"已搜过视频", 读 VM 就漏掉那种情形。
            var sortWanted = SortPill.Visibility == Visibility.Visible;
            var kindWidth = KindTabs.FullWidth;   // 收成圆钮时也要拿全宽来判"摊开放不放得下"
            var height = CapsuleHeight;

            var mode = SearchFilterRowPolicy.ModeFor(searchLeft, kindWidth, height, sortWanted);
            if (KindTabs.IsCompact != (mode == SearchFilterRowPolicy.RowMode.Compact))
                KindTabs.IsCompact = mode == SearchFilterRowPolicy.RowMode.Compact;

            // 摊开时排序圆照旧; 收成圆钮时还要看两颗圆挤不挤
            var sortVisible = sortWanted &&
                              (mode == SearchFilterRowPolicy.RowMode.Full ||
                               SearchFilterRowPolicy.SortFits(searchLeft, height, height));
            var targetVis = sortVisible ? Visibility.Visible : Visibility.Collapsed;
            // ★ 改的是**宿主** SortHost 的显隐: SortPill 自己的 Visibility 绑着 VM.ShowVideoSort,
            //   直接赋值会把绑定顶掉(之后切类别就不动了)。
            if (SortHost.Visibility != targetVis) SortHost.Visibility = targetVis;
        }
        finally
        {
            _updatingFilterRow = false;
        }

        SyncSortPillHeight();
        UpdateSearchCardForExpandedCapsules();
    }

    /// <summary>
    /// 筛选行避让计算用的搜索卡左缘。
    ///
    /// ★ 必须按**目标状态**算, 不能只看当前布局值(2026-12-10 修"搜索栏展开有概率被左侧
    ///   筛选图案遮挡"): 搜索卡居中, 收起宽 440、展开宽 520, 展开动画一开始 ActualWidth
    ///   还是 440, 但下一帧起会一路长到 520 —— 左缘要向左让 40px。用当前值判断会得出
    ///   "放得下", 等动画追上来左侧排序圆/类别胶囊已经压在搜索框左缘上了。
    ///   _open 期间统一按展开目标宽预判, 筛选行在聚焦那一刻就让位;
    ///   收起期间 _open 已是 false, 但卡片还宽着 —— 取 max(目标宽, 实际宽), 于是
    ///   开合两个方向都按"更宽的那一个"算, 永远偏保守。
    ///
    /// ★ 用 <see cref="SearchFilterRowPolicy.SearchLeft"/> 从页面宽度算, 而不是 TranslatePoint:
    ///   卡片被藏起来(展开胶囊时)后 Visibility=Collapsed, 它不再参与布局, TranslatePoint
    ///   取到的是过期的变换 —— 用它判断会让"该不该恢复搜索框"得出错误结论。
    ///   卡片是 HorizontalAlignment=Center 的, 左缘 = (页面宽 - 卡片宽) / 2, 几何上就是确定的。
    /// </summary>
    private double GetSearchLeftForFilterLayout()
    {
        var targetWidth = _open ? SearchCardW : SearchBoxW;
        var effectiveWidth = Math.Max(targetWidth, SearchCard.ActualWidth);
        var left = SearchFilterRowPolicy.SearchLeft(ActualWidth, effectiveWidth);
        // 页面还没布局(ActualWidth = 0): 退回布局值, 交给调用方按 NaN 处理
        return double.IsNaN(left) ? SearchCard.TranslatePoint(new Point(0, 0), this).X : left;
    }

    /// <summary>排序胶囊展开 / 收起: 展开时若位置不够就藏搜索框(见 UpdateSearchCardForExpandedCapsules)。</summary>
    private void OnSortPillExpandedChanged(object? sender, bool expanded)
        => UpdateSearchCardForExpandedCapsules();

    /// <summary>分类圆钮展开 / 收起: 同上(2026-12-13 用户要求"展开位置不够就隐藏搜索框")。</summary>
    private void OnKindTabsExpandedChanged(object? sender, bool expanded)
        => UpdateSearchCardForExpandedCapsules();

    /// <summary>
    /// 按"这一行展开后的右缘 vs 搜索框左缘"决定藏不藏搜索框。
    /// 两个可展开的东西(分类圆钮 / 排序圆钮)共用这一份判断 —— 它们同处一行, 谁展开都向右长。
    ///
    /// ★ 只在**真的会重叠**时才藏(2026-12-04 用户要求"位置足够时就不隐藏搜索框"):
    ///   之前多留了 8px 安全余量, 结果窗口 1536 时胶囊展开到 x≈510、搜索框从 x≈512 开始,
    ///   明明还有空隙也被判成不够、把搜索框藏了 —— 那个余量是过度保守, 已去掉。
    ///   这里允许贴边(留 1px 抗取整误差), 只要没压上就不藏。
    /// ★ 为什么是"藏搜索框"而不是"缩胶囊": 搜索框是页面主入口, 但用户此刻在选类别 / 排序、
    ///   不会同时打字; 展开是一次短暂操作, 收起后搜索框原样回来。把胶囊缩到只露一半更难看也点不准。
    /// </summary>
    private void UpdateSearchCardForExpandedCapsules()
    {
        if (!KindTabs.IsExpanded && !SortPill.IsExpanded)
        {
            RestoreSearchCard();
            return;
        }

        // 两个胶囊左缘都固定(只向右长), 取"各自展开后右缘"的最大值
        var right = SearchFilterRowPolicy.LeftMargin;
        if (KindTabs.IsExpanded && KindTabs.IsVisible)
        {
            var left = KindTabs.TranslatePoint(new Point(0, 0), this).X;
            right = Math.Max(right, left + KindTabs.ExpandedWidth);
        }
        if (SortPill.IsExpanded && SortPill.IsVisible)
        {
            var left = SortPill.TranslatePoint(new Point(0, 0), this).X;
            right = Math.Max(right, left + SortPill.ExpandedWidth);
        }

        var searchLeft = GetSearchLeftForFilterLayout();
        if (double.IsNaN(searchLeft)) { RestoreSearchCard(); return; }
        // 容差 0.5(半 DIP): 探针实测 1024 窗口下排序胶囊展开后正好压 0.5 DIP —— 那是真重叠,
        // 不能因为"看着像取整误差"就放过。半 DIP 是 WPF 布局的取整单位, 再小就是噪声了。
        if (right > searchLeft + 0.5) HideSearchCard();
        else RestoreSearchCard();
    }

    private void HideSearchCard()
    {
        if (SearchCard.Visibility == Visibility.Collapsed) return;
        // 搜索框里还留着键盘焦点的话先交出去, 免得藏起来的元素占着焦点
        if (SearchCard.IsKeyboardFocusWithin) Keyboard.ClearFocus();
        SearchCard.Visibility = Visibility.Collapsed;
    }

    private void RestoreSearchCard()
    {
        if (SearchCard.Visibility == Visibility.Visible) return;
        SearchCard.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------ 交互

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        RunSearch();
    }

    /// <summary>清空输入框。焦点留在框里 —— 卡片就一直保持展开, 方便接着点历史。</summary>
    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        Vm.Keyword = "";
        SearchBox.Focus();
    }

    private void OnSearchGoClick(object sender, RoutedEventArgs e) => RunSearch();

    /// <summary>
    /// 点了一枚类别 tab(视频 / 直播间 / 番剧 / UP主 / 专栏)。
    ///
    /// 选中状态由 RadioButton 的绑定写进 VM(Kind setter 会重搜一次), 这里只做两件事:
    ///   ① 圆钮形态下停一下再收回成圆 —— 选中态的淡入(180ms)要看得见;
    ///   ② 收起后这一行变窄, 原本为它让位的搜索框可以放回来了(见 UpdateSearchCardForExpandedCapsules)。
    /// ★ 收起动作走控件的延迟收回, 这里不立刻 Collapse: 立刻收会让用户看不到自己点中了哪一枚。
    /// </summary>
    private void OnKindTabClick(object sender, RoutedEventArgs e)
    {
        KindTabs.NotifyTabPicked();
    }

    /// <summary>
    /// 点历史词条: 命令(填回关键词并重搜)由 XAML 绑定执行, 这里只负责把卡片收起来。
    /// 顺序上 Click 先于 Command 触发, 所以不用担心把还没跑的命令关掉。
    /// </summary>
    private void OnHistoryChipClick(object sender, RoutedEventArgs e) => CollapseAfterSearch();

    /// <summary>点联想词: 与历史词条一样, 先收起卡片再让命令填词并搜索。</summary>
    private void OnSuggestionClick(object sender, RoutedEventArgs e) => CollapseAfterSearch();

    /// <summary>Esc 收起卡片。挂在卡片上: PreviewKeyDown 从根往焦点元素隧道, 焦点在不在输入框都能收到。</summary>
    private void OnCardPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        // 收卡片 + 把焦点交出去。焦点必须一起交: 展开是"聚焦"驱动的, 只收卡片的话焦点还留在框里,
        // 之后再点它反而不会展开了(焦点压根没变过, 也就没有新的 GotKeyboardFocus)。
        CloseCard();
        Keyboard.ClearFocus();
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e) => Vm?.OnKeywordChanged();

    // ------------------------------------------------------------ 滚动到底自动加载

    /// <summary>
    /// 离底部还剩多少才算"该补下一页" = max(240, 约 2 屏)。
    ///
    /// ★ 2026-11-29(用户报"划到底了要等一秒才刷新新内容、不跟手"):
    ///   旧值固定 240px, 等于**滑到几乎贴底**才开始请求 —— 搜索接口本身有网络往返,
    ///   用户看到的就是"到底了还要等一下才冒出新内容"。
    ///   改成和首页同款"约 2 屏提前量": 还有两屏时就开始拉下一页, 用户滑到底时内容已就位。
    /// </summary>
    private const double AutoLoadThresholdMin = 240;
    private static double AutoLoadThresholdFor(ScrollViewer sv)
        => Math.Max(AutoLoadThresholdMin, sv.ViewportHeight * 2.0);

    /// <summary>
    /// 连续自动补页的闸门(见 <see cref="AutoFillGuard"/>)。
    ///
    /// ★★★ 2026-11-28(用户报"再次点击搜索后会不断触发下拉刷新视频"):
    ///   原来这里是 `_autoFillCount++ / finally { _autoFillCount--; }` —— await 一结束就减回去,
    ///   计数器只等于"在飞请求数", **永远到不了上限 5**, 连续补页没有刹车。
    ///   再搜一次时滚动偏移还停在上次的位置, 新结果更短就被夹到底部, 反复命中"内容不足一屏"
    ///   ⇒ 页面自己不停加载。现在改成只增不减, 由用户滚动 / 重新搜索来重置。
    /// </summary>
    private readonly AutoFillGuard _autoFillGuard = new();

    /// <summary>自动加载的公共闸门: 缩放/布局变化时不立即翻页(见 <see cref="AutoLoadThrottle"/>)。</summary>
    private readonly AutoLoadThrottle _autoLoadThrottle = new();

    /// <summary>
    /// 结果区滚到接近底部(或内容不足一屏)就自动翻下一页 —— 与首页/稍后再看页同一套写法。
    ///
    /// ★ 这里**不是** async void: 计数已挪进 <see cref="AutoFillGuard"/>(它跨 await 有效),
    ///   所以事件处理器只负责派发, 不需要 await。
    /// </summary>
    private void OnResultScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        // 右下角「回到顶部 / 刷新」按钮: 滚过 32px 切到"回到顶部"
        BtnTopRefresh.UpdateForOffset(sv);
        // ★ 2026-11-29(用户报"下滑刷新要等一秒才自动刷新"):
        //   用户**真的**滚动过(偏移变了、内容高度/视口没变) ⇒ 连续补页额度重开,
        //   并清掉上一轮自动加载的冷却 —— 滑到底的这一拍应当立刻补页, 而不是被冷却挡住
        //   再等下一轮(冷却 500ms + 稳定计时 300ms 叠加, 观感就是"等一秒")。
        var userScrolled = e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0
                           && Math.Abs(e.VerticalChange) > 0.5;
        if (userScrolled)
        {
            _autoFillGuard.Reset();
            _autoLoadThrottle.NotifyUserScroll();
        }
        // 缩放/布局变化会连续发 ScrollChanged, 不能立即判(见 AutoLoadThrottle)。
        // ★ 必须先过这道闸再判——卡片墙补锚点自己调的 ScrollToVerticalOffset 也会带来
        //   VerticalChange, 那是程序化滚动。现在它被挡下时会排队补判一次(见 AutoLoadThrottle)。
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => _ = MaybeAutoLoadAsync(sv))) return;
        _ = MaybeAutoLoadAsync(sv);
    }

    /// <summary>内容接近底部 / 不足一屏就补下一页。滚动和"屏蔽后补内容"共用这一份判断。</summary>
    private async Task MaybeAutoLoadAsync(ScrollViewer? sv)
    {
        if (sv == null) return;
        if (!IsVisible) return;   // 页面切走了就别再补(实例常驻 PageLayer)
        if (Vm is not { HasMore: true } vm) return;
        if (vm.LoadingMore || vm.Searching || vm.Blocked) return;
        // ★ 分帧填充进行中: 每补一批内容高度都在长, 此时"内容不足一屏/到底了"都是假象 —— 暂停。
        if (_videoFill is { IsActive: true } || _bangumiFill is { IsActive: true }) return;
        // ★ 连续补页上限: 补了还是不满一屏时不能无限自补(见 AutoFillGuard)。
        if (!_autoFillGuard.CanFill) return;

        var distanceToBottom = sv.ScrollableHeight - sv.VerticalOffset;
        var contentShort = sv.ScrollableHeight < sv.ActualHeight * 0.8;
        if (distanceToBottom > AutoLoadThresholdFor(sv) && !contentShort) return;

        if (!_autoLoadThrottle.TryEnter())
        {
            // ★ 冷却中(上一次补页才刚发生): 不要把"滑到底"的意图丢掉 —— 排一次稳定后重判,
            //   冷却一到就补上。旧实现这里直接 return, 用户就得自己再滑一下(观感约 1 秒)。
            _autoLoadThrottle.Schedule(() => _ = MaybeAutoLoadAsync(sv));
            return;
        }

        // ★ 只累加、不在 finally 里回退 —— 回退就等于没有上限(见字段上的说明)。
        _autoFillGuard.OnFilled();
        await vm.LoadMoreAsync();
    }

    /// <summary>屏蔽条件落地后, 等布局量完再决定要不要补一页(否则会停在半屏空白上)</summary>
    private void OnFilterApplied()
    {
        if (!IsLoaded || !IsVisible) return;
        // ★ 屏蔽刚筛掉一批内容: 这是"内容变短"的新前提, 连续补页额度重开一次。
        _autoFillGuard.Reset();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(async () =>
        {
            if (IsLoaded && IsVisible) await MaybeAutoLoadAsync(ResultScroll);
        }));
    }

    /// <summary>
    /// 新的一次搜索 / 换了类别: 结果区滚回顶部, 并把连续补页额度清零。
    ///
    /// ★★★ 2026-11-28(用户报"再次点击搜索后会不断触发下拉刷新视频"):
    ///   搜索前用户可能已经滚到很下面, 而新结果往往更短 —— ScrollViewer 会把越界的偏移
    ///   夹回底部, 那一拍的 ScrollChanged 正好命中"离底很近", 于是自动补页被反复触发。
    ///   回到顶部是"换了一批内容"语义下唯一确定的落点(与首页刷新同款做法)。
    /// ★ 必须派到 Loaded 优先级: 此刻新结果还没排进布局, 当场滚会被夹回旧位置。
    /// </summary>
    private void OnScrollToTopRequested()
    {
        _autoFillGuard.Reset();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => ResultScroll?.ScrollToTop()));
    }

    // ------------------------------------------------------------ 右下角工具列: 刷新 / 回到顶部

    /// <summary>
    /// 「回到顶部 / 刷新」二合一按钮: 顶部 = 重新搜索(刷新当前关键词结果), 下滑 = 回到顶部。
    /// 与历史 / 收藏 / 稍后再看同一套(TopRefreshButton + OnTopRefreshClick)。
    /// </summary>
    private void OnTopRefreshClick(object sender, RoutedEventArgs e)
    {
        if (BtnTopRefresh.ShowsBackToTop)
        {
            ResultScroll.ScrollToTop();
            return;
        }
        Refresh();
    }

    /// <summary>
    /// 刷新当前搜索结果(等价于点右下角刷新 / 按 F5)。走的是与「再搜一次」完全同一条路:
    /// 重跑当前关键词并把结果区滚回顶部; 没有关键词(空态)时只回顶。
    /// </summary>
    public void Refresh()
    {
        _autoFillGuard.Reset();
        if (Vm is not { } vm) return;
        if (string.IsNullOrWhiteSpace(vm.Keyword))
        {
            ResultScroll.ScrollToTop();
            return;
        }
        if (vm.SearchCommand.CanExecute(null)) vm.SearchCommand.Execute(null);
    }

    /// <summary>
    /// 点在卡片外面 → 收起卡片。
    ///
    /// 为什么光靠"失焦"不够: 结果区的 VideoCard 是 `Focusable="False"` + MouseLeftButtonUp,
    /// 点它**不会**移走键盘焦点, 于是卡片会一直盖在结果区顶部收不掉。这里补一条兜底。
    ///
    /// ★ 刻意**不吞掉这次点击**(不设 e.Handled): 点在结果卡片上时, 卡片照常收起,
    ///   这一下点击也照常把视频打开 —— 要的是"点一下两件事都办", 而不是先点一下只收卡片。
    ///   这也是这里不用首页那种遮罩层的原因: 遮罩会把第一下点击吃掉。
    /// </summary>
    private void OnPagePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_open) return;
        // OriginalSource 是真实点击时的最内层元素; 探针手工造的事件没有它, 退回 Source
        var hit = (DependencyObject?)e.OriginalSource ?? (DependencyObject?)e.Source;
        if (IsInside(hit, SearchCard)) return;
        CloseCard();
        Keyboard.ClearFocus();
    }

    /// <summary>node 是不是 ancestor 自己或它的后代(沿可视树往上找)</summary>
    private static bool IsInside(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void RunSearch()
    {
        if (Vm == null) return;
        // 空关键词: 不搜, 也不收卡片 —— 这时收起只会让用户觉得"点了没反应"
        if (string.IsNullOrWhiteSpace(Vm.Keyword)) return;

        // 走 VM 的命令而不是直接调 SearchAsync: 与首页搜索卡同一个入口, 免得两处慢慢长歪
        Vm.SearchCommand.Execute(null);
        CollapseAfterSearch();
    }

    /// <summary>
    /// 搜过之后把卡片收起来, 顺便把键盘焦点交出去。
    /// ★ 焦点必须交出去: 展开是"聚焦"驱动的, 焦点还留在输入框里的话, 卡片会停在
    ///   "聚焦着却是收起态"的矛盾状态上, 之后再点它也不会展开(焦点压根没变过)。
    /// </summary>
    private void CollapseAfterSearch()
    {
        CloseCard();
        Keyboard.ClearFocus();
    }

    // ------------------------------------------------------------ 聚焦 / 失焦

    private void OnCardGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        FadeRing(true);
        OpenCard();
    }

    private void OnCardLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 焦点可能只是在卡片内部换手(输入框 → 词条按钮 → 清空按钮), 那一刻不该收。
        // 等这次焦点转移彻底走完再回来看 IsKeyboardFocusWithin。
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (SearchCard.IsKeyboardFocusWithin) return;
            FadeRing(false);
            CloseCard();
        }));
    }

    // ------------------------------------------------------------ 展开 / 收起

    /// <summary>
    /// 展开: 宽度 440→520、高度 48→卡片高, 露出下面的内容框。
    ///
    /// 卡片是居中的, 所以**只需要动尺寸** —— 布局每帧都会把它重新摆在正中, 宽度长开是
    /// 左右对称的。没有位移补偿。
    ///
    /// ★ 2026-10-03: **去掉了"没有搜索历史就不展开"这道闸**。内容框里现在除了搜索历史,
    ///   还有"视频 / 直播间"这排类别标签(用户新增需求) —— 若还按老规矩"没历史就不展开",
    ///   全新用户(历史为空)就永远点不到类别标签, 那个功能等于不存在。
    ///   搜索历史为空时由 XAML 把那一段整个藏掉, 内容框里只剩类别标签, 高度也会跟着缩。
    /// </summary>
    private void OpenCard()
    {
        if (_open || _closing) return;
        if (ActualWidth <= 0) return;

        _open = true;
        // 关键词可能还在(搜过一次再回来), 但联想列表在选中时已经清空了 —— 按当前词补一次。
        Vm?.RefreshSuggestions();
        // ★ 2026-12-10: 搜索卡居中, 展开时左缘会向左移 40px。先按展开态的目标左缘
        //   把左上角筛选行重判一次 —— 装不下就在动画开始前收起类别胶囊, 避免展开途中/之后
        //   被排序圆或类别胶囊压住(用户报"搜索栏展开有概率被左侧筛选图案遮挡")。
        UpdateFilterRowVisibility();
        // 高度在变, 这段别让 Auto 闪出滚动条(动画结束再切回 Auto)
        SearchCardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var ms = TimeSpan.FromMilliseconds(SearchExpandMs);

        // 搜索框自己不用淡入: 它一直都在, 展开只是"下面多长出一个框"
        SearchCard.BeginAnimation(FrameworkElement.WidthProperty,
            new DoubleAnimation(SearchBoxW, SearchCardW, ms) { EasingFunction = ease });

        var height = new DoubleAnimation(SearchBoxH, ComputeOpenHeight(), ms) { EasingFunction = ease };
        height.Completed += (_, _) => OnOpened();
        SearchCard.BeginAnimation(FrameworkElement.HeightProperty, height);

        // 内容框随展开淡入(底色硬切在动画里很跳); 框里的内容再晚一点, 看着像"被框一点点让出来"
        Fade(SearchContentBox, 0, 1, (int)(SearchExpandMs * 0.3), (int)(SearchExpandMs * 0.7));
        Fade(SearchCardScroll, 0, 1, (int)(SearchExpandMs * 0.45), (int)(SearchExpandMs * 0.55));
    }

    private void OnOpened()
    {
        _ready = true;
        SearchCardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        // 展开途中历史变了: 这时才补一次高度(动画期间插一脚会把动画截断)
        if (_needRemeasure)
        {
            _needRemeasure = false;
            ScheduleHeightSync();
        }
    }

    /// <summary>收起: 内容先淡出 → 尺寸缩回灰框。任何时刻都能调(半路也收得回去)</summary>
    private void CloseCard()
    {
        if (!_open) return;
        _open = false;
        _ready = false;
        _closing = true;

        // 拿当前值当起点: 动画被打断时就从这一刻的尺寸收回去, 不跳
        var w0 = SearchCard.Width > 0 ? SearchCard.Width : SearchBoxW;
        var h0 = SearchCard.Height > 0 ? SearchCard.Height : SearchBoxH;

        var fade = TimeSpan.FromMilliseconds(SearchFadeOutMs);
        // From **必须显式给当前值**: 不写 From 时动画从属性**基值**起步, 而基值仍是收起态的 0,
        // 内容会先"啪"地跳成全不透明再淡出。
        SearchCardScroll.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchCardScroll.Opacity, 0, fade));
        SearchContentBox.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchContentBox.Opacity, 0,
                TimeSpan.FromMilliseconds(SearchCollapseMs)) { BeginTime = fade });
        FadeRing(false);

        var hold = SearchFadeOutMs;
        var end = SearchFadeOutMs + SearchCollapseMs;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // 尺寸用关键帧: 前 SearchFadeOutMs 保持不动(让内容先淡完), 之后再缩回去
        SearchCard.BeginAnimation(FrameworkElement.WidthProperty, Keys(
            K(0, w0), K(hold, w0), K(end, SearchBoxW, ease)));

        var height = Keys(K(0, h0), K(hold, h0), K(end, SearchBoxH, ease));
        height.Completed += (_, _) => ResetCard();
        SearchCard.BeginAnimation(FrameworkElement.HeightProperty, height);
    }

    /// <summary>
    /// 恢复成收起态并清掉全部动画。
    ///
    /// 必须清动画: 关键帧动画是 HoldEnd 的, 不清的话属性被动画值一直占着 ——
    /// 下次展开时动画的起点就不再是收起值, 窗口缩放后卡片也回不到原位。
    /// </summary>
    private void ResetCard()
    {
        _open = false;
        _closing = false;
        _ready = false;
        _needRemeasure = false;

        SearchCard.BeginAnimation(FrameworkElement.WidthProperty, null);
        SearchCard.BeginAnimation(FrameworkElement.HeightProperty, null);
        SearchContentBox.BeginAnimation(OpacityProperty, null);
        SearchCardScroll.BeginAnimation(OpacityProperty, null);
        SearchInputRing.BeginAnimation(OpacityProperty, null);

        // 先清动画再落本地值, 否则会被残留的动画值顶掉
        SearchCard.Width = SearchBoxW;
        SearchCard.Height = SearchBoxH;
        SearchContentBox.Opacity = 0;
        SearchCardScroll.Opacity = 0;
        SearchInputRing.Opacity = 0;
        SearchCardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;

        // 收回后按收起态左缘重判一次: 展开时让位的类别胶囊到这里恢复。
        // 必须等这一轮布局量完 —— 当场读到的 ActualWidth 还是展开态的 520。
        if (IsLoaded)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateFilterRowVisibility));
    }

    // ------------------------------------------------------------ 高度自适应

    /// <summary>
    /// 展开态应有的高度 = 输入行 + 间隙 + 内容自然高度 + 余量。
    ///
    /// 为什么不写死: 搜索历史可能有两条也可能有 20 条, 写死不是底部空一大块就是内容被裁掉。
    /// 好在 ScrollViewer 即使在 0 高的行里也会拿无限高度去量内容, ExtentHeight 随时可读。
    ///
    /// ★ 量之前必须把宽度摆到展开值: 收起态宽 440、展开态宽 520, 标签的换行结果不一样
    ///   (实测同一批词条能差整整一行), 按收起态量出来的高度会偏大。
    /// </summary>
    private double ComputeOpenHeight()
    {
        // ★ 2026-10-03: 这里**不再**因"历史为空"而返回收起态高度 —— 内容框里还有
        //   "视频 / 直播间"那排类别标签(见 OpenCard 的说明), 历史为空时那一整段由 XAML 藏掉,
        //   剩下的类别标签仍然要露出来。高度直接按实际内容量算(下面 ExtentHeight 就是它)。
        var needRemeasure = Math.Abs(SearchCard.Width - SearchCardW) > 0.5;
        if (needRemeasure)
        {
            SearchCard.Width = SearchCardW;
            SearchCard.UpdateLayout();
        }

        var content = SearchCardScroll.ExtentHeight;

        if (needRemeasure)
        {
            SearchCard.Width = SearchBoxW;
            SearchCard.UpdateLayout();
        }

        // 兜底: 正常情况下布局早就跑过了, 这个分支不会走到
        if (content <= 0) return SearchBoxH + 120;

        // 上限留出上下各 48 的呼吸空间; 真超了就靠内容区自己的滚动条兜住
        var max = Math.Max(SearchBoxH + 120, ActualHeight - 96);
        // 内容框自己那 1px 上下边框会吃掉 2px, 由 SearchCardSlack 兜住(它本来就是留给取整误差的)
        return Math.Min(max, SearchBoxH + SearchContentGap + content + SearchCardSlack);
    }

    /// <summary>
    /// 历史变了 → 已展开的卡片高度要重算。**必须延后**到布局之后: 属性/集合通知都发在
    /// "数据刚变、容器还没重建"那一刻, 当场量到的 ExtentHeight 还是旧值(首页那张卡实测过:
    /// 点「展开更多」后立刻量, 卡片长得不够、底部溢出 62px)。
    /// 展开动画还没跑完就先记账, 由 OnOpened 收尾补一次 —— 动画中间插一脚会把动画截断。
    /// </summary>
    private void ScheduleHeightSync()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_open || !IsVisible) return;
            if (!_ready) { _needRemeasure = true; return; }
            UpdateLayout();
            ResizeOpenCard(ComputeOpenHeight());
        }));
    }

    /// <summary>已展开的卡片改高度 —— 顶部固定、往下长, 居中是布局自己保持的, 所以不用补偿任何位移</summary>
    private void ResizeOpenCard(double newHeight)
    {
        var h0 = SearchCard.Height;
        if (double.IsNaN(h0) || h0 <= 0 || Math.Abs(newHeight - h0) < 1) return;

        SearchCard.BeginAnimation(FrameworkElement.HeightProperty,
            new DoubleAnimation(h0, newHeight, TimeSpan.FromMilliseconds(SearchResizeMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    // ------------------------------------------------------------ 动画小工具

    /// <summary>聚焦描边淡入淡出。From 取当前值, 淡出途中再聚焦也不会跳。</summary>
    private void FadeRing(bool on)
        => SearchInputRing.BeginAnimation(OpacityProperty,
            new DoubleAnimation(SearchInputRing.Opacity, on ? SearchRingOpacity : 0,
                TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

    /// <summary>一帧关键帧。给了缓动, 就作用在"上一帧 → 这一帧"这一段上。</summary>
    private static EasingDoubleKeyFrame K(int ms, double value, IEasingFunction? ease = null)
    {
        var frame = new EasingDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)));
        if (ease != null) frame.EasingFunction = ease;
        return frame;
    }

    private static DoubleAnimationUsingKeyFrames Keys(params DoubleKeyFrame[] frames)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        foreach (var f in frames) anim.KeyFrames.Add(f);
        return anim;
    }

    /// <summary>从 from 淡到 to。每次新建动画实例 —— 同一个实例挂到两处容易出怪问题。</summary>
    private static void Fade(UIElement target, double from, double to, int beginMs, int durationMs)
    {
        target.BeginAnimation(OpacityProperty,
            new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs))
            {
                BeginTime = TimeSpan.FromMilliseconds(beginMs),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }
}
