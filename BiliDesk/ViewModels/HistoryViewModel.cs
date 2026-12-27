using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views.Windows;

namespace BiliDesk.ViewModels;

/// <summary>
/// 历史页 ViewModel —— 只看 B 站账号的**云端历史**。
///
/// 本机历史(`history.json`)已整体移除: 观看记录本来就跟着账号走, 本机再存一份只会和云端对不上,
/// 还要额外维护"本机 / 云端"两套界面。注意播放时的**进度上报仍然保留**(`Svc.HistorySync`),
/// 那是往云端写的, 和本机存储是两码事。
///
/// 时间轴(今天 / 昨天 / 近一周 / 更早)也一并移除了, 列表直接按接口顺序(新的在前)铺开。
///
/// 这一版新增了**编辑模式**: 进入后可多选, 支持"删除所选"和"清空全部" ——
/// 两个动作都对应 B 站自己的接口(x/v2/history/delete 与 x/v2/history/clear), 不是本地假删。
/// </summary>
public class HistoryViewModel : VideoListSelectionViewModel
{
    private bool _loading;
    private bool _loadingMore;
    /// <summary>进入页面的静默刷新在途: 不点亮 Loading, 也不重复发起第二次静默刷新</summary>
    private bool _silentRefreshing;
    // 初值给 true: 界面用"!HasMore"显示"已经到底啦", 若默认 false, 首次加载和报错时
    // 都会在加载动画/错误提示上叠一块"已经到底啦"。只有成功拿到一页之后才由数据决定它。
    private bool _hasMore = true;
    private string _error = "";
    private int _pn;

    private bool _isEditMode;
    private bool _busy;
    private string _busyText = "";

    // ------------------------------------------------------------ 搜索

    /// <summary>搜索框里的原始文本(绑定用, 输入即触发 250ms 防抖)。</summary>
    private string _searchText = "";

    /// <summary>真正生效的关键词拆分结果(空格/逗号分隔 = AND), 判定新加载条目时用。</summary>
    private string[] _searchTerms = Array.Empty<string>();

    private readonly DispatcherTimer _searchDebounce;

    /// <summary>搜索代次: 每换一次关键词 +1, 让在途的"继续翻页找命中"立即作废。</summary>
    private int _searchGen;

    private bool _searchingDeeper;

    /// <summary>
    /// 搜索框文本。输入后 250ms 才真正过滤 —— 每敲一个字都改一遍几百上千条卡片的
    /// 可见性, 不防抖的话 IME 组字期间会连续触发布局。
    /// </summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value)) return;
            // 不在每个按键上 RaiseSearchState: 那会为每一次按键全表扫一遍命中数(深翻后动辄上千条),
            // 而关键词此刻还没生效(要等防抖), 算出来的只是上一次的结果 —— 既费 CPU 又会把计数刷成跳动的中间值。
            // 计数 / 空态 / 到底提示统一由防抖到点后的 ApplySearch 刷新。
            _searchDebounce.Stop();
            // 清空关键词立刻恢复整墙(不等防抖) —— 否则会看到"搜索框已经空了, 卡片还少着"
            if (value.Trim().Length == 0) ApplySearch();
            else _searchDebounce.Start();
        }
    }

    public bool HasSearch => _searchText.Trim().Length > 0;

    /// <summary>
    /// 当前命中的条数(未搜索时就是已加载条数)。
    /// 搜索时叠上全局屏蔽: 被屏蔽的记录用户看不见, 不该算进"找到 N 条"。
    /// </summary>
    public int SearchMatchCount => _searchTerms.Length == 0
        ? Entries.Count
        : FilterService.Visible(Entries).Count(x => x.IsSearchMatch);

    /// <summary>标题旁的数字: 搜索时显示命中数, 平时显示已加载条数。</summary>
    public string HeaderCountText => HasSearch ? $" · 找到 {SearchMatchCount} 条" : $" ({TotalCount})";

    /// <summary>正在为"零命中"继续往下翻页找(界面上给一行说明, 别让用户以为卡住了)</summary>
    public bool SearchingDeeper
    {
        get => _searchingDeeper;
        private set
        {
            if (!SetProperty(ref _searchingDeeper, value)) return;
            OnPropertyChanged(nameof(ShowNoMatch));
            OnPropertyChanged(nameof(ShowLoadingMoreRow));
        }
    }

    /// <summary>
    /// 底部「加载中…」那一行要不要显示。
    ///
    /// 深翻搜索时每个分页都会把 <see cref="LoadingMore"/> 点亮一次,
    /// 而 <see cref="SearchingDeeper"/> 同时立着 —— 两行"加载中 / 正在更早的记录中查找"
    /// 会一上一下轮流闪。深翻期间只留后一行。
    /// </summary>
    public bool ShowLoadingMoreRow => LoadingMore && !SearchingDeeper;

    /// <summary>
    /// 首屏骨架: 正在同步、而且一条历史都没有。
    /// 搜索深翻(SearchingDeeper)不显示骨架: 那时列表里是"筛过但零命中"的结果,
    /// 该看到的是底部那行「正在更早的记录中查找…」(见 ShowLoadingMoreRow 的注释),
    /// 把整页换成灰块会让人以为搜索被取消了。
    /// </summary>
    public bool ShowSkeleton => SkeletonPolicy.ShouldShow(Loading, Entries.Count);

    /// <summary>
    /// 搜索零命中时的空态。必须等"继续翻页找"结束再显示: 关键词可能在很靠后的记录里,
    /// 一搜不到就弹"没有匹配"会让人以为历史里真的没有。
    /// </summary>
    public bool ShowNoMatch => HasSearch && !SearchingDeeper && !Loading
                               && Error.Length == 0 && SearchMatchCount == 0;

    public string NoMatchHint => HasMore
        ? $"已在最近 {Entries.Count} 条记录中查找，关闭搜索后下滑加载更多可继续找"
        : "换个关键词试试";

    /// <summary>底部"已经到底啦": 搜索中不显示(列表里可能一条都没命中, 那句话会误导)。</summary>
    public bool ShowEndOfList => !HasSearch && !HasMore;

    // ------------------------------------------------------------ 类别(视频 / 直播间)

    private ContentKind _kind = ContentKind.Video;

    /// <summary>
    /// 当前看的是视频历史还是直播/专栏历史。
    ///
    /// 直播历史与视频历史是同一页面的不同类别(顶部 tag 切换), 而不是两个页面。
    /// 数据来自两个不同接口(视频走 /x/v2/history, 直播走 /x/web-interface/history/cursor?type=live,
    /// 见 ApiClient.GetLiveHistoryAsync 的说明), 所以切换时必须重新拉 —— 不能像普通过滤那样
    /// 只在已有数据里筛。
    /// </summary>
    public ContentKind Kind
    {
        get => _kind;
        set
        {
            if (!SetProperty(ref _kind, value)) return;
            OnPropertyChanged(nameof(IsVideoKind));
            OnPropertyChanged(nameof(IsLiveKind));
            OnPropertyChanged(nameof(IsArticleKind));
            OnPropertyChanged(nameof(EmptyText));
            // 换类别 = 换一整套数据: 清掉旧类别的内容重新加载。
            // 编辑模式一并退出 —— 勾选状态属于"上一批记录", 留着会让"删除所选"删错东西。
            IsEditMode = false;
            // 先让在途的那次加载作废(否则它回来会把旧类别的数据填进新类别的列表),
            // 再清一次 Loading/LoadingMore —— 防重入那道闸看到它们还立着就会直接返回。
            BumpGeneration();
            // 换类别 = 换一整套数据: 在途的"继续翻页找命中"同样作废(关键词保留, 新数据照样过滤)
            _searchGen++;
            SearchingDeeper = false;
            Loading = false;
            LoadingMore = false;
            _ = LoadAsync(reset: true);
        }
    }

    /// <summary>XAML 里两个 RadioButton 的绑定(IsChecked 只支持 bool, 所以给两个派生属性)</summary>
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

    /// <summary>专栏历史。与视频/直播同一个 cursor 接口的第三个 type。</summary>
    public bool IsArticleKind
    {
        get => _kind == ContentKind.Article;
        set { if (value) Kind = ContentKind.Article; }
    }

    /// <summary>空列表时的提示语(三类内容说法不同)</summary>
    public string EmptyText => _kind switch
    {
        ContentKind.Live => "云端没有直播观看记录",
        ContentKind.Article => "云端没有专栏阅读记录",
        _ => "云端没有观看记录"
    };

    /// <summary>
    /// 加载代次。每次"从头加载"(切类别 / 点刷新) +1, 请求回来时代次对不上就整包丢弃。
    ///
    /// 为什么必须有:
    ///   ① `LoadAsync` 开头有防重入(`if (Loading || LoadingMore) return;`)。切换类别时若上一类
    ///      还在飞, 新的那次会直接返回 —— 列表里留着上一类的内容, 而顶部的 tag 已经切过去了;
    ///   ② 就算不返回, `await` 之后那段过滤/分页用的是 `_kind` 的当前值。类别在请求途中被改掉时,
    ///      就会拿新类别去过滤旧类别的响应。
    ///   用代次把"这一次加载属于哪一代"钉住, 上面两种错配都消失。
    /// </summary>
    private int _generation;

    /// <summary>把当前代次 +1, 让在途的加载结果作废</summary>
    private void BumpGeneration() => _generation++;


    /// <summary>云端历史条目(接口顺序, 新的在前)。分页追加。</summary>
    public ObservableCollection<VideoItem> Entries { get; } = new();

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            OnPropertyChanged(nameof(ShowNoMatch));
            OnPropertyChanged(nameof(ShowSkeleton));
        }
    }

    public bool LoadingMore
    {
        get => _loadingMore;
        private set
        {
            if (!SetProperty(ref _loadingMore, value)) return;
            OnPropertyChanged(nameof(ShowLoadingMoreRow));
        }
    }

    public bool HasMore
    {
        get => _hasMore;
        private set
        {
            if (!SetProperty(ref _hasMore, value)) return;
            OnPropertyChanged(nameof(ShowEndOfList));
            OnPropertyChanged(nameof(NoMatchHint));
        }
    }
    public string Error
    {
        get => _error;
        private set
        {
            if (!SetProperty(ref _error, value)) return;
            OnPropertyChanged(nameof(ShowNoMatch));
        }
    }

    /// <summary>是否处于编辑模式(每行出现复选框, 顶部换成操作条)</summary>
    public bool IsEditMode
    {
        get => _isEditMode;
        private set
        {
            if (!SetProperty(ref _isEditMode, value)) return;
            OnPropertyChanged(nameof(ShowNoMatch));
            // 退出编辑模式时把选择清掉, 免得下次进来还留着上次的勾
            if (!value) ClearSelection();
        }
    }

    /// <summary>正在执行删除/清空: 期间禁用操作按钮, 避免重复点击把同一批删两遍</summary>
    public bool Busy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value)) OnPropertyChanged(nameof(CanOperate));
        }
    }

    /// <summary>操作进度文案(如"正在删除 3/10…")</summary>
    public string BusyText { get => _busyText; private set => SetProperty(ref _busyText, value); }


    // ------------------------------------------------------------ 选择状态
    // 选中态派生属性(SelectedCount / TotalCount / HasSelection / AllSelected /
    // SelectedText / SelectAllText)与批量改选、集合增删时挂退 PropertyChanged 的逻辑
    // 全部来自基类 VideoListSelectionViewModel, 这里只留历史页自己特有的部分。

    protected override ObservableCollection<VideoItem> SelectionSource => Entries;

    // ------------------------------------------------------------ 加载

    /// <summary>删除按钮是否可用</summary>
    public bool CanOperate => !Busy;

    public ICommand ReloadCommand { get; }
    public ICommand ToggleEditCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand DeleteSelectedCommand { get; }
    public ICommand ClearAllCommand { get; }

    public HistoryViewModel()
    {
        ReloadCommand = new RelayCommand(() => _ = LoadAsync(reset: true));

        // 骨架屏: 条目增删都要重算 ShowSkeleton(加载/清空/追加都走集合)
        Entries.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowSkeleton));

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            ApplySearch();
        };

        ToggleEditCommand = new RelayCommand(() =>
        {
            if (Busy) return;
            IsEditMode = !IsEditMode;
        });

        // 全选 / 取消全选做成同一个按钮: 已经是全选状态时点它就是取消。
        // 只作用于**当前可见项** —— 被屏蔽掉的记录用户看不见, 不该被"全选"带走。
        SelectAllCommand = new RelayCommand(() =>
        {
            if (Busy) return;
            SetSelectionBulk(VisibleItems(), !AllSelected);
        });

        DeleteSelectedCommand = new AsyncRelayCommand(DeleteSelectedAsync);
        ClearAllCommand = new AsyncRelayCommand(ClearAllAsync);

        // 条数变化要同步到界面上的计数与"全选"按钮文案。
        // 只能监听**增删**, IsSelected 的变化得逐条监听 —— 集合本身不会因此收到通知。
        HookSelectionSource();
    }

    // ------------------------------------------------------------ 加载

    /// <summary>手动刷新 / 换类别等场景: 从头加载并立即清空旧列表(会让骨架/空态先出现)。</summary>
    public Task LoadAsync(bool reset) => LoadAsync(reset, keepExisting: false, preempt: false, silent: false);

    /// <summary>
    /// 再次进入页面时的自动刷新: 从头拉第一页, 成功之前保留旧列表(不闪骨架)。
    /// 在途的翻页/刷新请求会作废, 不能被 <c>Loading || LoadingMore</c> 的防重入直接挡掉。
    /// 同一次返回还没落地时又切回来(连点进去/退出): 沿用在途那次, 不再叠第二个请求。
    /// </summary>
    public async Task RefreshOnEnterAsync()
    {
        if (Busy || _silentRefreshing) return;
        if (!Svc.Session.HasLogin || Entries.Count == 0)
        {
            await LoadAsync(reset: true);
            return;
        }

        _silentRefreshing = true;
        try
        {
            await LoadAsync(reset: true, keepExisting: true, preempt: true, silent: true);
        }
        finally
        {
            _silentRefreshing = false;
        }
    }

    private async Task LoadAsync(bool reset, bool keepExisting, bool preempt, bool silent)
    {
        if (!Svc.Session.HasLogin)
        {
            Error = "云端历史需要登录后查看";
            return;
        }
        // 防重入: 滚动到接近底部的事件会连续来好几次, 不挡住就会并发发同一页。
        // 进入页面的整页刷新例外: 它要接管在途请求(旧响应会被 _generation 判掉)。
        if (Loading || LoadingMore)
        {
            if (!preempt) return;
            Loading = false;
            LoadingMore = false;
        }

        var previousPn = _pn;
        if (reset)
        {
            _pn = 1;
            if (!keepExisting) Entries.Clear();
            Error = "";
            // 静默刷新不点亮 Loading: 避免绑定到 Loading 的骨架/状态提示在切回页面时闪一下
            if (!silent) Loading = true;
            IsEditMode = false;
            // 清空列表 = 上一次搜索的"继续翻页找"也该作废(关键词保留, 新数据照样按它过滤)
            _searchGen++;
            SearchingDeeper = false;
            // 直播/专栏历史都是**游标式**接口: 重新从头拉之前必须把游标清掉,
            // 否则第 2 页会接着上次的位置。
            if (_kind == ContentKind.Live) Svc.Api.ResetLiveHistoryCursor();
            else if (_kind == ContentKind.Article) Svc.Api.ResetArticleHistoryCursor();
            // "从头加载"开启新的一代(见 _generation)。翻页不换代 —— 它属于同一批数据。
            BumpGeneration();
        }
        else
        {
            _pn++;
            LoadingMore = true;
        }

        // 把这一代用到的类别钉在局部变量里: await 之后不能再看 _kind ——
        // 请求在途时可能已经切到另一类了, 那样就会拿新类别去过滤旧响应(见 _generation)。
        var gen = _generation;
        var kind = _kind;
        var page = _pn;

        var (ok, err, items) = kind switch
        {
            ContentKind.Live => await Svc.Api.GetLiveHistoryAsync(page),
            ContentKind.Article => await Svc.Api.GetArticleHistoryAsync(page),
            _ => await Svc.Api.GetCloudHistoryAsync(page)
        };

        // 这一代已经被更新的一次加载取代了: 整包丢弃(别动 Loading —— 那是新那次的状态)
        if (gen != _generation) return;

        if (!silent)
        {
            Loading = false;
            LoadingMore = false;
        }

        if (ok && items != null)
        {
            // 视频按 bvid 过滤(没有 bvid 的条目播不了); 直播没有 bvid, 按房间号过滤。
            var next = new List<VideoItem>();
            foreach (var it in items.Where(x => kind switch
                     {
                         ContentKind.Live => x.RoomId > 0,
                         ContentKind.Article => x.IsArticle,
                         _ => !string.IsNullOrEmpty(x.Bvid)
                     }))
            {
                // 搜索中追加进来的条目先标好命中态 —— 卡片容器一生成就是对的,
                // 不会先"露一下再消失"。
                it.IsSearchMatch = MatchesCurrent(it);
                next.Add(it);
            }

            // 静默刷新且最新一页与已有列表开头完全一致: 不重灌集合, 卡片墙不用整批重建。
            // 用前缀比较: 用户下滑加载过多页时, 旧列表比新首页长, 只要开头没变就保留全部已加载页。
            var same = keepExisting && Entries.Count >= next.Count;
            if (same)
            {
                for (var i = 0; i < next.Count; i++)
                {
                    if (!SameEntry(Entries[i], next[i]))
                    {
                        same = false;
                        break;
                    }
                }
            }

            if (!same)
            {
                // 整页一次性灌入(RunBulkSourceEdit): 逐条 Add 会每条都重算一遍可见项与
                // 搜索计数, 一页 30 条 = 30 遍全表扫描; 深翻 10 页叠加就是卡顿的主要来源。
                // 静默刷新在拿到新数据后才替换旧列表: Clear + Add 在同一个同步块里完成,
                // DeferredFill 会把视图替换合并到下一拍, 中间没有白屏/骨架。
                RunBulkSourceEdit(() =>
                {
                    if (keepExisting) Entries.Clear();
                    foreach (var it in next) Entries.Add(it);
                });
            }
            // 视频一页 30 条、直播一页 20 条(见各自接口的 ps); 不满一页说明到底了。
            // 直播还有个额外信号: 游标归零时接口会返回空列表, 上面的 items.Count==0 就涵盖了。
            var pageSize = kind == ContentKind.Video ? 30 : 20;
            HasMore = items.Count >= pageSize;
            if (Entries.Count == 0) Error = EmptyText;
        }
        else
        {
            if (keepExisting && Entries.Count > 0)
            {
                // 静默刷新失败: 保留旧列表, 不把整页换成错误面板。
                // 视频历史按页码翻页, 恢复原页码即可继续下滑; 直播/专栏是游标式的,
                // 游标已在发起刷新时重置, 不能再按旧页码追加(会重复), 先停止继续加载。
                _pn = previousPn;
                if (kind != ContentKind.Video) HasMore = false;
            }
            else
            {
                Error = err ?? "加载失败";
                // 失败时不改 HasMore: 错误提示已经占屏, 再叠一个"已经到底啦"只会更乱。
                // 下次成功的加载会重新决定它。
            }
        }
        RaiseSelection();

        // 搜索零命中: 继续往下翻, 直到找到一条或到底(有上限)。在流里做而不是等用户滚 ——
        // 零命中时墙是空的, 没有滚动条, 用户根本没法"下滑加载更多"。
        if (HasSearch && SearchMatchCount == 0 && HasMore && !Loading && !LoadingMore)
            RequestDeepenSearch();
    }

    /// <summary>
    /// 自动刷新时判断条目是否一致: 只认条目身份(视频 bvid / 直播房间号 / 专栏 id),
    /// 标题或 UP 名有细微变化不值得整墙重建。
    /// </summary>
    private static bool SameEntry(VideoItem a, VideoItem b)
        => a.Bvid == b.Bvid
           && a.RoomId == b.RoomId
           && a.ArticleId == b.ArticleId;

    // ------------------------------------------------------------ 搜索

    /// <summary>
    /// 防抖时间到: 把关键词应用到**已有条目**上(不重建任何卡片, 见 VideoItem.IsSearchMatch)。
    ///
    /// 清空关键词等于一次性把几百张卡片重新参与排版, 单独一帧付清就是肉眼可见的冻结。所以拆成两步:
    ///   · 不命中的卡片立刻收起(收起很便宜: 0 尺寸, 不参与折行);
    ///   · 要恢复可见的按每帧 <see cref="RevealChunk"/> 张慢慢放出来(见 RevealMatchesAsync)。
    /// 观感是"卡片一批批回来", 输入与滚动全程不卡。
    /// </summary>
    private void ApplySearch()
    {
        _searchTerms = _searchText.Trim().Split(
            new[] { ' ', '　', ',' }, StringSplitOptions.RemoveEmptyEntries);

        // 每次换词都是一代新的搜索: 上一次"继续翻页找"与上一次分帧恢复都不再作数
        _searchGen++;
        var gen = _searchGen;

        var matches = 0;
        var needReveal = false;
        foreach (var it in Entries)
        {
            if (MatchesCurrent(it))
            {
                matches++;
                if (!it.IsSearchMatch) needReveal = true;
            }
            else if (it.IsSearchMatch)
            {
                // 收起是便宜的: WPF 对 Collapsed 只给 0 尺寸, 不参与折行
                it.IsSearchMatch = false;
            }
        }

        RaiseSearchState();
        RaiseSelection();

        // 深翻的调度:
        //  · 有关键词、零命中、还有下一页 → 交给 RequestDeepenSearch(关键词落定后才真翻);
        //  · 其余情况(清空 / 有命中 / 到底了 / 正在整页加载)立刻收掉指示器。
        // 这里不能无条件 `SearchingDeeper = false`: 连续输入时那会让
        // "正在更早的记录中查找…"每一代都熄灭再点亮一次, 造成闪烁。
        if (_searchTerms.Length > 0 && matches == 0 && HasMore && !Loading)
            RequestDeepenSearch();
        else
            SearchingDeeper = false;

        if (needReveal) _ = RevealMatchesAsync(gen);
    }

    /// <summary>分帧恢复时每帧放出多少张。按单帧预算取: 一张卡重测约 0.8ms, 12 张 ≈ 10ms。</summary>
    private const int RevealChunk = 12;

    /// <summary>
    /// 把命中的卡片按帧恢复可见(清空搜索 / 放宽关键词时用)。
    /// 从列表顶部往下放 —— 用户视线通常在上面, 上面的先回来, 下面的逐步补。
    /// 换关键词 / 刷新 / 切类别都会让代次失效, 这一轮立刻停手。
    /// </summary>
    private async Task RevealMatchesAsync(int gen)
    {
        var shown = 0;
        for (var i = 0; i < Entries.Count && gen == _searchGen; i++)
        {
            var it = Entries[i];
            if (it.IsSearchMatch || !MatchesCurrent(it)) continue;

            it.IsSearchMatch = true;
            if (++shown < RevealChunk) continue;

            shown = 0;
            RaiseSearchState();
            RaiseSelection();
            // 用 Task.Delay 而不是 Dispatcher.Yield: Yield 的续体还排在 dispatcher 队列里,
            // 队列一空就立刻接着跑, 一帧之内仍可能把几百张全部放出来(等于没拆分)。
            // 走一次计时器消息, 中间必然能过渲染/输入。
            await Task.Delay(1);
        }

        if (gen != _searchGen) return;
        RaiseSearchState();
        RaiseSelection();
    }

    /// <summary>这条记录是否命中当前关键词(标题 / UP 主名, 忽略大小写; 多词 = AND)。</summary>
    private bool MatchesCurrent(VideoItem it)
    {
        if (_searchTerms.Length == 0) return true;
        foreach (var term in _searchTerms)
        {
            if (it.Title.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            if (it.Author.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 搜索零命中时继续翻页找的最大页数。
    /// 不能无限翻: 卡片墙是零虚拟化的, 每翻一页都会为隐藏条目生成一份卡片容器。
    /// 10 页(视频 300 条 / 直播 200 条)足以覆盖"最近在看"的范围, 再往前的交给
    /// "关闭搜索 → 下滑加载更多 → 再搜"(空态提示里写明了这条路)。
    /// </summary>
    private const int MaxSearchDeepenPages = 10;

    /// <summary>
    /// 深翻前等关键词"落定"的时间(防抖到点之后再等这一段)。
    /// 快速随意输入时, 每个 >250ms 的停顿都会触发一次防抖 ⇒ 一次深翻,
    /// 期间每代都在翻页、追加卡片、点亮/熄灭指示器 —— 既闪又卡。等一小段再翻,
    /// 连续输入时一页都不会翻, 只有真正停下来的那个关键词才去搜更早的记录。
    /// </summary>
    private const int SearchSettleMs = 220;

    /// <summary>是否已有一轮"继续往下翻找"在跑(同一时刻只允许一轮)。</summary>
    private bool _deepenRunning;

    /// <summary>在跑的那一轮服务的是哪一代关键词(用于判断新请求是不是"换词了")。</summary>
    private int _deepenServingGen = -1;

    /// <summary>在途一轮期间关键词变了: 等它退出后用新关键词再跑一轮。</summary>
    private bool _deepenPending;

    /// <summary>
    /// 请求"继续往下翻找"。重复调用是安全的 —— 在途时不重复开轮,
    /// 只有在关键词真的换了一代时才登记接力。
    /// </summary>
    private void RequestDeepenSearch()
    {
        if (!HasSearch) return;

        if (!_deepenRunning)
        {
            if (NeedDeepen(_searchGen)) _ = DeepenSearchAsync(_searchGen);
            return;
        }

        // 同一代关键词的重复请求(每翻完一页 LoadAsync 尾部都会来一次)必须忽略,
        // 否则一轮翻满 10 页后又从头再来, 卡片墙会无限增长。
        // 只有"关键词换了一代"才登记接力, 交给当前这轮退出时处理。
        if (_deepenServingGen != _searchGen) _deepenPending = true;
    }

    /// <summary>这一代关键词现在还值得翻页找吗</summary>
    private bool NeedDeepen(int gen)
        => gen == _searchGen && HasSearch && HasMore
           && !Loading && !LoadingMore
           && SearchMatchCount == 0;

    private async Task DeepenSearchAsync(int gen)
    {
        _deepenRunning = true;
        _deepenServingGen = gen;
        _deepenPending = false;
        try
        {
            // 先判断清楚再点亮指示器: 正在整页加载 / 已经到底时不该闪一下"正在查找"
            if (!NeedDeepen(gen)) return;
            SearchingDeeper = true;

            // 等关键词落定。用户继续输入 ⇒ _searchGen 变了, 这里直接退出(一页都不翻)。
            await Task.Delay(SearchSettleMs);
            if (!NeedDeepen(gen)) return;

            for (var i = 0; i < MaxSearchDeepenPages; i++)
            {
                if (!NeedDeepen(gen)) return;

                await LoadAsync(reset: false);

                // 关键词 / 类别在这一页的请求途中变了: 这页属于旧搜索, 不再继续
                if (gen != _searchGen || !HasSearch) return;
                if (SearchMatchCount > 0) return;
                if (!HasMore) return;
            }
        }
        finally
        {
            _deepenRunning = false;
            _deepenServingGen = -1;

            // 只有这一轮仍属于当前关键词才收指示器。关键词已经换了的话,
            // 接力那轮马上会重新点亮它 —— 先灭再亮就是肉眼看到的闪烁。
            if (gen == _searchGen)
            {
                SearchingDeeper = false;
                RaiseSearchState();
            }

            if (_deepenPending)
            {
                _deepenPending = false;
                if (NeedDeepen(_searchGen))
                {
                    _ = DeepenSearchAsync(_searchGen);
                }
                else
                {
                    SearchingDeeper = false;
                    RaiseSearchState();
                }
            }
        }
    }

    /// <summary>刷新搜索相关的派生属性(命中数 / 空态 / 底部提示)。</summary>
    private void RaiseSearchState()
    {
        OnPropertyChanged(nameof(HasSearch));
        OnPropertyChanged(nameof(SearchMatchCount));
        OnPropertyChanged(nameof(HeaderCountText));
        OnPropertyChanged(nameof(ShowNoMatch));
        OnPropertyChanged(nameof(NoMatchHint));
        OnPropertyChanged(nameof(ShowEndOfList));
    }

    /// <summary>选择态的派生属性更新时, 顺带刷新搜索计数(命中数与标题/空态都跟它走)。</summary>
    protected override void RaiseSelectionExtra() => RaiseSearchState();

    /// <summary>搜索与全局屏蔽一起决定"哪些条目是用户看得见的" —— 全选/删除只作用于这一批。</summary>
    protected override bool IsItemVisible(VideoItem item) => item.IsSearchMatch;

    // ------------------------------------------------------------ 删除 / 清空

    /// <summary>
    /// 删除选中的记录。
    ///
    /// 接口是**单条**删除(只认一个 kid), 所以这里逐条调 —— 好在用户手选的条数不会太多。
    /// 每条成功才从列表里移除: 某一条失败时不要把它一起抹掉, 否则界面上看起来删掉了,
    /// 下次同步又冒出来。
    /// </summary>
    private async Task DeleteSelectedAsync()
    {
        if (Busy) return;
        var targets = VisibleItems().Where(x => x.IsSelected).ToList();
        if (targets.Count == 0)
        {
            Svc.Toast.Show("还没有选择要删除的记录");
            return;
        }

        if (!ConfirmDialog.Show(
                $"确定要删除选中的 {targets.Count} 条观看记录吗?",
                "删除观看记录", "删除"))
            return;

        Busy = true;
        var done = 0;
        var fail = 0;
        try
        {
            foreach (var it in targets)
            {
                // 三类内容的目标 id 不同: 视频用 avid, 直播用房间号, 专栏用 ArticleId。
                // kid 前缀也跟着变(archive_/live_/article_), 见 ApiClient.DeleteHistoryAsync。
                // 用条目自己的类型而不是当前 _kind: targets 是进循环前就抓下来的快照,
                // 删除途中切了类别也不会删错类型(切类别时列表已清空, 这里是纯防御)。
                var itemKind = it.IsLive ? ContentKind.Live
                    : it.IsArticle ? ContentKind.Article
                    : ContentKind.Video;
                var targetId = it.IsLive ? it.RoomId
                    : it.IsArticle && long.TryParse(it.ArticleId, out var articleId) ? articleId
                    : it.Aid;
                if (targetId <= 0)
                {
                    // 缺 id 时列表接口给不出 kid, 只能跳过 —— 说清楚是哪一条, 不要静默略过
                    fail++;
                    continue;
                }
                BusyText = $"正在删除 {done + fail + 1}/{targets.Count}…";
                var (ok, _) = await Svc.Api.DeleteHistoryAsync(targetId, itemKind);
                if (ok) { Entries.Remove(it); done++; }
                else fail++;
            }
        }
        finally
        {
            Busy = false;
            BusyText = "";
        }

        if (fail == 0) Svc.Toast.Show($"已删除 {done} 条记录");
        else if (done == 0) Svc.Toast.Show("删除失败, 请稍后重试");
        else Svc.Toast.Show($"已删除 {done} 条, {fail} 条失败");

        // 删完如果列表空了, 给个空状态提示, 免得留一片空白
        if (Entries.Count == 0) Error = EmptyText;
    }

    /// <summary>
    /// 清空全部云端历史。走的是 B 站自己的"清空历史记录"接口, 一次请求删干净,
    /// 不需要先拉全部条目再逐条删。
    /// </summary>
    private async Task ClearAllAsync()
    {
        if (Busy) return;
        if (Entries.Count == 0 && !HasMore)
        {
            Svc.Toast.Show("历史已经是空的");
            return;
        }

        // 双重确认: 这个动作在服务端不可撤销。
        // 说明必须写"全部"而不是"当前这一类": /x/v2/history/clear 是账号级的清空接口,
        // 没有按类型分的参数, 所以它会连视频带直播一起清掉。含糊其辞会让用户在直播类别下
        // 以为只清直播记录 —— 那是数据损失。
        if (!ConfirmDialog.Show(
                "确定要清空全部云端观看历史吗?\n\n这会删除账号下所有观看记录(视频、直播与专栏都包含, 不只是当前已加载的), 且无法撤销。",
                "清空观看历史", "清空"))
            return;

        Busy = true;
        BusyText = "正在清空…";
        (bool ok, string? err) res;
        try
        {
            res = await Svc.Api.ClearHistoryAsync();
        }
        finally
        {
            Busy = false;
            BusyText = "";
        }

        if (!res.ok)
        {
            Svc.Toast.Show("清空失败: " + (res.err ?? "未知错误"));
            return;
        }

        Entries.Clear();
        HasMore = false;
        IsEditMode = false;
        Error = EmptyText;
        Svc.Toast.Show("已清空云端历史");
    }

    /// <summary>播放(页面代码后置调用)</summary>
    public void Play(VideoItem item)
    {
        if (item == null) return;
        // 直播记录走直播那条路(没有 bvid, 走视频路径会直接失败)
        if (item.IsLive)
        {
            Svc.Player.PlayLive(item.RoomId, item.Title);
            return;
        }
        if (string.IsNullOrEmpty(item.Bvid)) return;
        Svc.Player.PlayVideo(item.Bvid, item.Title);
    }
}
