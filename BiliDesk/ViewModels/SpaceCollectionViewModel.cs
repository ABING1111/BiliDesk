using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// 「合集 / 系列」详情页 ViewModel。
///
/// 合集与系列共用这一个页面: 列表接口不同(seasons_archives_list / series/archives),
/// 但翻页、页码栏、视频卡片完全一致, 由 <see cref="SpaceCollectionItem.Kind"/> 决定走哪条。
/// </summary>
public class SpaceCollectionViewModel : ObservableObject, IPagedViewModel
{
    private const int PageSize = 30;

    private readonly SpaceCollectionItem _item;
    private readonly string _upName;

    private int _currentPage = 1;
    private int _totalPages;
    private long _totalVideos;
    private bool _loading = true;
    private string _error = "";
    private bool _loadingPage;
    /// <summary>请求代次: 快速翻页时只认最后一次的结果</summary>
    private int _loadGen;

    public SpaceCollectionViewModel(SpaceCollectionItem item, string upName = "")
    {
        _item = item ?? throw new ArgumentNullException(nameof(item));
        _upName = upName ?? "";

        // 骨架屏(2026-12-13): 视频增删都要重算 ShowSkeleton
        Videos.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowSkeleton));

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        PrevPageCommand = new AsyncRelayCommand(() => GoToPageAsync(CurrentPage - 1));
        NextPageCommand = new AsyncRelayCommand(() => GoToPageAsync(CurrentPage + 1));
        SubscribeCommand = new AsyncRelayCommand(ToggleSubscribeAsync);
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
    }

    public ObservableCollection<VideoItem> Videos { get; } = new();
    public ObservableCollection<PageItem> PageItems { get; } = new();

    /// <summary>翻页后请求页面把列表滚回顶部(由 SpaceCollectionPage 订阅)</summary>
    public event Action? ScrollToTopRequested;

    // ---------------- 顶部信息 ----------------
    public string Title => _item.DisplayTitle;
    public string Cover => _item.Cover;
    public string Intro => _item.Intro;
    public bool HasIntro => !string.IsNullOrWhiteSpace(Intro);
    public string MetaLine => $"{_item.KindText} · {_item.CountText}";

    public string Summary => TotalVideos > 0
        ? $"共 {VideoItem.FormatCount(TotalVideos)} 个视频"
        : "视频列表";

    // ---------------- 加载 / 错误 ----------------
    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            OnPropertyChanged(nameof(ShowSkeleton));
        }
    }

    /// <summary>首屏骨架(2026-12-13): 正在拉合集、而且一个视频都没有。</summary>
    public bool ShowSkeleton => SkeletonPolicy.ShouldShow(Loading, Videos.Count);

    public string Error
    {
        get => _error;
        private set
        {
            if (!SetProperty(ref _error, value)) return;
            OnPropertyChanged(nameof(ShowErrorOverlay));
        }
    }

    /// <summary>只有列表为空时才用整块错误/空态提示盖住列表, 翻页失败不影响已显示的内容。</summary>
    public bool ShowErrorOverlay => Error.Length > 0 && Videos.Count == 0;

    // ---------------- 分页 ----------------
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
            OnPropertyChanged(nameof(Summary));
        }
    }

    public bool CanGoPrev => !_loadingPage && CurrentPage > 1;
    public bool CanGoNext => !_loadingPage && TotalPages > 0 && CurrentPage < TotalPages;
    public bool IsPaging => _loadingPage;
    public bool CanChangePage => !_loadingPage;
    public bool ShowPager => TotalPages > 1 && Videos.Count > 0;

    public ICommand RefreshCommand { get; }
    public ICommand GoToPageCommand { get; }
    public ICommand PrevPageCommand { get; }
    public ICommand NextPageCommand { get; }

    // ------------------------------------------------------------ 合集订阅(2026-12-13)
    //
    // 只有 **合集**(Season) 能订阅: 系列(series_id)没有对应的服务端接口, 界面侧不给按钮。
    // 未登录也不给 —— /x/web-interface/archive/relation 匿名返回 -101(实测), 显示"未订阅"是错的。

    /// <summary>
    /// 订阅状态: null = 还没查到 / 查不到(此时隐藏按钮), true/false = 已订阅/未订阅。
    /// ★ 用可空布尔而不是"默认 false": 把"未知"当成"未订阅"会让已订阅的合集显示成可订阅。
    /// </summary>
    private bool? _isSubscribed;

    private bool _subscribeBusy;

    /// <summary>能不能订阅: 登录 + 是合集 + 有 id。</summary>
    public bool CanSubscribe =>
        Svc.Session.HasLogin && _item.Kind == SpaceCollectionKind.Season && _item.SeasonId > 0;

    /// <summary>按钮是否可见: 没查到状态时整块隐藏(宁可少一个按钮, 不给错的状态)。</summary>
    public bool ShowSubscribeButton => CanSubscribe && _isSubscribed.HasValue;

    public bool IsSubscribed
    {
        get => _isSubscribed == true;
        private set
        {
            if (_isSubscribed == value) return;
            _isSubscribed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SubscribeText));
            OnPropertyChanged(nameof(SubscribeHint));
        }
    }

    public bool SubscribeBusy
    {
        get => _subscribeBusy;
        private set
        {
            if (!SetProperty(ref _subscribeBusy, value)) return;
            OnPropertyChanged(nameof(SubscribeText));
            OnPropertyChanged(nameof(SubscribeCommand));
        }
    }

    public string SubscribeText => IsSubscribed ? "已订阅" : "订阅合集";

    public string SubscribeHint => IsSubscribed ? "点击取消订阅这个合集" : "订阅后更新会出现在「我的订阅」里";

    public ICommand SubscribeCommand { get; }

    /// <summary>
    /// 静默查询订阅状态(初始化时调一次)。
    /// ★ 失败**不**置 false: 保持 null ⇒ 按钮隐藏, 用户不会看到一个可能错的状态。
    /// </summary>
    private async Task LoadSubscribeStateAsync()
    {
        if (!CanSubscribe) return;
        try
        {
            // 合集 id 有, bvid 用当前第一页的第一条(订阅状态接口按稿件查)
            var bvid = Videos.Count > 0 ? Videos[0].Bvid : "";
            if (string.IsNullOrEmpty(bvid)) return;
            var (ok, _, subscribed) = await Svc.Api.GetCollectionSubscribedAsync(bvid);
            if (!ok) return;
            _isSubscribed = subscribed;
            OnPropertyChanged(nameof(IsSubscribed));
            OnPropertyChanged(nameof(ShowSubscribeButton));
            OnPropertyChanged(nameof(SubscribeText));
            OnPropertyChanged(nameof(SubscribeHint));
        }
        catch
        {
            // 查询失败保持"未知"
        }
    }

    /// <summary>订阅 / 取消订阅。失败回滚按钮态并 toast, 不做静默失败(用户点了要有反馈)。</summary>
    private async Task ToggleSubscribeAsync()
    {
        if (SubscribeBusy || !CanSubscribe || !_isSubscribed.HasValue) return;

        var want = !IsSubscribed;
        if (!want && !Views.Windows.ConfirmDialog.Show(
                $"取消订阅「{Title}」? 之后可以在合集页重新订阅。", "取消订阅", "取消订阅"))
            return;

        var previous = IsSubscribed;
        SubscribeBusy = true;
        IsSubscribed = want;   // 乐观更新: 按钮立刻响应
        try
        {
            var (ok, err) = await Svc.Api.SetCollectionSubscribedAsync(_item.SeasonId, want);
            if (ok)
            {
                Helpers.CollectionSubscriptionState.NotifyChanged();
                Svc.Toast.Show(want ? "已订阅合集" : "已取消订阅");
                return;
            }

            IsSubscribed = previous;
            Svc.Toast.Show(err ?? (want ? "订阅失败" : "取消订阅失败"));
        }
        catch (Exception ex)
        {
            IsSubscribed = previous;
            Svc.Toast.Show(ex.Message);
        }
        finally
        {
            SubscribeBusy = false;
        }
    }

    public async Task InitAsync()
    {
        await LoadPageAsync(1);
        // 订阅状态要在拿到第一页之后查(接口按稿件 bvid 查, 而 bvid 来自列表)。
        await LoadSubscribeStateAsync();
    }
    private async Task RefreshAsync()
    {
        await LoadPageAsync(Videos.Count > 0 ? CurrentPage : 1);
    }

    /// <summary>
    /// 加载指定页并替换当前列表。代次规则与 UP 主页投稿页相同:
    /// 快速点 1→2→3 时, 旧响应晚回来不能盖掉新页。
    /// </summary>
    private async Task LoadPageAsync(int page)
    {
        if (_item.Id <= 0) return;
        if (page < 1) page = 1;
        if (TotalPages > 0 && page > TotalPages) page = TotalPages;

        var gen = ++_loadGen;
        _loadingPage = true;
        if (Videos.Count == 0) Loading = true;
        Error = "";
        OnPropertyChanged(nameof(CanGoPrev));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(IsPaging));
        OnPropertyChanged(nameof(CanChangePage));
        try
        {
            var (ok, err, items, total) = await Svc.Api.GetCollectionVideosAsync(
                _item.Mid, _item.Kind, _item.Id, page, PageSize);

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (gen != _loadGen) return;

                Videos.Clear();
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        // 系列接口不返回 UP 名; 用进入详情页时带的 UP 名补齐,
                        // 否则卡片第二行会只剩一个日期前的点。
                        if (string.IsNullOrEmpty(it.Author)) it.Author = _upName;
                        Videos.Add(it);
                    }
                }

                if (!ok && Videos.Count == 0)
                {
                    Error = err ?? "加载失败";
                    TotalPages = 0;
                    RecalcPages(page);
                    return;
                }

                CurrentPage = page;
                TotalVideos = total > 0 ? total : Videos.Count;
                if (total > 0)
                    TotalPages = (int)Math.Ceiling(total / (double)PageSize);
                else
                    TotalPages = Videos.Count >= PageSize ? page + 1 : page;

                if (Videos.Count == 0) Error = "这里暂时没有视频";
                RecalcPages(page);
                OnPropertyChanged(nameof(ShowPager));
                OnPropertyChanged(nameof(ShowErrorOverlay));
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
            Loading = false;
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
        if (page == CurrentPage) return;

        // 先把高亮移到目标页, 失败时再回滚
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
}
