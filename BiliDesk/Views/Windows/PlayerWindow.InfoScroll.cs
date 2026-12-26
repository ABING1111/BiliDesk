using System.Windows.Controls;
using System.Windows.Threading;
using BiliDesk.Helpers;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : PlayerSurface
{
    /// <summary>
    /// 在线历史换片时的滚动位置快照。换片会清空相关视频，如果直接清，
    /// InfoScroll 的 extent 会瞬间塌缩并把深层偏移夹回，随后新列表又撑高 ——
    /// 这就是“切换时快速下滑、又回到原推荐位置”的来源。
    /// 占位高度期间不处理自动补页，等新内容足够后一次性恢复。
    /// </summary>
    private sealed class InfoScrollRestore
    {
        public required string Bvid { get; init; }
        public required int Generation { get; init; }
        public required double Offset { get; init; }
        public required double ViewportHeight { get; init; }
        public required double PlaceholderHeight { get; init; }
        public bool Scheduled { get; set; }
    }

    private InfoScrollRestore? _infoScrollRestore;
    private int _infoScrollRestoreGeneration;

    /// <summary>在旧相关视频被清掉之前调用；只保持用户正在看相关视频的在线历史导航。</summary>
    private void BeginInfoScrollRestore()
    {
        if (_closing || InfoScroll == null || InfoContent == null || InfoScroll.ViewportHeight <= 0) return;
        if (!Svc.Settings.ShowRelatedVideos || RelatedPanel?.Visibility != System.Windows.Visibility.Visible ||
            IntroPanel?.Visibility != System.Windows.Visibility.Visible)
            return;

        var offset = InfoScroll.VerticalOffset;
        if (offset <= 0.5) return;

        var generation = ++_infoScrollRestoreGeneration;
        // 用旧 extent 作为下限，连原来的底部留白一起保住，避免清空的那一帧发生夹动。
        var placeholder = Math.Max(InfoScroll.ExtentHeight,
            PlayerInfoScrollRestorePolicy.RequiredExtentHeight(offset, InfoScroll.ViewportHeight));
        _infoScrollRestore = new InfoScrollRestore
        {
            Bvid = _currentBvid,
            Generation = generation,
            Offset = offset,
            ViewportHeight = InfoScroll.ViewportHeight,
            PlaceholderHeight = placeholder
        };
        InfoContent.MinHeight = placeholder;
    }

    /// <summary>换到另一条加载链时作废旧快照；同一 bvid 的 ResetForNewMedia 不清。</summary>
    private void CancelInfoScrollRestore()
    {
        _infoScrollRestoreGeneration++;
        var hadRestore = _infoScrollRestore != null;
        _infoScrollRestore = null;
        if (hadRestore && InfoContent != null) InfoContent.MinHeight = 0;
    }

    /// <summary>新详情/首批推荐落地后排一次恢复检查(Loaded 优先级在本轮布局之后)。</summary>
    private void QueueInfoScrollRestore(bool allowMoreRelated = true)
    {
        var restore = _infoScrollRestore;
        if (_closing || restore == null || restore.Bvid != _currentBvid || restore.Scheduled) return;
        restore.Scheduled = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            restore.Scheduled = false;
            ContinueInfoScrollRestore(restore, allowMoreRelated);
        }));
    }

    private void ContinueInfoScrollRestore(InfoScrollRestore restore, bool allowMoreRelated)
    {
        if (_closing || !ReferenceEquals(_infoScrollRestore, restore) ||
            restore.Generation != _infoScrollRestoreGeneration || restore.Bvid != _currentBvid)
            return;

        // 新视频按设置打开评论/合集时，相关视频不在视口里，不能强行补一份看不见的列表。
        if (IntroPanel?.Visibility != System.Windows.Visibility.Visible || RelatedPanel?.Visibility != System.Windows.Visibility.Visible)
        {
            FinishInfoScrollRestore(restoreOffset: false);
            return;
        }

        // MinHeight 会虚增 extent，不能直接拿它判断“新内容已经够高”。
        // 在同一布局回调里临时撤掉占位量一次自然高度；不足时立即装回并滚回快照位置，
        // 这一拍不会渲染到屏幕，但能避免用占位高度误判后再次夹动。
        InfoContent.MinHeight = 0;
        InfoScroll.UpdateLayout();
        var extent = InfoScroll.ExtentHeight;
        var canRestore = PlayerInfoScrollRestorePolicy.CanRestore(
            extent, restore.Offset, restore.ViewportHeight);
        if (!canRestore)
        {
            InfoContent.MinHeight = restore.PlaceholderHeight;
            InfoScroll.ScrollToVerticalOffset(restore.Offset);
        }
        else
        {
            FinishInfoScrollRestore(restoreOffset: true);
            return;
        }

        // 首批只有 5 条，可能撑不到切换前的深度；接口已返回的全量列表仍在内存里，
        // 按现有逐帧节奏补足即可，不重新请求，也不一次性创建 40 张卡。
        if (allowMoreRelated && _relatedItems.Count >= _relatedShown && _relatedShown < _relatedAll.Count)
        {
            ShowMoreRelated();
            return;
        }

        // 新视频确实没有那么多推荐 / 接口失败：只夹取一次，不能留下占位或反复补页。
        FinishInfoScrollRestore(restoreOffset: true);
    }

    private void FinishInfoScrollRestore(bool restoreOffset)
    {
        var restore = _infoScrollRestore;
        _infoScrollRestore = null;
        _infoScrollRestoreGeneration++;
        if (restore == null || _closing || InfoScroll == null || InfoContent == null) return;

        InfoContent.MinHeight = 0;
        // 失败/切 tab 的路径可能还挂着占位高度；先结清布局再夹取，不能用虚高的 extent。
        InfoScroll.UpdateLayout();
        if (restoreOffset)
        {
            var target = PlayerInfoScrollRestorePolicy.ClampOffset(
                restore.Offset, InfoScroll.ExtentHeight, InfoScroll.ViewportHeight);
            InfoScroll.ScrollToVerticalOffset(target);
        }
    }

    private bool IsRestoringInfoScrollForCurrentVideo
        => _infoScrollRestore is { } restore && restore.Bvid == _currentBvid;
}
