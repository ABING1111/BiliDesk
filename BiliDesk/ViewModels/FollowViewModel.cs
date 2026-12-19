using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// 「动态」页 ViewModel。
///
/// 布局是左右两栏(参考 B 站客户端动态页):
///   · 左栏 = 搜索关注的 UP + 「全部动态」入口 + 关注的 UP 主列表
///     (有未读时头像左侧显示红点、头像右下角显示条数角标);
///   · 右栏 = 当前选中对象的内容, 两档排版由 <see cref="UseCardWall"/> 切:
///       - 全部动态: 关注的所有 UP 近期的**综合动态**(视频/图文/文字/专栏/转发, feed/all 游标分页);
///       - 具体某 UP: 动态卡显示 TA 的**综合动态**(feed/space 游标分页);
///         卡片墙改走空间投稿分页, 避免把"近期动态"误当成"全部投稿"而漏卡。
///
/// 单 UP 的右栏动态卡必须走 feed/space(该 UP 自己的动态流), 不能用 arc/search:
/// 左栏"最近更新"时间来自动态流(feed/nav / feed/all, 任何类型的动态), 若右栏用投稿视频
/// 列表, 最近发的是直播/图文/转发时两边时间就对不上。feed/space 与左栏同一口径,
/// 最上面一条即 TA 最新的一条动态。
///
/// 关注 2790+ UP 的性能约束:
///   · 左栏用虚拟化 ListBox, 只生成可见行;
///   · 关注列表每页 50(接口上限), 用接口 total 判断到底, 不靠空页/offset 猜;
///   · 左栏/右栏加载状态分离, 左栏翻页不让右栏底部转圈;
///   · 搜索走 `/x/relation/followings/search`, 只返回已关注的人, 不把全部关注拉下来。
///
/// 未读红点由应用级 <see cref="DynamicNotifyService"/> 维护, 这个 VM 只负责把状态
/// 应用到左栏并排序。
/// </summary>
public class FollowViewModel : ObservableObject
{
    private bool _loading;
    private bool _loadingMore;          // 右栏动态流加载更多
    private bool _loadingMoreUsers;     // 左栏关注列表加载更多(与右栏分开, 否则两边一起转圈)
    private bool _hasMore = true;
    private bool _hasMoreUsers = true;
    private bool _loadMoreError;
    private int _emptyFeedPages;

    /// <summary>
    /// 右栏加载世代。每次 reset(true) 自增; 在途的旧请求回来时对不上就整批丢弃。
    ///
    /// 为什么需要: 翻页请求还在路上时点刷新, 刷新会清空 FeedItems 并重拉第一页;
    /// 旧翻页随后返回会把自己的条目追加到新列表上(混入上一轮内容), 还会改掉
    /// Loading/LoadingMore 状态, 导致卡片墙首尾条目对不上而触发整墙重建。
    /// </summary>
    private int _feedGeneration;
    private string _error = "";
    private string _usersLoadError = "";
    private long _selfMid;
    private int _followingPage = 1;      // 左栏 UP 列表的翻页
    private int _totalFollowings;

    public ObservableCollection<FollowUser> Users { get; } = new();

    /// <summary>左栏搜索结果(只含已关注的 UP)。非空时替代普通关注列表显示。</summary>
    public ObservableCollection<FollowUser> FollowingSearchResults { get; } = new();

    /// <summary>右栏内容(综合动态: 视频/图文/文字/专栏/转发)。切选择时整体换血。</summary>
    public ObservableCollection<DynamicItem> FeedItems { get; } = new();

    /// <summary>
    /// 卡片墙显示用的条目。CardWallPanel 不会虚拟化, 这里最多放 300 条,
    /// 防止 2790+ 关注下滑到几百条时一次生成太多卡片容器。
    ///
    /// 与 <see cref="FeedItems"/> 的同步必须是增量的: CardWallPanel 不虚拟化, 整墙 Clear
    /// 重建或一页十几张 VideoCard 同拍实例化会卡住 UI 甚至崩溃。只在整批落地后调一次,
    /// 只补缺少的条目(见 SyncWallItems)。
    ///
    /// 由 <see cref="SyncWallItems"/> 登记目标, 泵(<see cref="DrainWallAppends"/>)按帧补
    /// 2~12 张, 与首页 DeferredFill 的追加分帧同一套思路(PR #121)。卡片墙按视频发布时间
    /// 排序, 新翻一页除尾部新增外还可能有插到旧卡中间的转发视频, 泵按目标顺序一并分帧补齐。
    /// </summary>
    public ObservableCollection<VideoItem> WallItems { get; } = new();
    private const int WallItemLimit = 300;

    /// <summary>
    /// 单个 UP 的卡片墙源数据。综合动态只覆盖近期发过动态的投稿, 不能代表该 UP 的全部视频;
    /// 卡片墙因此改走空间投稿接口, 动态卡模式仍保留原来的综合动态。
    /// </summary>
    private readonly List<VideoItem> _upWallVideos = new();
    private int _upWallPage;
    private int _upWallEmptyPages;

    /// <summary>卡片墙分帧补齐的目标快照(null = 没有待补内容)。</summary>
    private List<VideoItem>? _wallAppendTarget;

    /// <summary>本帧的追加任务是否已经排上(合并同一帧里的多次请求)。</summary>
    private bool _wallAppendScheduled;

    /// <summary>当前每帧追加几张; 按帧间隔自适应(见 <see cref="DrainWallAppends"/>)。</summary>
    private int _wallAppendBatch = WallAppendBatchStart;

    /// <summary>上一次追加帧的时刻(TickCount64), 用来量上一帧实际花了多久。</summary>
    private long _wallAppendLastTick;

    /// <summary>这次追加是否把 LoadingMore 撑到了追加结束(追加完要替调用方收掉)。</summary>
    private bool _wallAppendHoldsLoadingMore;

    private const int WallAppendBatchStart = 4;
    private const int WallAppendBatchMin = 2;
    private const int WallAppendBatchMax = 12;

    private FollowUser? _selectedUp;

    /// <summary>当前选中的 UP(null = 全部动态)</summary>
    public FollowUser? SelectedUp
    {
        get => _selectedUp;
        private set
        {
            if (_selectedUp == value) return;
            _selectedUp = value;
            // 选中态是左栏列表项的高亮依据: **必须真正赋值**(IsSelected 的 setter 自带通知)。
            // 之前只调 RaiseSelectedChanged() 发通知但不改字段值 —— WPF 收到通知回头一读
            // 还是 false, 触发器永远不亮, 这就是"选中没有粉色"的根因。
            SyncSelectionHighlight();
            OnPropertyChanged(nameof(IsAllSelected));
            OnPropertyChanged(nameof(SelectionTitle));
        }
    }

    /// <summary>
    /// 把选中高亮按 mid 刷到**两套列表的每一行**。
    ///
    /// 左栏关注列表(Users)与搜索结果(FollowingSearchResults)里的同一个 UP 是各自独立
    /// new 出来的 FollowUser 实例, 选中态挂在实例上; 只给 SelectedUp 那一份赋值, 正在显示
    /// 的另一份不会亮。所以按 mid 刷显示标记, 但不改 SelectedUp 的身份: 占位行替换、排序
    /// 与右栏标题仍围绕 Users 里的那个实例。
    /// </summary>
    private void SyncSelectionHighlight()
    {
        var mid = _selectedUp?.Mid ?? 0;
        foreach (var u in Users) u.IsSelected = mid > 0 && u.Mid == mid;
        foreach (var u in FollowingSearchResults) u.IsSelected = mid > 0 && u.Mid == mid;
    }

    /// <summary>是否选中了「全部动态」(左栏入口的高亮依据)</summary>
    public bool IsAllSelected => SelectedUp == null;

    /// <summary>右栏标题: 说明当前在看谁的内容</summary>
    public string SelectionTitle => SelectedUp == null ? "全部动态" : SelectedUp.Name + " 的动态";

    /// <summary>整页加载状态。变化时必须连带通知 ShowFullLoading —— 它是计算属性
    /// (Loading && FeedItems.Count==0), 不手动 raise 绑定就不会刷新, 遮罩不出现。</summary>
    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            RaiseFeedVisibilityChanged();
        }
    }

    /// <summary>
    /// 整页加载遮罩只在"右栏还没有任何内容"时显示。
    /// 切 UP / 回全部动态时右栏换血, 若还整页盖 spinner 会闪烁 —— 那种情况
    /// 让旧内容留着、右栏自己呈现加载状态更稳。
    /// </summary>
    public bool ShowFullLoading =>
        SkeletonPolicy.ShouldCoverPage(Loading, _hasLoadedOnceFeed, CurrentContentCount);

    /// <summary>
    /// 整页骨架: 与 <see cref="ShowFullLoading"/> 同一判据。
    ///
    /// 不直接用 ShouldShow(Loading, FeedItems.Count): 右栏有三种排版(动态流 / UP 主视频墙 /
    /// 默认推荐), 实际喂给界面的集合随选中项而变(见 CurrentContentCount), 只盯 FeedItems
    /// 会在选中某个 UP 主时误判为空, 把骨架盖在一屏已加载的卡片上。
    /// </summary>
    public bool ShowSkeleton => ShowFullLoading;

    /// <summary>
    /// 首屏是否已经成功加载过一轮内容。
    ///
    /// 为什么需要: 切选择的 reset 分支会先清空集合再发请求(不留上一个 UP 的内容是刻意需求),
    /// 只按"Loading 且当前内容为 0"判断会让每次点 UP 主都整页骨架铺满、接口回来再整块重画。
    /// 只有首屏(一次都没加载完)才允许整页遮住, 之后的"空"只是正在换内容, 由内容区的局部
    /// 骨架(<see cref="ShowFeedSwitching"/>)表达, 页面框架全程不消失。
    /// 置位时机见 MarkFeedLoadedOnce(): 必须在 Loading=false 之前, 否则会多闪一次。
    /// </summary>
    private bool _hasLoadedOnceFeed;

    /// <summary>
    /// 右栏内容区的局部骨架: 已经首屏加载过, 但现在又空了(正在换 UP / 换排版 / 刷新)。
    /// 与 <see cref="ShowSkeleton"/> 互斥 —— 两者不会同时为真。
    /// </summary>
    public bool ShowFeedSwitching => Loading && _hasLoadedOnceFeed && CurrentContentCount == 0;

    /// <summary>右栏局部骨架的版式: 卡片墙铺视频卡, 动态卡铺专用动态卡骨架。
    /// 绑到 SkeletonHost.Kind 上, 切排版时若骨架正在显示, 控件自己会按新 Kind 重建
    /// (见 SkeletonHost.OnKindChanged), 不需要页面额外处理。
    /// 动态卡不能用通用的 SkeletonKind.ListRow(扁行 84 高 vs 高卡 300~500, 一屏数量差
    /// 五六倍, 骨架消失瞬间高度骤变), 必须用 DynamicCard(与 DynamicCard.xaml 同构, 见
    /// SkeletonDynamicCard.xaml)。</summary>
    public SkeletonKind FeedSkeletonKind => UseCardWall ? SkeletonKind.Video : SkeletonKind.DynamicCard;

    /// <summary>
    /// 把"整页/局部加载态"这四个投影一起通知。
    ///
    /// 它们全是计算属性, WPF 不会自动重算 —— <see cref="Loading"/> 的 setter 和集合的
    /// CollectionChanged 两处都要发(与 HomeViewModel.RaiseSkeletonChanged 同一套范式),
    /// 漏一处会表现为"加载完灰块还压着"或"数据到了才闪一下"。
    /// </summary>
    private void RaiseFeedVisibilityChanged()
    {
        OnPropertyChanged(nameof(ShowFullLoading));
        OnPropertyChanged(nameof(ShowSkeleton));
        OnPropertyChanged(nameof(ShowFeedSwitching));
        OnPropertyChanged(nameof(FeedSkeletonKind));
    }

    /// <summary>首屏那一轮加载已经跑完(成功或失败都算, 只要不再是"页面还没初始化")。</summary>
    private void MarkFeedLoadedOnce()
    {
        if (_hasLoadedOnceFeed) return;
        _hasLoadedOnceFeed = true;
        RaiseFeedVisibilityChanged();
    }

    /// <summary>当前排版实际使用的数据源条数(用于加载遮罩与空态, 不能只看 FeedItems)。</summary>
    private int CurrentContentCount => UseCardWall && SelectedUp != null
        ? _upWallVideos.Count
        : FeedItems.Count;

    /// <summary>右栏动态流正在加载下一页(底部转圈只绑这个)。</summary>
    public bool LoadingMore { get => _loadingMore; private set => SetProperty(ref _loadingMore, value); }

    /// <summary>左栏关注列表正在加载下一页(与右栏分开, 否则左栏翻页时右栏也转圈)。</summary>
    public bool LoadingMoreUsers
    {
        get => _loadingMoreUsers;
        private set => SetProperty(ref _loadingMoreUsers, value);
    }

    public bool HasMore
    {
        get => _hasMore;
        private set
        {
            if (!SetProperty(ref _hasMore, value)) return;
            OnPropertyChanged(nameof(ShowEndOfFeed));
        }
    }

    public bool HasMoreUsers { get => _hasMoreUsers; private set => SetProperty(ref _hasMoreUsers, value); }

    /// <summary>
    /// 「已经到底啦」是否该显示。
    ///
    /// 不能只绑 <c>HasMore</c> 取反: HasMore 一旦变成 false 就不再变, 滚上去看提示仍钉在
    /// 列表底部。"到底了"应是瞬时反馈: 滚到底时出现, 往上滚就消失, 所以额外需要
    /// "当前是否在列表底部"的状态(由滚动事件写入)。
    /// </summary>
    public bool ShowEndOfFeed => !_hasMore && _atFeedBottom;

    /// <summary>用户当前是否停在右栏列表的底部(滚动事件写入)。</summary>
    private bool _atFeedBottom;

    /// <summary>由 FollowPage 的滚动事件调用: 更新"是否在底部", 决定「已经到底啦」的显隐。</summary>
    public void SetAtFeedBottom(bool atBottom)
    {
        if (_atFeedBottom == atBottom) return;
        _atFeedBottom = atBottom;
        OnPropertyChanged(nameof(ShowEndOfFeed));
    }

    /// <summary>右栏翻页失败: 底部显示重试, 滚动不再自动重试(否则会无限转圈)。</summary>
    public bool LoadMoreError { get => _loadMoreError; private set => SetProperty(ref _loadMoreError, value); }

    /// <summary>左栏关注列表翻页失败</summary>
    public string UsersLoadError
    {
        get => _usersLoadError;
        private set
        {
            if (!SetProperty(ref _usersLoadError, value)) return;
            OnPropertyChanged(nameof(HasUsersLoadError));
        }
    }
    public bool HasUsersLoadError => UsersLoadError.Length > 0;

    public string Error { get => _error; private set => SetProperty(ref _error, value); }

    /// <summary>接口给出的关注总数(2790 这类大账号靠它判断到底, 不看空页)。</summary>
    public int TotalFollowings
    {
        get => _totalFollowings;
        private set
        {
            if (!SetProperty(ref _totalFollowings, value)) return;
            OnPropertyChanged(nameof(Count));
            OnPropertyChanged(nameof(FollowingsSummary));
        }
    }

    /// <summary>头部显示的关注数: 优先用接口 total, 还没拿到时退回已加载条数。</summary>
    public int Count => TotalFollowings > 0 ? TotalFollowings : Users.Count(u => !u.IsPlaceholder);

    /// <summary>左栏状态行: "已加载 300 / 2790"(占位行不计入已加载数)。</summary>
    public string FollowingsSummary => TotalFollowings > 0
        ? $"已加载 {Users.Count(u => !u.IsPlaceholder)} / {TotalFollowings}"
        : $"已加载 {Users.Count(u => !u.IsPlaceholder)}";

    public bool NotLoggedIn => !Svc.Session.HasLogin;

    // ------------------------------------------------------------ 搜索已关注 UP

    private string _userSearchText = "";
    private bool _userSearching;
    private string _userSearchError = "";
    private CancellationTokenSource? _userSearchCts;

    /// <summary>搜索框文本。输入即触发 300ms 防抖, 调 B 站「搜索关注明细」接口。</summary>
    public string UserSearchText
    {
        get => _userSearchText;
        set
        {
            if (!SetProperty(ref _userSearchText, value)) return;
            OnPropertyChanged(nameof(HasUserSearch));
            OnPropertyChanged(nameof(ShowUserSearchEmpty));
            StartUserSearch();
        }
    }

    public bool HasUserSearch => !string.IsNullOrWhiteSpace(UserSearchText);

    public bool UserSearching
    {
        get => _userSearching;
        private set => SetProperty(ref _userSearching, value);
    }

    public string UserSearchError
    {
        get => _userSearchError;
        private set
        {
            if (!SetProperty(ref _userSearchError, value)) return;
            OnPropertyChanged(nameof(HasUserSearchError));
        }
    }
    public bool HasUserSearchError => UserSearchError.Length > 0;

    /// <summary>搜索结果为空时的提示(区分"正在搜"和"没搜到")。</summary>
    public bool ShowUserSearchEmpty =>
        HasUserSearch && !UserSearching && !HasUserSearchError && FollowingSearchResults.Count == 0;

    /// <summary>动态页头部「全部已读」按钮的可见性。</summary>
    public bool HasAnyUnread => Svc.DynamicNotify.HasUnread;

    // ------------------------------------------------------------ 关注直播看板

    /// <summary>正在直播的关注主播(点一条直接进 TA 的直播间)。空 = 没人在播(看板整块收起)。</summary>
    public ObservableCollection<VideoItem> LiveNow { get; } = new();

    private bool _liveBoardOpen;

    /// <summary>
    /// 看板展开/收起(UI 状态, 不落盘)。
    /// 默认收起, 仅点击后再展开: 标题行始终显示人数, 不占动态流的首屏空间。
    /// 收起时列表与空态提示都必须一起藏掉(见 <see cref="ShowLiveEmptyText"/>),
    /// 否则会剩一行"暂时都没有在直播"挂在那里。
    /// </summary>
    public bool LiveBoardOpen
    {
        get => _liveBoardOpen;
        set
        {
            if (SetProperty(ref _liveBoardOpen, value))
                OnPropertyChanged(nameof(ShowLiveEmptyText));
        }
    }

    /// <summary>看板标题: 说明有几人在播(0 人也保留标题行, 看板本身始终常驻)</summary>
    public string LiveBoardTitle => $"关注直播 · {LiveNow.Count}";

    /// <summary>看板加载中(随 RefreshAsync 并行, 不挡动态流)</summary>
    private bool _liveBoardLoading;

    /// <summary>看板请求在途(挡住定时刷新与人工刷新撞车; 不参与 UI 绑定)</summary>
    private bool _liveBoardBusy;

    public bool LiveBoardLoading
    {
        get => _liveBoardLoading;
        private set
        {
            if (SetProperty(ref _liveBoardLoading, value))
                OnPropertyChanged(nameof(ShowLiveEmptyText));
        }
    }

    /// <summary>看板有没有内容可显示(有主播在播)</summary>
    public bool HasLiveNow => LiveNow.Count > 0;

    /// <summary>
    /// 看板空态说明("关注的主播暂时都没有在直播")的可见性:
    /// 看板展开、加载**完成**且没人在播才显示 —— 加载中显示它会把"正在查"误报成"没人在播",
    /// 收起时显示它则像没收干净。
    /// (Style 触发器压不过属性绑定, 这种复合条件在 VM 里算好最干净。)
    /// </summary>
    public bool ShowLiveEmptyText => LiveBoardOpen && !LiveBoardLoading && !HasLiveNow;

    /// <summary>
    /// 拉"关注的主播正在直播"列表。与动态流**并行**加载(不占 RefreshAsync 的关键路径),
    /// 失败静默 —— 看板是锦上添花, 不该因为它给整页报错。
    ///
    /// 进入动态页时总会调用一次(见 InitAsync 与 FollowPage 的定时刷新),
    /// 所以必须有并发闸: 定时器与服务端响应慢时的人工刷新会撞在一起,
    /// 两路结果先后 Clear+Add 会让列表闪一下、条数也可能对不上。
    ///
    /// showLoading: 后台轮询不要点亮标题行那只 LoadingRing ——
    /// 否则没人在播时, 空态文案每分钟消失半秒, 看着像在抽风。
    /// </summary>
    public async Task RefreshLiveBoardAsync(bool showLoading = true)
    {
        if (!Svc.Session.HasLogin || _liveBoardBusy) return;
        _liveBoardBusy = true;
        if (showLoading) LiveBoardLoading = true;
        try
        {
            var (ok, _, items) = await Svc.Api.GetFollowingLiveAsync();
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                LiveBoardLoading = false;
                if (!ok) return;   // 静默: 风控/网络抖动时看板保持原样
                LiveNow.Clear();
                if (items != null)
                    foreach (var it in items) LiveNow.Add(it);
                OnPropertyChanged(nameof(LiveBoardTitle));
                OnPropertyChanged(nameof(HasLiveNow));
                OnPropertyChanged(nameof(ShowLiveEmptyText));
            });
        }
        catch
        {
            LiveBoardLoading = false;
            // 静默(同上)
        }
        finally
        {
            _liveBoardBusy = false;
        }
    }

    /// <summary>点看板里的一条 → 直接进 TA 的直播间</summary>
    public void OpenLive(VideoItem item)
    {
        if (item == null || item.RoomId <= 0) return;
        Svc.Player.PlayLive(item.RoomId, item.Title);
    }

    public ICommand RefreshCommand { get; }
    public ICommand LoadMoreCommand { get; }
    public ICommand LoadMoreFeedCommand { get; }
    public ICommand LoginCommand { get; }
    public ICommand OpenUpCommand { get; }
    public ICommand ClearUserSearchCommand { get; }
    public ICommand MarkAllReadCommand { get; }

    // 分页游标(两种来源各自一套)。
    // "快速连点导致结果串台"用 LoadSelectionAsync 里的 forUp 快照 + SelectedUp 比对兜住。
    private string? _feedOffset;         // 全部动态: 游标
    private string? _upSpaceOffset;      // 单 UP: 该 UP 动态流的游标(feed/space)

    /// <summary>
    /// 动态流里同一视频会出现多次(转发 + 原投稿 + 多人合作视频各自的动态),
    /// 按跨页累积的 bvid 去重, 否则"全部动态"里能看到两张一模一样的卡片。
    /// reset 时清空。
    /// </summary>
    private readonly HashSet<string> _seenBvid = new(StringComparer.Ordinal);

    /// <summary>
    /// 图文/文字/转发没有 bvid, 按动态 id 去重。视频动态也先过这一道,
    /// 防止同一条动态被接口重复下发。reset 时清空。
    /// </summary>
    private readonly HashSet<string> _seenDynamicId = new(StringComparer.Ordinal);

    public FollowViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        LoadMoreCommand = new AsyncRelayCommand(LoadMoreAsync);
        LoadMoreFeedCommand = new AsyncRelayCommand(LoadMoreFeedAsync);
        ClearUserSearchCommand = new RelayCommand(ClearUserSearch);
        MarkAllReadCommand = new RelayCommand(() =>
        {
            Svc.DynamicNotify.MarkAllRead();
            ApplyNotifyStates();
            OnPropertyChanged(nameof(HasAnyUnread));
        });
        LoginCommand = new RelayCommand(() =>
        {
            var win = new Views.LoginWindow
            {
                Owner = System.Windows.Application.Current.MainWindow,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner
            };
            win.ShowDialog();
        });
        OpenUpCommand = new RelayCommand(p =>
        {
            if (p is FollowUser u)
            {
                Svc.Navigate?.OpenUserSpace(u.Mid.ToString());
            }
        });
        Svc.Session.Changed += OnSessionChanged;
        Svc.DynamicNotify.Updated += OnNotifyUpdated;
        // 不逐条监听 FeedItems.CollectionChanged: 翻一页会 Add 十几到几十条, 逐条通知会让
        // 卡片墙整墙重建 N 次(Clear + 重加最多 300 条), UI 线程被容器生成/销毁拖住。
        // 改为在"一批加载真正落地后"调一次 SyncWallItems(增量追加), 见 LoadSelectionAsync。
        // 但加载态的投影必须跟着集合走 —— ShowFullLoading / ShowFeedSwitching 都是
        // "Loading × 当前条数"的计算属性, 集合变空/变满时没人通知, 骨架就会"数据到了
        // 还压着"或"内容落地才闪一下"。这里只发属性通知(O(1), 不碰 SyncWallItems)。
        FeedItems.CollectionChanged += OnFeedCollectionChanged;
        WallItems.CollectionChanged += OnFeedCollectionChanged;
    }

    /// <summary>集合增删后重算加载态投影(见构造函数里的说明: 只发通知, 不重建卡片墙)。</summary>
    private void OnFeedCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => RaiseFeedVisibilityChanged();

    private void OnNotifyUpdated()
    {
        // 这里只就地更新红点数字, 位置一律不动: 服务的 Updated 事件每 60 秒因轮询触发,
        // 若顺手重排整条列表, 点开一个红点 UP 后它红点清零就会当场从顶部掉到已读区。
        // 要重排就退出动态页再进来, 或点右下角刷新(见 ReshapeUserList 的调用点)。
        ApplyNotifyStates();
    }

    private void OnSessionChanged()
    {
        OnPropertyChanged(nameof(NotLoggedIn));
        if (!Svc.Session.HasLogin)
        {
            // 退出登录: 不要让上一个账号的关注列表/未读状态留在界面上。
            Users.Clear();
            FollowingSearchResults.Clear();
            FeedItems.Clear();
            _upWallVideos.Clear();
            _upWallPage = 0;
            _upWallEmptyPages = 0;
            CancelWallAppends();
            WallItems.Clear();
            // 集合清空了, 缓存的"可见视频总数"也得跟着归零, 否则提示会留在空墙上。
            _wallVisibleVideoCount = 0;
            RefreshWallLimitHint();
            TotalFollowings = 0;
            HasMoreUsers = false;
            SelectedUp = null;
            // 换了账号就等于回到"还没加载过"的状态: 下一个人进来时该看到整页骨架,
            // 而不是内容区局部骨架(那时左栏也是空的, 局部骨架会很怪)。
            _hasLoadedOnceFeed = false;
            RaiseFeedVisibilityChanged();
            OnPropertyChanged(nameof(Count));
            OnPropertyChanged(nameof(FollowingsSummary));
            OnPropertyChanged(nameof(HasAnyUnread));
        }
        _ = RefreshAsync();
    }

    public async Task InitAsync()
    {
        // 页面实例是长期缓存的(MainWindow._pages): 从别的页面切回来时 Loaded 会再响一次,
        // 此时 Users.Count 不为 0, 已加载过就轻量刷新看板与红点, 不能直接返回,
        // 否则看板/未读红点会一直停在"第一次进动态页"那一刻。
        if (Users.Count == 0)
        {
            await RefreshAsync();
            return;
        }

        await Task.WhenAll(
            RefreshLiveBoardAsync(showLoading: LiveNow.Count == 0),
            RefreshUnreadBadgesAsync());
    }

    /// <summary>从列表移除一个 UP 主(取消关注成功后调用)。移除的若是选中项, 回到全部动态</summary>
    public void RemoveUser(FollowUser u)
    {
        Users.Remove(u);
        FollowingSearchResults.Remove(u);
        Svc.DynamicNotify.Forget(u.Mid);
        if (TotalFollowings > 0) TotalFollowings = Math.Max(0, TotalFollowings - 1);
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(FollowingsSummary));
        OnPropertyChanged(nameof(HasAnyUnread));
        if (SelectedUp?.Mid == u.Mid) SelectedUp = null;
    }

    /// <summary>选中「全部动态」</summary>
    public Task SelectAllAsync()
    {
        // 从搜索结果点回「全部动态」时退出搜索, 否则左栏还停在搜索结果上, 与右栏不一致。
        if (HasUserSearch) ClearUserSearch();
        SelectedUp = null;
        return LoadSelectionAsync(reset: true);
    }

    /// <summary>选中某个 UP</summary>
    public Task SelectUpAsync(FollowUser u)
    {
        if (u == null || u.Mid <= 0) return Task.CompletedTask;
        // 搜索结果可能是一个新的 FollowUser 实例; 已加载的 Users 里有同一个 mid 时
        // 优先用 Users 的实例, 这样左栏的选中高亮/排序仍然围绕同一个对象。
        var target = Users.FirstOrDefault(x => x.Mid == u.Mid) ?? u;
        SelectedUp = target;
        // 点开 TA = 已读: 清掉这个 UP 的红点, 基准推进到最新一条。
        Svc.DynamicNotify.MarkRead(u.Mid);
        ApplyNotifyStates();
        return LoadSelectionAsync(reset: true);
    }

    public async Task RefreshAsync()
    {
        Loading = true;
        Error = "";
        UsersLoadError = "";
        LoadMoreError = false;
        if (!Svc.Session.HasLogin)
        {
            Loading = false;
            Error = "请先登录后查看动态";
            return;
        }
        try
        {
            // 先拿到自己的 mid
            var (_, _, me) = await Svc.Api.GetUserStateAsync();
            if (me == null || me.Mid <= 0)
            {
                Loading = false;
                Error = "未登录";
                return;
            }
            _selfMid = me.Mid;

            var (ok, err, list, total) = await Svc.Api.GetFollowingsAsync(_selfMid, 1, 50);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (list != null)
                {
                    Users.Clear();
                    foreach (var u in list) Users.Add(u);
                    _followingPage = 1;
                    TotalFollowings = total;
                    // 刷新会换掉 Users 的实例: 把选中项重新指向新实例, 否则左栏高亮会消失。
                    if (SelectedUp != null)
                    {
                        var keep = Users.FirstOrDefault(x => x.Mid == SelectedUp.Mid);
                        SelectedUp = keep;
                    }
                    // total 是权威值; 拿不到时退回"本页是否满 50"。
                    // 首页为空也必须停, 否则会一直请求下一页。
                    HasMoreUsers = list.Count > 0 &&
                                   (total > 0
                                       ? Users.Count(u => !u.IsPlaceholder) < total
                                       : list.Count >= 50);
                    OnPropertyChanged(nameof(Count));
                    OnPropertyChanged(nameof(FollowingsSummary));
                    // 进入页面/刷新是唯一重排左栏的时机(点带红点的 UP 不应当场跳位置)。
                    ApplyNotifyStates();
                    RefreshUserPositions();
                }
                else if (Users.Count == 0)
                {
                    Error = err ?? "加载失败";
                }
                Loading = false;
            });
            await LoadSelectionAsync(reset: true);
            // 关注直播看板: 与动态流并行(不 await 到关键路径里), 慢一点没关系
            _ = RefreshLiveBoardAsync();
            // 刷新未读红点: 服务内部有 25 秒新鲜窗口, 刚轮询过就不重复请求。
            _ = RefreshUnreadBadgesAsync();
        }
        catch (Exception ex)
        {
            Loading = false;
            Error = ex.Message;
        }
    }

    /// <summary>
    /// 左栏翻页: 关注列表一页 50 个(接口上限)。
    /// 与右栏的 LoadingMore 完全分开: 左栏翻页时右栏底部不能跟着转圈。
    /// 用接口 total 判断到底; 空页/重复页不会让页码卡住反复重试。
    /// </summary>
    public async Task LoadMoreAsync()
    {
        if (LoadingMoreUsers || !HasMoreUsers || Loading || _selfMid <= 0) return;
        LoadingMoreUsers = true;
        UsersLoadError = "";
        try
        {
            var nextPage = _followingPage + 1;
            var (ok, err, list, total) = await Svc.Api.GetFollowingsAsync(_selfMid, nextPage, 50);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!ok || list == null)
                {
                    // 失败时保留 HasMoreUsers, 底部显示重试; 滚动不再自动重试。
                    UsersLoadError = err ?? "加载关注列表失败";
                    return;
                }

                _followingPage = nextPage;
                if (total > 0) TotalFollowings = total;

                var seen = new HashSet<long>(Users.Where(u => !u.IsPlaceholder).Select(u => u.Mid));
                var added = 0;          // 新增到列表的行数(不含占位行替换)
                var progressed = 0;     // 本页真正被消费的行数(新增 + 占位行补全)
                foreach (var u in list)
                {
                    if (u.Mid <= 0) continue;

                    // 这个 UP 已经在左栏最前面有一条"未读占位行": 用真实数据**就地替换**它,
                    // 而不是再加一行(否则同一个 UP 会出现两次, 用户会以为关注了两个同名账号)。
                    // 这一步必须在 seen 判重之前: 占位行的 mid 也在 Users 里,
                    // 先判重会把它当成"已存在"直接跳过, 占位行就永远补不成真实数据。
                    var placeholder = Users.FirstOrDefault(x => x.Mid == u.Mid && x.IsPlaceholder);
                    if (placeholder != null)
                    {
                        var idx = Users.IndexOf(placeholder);
                        u.IsSelected = placeholder.IsSelected;
                        u.NewCount = placeholder.NewCount;
                        if (placeholder.LatestPubdate > u.LatestPubdate) u.LatestPubdate = placeholder.LatestPubdate;
                        Users[idx] = u;
                        if (SelectedUp == placeholder) SelectedUp = u;
                        progressed++;
                        continue;
                    }

                    if (!seen.Add(u.Mid)) continue;
                    Users.Add(u);
                    added++;
                    progressed++;
                }

                OnPropertyChanged(nameof(Count));
                OnPropertyChanged(nameof(FollowingsSummary));

                // 到底的判据: 有 total 用 total; 没有 total 时本页不满 50。
                // 空页/全是重复项也必须停, 否则滚到底会无限重试同一页(转圈不消失)。
                // 用 progressed 而不是 added: 一页全是"占位行补全"时列表条数没涨,
                // 但页码确实前进了, 不该因此误判到底。
                HasMoreUsers = list.Count > 0 && progressed > 0 &&
                               (TotalFollowings > 0
                                   ? Users.Count(u => !u.IsPlaceholder) < TotalFollowings
                                   : list.Count >= 50);

                // 新翻出来的 UP 也要立刻应用未读状态(红点数字), 但**不重排** ——
                // 位置只在进入动态页/点刷新时刷新。
                ApplyNotifyStates();
                // 选中的 UP 可能正好在这一页里: 新行得带上选中高亮(见 SyncSelectionHighlight)。
                if (_selectedUp != null) SyncSelectionHighlight();
            });
        }
        catch (Exception ex)
        {
            UsersLoadError = ex.Message;
        }
        finally
        {
            LoadingMoreUsers = false;
        }
    }

    // ------------------------------------------------------------ 右栏内容

    /// <summary>按当前选择加载右栏。reset = 清空重来; false = 追加下一页</summary>
    private async Task LoadSelectionAsync(bool reset)
    {
        if (Loading) return;
        if (reset)
        {
            // 新的世代: 之前还在路上的翻页请求全部作废(见 _feedGeneration 的说明)
            _feedGeneration++;
            Loading = true;
            // 在途的翻页属于旧世代, 它的结果会被丢弃 —— 这里必须把它的"加载中"标记收掉,
            // 否则它永远没机会自己清(旧回调看到世代不符已经 return), 之后再也翻不了页。
            LoadingMore = false;
            FeedItems.Clear();
            _upWallVideos.Clear();
            _upWallPage = 0;
            _upWallEmptyPages = 0;
            RaiseFeedVisibilityChanged();
            // 右栏换血时卡片墙也要立刻空掉(不然加载期间会留着上一个 UP / 上一轮的内容)。
            // 这里是**一次性**清空, 不是逐条事件, 代价只有一次。
            if (UseCardWall) SyncWallItems();
            _seenBvid.Clear();
            _seenDynamicId.Clear();
            _feedOffset = null;
            _upSpaceOffset = null;
            _emptyFeedPages = 0;
            LoadMoreError = false;
            Error = "";
            // 换内容 ⇒ 不在底部了, 「已经到底啦」先收起来(等用户真滑到底再出现)
            SetAtFeedBottom(false);
            // 这里的通知不能省 —— 清空集合发生在 Loading=true 之后, setter 那一拍求值时
            // CurrentContentCount 还是旧值(不为 0), 只有清完再发一次, 局部骨架
            // (ShowFeedSwitching)才会按"真的空了"重算。
        }
        else
        {
            if (LoadingMore || !HasMore || LoadMoreError) return;
            LoadingMore = true;
        }

        var forUp = SelectedUp;         // 快照: 期间用户又点了别人时, 结果作废
        var generation = _feedGeneration;   // 快照: 期间发生过 reset 时, 本次结果作废
        bool ok;
        string? err = null;
        List<DynamicItem>? items = null;
        var hasMore = false;

        try
        {
            if (UseCardWall && forUp != null)
            {
                await LoadUpWallPageAsync(forUp, reset, generation);
                return;
            }

            if (forUp == null)
            {
                var (rOk, rErr, rItems, nextOffset, rHasMore) =
                    await Svc.Api.GetDynamicFeedAsync(reset ? null : _feedOffset);
                ok = rOk; err = rErr; items = rItems;

                // 真正使用接口的 has_more, 同时保留 offset 前进判断: 只看 offset 时,
                // 接口失败/连续返回重复页会一直认为"还有下一页", 底部转圈永远不消失。
                hasMore = ok && rHasMore && !string.IsNullOrEmpty(nextOffset) &&
                          nextOffset != _feedOffset;
                if (ok) _feedOffset = nextOffset;
            }
            else
            {
                // 单 UP 视图用 feed/space(该 UP 自己的动态流), 不用 arc/search(只含投稿视频)。
                // 理由见类头注释。
                var (sOk, sErr, sItems, sNext, sHasMore) =
                    await Svc.Api.GetSpaceDynamicsAsync(forUp.Mid, reset ? null : _upSpaceOffset);
                ok = sOk; err = sErr;
                // 按 pub_ts 倒序排: feed/space 会把该 UP 置顶的那条放在最前面, 不排的话
                // 最上面一张卡的时间会和左栏对不上。只排"这一页"不够 —— 置顶那条会被排到
                // 本页末尾, 而下一页的条目比它新, 于是它插在中间。所以落地时还要按时间
                // 插入到 FeedItems 的正确位置(见下面的 InsertByPubdateDescending)。
                items = sItems != null
                    ? sItems.OrderByDescending(x => x.Pubdate).ToList()
                    : null;

                // 与「全部动态」同一套判据: has_more + 游标必须真的前进,
                // 否则重复页会让底部永远转圈。
                hasMore = ok && sHasMore && !string.IsNullOrEmpty(sNext) && sNext != _upSpaceOffset;
                if (ok) _upSpaceOffset = sNext;

                // 头像/名字兜底: feed/space 正常会带 module_author.name/face, 但接口偶有缺字段,
                // 缺了就用左栏这一行上现成的 —— 不必为此再发请求, 更不该让卡片空着。
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        if (string.IsNullOrEmpty(it.AuthorName)) it.AuthorName = forUp.Name;
                        if (string.IsNullOrEmpty(it.AuthorFace)) it.AuthorFace = forUp.Face;
                    }
                }
            }

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                // 期间发生过 reset(刷新/切选择): 本次结果整批丢弃, 连 Loading 状态都不要碰 ——
                // 现在这两个标记属于新的那次加载, 旧请求无权清掉(否则刷新遮罩会提前消失)。
                if (generation != _feedGeneration) return;
                // 先记"首屏跑完了"再收 Loading。顺序反过来的话, Loading=false 那一拍仍以
                // _hasLoadedOnceFeed=false 求值, 整页骨架会再多压一帧(闪一下)。
                MarkFeedLoadedOnce();
                Loading = false;
                LoadingMore = false;
                if (SelectedUp != forUp) return;   // 选择已变, 丢弃本次结果
                if (items == null)
                {
                    if (reset || FeedItems.Count == 0) Error = err ?? "加载失败";
                    else LoadMoreError = true;
                    return;
                }

                var added = 0;
                // 单 UP 视图: feed/space 的第一条可能是置顶的老动态, 只在"页内排序"会把它
                // 排到本页末尾, 而下一页的条目其实比它新 —— 所以按 pub_ts 插入到正确位置,
                // 保证整条列表始终是时间倒序, 最上面那张卡的时间才和左栏一致。
                // 全部动态(feed/all)本身就是倒序, 直接追加即可。
                var insertSorted = forUp != null;
                foreach (var it in items)
                {
                    // 先按动态 id 去重(图文/文字/转发没有 bvid, 只能靠它)
                    if (!string.IsNullOrEmpty(it.Id) && !_seenDynamicId.Add(it.Id))
                        continue;

                    // 视频再按 bvid 去重: 同一条视频可能被原投稿 + 多人转发重复下发
                    if (it.HasAnyVideo)
                    {
                        var v = it.AsVideoItem();
                        if (v != null && !string.IsNullOrEmpty(v.Bvid) && !_seenBvid.Add(v.Bvid))
                            continue;
                    }

                    if (insertSorted) InsertByPubdateDescending(it);
                    else FeedItems.Add(it);
                    added++;
                }

                if (reset) _emptyFeedPages = 0;
                if (added == 0) _emptyFeedPages++;
                else _emptyFeedPages = 0;

                // 连续 2 页没有任何新动态 = 到底, 或接口一直回重复页/空页。
                // 不设这道闸时, 滚到底会无限"加载中 → 0 条 → 再加载"。
                if (_emptyFeedPages >= 2) hasMore = false;

                HasMore = hasMore;
                LoadMoreError = false;
                Error = "";
                // (ShowFullLoading 的通知已由 Loading 的 setter 连带发出, 不再手动 raise)
                OnPropertyChanged(nameof(FollowingsSummary));

                // 单 UP 视图把「TA 最新一条动态的时间」回写给左栏: 左栏的"最近更新"只由
                // feed/nav(每 60 秒)与 feed/all 维护, 这两条流都不是全量(刚开播的直播动态
                // 可能不在其中), 两侧会不符。右栏拿到的 feed/space 是权威的, 用它抬左栏时间,
                // 两个数字必然一致。
                // 只增不减: 与 ApplyNotifyState / ReorderUsersByActivity 的"取更大值"同一口径,
                // 免得翻页翻到更早的条目把左栏时间改小。
                if (forUp != null)
                {
                    var newest = FeedItems.Select(x => x.Pubdate).DefaultIfEmpty(0).Max();
                    if (newest > forUp.LatestPubdate) forUp.LatestPubdate = newest;
                }
                if (UseCardWall)
                {
                    var wallPending = SyncWallItems();
                    // 滚动加载的追加还没铺完: 把 LoadingMore 撑到泵结束 ——
                    // 页面的自动翻页闸门看的就是它, 否则滑到"只铺了一半"的墙底会立刻再发一页。
                    if (wallPending && !reset)
                    {
                        _wallAppendHoldsLoadingMore = true;
                        LoadingMore = true;
                    }
                }
                RefreshWallLimitHint();

                if (FeedItems.Count == 0)
                    Error = forUp == null ? "关注的 UP 最近没有动态" : "该 UP 暂时没有动态";

                // 内容装得下一屏时列表根本没有滚动条, 滚动事件不会触发 ⇒ "是否在底部"没人更新,
                // 「已经到底啦」也就永远不出现。这里主动按"装得下"置为在底部。
                // (装不下的情况由 FeedScroll_OnScrollChanged 负责。)
                if (!hasMore && FeedItems.Count > 0)
                    SetAtFeedBottom(true);

                // 页内搜索: 新内容落地后空态可能已变(0 → 有 / 有 → 0)
                OnPropertyChanged(nameof(ShowFeedSearchEmpty));

                // 左栏未读状态由应用级服务维护; 这里只把最新状态应用上(**不重排**,
                // 位置只在进入动态页/点刷新时刷新, 见 RefreshUserPositions)。
                ApplyNotifyStates();
            });
        }
        catch (Exception ex)
        {
            // 旧世代请求的失败同样不参与状态变更(见上)。
            if (generation != _feedGeneration) return;
            Loading = false;
            LoadingMore = false;
            if (reset) Error = ex.Message;
            else LoadMoreError = true;
        }
    }

    /// <summary>
    /// 单个 UP 的卡片墙分页。这里必须用空间投稿(feed/space 只代表动态, 不是投稿全集),
    /// 否则近期只发过图文/直播的 UP 会漏掉大量已投稿视频。
    /// </summary>
    private async Task LoadUpWallPageAsync(FollowUser forUp, bool reset, int generation)
    {
        const int pageSize = 50;
        var page = reset ? 1 : _upWallPage + 1;
        var (ok, err, videos, total, _) =
            await Svc.Api.GetSpaceVideosAsync(forUp.Mid, page, pageSize);

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (generation != _feedGeneration || SelectedUp != forUp) return;
            // 与 LoadSelectionAsync 同一个顺序要求: 先记首屏跑完, 再收 Loading。
            MarkFeedLoadedOnce();
            Loading = false;
            LoadingMore = false;
            if (!ok || videos == null)
            {
                if (reset || CurrentContentCount == 0) Error = err ?? "加载投稿失败";
                else LoadMoreError = true;
                return;
            }

            var added = 0;
            foreach (var video in videos)
            {
                if (string.IsNullOrEmpty(video.Author)) video.Author = forUp.Name;
                if (string.IsNullOrEmpty(video.AuthorFace)) video.AuthorFace = forUp.Face;
                if (video.OwnerMid <= 0) video.OwnerMid = forUp.Mid;

                // 投稿接口偶尔跨页重复; 只按 bvid 去重, 空 bvid 的条目仍保留以免再次漏卡。
                if (!string.IsNullOrEmpty(video.Bvid) && !_seenBvid.Add(video.Bvid)) continue;
                _upWallVideos.Add(video);
                added++;
            }

            _upWallPage = page;
            if (reset) _upWallEmptyPages = 0;
            if (added == 0) _upWallEmptyPages++;
            else _upWallEmptyPages = 0;

            // page.count 是权威总数; 降级接口没有 total 时只能翻到空页为止,
            // 不能因为最后一页不足 50 条就提前判断到底。
            var hasMore = videos.Count > 0 &&
                          (total > 0 ? page < PagerMath.TotalPages(total, pageSize) : true);
            if (_upWallEmptyPages >= 2) hasMore = false;
            HasMore = hasMore;
            LoadMoreError = false;
            Error = "";

            if (_upWallVideos.Count > 0)
            {
                var newest = _upWallVideos.Max(v => v.Pubdate);
                if (newest > forUp.LatestPubdate) forUp.LatestPubdate = newest;
            }

            var wallPending = SyncWallItems();
            if (wallPending && !reset)
            {
                _wallAppendHoldsLoadingMore = true;
                LoadingMore = true;
            }
            RefreshWallLimitHint();

            if (_upWallVideos.Count == 0) Error = "该 UP 暂时没有投稿视频";
            if (!hasMore && _upWallVideos.Count > 0) SetAtFeedBottom(true);
            RaiseFeedVisibilityChanged();
            OnPropertyChanged(nameof(ShowFeedSearchEmpty));
            ApplyNotifyStates();
        });
    }

    // ------------------------------------------------------------ 右栏排版

    private bool _useCardWall = Svc.Settings.FollowCardWall;
    private bool _showWallLimitHint;

    /// <summary>当前卡片墙数据源里"没被屏蔽/筛掉"的条数 —— 目标总量, 可能超过 300。
    /// 由 <see cref="SyncWallItems"/> 遍历时数一次, 提示刷新就不用再扫集合。</summary>
    private int _wallVisibleVideoCount;

    /// <summary>
    /// 右栏排版: true = 卡片墙(多列网格), false = 动态卡(单列: 头像 + 发布时间 + 视频)。
    ///
    /// 初值直接读设置(用户偏好, 重启/切页都保持); 改一次就落盘 —— 与"卡片列数"同一类,
    /// 不是"每片状态", 不该跟着数据刷新走。
    /// 全部动态只是切换可见性; 单个 UP 因两种排版的数据源不同, 切换时会重载当前选择。
    /// </summary>
    public bool UseCardWall
    {
        get => _useCardWall;
        set
        {
            if (!SetProperty(ref _useCardWall, value)) return;
            Svc.Settings.FollowCardWall = value;
            Svc.Settings.Save();
            // 排版变了, 局部骨架的版式(FeedSkeletonKind)和"当前内容条数"
            // (CurrentContentCount 按排版取不同集合)都跟着变, 必须一起重算。
            RaiseFeedVisibilityChanged();
            if (SelectedUp != null)
            {
                // 单个 UP 的两种排版使用不同数据源: 动态卡看综合动态, 卡片墙看全部投稿。
                // 切换时必须重载, 否则会继续显示另一套数据的剩余页。先作废在途请求,
                // 避免用户恰好在上一次加载途中切换时被 Loading 闸门挡住。
                _feedGeneration++;
                Loading = false;
                LoadingMore = false;
                CancelWallAppends();
                _ = LoadSelectionAsync(reset: true);
            }
            else if (value) SyncWallItems();
            RefreshWallLimitHint();
        }
    }

    /// <summary>卡片墙超过 300 条时的提示(避免用户以为后面没有内容了)。
    /// 卡片墙只收视频, 所以按 FeedItems 里的视频动态数比较, 不是总条数; 且只数当前没被屏蔽的
    /// —— 卡片墙自己过滤了, 被屏蔽的不进墙。
    /// 可见总数由 <see cref="SyncWallItems"/> 数好存进 <c>_wallVisibleVideoCount</c>, 这里只做
    /// O(1) 比较(分帧补卡时每帧都求值, 不能全表扫描 FeedItems)。
    /// 注意不能换成"墙的目标数 &gt; 已落地数": 目标被 WallItemLimit(300) 截断, 超过 300 的场景
    /// 那样会丢提示。</summary>
    public bool ShowWallLimitHint
    {
        get => _showWallLimitHint;
        private set => SetProperty(ref _showWallLimitHint, value);
    }

    private void RefreshWallLimitHint() => ShowWallLimitHint = UseCardWall &&
        _wallVisibleVideoCount > WallItems.Count;

    /// <summary>
    /// 把当前数据源里的**视频**(前 300 条)同步到卡片墙集合。
    /// 全部动态从 FeedItems 提取视频动态; 单个 UP 直接使用空间投稿, 避免动态条数限制。
    ///
    /// 增量同步: 只有"整批内容被换过"时才整墙清空, 其余情况只补缺少的条目。
    /// 整墙清空 = CardWallPanel 把最多 300 个卡片容器全部销毁再重建, 每翻一页都来一次
    /// 就是"越滚越卡 → 崩溃"的直接来源。
    ///
    /// 整墙重建的情况:
    ///   ① 墙空了(want &gt; 0) —— 正常从 0 开始补;
    ///   ② 墙比目标长(刷新/换 UP/切回卡片墙后 FeedItems 变短);
    ///   ③ 一半以上的旧卡已不在目标里 —— 整批内容被换过(刷新/切选择/屏蔽);
    ///   ④ 留下来的旧卡在目标里顺序全变 —— 同上。
    ///   其余情况只补"缺的条目": 多数在尾部; 按视频发布时间排序后, 新页的转发视频
    ///   也可能插到旧卡中间(PR #121) —— 两种都交给分帧泵, 不在回调里同步建卡。
    ///
    /// 补齐不逐条 Add, 而是登记目标后交给 <see cref="PumpWallAppends"/> 按帧补
    /// (见 WallItems 的说明)。返回 true 表示还有卡片没落地(调用方据此决定是否把
    /// LoadingMore 撑到泵结束)。
    /// </summary>
    private bool SyncWallItems()
    {
        // DynamicItem.AsVideoItem() 内部缓存, 同一条动态每次返回同一个 VideoItem 引用,
        // 下面的首尾引用比对才稳定。
        var videos = new List<VideoItem>(WallItemLimit);
        var visible = 0;
        if (SelectedUp != null)
        {
            // 单个 UP 的卡片墙来自空间投稿, 不再受综合动态条数限制。
            foreach (var video in _upWallVideos)
            {
                // 卡片墙不挂 view.Filter —— 它不虚拟化, view.Refresh 一发 Reset 就会把几百张
                // VideoCard 在同一个回调里销毁重建(屏蔽后会卡顿约 1 秒)。
                // 这里按同一套全局屏蔽条件自己过滤, 规则变化时只对差异做增删(见 ReconcileWall)。
                if (!FilterService.Instance.IsVisible(video)) continue;
                // 页内搜索: 与动态卡列表同一个谓词 —— 否则"筛过一遍"和"卡片墙"会各说各话
                if (!MatchesFeedSearch(video)) continue;
                // 计数不跟着 300 条截断: 提示要回答的是"还有没有没显示的视频"。
                visible++;
                if (videos.Count < WallItemLimit) videos.Add(video);
            }
        }
        else
        {
            foreach (var it in FeedItems)
            {
                if (!it.HasAnyVideo) continue;
                if (!FilterService.Instance.IsVisible(it)) continue;
                if (!MatchesFeedSearch(it)) continue;
                visible++;
                if (videos.Count >= WallItemLimit) continue;
                var v = it.AsVideoItem();
                if (v != null) videos.Add(v);
            }
        }
        _wallVisibleVideoCount = visible;

        // 卡片墙按视频自己的发布时间倒序(issue #120), 不受转发/评论产生的新动态时间影响。
        // 时间由 AsVideoItem 取: 原投稿用本条 pub_ts, 转发用 Orig.pub_ts(≈原视频发布时间)。
        // 动态卡列表仍按 FeedItems 的动态时间排 —— 两边排序规则分开。
        // OrderByDescending 是稳定排序, 同一发布时间保持原动态顺序。
        videos = videos.OrderByDescending(v => v.Pubdate).ToList();

        if (videos.Count == 0)
        {
            CancelWallAppends();
            if (WallItems.Count > 0) WallItems.Clear();
            RefreshWallLimitHint();
            return false;
        }

        // 已有内容有变化(屏蔽/取消屏蔽): 先按差集摘掉/插回, 不整墙 Clear。
        if (WallItems.Count > 0)
        {
            var desired = new HashSet<VideoItem>(videos);
            var survivors = 0;
            foreach (var w in WallItems)
                if (desired.Contains(w)) survivors++;

            // 一半以上旧卡都不在新目标里 = 整批换掉(刷新/换 UP), 清空后分帧重铺
            if (survivors * 2 < WallItems.Count)
            {
                CancelWallAppends();
                WallItems.Clear();
            }
            else
            {
                ReconcileWall(videos, desired);
            }
        }

        // 还缺的条目(尾部新增 / 中间插入)统一交给分帧泵, 不要在这里同步实例化。
        _wallAppendTarget = WallItems.Count < videos.Count ? videos : null;
        PumpWallAppends();
        RefreshWallLimitHint();
        return _wallAppendTarget != null;
    }

    /// <summary>
    /// 屏蔽规则变化后重算卡片墙。只做增量增删, 不重建整墙; 没在用卡片墙时留给下次切换。
    /// </summary>
    public void RefreshWallFilter()
    {
        if (!UseCardWall) return;
        SyncWallItems();
    }

    /// <summary>
    /// 把卡片墙收敛到新的目标列表：只摘掉被屏蔽的卡、插回恢复可见的卡，其余容器原地不动。
    ///
    /// 前提: 墙与目标有超过一半的卡片是同一批对象(否则外面已经走清空重铺)。
    /// 调用前 <paramref name="desired"/> 已建好。中间插入与尾部新增都不在这里同步做,
    /// 由调用方登记目标后交给分帧泵(<see cref="DrainWallAppends"/>)。
    /// 卡片墙按视频发布时间排序后, 新翻的一页里转发来的旧视频会插到已有卡中间(而不是尾部);
    /// 不能把"本页新增 &gt; 6 条"当成整批换内容而整墙重建, 那会每翻一页销毁重建最多 300 张卡,
    /// 正是追加分帧要避免的那下冻结(PR #121)。
    /// </summary>
    private void ReconcileWall(List<VideoItem> videos, HashSet<VideoItem> desired)
    {
        for (var i = WallItems.Count - 1; i >= 0; i--)
            if (!desired.Contains(WallItems[i])) WallItems.RemoveAt(i);

        // 尾部新增(翻页)交给分帧泵, 不要在这里同步实例化一整页
        if (IsPrefix(WallItems, videos)) return;

        // 顺序全变 = 换了一批内容, 只能清空重铺
        if (!OrderCompatible(WallItems, videos))
        {
            CancelWallAppends();
            WallItems.Clear();
        }
    }

    /// <summary>墙是不是目标列表的前缀(最常见: 翻页只是往尾巴追)。</summary>
    private static bool IsPrefix(IList<VideoItem> wall, List<VideoItem> videos)
    {
        if (wall.Count > videos.Count) return false;
        for (var i = 0; i < wall.Count; i++)
            if (!ReferenceEquals(wall[i], videos[i])) return false;
        return true;
    }

    /// <summary>墙上保留的条目在目标列表里是否保持同序(顺序全变 = 换了一批内容)。</summary>
    private static bool OrderCompatible(IList<VideoItem> wall, List<VideoItem> videos)
    {
        var j = 0;
        for (var i = 0; i < wall.Count; i++)
        {
            while (j < videos.Count && !ReferenceEquals(videos[j], wall[i])) j++;
            if (j >= videos.Count) return false;
            j++;
        }
        return true;
    }

    /// <summary>
    /// 排一次卡片墙追加帧(同一帧只排一次)。Background 优先级 = 渲染之后再补几张,
    /// 让滚动/输入始终排在前面。
    /// </summary>
    private void PumpWallAppends()
    {
        if (_wallAppendScheduled || _wallAppendTarget == null) return;
        _wallAppendScheduled = true;
        _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Background, new Action(DrainWallAppends));
    }

    /// <summary>
    /// 把待补的视频卡按**这一帧的批量**补进卡片墙(尾部追加或中间插入)。
    ///
    /// 为什么要分帧: 卡片墙(CardWallPanel)不虚拟化, 一次 Add 一整页 = 一次布局同步
    /// 实例化十几张 VideoCard(模板 + 标题换行测量 + 入场动画), 全部压在加载回调那一拍里,
    /// 下滑加载时画面会冻结。改成每帧 2~12 张后, 每次布局只创建几张, 滚动线程保持响应。
    /// 批量按帧间隔自适应(与首页 DeferredFill 同一套): 间隔 >40ms 说明这机器/这个构建
    /// 撑不住, 对半砍; <20ms 再慢慢加回来。Debug 构建会自动收敛到 2~4 张/帧。
    /// 追加的卡不播入场淡入(先 MarkNoEntranceAnimation 再 Add): 一页十几张同时起
    /// 360ms 动画, 合成器那一下也是卡顿来源之一; 首屏/切 Tab 那批仍照旧播。
    /// </summary>
    private void DrainWallAppends()
    {
        _wallAppendScheduled = false;
        var target = _wallAppendTarget;
        if (target == null) return;

        var now = Environment.TickCount64;
        if (_wallAppendLastTick != 0)
        {
            var delta = now - _wallAppendLastTick;
            if (delta > 40) _wallAppendBatch = Math.Max(WallAppendBatchMin, _wallAppendBatch / 2);
            else if (delta < 20) _wallAppendBatch = Math.Min(WallAppendBatchMax, _wallAppendBatch + 1);
        }
        _wallAppendLastTick = now;

        var added = 0;
        var j = 0;
        // 目标里可能同时有"尾部新增"和"中间插入"(按视频发布时间排序后, 新页的转发视频会
        // 落到旧卡之间, PR #121)。统一按目标顺序补齐: 遇到对不上的位置就 Insert,
        // 每帧最多 _wallAppendBatch 张 —— 与单纯追加一样只实例化这一帧的卡。
        while (added < _wallAppendBatch && j < target.Count)
        {
            if (j < WallItems.Count && ReferenceEquals(WallItems[j], target[j]))
            {
                j++;
                continue;
            }

            var v = target[j];
            BiliDesk.Views.Controls.VideoCard.MarkNoEntranceAnimation(v);
            WallItems.Insert(j, v);
            added++;
            j++;
        }

        RefreshWallLimitHint();

        if (WallItems.Count > target.Count)
        {
            // 墙比目标还长(理论上由 SyncWallItems 先摘掉): 不再补, 等下一轮同步收敛。
            _wallAppendTarget = null;
            EndWallAppendHold();
            return;
        }

        if (WallItems.Count < target.Count || !IsPrefix(WallItems, target))
        {
            PumpWallAppends();   // 还有存货, 下一帧继续
            return;
        }

        _wallAppendTarget = null;
        _wallAppendLastTick = 0;
        EndWallAppendHold();
    }

    /// <summary>停掉分帧追加(刷新/换选择/退出登录): 目标作废, 转圈状态由我们收掉。</summary>
    private void CancelWallAppends()
    {
        _wallAppendTarget = null;
        _wallAppendBatch = WallAppendBatchStart;
        _wallAppendLastTick = 0;
        EndWallAppendHold();
    }

    /// <summary>追加结束时替调用方收掉 LoadingMore(只收我们自己撑起来的那个)。</summary>
    private void EndWallAppendHold()
    {
        if (!_wallAppendHoldsLoadingMore) return;
        _wallAppendHoldsLoadingMore = false;
        LoadingMore = false;
    }

    // ------------------------------------------------------------ 未读红点(应用级服务)

    /// <summary>
    /// 刷新未读红点。真正的轮询在 <see cref="DynamicNotifyService"/> 里(应用级、每 60 秒),
    /// 这里只请求它"现在刷一次"并把状态应用到左栏, 不碰右栏列表。
    ///
    /// 调用时机 = 进入动态页 / 点刷新。这也是重排左栏的时机(见 RefreshUserPositions):
    /// 60 秒轮询(OnNotifyUpdated)只更新红点数字, 不动行位置 —— 否则刚点开一个
    /// 带红点的 UP, 它当场就从顶部掉下去。
    /// </summary>
    public async Task RefreshUnreadBadgesAsync(bool force = false)
    {
        if (!Svc.Session.HasLogin || Users.Count == 0) return;
        await Svc.DynamicNotify.RefreshAsync(force);
        ApplyNotifyStates();
        RefreshUserPositions();
    }

    /// <summary>把服务里的未读状态应用到已加载的 UP 和搜索结果上。</summary>
    private void ApplyNotifyStates()
    {
        foreach (var u in Users) ApplyNotifyState(u);
        foreach (var u in FollowingSearchResults) ApplyNotifyState(u);
        OnPropertyChanged(nameof(HasAnyUnread));
        OnPropertyChanged(nameof(ShowUserSearchEmpty));
    }

    /// <summary>
    /// 重排左栏 + 补齐未读占位行 —— 只在进入动态页 / 点刷新时调用。
    ///
    /// 为什么不能每次轮询都排: MarkRead 会触发服务的 Updated 事件, 若那里也调重排,
    /// 刚点的那一行会立刻从顶部掉到"已读"区。事件里只更新红点数字, 位置保持不变,
    /// 要看到新顺序就退出动态页再进来(或点右下角刷新)。
    /// </summary>
    private void RefreshUserPositions()
    {
        SyncUnreadPlaceholders();
        ReorderUsersByActivity(FeedItems);
    }

    /// <summary>
    /// 把"有未读红点、但还没被分页加载出来"的 UP 直接插进同一个 Users 列表。
    ///
    /// 不做单独的「有新视频」面板: 关注 2790 人时, 一个刚更新的 UP 很可能还在第 2 页之后,
    /// 单独开面板会让左栏变成"两个列表"。这类 UP 作为占位行插到 Users 最前面, 与正常行
    /// 同一个列表、同一套模板。
    /// 占位行带 Mid/Name/头像/未读数; 等分页真的加载到这个人时, 用真实数据就地补全
    /// (见 LoadMoreAsync 里的 MergeLoadedUser), 不会出现两行同一个人。
    /// 头像(Face)必须有: 占位行不来自关注列表接口, 只能从 portal 的 up_list 拿; 拿不到的话
    /// 那一格在虚拟化回收后会残留上一个 UP 的头像(错显示其他 UP 头像)。
    /// </summary>
    private void SyncUnreadPlaceholders()
    {
        var snapshot = Svc.DynamicNotify.GetUnreadSnapshot();
        var loadedMids = new HashSet<long>(Users.Where(u => !u.IsPlaceholder).Select(u => u.Mid));

        // 占位行数量可能上百, 逐行再遍历 want / 整个 Users 是 O(n²)。
        // 两个索引把查找压到 O(1), 列表本身的 Move 次数没变(未读数远小于关注总数)。
        var byMid = new Dictionary<long, FollowUser>();
        foreach (var u in Users)
            if (u.Mid > 0 && !byMid.ContainsKey(u.Mid)) byMid.Add(u.Mid, u);

        var want = new List<(long Mid, string Name, string Face, int NewCount, long Pub)>();
        var wantMids = new HashSet<long>();
        foreach (var s in snapshot)
        {
            if (loadedMids.Contains(s.Mid) || s.NewCount <= 0) continue;
            want.Add(s);
            wantMids.Add(s.Mid);
        }

        // 先删掉不再需要的占位行(已读 / 已被真实数据取代)
        // 正在选中的那一行不删: 点开一个"未读占位行"的瞬间它就已经已读了,
        // 立刻删掉会让左栏选中高亮凭空消失, 右栏却还在显示 TA 的视频。
        // 它会在切到别的 UP / 下一次轮询时自然消失。
        for (var i = Users.Count - 1; i >= 0; i--)
        {
            var u = Users[i];
            if (!u.IsPlaceholder || u == SelectedUp) continue;
            if (wantMids.Contains(u.Mid)) continue;
            Users.RemoveAt(i);
            if (u.Mid > 0) byMid.Remove(u.Mid);
        }

        // 再按快照顺序补/更新(占位行一律在最前面)
        for (var target = 0; target < want.Count; target++)
        {
            var w = want[target];
            byMid.TryGetValue(w.Mid, out var existing);
            if (existing == null)
            {
                existing = new FollowUser
                {
                    Mid = w.Mid,
                    Name = w.Name,
                    Face = w.Face,
                    IsPlaceholder = true,
                    NewCount = w.NewCount,
                    LatestPubdate = w.Pub,
                };
                Users.Insert(Math.Min(target, Users.Count), existing);
                byMid.Add(w.Mid, existing);
            }
            else if (existing.IsPlaceholder)
            {
                if (existing.Name != w.Name && w.Name.Length > 0) existing.Name = w.Name;
                // 头像: 服务端可能这轮才给 face(之前是空的), 有了就补上
                if (w.Face.Length > 0 && existing.Face != w.Face) existing.Face = w.Face;
                if (w.Pub > existing.LatestPubdate) existing.LatestPubdate = w.Pub;
                if (existing.NewCount != w.NewCount) existing.NewCount = w.NewCount;
                var cur = Users.IndexOf(existing);
                if (cur != target) Users.Move(cur, target);
            }
        }

        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(FollowingsSummary));
    }

    private static void ApplyNotifyState(FollowUser u)
    {
        if (u == null || u.Mid <= 0) return;
        if (!Svc.DynamicNotify.TryGetState(u.Mid, out var count, out var latestPub)) return;
        u.NewCount = count;
        // 服务里的时间比动态流里的近似时间更可靠; 只取更大值, 避免旧数据把排序顶回去。
        if (latestPub > u.LatestPubdate) u.LatestPubdate = latestPub;
        // 头像: 占位行("有未读、还没被分页加载出来"的 UP)只能靠服务给头像,
        // 而它是轮询里陆续到位的 —— 上一轮可能是空串(显示默认人形), 这一轮有了就补上。
        // FollowUser.Face 带变更通知, 一赋值那一格就会自动重新绑定贴图。
        // 只补空, 不覆盖非空值: 已加载行的头像来自关注列表接口, 是权威的。
        if (u.Face.Length == 0 && Svc.DynamicNotify.TryGetFace(u.Mid, out var face))
            u.Face = face;
    }

    // ------------------------------------------------------------ 左栏排序

    /// <summary>
    /// 左栏「关注的 UP」排序规则:
    ///   ① 有未读红点的全部在最前面;
    ///   ② 未读/已读各自内部按最近发布时间从新到旧;
    ///   ③ 时间相同按名字、再按原顺序, 保证刷新不抖动。
    ///
    /// 用就地 Move 而不是换 ItemsSource: 保留选中态与滚动位置。
    /// </summary>
    private void ReorderUsersByActivity(IReadOnlyList<DynamicItem> items)
    {
        var newestPub = new Dictionary<long, long>();
        foreach (var it in items)
        {
            if (it.AuthorMid <= 0) continue;
            if (!newestPub.TryGetValue(it.AuthorMid, out var cur) || it.Pubdate > cur)
                newestPub[it.AuthorMid] = it.Pubdate;
        }

        foreach (var u in Users)
        {
            // 动态流里没出现的 UP 保留上一轮已知时间; 出现了就取 max(跨页拼接可能夹更早条目)。
            if (newestPub.TryGetValue(u.Mid, out var ts) && ts > u.LatestPubdate)
                u.LatestPubdate = ts;
        }

        var indexed = Users.Select((u, i) => (u, i)).ToList();
        var ordered = indexed
            .OrderByDescending(x => x.u.HasNew)
            .ThenByDescending(x => x.u.LatestPubdate)
            .ThenBy(x => x.u.Name, StringComparer.Ordinal)
            .ThenBy(x => x.i)
            .Select(x => x.u)
            .ToList();

        // 顺序没变就直接返回: 关注 2790 人时, 每次轮询都重排会触发几千次 Move,
        // 而绝大多数轮询里顺序根本没变 —— 那是纯浪费, 也是"列表卡一下"的来源。
        var same = true;
        for (var i = 0; i < ordered.Count; i++)
            if (!ReferenceEquals(Users[i], ordered[i])) { same = false; break; }
        if (same) return;

        for (var target = 0; target < ordered.Count; target++)
        {
            var want = ordered[target];
            var cur = Users.IndexOf(want);
            if (cur == target) continue;
            Users.Move(cur, target);
        }
    }

    // ------------------------------------------------------------ 搜索已关注 UP

    /// <summary>
    /// 输入防抖 300ms 后调「搜索关注明细」接口。
    /// 不做本地过滤: 2790 个关注全部加载/每次输入刷新 2790 行会直接卡死 UI。
    /// 用 async 方法 + Forget 而不是 async void: 这里已有完整 try/catch, 避免
    /// "异常逃逸进全局弹框"的形态风险(输入路径触发频率最高)。
    /// </summary>
    private void StartUserSearch() => RunUserSearchAsync().Forget();

    private async Task RunUserSearchAsync()
    {
        _userSearchCts?.Cancel();
        _userSearchCts?.Dispose();
        _userSearchCts = null;

        FollowingSearchResults.Clear();
        UserSearchError = "";
        OnPropertyChanged(nameof(ShowUserSearchEmpty));

        var keyword = UserSearchText.Trim();
        if (keyword.Length == 0)
        {
            UserSearching = false;
            return;
        }
        if (_selfMid <= 0)
        {
            UserSearching = false;
            UserSearchError = "账号信息还没准备好, 请稍后再试";
            return;
        }

        // 防抖期间也显示"搜索中" —— 否则用户输入后 300ms 内一片空白, 像没反应。
        UserSearching = true;
        OnPropertyChanged(nameof(ShowUserSearchEmpty));

        var cts = new CancellationTokenSource();
        _userSearchCts = cts;
        try
        {
            await Task.Delay(300, cts.Token);
            if (cts.IsCancellationRequested) return;

            var (ok, err, list, _) = await Svc.Api.SearchFollowingsAsync(_selfMid, keyword, 1, 50);
            if (cts.IsCancellationRequested) return;

            if (!ok || list == null)
            {
                UserSearchError = err ?? "搜索失败, 请重试";
                return;
            }

            var seen = new HashSet<long>();
            foreach (var u in list)
                if (u.Mid > 0 && seen.Add(u.Mid)) FollowingSearchResults.Add(u);
            ApplyNotifyStates();
            // 搜索结果每次都是新实例: 选中某人的状态下再搜一次, 命中他的行也要直接带高亮。
            SyncSelectionHighlight();
        }
        catch (OperationCanceledException)
        {
            // 输入还在继续, 这一次作废。
        }
        catch (Exception ex)
        {
            UserSearchError = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_userSearchCts, cts))
            {
                _userSearchCts = null;
                UserSearching = false;
                OnPropertyChanged(nameof(ShowUserSearchEmpty));
            }
            cts.Dispose();
        }
    }

    // ------------------------------------------------------------ 右栏页内搜索(issue #127)

    private string _feedSearchText = "";
    private string[] _feedSearchTerms = Array.Empty<string>();
    private DispatcherTimer? _feedSearchDebounce;

    /// <summary>
    /// 右栏搜索框文本。输入即筛选已加载的动态(180ms 防抖), 清空恢复全部。
    ///
    /// 为什么是页内筛选而不是跳搜索页: 这个框的用途是"在我关注的动态里找那条视频",
    /// 不是在 B 站全站搜索 —— 两者结果完全不同。
    /// 只筛已加载的部分: 动态流是游标分页, 应用没有"搜索关注动态"的服务端接口
    /// (那等于扫全部关注); 筛空时页面会看到内容不足一屏并继续补页(见 FollowPage)。
    /// 词条在 setter 里立刻算好(谓词闭包读的就是它), 防抖只推迟"刷新视图"这一步 ——
    /// 否则连续打字期间, 视图刷新与词条更新可能错开一拍, 出现"框里是新词、列表是旧词"。
    /// </summary>
    public string FeedSearchText
    {
        get => _feedSearchText;
        set
        {
            if (!SetProperty(ref _feedSearchText, value)) return;
            _feedSearchTerms = FeedSearchPolicy.SplitTerms(value);
            OnPropertyChanged(nameof(HasFeedSearch));
            QueueFeedSearchApply();
        }
    }

    /// <summary>右栏是否在按关键词筛选(为空 = 显示全部)。</summary>
    public bool HasFeedSearch => _feedSearchTerms.Length > 0;

    /// <summary>页内搜索一条都没命中时, 右栏显示空态提示。</summary>
    public bool ShowFeedSearchEmpty
    {
        get
        {
            if (!HasFeedSearch) return false;
            if (UseCardWall && SelectedUp != null)
                return !_upWallVideos.Any(v => FilterService.Instance.IsVisible(v) && MatchesFeedSearch(v));
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(FeedItems) as ICollectionView;
            return view?.IsEmpty ?? FeedItems.Count == 0;
        }
    }

    /// <summary>页内搜索谓词: 传给 FilterService.Attach 的 extra(与全局屏蔽取"与")。</summary>
    public bool MatchesFeedSearch(object? item) => FeedSearchPolicy.Matches(item, _feedSearchTerms);

    private void QueueFeedSearchApply()
    {
        _feedSearchDebounce ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180),
        };
        _feedSearchDebounce.Tick -= OnFeedSearchDebounceTick;
        _feedSearchDebounce.Tick += OnFeedSearchDebounceTick;
        _feedSearchDebounce.Stop();
        _feedSearchDebounce.Start();
    }

    private void OnFeedSearchDebounceTick(object? sender, EventArgs e)
    {
        _feedSearchDebounce?.Stop();
        ApplyFeedSearch();
    }

    /// <summary>把当前关键词应用到右栏(动态卡列表 + 卡片墙)并刷新空态。</summary>
    private void ApplyFeedSearch()
    {
        // 动态卡列表: 谓词挂在 FilterService 的视图上(见 FollowPage 的 Attach), 这里只刷新
        (System.Windows.Data.CollectionViewSource.GetDefaultView(FeedItems) as ICollectionView)?.Refresh();

        // 卡片墙不挂 view.Filter(它不虚拟化, Refresh 会重建整墙), 由 SyncWallItems 自己按同一谓词过滤
        if (UseCardWall) SyncWallItems();

        OnPropertyChanged(nameof(HasFeedSearch));
        OnPropertyChanged(nameof(ShowFeedSearchEmpty));
    }

    private void ClearUserSearch()
    {
        _userSearchCts?.Cancel();
        _userSearchCts = null;
        UserSearchText = "";       // setter 会清空结果并取消搜索
        FollowingSearchResults.Clear();
        UserSearchError = "";
        UserSearching = false;
        OnPropertyChanged(nameof(ShowUserSearchEmpty));
    }

    /// <summary>
    /// 按发布时间倒序把一条动态插进 <see cref="FeedItems"/>。
    ///
    /// 单 UP 视图专用: feed/space 会把该 UP 的置顶动态排在第一条, 而它是很早以前发的。
    /// 页内排序只能把它挪到本页末尾, 下一页的条目却比它新 —— 只有按 pub_ts 插入才对得上
    /// "列表从上到下 = 时间从新到旧"。
    /// 常见情形(翻页拿到的都是更早的)退化成 Append, 代价是 O(1)。
    /// </summary>
    private void InsertByPubdateDescending(DynamicItem item)
    {
        if (FeedItems.Count == 0 || FeedItems[^1].Pubdate >= item.Pubdate)
        {
            FeedItems.Add(item);
            return;
        }
        for (var i = FeedItems.Count - 1; i >= 0; i--)
        {
            if (FeedItems[i].Pubdate < item.Pubdate) continue;
            FeedItems.Insert(i + 1, item);
            return;
        }
        FeedItems.Insert(0, item);
    }

    // ------------------------------------------------------------ 右栏加载更多

    /// <summary>右栏滚动到底 / 底部重试按钮: 追加下一页。</summary>
    public async Task LoadMoreFeedAsync()
    {
        if (Loading || LoadingMore || !HasMore) return;
        if (UseCardWall && WallItems.Count >= WallItemLimit) return;
        // 手动/自动重试前清掉上一次的错误, 让 LoadSelectionAsync 不再被它挡住。
        if (LoadMoreError) LoadMoreError = false;
        await LoadSelectionAsync(reset: false);
    }
}
