using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BiliDesk.Helpers;
using BiliDesk.Models;

using BiliDesk.Services.Playback;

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

        /// <summary>
        /// 正在为哪一代次(_loadGen)拉快照; 0 = 没有在拉。
        /// ★ 用代次而不是 bool: 换片时旧代次的请求晚回来, 既不能把新一代"正在拉"的标志误清掉,
        ///   也不能因为旧请求在飞就把新一代的请求挡在门外(后者会让 InfoLoading 永久为真,
        ///   预览直到重进才恢复 —— 正是"缩略图偶尔没了、退出重进又好了"的坑)。
        /// </summary>
        public int InfoLoadingGen;

        /// <summary>已发起快照请求的次数(换片归零; 悬停补拉有上限, 防无快照视频无限请求)。</summary>
        public int InfoLoadAttempts;

        /// <summary>上一次发起快照请求的时刻(Environment.TickCount64), 用于补拉的冷却节流。</summary>
        public long LastAttemptTick;

        /// <summary>最近一次气泡对应的滑块值(0~1000), 供"快照晚到时补画"仍定位到同一时刻。</summary>
        public double LastHintValue;

        public void Reset()
        {
            Info = null;
            RequestToken = null;
            Sheet = -1;
            Col = -1;
            Row = -1;
            InfoLoadingGen = 0;
            InfoLoadAttempts = 0;
            LastAttemptTick = 0;
            LastHintValue = 0;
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
        // 本代次已在拉取就不再叠加(初始拉取与悬停补拉共用本方法)。
        // ★ 只挡"同代次"的在途请求: 旧代次还没回来时, 新代次仍要能发起(否则会永久卡住)。
        if (_thumbPreview.InfoLoadingGen == gen) return;

        _thumbPreview.InfoLoadingGen = gen;
        _thumbPreview.InfoLoadAttempts++;
        _thumbPreview.LastAttemptTick = Environment.TickCount64;
        try
        {
            var (ok, _, info) = await Svc.Api.GetVideoShotAsync(aid, cid);
            if (_closing) return;
            // 换片/连点: 慢回来的旧响应不能挂到新片上。
            if (gen != _loadGen) return;
            if (!ok || info == null) return;

            _thumbPreview.Info = info;
            _thumbPreview.RequestToken = null;
            _thumbPreview.Sheet = -1;
            _thumbPreview.Col = -1;
            _thumbPreview.Row = -1;
            // ★ 关键: 快照是后台异步拉的。若用户在它返回前就把指针停在了进度条上,
            //   气泡已显示(只是没有图), 但之后不会再收到 MouseMove。这里主动补画,
            //   否则"换到新视频后缩略图有时不生效, 要动一下鼠标才出来"。
            RefreshThumbnailIfVisible();
        }
        finally
        {
            // 只清"自己这一代"的占用: 若期间已有更新的代次接管(InfoLoadingGen 变了),
            // 绝不能把它清掉, 否则新一代会被旧请求的收尾误判成"没在拉"而重复发起。
            if (_thumbPreview.InfoLoadingGen == gen) _thumbPreview.InfoLoadingGen = 0;
        }
    }

    /// <summary>
    /// 快照(或单帧图)晚到时的**补画**: 若气泡此刻正显示(用户正悬停/拖动), 用最近一次的
    /// 滑块值重走一遍 <c>UpdateProgressDragHint</c> —— 重新取帧、量高、定位并上屏。
    /// 气泡不显示时什么都不做(避免无谓计算)。
    /// </summary>
    private void RefreshThumbnailIfVisible()
    {
        if (_closing) return;
        if (ProgressHint == null || ProgressHint.Visibility != Visibility.Visible) return;
        UpdateProgressDragHint(_thumbPreview.LastHintValue);
    }

    /// <summary>
    /// 悬停触发的**按需补拉**: 初始后台拉取偶发失败(多为 B 站 -412 IP 限流抖动)时, 用户一旦悬停
    /// 就再试一次, 避免"有时打开新视频预览一直空着、要退出重进才好"。用冷却(2.5s)+上限(6 次)
    /// 节流: 既不连打请求, 也能在 -412 抖动窗口过去后自愈; <see cref="Services.ApiClient"/> 内部
    /// 还会对单次 -412 做退避重试, 所以通常一两次就能成功。
    /// </summary>
    private void MaybeRetryVideoShot()
    {
        if (_closing || _isLive || _isLocalPlayback) return;
        if (_thumbPreview.Info != null || _thumbPreview.InfoLoadingGen == _loadGen) return;
        if (_thumbPreview.InfoLoadAttempts >= 6) return;
        if (Environment.TickCount64 - _thumbPreview.LastAttemptTick < 2500) return;
        _ = LoadVideoShotAsync(_loadGen, ResolveShotAid(), _currentCid);
    }

    /// <summary>
    /// 切换气泡的「带图 / 只有时间」两种形态(2026-12-04)。
    ///
    /// ★ 时间读数有两个宿主: 有预览时是压在画面底部居中的深色胶囊
    ///   (<c>ProgressHintTimeChip</c>, 里面是 <c>ProgressHintTimeOverlay</c>),
    ///   没有预览(直播/本地/无快照)时退回图框下方那个胶囊
    ///   (<c>ProgressHintTextChip</c>, 里面是 <c>ProgressHintText</c>)。
    ///   两者必须**一起**切 —— 否则图框收起后时间也跟着消失, 气泡就成了空壳。
    /// ★ 切的是**胶囊**而不是里面的 TextBlock: 气泡底板在 2026-12-04 改成透明后,
    ///   胶囊本身是有底/有描边的可视元素, 只把文字 Collapsed 会留下一个空胶囊。
    /// </summary>
    private void SetThumbFrameVisible(bool on)
    {
        if (ProgressHintThumbFrame != null)
            ProgressHintThumbFrame.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (ProgressHintTimeChip != null)
            ProgressHintTimeChip.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (ProgressHintTextChip != null)
            ProgressHintTextChip.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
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
            // ★ 只清"这一次显示", 绝不能 _thumbPreview.Reset() —— 那会把 InfoLoadAttempts /
            //   InfoLoadingGen / LastHintValue 一起清掉: 悬停补拉的计数永远归零(退化成无限重试)。
            SetThumbFrameVisible(false);
            ProgressHintImage.Source = null;
            _thumbPreview.RequestToken = null;
            _thumbPreview.Sheet = -1;
            _thumbPreview.Col = -1;
            _thumbPreview.Row = -1;
            // 没有快照但这是可预览的在线视频: 后台那次可能失败(-412/网络抖动)/被换片代次吃掉了, 悬停补拉。
            if (info == null) MaybeRetryVideoShot();
            return;
        }

        // 先亮出图框(固定 192×108), 让后续 Measure 拿到稳定尺寸; 图还没到就是占位图标。
        SetThumbFrameVisible(true);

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
