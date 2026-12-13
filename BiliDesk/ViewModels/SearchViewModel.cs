using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>搜索页 ViewModel</summary>
public class SearchViewModel : ObservableObject
{
    private string _keyword = "";
    private bool _searching;
    private bool _loadingMore;
    private bool _blocked;
    private bool _hasMore;
    private string _error = "";
    private int _page = 1;
    private string? _lastKeyword;
    private SearchVideoOrder _videoOrder = SearchVideoOrder.Comprehensive;

    /// <summary>
    /// 搜索代次。**每次发起新搜索 +1**; 请求回来时代次对不上就整包丢弃。
    ///
    /// 为什么必须有它: 搜索有三个入口(搜索页回车 / 首页搜索卡 / 历史词条), 而它们各自是独立的
    /// 命令实例, 防重入只管得住自己那一个 —— 于是"上一次搜索的响应"完全可能在新搜索清空列表
    /// **之后**才回来, 把旧关键词的结果追加到新结果里(用户看到的就是"结果不准确 / 混着上一次的")。
    /// 分页请求同理: 翻页途中又搜了一次, 那一页的结果必须丢掉, 否则一次点击就往新列表里灌 20 条旧数据。
    /// </summary>
    private int _generation;

    public ObservableCollection<VideoItem> Results { get; } = new();

    /// <summary>番剧结果(2026-10-11 新增)。与 <see cref="Results"/> 互斥, 见 <see cref="ContentKind.Bangumi"/>。</summary>
    public ObservableCollection<BangumiItem> BangumiResults { get; } = new();

    /// <summary>
    /// 用户 / UP 主结果(2026-11-06 新增, issue #47)。
    /// 与 <see cref="Results"/> / <see cref="BangumiResults"/> 三者互斥, 见 <see cref="ContentKind.User"/>。
    /// </summary>
    public ObservableCollection<SearchUserItem> UserResults { get; } = new();

    /// <summary>关键词。清空输入框时要顺带决定"要不要显示搜索历史", 所以这里是自定义 setter。</summary>
    public string Keyword
    {
        get => _keyword;
        set
        {
            if (!SetProperty(ref _keyword, value)) return;
            OnPropertyChanged(nameof(ShowHistoryStrip));
            OnPropertyChanged(nameof(ShowSearchSuggestions));
            OnPropertyChanged(nameof(ShowSearchHistory));
            // 卡片展开期间输入框一有变化就重新问联想词(服务内部自己做 300ms 防抖)。
            Svc.SearchSuggestions.Update(value);
        }
    }

    public bool Searching
    {
        get => _searching;
        private set
        {
            if (!SetProperty(ref _searching, value)) return;
            // 骨架屏(2026-12-13): ShowSkeleton 是 Searching × 结果为空 的投影, 见下面的说明
            OnPropertyChanged(nameof(ShowSkeleton));
        }
    }

    /// <summary>
    /// 首屏骨架(2026-12-13): 正在搜、而且一条结果都没有。
    ///
    /// ★ "结果为空"这一项不能省: 换类别(视频↔番剧↔UP主)会先清空再重搜, 那时 Searching 会置位;
    ///   但用户"加载更多"时 Searching 也可能是 true —— 那时列表里有几十张卡,
    ///   骨架一出来就把它们整块遮成灰, 看着像结果被清空了。
    /// ★ 三类结果合起来判: 同一时刻只有一类列表是可见的(IsVideoSearch / IsBangumiSearch /
    ///   IsUserSearch 三个互斥投影), 所以这里取三者之和即可, 不需要按类别分开。
    /// </summary>
    public bool ShowSkeleton => SkeletonPolicy.ShouldShow(
        Searching, Results.Count + BangumiResults.Count + UserResults.Count);

    private void OnSkeletonResultsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(ShowSkeleton));
    public bool LoadingMore { get => _loadingMore; private set => SetProperty(ref _loadingMore, value); }
    public bool Blocked { get => _blocked; private set => SetProperty(ref _blocked, value); }
    public bool HasMore { get => _hasMore; private set => SetProperty(ref _hasMore, value); }
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    // ★ ResultCount 的定义在下面"搜索类别"一节里(它要按类别取不同的集合),
    //   这里**不要**再写一个只看 Results 的版本, 否则会把它遮住。

    // ---------------- 搜索类别(视频 / 直播间 / 番剧 / UP主) ----------------

    private ContentKind _kind = Svc.Settings.SearchKind;

    /// <summary>
    /// 当前搜的是哪一类(视频 / 直播间 / 番剧 / UP主)。切换时**重新搜一次**(带着同一个关键词) ——
    /// 几类内容来自完全不同的接口, 不重搜就只能看到上一类的残留结果。
    /// </summary>
    public ContentKind Kind
    {
        get => _kind;
        set
        {
            if (!SetProperty(ref _kind, value)) return;
            // ★ 记住用户停在哪个类别(2026-11-12 用户报"番剧依然无法被搜索"):
            //   首页搜索框跳过来时用的是默认类别(视频), 用户每次都得手动切一次「番剧」。
            //   落盘之后, 切过一次就一直是那个类别。
            Svc.Settings.SetSearchKind(value);
            OnPropertyChanged(nameof(IsVideoKind));
            OnPropertyChanged(nameof(IsLiveKind));
            OnPropertyChanged(nameof(IsBangumiKind));
            OnPropertyChanged(nameof(IsUserKind));
            OnPropertyChanged(nameof(IsArticleKind));
            // ★★★ IsBangumiSearch / IsUserSearch / IsVideoSearch **必须**一起通知
            //   (2026-11-12 用户截图报"番剧 tab 选中但结果一片空白"的真根因):
            //   三个结果列表的 Visibility 分别绑这三个只读投影, setter 里漏通知就永远是
            //   构造时那个值 ⇒ 列表恒 Collapsed / 恒 Visible 但绑的是空集合, 界面就是
            //   "tab 选中、啥也没有"。★ tab 的高亮绑的是 IsXxxKind(那些已经逐条通知),
            //   所以看起来更像是"只有结果没出来"。
            OnPropertyChanged(nameof(IsBangumiSearch));
            OnPropertyChanged(nameof(IsUserSearch));
            OnPropertyChanged(nameof(IsVideoSearch));
            OnPropertyChanged(nameof(ShowVideoSort));
            OnPropertyChanged(nameof(IdleHint));
            OnPropertyChanged(nameof(ResultCount));
            // 换类别 = 换一套结果: 清空旧结果并重搜(没搜过关键词就只是清一下)
            _generation++;          // 让在途请求的结果作废, 免得旧类别的响应灌进新列表
            Results.Clear();
            BangumiResults.Clear(); // ★ 番剧也要清 —— 否则切回视频/直播时海报还挂在那儿
            UserResults.Clear();    // ★ 用户同样要清 —— 否则切回视频时上一批头像还挂在列表里
            Error = "";
            Blocked = false;
            HasMore = false;
            OnPropertyChanged(nameof(ResultCount));
            // ★ 换类别同样算"换了一批内容": 结果区要滚回顶部, 否则偏移停在上一次的位置,
            //   新一类结果更短就被夹到底部 ⇒ 自动补页被反复触发(见 ScrollToTopRequested 的说明)。
            ScrollToTopRequested?.Invoke();
            if (_lastKeyword != null) _ = SearchAsync();
            else OnPropertyChanged(nameof(IsIdle));
        }
    }

    /// <summary>XAML 里四个 RadioButton 的绑定(IsChecked 只支持 bool, 所以给四个派生属性)</summary>
    public bool IsVideoKind
    {
        get => _kind == ContentKind.Video;
        set { if (value) Kind = ContentKind.Video; }
    }

    public bool IsLiveKind
    {
        get => _kind == ContentKind.Live;
        set { if (value) Kind = ContentKind.Live; }
    }

    /// <summary>番剧类别(2026-10-11 新增)</summary>
    public bool IsBangumiKind
    {
        get => _kind == ContentKind.Bangumi;
        set { if (value) Kind = ContentKind.Bangumi; }
    }

    /// <summary>用户 / UP 主类别(2026-11-06 新增, issue #47)</summary>
    public bool IsUserKind
    {
        get => _kind == ContentKind.User;
        set { if (value) Kind = ContentKind.User; }
    }

    /// <summary>专栏类别(2026-12-12)。结果复用 VideoItem(带 ArticleId), 走视频卡模板。</summary>
    public bool IsArticleKind
    {
        get => _kind == ContentKind.Article;
        set { if (value) Kind = ContentKind.Article; }
    }

    /// <summary>当前类别是不是"结果走另一个集合"的番剧 —— 页面据此切列表</summary>
    public bool IsBangumiSearch => _kind == ContentKind.Bangumi;

    /// <summary>用户结果列表的显隐(与 IsBangumiSearch 同款用途)</summary>
    public bool IsUserSearch => _kind == ContentKind.User;

    /// <summary>
    /// 视频/直播间共用同一个结果列表(两者都是 VideoItem)。
    /// ★ 不能再像以前那样拿 IsBangumiSearch 取反来判断: 新增用户类别后,
    ///   取反会让「UP主」tab 下面也露出一个空的视频列表。
    /// </summary>
    public bool IsVideoSearch => _kind is ContentKind.Video or ContentKind.Live or ContentKind.Article;

    /// <summary>排序只在已提交关键词的视频搜索里显示(直播间虽然也用视频卡, 接口不同)。</summary>
    public bool ShowVideoSort => SearchVideoSort.ShouldShow(_kind, _lastKeyword);

    public bool IsComprehensiveSort
    {
        get => _videoOrder == SearchVideoOrder.Comprehensive;
        set { if (value) SetVideoSort(SearchVideoOrder.Comprehensive); }
    }

    public bool IsLatestSort
    {
        get => _videoOrder == SearchVideoOrder.Latest;
        set { if (value) SetVideoSort(SearchVideoOrder.Latest); }
    }

    private void SetVideoSort(SearchVideoOrder order)
    {
        if (_videoOrder == order) return;
        _videoOrder = order;
        OnPropertyChanged(nameof(IsComprehensiveSort));
        OnPropertyChanged(nameof(IsLatestSort));

        // ★ 重搜当前结果的关键词, 搜索框里尚未提交的文字仍留给用户编辑。
        // 沿用搜索代次与回顶逻辑, 让上一种排序的在途翻页结果作废。
        // ★ recordHistory: false —— 排序切换不是"新搜了一个词", 不该把关键词重新挪到
        //   搜索历史最前(那会白白触发一次落盘与历史条刷新, 还会打乱用户的历史顺序)。
        if (ShowVideoSort && _lastKeyword is { } keyword) _ = SearchAsync(keyword, recordHistory: false);
    }

    /// <summary>空状态提示语跟着类别走 —— "搜索你想看的视频"在直播/番剧类别下就说不通了</summary>
    public string IdleHint => _kind switch
    {
        ContentKind.Live => "输入关键词, 搜索你想看的直播间",
        ContentKind.Bangumi => "输入关键词, 搜索你想看的番剧",
        ContentKind.User => "输入关键词, 搜索你想找的 UP 主",
        ContentKind.Article => "输入关键词, 搜索你想看的专栏",
        _ => "输入关键词, 搜索你想看的视频"
    };

    /// <summary>结果条数: 跟着类别取对应的集合, 否则番剧/用户类别永远显示 0 条</summary>
    public int ResultCount => IsBangumiSearch ? BangumiResults.Count
                           : IsUserSearch ? UserResults.Count
                           : Results.Count;

    /// <summary>
    /// 番剧结果去重追加。
    ///
    /// ★ 不能直接用 <c>VideoList.AppendDistinct</c> —— 那个是按 <c>Bvid</c> 去重的,
    ///   而番剧**没有 bvid**(它按 season_id 寻址), 拿 Bvid 去比会把每一条都当成"新的",
    ///   等于完全没去重。所以这里按 season_id 自己写一份。
    /// </summary>
    private static void AppendBangumiDistinct(
        ObservableCollection<BangumiItem> target, System.Collections.Generic.IEnumerable<BangumiItem> items)
    {
        foreach (var it in items)
        {
            var dup = false;
            foreach (var existing in target)
            {
                if (existing.SeasonId == it.SeasonId) { dup = true; break; }
            }
            if (!dup) target.Add(it);
        }
    }

    /// <summary>
    /// 用户结果去重追加。
    /// ★ 用 mid 而不是 Bvid/season_id: 用户的唯一键就是 mid; 搜索排序在翻页之间可能变,
    ///   同一个账号偶尔会重复出现(与视频/番剧同款问题)。
    /// </summary>
    private static void AppendUserDistinct(
        ObservableCollection<SearchUserItem> target, System.Collections.Generic.IEnumerable<SearchUserItem> items)
    {
        foreach (var it in items)
        {
            var dup = false;
            foreach (var existing in target)
            {
                if (existing.Mid == it.Mid) { dup = true; break; }
            }
            if (!dup) target.Add(it);
        }
    }

    /// <summary>是否为初始空状态(未搜索过)</summary>
    public bool IsIdle => !Searching && _lastKeyword == null
                          && Results.Count == 0 && BangumiResults.Count == 0 && UserResults.Count == 0;

    // ---------------- 搜索历史 ----------------

    /// <summary>搜索历史, 新的在前。空关键词时在搜索框下面展示成标签。</summary>
    public ObservableCollection<string> History => Svc.SearchHistory.Items;

    /// <summary>
    /// 要不要显示搜索历史条。
    /// 判据是"输入框空着"而不是"有没有搜过" —— 搜过一次之后把框清空, 历史应该还在手边。
    /// </summary>
    public bool ShowHistoryStrip
        => _keyword.Trim().Length == 0 && Svc.SearchHistory.Items.Count > 0;

    /// <summary>
    /// 内容框里有没有搜索历史可显示(决定"搜索历史"那一段是否露出来)。
    ///
    /// ★ 2026-10-03 加: 内容框里现在还有"视频 / 直播间"类别标签, 所以**不能**再靠
    ///   "历史为空就不展开卡片"来省这块地方 —— 历史为空时应当只藏掉历史那一段,
    ///   类别标签照常露出来。见 SearchPage.OpenCard 的说明。
    /// </summary>
    public bool HasHistory => Svc.SearchHistory.Items.Count > 0;

    /// <summary>两个搜索入口共用的联想词状态(加载态/错误态/词条列表都在里面)。</summary>
    public SearchSuggestionService Suggestions => Svc.SearchSuggestions;

    /// <summary>
    /// 输入框里有词就显示联想词, 没有词才显示搜索历史 —— 两块同屏会让人不知道该点哪一块。
    /// 判据用 Trim 后的长度: 只敲空格不算"开始搜索"。
    /// </summary>
    public bool ShowSearchSuggestions => _keyword.Trim().Length > 0;

    /// <summary>没有输入词且确实有历史时, 才显示「搜索历史」那一段。</summary>
    public bool ShowSearchHistory => _keyword.Trim().Length == 0 && HasHistory;

    public ICommand UseHistoryCommand { get; }
    public ICommand UseSuggestionCommand { get; }
    public ICommand RetrySuggestionsCommand { get; }
    public ICommand RemoveHistoryCommand { get; }
    public ICommand ClearHistoryCommand { get; }

    public ICommand SearchCommand { get; }
    public ICommand LoadMoreCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand OpenWebSearchCommand { get; }

    /// <summary>
    /// "结果被整批换掉了, 请把结果区滚回顶部"。
    ///
    /// ★★★ 2026-11-28(用户报"再次点击搜索后会不断触发下拉刷新视频"):
    ///   新一次搜索 / 换类别之后, 用户可能还停在上一次的滚动位置。新结果往往更短,
    ///   ScrollViewer 会把越界偏移**夹回底部** —— 那一拍正好命中"离底很近",
    ///   自动补页于是被反复触发, 看起来就是页面自己在不停加载。
    ///   滚回顶部是"换了一批内容"语义下唯一确定的落点(与首页刷新同款做法)。
    /// ★ 滚动位置是视图的事, 所以这里只发信号, 由 SearchPage 去滚(与 FavoritesViewModel 同一分工)。
    /// </summary>
    public event Action? ScrollToTopRequested;

    public SearchViewModel()
    {
        // ★ 初始类别来自设置(上次停在哪个 tab), 所以要把四个投影属性各通知一次 ——
        //   否则 RadioButton 组的 IsChecked 全绑到 false, 界面表现为"四个 tab 一个都没选"。
        //   (XAML 里四个按钮都没写 IsChecked="True", 选中态完全靠这些绑定。)
        // ★ 三个列表的显隐投影也必须通知, 见 Kind setter 里的说明。
        OnPropertyChanged(nameof(IsVideoKind));
        OnPropertyChanged(nameof(IsLiveKind));
        OnPropertyChanged(nameof(IsBangumiKind));
        OnPropertyChanged(nameof(IsUserKind));
        OnPropertyChanged(nameof(IsArticleKind));
        OnPropertyChanged(nameof(IsBangumiSearch));
        OnPropertyChanged(nameof(IsUserSearch));
        OnPropertyChanged(nameof(IsVideoSearch));
        OnPropertyChanged(nameof(ShowVideoSort));
        OnPropertyChanged(nameof(IdleHint));
        OnPropertyChanged(nameof(ResultCount));

        // 骨架屏(2026-12-13): 三个结果列表的增删都要重算 ShowSkeleton。
        // ★ 挂集合而不是逐个"清空/追加之后手动通知": 结果写入分散在搜索、加载更多、
        //   类别切换三处, 逐点补必漏。
        Results.CollectionChanged += OnSkeletonResultsChanged;
        BangumiResults.CollectionChanged += OnSkeletonResultsChanged;
        UserResults.CollectionChanged += OnSkeletonResultsChanged;

        SearchCommand = new AsyncRelayCommand(SearchAsync, () => !string.IsNullOrWhiteSpace(Keyword));
        LoadMoreCommand = new AsyncRelayCommand(LoadMoreAsync);
        RetryCommand = new AsyncRelayCommand(() => SearchAsync(_lastKeyword ?? Keyword.Trim()));
        OpenWebSearchCommand = new RelayCommand(() =>
            Svc.Navigate?.OpenWebViewWindow(
                // 网页版的搜索类型也分视频/直播/番剧/用户, 跟着当前类别走才对得上
                (_kind switch
                 {
                     ContentKind.Live => "https://search.bilibili.com/live?keyword=",
                     ContentKind.Bangumi => "https://search.bilibili.com/bangumi?keyword=",
                     ContentKind.User => "https://search.bilibili.com/upuser?keyword=",
                     ContentKind.Article => "https://search.bilibili.com/article?keyword=",
                     _ => "https://search.bilibili.com/all?keyword="
                 }) + Uri.EscapeDataString(_lastKeyword ?? ""),
                "搜索 - 网页版"));

        // 点历史标签 / 点联想词 = 填回关键词再搜一次, 两者走同一条路径
        UseHistoryCommand = new RelayCommand(p => UseTerm(p as string));
        UseSuggestionCommand = new RelayCommand(p => UseTerm(p as string));
        RetrySuggestionsCommand = new RelayCommand(() => Svc.SearchSuggestions.Retry());
        RemoveHistoryCommand = new RelayCommand(p => { if (p is string kw) Svc.SearchHistory.Remove(kw); });
        ClearHistoryCommand = new RelayCommand(() => Svc.SearchHistory.Clear());
        // 增删/清空历史都会改变"要不要显示这一条", 也可能让历史变空
        Svc.SearchHistory.Changed += () =>
        {
            OnPropertyChanged(nameof(ShowHistoryStrip));
            OnPropertyChanged(nameof(HasHistory));
            OnPropertyChanged(nameof(ShowSearchHistory));
        };
    }

    /// <summary>关键字变化时刷新搜索按钮可用性</summary>
    public void OnKeywordChanged()
        => ((AsyncRelayCommand)SearchCommand).RaiseCanExecuteChanged();

    public Task SearchAsync() => SearchAsync(Keyword.Trim());

    /// <summary>
    /// 搜索卡重新展开时补一次联想词。
    ///
    /// ★ 选中词条后列表会被清空(见 UseTerm), 而关键词还留在输入框里; 只靠 Keyword setter
    ///   不会再触发(值没变), 卡片再打开就会误显示"暂无联想词"。展开时按当前词补一次。
    /// </summary>
    public void RefreshSuggestions() => Svc.SearchSuggestions.Update(_keyword);

    /// <summary>
    /// 用给定词搜索(历史标签 / 联想词共用)。
    ///
    /// ★ 选中后立刻清空联想词: Keyword setter 会把这个选中词当成新输入再问一次联想,
    ///   而卡片马上要收起, 那次请求没有意义。Clear 会连同在途防抖一起取消。
    /// </summary>
    private void UseTerm(string? term)
    {
        if (term is null || term.Trim().Length == 0) return;
        Keyword = term;   // setter 里会把联想区切回历史/空态
        Svc.SearchSuggestions.Clear();
        _ = SearchAsync();
    }

    private async Task SearchAsync(string kw, bool recordHistory = true)
    {
        if (kw.Length == 0) return;

        // 新的一代: 在这之前发出的搜索/翻页请求回来时都会被丢掉(见 _generation)
        _generation++;
        var gen = _generation;

        Searching = true;
        Error = "";
        Blocked = false;
        _page = 1;
        HasMore = false;
        LoadingMore = false;
        _lastKeyword = kw;
        // ★★★ 2026-11-28(用户报"再次点击搜索后会不断触发下拉刷新视频"):
        //   旧结果必须在**发起请求之前**就清掉, 不能等响应回来再清 ——
        //   否则请求在飞的这段时间里, 旧内容还撑着 ScrollableHeight, 而滚动偏移仍停在上一次
        //   的位置; 响应回来一换批、内容变短, 偏移被夹回底部, 那一拍的 ScrollChanged
        //   就命中"离底很近" ⇒ 自动补页被反复触发(页面自己不停加载)。
        //   先清空 + 通知视图滚回顶部, 这个中间态就不存在了。
        Results.Clear();
        BangumiResults.Clear();
        UserResults.Clear();
        OnPropertyChanged(nameof(ResultCount));
        ScrollToTopRequested?.Invoke();
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(ShowVideoSort));
        // 记进搜索历史(去重后挪到最前)。放在发起请求之前 ——
        // 被风控拦下的搜索也算"我搜过", 用户往往正是要照着重试一次。
        // ★ 排序切换走 recordHistory: false(见 SetVideoSort): 关键词本来就已在历史里。
        if (recordHistory) Svc.SearchHistory.Add(kw);

        try
        {
            var data = await Svc.Api.SearchAsync(kw, _page, _kind, _videoOrder);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen != _generation) return;   // 已经有更新的一次搜索接管了, 这份结果作废
                Searching = false;
                // ★ 列表在 SearchAsync 开头就已经清空了(见那段说明), 这里不再重复 Clear ——
                //   清两次只会多触发一轮集合通知/布局。
                // ★ 三套集合按类别分流: 番剧在 data.BangumiItems、用户在 data.UserItems,
                //   都不在 data.Items 里。灌错集合的后果是"界面一片空白 / 点开走错路"。
                if (IsBangumiSearch) AppendBangumiDistinct(BangumiResults, data.BangumiItems);
                else if (IsUserSearch) AppendUserDistinct(UserResults, data.UserItems);
                else
                {
                    VideoList.AppendDistinct(Results, data.Items);
                    // 搜索接口不带 is_followed: 卡片先出来, 再异步补「已关注」标签
                    MarkFollowedAuthorsAsync(data.Items, gen).Forget();
                }
                HasMore = data.HasMore;
                Blocked = data.Blocked;
                Error = data.Error ?? "";
                OnPropertyChanged(nameof(ResultCount));

                if (data.Blocked)
                {
                    // 被风控: 提示并给出网页搜索入口
                    Svc.Toast.Show("搜索被风控拦截, 试试网页版搜索");
                }
            });
        }
        catch (Exception ex)
        {
            if (gen != _generation) return;
            Searching = false;
            Error = ex.Message;
        }
    }

    /// <summary>
    /// 翻下一页。**由搜索页滚到底部自动调用**(见 SearchPage.OnResultScrollChanged), 手动
    /// 「加载更多」按钮也走它。
    /// </summary>
    public async Task LoadMoreAsync()
    {
        if (LoadingMore || Searching || !HasMore || Blocked || _lastKeyword == null) return;

        var gen = _generation;
        var next = _page + 1;      // ★ 页码**成功之后**才推进: 失败/异常时留在原页, 下次重试的是同一页
        LoadingMore = true;
        try
        {
            var data = await Svc.Api.SearchAsync(_lastKeyword, next, _kind, _videoOrder);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen != _generation) return;   // 翻页途中又搜了一次 → 这一页属于上一次搜索, 丢掉
                LoadingMore = false;
                if (data.Blocked || !string.IsNullOrEmpty(data.Error))
                {
                    // 失败要说出来: 以前这里只更新 HasMore, 风控/报错完全是静默的
                    Blocked = data.Blocked;
                    Error = data.Error ?? "加载更多失败";
                    return;
                }
                _page = next;
                // ★ 同样按类别分流(见 SearchAsync 里那条注释): 翻页追加的也是各自那个集合。
                if (IsBangumiSearch) AppendBangumiDistinct(BangumiResults, data.BangumiItems);
                else if (IsUserSearch) AppendUserDistinct(UserResults, data.UserItems);
                else
                {
                    VideoList.AppendDistinct(Results, data.Items);   // ★ 去重: 搜索排序会变, 同一稿件可能又给一遍
                    MarkFollowedAuthorsAsync(data.Items, gen).Forget();
                }
                HasMore = data.HasMore;
                OnPropertyChanged(nameof(ResultCount));
            });
        }
        catch (Exception ex)
        {
            if (gen != _generation) return;
            LoadingMore = false;
            Error = ex.Message;
        }
    }

    /// <summary>
    /// 结果展示后, 异步给卡片补「已关注」标签(2026-11-14)。
    ///
    /// 搜索接口(search/type)不下发 `is_followed`, 只能拿本页作者的 mid 去
    /// `/x/relation/relations` 批量问一次。由此有两个约束:
    ///   · **不挡结果**: 卡片先出来, 关注状态回来后再改 IsAuthorFollowed ——
    ///     VideoItem 带 INPC, 标签会自己出现, 不需要重刷列表;
    ///   · **按代次丢弃**: 重搜/翻页期间旧请求才回来时, 那批条目可能已经不在列表里, 直接跳过。
    /// 失败静默: 未登录时这个接口本来就是 -101, 标签只是装饰, 不能打断搜索。
    /// </summary>
    private async Task MarkFollowedAuthorsAsync(IReadOnlyList<VideoItem> items, int generation)
    {
        if (!Svc.Session.HasLogin || items.Count == 0) return;

        var mids = items.Where(i => i.OwnerMid > 0)
                        .Select(i => i.OwnerMid)
                        .Distinct()
                        .ToList();
        if (mids.Count == 0) return;

        var (ok, _, followed) = await Svc.Api.GetFollowedMidsAsync(mids);
        if (!ok || followed.Count == 0) return;

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (generation != _generation) return;
            foreach (var item in items)
            {
                // 只置 true: 搜索条目初始都是 false, 没有"取消关注"需要同步回去的场景。
                if (followed.Contains(item.OwnerMid)) item.IsAuthorFollowed = true;
            }
        });
    }
}
