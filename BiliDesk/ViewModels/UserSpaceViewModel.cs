using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>UP 主页顶部的三个 Tab。用枚举而不是三个布尔量, 避免互相打架(同时为 true)。</summary>
public enum SpaceTab
{
    Videos,
    Images,
    Articles,
    Collections
}

/// <summary>
/// UP 主空间 ViewModel。
/// 接口链路有降级策略(acc/info → card → 旧接口), 即使单个接口被风控也能展示。
///
/// ★ 2026-11-08 投稿改为**页码分页**(用户要求, 参考 B 站投稿页):
///   原来靠滚到底自动追加, 用户永远不知道一共有多少页、也没法直接跳到某一页;
///   现在一次只保留当前页, 底部页码栏负责翻页, 翻页后回到顶部。
/// </summary>
public class UserSpaceViewModel : ObservableObject, IPagedViewModel
{
    /// <summary>每页投稿数(与 B 站空间投稿页一致)</summary>
    private const int PageSize = 30;

    private long _mid;
    private string _name = "";
    private string _face = "";
    private string _sign = "";
    private int _level;
    private long _follower;
    private long _following;
    private long _videoCount;
    private long _likeCount;
    private string _vipLabel = "";
    private string _vipColor = "";
    private bool _loading;
    private string _error = "";

    // ---------------- 分页状态 ----------------
    private int _currentPage = 1;
    private int _totalPages;
    private long _totalVideos;
    private bool _loadingPage;
    /// <summary>请求代次: 快速连点页码时只认最后一次的结果, 防止旧响应盖掉新页</summary>
    private int _loadGen;

    public ObservableCollection<VideoItem> Videos { get; } = new();

    /// <summary>UP 主页「图文」Tab: 该 UP 发的图文动态(视频动态不混进来)。</summary>
    public ObservableCollection<DynamicItem> ImageDynamics { get; } = new();

    /// <summary>
    /// UP 主页「专栏」Tab: 该 UP 发布的专栏文章。
    /// ★ 2026-12-12 从「图文」Tab 里独立出来: 图文是动态流(混着视频/纯文字/专栏),
    ///   专栏是**独立内容形态**(有正文排版、有文集), 单独一页才能给页码、排序与总数。
    ///   每条复用 <see cref="VideoItem"/>(ArticleId 非空), 卡片点击由 VideoCard 分流到阅读页。
    /// </summary>
    public ObservableCollection<VideoItem> Articles { get; } = new();

    // ---------------- Tab 切换 ----------------
    private SpaceTab _tab = SpaceTab.Videos;

    // ---------------- 图文 Tab 状态 ----------------
    private bool _imagesLoaded;
    private bool _imagesLoading;
    private bool _imagesLoadingMore;
    private bool _imagesHasMore = true;
    private string _imagesError = "";
    private string? _imagesOffset;
    private int _imagesGen;

    // ---------------- 专栏 Tab 状态 ----------------
    private bool _articlesLoaded;
    private bool _articlesLoading;
    private string _articlesError = "";
    private int _articlesPage = 1;
    private int _articlesTotalPages;
    private long _articlesTotal;
    private int _articlesGen;

    // ---------------- 合集和系列 Tab 状态 ----------------
    private bool _collectionsLoaded;
    private bool _collectionsLoading;
    private string _collectionsError = "";
    private int _collectionsTotal;
    private int _collectionsGen;

    // ---------------- 页内搜索(2026-11-28) ----------------
    // 一个搜索框管当前 Tab:
    //   · 投稿 → 服务端 arc/search 的 keyword(支持翻页, page.count 是命中数);
    //   · 图文 → 动态接口没有 keyword, 只能对**已加载**的图文做本地筛选,
    //            筛空时页面会继续向后加载(与 FeedSearchPolicy 的说明同一口径);
    //   · 合集和系列 → 不参与搜索, 搜索框直接隐藏。
    private string _searchText = "";
    private string[] _searchTerms = Array.Empty<string>();

    /// <summary>真正发给服务端的投稿搜索词(输入防抖后才更新; 图文筛选读 _searchTerms)。</summary>
    private string _appliedKeyword = "";

    private DispatcherTimer? _searchDebounce;

    /// <summary>图文筛选条件变了(需要页面继续自动补页 / 重算空态时抛)。</summary>
    public event Action? ImageSearchChanged;

    /// <summary>底部页码栏的条目(数字页或省略号)</summary>
    public ObservableCollection<PageItem> PageItems { get; } = new();

    /// <summary>请求页面把列表滚回顶部(翻页后调; 由 UserSpacePage 订阅)</summary>
    public event Action? ScrollToTopRequested;

    public long Mid { get => _mid; private set { if (SetProperty(ref _mid, value)) OnPropertyChanged(nameof(UidText)); } }
    public string Name { get => _name; private set => SetProperty(ref _name, value); }
    public string Face { get => _face; private set => SetProperty(ref _face, value); }
    public string Sign
    {
        get => _sign;
        private set
        {
            if (!SetProperty(ref _sign, value)) return;
            OnPropertyChanged(nameof(CanExpandSign));
            OnPropertyChanged(nameof(SignDetailText));
        }
    }
    public int Level
    {
        get => _level;
        private set
        {
            if (!SetProperty(ref _level, value)) return;
            // ★ 只通知 HasLevel 是不够的: 徽章的 Text 绑的是 LevelText, 它不会跟着刷新,
            //   于是出现"徽章从 LV0 变可见, 但文字永远停在 LV0"(2026-11-13 用户截图实证)。
            OnPropertyChanged(nameof(HasLevel));
            OnPropertyChanged(nameof(LevelText));
        }
    }
    public long Follower { get => _follower; private set { if (SetProperty(ref _follower, value)) OnPropertyChanged(nameof(FollowerText)); } }
    public long Following { get => _following; private set { if (SetProperty(ref _following, value)) OnPropertyChanged(nameof(FollowingText)); } }
    public long VideoCount { get => _videoCount; private set { if (SetProperty(ref _videoCount, value)) OnPropertyChanged(nameof(VideoCountText)); } }
    public long LikeCount { get => _likeCount; private set { if (SetProperty(ref _likeCount, value)) OnPropertyChanged(nameof(LikeText)); } }
    public string VipLabel { get => _vipLabel; private set { if (SetProperty(ref _vipLabel, value)) OnPropertyChanged(nameof(HasVip)); } }
    public string VipColor { get => _vipColor; private set => SetProperty(ref _vipColor, value); }

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            OnPropertyChanged(nameof(ShowVideoSkeleton));
        }
    }

    // ----------------- 骨架屏(2026-12-13) -----------------
    //
    // 四个 tab 各一套(视频 / 图文 / 专栏 / 合集和系列)。判据统一是"正在加载 × 该列表为空"
    // (见 SkeletonPolicy.ShouldShow 的说明): 追加下一页时列表非空, 那时该看的是旧内容。
    // ★ 本页四个 tab 的列表都是常驻的(切 tab 只改 Visibility), 所以按 tab 分开通知。

    public bool ShowVideoSkeleton => SkeletonPolicy.ShouldShow(Loading, Videos.Count);
    public bool ShowImagesSkeleton => SkeletonPolicy.ShouldShow(ImagesLoading, ImageDynamics.Count);
    public bool ShowArticlesSkeleton => SkeletonPolicy.ShouldShow(ArticlesLoading, Articles.Count);
    public bool ShowCollectionsSkeleton => SkeletonPolicy.ShouldShow(CollectionsLoading, Collections.Count);

    public string Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    // ---------------- 顶部信息展示 ----------------
    public bool HasLevel => Level > 0;
    public string LevelText => $"LV{Level}";
    public string UidText => $"UID: {Mid}";
    public bool HasVip => !string.IsNullOrEmpty(VipLabel);

    public string FollowerText => VideoItem.FormatCount(Follower);
    public string FollowingText => VideoItem.FormatCount(Following);
    public string VideoCountText => VideoItem.FormatCount(VideoCount);
    public string LikeText => VideoItem.FormatCount(LikeCount);

    /// <summary>投稿区标题: 带上总数, 页码栏的页数才有对照。搜索时说明这是命中数。</summary>
    public string PageSummary
    {
        get
        {
            if (_appliedKeyword.Length > 0)
                return TotalVideos > 0
                    ? $"搜索「{_appliedKeyword}」· 共 {VideoItem.FormatCount(TotalVideos)} 个视频"
                    : $"搜索「{_appliedKeyword}」";
            return TotalVideos > 0
                ? $"投稿 · 共 {VideoItem.FormatCount(TotalVideos)} 个视频"
                : "投稿";
        }
    }

    // ---------------- 排序(2026-11-28, issue #131) ----------------
    // 用户要求「UP 主主页能按播放量排序」。实现在于把 order 参数透传给
    // /x/space/wbi/arc/search(实测 click/stow 都有效), 见 ApiClient.Space.cs 的说明。
    //
    // ★ 为什么必须走服务端而不是本地排: 投稿是**分页**的(一次 30 条), 本地排序只能排到
    //   当前页, 翻到第 2 页顺序就崩了 —— 卡片墙也是零虚拟化的, 没法"全量拉下来再排"。
    // ★ ★ 降级路径是个例外: /x/series/recArchivesByKeywords 没有 order 参数, 只能对
    //   当前页做本地兜底排序(见 Helpers/SpaceVideoSort.LocalSort), 并在界面上说明
    //   "仅当前页"。降级时"最多收藏"会退化成按播放量排 —— 那个接口不下发收藏数。

    private Helpers.SpaceVideoOrder _sortOrder = Helpers.SpaceVideoOrder.Latest;

    /// <summary>当前排序方式。切换后回到第 1 页重查(服务端排序必须重拉)。</summary>
    public Helpers.SpaceVideoOrder SortOrder
    {
        get => _sortOrder;
        private set
        {
            if (_sortOrder == value) return;
            _sortOrder = value;
            OnPropertyChanged(nameof(SortOrder));
        }
    }

    /// <summary>
    /// 这一页是不是**降级排序**(服务端没按 order 返回, 只对当前页本地排了)。
    /// 空串 = 不提示; 非空 = 界面上显示这行小字。
    /// </summary>
    private string _sortFallbackNotice = "";

    public string SortFallbackNotice
    {
        get => _sortFallbackNotice;
        private set
        {
            if (!SetProperty(ref _sortFallbackNotice, value)) return;
            OnPropertyChanged(nameof(ShowSortFallbackNotice));
        }
    }

    public bool ShowSortFallbackNotice => _sortFallbackNotice.Length > 0;

    /// <summary>
    /// 切换投稿排序(2026-11-28, issue #131)。
    /// ★ 必须回第 1 页重查: 服务端排序是"整库"语义, 停在第 3 页只换 order 拿到的
    ///   是"新顺序的第 3 页", 用户会觉得"点了没反应"(眼前还是同一批)。
    /// ★ 排序值本身**不持久化**: 它是"这次看这个 UP 时想怎么看"的临时选择,
    ///   不像倍速档位那样是跨视频的长期偏好; 重新进页面回到默认的「最新发布」。
    /// </summary>
    public async Task SetSortAsync(Helpers.SpaceVideoOrder order)
    {
        if (_sortOrder == order) return;
        SortOrder = order;
        CurrentPage = 1;
        await LoadPageAsync(1);
        ScrollToTopRequested?.Invoke();
    }

    // ---------------- Tab 切换 ----------------
    public SpaceTab CurrentTab => _tab;

    public bool IsVideosTab => _tab == SpaceTab.Videos;
    public bool IsImagesTab => _tab == SpaceTab.Images;
    public bool IsArticlesTab => _tab == SpaceTab.Articles;
    public bool IsCollectionsTab => _tab == SpaceTab.Collections;

    /// <summary>
    /// 搜索框占位文案(跟着当前 Tab 走)。
    /// ★ 2026-11-28: 搜索框从 Tab 行移到各 Tab 的内容标题旁, 投稿与图文各有一个实例,
    ///   但**共用同一个 SearchText**, 所以文案仍按当前 Tab 切换。
    /// </summary>
    public string SearchPlaceholder => _tab switch
    {
        SpaceTab.Images => "搜索 TA 的图文",
        SpaceTab.Articles => "搜索 TA 的专栏",
        _ => "搜索 TA 的视频"
    };

    /// <summary>
    /// 这一组「搜索 + 排序」入口是否显示。
    ///
    /// ★ 2026-11-28(用户要求"四个功能按钮与投稿/图文 Tab 齐平"): 这组从内容区
    ///   搬回 Tab 行右侧, 于是又需要按 Tab 决定显隐 —— 合集和系列不支持搜索也不支持排序,
    ///   留在那儿会是一排点了没反应的按钮。
    /// </summary>
    /// ★ 2026-12-12: 专栏 Tab 也不给 —— <c>/x/space/article</c> 没有 keyword 参数,
    ///   而专栏是**按页**拉取的, 本地筛选只能筛到当前这一页, 给出的结果会骗人。
    public bool ShowTabTools => IsVideosTab || IsImagesTab;

    /// <summary>排序 chip 只对投稿有意义(图文 Tab 没有服务端排序), 单独给个开关。</summary>
    public bool ShowSortChips => IsVideosTab;

    /// <summary>切 Tab: 三个派生布尔量一起通知, 界面不会出现"两个 Tab 同时亮"的中间态。</summary>
    private void SetTab(SpaceTab tab)
    {
        if (_tab == tab) return;
        _tab = tab;
        OnPropertyChanged(nameof(CurrentTab));
        OnPropertyChanged(nameof(IsVideosTab));
        OnPropertyChanged(nameof(IsImagesTab));
        OnPropertyChanged(nameof(IsArticlesTab));
        OnPropertyChanged(nameof(IsCollectionsTab));
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(ShowTabTools));
        OnPropertyChanged(nameof(ShowSortChips));
    }

    public bool ImagesLoading
    {
        get => _imagesLoading;
        private set
        {
            if (!SetProperty(ref _imagesLoading, value)) return;
            OnPropertyChanged(nameof(ShowImageSearchEmpty));
            OnPropertyChanged(nameof(ShowImagesSkeleton));
        }
    }

    public bool ImagesLoadingMore
    {
        get => _imagesLoadingMore;
        private set => SetProperty(ref _imagesLoadingMore, value);
    }

    public bool ImagesHasMore
    {
        get => _imagesHasMore;
        private set => SetProperty(ref _imagesHasMore, value);
    }

    public string ImagesError
    {
        get => _imagesError;
        private set
        {
            if (!SetProperty(ref _imagesError, value)) return;
            OnPropertyChanged(nameof(ShowImagesErrorOverlay));
            OnPropertyChanged(nameof(ShowImageSearchEmpty));
        }
    }

    /// <summary>只有列表为空时才用整块错误/空态提示盖住列表, 加载更多失败不影响已加载内容。</summary>
    public bool ShowImagesErrorOverlay => ImagesError.Length > 0 && ImageDynamics.Count == 0;

    public string ImageSummary
    {
        get
        {
            if (HasSearch)
                return $"图文 · 搜索「{_searchText.Trim()}」· 命中 {MatchedImageCount()} 条";
            return ImageDynamics.Count > 0
                ? $"图文 · 已加载 {ImageDynamics.Count} 条"
                : "图文";
        }
    }

    /// <summary>
    /// 图文搜索一条都没命中(且没在加载、也没被错误浮层盖住)。
    /// ★ 文案与页面里的「继续查找」按钮配套: 动态接口不支持关键词, 只能顺着游标
    ///   继续往后翻, 翻完了就真的没有了 —— 这一点必须让用户看得见。
    /// </summary>
    public bool ShowImageSearchEmpty =>
        HasSearch && !ImagesLoading && MatchedImageCount() == 0 && !ShowImagesErrorOverlay;

    /// <summary>已加载图文里命中当前搜索词的条数(不受全局屏蔽影响, 只是给标题/空态用)。</summary>
    private int MatchedImageCount()
    {
        if (_searchTerms.Length == 0) return ImageDynamics.Count;
        var count = 0;
        foreach (var item in ImageDynamics)
            if (FeedSearchPolicy.Matches(item, _searchTerms))
                count++;
        return count;
    }

    /// <summary>传给 FilterService.Attach 的额外条件(和全局屏蔽取"与")。</summary>
    public bool MatchesImageSearch(object? item) => FeedSearchPolicy.Matches(item, _searchTerms);

    // ---------------- 合集和系列 Tab ----------------
    public ObservableCollection<SpaceCollectionItem> Collections { get; } = new();

    public bool CollectionsLoading
    {
        get => _collectionsLoading;
        private set
        {
            if (!SetProperty(ref _collectionsLoading, value)) return;
            OnPropertyChanged(nameof(ShowCollectionsSkeleton));
        }
    }

    public string CollectionsError
    {
        get => _collectionsError;
        private set
        {
            if (!SetProperty(ref _collectionsError, value)) return;
            OnPropertyChanged(nameof(ShowCollectionsErrorOverlay));
        }
    }

    /// <summary>只有列表为空时才用整块错误/空态提示盖住列表, 刷新失败不影响已经显示的内容。</summary>
    public bool ShowCollectionsErrorOverlay => CollectionsError.Length > 0 && Collections.Count == 0;

    public string CollectionsSummary
    {
        get
        {
            var total = _collectionsTotal > 0 ? _collectionsTotal : Collections.Count;
            return total > 0
                ? $"合集和系列 · 共 {VideoItem.FormatCount(total)} 个"
                : "合集和系列";
        }
    }

    // ---------------- 简介展开 ----------------
    private bool _signExpanded;

    /// <summary>简介是否展开(默认两行, 点「展开简介」展开全部)</summary>
    public bool IsSignExpanded
    {
        get => _signExpanded;
        private set
        {
            if (!SetProperty(ref _signExpanded, value)) return;
            OnPropertyChanged(nameof(SignDetailText));
            OnPropertyChanged(nameof(SignDetailTip));
        }
    }

    /// <summary>简介是否长到需要「展开简介」(短签名不显示这个入口)</summary>
    public bool CanExpandSign => Sign.Length > 40;

    /// <summary>折叠入口的文案(2026-11-28 与播放器简介统一为同一套说法)</summary>
    public string SignDetailText => IsSignExpanded ? "收起简介" : "展开简介";

    /// <summary>折叠入口的悬停提示(与播放器 ApplyDescFoldText 保持一致)</summary>
    public string SignDetailTip => IsSignExpanded ? "收起简介" : "展开完整简介";

    // ---------------- 页内搜索 ----------------

    /// <summary>
    /// 搜索框文本(双向)。输入后 260ms 防抖再真正查/筛, 避免每敲一个字打一次接口。
    /// ★ 词条在 setter 里立刻拆好: 图文筛选谓词读的就是它; 视图刷新放在防抖之后。
    /// </summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value)) return;
            _searchTerms = FilterKeywords.Split(value);
            QueueSearchApply();
        }
    }

    /// <summary>当前是否有搜索词(标题/空态文案用)。</summary>
    public bool HasSearch => _searchTerms.Length > 0;

    private void QueueSearchApply()
    {
        _searchDebounce ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(260),
        };
        _searchDebounce.Tick -= OnSearchDebounceTick;
        _searchDebounce.Tick += OnSearchDebounceTick;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnSearchDebounceTick(object? sender, EventArgs e)
    {
        _searchDebounce?.Stop();
        _ = ApplySearchAsync();
    }

    /// <summary>
    /// 把搜索框里的词应用到当前 Tab。
    /// ★ 投稿走服务端: 关键词变了就回第 1 页重查(直接调 LoadPageAsync ——
    ///   GoToPageAsync 在"目标页 == 当前页"时会提前返回, 同一个词改一个字就查不动)。
    /// ★ 图文只能本地筛: 刷新默认视图让 FilterService 的谓词重新跑一遍, 再通知页面补页。
    /// </summary>
    private async Task ApplySearchAsync()
    {
        if (_mid <= 0) return;
        if (IsCollectionsTab || IsArticlesTab) return;

        if (IsImagesTab)
        {
            RefreshImageSearchView();
            return;
        }

        var keyword = _searchText.Trim();
        if (keyword == _appliedKeyword) return;

        _appliedKeyword = keyword;
        OnPropertyChanged(nameof(PageSummary));
        CurrentPage = 1;
        await LoadPageAsync(1);
        ScrollToTopRequested?.Invoke();
    }

    /// <summary>把当前词条应用到图文列表: 刷新视图、重算标题/空态、让页面继续自动补页。</summary>
    private void RefreshImageSearchView()
    {
        var view = CollectionViewSource.GetDefaultView(ImageDynamics);

        // ★ 2026-12-05: Dispatcher.Invoke → UiThread.Run(不阻塞调用方线程)。
        //   ★ 后续那几条通知**必须留在同一个动作里**: 顺序是"先刷视图、再通知属性/空态",
        //     拆到两个派发里会让"视图已刷新、界面还没通知"的状态被渲染出一帧。
        //   ★ 在 UI 线程调用时 UiThread.Run 是直调, 顺序与原来完全一致。
        UiThread.Run(() =>
        {
            view?.Refresh();

            OnPropertyChanged(nameof(HasSearch));
            OnPropertyChanged(nameof(ImageSummary));
            OnPropertyChanged(nameof(ShowImageSearchEmpty));
            // 加载失败时不要再让页面自动补页(否则会对着同一个错误连打几次接口)
            if (ImagesError.Length == 0) ImageSearchChanged?.Invoke();
        });
    }

    // ---------------- 分页公开属性 ----------------
    public int CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!SetProperty(ref _currentPage, value)) return;
            OnPropertyChanged(nameof(CanGoPrev));
            OnPropertyChanged(nameof(CanGoNext));
        }
    }

    public int TotalPages
    {
        get => _totalPages;
        private set
        {
            if (!SetProperty(ref _totalPages, value)) return;
            OnPropertyChanged(nameof(ShowPager));
            OnPropertyChanged(nameof(CanGoPrev));
            OnPropertyChanged(nameof(CanGoNext));
        }
    }

    public long TotalVideos
    {
        get => _totalVideos;
        private set
        {
            if (!SetProperty(ref _totalVideos, value)) return;
            OnPropertyChanged(nameof(PageSummary));
        }
    }

    public bool CanGoPrev => !_loadingPage && CurrentPage > 1;
    public bool CanGoNext => !_loadingPage && TotalPages > 0 && CurrentPage < TotalPages;

    /// <summary>正在翻页(页码栏显示小转圈, 并暂时禁点, 防止连点)</summary>
    public bool IsPaging => _loadingPage;

    /// <summary>页码数字是否可点(翻页在途时禁用)</summary>
    public bool CanChangePage => !_loadingPage;

    /// <summary>只有一页时页码栏没有意义, 直接收起</summary>
    public bool ShowPager => TotalPages > 1 && Videos.Count > 0;

    // ----------------- 关注状态 -----------------
    // 与播放器里同一套逻辑(PlayerWindow.RefreshFollowStateAsync):
    // 先查与该 UP 的关系, 已关注则按钮显示「已关注」、点击发送取消关注。
    // 之前这里恒发 follow=true, 已关注的用户点按钮只会得到
    // "已经关注用户, 无法重复关注"(用户 2026-10-03 报的"无法取消关注")。

    private bool _isFollowed;
    /// <summary>是否已关注该 UP 主(进入页面时查询一次, 成功操作后本地翻转)</summary>
    public bool IsFollowed
    {
        get => _isFollowed;
        private set
        {
            if (SetProperty(ref _isFollowed, value))
            {
                OnPropertyChanged(nameof(FollowLabel));
                OnPropertyChanged(nameof(IsNotFollowed));
            }
        }
    }

    /// <summary>未关注 = 显示强调色「+ 关注」; 已关注 = 切成灰色底「已关注」</summary>
    public bool IsNotFollowed => !IsFollowed;

    public string FollowLabel => IsFollowed ? "已关注" : "+ 关注";

    /// <summary>
    /// 这个空间是不是**我自己**。
    ///
    /// ★ 2026-11-18 新增(issue #90): 自己的主页不该显示「关注」按钮 ——
    ///   显示了就会渲染出「+ 关注」, 点了 B 站直接报"不能关注自己"。
    ///   所以这一页自己看自己时, 那个按钮整块隐藏。
    /// </summary>
    private bool _isSelf;

    /// <summary>当前看的这个空间是不是我自己。</summary>
    public bool IsSelf
    {
        get => _isSelf;
        private set
        {
            if (SetProperty(ref _isSelf, value))
            {
                OnPropertyChanged(nameof(ShowFollowButton));
                OnPropertyChanged(nameof(ShowMessageButton));
            }
        }
    }

    /// <summary>「关注」按钮是否该显示(看别人时显示, 看自己时隐藏)。</summary>
    public bool ShowFollowButton => !IsSelf;

    /// <summary>「私信」按钮是否该显示(与关注按钮一致: 看自己时隐藏 —— 不能给自己发私信)。</summary>
    public bool ShowMessageButton => !IsSelf;

    /// <summary>
    /// 取当前登录用户的 mid。
    ///
    /// ★ 优先读 Cookie 里的 DedeUserID —— 那是**本地**字段, 不需要网络往返。
    ///   拿不到(极少数会话没带这个 Cookie)才去问一次 nav。
    /// </summary>
    private static async Task<long> GetSelfMidAsync()
    {
        if (long.TryParse(Svc.Session.Current.DedeUserID, out var cached) && cached > 0)
            return cached;
        var (_, _, me) = await Svc.Api.GetUserStateAsync();
        return me?.Mid ?? 0;
    }

    public ICommand ToggleFollowCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand GoToPageCommand { get; }
    public ICommand PrevPageCommand { get; }
    public ICommand NextPageCommand { get; }
    public ICommand ToggleSignCommand { get; }
    public ICommand ShowVideosTabCommand { get; }
    public ICommand ShowImagesTabCommand { get; }
    public ICommand ShowArticlesTabCommand { get; }
    public ICommand ShowCollectionsTabCommand { get; }
    public ICommand ArticlesGoToPageCommand { get; }
    public ICommand ArticlesPrevPageCommand { get; }
    public ICommand ArticlesNextPageCommand { get; }
    public ICommand LoadMoreImagesCommand { get; }

    public UserSpaceViewModel()
    {
        // 骨架屏(2026-12-13): 四个列表的增删都要重算各自的 ShowXxxSkeleton
        Videos.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowVideoSkeleton));
        ImageDynamics.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowImagesSkeleton));
        Articles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowArticlesSkeleton));
        Collections.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowCollectionsSkeleton));

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        PrevPageCommand = new AsyncRelayCommand(() => GoToPageAsync(CurrentPage - 1));
        NextPageCommand = new AsyncRelayCommand(() => GoToPageAsync(CurrentPage + 1));
        GoToPageCommand = new RelayCommand(p =>
        {
            var page = p switch
            {
                int i => i,
                string s when int.TryParse(s, out var n) => n,
                _ => 0
            };
            if (page > 0) _ = GoToPageAsync(page);
        });
        ToggleFollowCommand = new AsyncRelayCommand(ToggleFollowAsync);
        ToggleSignCommand = new RelayCommand(() => IsSignExpanded = !IsSignExpanded);
        ShowVideosTabCommand = new RelayCommand(ShowVideosTab);
        ShowImagesTabCommand = new AsyncRelayCommand(ShowImagesTabAsync);
        ShowArticlesTabCommand = new AsyncRelayCommand(ShowArticlesTabAsync);
        ShowCollectionsTabCommand = new AsyncRelayCommand(ShowCollectionsTabAsync);
        ArticlesPrevPageCommand = new AsyncRelayCommand(() => LoadArticlesPageCoreAsync(_articlesPage - 1));
        ArticlesNextPageCommand = new AsyncRelayCommand(() => LoadArticlesPageCoreAsync(_articlesPage + 1));
        ArticlesGoToPageCommand = new RelayCommand(p =>
        {
            var page = p switch
            {
                int i => i,
                string s2 when int.TryParse(s2, out var n) => n,
                _ => 0
            };
            if (page > 0) _ = LoadArticlesPageCoreAsync(page);
        });
        LoadMoreImagesCommand = new AsyncRelayCommand(LoadMoreImagesAsync);
    }

    /// <summary>切到「投稿」Tab(视频列表已有, 不重新加载)。</summary>
    public void ShowVideosTab()
    {
        SetTab(SpaceTab.Videos);
        // ★ 在图文 Tab 上输入的关键词只做了本地筛选, 不会更新 _appliedKeyword;
        //   切回投稿时需要补一次服务端查询, 否则标题/列表还是切换前的样子。
        if (_searchText.Trim() != _appliedKeyword) _ = ApplySearchAsync();
    }

    /// <summary>切到「图文」Tab: 首次进入才拉数据</summary>
    public async Task ShowImagesTabAsync()
    {
        SetTab(SpaceTab.Images);
        if (!_imagesLoaded)
        {
            _imagesLoaded = true;
            await LoadImagesPageAsync(reset: true);
            if (ImageDynamics.Count == 0 && ImagesError.Length > 0) _imagesLoaded = false;
        }
        // 图文搜索是本地筛选: 切进来时按当前关键词重新过滤, 并让页面继续自动补页
        if (HasSearch && ImagesError.Length == 0) RefreshImageSearchView();
    }

    /// <summary>
    /// 切到「专栏」Tab: 首次进入才拉第 1 页。
    /// ★ 与投稿/图文一样是"懒加载": 绝大多数用户只看投稿, 不该为此多打一次接口。
    /// </summary>
    public async Task ShowArticlesTabAsync()
    {
        SetTab(SpaceTab.Articles);
        if (!_articlesLoaded)
        {
            _articlesLoaded = true;
            await LoadArticlesPageAsync(1);
            if (Articles.Count == 0 && ArticlesError.Length > 0) _articlesLoaded = false;
        }
    }

    public Task LoadArticlesPageAsync(int page) => LoadArticlesPageCoreAsync(page);

    private async Task LoadArticlesPageCoreAsync(int page)
    {
        if (_mid <= 0) return;
        if (page < 1) page = 1;
        if (_articlesTotalPages > 0 && page > _articlesTotalPages) page = _articlesTotalPages;

        var gen = ++_articlesGen;
        ArticlesLoading = true;
        ArticlesError = "";
        try
        {
            var (ok, err, items, total) = await Svc.Api.GetSpaceArticlesAsync(_mid, page, ArticlePageSize);
            if (gen != _articlesGen) return;
            if (!ok || items == null)
            {
                ArticlesError = err ?? "专栏加载失败";
                return;
            }

            Articles.Clear();
            foreach (var it in items) Articles.Add(it);
            _articlesPage = page;
            _articlesTotal = total;
            // ★ total 是权威总数; 拿不到时按"本页是否满页"推断, 不显示假的末页号
            _articlesTotalPages = total > 0
                ? (int)Math.Ceiling(total / (double)ArticlePageSize)
                : (items.Count >= ArticlePageSize ? page + 1 : page);
            if (Articles.Count == 0 && ArticlesError.Length == 0)
                ArticlesError = "该 UP 主还没有发布过专栏";
        }
        catch (Exception ex)
        {
            if (gen == _articlesGen) ArticlesError = ex.Message;
        }
        finally
        {
            if (gen == _articlesGen)
            {
                ArticlesLoading = false;
                OnPropertyChanged(nameof(ArticlesSummary));
                OnPropertyChanged(nameof(ArticlesCurrentPage));
                OnPropertyChanged(nameof(ArticlesTotalPages));
                OnPropertyChanged(nameof(ArticlesCanGoPrev));
                OnPropertyChanged(nameof(ArticlesCanGoNext));
                OnPropertyChanged(nameof(ArticlesShowPager));
                OnPropertyChanged(nameof(ArticlesPaging));
                RecalcArticlesPages();
            }
        }
    }

    /// <summary>专栏每页条数(接口上限就是 30)。</summary>
    private const int ArticlePageSize = 30;

    /// <summary>专栏 Tab 的页码条目(与投稿的 PageItems 分开, 两个 Tab 各自一套)。</summary>
    public ObservableCollection<PageItem> ArticlePageItems { get; } = new();

    public bool ArticlesLoading
    {
        get => _articlesLoading;
        private set
        {
            if (!SetProperty(ref _articlesLoading, value)) return;
            OnPropertyChanged(nameof(ShowArticlesSkeleton));
        }
    }

    public string ArticlesError
    {
        get => _articlesError;
        private set
        {
            if (!SetProperty(ref _articlesError, value)) return;
            OnPropertyChanged(nameof(ShowArticlesErrorOverlay));
        }
    }

    public bool ShowArticlesErrorOverlay => _articlesError.Length > 0 && Articles.Count == 0;

    public int ArticlesCurrentPage => _articlesPage;
    public int ArticlesTotalPages => _articlesTotalPages;
    public bool ArticlesCanGoPrev => !_articlesLoading && _articlesPage > 1;
    public bool ArticlesCanGoNext => !_articlesLoading && _articlesTotalPages > 0 && _articlesPage < _articlesTotalPages;
    public bool ArticlesPaging => _articlesLoading;
    public bool ArticlesShowPager => _articlesTotalPages > 1 && Articles.Count > 0;

    public string ArticlesSummary => _articlesTotal > 0
        ? $"专栏 · 共 {VideoItem.FormatCount(_articlesTotal)} 篇"
        : "专栏";

    /// <summary>重算专栏页码条目(与投稿同一套窗口算法, 见 <see cref="RecalcPages"/>)</summary>
    private void RecalcArticlesPages()
    {
        ArticlePageItems.Clear();
        if (_articlesTotalPages <= 1) return;
        foreach (var p in PageBar.Build(_articlesPage, _articlesTotalPages))
        {
            ArticlePageItems.Add(p == PageBar.Ellipsis
                ? new PageItem { IsEllipsis = true, Display = "…" }
                : new PageItem { Page = p, Display = p.ToString(), IsCurrent = p == _articlesPage });
        }
    }

    /// <summary>切到「合集和系列」Tab: 首次进入才拉数据</summary>
    public async Task ShowCollectionsTabAsync()
    {
        SetTab(SpaceTab.Collections);
        if (_collectionsLoaded) return;
        _collectionsLoaded = true;
        await LoadCollectionsAsync();
        if (Collections.Count == 0 && CollectionsError.Length > 0) _collectionsLoaded = false;
    }

    public Task LoadMoreImagesAsync() => LoadImagesPageAsync(reset: false);

    /// <summary>
    /// 一次「加载更多」最多翻几页、目标补多少条图文。
    /// ★ 2026-11-14 用户报"每次只加载几条, 要一直点加载更多":
    ///   服务端一页 20 条里往往只有 1~3 条图文(其余是视频投稿), 只翻 3 页就停 ⇒ 一次只进几条。
    ///   现在按"目标条数"扫: 一直往后翻, 直到凑够 <see cref="TargetImagesPerLoad"/> 条
    ///   或翻满 <see cref="MaxScanPagesPerLoad"/> 页或没有更多为止。
    /// </summary>
    private const int TargetImagesPerLoad = 12;
    private const int MaxScanPagesPerLoad = 8;

    /// <summary>
    /// 拉一页 UP 主动态, 只挑图文/专栏进 ImageDynamics。
    /// ★ 服务端一页可能全是视频动态(投稿), 所以这里按"凑够目标条数"连续翻页。
    /// ★ 2026-11-28: 专栏也归到「图文」Tab —— 判据收敛在 <see cref="SpaceImagesPolicy.Accepts"/>。
    /// </summary>
    private async Task LoadImagesPageAsync(bool reset)
    {
        if (_mid <= 0) return;
        if (reset)
        {
            _imagesGen++;
            _imagesOffset = null;
            _imagesHasMore = true;
            ImagesError = "";
            ImageDynamics.Clear();
            ImagesLoading = true;
            OnPropertyChanged(nameof(ImageSummary));
            OnPropertyChanged(nameof(ShowImagesErrorOverlay));
        }
        else
        {
            if (ImagesLoadingMore || !ImagesHasMore) return;
            ImagesLoadingMore = true;
        }

        var gen = _imagesGen;
        var scanned = 0;
        var added = 0;
        try
        {
            while (_imagesHasMore && scanned < MaxScanPagesPerLoad && added < TargetImagesPerLoad)
            {
                var (ok, err, items, next, hasMore) = await Svc.Api.GetSpaceDynamicsAsync(_mid, _imagesOffset);
                if (gen != _imagesGen) return;
                if (!ok)
                {
                    ImagesError = err ?? "图文动态加载失败";
                    break;
                }

                scanned++;
                var seen = new HashSet<string>(ImageDynamics.Select(x => x.Id));
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        if (!SpaceImagesPolicy.Accepts(it)) continue;
                        if (string.IsNullOrEmpty(it.Id) || !seen.Add(it.Id)) continue;
                        ImageDynamics.Add(it);
                        added++;
                    }
                }

                var advanced = !string.IsNullOrEmpty(next) && next != _imagesOffset;
                _imagesOffset = next;
                _imagesHasMore = hasMore && advanced;
                if (!_imagesHasMore) break;
                // 还没凑够目标条数: 继续翻下一页(这一页可能全是视频动态)
            }

            if (added == 0 && ImageDynamics.Count == 0 && ImagesError.Length == 0)
                ImagesError = "该 UP 主暂时没有图文或专栏动态";
            OnPropertyChanged(nameof(ImageSummary));
            OnPropertyChanged(nameof(ShowImagesErrorOverlay));
            OnPropertyChanged(nameof(ShowImageSearchEmpty));
        }
        catch (Exception ex)
        {
            if (gen == _imagesGen) ImagesError = ex.Message;
        }
        finally
        {
            if (gen == _imagesGen)
            {
                ImagesLoading = false;
                ImagesLoadingMore = false;
            }
        }
    }

    /// <summary>
    /// 拉取「合集和系列」列表。
    ///
    /// ★ 接口把合集与系列**分成两个数组**, 但 page.total 是两类合并后的总数,
    ///   所以这里按"已取条数 &lt; total"连续翻页, 直到取满或某页没有新增。
    ///   上限 10 页 / 约 400 条: 合集通常远小于这个量级, 不值得再给这个 Tab 做一套页码栏。
    /// ★ 合并后按更新时间倒序 —— 接口自己分两个数组下发, 不保证合并顺序。
    /// </summary>
    private const int CollectionsPageSize = 20;
    private const int CollectionsMaxPages = 10;

    private async Task LoadCollectionsAsync()
    {
        if (_mid <= 0) return;
        var gen = ++_collectionsGen;
        CollectionsError = "";
        _collectionsTotal = 0;
        CollectionsLoading = true;
        Collections.Clear();
        OnPropertyChanged(nameof(CollectionsSummary));
        OnPropertyChanged(nameof(ShowCollectionsErrorOverlay));
        try
        {
            var all = new List<SpaceCollectionItem>();
            var seen = new HashSet<(SpaceCollectionKind Kind, long Id)>();
            for (var page = 1; page <= CollectionsMaxPages; page++)
            {
                var (ok, err, items, total) = await Svc.Api.GetSpaceCollectionsAsync(_mid, page, CollectionsPageSize);
                if (gen != _collectionsGen) return;
                if (!ok)
                {
                    if (all.Count == 0) CollectionsError = err ?? "合集和系列加载失败";
                    break;
                }
                if (total > 0) _collectionsTotal = total;

                var added = 0;
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        if (it.Id <= 0) continue;
                        if (!seen.Add((it.Kind, it.Id))) continue;
                        all.Add(it);
                        added++;
                    }
                }

                // 这一页没有新增: 到底了(或服务端在重复给同一批)
                if (added == 0) break;
                if (_collectionsTotal > 0 && all.Count >= _collectionsTotal) break;
            }

            all.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
            Collections.Clear();
            foreach (var it in all) Collections.Add(it);

            if (Collections.Count == 0 && CollectionsError.Length == 0)
                CollectionsError = "该 UP 主暂时没有合集或系列";
        }
        catch (Exception ex)
        {
            if (gen == _collectionsGen) CollectionsError = ex.Message;
        }
        finally
        {
            if (gen == _collectionsGen)
            {
                CollectionsLoading = false;
                OnPropertyChanged(nameof(CollectionsSummary));
                OnPropertyChanged(nameof(ShowCollectionsErrorOverlay));
            }
        }
    }

    public async Task InitAsync(long mid)
    {
        Mid = mid;
        if (string.IsNullOrEmpty(Name)) await RefreshAsync();
    }

    /// <summary>
    /// 是否正在初始化/刷新。
    ///
    /// 这个页面有两条初始化路径: 构造函数里直接 InitAsync 一次, Loaded 里又 InitAsync 一次。
    /// 构造那次还没等到接口返回(Name 仍为空), Loaded 就又满足 `Name 为空` 的条件,
    /// 于是并发发出**两套**"资料 + 投稿"请求; 而 _page 被自增两次 ——
    /// 第二个请求直接落到第 2 页, 用户第一次打开 UP 主页会看不到最新投稿。
    /// 用哨兵挡住重复的那次。
    /// </summary>
    private bool _initializing;

    public async Task RefreshAsync()
    {
        if (_mid <= 0) return;
        if (_initializing) return;
        _initializing = true;
        // 只有首次(无内容)才显示居中大菊花, 已有内容时静默刷新
        var firstLoad = Videos.Count == 0 && string.IsNullOrEmpty(Name);
        if (firstLoad) Loading = true;
        Error = "";
        try
        {
            // 信息与列表并行加载, 互不阻塞; 关注状态顺带查一次(未登录静默跳过)
            var infoTask = Svc.Api.GetSpaceInfoAsync(_mid);
            var videosTask = LoadPageAsync(1);
            _ = RefreshFollowStateAsync();
            // ★ 2026-11-18: 判定"这是不是我自己的空间" —— 是自己的话隐藏「关注」按钮
            //   (显示了就会渲染出「+ 关注」, 点了 B 站报"不能关注自己")。
            //   与其它请求并行, 不占关键路径。
            _ = RefreshIsSelfAsync();
            var (infoOk, _, info) = await infoTask;
            await videosTask;

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (infoOk && info != null)
                {
                    Name = info.Name;
                    Face = info.Face;
                    Sign = string.IsNullOrEmpty(info.Sign) ? "这个 UP 主很懒, 什么都没写~" : info.Sign;
                    Level = info.Level;
                    Follower = info.Follower;
                    Following = info.Following;
                    VideoCount = info.VideoCount;
                    LikeCount = info.LikeCount;
                    VipLabel = info.VipLabel;
                    VipColor = info.VipColor;
                    OnPropertyChanged(nameof(Face));
                    // ★ 降级路径(arc/search 被风控)拿不到 page.count, 用名片里的投稿数补总页数;
                    //   不补的话页码栏要么不出现, 要么只能显示"下一页"却不知道共几页。
                    //   ★★ 只补 TotalVideos 是不够的: TotalPages 是在 LoadPageAsync 里按
                    //     "本页是否满 30 条"猜的(降级接口会按 17/22 这种零头分页), 不重算
                    //     会一直停在 1~2 页 —— 页数够多的 UP 就永远看不到页码栏。
                    // ★ 搜索时不能补: page.count 是命中数, VideoCount 是全部投稿数,
                    //   补进去会让页码栏凭空多出几十页。
                    if (TotalVideos <= 0 && VideoCount > 0 && _appliedKeyword.Length == 0)
                    {
                        TotalVideos = VideoCount;
                        TotalPages = Math.Max(1, (int)Math.Ceiling(VideoCount / (double)PageSize));
                        if (CurrentPage > TotalPages) CurrentPage = TotalPages;
                        RecalcPages(CurrentPage);
                        OnPropertyChanged(nameof(ShowPager));
                    }
                }
            });
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            _initializing = false;
            Loading = false;
        }

        // 在「图文」/「合集和系列」Tab 上按 F5: 对应列表也要跟着刷新,
        // 否则刷新后看到的还是旧内容
        if (IsImagesTab)
        {
            _imagesLoaded = true;
            await LoadImagesPageAsync(reset: true);
            if (HasSearch && ImagesError.Length == 0) RefreshImageSearchView();
        }
        else
        {
            _imagesLoaded = false;
        }

        if (IsArticlesTab)
        {
            _articlesLoaded = true;
            await LoadArticlesPageCoreAsync(_articlesPage > 0 ? _articlesPage : 1);
        }
        else
        {
            _articlesLoaded = false;
        }

        if (IsCollectionsTab)
        {
            _collectionsLoaded = true;
            await LoadCollectionsAsync();
        }
        else
        {
            _collectionsLoaded = false;
        }
    }

    /// <summary>
    /// 加载指定页并替换当前列表。
    /// ★ 用代次(_loadGen)丢弃过期响应: 用户快速点 1→2→3 时, 如果 1 的响应最后才回来,
    ///   列表会被错误地盖回第 1 页的内容, 而页码栏显示的却是 3。
    /// </summary>
    private async Task LoadPageAsync(int page)
    {
        if (_mid <= 0) return;
        if (page < 1) page = 1;
        if (TotalPages > 0 && page > TotalPages) page = TotalPages;

        var gen = ++_loadGen;
        var keyword = _appliedKeyword;
        var order = _sortOrder;
        _loadingPage = true;
        OnPropertyChanged(nameof(CanGoPrev));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(IsPaging));
        OnPropertyChanged(nameof(CanChangePage));
        try
        {
            var (ok, err, items, total, usedFallback) =
                await Svc.Api.GetSpaceVideosAsync(_mid, page, PageSize, keyword, order);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen != _loadGen) return;
                if (items == null)
                {
                    Error = err ?? "加载失败";
                    return;
                }

                // ★ 2026-11-28(issue #131): 降级接口没有 order 参数, 服务端顺序不可信 ——
                //   对**当前页**本地兜底排序, 并如实告诉用户"只排了这一页"。
                //   主路径(usedFallback=false)绝不本地排: 那会把服务端的整库顺序打乱成页内顺序。
                // ★ 默认的「最新发布」不弹提示: 用户没主动选排序, 却冒出一句"接口受限"
                //   只会让人以为哪里坏了。降级接口自己的顺序本来也接近发布时间。
                if (usedFallback)
                {
                    Helpers.SpaceVideoSort.LocalSort(items, order);
                    SortFallbackNotice = order == Helpers.SpaceVideoOrder.Latest
                        ? ""
                        : Helpers.SpaceVideoSort.IsApproximateInFallback(order)
                            ? "接口受限: 仅对当前页排序(收藏数不可用, 暂按播放量排列)"
                            : "接口受限: 仅对当前页排序";
                }
                else SortFallbackNotice = "";

                Videos.Clear();
                foreach (var it in items) Videos.Add(it);
                CurrentPage = page;

                // 总条数: 优先接口 page.count(搜索时是命中数); 降级路径(0)才用名片里的投稿数。
                // ★ 搜索态绝不能拿 VideoCount 兜底 —— 那是全部投稿数, 页码会凭空多出几十页。
                var known = total > 0 ? total : (keyword.Length > 0 ? 0 : VideoCount);
                TotalVideos = known;
                if (known > 0)
                {
                    TotalPages = (int)Math.Ceiling(known / (double)PageSize);
                }
                else
                {
                    // 两条接口都拿不到总数: 至少用"本页是否满页"推断还有没有下一页,
                    // 不要显示一个假的末页号。
                    TotalPages = items.Count >= PageSize ? page + 1 : page;
                }

                if (Videos.Count == 0)
                    Error = err ?? (keyword.Length > 0 ? "没有找到匹配的视频" : "该 UP 主暂无投稿视频");
                else Error = "";

                RecalcPages(page);
                OnPropertyChanged(nameof(ShowPager));
                if (page > 1) ScrollToTopRequested?.Invoke();
            });
        }
        catch (Exception ex)
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen == _loadGen) Error = ex.Message;
            });
        }
        finally
        {
            _loadingPage = false;
            OnPropertyChanged(nameof(CanGoPrev));
            OnPropertyChanged(nameof(CanGoNext));
            OnPropertyChanged(nameof(IsPaging));
            OnPropertyChanged(nameof(CanChangePage));
        }
    }

    private async Task GoToPageAsync(int page)
    {
        if (_loadingPage) return;
        if (page < 1 || (TotalPages > 0 && page > TotalPages)) return;
        if (page == CurrentPage && !_initializing) return;

        // ★ 先把高亮移到目标页, 让用户**立刻**看到"点到了"(2026-11-08 用户反馈
        //   "不知道点了有没有")。请求失败时再回滚到原页, 不会停在错误的高亮上。
        var previous = CurrentPage;
        CurrentPage = page;
        RecalcPages(page);

        await LoadPageAsync(page);

        if (Error.Length > 0 && CurrentPage == page && page != previous)
        {
            CurrentPage = previous;
            RecalcPages(previous);
        }
    }

    /// <summary>按当前总页数重建页码序列(0 表示省略号)</summary>
    private void RecalcPages(int current)
    {
        PageItems.Clear();
        if (TotalPages <= 1) return;
        foreach (var p in PageBar.Build(current, TotalPages))
        {
            PageItems.Add(p == PageBar.Ellipsis
                ? new PageItem { IsEllipsis = true, Display = "…" }
                : new PageItem { Page = p, Display = p.ToString(), IsCurrent = p == current });
        }
    }

    private async Task FollowAsync()
    {
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("关注需要先登录"); return; }
        if (_mid <= 0) return;
        if (IsSelf) { Svc.Toast.Show("不能关注自己"); return; }
        var (ok, err) = await Svc.Api.FollowUpAsync(_mid, true);
        Svc.Toast.Show(ok ? "已关注" : "关注失败: " + (err ?? "未知错误"));
    }

    /// <summary>查询与该 UP 的关注关系(进页面时调一次)</summary>
    public async Task RefreshFollowStateAsync()
    {
        if (_mid <= 0 || !Svc.Session.HasLogin) return;
        // ★ 看自己的主页时不必查关注关系(关注按钮本来就隐藏), 省一次请求。
        if (IsSelf) return;
        var (ok, _, followed) = await Svc.Api.GetRelationAsync(_mid);
        if (ok) IsFollowed = followed;
    }

    /// <summary>判定当前空间是不是我自己(拿自己的 mid 与本空间的 mid 比)。</summary>
    private async Task RefreshIsSelfAsync()
    {
        if (_mid <= 0) return;
        try
        {
            var selfMid = await GetSelfMidAsync();
            if (selfMid <= 0) return;
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                IsSelf = selfMid == _mid;
            });
        }
        catch
        {
            // 静默: 判定失败就当"不是自己"(按钮显示出来, 顶多是多一次无效的关注尝试)
        }
    }

    /// <summary>关注 / 取消关注(按当前状态切换)。按钮文案随 IsFollowed 变。</summary>
    private async Task ToggleFollowAsync()
    {
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("关注需要先登录"); return; }
        if (_mid <= 0) return;
        // ★ 双保险: 万一按钮因布局问题还露着(理论上已被 IsSelf 藏掉), 也不能真去关注自己。
        if (IsSelf) { Svc.Toast.Show("不能关注自己"); return; }
        var (ok, err) = await Svc.Api.FollowUpAsync(_mid, !IsFollowed);
        if (ok)
        {
            IsFollowed = !IsFollowed;
            Svc.Toast.Show(IsFollowed ? "已关注" : "已取消关注");
        }
        else
        {
            Svc.Toast.Show("操作失败: " + (err ?? "未知错误"));
        }
    }
}
