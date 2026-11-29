using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Views;

/// <summary>
/// 进度条悬停/拖动的**画面预览**(2026-11-29)。
///
/// 数据源是 B 站 <c>x/player/videoshot</c> 的雪碧图(见 <see cref="Services.ApiClient.GetVideoShotAsync"/>)。
/// 交互与「目标时间气泡」严格同步: 指针指到哪, 就取那个时间点之后最近的一帧裁出来显示。
///
/// ★ 状态为什么收进一个引用类型对象 <see cref="ThumbnailPreviewState"/>:
///   PlayerWindow 有一个 DEBUG 自检(<c>VerifyResetCoverage</c>), 会点名"新增了基础类型字段
///   却没登记换片重置"的情况。把 Info/RequestToken/Sheet/Col/Row 都塞进引用类型里,
///   换片时只需 <c>_thumbPreview.Reset()</c> 一处, 既不会漏登记, 也不会留下上一片的残留帧。
/// ★ 稳定性: 换片用 <c>_loadGen</c> 代次丢弃旧响应; 悬停快速移动用 <see cref="ThumbnailPreviewState.RequestToken"/>
///   只让"最新一次请求"上屏, 慢回来的旧请求直接丢弃, 不会出现"指针在 A, 图却是 B"。
/// ★ 性能: 雪碧图统一走 <see cref="CoverLoader"/>(内存 LRU + 磁盘缓存 + 在途去重),
///   同一张图不会重复下载; 同一帧不会重复裁剪。
/// </summary>
public partial class PlayerWindow
{
    private sealed class ThumbnailPreviewState
    {
        /// <summary>当前视频的快照信息(null = 没有/还没取到, 不显示预览)。</summary>
        public VideoShotInfo? Info;

        /// <summary>最近一次异步取图请求的令牌; 只有令牌仍相等的响应才允许上屏。</summary>
        public object? RequestToken;

        /// <summary>当前已请求/已显示的帧网格坐标(-1 表示无)。用于"同一帧不重复处理"。</summary>
        public int Sheet = -1;
        public int Col = -1;
        public int Row = -1;

        public void Reset()
        {
            Info = null;
            RequestToken = null;
            Sheet = -1;
            Col = -1;
            Row = -1;
        }
    }

    private readonly ThumbnailPreviewState _thumbPreview = new();

    /// <summary>
    /// 解析当前视频用于快照查询的 aid。
    /// ★ 普通投稿直接用详情里的 <see cref="_aid"/>; 番剧/PGC 若详情没给 aid(为 0),
    ///   从选集表按 cid 找到对应 <see cref="BangumiEpisode.Aid"/> 兜底。
    /// </summary>
    private long ResolveShotAid()
    {
        if (_aid > 0) return _aid;
        var ep = _bangumi?.Episodes.FirstOrDefault(e => e.Cid == _currentCid);
        return ep?.Aid ?? 0;
    }

    /// <summary>
    /// 后台拉取当前视频的快照信息(与取流并行, **不挡起播**)。
    /// ★ 失败静默: 没有预览而已, 不能影响播放, 也不能弹提示。
    /// ★ <paramref name="gen"/> 与 <c>_loadGen</c> 比对: 用户连点两个视频时, 慢回来的旧响应
    ///   不能把上一条视频的缩略图信息挂到新片上。
    /// </summary>
    private async Task LoadVideoShotAsync(int gen, long aid, long cid)
    {
        if (_closing || _isLive || _isLocalPlayback) return;
        if (aid <= 0 || cid <= 0) return;

        var (ok, _, info) = await Svc.Api.GetVideoShotAsync(aid, cid);
        if (_closing || !ok || info == null) return;
        if (gen != _loadGen) return;

        _thumbPreview.Info = info;
        _thumbPreview.RequestToken = null;
        _thumbPreview.Sheet = -1;
        _thumbPreview.Col = -1;
        _thumbPreview.Row = -1;
    }

    /// <summary>
    /// 按目标时间更新气泡里的画面预览。由 <c>UpdateProgressDragHint</c> 在算好 <paramref name="targetMs"/>
    /// 之后调用(悬停与拖动两条路径共用)。
    /// </summary>
    private void UpdateProgressThumbnail(long targetMs)
    {
        if (_closing || ProgressHintThumbFrame == null || ProgressHintImage == null) return;

        var info = _thumbPreview.Info;
        if (info == null || !info.IsUsable || _isLive || _isLocalPlayback)
        {
            // 没有预览能力(直播/本地/无快照): 收起图片层, 气泡只剩时间与章节名。
            ProgressHintThumbFrame.Visibility = Visibility.Collapsed;
            ProgressHintImage.Source = null;
            _thumbPreview.Reset();
            return;
        }

        // 先亮出图框(固定 160×90), 让后续 Measure 拿到稳定尺寸; 图还没到就是深色占位。
        ProgressHintThumbFrame.Visibility = Visibility.Visible;

        var frame = VideoThumbnailMap.FrameIndexAt(targetMs / 1000.0, info.IndexSeconds);
        if (!VideoThumbnailMap.TryLocate(frame, info.XLen, info.YLen, info.ImageUrls.Count,
                out var sheet, out var col, out var row))
        {
            // 帧下标算到了图外(数据异常): 宁可不出图, 也不裁错一块。
            ProgressHintImage.Source = null;
            return;
        }

        // 同一帧且已经有图 / 已在取: 不重复起任务, 避免每挪 1px 都重开一次。
        var sameFrame = _thumbPreview.Sheet == sheet &&
                        _thumbPreview.Col == col &&
                        _thumbPreview.Row == row;
        if (sameFrame && (ProgressHintImage.Source != null || _thumbPreview.RequestToken != null))
            return;

        _thumbPreview.Sheet = sheet;
        _thumbPreview.Col = col;
        _thumbPreview.Row = row;

        var url = info.ImageUrls[sheet];
        var decodeWidth = info.SheetPixelWidth;

        // 命中内存缓存 → 同步裁剪上屏(秒开, 不闪)。
        if (CoverLoader.TryGetCached(url, decodeWidth, out var cached) && cached != null)
        {
            _thumbPreview.RequestToken = null;
            ApplyThumbnailCrop(cached, info, col, row);
            return;
        }

        // 未缓存 → 异步取。同一张图在途时 CoverLoader 会复用同一个 Task;
        // 这里用 token 保证只有"最后一次"请求的结果能上屏。
        var token = new object();
        _thumbPreview.RequestToken = token;
        _ = LoadSheetAsync(info, url, decodeWidth, sheet, col, row, token);
    }

    private async Task LoadSheetAsync(VideoShotInfo info, string url, int decodeWidth,
        int sheet, int col, int row, object token)
    {
        BitmapImage? bmp = null;
        try { bmp = await CoverLoader.LoadAsync(url, decodeWidth); }
        catch { bmp = null; }

        if (_closing) return;
        // 只认"最新一次"请求; 被新帧顶掉的旧响应直接丢弃(清令牌让同帧可以重试)。
        if (!ReferenceEquals(_thumbPreview.RequestToken, token)) return;
        if (bmp == null)
        {
            _thumbPreview.RequestToken = null;
            return;
        }
        if (!ReferenceEquals(_thumbPreview.Info, info)) return;
        if (_thumbPreview.Sheet != sheet || _thumbPreview.Col != col || _thumbPreview.Row != row) return;

        _thumbPreview.RequestToken = null;
        ApplyThumbnailCrop(bmp, info, col, row);
    }

    /// <summary>把雪碧图上 <paramref name="col"/>/<paramref name="row"/> 这一格裁出来贴到气泡上。</summary>
    private void ApplyThumbnailCrop(BitmapSource sheet, VideoShotInfo info, int col, int row)
    {
        if (ProgressHintImage == null) return;
        try
        {
            if (!VideoThumbnailMap.TryCropRect(col, row, info.XLen, info.YLen, info.XSize, info.YSize,
                    sheet.PixelWidth, sheet.PixelHeight,
                    out var x, out var y, out var w, out var h))
            {
                ProgressHintImage.Source = null;
                return;
            }
            var crop = new CroppedBitmap(sheet, new Int32Rect(x, y, w, h));
            crop.Freeze();
            ProgressHintImage.Source = crop;
        }
        catch
        {
            ProgressHintImage.Source = null;
        }
    }
}
