using System;
using System.Threading.Tasks;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// 专栏阅读页: 正文、统计、点赞/收藏、评论目标与阅读历史上报。
/// 评论列表由页面里的 CommentSection 自己管理。
/// </summary>
public sealed class ArticleViewModel : ObservableObject
{
    private readonly string _articleId;
    private ArticleDocument? _document;
    private bool _loading;
    private string _error = "";
    private bool _likeBusy;
    private bool _favoriteBusy;
    private bool _liked;
    private bool _favorited;
    private long _likeCount;
    private long _favoriteCount;
    private long _commentCount;
    private bool _reported;

    public ArticleViewModel(string articleId)
    {
        _articleId = articleId ?? "";
        LikeCommand = new AsyncRelayCommand(ToggleLikeAsync);
        FavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync);
        RetryCommand = new AsyncRelayCommand(() => LoadAsync());
    }

    public event Action? DocumentLoaded;

    public ArticleDocument? Document
    {
        get => _document;
        private set
        {
            if (!SetProperty(ref _document, value)) return;
            OnPropertyChanged(nameof(HasDocument));
            OnPropertyChanged(nameof(ShowSkeleton));
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(AuthorText));
            // ★ 头像/作者 mid/评论目标/网页地址都必须一起通知(2026-12-12):
            //   漏掉 AuthorFace 的表现就是"专栏正文正常, 但 UP 头像永远是占位人形" ——
            //   绑定在 Document 赋值前就已建立, 不通知就再也不会重读。
            OnPropertyChanged(nameof(AuthorFace));
            OnPropertyChanged(nameof(AuthorMid));
            OnPropertyChanged(nameof(CommentOid));
            OnPropertyChanged(nameof(CommentType));
            OnPropertyChanged(nameof(DynamicId));
            OnPropertyChanged(nameof(WebUrl));
            OnPropertyChanged(nameof(PubText));
            OnPropertyChanged(nameof(TitleText));
            OnPropertyChanged(nameof(CanLike));
            OnPropertyChanged(nameof(CanFavorite));
            OnPropertyChanged(nameof(HasCollection));
            OnPropertyChanged(nameof(HasAccessMessage));
            OnPropertyChanged(nameof(LikeText));
            OnPropertyChanged(nameof(FavoriteText));
            OnPropertyChanged(nameof(StatsText));
        }
    }

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            OnPropertyChanged(nameof(ShowLoading));
            OnPropertyChanged(nameof(ShowSkeleton));
        }
    }

    public string Error
    {
        get => _error;
        private set
        {
            if (!SetProperty(ref _error, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool ShowLoading => Loading;
    public bool HasDocument => Document != null;

    /// <summary>
    /// 正文骨架(2026-12-13): 正在拉专栏、而且还没有文档。
    /// ★ 判据用 HasDocument 而不是"段落数为 0": 正文是解析出来的块列表,
    ///   拉到文档但解析出 0 块时该显示的是空正文, 不是一屏假段落。
    /// </summary>
    public bool ShowSkeleton => Loading && !HasDocument;
    public bool HasError => !string.IsNullOrWhiteSpace(Error) && Document == null;
    public bool HasBody => Document is { HasBlocks: true };

    public string TitleText => Document?.Title ?? "";
    public string AuthorText => Document?.Author ?? "";
    public string PubText => Document?.PubText ?? "";
    public string AccessMessage => Document?.AccessMessage ?? "";
    public string AuthorFace => Document?.AuthorFace ?? "";
    public long AuthorMid => Document?.AuthorMid ?? 0;
    public long CommentOid => Document?.CommentOid ?? 0;
    public int CommentType => Document?.CommentType ?? 12;
    public string DynamicId => Document?.DynamicId ?? "";
    public string WebUrl => Document?.WebUrl ?? "";
    public ArticleCollectionRef? Collection => Document?.Collection;

    public bool CanLike => !string.IsNullOrEmpty(DynamicId) && !_likeBusy;
    public bool CanFavorite => CommentOid > 0 && !_favoriteBusy;
    public bool HasCollection => Collection is { Id: > 0 };
    public bool HasAccessMessage => !string.IsNullOrWhiteSpace(AccessMessage);

    public bool IsLiked
    {
        get => _liked;
        private set
        {
            if (!SetProperty(ref _liked, value)) return;
            OnPropertyChanged(nameof(LikeText));
            OnPropertyChanged(nameof(LikeCountText));
        }
    }

    public bool IsFavorited
    {
        get => _favorited;
        private set
        {
            if (!SetProperty(ref _favorited, value)) return;
            OnPropertyChanged(nameof(FavoriteText));
            OnPropertyChanged(nameof(FavoriteCountText));
        }
    }

    public long LikeCount
    {
        get => _likeCount;
        private set
        {
            if (!SetProperty(ref _likeCount, value)) return;
            OnPropertyChanged(nameof(LikeText));
            OnPropertyChanged(nameof(LikeCountText));
            OnPropertyChanged(nameof(StatsText));
        }
    }

    public long FavoriteCount
    {
        get => _favoriteCount;
        private set
        {
            if (!SetProperty(ref _favoriteCount, value)) return;
            OnPropertyChanged(nameof(FavoriteText));
            OnPropertyChanged(nameof(FavoriteCountText));
            OnPropertyChanged(nameof(StatsText));
        }
    }

    public long CommentCount
    {
        get => _commentCount;
        private set
        {
            if (!SetProperty(ref _commentCount, value)) return;
            OnPropertyChanged(nameof(StatsText));
        }
    }

    public string LikeText => IsLiked ? "已点赞" + CountSuffix(LikeCount) : "点赞" + CountSuffix(LikeCount);
    public string FavoriteText => IsFavorited ? "已收藏" + CountSuffix(FavoriteCount) : "收藏" + CountSuffix(FavoriteCount);

    /// <summary>操作栏里的纯数字计数(不带"点赞/收藏"字样, 图标已经表达了动作)。</summary>
    public string LikeCountText => LikeCount > 0 ? VideoItem.FormatCount(LikeCount) : "点赞";
    public string FavoriteCountText => FavoriteCount > 0 ? VideoItem.FormatCount(FavoriteCount) : "收藏";
    public string StatsText
    {
        get
        {
            var parts = new System.Collections.Generic.List<string>(3);
            if (LikeCount > 0) parts.Add(VideoItem.FormatCount(LikeCount) + " 点赞");
            if (FavoriteCount > 0) parts.Add(VideoItem.FormatCount(FavoriteCount) + " 收藏");
            if (CommentCount > 0) parts.Add(VideoItem.FormatCount(CommentCount) + " 评论");
            return string.Join(" · ", parts);
        }
    }

    private static string CountSuffix(long count) => count > 0 ? " " + VideoItem.FormatCount(count) : "";

    public ICommand LikeCommand { get; }
    public ICommand FavoriteCommand { get; }
    public ICommand RetryCommand { get; }

    public async Task LoadAsync()
    {
        if (Loading) return;
        Loading = true;
        Error = "";
        try
        {
            var (ok, err, doc) = await Svc.Api.GetArticleAsync(_articleId);

            // ★★★ 2026-12-12 修「该类型的 CollectionView 不支持从调度程序线程以外的线程
            //   对其 SourceCollection 进行的更改」:
            //   `GetArticleAsync` 内部有 ConfigureAwait(false)(见 ApiClient.Core 的
            //   EnsureBuvidAsync), 于是这条 await 的续体**可能落在线程池上**。
            //   下面的 Document 赋值、INPC 通知、以及 DocumentLoaded 事件(订阅方会
            //   直接 SetTarget → Comments.Clear())全是碰 UI 的动作 —— 在非 UI 线程跑
            //   就会抛跨线程异常, 用户看到的是"评论区一片红字、一条评论都没有"。
            //   ⇒ 落地前统一切回 UI 线程。UiThread.Run 在 UI 线程上是直调, 顺序不变。
            // ★ 同步派发: 紧接着的 finally 要把 Loading 置回 false, 异步排队会让
            //   界面短暂停在"正在加载"状态上(用户看到转圈不走)。
            UiThread.Invoke(() => ApplyLoaded(ok, err, doc));
        }
        finally
        {
            Loading = false;
        }
    }

    /// <summary>把一次加载结果落到 UI(必须在 UI 线程执行, 见 <see cref="LoadAsync"/>)。</summary>
    private void ApplyLoaded(bool ok, string? err, ArticleDocument? doc)
    {
        if (!ok || doc == null)
        {
            Error = err ?? "专栏加载失败";
            return;
        }

        Document = doc;
        ApplyStats(doc.Stats);
        OnPropertyChanged(nameof(HasBody));
        OnPropertyChanged(nameof(AccessMessage));
        OnPropertyChanged(nameof(Collection));
        DocumentLoaded?.Invoke();

        _ = LoadStatsAsync(doc);
        _ = ReportReadAsync(doc);
    }

    private async Task LoadStatsAsync(ArticleDocument doc)
    {
        var (ok, _, stats) = await Svc.Api.GetArticleStatsAsync(doc.Id);
        if (!ok || stats == null) return;
        UiThread.Invoke(() =>
        {
            if (!ReferenceEquals(Document, doc)) return;
            ApplyStats(stats);
        });
    }

    private void ApplyStats(ArticleStats? stats)
    {
        if (stats == null) return;
        if (stats.Liked is { } liked) IsLiked = liked;
        if (stats.Favorited is { } favorited) IsFavorited = favorited;
        if (stats.Likes > 0 || LikeCount == 0) LikeCount = stats.Likes;
        if (stats.Favorites > 0 || FavoriteCount == 0) FavoriteCount = stats.Favorites;
        if (stats.Comments > 0 || CommentCount == 0) CommentCount = stats.Comments;
        OnPropertyChanged(nameof(CanLike));
        OnPropertyChanged(nameof(CanFavorite));
    }

    private async Task ReportReadAsync(ArticleDocument doc)
    {
        if (_reported || !Svc.Session.HasLogin || doc.CommentOid <= 0) return;
        _reported = true;
        try { await Svc.Api.ReportArticleHistoryAsync(doc.Id); }
        catch { /* 上报失败不影响阅读 */ }
    }

    private async Task ToggleLikeAsync()
    {
        if (Document is not { } doc || string.IsNullOrEmpty(doc.DynamicId) || _likeBusy) return;
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("登录后才能点赞"); return; }

        var target = !IsLiked;
        var oldLiked = IsLiked;
        var oldCount = LikeCount;
        _likeBusy = true;
        OnPropertyChanged(nameof(CanLike));
        IsLiked = target;
        LikeCount = Math.Max(0, oldCount + (target ? 1 : -1));
        try
        {
            var (ok, err) = await Svc.Api.LikeDynamicAsync(doc.DynamicId, target);
            if (!ok)
            {
                IsLiked = oldLiked;
                LikeCount = oldCount;
                Svc.Toast.Show(err ?? "点赞失败");
            }
        }
        finally
        {
            _likeBusy = false;
            OnPropertyChanged(nameof(CanLike));
        }
    }

    private async Task ToggleFavoriteAsync()
    {
        if (Document is not { } doc || doc.CommentOid <= 0 || _favoriteBusy) return;
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("登录后才能收藏"); return; }

        var target = !IsFavorited;
        var oldFavorited = IsFavorited;
        var oldCount = FavoriteCount;
        _favoriteBusy = true;
        OnPropertyChanged(nameof(CanFavorite));
        IsFavorited = target;
        FavoriteCount = Math.Max(0, oldCount + (target ? 1 : -1));
        try
        {
            var (ok, err) = await Svc.Api.SetArticleFavoriteAsync(doc.Id, target);
            if (!ok)
            {
                IsFavorited = oldFavorited;
                FavoriteCount = oldCount;
                Svc.Toast.Show(err ?? "收藏失败");
            }
        }
        finally
        {
            _favoriteBusy = false;
            OnPropertyChanged(nameof(CanFavorite));
        }
    }
}
