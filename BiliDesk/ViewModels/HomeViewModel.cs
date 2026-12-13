using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>首页 ViewModel: 推荐 + 热门 + 影视 + 直播 + 追番 五个 tab</summary>
public class HomeViewModel : ObservableObject
{
    // 默认 tab 是「推荐」, 五个可见性标志的初值必须与之一致 ——
    // 否则首帧会先把「热门」的空列表显示出来, 再被 RadioButton 的默认选中切走。
    private bool _isPopularTab;
    private bool _isRecommendTab = true;
    private bool _isMovieTab;
    private bool _isLiveTab;
    private bool _isBangumiTab;
    private bool _loading;
    private bool _loadingMore;
    private string _error = "";
    private int _popularPage = 1;
    private bool _popularHasMore = true;

    public ObservableCollection<VideoItem> PopularItems { get; } = new();
    public ObservableCollection<VideoItem> RecommendItems { get; } = new();
    public ObservableCollection<VideoItem> LiveItems { get; } = new();

    public bool IsPopularTab { get => _isPopularTab; set => SetProperty(ref _isPopularTab, value); }
    public bool IsRecommendTab { get => _isRecommendTab; set => SetProperty(ref _isRecommendTab, value); }
    public bool IsMovieTab { get => _isMovieTab; set => SetProperty(ref _isMovieTab, value); }
    public bool IsLiveTab { get => _isLiveTab; set => SetProperty(ref _isLiveTab, value); }
    public bool IsBangumiTab { get => _isBangumiTab; set => SetProperty(ref _isBangumiTab, value); }
    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            // 骨架屏(2026-12-13): 五个 tab 的 ShowXxxSkeleton 全是"Loading × 该列表为空"的投影,
            // 而列表本身的增删不经过 setter —— 所以每处往集合里加/清内容的地方也要调
            // RaiseSkeletonChanged()(见 LoadPopularAsync / LoadRecommendAsync / LoadLiveAsync …)。
            RaiseSkeletonChanged();
        }
    }

    public bool LoadingMore { get => _loadingMore; private set => SetProperty(ref _loadingMore, value); }

    // ----------------- 骨架屏(2026-12-13) -----------------
    //
    // 每个 tab 一个: 该 tab 正在加载、而且一条内容都没有时, 用骨架铺一屏。
    //
    // ★ 为什么"列表为空"这一项不能省: 首页是无限流, 滚到底加载更多时 Loading 也会置位,
    //   那时列表里有几十张卡 —— 骨架一出来就把它们整块遮成灰, 用户还以为页面重置了。
    //   判据与 FollowViewModel.ShowFullLoading / FavoritesViewModel.ShowLoadingOverlay 同一套思路。
    // ★ 为什么要按 tab 分开: 五个列表常驻(见 HomePage._fills 的说明), 共用同一个 Loading 字段;
    //   只用一个全局 ShowSkeleton 的话, 切到"热门"而推荐在后台加载时, 热门页会闪一片骨架。

    public bool ShowRecommendSkeleton => IsRecommendTab && SkeletonPolicy.ShouldShow(Loading, RecommendItems.Count);
    public bool ShowPopularSkeleton => IsPopularTab && SkeletonPolicy.ShouldShow(Loading, PopularItems.Count);
    public bool ShowLiveSkeleton => IsLiveTab && SkeletonPolicy.ShouldShow(Loading, LiveItems.Count);
    public bool ShowMovieSkeleton => IsMovieTab && SkeletonPolicy.ShouldShow(Loading, MyTeleplay.Count + MovieSections.Count);
    public bool ShowBangumiSkeleton => IsBangumiTab && SkeletonPolicy.ShouldShow(Loading, MyBangumi.Count + BangumiRecommend.Count);

    private void OnSkeletonListChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => RaiseSkeletonChanged();

    /// <summary>把五个骨架投影一起通知(集合变动与 Loading 变动都要调)。</summary>
    private void RaiseSkeletonChanged()
    {
        OnPropertyChanged(nameof(ShowRecommendSkeleton));
        OnPropertyChanged(nameof(ShowPopularSkeleton));
        OnPropertyChanged(nameof(ShowLiveSkeleton));
        OnPropertyChanged(nameof(ShowMovieSkeleton));
        OnPropertyChanged(nameof(ShowBangumiSkeleton));
    }
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    public bool PopularHasMore { get => _popularHasMore; private set => SetProperty(ref _popularHasMore, value); }
    public int PopularCount => PopularItems.Count;
    public int RecommendCount => RecommendItems.Count;
    public int LiveCount => LiveItems.Count;

    /// <summary>直播列表还能不能翻下一页(直播不做"到底了"提示, 但滚动加载要有个闸)</summary>
    public bool LiveHasMore { get => _liveHasMore; private set => SetProperty(ref _liveHasMore, value); }

    private bool _liveHasMore = true;
    private int _livePage = 1;

    // ---------------- 直播分区(2026-11-08) ----------------
    private int _liveParentAreaId;      // 选中的父分区胶囊(0 = 推荐)
    private int _liveAreaId;            // 选中的子分区(0 = 全部)
    private int _liveSubParentId;       // 子分区自带的父分区(推荐行里的热门标签跨分区)
    private bool _liveAreasLoaded;
    private bool _liveAreasLoading;
    private bool _liveSubExpanded;
    private int _liveGen;               // 直播列表请求代次(快速点分区时只认最后一次)

    /// <summary>父分区胶囊(含"推荐")</summary>
    public ObservableCollection<LiveAreaGroup> LiveAreaGroups { get; } = new();

    /// <summary>当前父分区下**可见**的子分区(收起时只放前 N 个 + 「全部」)</summary>
    public ObservableCollection<LiveArea> LiveSubAreas { get; } = new();

    /// <summary>当前父分区的全部子分区(含「全部」; 展开更多时从这里取)</summary>
    private readonly List<LiveArea> _liveSubAll = new();

    /// <summary>我关注的主播里正在直播的(头像行)</summary>
    public ObservableCollection<VideoItem> FollowingLive { get; } = new();

    public bool HasFollowingLive => FollowingLive.Count > 0;

    public string FollowingLiveSummary => $"我关注的主播 {FollowingLive.Count} 人正在直播";

    /// <summary>标题右侧的次要文字(与标题分开用两种颜色)</summary>
    public string FollowingLiveCountText => $"{FollowingLive.Count} 人正在直播";

    /// <summary>子分区超过一行时才显示「展开更多」</summary>
    public bool HasMoreLiveSubAreas => _liveSubAll.Count > LiveSubCollapsedCount;

    public string LiveSubToggleText => _liveSubExpanded ? "收起" : "展开更多";

    /// <summary>展开/收起的小箭头(Segoe Fluent Icons: E70D 向下 / E70E 向上)</summary>
    public string LiveSubToggleGlyph => _liveSubExpanded ? "\uE70E" : "\uE70D";

    /// <summary>收起状态下最多显示几个子分区(含「全部」)。
    /// ★ 2026-11-08 从 16 降到 10: 16 个在常见宽度下已经换到第二行, 「展开更多」看起来
    ///   只是"多了半行", 失去意义; 10 个 + 右侧按钮正好一行, 展开后才铺开。</summary>
    private const int LiveSubCollapsedCount = 10;

    public ICommand RefreshCommand { get; }
    public ICommand LoadMoreCommand { get; }
    public ICommand SelectLiveGroupCommand { get; }
    public ICommand SelectLiveAreaCommand { get; }
    public ICommand ToggleLiveSubExpandCommand { get; }
    public ICommand PlayLiveCommand { get; }

    // ★ 原先这里有 OpenMyBangumiWebCommand / OpenBangumiWebCommand(跳 B 站网页版的
    //   「我的追番」「番剧分区」「国创分区」), 已按用户要求删除(2026-10-11):
    //   把用户从原生体验里拽出去, 影响观感。追番页三个区块改为纯标题 + 滚动加载,
    //   不再需要"查看全部"这种出口。
    // ★ 排行榜的「打开网页版排行榜」回退也已随排行榜一起删除(2026-11-28) ——
    //   影视页用的是公开的 PGC 索引接口, 不需要网页兜底。

    public HomeViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        LoadMoreCommand = new AsyncRelayCommand(LoadMoreAsync);

        // ---------------- 直播分区 / 关注主播(2026-11-08) ----------------
        SelectLiveGroupCommand = new RelayCommand(p =>
        {
            if (p is LiveAreaGroup g) SelectLiveGroup(g);
        });
        SelectLiveAreaCommand = new RelayCommand(p =>
        {
            if (p is LiveArea a) SelectLiveArea(a);
        });
        ToggleLiveSubExpandCommand = new RelayCommand(ToggleLiveSubExpand);
        PlayLiveCommand = new RelayCommand(p =>
        {
            if (p is VideoItem v && v.RoomId > 0) Svc.Player.PlayLive(v.RoomId, v.Title);
        });

        // 搜索卡: 回车 / 点历史词条 / 点热搜条目, 三个入口都汇到 RequestSearch 这一个出口
        RunSearchCommand = new RelayCommand(() => RequestSearch(SearchKeyword));
        UseSearchHistoryCommand = new RelayCommand(p => RequestSearch(p as string));
        UseSuggestionCommand = new RelayCommand(p => RequestSearch(p as string));
        RetrySuggestionsCommand = new RelayCommand(() => Svc.SearchSuggestions.Retry());
        ClearSearchHistoryCommand = new RelayCommand(() => Svc.SearchHistory.Clear());
        ToggleHistoryExpandCommand = new RelayCommand(() =>
        {
            HistoryExpanded = !HistoryExpanded;
            RebuildHistoryShown();
        });
        UseHotSearchCommand = new RelayCommand(p =>
        {
            if (p is HotSearchItem h) RequestSearch(h.Keyword);
        });

        // 搜索页搜过一次 / 清空历史之后, 这里显示的那一份也要跟着变
        Svc.SearchHistory.Changed += RebuildHistoryShown;
        RebuildHistoryShown();

        // 骨架屏(2026-12-13): 五个列表的增删都要重算 ShowXxxSkeleton。
        // ★ 挂在集合上而不是逐个"Add 之后手动通知": 首页有 13 处往这五个集合里写内容
        //   (加载、补页、屏蔽对账、切 tab 清空…), 逐点补通知必漏, 漏掉的表现是
        //   "数据已经到了骨架还在"或"骨架该消失却一直挂着"。
        // ★ 集合的生命周期与 VM 一致(都是只读属性 + 内联初始化), 订阅一次即可, 无需退订。
        RecommendItems.CollectionChanged += OnSkeletonListChanged;
        PopularItems.CollectionChanged += OnSkeletonListChanged;
        LiveItems.CollectionChanged += OnSkeletonListChanged;
        MyTeleplay.CollectionChanged += OnSkeletonListChanged;
        MovieSections.CollectionChanged += OnSkeletonListChanged;
        MyBangumi.CollectionChanged += OnSkeletonListChanged;
        BangumiRecommend.CollectionChanged += OnSkeletonListChanged;

        // 设置页切换「网页版 / App 端」推荐: 手里这份列表是**上一套模型**给的,
        // 留着不换用户会以为"改了没用" —— 清空、重置游标并重新拉一次。
        Svc.Settings.RecommendSourceChanged += OnRecommendSourceChanged;

        RefreshGreeting();

        // 登录状态变了, 「我的追番」那一栏的可用性也跟着变 —— 已经拉到的列表要清掉,
        // 否则退出登录后首页还挂着上一个账号的追番。切回追番页时会重新拉。
        // ★ 推荐流也挂在同一个事件上(2026-11-08): 登录/退出后要清空重拉, 见 OnSessionChanged。
        //   初值取当前登录态: 否则启动时第一次 Session.Changed(补设备指纹那种)会被误判成"刚登录"。
        // ★★ 2026-12-13 多账号: 判据从"登录布尔"改成"当前 mid" —— 两个**已登录**账号之间切换时
        //   登录态都是 true, 旧判据会当成"没变", 推荐流不重拉、游标也不重置,
        //   新账号看到的是上一个账号的推荐。
        _lastRecommendMid = Svc.Session.CurrentMid;
        Svc.Session.Changed += OnSessionChanged;
    }

    private void OnSessionChanged()
    {
        // 登录状态变了, 消息未读也要立刻换一份: 退出登录清零, 登录后重新拉。
        // ★ 放在最前面: 下面的未登录分支会提前 return, 放后面就永远走不到。
        _ = RefreshMessageUnreadAsync();

        MyBangumi.Clear();
        // 关注主播看板属于账号数据: 退出登录后不能还挂着上一个账号的主播
        FollowingLive.Clear();
        OnPropertyChanged(nameof(HasFollowingLive));
        OnPropertyChanged(nameof(FollowingLiveSummary));
        OnPropertyChanged(nameof(FollowingLiveCountText));
        BangumiHint = "";
        OnPropertyChanged(nameof(HasMyBangumi));
        OnPropertyChanged(nameof(MyBangumiHint));

        // ---------------- 推荐流跟着账号走(2026-11-08) ----------------
        //
        // ★ 为什么必须在这里动推荐: 推荐是**唯一强依赖登录身份**的列表 —— 未登录看到的是
        //   游客池(播放量高的通用内容), 登录后才是"你的"推荐。旧实现登录成功后首页还是
        //   那份游客列表, 用户得手动刷新或重启才能看到个性化内容。
        //
        // ★ 三件事要一起做, 缺一件都会留下"上一个账号的痕迹":
        //   ① 清空已展示记录 —— "看过什么"不该跨账号继承;
        //   ② 重置翻页游标 —— 否则新账号接着旧账号的阅读进度往下翻;
        //   ③ 清空列表并重新拉 —— 让个性化内容立刻出现。
        //
        // ★ 只在**账号真的变了**时才重拉: Session.Changed 也会被"补设备指纹/风控 Cookie"
        //   这类写入触发(见 SessionManager.BackfillRiskCookies), 那时账号没变, 重拉推荐
        //   等于白白打一次接口、还会把用户正在看的列表清空。
        // ★★ 2026-12-13: 判据是 mid 而不是"是否登录" —— 见构造里的说明(多账号切换)。
        var mid = Svc.Session.CurrentMid;
        if (mid == _lastRecommendMid) return;
        _lastRecommendMid = mid;

        // 「我的追剧」也是账号数据: 换账号/退出后不能还挂着上一个账号的列表。
        // ★ 只清我的追剧, 公开的影视栏目(热播)不用重拉。
        MyTeleplay.Clear();
        _myTeleplayHint = "";
        _movieLoaded = false;
        _movieFollowVersion = BangumiFollowSignal.Version;
        RaiseMyTeleplayState();
        if (IsMovieTab)
        {
            _movieReloadPending = true;
            _ = LoadMovieAsync();
        }

        ResetRecommendAndReload();
    }

    // ---------------- 消息未读数(首页消息入口的数字气泡) ----------------

    /// <summary>
    /// 首页可见期间多久刷一次未读数。
    /// ★ 2 分钟: 气泡只是"有新消息"的提示, 不需要秒级; 而 GetMsgUnreadAsync 一次要打
    ///   两个接口(msgfeed/unread + single_unread), 比动态页那套 60 秒轮询更该省一点。
    /// </summary>
    private static readonly TimeSpan MessageUnreadPollInterval = TimeSpan.FromMinutes(2);

    private DispatcherTimer? _messageUnreadTimer;
    private bool _messageUnreadLoading;
    private int _messageUnreadTotal;

    /// <summary>私信 + 回复我的 + @我的 + 收到的赞 的未读总数</summary>
    public int MessageUnreadTotal => _messageUnreadTotal;

    /// <summary>气泡文字(超过 99 显示 "99+"; 没有未读为空串, 界面据此隐藏)</summary>
    public string MessageUnreadText => UnreadBadge.Format(_messageUnreadTotal);

    /// <summary>
    /// 首页变为可见: 开始轮询并立刻刷新一次。
    ///
    /// ★ 轮询只在首页可见时跑(HomePage.IsVisibleChanged 启停): 气泡只挂在首页,
    ///   人不在首页时保持后台打接口没有意义。
    /// </summary>
    public void StartMessageUnreadPolling()
    {
        _messageUnreadTimer ??= CreateMessageUnreadTimer();
        _messageUnreadTimer.Start();
        _ = RefreshMessageUnreadAsync();
    }

    /// <summary>首页不可见(切走 / 被内嵌页盖住): 停表。</summary>
    public void StopMessageUnreadPolling() => _messageUnreadTimer?.Stop();

    private DispatcherTimer CreateMessageUnreadTimer()
    {
        var timer = new DispatcherTimer { Interval = MessageUnreadPollInterval };
        timer.Tick += (_, _) => _ = RefreshMessageUnreadAsync();
        return timer;
    }

    /// <summary>
    /// 拉一次未读数并同步到气泡。
    /// ★ 失败静默并保留上一轮数字: 气泡是后台提示, 网络抖动/风控不该在首页弹错误;
    ///   下一拍(或用户切回首页)会再试。
    /// ★ _messageUnreadLoading 挡住并发: 启动时 InitAsync 与页面可见事件会几乎同时触发。
    /// </summary>
    public async Task RefreshMessageUnreadAsync()
    {
        if (_messageUnreadLoading) return;
        _messageUnreadLoading = true;
        try
        {
            if (!Svc.Session.HasLogin)
            {
                PostMessageUnread(0);
                return;
            }

            var unread = await Svc.Api.GetMsgUnreadAsync();
            PostMessageUnread(UnreadBadge.Total(unread));
        }
        catch
        {
            // 拿不到就保留上一次的数字
        }
        finally
        {
            _messageUnreadLoading = false;
        }
    }

    /// <summary>把未读数送到 UI 线程。Session.Changed 等事件可能不在 UI 线程触发。</summary>
    private void PostMessageUnread(int total)
    {
        var app = System.Windows.Application.Current;
        if (app == null)
        {
            SetMessageUnread(total);
            return;
        }
        if (app.Dispatcher.CheckAccess())
        {
            SetMessageUnread(total);
            return;
        }
        app.Dispatcher.BeginInvoke(new Action(() => SetMessageUnread(total)));
    }

    private void SetMessageUnread(int total)
    {
        if (total < 0) total = 0;
        if (_messageUnreadTotal == total) return;
        _messageUnreadTotal = total;
        OnPropertyChanged(nameof(MessageUnreadTotal));
        OnPropertyChanged(nameof(MessageUnreadText));
    }

    /// <summary>
    /// 设置页切换「网页版 / App 端」推荐来源。
    /// 旧列表是上一套模型给的, 必须清空并按新来源重拉 —— 否则用户会以为"改了没用"。
    /// </summary>
    private void OnRecommendSourceChanged() => ResetRecommendAndReload();

    /// <summary>
    /// 清空推荐并重新加载(账号变化 / 推荐来源切换共用)。
    ///
    /// ★ 三件事要一起做, 缺一件都会留下"上一套推荐"的痕迹:
    ///   ① 清空已展示记录 —— 看过什么不该跨账号/跨算法继承;
    ///   ② 重置翻页游标 —— App 和 Web 是两套游标, 都要归零;
    ///   ③ 清空列表并重新拉 —— 让新来源的内容立刻出现。
    ///
    /// ★ 切换来源时可能正好有旧请求在跑: 代次 +1 让它回来时作废, 并记录
    ///   "结束后还要再拉一次"; 否则新来源的请求会被 _recommendLoading 闸门挡掉。
    /// </summary>
    private void ResetRecommendAndReload()
    {
        _recommendGen++;
        RecommendSeenStore.Clear();
        Svc.Api.ResetRecommendCursor();
        RecommendItems.Clear();
        RecommendExhausted = false;
        RecommendFallback = false;
        OnPropertyChanged(nameof(RecommendCount));

        if (!IsRecommendTab) return;
        if (_recommendLoading)
        {
            _recommendReloadPending = true;
            return;
        }
        _ = LoadRecommendAsync(reset: true);
    }

    // ----------------- 问候语 -----------------

    /// <summary>分时段问候文案(早上好 / 中午好 / 下午好 / 晚上好 / 夜深了)</summary>
    public string Greeting { get; private set; } = "";

    /// <summary>搭配问候语的文字表情符号</summary>
    public string GreetingFace { get; private set; } = "";

    private static readonly Random GreetRand = new();

    /// <summary>
    /// 按当前时间刷新问候语。每次重新进入首页时调用一次,
    /// 这样应用长时间挂在后台后再切回来, 文案也会跟着时段变化。
    /// </summary>
    public void RefreshGreeting()
    {
        var hour = DateTime.Now.Hour;

        string text;
        string[] faces;
        if (hour is >= 5 and < 11)          // 05:00 - 10:59
        {
            text = "早上好";
            faces = new[] { "(｡･ω･｡)", "(＾▽＾)", "(・ω・)" };
        }
        else if (hour is >= 11 and < 13)    // 11:00 - 12:59
        {
            text = "中午好";
            faces = new[] { "(￣▽￣)", "(＾ω＾)", "(・ω・)" };
        }
        else if (hour is >= 13 and < 18)    // 13:00 - 17:59
        {
            text = "下午好";
            faces = new[] { "(´・ω・`)", "(・ω・)ノ", "(￣ω￣)" };
        }
        else if (hour is >= 18 and < 23)    // 18:00 - 22:59
        {
            text = "晚上好";
            faces = new[] { "(￣▽￣)ノ", "(・ω・)ﾉ", "(＾▽＾)" };
        }
        else                                // 23:00 - 04:59
        {
            text = "夜深了";
            faces = new[] { "(。-ω-)zzz", "(-ω-)zZ", "(´-ω-`)" };
        }

        Greeting = text;
        GreetingFace = faces[GreetRand.Next(faces.Length)];
        OnPropertyChanged(nameof(Greeting));
        OnPropertyChanged(nameof(GreetingFace));
    }

    /// <summary>进入首页时自动加载一次(默认加载推荐 tab)</summary>
    public async Task InitAsync()
    {
        // 消息未读数与推荐流互不依赖, 一起发出去, 别让首屏等它
        _ = RefreshMessageUnreadAsync();
        // 默认 tab 已设为推荐, 加载推荐
        if (RecommendItems.Count == 0) await LoadRecommendAsync(reset: true);
    }

    /// <summary>手动刷新(当前 tab)</summary>
    public async Task RefreshAsync()
    {
        if (IsRecommendTab)
        {
            await LoadRecommendAsync(reset: true);
        }
        else if (IsPopularTab)
        {
            _popularPage = 1;
            _popularHasMore = true;
            await LoadPopularAsync(reset: true);
        }
        else if (IsMovieTab)
        {
            await LoadMovieAsync();
        }
        else if (IsLiveTab)
        {
            _livePage = 1;
            LiveHasMore = true;
            // 分区数据只拉一次; 关注主播每次刷新都重新查(谁开播了是实时状态)
            _ = EnsureLiveAreasAsync();
            _ = LoadFollowingLiveAsync();
            await LoadLiveAsync(reset: true);
        }
        else if (IsBangumiTab)
        {
            _bangumiPage = 1;
            _bangumiHasMore = true;
            await LoadBangumiAsync(reset: true);
        }
    }

    /// <summary>切到热门 tab</summary>
    public async Task SwitchToPopularAsync()
    {
        SetTab(PageTab.Popular);
        Error = "";
        if (PopularItems.Count == 0) await RefreshAsync();
    }

    /// <summary>切到推荐 tab</summary>
    public async Task SwitchToRecommendAsync()
    {
        SetTab(PageTab.Recommend);
        Error = "";
        if (RecommendItems.Count == 0) await LoadRecommendAsync(reset: true);
    }

    // ----------------- 影视 -----------------

    /// <summary>「我的追剧」—— 关注列表的 type=2(电影/电视剧/纪录片/综艺)。</summary>
    public ObservableCollection<BangumiItem> MyTeleplay { get; } = new();

    /// <summary>
    /// 影视页的「正在热播 / 电影热播 / 电视剧热播 / 纪录片热播 / 综艺热播」栏目。
    /// ★ 用栏目对象而不是五份 ObservableCollection: 版式完全一样, 一份模板就够。
    /// </summary>
    public ObservableCollection<MediaSection> MovieSections { get; } = new();

    /// <summary>影视页每栏最多显示多少张(1920 宽下约两行)。</summary>
    private const int MovieRowSize = 14;

    /// <summary>「正在热播」每一类先取多少条, 再轮流合并。</summary>
    private const int MovieNowPerType = 7;

    /// <summary>「正在热播」要合并的分类: 电影 / 纪录片 / 电视剧 / 综艺。</summary>
    private static readonly int[] MovieNowTypes = { 2, 3, 5, 7 };

    /// <summary>四个"热播"栏目。顺序就是界面上的顺序。</summary>
    private static readonly (string Title, int SeasonType)[] MovieHotRows =
    {
        ("电影热播", 2),
        ("电视剧热播", 5),
        ("纪录片热播", 3),
        ("综艺热播", 7),
    };

    private bool _movieLoading;
    private bool _movieReloadPending;
    private bool _movieLoaded;
    private int _movieGen;
    private int _movieFollowVersion;
    private string _myTeleplayHint = "";

    public bool HasMyTeleplay => MyTeleplay.Count > 0;

    public string MyTeleplayCountText => MyTeleplay.Count > 0 ? $"({MyTeleplay.Count})" : "";

    /// <summary>「我的追剧」那一栏自己的一句提示(未登录 / 空 / 拉取失败)。</summary>
    public string MyTeleplayHint
    {
        get
        {
            if (!Svc.Session.HasLogin) return "登录 B 站账号即可查看「我的追剧」";
            if (!string.IsNullOrEmpty(_myTeleplayHint)) return _myTeleplayHint;
            if (!_movieLoaded) return "";
            return MyTeleplay.Count > 0 ? "" : "还没有追剧，点开一部剧追起来吧";
        }
    }

    private void RaiseMyTeleplayState()
    {
        OnPropertyChanged(nameof(HasMyTeleplay));
        OnPropertyChanged(nameof(MyTeleplayCountText));
        OnPropertyChanged(nameof(MyTeleplayHint));
    }

    /// <summary>切到影视 tab</summary>
    public async Task SwitchToMovieAsync()
    {
        SetTab(PageTab.Movie);
        Error = "";

        // 首次进来才拉; 之后切回来直接用已加载的内容(刷新走工具栏/F5)。
        if (!_movieLoaded)
        {
            _movieFollowVersion = BangumiFollowSignal.Version;
            await LoadMovieAsync();
            return;
        }

        // 期间追过/取消过剧: 只补拉「我的追剧」, 公开栏目不重拉。
        if (_movieFollowVersion != BangumiFollowSignal.Version)
        {
            _movieFollowVersion = BangumiFollowSignal.Version;
            await ReloadMyTeleplayAsync();
        }
    }

    /// <summary>
    /// 拉影视页的全部内容: 我的追剧 + 正在热播 + 四个热播栏目。
    ///
    /// ★ 九个请求并发发出(PGC 索引接口很轻, 不需要 WBI):
    ///   我的追剧 1 + 正在热播 4(每类按"最近更新") + 热播栏目 4(按播放数)。
    /// ★ 代次 <see cref="_movieGen"/> 丢弃过期结果: 连点刷新 / 加载途中切走再回来,
    ///   旧响应不能贴到新列表上。
    /// ★ 某一类失败只少一个栏目, 不拖垮整页; 四栏全空才算整页失败。
    /// </summary>
    private async Task LoadMovieAsync()
    {
        if (_movieLoading) return;
        _movieLoading = true;
        _movieReloadPending = false;
        var gen = ++_movieGen;
        var followVersion = BangumiFollowSignal.Version;
        Loading = true;
        Error = "";
        try
        {
            var myTask = FetchMyTeleplayAsync();

            var nowTasks = new Task<(bool ok, string? err, List<BangumiItem>? items, bool hasNext)>[MovieNowTypes.Length];
            for (var i = 0; i < MovieNowTypes.Length; i++)
                nowTasks[i] = Svc.Api.GetPgcIndexAsync(MovieNowTypes[i], order: 0, pn: 1, ps: MovieNowPerType);

            var hotTasks = new Task<(bool ok, string? err, List<BangumiItem>? items, bool hasNext)>[MovieHotRows.Length];
            for (var i = 0; i < MovieHotRows.Length; i++)
                hotTasks[i] = Svc.Api.GetPgcIndexAsync(MovieHotRows[i].SeasonType, order: 2, pn: 1, ps: MovieRowSize);

            await Task.WhenAll(nowTasks.Cast<Task>().Concat(hotTasks).Append(myTask));

            var my = myTask.Result;

            var nowRows = new List<IReadOnlyList<BangumiItem>>();
            foreach (var t in nowTasks)
                if (t.Result.items is { Count: > 0 } list) nowRows.Add(list);

            var nowHot = MediaMerge.Interleave(nowRows, MovieRowSize);

            var sections = new List<MediaSection>();
            if (nowHot.Count > 0)
                sections.Add(new MediaSection { Title = "正在热播", Items = nowHot });

            for (var i = 0; i < MovieHotRows.Length; i++)
            {
                var list = hotTasks[i].Result.items;
                if (list is { Count: > 0 })
                    sections.Add(new MediaSection { Title = MovieHotRows[i].Title, Items = list });
            }

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen != _movieGen) return;
                Loading = false;
                _movieLoaded = true;
                _movieFollowVersion = followVersion;

                MyTeleplay.Clear();
                if (my.items != null)
                    foreach (var it in my.items) MyTeleplay.Add(it);
                _myTeleplayHint = my.ok ? "" : (my.err ?? "加载我的追剧失败");
                RaiseMyTeleplayState();

                MovieSections.Clear();
                foreach (var s in sections) MovieSections.Add(s);

                if (sections.Count == 0) Error = "影视内容加载失败，请点刷新重试";
            });

            // 拉取途中用户追过/取消过剧: 这份「我的追剧」可能已经过时, 补一次。
            if (followVersion != BangumiFollowSignal.Version)
            {
                _movieFollowVersion = BangumiFollowSignal.Version;
                _ = ReloadMyTeleplayAsync();
            }
        }
        catch (Exception ex)
        {
            if (gen == _movieGen)
            {
                Loading = false;
                _movieLoaded = false;
                Error = ex.Message;
            }
        }
        finally
        {
            if (gen == _movieGen)
            {
                _movieLoading = false;

                // 加载途中登录态变了(OnSessionChanged 置了 pending): 这份结果可能是
                // 上一个账号/未登录的, 再补拉一次, 否则「我的追剧」会一直空着。
                if (_movieReloadPending && IsMovieTab)
                {
                    _movieReloadPending = false;
                    _ = LoadMovieAsync();
                }
            }
        }
    }

    /// <summary>
    /// 只重拉「我的追剧」, 不动公开的影视栏目。
    /// ★ 追剧/取消追剧发生在内嵌详情页, 关掉详情页时影视页不会重新进入 ——
    ///   靠 <see cref="RefreshBangumiIfFollowChanged"/> 的版本号比对补这一栏。
    /// </summary>
    private async Task ReloadMyTeleplayAsync()
    {
        var gen = _movieGen;
        var (ok, err, items) = await FetchMyTeleplayAsync();
        if (gen != _movieGen) return;   // 期间发生了整页重载, 那次会覆盖这一栏

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (gen != _movieGen) return;
            MyTeleplay.Clear();
            if (ok && items != null)
                foreach (var it in items) MyTeleplay.Add(it);
            _myTeleplayHint = ok ? "" : (err ?? "加载我的追剧失败");
            RaiseMyTeleplayState();
        });
    }

    /// <summary>取「我的追剧」(type=2)第一页。未登录返回空列表而不是错误。</summary>
    private async Task<(bool ok, string? err, List<BangumiItem>? items)> FetchMyTeleplayAsync()
    {
        try
        {
            if (!Svc.Session.HasLogin) return (true, null, new List<BangumiItem>());

            // 直接读登录态里的 uid(与「我的订阅」页同一套): 少打一次 nav 接口,
            // 也不会因为用户状态接口临时失败就把「我的追剧」整栏判成错误。
            if (!long.TryParse(Svc.Session.Current.DedeUserID, out var mid) || mid <= 0)
                return (false, "登录状态异常, 请重新登录", null);

            var (ok, err, items, _) = await Svc.Api.GetMyBangumiPageAsync(mid, type: 2, pn: 1, ps: 20);
            return (ok, err, items);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>切到直播 tab</summary>
    public async Task SwitchToLiveAsync()
    {
        SetTab(PageTab.Live);
        Error = "";
        // 直播是"实时"内容, 每次切回来都重新拉一页 —— 缓存住一个两小时前的列表没有意义。
        // 分区数据不重复拉(EnsureLiveAreasAsync 内部有缓存/闸门), 关注主播每次都刷新。
        _livePage = 1;
        LiveHasMore = true;
        _ = EnsureLiveAreasAsync();
        _ = LoadFollowingLiveAsync();
        await LoadLiveAsync(reset: true);
    }

    // ----------------- 追番 -----------------

    /// <summary>「我的追番」。没登录时为空 —— 界面上换成"登录后查看", 不假装有内容。</summary>
    public ObservableCollection<BangumiItem> MyBangumi { get; } = new();

    /// <summary>
    /// 番剧推荐(2026-11-12 起**合并原「国创推荐」**)。
    ///
    /// ★ 为什么合并(用户要求"删除国番推荐, 保留番剧推荐, 番剧的范围更广包括日番和国番"):
    ///   国创(season_type=4)本身就是番剧的一个子类, 分成两栏只是历史遗留。
    ///   合并后接口一页里返回的**两类都收进这一个集合**, 用户看到的是一个连续的推荐流。
    /// ★ 合并顺带消掉了老代码里最绕的一块: 原先两栏并列, 翻页时"只往当前看得见的那栏追加"
    ///   (那是修"往下滑只能刷新国番"的办法, 见下方 BangumiSection 的说明) ——
    ///   现在只有一栏, 追加位置天然在视口下方, 那套判段逻辑不再需要。
    /// </summary>
    public ObservableCollection<BangumiItem> BangumiRecommend { get; } = new();

    public bool HasMyBangumi => MyBangumi.Count > 0;
    public bool HasBangumiRecommend => BangumiRecommend.Count > 0;

    /// <summary>未登录时「我的追番」那一栏显示的提示</summary>
    public string MyBangumiHint
    {
        get
        {
            if (Svc.Session.HasLogin)
                return MyBangumi.Count > 0 ? "" : "还没有追过番, 去 B 站追几部吧";
            return "登录 B 站账号即可查看「我的追番」";
        }
    }

    private bool _bangumiLoading;
    private int _bangumiPage = 1;
    private bool _bangumiHasMore = true;

    /// <summary>
    /// 上一次同步「我的追番」时对应的追番版本号(见 Helpers/BangumiFollowSignal)。
    /// ★ 切回追番 tab 时与当前版本号比对: 不等 ⇒ 期间在详情页追过/取消过 ⇒ 只重拉这一栏。
    /// </summary>
    private int _bangumiFollowVersion;

    /// <summary>切到追番 tab</summary>
    public async Task SwitchToBangumiAsync()
    {
        SetTab(PageTab.Bangumi);
        Error = "";
        // ★★ 不再"每次切回来都从头重拉"(2026-10-11 用户报"一直往下滑都在重复"后改的)。
        //
        //   原策略照搬了直播的"实时内容每次重拉", 但推荐番剧不是实时内容, 而且重拉会
        //   **Clear 掉已经翻到的页**, 用户滚了半天再切一下回来又看到最开头那 25 部 ——
        //   观感就是"一直在重复同样的几部"。
        //
        //   现在: 首次进来才拉; 之后切回来直接用已加载的内容。真正要更新内容用工具栏的
        //   「刷新」(那条路仍然走 reset:true)。
        if (BangumiRecommend.Count > 0)
        {
            // ★ 追番/取消追番只影响「我的追番」那一栏(2026-11-19): 补拉它即可,
            //   推荐绝不重拉 —— 重拉会把用户翻到的页清回第一页。
            if (_bangumiFollowVersion != Helpers.BangumiFollowSignal.Version)
            {
                _bangumiFollowVersion = Helpers.BangumiFollowSignal.Version;
                await ReloadMyBangumiAsync();
            }
            return;
        }
        _bangumiFollowVersion = Helpers.BangumiFollowSignal.Version;
        _bangumiPage = 1;
        _bangumiHasMore = true;
        await LoadBangumiAsync(reset: true);
    }

    /// <summary>
    /// <summary>
    /// 追番页当前**用户看得见的那一段**(由 HomePage 在滚动时写入)。
    ///
    /// ★ 2026-11-12 合并国创之后这里只剩两段: 「我的追番」(固定) 与「番剧推荐」(翻页)。
    ///   原先那个 Guochuang 段、以及"只往当前栏追加、另一栏冻结"的规则**已随之删除** ——
    ///   那套规则是为解决"两栏并列时新增内容被插到视口上方"而设, 现在只有一栏,
    ///   追加位置天然在视口下方, 判段不再必要(留着反而是维护负担)。
    /// </summary>
    public enum BangumiSection
    {
        /// <summary>还没进入任何一段(刚进页面)。按"番剧推荐"处理</summary>
        None,
        /// <summary>「我的追番」—— 固定内容, 不翻页; 滚到底后目标自动顺延到「番剧推荐」</summary>
        My,
        /// <summary>「番剧推荐」(番剧 + 国创合并后的完整推荐流)</summary>
        Recommend,
    }

    private BangumiSection _bangumiActiveSection = BangumiSection.None;

    /// <summary>
    /// 追番页当前正在看的那一段。滚动时由 code-behind 更新, <see cref="LoadMoreAsync"/>
    /// 据此决定往哪一栏追加。**不参与任何 UI 绑定**, 所以更新它不会引起界面重算。
    /// </summary>
    public BangumiSection ActiveBangumiSection
    {
        get => _bangumiActiveSection;
        set => SetProperty(ref _bangumiActiveSection, value);
    }

    /// <summary>
    /// <summary>追番页是否还有下一页可加载(供自动加载与「显示更多」按钮判断)</summary>
    public bool BangumiHasMore => _bangumiHasMore;

    /// <summary>番剧推荐栏标题旁的条数(空集合时为空串, 界面据此把这一段藏掉)</summary>
    public string BangumiRecommendCountText => BangumiRecommend.Count > 0 ? $"({BangumiRecommend.Count})" : "";

    /// <summary>我的追番栏标题旁的条数(可观测性: 一眼看出加载到底生效没有)</summary>
    public string MyBangumiCountText => MyBangumi.Count > 0 ? $"({MyBangumi.Count})" : "";


    /// <summary>
    /// 拉追番页的三块内容。
    ///
    /// ★ 三块是**两次请求**: 「我的追番」要 vmid(登录才知道), 番剧/国创推荐是一个不筛分类的
    ///   混合接口。推荐那一次拉回来后按 season_type 就地分进两个集合。
    ///
    /// ★ 分栏**必须**在客户端做: 推荐接口的 season_type 参数实测不生效(传 1 和传 4
    ///   返回同一批), 真正的分类在每一项自己的 season_type 里。见 ApiClient.GetBangumiRecommendAsync。
    /// </summary>
    private async Task LoadBangumiAsync(bool reset = false)
    {
        if (_bangumiLoading) return;
        _bangumiLoading = true;
        Loading = true;
        Error = "";
        if (reset) BangumiHint = "";
        try
        {
            // ---- 我的追番(失败不牵连推荐: 推荐是公开接口, 不该被一个登录态问题拖掉) ----
            if (reset && MyBangumi.Count == 0)
            {
                _bangumiFollowVersion = Helpers.BangumiFollowSignal.Version;
                await ReloadMyBangumiAsync();
            }

            // ---- 番剧 / 国创推荐(一次请求, 就地分流) ----
            // ---- 番剧推荐(一次请求; 番剧 + 国创合并收进同一个集合) ----
            var (ok, err, items, hasNext) =
                await Svc.Api.GetBangumiRecommendAsync(_bangumiPage);

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                Loading = false;
                if (!ok || items == null)
                {
                    Error = err ?? "加载番剧推荐失败";
                    return;
                }

                if (reset) BangumiRecommend.Clear();
                // ★ 不再按 season_type 分栏(2026-11-12 合并国创): 接口一页返回的
                //   番剧与国创**全部收进这一栏**, 用户看到的是一个连续的推荐流。
                //   去重照旧: 翻页时同一季可能重复出现(接口不保证唯一)。
                AddDistinct(BangumiRecommend, items);
                _bangumiHasMore = hasNext;

                OnPropertyChanged(nameof(HasMyBangumi));
                OnPropertyChanged(nameof(HasBangumiRecommend));
                OnPropertyChanged(nameof(MyBangumiHint));
                OnPropertyChanged(nameof(BangumiHasMore));
                // 标题旁的条数: 让"加载到底生效没有"一眼可见
                OnPropertyChanged(nameof(MyBangumiCountText));
                OnPropertyChanged(nameof(BangumiRecommendCountText));
                // 「显示更多」按钮的可点状态跟着"还有没有下一页"走
            });
        }
        catch (Exception ex)
        {
            Loading = false;
            Error = ex.Message;
        }
        finally
        {
            _bangumiLoading = false;
        }
    }

    /// <summary>
    /// 内嵌页(番剧详情)关掉、本页重新可见时调: 期间追过/取消过番/剧就补拉对应列表。
    ///
    /// ★ 必须走这条: 内嵌页是盖在 PageLayer 上的, 关掉时**不会**触发追番/影视 tab 的
    ///   Checked 事件 —— SwitchToBangumiAsync / SwitchToMovieAsync 根本不会被调用,
    ///   只靠它们的话列表永远不刷新(用户报的"追了番但我的追番里没有")。
    /// ★ 2026-11-28: 追剧(type=2)走的是同一份信号, 但落在影视页的「我的追剧」上。
    /// </summary>
    public void RefreshBangumiIfFollowChanged()
    {
        var version = Helpers.BangumiFollowSignal.Version;

        if (IsBangumiTab && _bangumiFollowVersion != version)
        {
            _bangumiFollowVersion = version;
            _ = ReloadMyBangumiAsync();
        }

        if (IsMovieTab && _movieFollowVersion != version)
        {
            _movieFollowVersion = version;
            _ = ReloadMyTeleplayAsync();
        }
    }

    /// <summary>
    /// 只重拉「我的追番」那一栏(不动推荐)。
    ///
    /// ★ 追番/取消追番之后必须靠它: 番剧详情页是内嵌页, 关掉时本页并不会重新拉数据 ——
    ///   用户在详情页追了一部番、退回来却在「我的追番」里找不到, 会以为功能坏了
    ///   (信号见 Helpers/BangumiFollowSignal)。
    /// ★ 为什么不连带重拉推荐: 推荐栏是"滚了很久才翻到的"分页列表, 重拉会把它清回第一页
    ///   (见 SwitchToBangumiAsync 的说明)。追番只影响这一栏。
    /// ★ 失败只在该栏给一句提示, 不设全局 Error —— 推荐是好的, 不该被登录态问题拖掉。
    /// </summary>
    private async Task ReloadMyBangumiAsync()
    {
        var mid = await CurrentMidAsync();
        if (mid <= 0)
        {
            BangumiHint = "登录后才能看到「我的追番」";
            return;
        }

        var (ok, err, mine) = await Svc.Api.GetMyBangumiAsync(mid);
        if (!ok && !string.IsNullOrEmpty(err)) BangumiHint = err;
        if (mine == null) return;

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            MyBangumi.Clear();
            foreach (var it in mine) MyBangumi.Add(it);
            OnPropertyChanged(nameof(MyBangumiCountText));
            OnPropertyChanged(nameof(HasMyBangumi));
            OnPropertyChanged(nameof(MyBangumiHint));
        });
    }

    private string _bangumiHint = "";
    /// <summary>「我的追番」那一栏自己的一条小提示(如隐私设置/拉取失败)</summary>
    public string BangumiHint
    {
        get => _bangumiHint;
        private set
        {
            if (SetProperty(ref _bangumiHint, value))
                OnPropertyChanged(nameof(MyBangumiHint));
        }
    }

    /// <summary>
    /// 按季 ID 去重后整批追加。
    /// ★ 原来逐条扫整个集合, 翻到几百条时是 O(n²); 用 HashSet 后是 O(n)。
    /// </summary>
    private static void AddDistinct(ObservableCollection<BangumiItem> target, IReadOnlyList<BangumiItem> items)
    {
        var seen = new HashSet<long>();
        foreach (var existing in target) seen.Add(existing.SeasonId);
        foreach (var it in items)
        {
            if (!seen.Add(it.SeasonId)) continue;
            target.Add(it);
        }
    }

    /// <summary>当前登录用户的 uid(取不到就是 0 = 未登录)。追番接口要 vmid。</summary>
    private async Task<long> CurrentMidAsync()
    {
        if (!Svc.Session.HasLogin) return 0;
        var (_, _, user) = await Svc.Api.GetUserStateAsync();
        return user is { IsLogin: true } ? user.Mid : 0;
    }

    private enum PageTab { Recommend, Popular, Movie, Live, Bangumi }

    private void SetTab(PageTab tab)
    {
        IsRecommendTab = tab == PageTab.Recommend;
        IsPopularTab = tab == PageTab.Popular;
        IsMovieTab = tab == PageTab.Movie;
        IsLiveTab = tab == PageTab.Live;
        IsBangumiTab = tab == PageTab.Bangumi;
        // 骨架投影是按 tab 分开的(见 ShowRecommendSkeleton 的说明), 换 tab 必须重算
        RaiseSkeletonChanged();
    }

    // ----------------- 直播 -----------------

    private async Task LoadLiveAsync(bool reset = false)
    {
        // ★ 2026-11-08 分区切换: 用代次而不是"正在加载就直接 return"。
        //   否则用户从一个分区快速切到另一个时, 第二次点击会被直接丢掉, 界面停在上一个分区。
        var gen = ++_liveGen;
        // 「推荐」行里的热门子分区自带父分区 id, 选中它时要按它的父分区去筛
        var parentArea = _liveAreaId > 0 && _liveSubParentId > 0 ? _liveSubParentId : _liveParentAreaId;
        var areaId = _liveAreaId;

        if (reset) Loading = true;
        else LoadingMore = true;
        Error = "";
        try
        {
            var (ok, err, items) = await Svc.Api.GetLiveListAsync(_livePage, parentArea, areaId);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen != _liveGen) return;     // 已有更新的分区请求, 这份结果作废
                Loading = false;
                LoadingMore = false;
                if (items != null)
                {
                    if (reset) LiveItems.Clear();
                    var seen = new HashSet<long>(LiveItems.Select(x => x.RoomId));
                    foreach (var it in items)
                        if (it.RoomId > 0 && seen.Add(it.RoomId)) LiveItems.Add(it);
                    // 接口每页固定 20 条, 不满一页就是到底了
                    LiveHasMore = items.Count >= 20;
                    OnPropertyChanged(nameof(LiveCount));
                }
                else
                {
                    // 切分区失败时把上一分区的列表清掉, 否则用户看到的还是旧分区的内容
                    if (reset)
                    {
                        LiveItems.Clear();
                        OnPropertyChanged(nameof(LiveCount));
                    }
                    LiveHasMore = false;
                    Error = err ?? "直播列表加载失败";
                }
            });
        }
        catch (Exception ex)
        {
            if (gen != _liveGen) return;
            Loading = false;
            LoadingMore = false;
            Error = ex.Message;
        }
    }

    // ----------------- 直播分区(2026-11-08) -----------------

    /// <summary>拉一次分区数据(父分区 + 推荐行热门子分区); 已加载过就直接返回。</summary>
    private async Task EnsureLiveAreasAsync()
    {
        if (_liveAreasLoaded || _liveAreasLoading) return;
        _liveAreasLoading = true;
        try
        {
            var areasTask = Svc.Api.GetLiveAreasAsync();
            var hotTask = Svc.Api.GetLiveHotAreasAsync();
            var (ok, _, groups) = await areasTask;
            var (hotOk, _, hot) = await hotTask;

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                LiveAreaGroups.Clear();

                // 「推荐」永远存在: 分区接口被风控/为空时, 用户至少还能看全站直播
                var recommend = new LiveAreaGroup { Id = 0, Name = "推荐" };
                if (hotOk && hot != null)
                    foreach (var a in hot) recommend.Children.Add(a);
                LiveAreaGroups.Add(recommend);

                if (ok && groups != null)
                    foreach (var g in groups) LiveAreaGroups.Add(g);

                _liveAreasLoaded = ok && groups != null && groups.Count > 0;

                // 切走再回来时保持上一个父分区; 找不到就回推荐
                var target = LiveAreaGroups.FirstOrDefault(g => g.Id == _liveParentAreaId) ?? recommend;
                SelectLiveGroupCore(target);
            });
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
        finally
        {
            _liveAreasLoading = false;
        }
    }

    /// <summary>点父分区胶囊: 切父分区 → 子分区复位到「全部」→ 重新拉第一页</summary>
    private void SelectLiveGroup(LiveAreaGroup group)
    {
        if (group == null) return;
        SelectLiveGroupCore(group);
        _livePage = 1;
        LiveHasMore = true;
        _ = LoadLiveAsync(reset: true);
    }

    /// <summary>只改选中态与子分区列表, 不触发网络请求(首屏/恢复选中时用)</summary>
    private void SelectLiveGroupCore(LiveAreaGroup group)
    {
        foreach (var g in LiveAreaGroups) g.IsSelected = ReferenceEquals(g, group);
        _liveParentAreaId = group.Id;
        _liveAreaId = 0;
        _liveSubParentId = 0;

        _liveSubAll.Clear();
        _liveSubAll.Add(new LiveArea { Id = 0, ParentId = group.Id, Name = "全部" });
        foreach (var c in group.Children) _liveSubAll.Add(c);
        foreach (var a in _liveSubAll) a.IsSelected = a.Id == 0;

        _liveSubExpanded = false;
        RebuildVisibleLiveSubAreas();
    }

    /// <summary>点子分区: 只按这个子分区筛, 父分区胶囊保持不变</summary>
    private void SelectLiveArea(LiveArea area)
    {
        if (area == null) return;
        foreach (var a in _liveSubAll) a.IsSelected = ReferenceEquals(a, area);
        _liveAreaId = area.Id;
        _liveSubParentId = area.Id > 0 ? area.ParentId : 0;
        _livePage = 1;
        LiveHasMore = true;
        _ = LoadLiveAsync(reset: true);
    }

    private void ToggleLiveSubExpand()
    {
        _liveSubExpanded = !_liveSubExpanded;
        RebuildVisibleLiveSubAreas();
    }

    private void RebuildVisibleLiveSubAreas()
    {
        var limit = _liveSubExpanded
            ? _liveSubAll.Count
            : Math.Min(_liveSubAll.Count, LiveSubCollapsedCount);
        LiveSubAreas.Clear();
        for (var i = 0; i < limit; i++) LiveSubAreas.Add(_liveSubAll[i]);
        OnPropertyChanged(nameof(HasMoreLiveSubAreas));
        OnPropertyChanged(nameof(LiveSubToggleText));
        OnPropertyChanged(nameof(LiveSubToggleGlyph));
    }

    /// <summary>
    /// 「我关注的主播」正在直播列表(参考图顶部头像行)。
    /// 未登录 / 没人在播都是空列表, 界面整块收起 —— 不显示一个空标题。
    /// </summary>
    private async Task LoadFollowingLiveAsync()
    {
        if (!Svc.Session.HasLogin)
        {
            FollowingLive.Clear();
            OnPropertyChanged(nameof(HasFollowingLive));
            OnPropertyChanged(nameof(FollowingLiveSummary));
            OnPropertyChanged(nameof(FollowingLiveCountText));
            return;
        }

        var (ok, _, items) = await Svc.Api.GetFollowingLiveAsync();
        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            FollowingLive.Clear();
            if (ok && items != null)
                foreach (var it in items) FollowingLive.Add(it);
            OnPropertyChanged(nameof(HasFollowingLive));
            OnPropertyChanged(nameof(FollowingLiveSummary));
            OnPropertyChanged(nameof(FollowingLiveCountText));
        });
    }

    // ----------------- 热门 -----------------

    private async Task LoadPopularAsync(bool reset = false)
    {
        Loading = true;
        Error = "";
        try
        {
            var (ok, err, items) = await Svc.Api.GetPopularAsync(_popularPage);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                Loading = false;
                if (items != null)
                {
                    if (reset) PopularItems.Clear();
                    foreach (var it in items) PopularItems.Add(it);
                    _popularHasMore = items.Count >= 20;
                    OnPropertyChanged(nameof(PopularHasMore));
                    OnPropertyChanged(nameof(PopularCount));
                }
                else
                {
                    Error = err ?? "加载失败";
                }
            });
        }
        catch (Exception ex)
        {
            Loading = false;
            Error = ex.Message;
        }
    }

    // ----------------- 推荐 -----------------

    /// <summary>
    /// 推荐请求正在进行中。
    ///
    /// 为什么需要这个哨兵: 推荐流有两个入口会在启动时几乎同时触发 ——
    /// HomePage 构造函数里 `RecommendTab.IsChecked = true`(触发 Checked 事件),
    /// 以及 MainWindow 首次显示后的 `Init()`。两者都用"列表为空"判断是否需要加载,
    /// 而第一个请求还没回来时列表当然是空的, 于是会**并发发出两次完全相同的请求**
    /// (多一次网络往返 + 多一轮封面解码, 首屏反而更慢)。
    /// </summary>
    private bool _recommendLoading;

    /// <summary>
    /// 推荐请求代次。账号/来源切换时 +1, 让在途的旧请求回来时**作废** ——
    /// 否则切换来源后旧模型的结果会贴到新列表上(用户看到的是两套算法的混合)。
    /// </summary>
    private int _recommendGen;

    /// <summary>请求在跑时又收到"来源已切换": 等它结束后自动再拉一次, 不并发打接口。</summary>
    private bool _recommendReloadPending;

    /// <summary>
    /// 推荐流已经"没有更多新内容"了(服务端翻来覆去都是看过的)。
    ///
    /// ★ 为什么要有这个闸(2026-11-08): 推荐是**无限流**, 旧实现里滚到底就无条件再拉一页。
    ///   一旦服务端开始重复下发, 拉回来的批次会被去重全部挡掉 ⇒ 列表高度不增长 ⇒
    ///   ScrollChanged 立刻又判"到底了" ⇒ 再拉…… 一个用户完全看不见的**请求死循环**,
    ///   既费流量又加速风控。置位后 <see cref="LoadMoreAsync"/> 直接返回, 直到用户手动刷新。
    /// </summary>
    private bool _recommendExhausted;

    /// <summary>
    /// 上一次推荐加载是不是**降级成了热门**(接口失败时的兜底)。
    /// 界面据此提示"这是热门不是个性化推荐", 而不是继续挂着"推荐"标题骗人。
    /// </summary>
    private bool _recommendFallback;

    /// <summary>
    /// 上一次推荐流所属账号的 mid(2026-12-13 多账号, 取代原来的 <c>_lastRecommendLoggedIn</c>)。
    ///
    /// ★ 为什么不能再用"是否登录"这个布尔: 两个**已登录**账号之间切换时它恒为 true,
    ///   推荐流会被判成"没变"而不重拉 —— 新账号看到的是上一个账号的推荐。
    ///   用 mid 才能分辨"同一个账号的会话刷新"(补指纹) 与"真的换了人"。
    /// </summary>
    private long _lastRecommendMid;

    /// <summary>
    /// 单次"加载更多"里最多补拉几次。
    ///
    /// 为什么需要补拉: 服务端滚动推荐池, 一批 30 条里可能有十几条是看过的。
    /// 只拉一次的话, 用户点一次「加载更多」只多出几张卡, 手感像"卡住了"。
    /// 上限 3 次是折中 —— 再多就是在替用户狂刷接口。
    /// </summary>
    private const int RecommendMaxRefill = 3;

    /// <summary>一次加载里"新增不足多少条"就认为这批太旧、需要再补一页(网页版 30 条/批)。</summary>
    private const int RecommendMinFresh = 12;

    /// <summary>App 端的新鲜度门槛: 一批只有 10 条, 门槛取半批, 避免每次都补满 3 页。</summary>
    private const int RecommendMinFreshApp = 6;

    /// <summary>推荐流是否已经到底(界面据此显示"刷新换一批")。</summary>
    public bool RecommendExhausted
    {
        get => _recommendExhausted;
        private set => SetProperty(ref _recommendExhausted, value);
    }

    /// <summary>推荐是否降级成了热门(界面据此显示提示条)。</summary>
    public bool RecommendFallback
    {
        get => _recommendFallback;
        private set => SetProperty(ref _recommendFallback, value);
    }

    /// <summary>
    /// 按 Bvid 去重追加(实现搬到了 <see cref="VideoList.AppendDistinct"/> —— 搜索结果那边也要用;
    /// 原来是外层遍历 + 内层线性查找的 O(n²) 写法, 推荐流滚动几十页后每追加一批都要全表扫描)。
    /// </summary>
    private static void AppendDistinct(ObservableCollection<VideoItem> target, IEnumerable<VideoItem> items)
        => VideoList.AppendDistinct(target, items);

    /// <summary>
    /// 拉取推荐流。
    ///
    /// ★ <paramref name="reset"/> 一路传到 ApiClient(见 GetRecommendAsync 的同名参数):
    ///   reset=true 是"刷新换一批"(游标 brush+1), reset=false 是"带着游标继续往下翻"。
    ///   <paramref name="more"/> 只是"用哪个转圈标志"的区别: 加载更多用 LoadingMore(列表底部那个),
    ///   刷新用 Loading(整页)。两条路共用同一套去重/补页/枯竭逻辑, 不再各写一份。
    ///
    /// ★★ 2026-11-08 起多了两层本地过滤(见 <see cref="RecommendSeenStore"/>):
    ///   1) **跨刷新**的已展示集合: 服务端重复下发的稿件直接丢掉, 刷新也不会把刚看过的又贴一遍;
    ///   2) **新鲜度不足就自动补页**: 一批里新增不到"半批"时, 再拉一页(最多 3 次),
    ///      否则用户点「加载更多」只多出两三张卡, 体感像坏了。
    ///      Web 一批 30 条(门槛 12), App 一批 10 条(门槛 6) —— 门槛跟着来源走。
    ///   补满 3 次仍不足 ⇒ <see cref="RecommendExhausted"/>, 停止自动翻页, 等用户刷新。
    ///   ★ 注意: 实测服务端的重复率是 0(见 RecommendCursor 的说明), 所以第 1 条平时**不会**
    ///     命中什么 —— 它是防御性的(服务端策略随时可能变), 不是"修复一个正在发生的 bug"。
    ///     真正每天起作用的是第 2 条与枯竭判定: 它们保证"一次加载更多真的能多出内容"。
    /// </summary>
    private async Task LoadRecommendAsync(bool reset = false, bool more = false)
    {
        if (_recommendLoading) return; // 已有推荐请求在跑, 直接复用它的结果
        _recommendLoading = true;
        var gen = ++_recommendGen;
        if (more) LoadingMore = true; else Loading = true;
        Error = "";
        try
        {
            var fresh = new List<VideoItem>();
            var fallback = false;
            string? lastErr = null;
            // 最近一批"服务端确实给了"的原始条目。刷新时如果全被判成"看过"，
            // 用它兜底，避免把页面刷成空白（见下面的兜底分支）。
            List<VideoItem>? lastRaw = null;

            // ★ 新鲜度门槛要跟着来源的每批条数走: Web 一批 30 条, 12 条新内容算够;
            //   App 一批只有 10 条, 沿用 12 会让每次「加载更多」都补满 3 次(白打两次接口)。
            var minFresh = Svc.Settings.RecommendSource == RecommendSource.App
                ? RecommendMinFreshApp
                : RecommendMinFresh;

            // reset 时先清列表, 但**不清** RecommendSeenStore —— 那正是"刷新后不重播"的关键。
            if (reset)
            {
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (gen != _recommendGen) return;   // 来源已切换, 这份结果作废
                    RecommendItems.Clear();
                    RecommendExhausted = false;
                    OnPropertyChanged(nameof(RecommendCount));
                });
                if (gen != _recommendGen) return;
            }

            for (var attempt = 0; attempt < RecommendMaxRefill; attempt++)
            {
                // ★ 只有第一次带 reset: 补页是"继续往下翻", 不能每次补页都换一批。
                var (ok, err, items, fb) = await Svc.Api.GetRecommendAsync(reset && attempt == 0);
                if (gen != _recommendGen) return;       // 来源已切换, 不再继续补页
                if (fb) fallback = true;
                if (!ok) { lastErr = err; break; }
                if (items == null || items.Count == 0) break;

                // 降级成热门时**只按当前列表去重、不看"已展示"记录**:
                //   热门是一次给完的固定列表, 用跨刷新的已展示记录去筛会把它整页筛空;
                //   但也不能原样照收 —— 那样第二次「加载更多」会把同一页 30 条再贴一遍
                //   (AppendDistinct 挡掉后列表零增长, 却又因为"这批有 30 条"而不判枯竭,
                //   于是无限重试)。只挡当前列表里已有的, 两头都照顾到。
                var added = FilterFresh(items, ignoreSeen: fb);

                lastRaw = items;
                fresh.AddRange(added);
                // 降级热门时**立刻收手**: 热门没有翻页语义, 再拉一次还是同一页,
                // 循环补页只会白打两次接口(而且会让"到底"判定晚一轮才生效)。
                if (fb) break;
                if (added.Count >= minFresh) break;
            }

            // ★ 刷新时的兜底: 服务端这一轮给的**全是看过的**。
            //   这时宁可把重复内容贴回去(用户点刷新是想看到东西, 不是想看空页面),
            //   也不能把首页刷成一片空白。加载更多则不同 —— 那种情况应该收敛(见 RecommendExhausted)。
            //   降级热门不适用这条: 热门页是固定的, 贴回去就是重复, 而且它没有"刷新换一批"的语义。
            if (reset && !fallback && fresh.Count == 0 && lastRaw != null && lastRaw.Count > 0)
                fresh = CollectAll(lastRaw);

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen != _recommendGen) return;   // 来源已切换, 旧模型的结果不许贴上去
                Loading = false;
                LoadingMore = false;

                // ★ 降级热门的条目不写进"已展示"记录: 热门是一个固定列表, 把它们记成
                //   "看过"会让恢复个性化推荐后这些稿子被永久滤掉 —— 而用户其实没在推荐流里见过它们。
                if (!fallback)
                {
                    foreach (var it in fresh) RecommendSeenStore.Mark(it.Bvid);
                }
                AppendDistinct(RecommendItems, fresh);
                OnPropertyChanged(nameof(RecommendCount));

                RecommendFallback = fallback;
                // 一条新的都没拿到 ⇒ 内容池干涸。刷新(reset)时不置位:
                // 用户刚点刷新, 应该允许它再试一次, 而不是立刻显示"没内容了"。
                RecommendExhausted = !reset && fresh.Count == 0;

                if (RecommendItems.Count == 0 && !string.IsNullOrEmpty(lastErr))
                    Error = lastErr!;
            });
        }
        catch (Exception ex)
        {
            // 来源切换后旧请求抛异常也不该污染新列表的错误提示。
            if (gen == _recommendGen)
            {
                Loading = false;
                LoadingMore = false;
                Error = ex.Message;
            }
        }
        finally
        {
            _recommendLoading = false;

            // ★ 来源在请求途中被切换: 旧请求作废, 等它结束后再拉新来源。
            //   不能在切换那一刻并发再打一次接口 —— 两套游标会互相踩, 且白费一次请求。
            if (gen != _recommendGen)
            {
                var reload = false;
                if (_recommendReloadPending)
                {
                    _recommendReloadPending = false;
                    reload = IsRecommendTab;
                }
                if (!reload)
                {
                    Loading = false;
                    LoadingMore = false;
                }
                else
                {
                    _ = LoadRecommendAsync(reset: true);
                }
            }
        }
    }

    /// <summary>原样收下(不去重)。降级热门时用。</summary>
    private static List<VideoItem> CollectAll(List<VideoItem> items) => new(items);

    /// <summary>
    /// 只留"没展示过、且当前列表里也没有"的条目。
    /// 判定依据是 <see cref="RecommendSeenStore"/> + 当前集合, 不依赖服务端是否老实去重。
    /// </summary>
    /// <param name="ignoreSeen">
    /// true = 只跟**当前列表**比, 不查"已展示"记录。降级热门时用:
    /// 热门页是一次给完的固定列表, 用跨刷新的记录去筛会把它整页筛空。
    /// </param>
    private List<VideoItem> FilterFresh(List<VideoItem> items, bool ignoreSeen = false)
    {
        var inList = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in RecommendItems)
            if (!string.IsNullOrEmpty(v.Bvid)) inList.Add(v.Bvid);

        var result = new List<VideoItem>(items.Count);
        foreach (var v in items)
        {
            if (string.IsNullOrEmpty(v.Bvid)) continue;
            if (inList.Contains(v.Bvid)) continue;
            if (!ignoreSeen && RecommendSeenStore.Contains(v.Bvid)) continue;
            // 同一批里也不能出现两次
            if (!inList.Add(v.Bvid)) continue;
            result.Add(v);
        }
        return result;
    }

    // ----------------- 加载更多(按当前 tab) -----------------

    public async Task LoadMoreAsync()
    {
        if (LoadingMore || Loading) return;

        // 影视页是固定栏目(一次给完), 没有"下一页"。
        if (IsMovieTab) return;

        // 直播单独走: 它的"还有没有下一页"是 LiveHasMore, 而且重新拉取是整页替换语义
        if (IsLiveTab)
        {
            if (!LiveHasMore) return;
            _livePage++;
            await LoadLiveAsync(reset: false);
            return;
        }

        // 追番也是独立一条: 它的下一页判定是 _bangumiHasMore, 且 resume 语义是"追加到推荐两栏"。
        // LoadingMore 必须在这里自己置位/复位: 它在走到下面的通用分支**之前**就 return 了,
        // 而追番区底部那个"加载中…"转圈绑的就是 LoadingMore —— 不置位就永远看不见反馈。
        if (IsBangumiTab)
        {
            if (!_bangumiHasMore) return;
            _bangumiPage++;
            LoadingMore = true;
            try { await LoadBangumiAsync(reset: false); }
            finally { LoadingMore = false; }
            return;
        }

        if (IsPopularTab && !PopularHasMore) return;
        LoadingMore = true;
        try
        {
            if (IsPopularTab)
            {
                _popularPage++;
                var (ok, err, items) = await Svc.Api.GetPopularAsync(_popularPage);
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    LoadingMore = false;
                    if (items != null)
                    {
                        foreach (var it in items) PopularItems.Add(it);
                        _popularHasMore = items.Count >= 20;
                        OnPropertyChanged(nameof(PopularHasMore));
                        OnPropertyChanged(nameof(PopularCount));
                    }
                    else if (!string.IsNullOrEmpty(err)) Error = err;
                });
            }
            else if (IsRecommendTab)
            {
                // ★ 内容池干涸: 直接返回, 不再发请求。
                //   没有这道闸的话, 拉回来的批次会被去重全部挡掉 → 列表高度不增长 →
                //   ScrollChanged 立刻又判"到底了" → 再拉, 形成用户看不见的请求死循环。
                if (RecommendExhausted)
                {
                    LoadingMore = false;
                    return;
                }

                // ★ 加载更多是"带着游标继续往下翻"(reset: false)。
                //   去重 / 补页 / 枯竭判定全部复用 LoadRecommendAsync 那一套, 不在这里重复实现 ——
                //   以前这里另写了一份"只 AppendDistinct"的逻辑, 于是它没有跨刷新去重,
                //   两条路的语义悄悄分叉。
                //
                // ★★ 还要和 LoadRecommendAsync 抢**同一个**在途哨兵: 两条路并发跑会让游标
                //   "谁后完成谁写", 下一次翻页可能跳回去重取一段。
                LoadingMore = false;   // 交给 LoadRecommendAsync 自己置位
                await LoadRecommendAsync(reset: false, more: true);
            }
        }
        catch (Exception ex)
        {
            LoadingMore = false;
            Error = ex.Message;
        }
    }

    // ------------------------------------------------------------ 右上角搜索卡
    //
    // 卡片长什么样、平移到哪、怎么展开, 全在 HomePage.xaml.cs 里 —— 这里只提供它要用的**数据**:
    // 关键词、搜索历史(带"展开更多")、热搜榜, 以及"用户选定了要搜什么"这一个出口。
    // 输入框和卡片是同一个元素, 所以这里没有"打开/关闭"这种状态, 那些属于视图。

    private string _searchKeyword = "";

    /// <summary>搜索卡输入框里的词</summary>
    public string SearchKeyword
    {
        get => _searchKeyword;
        set
        {
            if (!SetProperty(ref _searchKeyword, value)) return;
            OnPropertyChanged(nameof(ShowSearchSuggestions));
            OnPropertyChanged(nameof(ShowSearchDiscovery));
            // 卡片展开期间输入框一有变化就重新问联想词(服务内部自己做 300ms 防抖)。
            Svc.SearchSuggestions.Update(value);
        }
    }

    /// <summary>首页搜索卡与搜索页共用的联想词状态。</summary>
    public SearchSuggestionService Suggestions => Svc.SearchSuggestions;

    /// <summary>输入框有词就显示联想词, 与「热搜 + 历史」互斥。</summary>
    public bool ShowSearchSuggestions => _searchKeyword.Trim().Length > 0;

    /// <summary>没有输入词时恢复原来的热搜与搜索历史。</summary>
    public bool ShowSearchDiscovery => !ShowSearchSuggestions;

    /// <summary>
    /// 搜索卡重新展开时补一次联想词。
    ///
    /// ★ 选中词条后列表会被清空(见 RequestSearch), 而关键词还留在输入框里;
    ///   只靠 SearchKeyword setter 不会再触发(值没变), 卡片再打开就会误显示"暂无联想词"。
    /// </summary>
    public void RefreshSuggestions() => Svc.SearchSuggestions.Update(_searchKeyword);

    /// <summary>
    /// 用户选定了要搜的词(回车 / 点历史词条 / 点热搜条目)。
    /// 由 HomePage 接管: 收起卡片 + 跳到搜索页搜一次 —— 导航是窗口的事, VM 不碰窗口。
    /// </summary>
    public event Action<string>? SearchRequested;

    private void RequestSearch(string? keyword)
    {
        var kw = (keyword ?? "").Trim();
        if (kw.Length == 0) return;
        // 选中词后马上要跳搜索页, 把还在防抖/在途的联想请求一起停掉。
        Svc.SearchSuggestions.Clear();
        SearchRequested?.Invoke(kw);
    }

    public ICommand RunSearchCommand { get; }
    public ICommand UseSearchHistoryCommand { get; }
    public ICommand UseSuggestionCommand { get; }
    public ICommand RetrySuggestionsCommand { get; }
    public ICommand ClearSearchHistoryCommand { get; }
    public ICommand ToggleHistoryExpandCommand { get; }
    public ICommand UseHotSearchCommand { get; }

    // ---------------- 搜索历史 ----------------

    /// <summary>历史上限 20 条, 先只显示这么多, 其余藏到"展开更多"后面</summary>
    private const int HistoryPreviewCount = 10;

    /// <summary>搜索历史全量(直接引用全局服务里那一份, 增删/清空都会同步过来)</summary>
    public ObservableCollection<string> SearchHistory => Svc.SearchHistory.Items;

    /// <summary>当前**实际显示**的历史词条: 收起时前 10 条, 展开后全部</summary>
    public ObservableCollection<string> SearchHistoryShown { get; } = new();

    private bool _historyExpanded;

    /// <summary>是否已展开到全部历史。HomePage 据它决定卡片要长到多高。</summary>
    public bool HistoryExpanded
    {
        get => _historyExpanded;
        private set => SetProperty(ref _historyExpanded, value);
    }

    /// <summary>一条历史都没有时, 整个「搜索历史」区块(含标题和清空)都不显示</summary>
    public bool HasSearchHistory => Svc.SearchHistory.Items.Count > 0;

    /// <summary>历史条数超过预览数 → 显示"展开更多 / 收起"那一行</summary>
    public bool CanExpandSearchHistory => Svc.SearchHistory.Items.Count > HistoryPreviewCount;

    public string HistoryExpandText => _historyExpanded ? "收起" : "展开更多";

    /// <summary>
    /// 按当前的展开状态重建"实际显示的那一份"。
    ///
    /// 逐项比对而不是无脑 Clear + Add: 清空重填会让所有词条按钮重建一遍, 面板开着的时候
    /// 能看见闪一下(同类坑在收藏夹 chips 上踩过, 见 FavFolder.MediaCount 的注释)。
    /// </summary>
    private void RebuildHistoryShown()
    {
        var src = Svc.SearchHistory.Items;
        var count = _historyExpanded ? src.Count : Math.Min(HistoryPreviewCount, src.Count);

        var same = SearchHistoryShown.Count == count;
        if (same)
        {
            for (var i = 0; i < count; i++)
            {
                if (string.Equals(SearchHistoryShown[i], src[i], StringComparison.Ordinal)) continue;
                same = false;
                break;
            }
        }

        if (!same)
        {
            SearchHistoryShown.Clear();
            for (var i = 0; i < count; i++) SearchHistoryShown.Add(src[i]);
        }

        OnPropertyChanged(nameof(HasSearchHistory));
        OnPropertyChanged(nameof(CanExpandSearchHistory));
        OnPropertyChanged(nameof(HistoryExpandText));
    }

    // ---------------- 热搜 ----------------

    /// <summary>
    /// 热搜左栏(1~5)与右栏(6~10)。
    ///
    /// 接口是按名次 1~10 顺序给的, 界面要的是**两列、左列 1~5**。用两个列表各自绑定一个
    /// ItemsControl, 比"塞进 UniformGrid 再按行倒序插入"直白得多(后者要读者自己推一遍顺序)。
    /// </summary>
    public ObservableCollection<HotSearchItem> HotLeft { get; } = new();
    public ObservableCollection<HotSearchItem> HotRight { get; } = new();

    private bool _hotLoading;
    public bool HotLoading { get => _hotLoading; private set => SetProperty(ref _hotLoading, value); }

    private string _hotError = "";
    public string HotError { get => _hotError; private set => SetProperty(ref _hotError, value); }

    public bool HasHot => HotLeft.Count > 0 || HotRight.Count > 0;

    /// <summary>
    /// 热搜缓存有效期。榜单几分钟才动一次, 每展开一次都重拉纯属浪费; 也不能一直不刷 ——
    /// 十分钟是"看着仍是当下热度"与"请求够少"的折中。
    /// </summary>
    private static readonly TimeSpan HotCacheTtl = TimeSpan.FromMinutes(10);

    private DateTime _hotFetchedAt = DateTime.MinValue;

    /// <summary>
    /// 保证热搜有数据(首次展开、或缓存过期时重新拉)。失败只影响热搜这一块,
    /// 输入框和搜索历史照常可用。
    /// </summary>
    public async Task EnsureHotSearchAsync()
    {
        if (_hotLoading) return;
        if (HasHot && DateTime.UtcNow - _hotFetchedAt < HotCacheTtl) return;

        _hotLoading = true;
        HotLoading = true;
        HotError = "";
        try
        {
            var (ok, err, items) = await Svc.Api.GetHotSearchAsync();
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                HotLoading = false;
                if (items == null || items.Count == 0)
                {
                    // 拿不到就明说: "热搜"标题下面空着, 用户只会以为是卡住了
                    HotError = err != null ? "热搜暂时取不到: " + err : "热搜暂时取不到";
                    return;
                }

                var half = (items.Count + 1) / 2;
                HotLeft.Clear();
                HotRight.Clear();
                for (var i = 0; i < items.Count; i++)
                {
                    if (i < half) HotLeft.Add(items[i]);
                    else HotRight.Add(items[i]);
                }
                _hotFetchedAt = DateTime.UtcNow;
                OnPropertyChanged(nameof(HasHot));
            });
        }
        catch (Exception ex)
        {
            HotLoading = false;
            HotError = "热搜暂时取不到: " + ex.Message;
        }
        finally
        {
            _hotLoading = false;
        }
    }
}
