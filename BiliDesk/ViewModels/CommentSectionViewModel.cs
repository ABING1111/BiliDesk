using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// 动态详情里的评论区(逻辑与视频评论区一致):
/// 列表态(排序/分页/点赞/点踩/回复) + 评论详情态(根评论 + 全部楼中楼)。
///
/// 所有公开操作先在创建 VM 的 Dispatcher 上执行, 异步结果也显式回到该线程再改绑定集合。
/// 这样即使调用方来自后台线程或没有 SynchronizationContext, 也不会跨线程修改 CollectionView。
/// </summary>
public class CommentSectionViewModel : ObservableObject
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public CommentSectionViewModel()
    {
        // 骨架屏: 评论增删都要重算 ShowSkeleton
        Comments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowSkeleton));

        Svc.Session.Changed += OnSessionChanged;
    }

    private void Run(Action action)
    {
        if (_dispatcher.CheckAccess()) { action(); return; }
        _dispatcher.Invoke(action);
    }

    private Task RunAsync(Func<Task> action)
        => _dispatcher.CheckAccess() ? action() : _dispatcher.InvokeAsync(action).Task.Unwrap();

    private Task<T> RunAsync<T>(Func<Task<T>> action)
        => _dispatcher.CheckAccess() ? action() : _dispatcher.InvokeAsync(action).Task.Unwrap();

    private void OnSessionChanged()
    {
        Run(() =>
        {
            OnPropertyChanged(nameof(IsNotLoggedIn));
            OnPropertyChanged(nameof(CanPost));
        });
    }

    private long _oid;
    private int _commentType = 17;
    private long _upperMid;

    // 评论记录上下文 (来源标题 / BV / 封面 / 作者), 由所在页面通过 SetRecordContext 提供
    private string _recordTitle = "";
    private string _recordBvid = "";
    private string _recordCover = "";
    private string _recordAuthor = "";

    public ObservableCollection<CommentItem> Comments { get; } = new();

    // ------------------------------------------------------------ 列表状态

    private bool _loadingComments;
    public bool LoadingComments
    {
        get => _loadingComments;
        private set
        {
            if (!SetProperty(ref _loadingComments, value)) return;
            OnPropertyChanged(nameof(ShowSkeleton));
        }
    }

    /// <summary>
    /// 评论首屏骨架: 正在拉评论、而且一条都没有。
    /// 与 LoadingMore 分开: 补页时列表已有评论, 该看到的是已有内容 + 底部小转圈。
    /// </summary>
    public bool ShowSkeleton => SkeletonPolicy.ShouldShow(LoadingComments, Comments.Count);

    private bool _loadingMore;
    public bool LoadingMore
    {
        get => _loadingMore;
        private set => SetProperty(ref _loadingMore, value);
    }

    private bool _hasMore;
    public bool HasMore
    {
        get => _hasMore;
        private set => SetProperty(ref _hasMore, value);
    }

    private string _error = "";
    public string Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    private string _postError = "";
    public string PostError
    {
        get => _postError;
        private set => SetProperty(ref _postError, value);
    }

    private long _total;
    public long Total
    {
        get => _total;
        private set
        {
            if (SetProperty(ref _total, value))
                OnPropertyChanged(nameof(CommentCountText));
        }
    }

    public string CommentCountText
        => Total > 0 ? VideoItem.FormatCount(Total) : "";

    private int _sortMode = 3;
    public int SortMode
    {
        get => _sortMode;
        private set
        {
            if (SetProperty(ref _sortMode, value))
            {
                OnPropertyChanged(nameof(IsHotSort));
                OnPropertyChanged(nameof(IsTimeSort));
            }
        }
    }

    public bool IsHotSort => SortMode == 3;
    public bool IsTimeSort => SortMode == 2;

    private long _nextCursor;
    private int _generation;

    // ------------------------------------------------------------ 详情态

    private CommentItem? _detailRoot;
    public CommentItem? DetailRoot
    {
        get => _detailRoot;
        private set
        {
            if (!SetProperty(ref _detailRoot, value)) return;
            OnPropertyChanged(nameof(IsDetailMode));
            OnPropertyChanged(nameof(IsListMode));
            OnPropertyChanged(nameof(DetailHeaderText));
            OnPropertyChanged(nameof(HasMoreReplies));
        }
    }

    public bool IsDetailMode => DetailRoot != null;
    public bool IsListMode => DetailRoot == null;

    public string DetailHeaderText
        => DetailRoot == null ? "" : $"相关回复共 {DetailRoot.ReplyCount} 条";

    public bool HasMoreReplies => DetailRoot?.HasMoreReplies == true;

    private bool _loadingReplies;
    public bool LoadingReplies
    {
        get => _loadingReplies;
        private set => SetProperty(ref _loadingReplies, value);
    }

    // ------------------------------------------------------------ 输入框

    private string _composerText = "";
    public string ComposerText
    {
        get => _composerText;
        set
        {
            if (!SetProperty(ref _composerText, value)) return;
            OnPropertyChanged(nameof(CanPost));
        }
    }

    private bool _isPosting;
    public bool IsPosting
    {
        get => _isPosting;
        private set
        {
            if (!SetProperty(ref _isPosting, value)) return;
            OnPropertyChanged(nameof(CanPost));
            OnPropertyChanged(nameof(PostButtonText));
        }
    }

    public string PostButtonText => IsPosting ? "发布中…" : "发布";

    private CommentItem? _replyTarget;
    public CommentItem? ReplyTarget
    {
        get => _replyTarget;
        set
        {
            if (!SetProperty(ref _replyTarget, value)) return;
            OnPropertyChanged(nameof(IsReplying));
            OnPropertyChanged(nameof(ComposerHint));
        }
    }

    public bool IsReplying => ReplyTarget != null;

    public string ComposerHint
        => ReplyTarget == null ? "发一条友善的评论" : $"回复 @{ReplyTarget.UserName}";

    public bool IsNotLoggedIn => !Svc.Session.HasLogin;

    public bool CanPost
        => _oid > 0 && Svc.Session.HasLogin && !IsPosting && !string.IsNullOrWhiteSpace(ComposerText);

    // ------------------------------------------------------------ 目标

    public void SetTarget(long oid, int commentType, long upperMid)
        => Run(() => SetTargetCore(oid, commentType, upperMid));

    /// <summary>设置评论记录的来源信息 (标题 / BV 号 / 封面 / 作者), 不影响评论加载。</summary>
    public void SetRecordContext(string? title, string? bvid, string? cover, string? author)
        => Run(() =>
        {
            _recordTitle = title ?? "";
            _recordBvid = bvid ?? "";
            _recordCover = cover ?? "";
            _recordAuthor = author ?? "";
        });

    private void SetTargetCore(long oid, int commentType, long upperMid)
    {
        _oid = oid;
        _commentType = commentType > 0 ? commentType : 17;
        _upperMid = upperMid;
        _generation++;
        _nextCursor = 0;
        HasMore = false;
        Error = "";
        PostError = "";
        Total = 0;
        Comments.Clear();
        ComposerText = "";
        CloseThreadCore();
        OnPropertyChanged(nameof(CanPost));
        OnPropertyChanged(nameof(IsNotLoggedIn));
    }

    /// <summary>正文加载后只补作者 mid, 不清空已加载的评论。</summary>
    public void UpdateUpperMid(long upperMid)
    {
        Run(() =>
        {
            if (upperMid <= 0 || upperMid == _upperMid) return;
            _upperMid = upperMid;
            foreach (var c in Comments)
            {
                c.IsUp = c.Mid > 0 && c.Mid == upperMid;
                foreach (var r in c.Replies)
                    r.IsUp = r.Mid > 0 && r.Mid == upperMid;
            }
        });
    }

    // ------------------------------------------------------------ 列表加载

    public Task ReloadAsync() => RunAsync(() => LoadCommentsAsyncCore(true));

    public Task LoadCommentsAsync(bool reset) => RunAsync(() => LoadCommentsAsyncCore(reset));

    private async Task LoadCommentsAsyncCore(bool reset)
    {
        if (_oid <= 0)
        {
            Error = "没拿到评论区 id, 暂时不能看评论";
            HasMore = false;
            return;
        }

        if (reset)
        {
            _generation++;
            _nextCursor = 0;
            HasMore = false;
            Error = "";
            Total = 0;
            LoadingComments = true;
            Comments.Clear();
        }
        else
        {
            if (LoadingMore || !HasMore) return;
            LoadingMore = true;
        }

        var gen = _generation;
        var oid = _oid;
        var type = _commentType;
        var upperMid = _upperMid;
        var sort = SortMode;
        var cursor = reset ? 0 : _nextCursor;
        try
        {
            var (ok, err, items, total, next, isEnd) = await Svc.Api.GetCommentsAsync(
                oid, 20, sort, cursor, type: type, upperMid: upperMid).ConfigureAwait(false);

            await _dispatcher.InvokeAsync(() =>
                ApplyLoaded(gen, oid, type, ok, err, items, total, next, isEnd, reset));
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (gen != _generation || oid != _oid || type != _commentType) return;
                LoadingComments = false;
                LoadingMore = false;
                Error = ex.Message;
            });
        }
    }

    private void ApplyLoaded(int gen, long oid, int type, bool ok, string? err,
        List<CommentItem> items, long total, long next, bool isEnd, bool reset)
    {
        if (gen != _generation || oid != _oid || type != _commentType) return;
        LoadingComments = false;
        LoadingMore = false;

        if (!ok)
        {
            Error = err ?? "评论加载失败";
            if (reset) HasMore = false;
            return;
        }

        Error = "";
        if (total > 0) Total = total;
        foreach (var c in items) Comments.Add(c);
        _nextCursor = next;
        HasMore = !isEnd && next > 0;
        if (Total <= 0) Total = Comments.Count;
    }

    public Task LoadMoreAsync() => LoadCommentsAsync(false);

    public Task SwitchSortAsync(int mode) => RunAsync(async () =>
    {
        if (SortMode == mode) return;
        SortMode = mode;
        if (IsDetailMode) SortRepliesInPlace(DetailRoot!);
        else await LoadCommentsAsyncCore(true);
    });

    // ------------------------------------------------------------ 评论详情(楼中楼)

    public Task OpenThreadAsync(CommentItem root) => RunAsync(() => OpenThreadAsyncCore(root));

    private async Task OpenThreadAsyncCore(CommentItem root)
    {
        if (root == null || root.Rpid <= 0) return;
        DetailRoot = root;
        ReplyTarget = root;
        SortRepliesInPlace(root);
        OnPropertyChanged(nameof(DetailHeaderText));

        if (root.HasMoreReplies)
        {
            LoadingReplies = true;
            try { await AutoCompleteThreadRepliesAsync(root, reset: false).ConfigureAwait(false); }
            finally { await _dispatcher.InvokeAsync(() => LoadingReplies = false); }
        }

        await _dispatcher.InvokeAsync(() =>
        {
            SortRepliesInPlace(root);
            root.NotifyRepliesChanged();
            OnPropertyChanged(nameof(HasMoreReplies));
            OnPropertyChanged(nameof(DetailHeaderText));
        });
    }

    public Task ReplyToAsync(CommentItem target) => RunAsync(async () =>
    {
        if (target == null) return;
        ReplyTarget = target;
        var root = DetailRoot != null && DetailRoot.Replies.Contains(target)
            ? DetailRoot
            : target;
        if (!ReferenceEquals(root, DetailRoot))
            await OpenThreadAsyncCore(root);
        ReplyTarget = target;
    });

    public void CloseThread() => Run(CloseThreadCore);

    private void CloseThreadCore()
    {
        if (DetailRoot == null) return;
        DetailRoot.TrimRepliesToPreview();
        DetailRoot = null;
        ReplyTarget = null;
        OnPropertyChanged(nameof(HasMoreReplies));
    }

    private async Task AutoCompleteThreadRepliesAsync(CommentItem root, bool reset)
    {
        try
        {
            if (reset) root.RepliesNextPage = 1;
            var guard = 0;
            var firstPage = reset;
            var hasMore = true;
            while ((firstPage || hasMore) && guard++ < 3)
            {
                var oid = _oid;
                var type = _commentType;
                var upperMid = _upperMid;
                var page = root.RepliesNextPage;
                var (ok, _, more) = await Svc.Api.GetReplyRepliesAsync(
                    oid, root.Rpid, pn: page, ps: 20,
                    type: type, upperMid: upperMid).ConfigureAwait(false);

                var (proceed, stop) = await _dispatcher.InvokeAsync(() =>
                {
                    if (!ok || oid != _oid || type != _commentType ||
                        !ReferenceEquals(DetailRoot, root))
                        return (false, true);

                    if (more.Count == 0)
                    {
                        root.ReplyCount = root.Replies.Count;
                        return (false, true);
                    }

                    if (firstPage)
                    {
                        root.Replies.Clear();
                        firstPage = false;
                    }

                    root.RepliesNextPage++;
                    var seen = new HashSet<long>(root.Replies.Select(x => x.Rpid));
                    var added = 0;
                    foreach (var r in more)
                    {
                        if (r.Rpid <= 0 || !seen.Add(r.Rpid)) continue;
                        root.Replies.Add(r);
                        added++;
                    }
                    hasMore = root.HasMoreReplies;
                    return (added > 0, false);
                });

                if (!proceed || stop) return;
                await _dispatcher.InvokeAsync(() => { });
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (root.ReplyCount < root.Replies.Count) root.ReplyCount = root.Replies.Count;
                if (ReferenceEquals(DetailRoot, root)) root.SyncPreviewReplies();
                root.NotifyRepliesChanged();
            });
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    public Task LoadMoreRepliesAsync() => RunAsync(() => LoadMoreRepliesAsyncCore());

    private async Task LoadMoreRepliesAsyncCore()
    {
        var root = DetailRoot;
        if (root == null || LoadingReplies) return;
        LoadingReplies = true;
        var oid = _oid;
        var type = _commentType;
        var upperMid = _upperMid;
        var page = root.RepliesNextPage;
        try
        {
            var (ok, err, more) = await Svc.Api.GetReplyRepliesAsync(
                oid, root.Rpid, pn: page, ps: 20,
                type: type, upperMid: upperMid).ConfigureAwait(false);

            await _dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(DetailRoot, root) || oid != _oid || type != _commentType) return;
                if (!ok)
                {
                    if (!string.IsNullOrEmpty(err)) Svc.Toast.Show(err);
                    return;
                }
                if (more.Count == 0)
                {
                    root.ReplyCount = root.Replies.Count;
                    root.NotifyRepliesChanged();
                    OnPropertyChanged(nameof(HasMoreReplies));
                    OnPropertyChanged(nameof(DetailHeaderText));
                    return;
                }
                var seen = new HashSet<long>(root.Replies.Select(x => x.Rpid));
                foreach (var r in more)
                {
                    if (r.Rpid <= 0 || !seen.Add(r.Rpid)) continue;
                    root.Replies.Add(r);
                }
                root.RepliesNextPage++;
                if (root.ReplyCount < root.Replies.Count) root.ReplyCount = root.Replies.Count;
                SortRepliesInPlace(root);
                root.NotifyRepliesChanged();
                OnPropertyChanged(nameof(HasMoreReplies));
                OnPropertyChanged(nameof(DetailHeaderText));
            });
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => LoadingReplies = false);
        }
    }

    private void SortRepliesInPlace(CommentItem root)
    {
        var sorted = SortMode == 3
            ? root.Replies.OrderByDescending(r => r.LikeCount).ThenByDescending(r => r.Ctime).ToList()
            : root.Replies.OrderBy(r => r.Ctime).ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            var cur = root.Replies.IndexOf(sorted[i]);
            if (cur >= 0 && cur != i) root.Replies.Move(cur, i);
        }
    }

    // ------------------------------------------------------------ 删除评论

    public Task<(bool ok, string? err)> DeleteAsync(CommentItem item)
        => RunAsync(() => DeleteAsyncCore(item));

    private async Task<(bool ok, string? err)> DeleteAsyncCore(CommentItem item)
    {
        if (item == null || item.Rpid <= 0 || !item.CanDelete || item.DeleteBusy)
            return (false, null);
        if (_oid <= 0) return (false, "没拿到评论区 id, 暂时不能删除");

        var oidAtStart = _oid;
        var typeAtStart = _commentType;
        item.DeleteBusy = true;
        try
        {
            var (ok, err) = await Svc.Api.DeleteCommentAsync(
                oidAtStart, item.Rpid, typeAtStart).ConfigureAwait(false);
            if (!ok) return (false, err ?? "删除评论失败");

            return await _dispatcher.InvokeAsync(() =>
            {
                if (oidAtStart != _oid || typeAtStart != _commentType) return (true, (string?)null);

                var root = DetailRoot;
                if (root != null && !ReferenceEquals(root, item) && root.Replies.Remove(item))
                {
                    if (root.ReplyCount > 0) root.ReplyCount--;
                    root.SyncPreviewReplies();
                    root.NotifyRepliesChanged();
                    if (ReferenceEquals(ReplyTarget, item)) ReplyTarget = root;
                    OnPropertyChanged(nameof(DetailHeaderText));
                    OnPropertyChanged(nameof(HasMoreReplies));
                    return (true, (string?)null);
                }

                if (root != null && ReferenceEquals(root, item)) CloseThreadCore();
                if (Comments.Remove(item))
                {
                    if (Total > 0) Total--;
                    if (Comments.Count == 0) Total = 0;
                }
                return (true, (string?)null);
            });
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "删除评论失败: " + ex.Message);
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => item.DeleteBusy = false);
        }
    }

    // ------------------------------------------------------------ 发评论 / 回复

    public Task PostAsync() => RunAsync(PostAsyncCore);

    private async Task PostAsyncCore()
    {
        if (!CanPost) return;
        var text = ComposerText.Trim();
        if (text.Length == 0) return;

        long root = 0, parent = 0;
        if (DetailRoot != null)
        {
            root = DetailRoot.Rpid;
            parent = ReplyTarget?.Rpid ?? root;
        }
        else if (ReplyTarget != null)
        {
            root = ReplyTarget.Rpid;
            parent = ReplyTarget.Rpid;
        }

        var oid = _oid;
        var type = _commentType;
        IsPosting = true;
        PostError = "";
        try
        {
            var postResult = await Svc.Api.PostCommentAsync(
                oid, text, root, parent, type: type,
                referer: type == 1 ? "https://www.bilibili.com/" : "https://t.bilibili.com/").ConfigureAwait(false);

            var (succeeded, threadRoot) = await _dispatcher.InvokeAsync(() =>
            {
                if (!postResult.Ok)
                {
                    if (oid == _oid && type == _commentType)
                    {
                        PostError = postResult.Err ?? "评论发布失败";
                        Svc.Toast.Show(PostError);
                    }
                    return (false, (CommentItem?)null);
                }

                // 发表成功 → 记入本机评论记录 (受设置「记录评论」开关控制)。
                // 放在 UI 线程上做: 记录集合绑定着界面, 必须与 UI 同线程。
                CommentRecordRecorder.Record(postResult, oid, type, root, parent, text,
                    _recordTitle, _recordBvid, _recordCover, _recordAuthor);

                if (oid != _oid || type != _commentType) return (false, (CommentItem?)null);
                ComposerText = "";
                PostError = "";
                Svc.Toast.Show("评论已发布");
                return (true, DetailRoot);
            });
            if (!succeeded) return;

            if (threadRoot != null)
            {
                await AutoCompleteThreadRepliesAsync(threadRoot, reset: true).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(DetailRoot, threadRoot)) return;
                    SortRepliesInPlace(threadRoot);
                    OnPropertyChanged(nameof(HasMoreReplies));
                    OnPropertyChanged(nameof(DetailHeaderText));
                });
            }
            else
            {
                await LoadCommentsAsync(true).ConfigureAwait(false);
            }
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => IsPosting = false);
        }
    }

    // ------------------------------------------------------------ 评论点赞 / 点踩

    public Task LikeCommentAsync(CommentItem c, bool like) => RunAsync(() => LikeCommentAsyncCore(c, like));

    private async Task LikeCommentAsyncCore(CommentItem c, bool like)
    {
        if (c == null || c.Rpid <= 0 || c.LikeBusy) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再点赞");
            return;
        }

        var oldLiked = c.IsLiked;
        var oldDisliked = c.IsDisliked;
        var oldCount = c.LikeCount;
        c.LikeBusy = true;
        c.IsLiked = like;
        c.LikeCount = Math.Max(0, oldCount + (like ? 1 : -1));
        if (like) c.IsDisliked = false;
        var oid = _oid;
        var type = _commentType;
        try
        {
            var (ok, err) = await Svc.Api.CommentLikeAsync(
                oid, c.Rpid, like, type: type).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                if (!ok && oid == _oid && type == _commentType)
                {
                    c.IsLiked = oldLiked;
                    c.IsDisliked = oldDisliked;
                    c.LikeCount = oldCount;
                    Svc.Toast.Show(err ?? "点赞失败");
                }
            });
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => c.LikeBusy = false);
        }
    }

    public Task DislikeCommentAsync(CommentItem c, bool dislike)
        => RunAsync(() => DislikeCommentAsyncCore(c, dislike));

    private async Task DislikeCommentAsyncCore(CommentItem c, bool dislike)
    {
        if (c == null || c.Rpid <= 0 || c.LikeBusy) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再操作");
            return;
        }

        var wasLiked = c.IsLiked;
        var oldCount = c.LikeCount;
        c.IsDisliked = dislike;
        if (dislike && wasLiked)
        {
            c.IsLiked = false;
            c.LikeCount = Math.Max(0, oldCount - 1);
        }
        var oid = _oid;
        var type = _commentType;
        try
        {
            var (ok, err) = await Svc.Api.CommentDislikeAsync(
                oid, c.Rpid, dislike, type: type).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                if (!ok && oid == _oid && type == _commentType)
                {
                    c.IsDisliked = !dislike;
                    if (dislike && wasLiked)
                    {
                        c.IsLiked = true;
                        c.LikeCount = oldCount;
                    }
                    Svc.Toast.Show(err ?? "点踩失败");
                }
            });
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => c.LikeBusy = false);
        }
    }
}
