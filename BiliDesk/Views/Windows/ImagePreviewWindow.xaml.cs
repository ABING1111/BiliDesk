using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using BiliDesk.Helpers;
using BiliDesk.Services;

namespace BiliDesk.Views.Windows;

/// <summary>
/// 图片查看器: 点开封面/头像/动态图/评论图时打开, 支持预览→原图、缩放/拖动、拖动翻页、
/// 保存/复制、键盘操作。
///
/// ★ 形态: 独立非模态窗, 布局与调用方式仍是 <c>new ImagePreviewWindow(); Show(); LoadAsync(...)</c>,
///   只有窗口内容改成"画面占满 + 浮动工具条"。
///
/// ★ 加载分两档(避免点开一张图先等几 MB 的原图):
///   ① 公共 CDN 的图先取 1280 档预览, 上屏后异步探测原图体积;
///   ② 原图 ≤ 8 MiB 自动升级, 否则留给"查看原图"由用户决定; 手动原图的上限是 32 MiB,
///      超过不显示(解码前就用 WIC 元数据拦下, 不会先解一张 1 亿像素的图)。
///
/// ★ 并发: 快速切图会有多次加载同时在飞。用 <see cref="_loadGen"/> 递增作废旧结果,
///   旧请求晚到只允许丢弃, **不允许上屏**(否则会串图)。磁盘缓存与解码在后台线程完成。
///
/// ★ 拖动翻页只在"适配基线"(变换系数 = 1)时生效: 放大后拖动必须留给平移,
///   否则看细节时一拖就翻页。只有邻图已经就位才允许提交翻页, 未就位的拖动会回弹。
/// </summary>
public partial class ImagePreviewWindow : FluentWindow
{
    /// <summary>预览档的解码宽度(与 <see cref="ImageViewerPolicy.PreviewWidth"/> 一致)。</summary>
    private const int PreviewDecodeWidth = ImageViewerPolicy.PreviewWidth;

    /// <summary>
    /// 查看器私有缓存预算。
    /// ★ 为什么不复用 <see cref="CoverLoader"/> 的 24MB 共享缓存: 一张 4096 宽的原图位图
    ///   就有几十 MB, 塞进去会把背后列表的封面全挤掉; 这里单独记账, 关窗即释放。
    /// </summary>
    private const long ViewerCacheBytes = 192L * 1024 * 1024;
    private const int ViewerCacheCount = 6;

    /// <summary>切图后、新图还没解好时上一张的不透明度(让"没反应"看起来像"在加载")。</summary>
    private const double LoadingDimOpacity = 0.35;

    /// <summary>开始拖动翻页的最小水平位移(DIP); 小于它仍按点击/平移处理。</summary>
    private const double SwipeStartDistance = 16;

    private enum DragMode
    {
        None,
        Pan,
        Swipe,
    }

    /// <summary>缓存里的一帧: 位图 + (仅原图)编码字节。</summary>
    private sealed class ViewerImage
    {
        public ViewerImage(BitmapImage bitmap, byte[]? bytes, bool isOriginal)
        {
            Bitmap = bitmap;
            Bytes = bytes;
            IsOriginal = isOriginal;
        }

        public BitmapImage Bitmap { get; }
        public byte[]? Bytes { get; }
        public bool IsOriginal { get; }

        public long Cost
            => (long)Math.Max(1, Bitmap.PixelWidth) * Math.Max(1, Bitmap.PixelHeight) * 4
               + (Bytes?.Length ?? 0);
    }

    /// <summary>整组图片地址(已 Normalize、已去空串)。单图就是长度 1 的组。</summary>
    private string[] _urls = Array.Empty<string>();

    /// <summary>当前显示的是 <see cref="_urls"/> 里的第几张。</summary>
    private int _index;

    /// <summary>加载序号: 快速切图时只有最后一次发起的结果允许上屏。</summary>
    private int _loadGen;

    /// <summary>预取链条代号: 切图就 ++, 旧链条回来只丢弃。</summary>
    private int _prefetchGen;

    private bool _closed;
    private bool _exporting;
    private bool _originalBusy;

    /// <summary>保存时使用的基名(通常是视频标题/UP 名)。</summary>
    private string _suggestedName = "image";

    /// <summary>当前**显示中**的源地址(预览地址或原图地址), 保存用它。</summary>
    private string _displayUrl = "";

    /// <summary>当前显示项在私有缓存里的键, 用于防止它被淘汰。</summary>
    private string _shownKey = "";

    private bool _shownIsOriginal;
    private double _natW, _natH;

    private readonly SizeBoundedCache<ViewerImage> _cache =
        new(ViewerCacheBytes, ViewerCacheCount);

    /// <summary>正在预取的 URL 集合; Count 就是占用的预取通道数。</summary>
    private readonly HashSet<string> _prefetching = new(StringComparer.Ordinal);

    /// <summary>本窗内已经尝试过自动升级原图的 URL(避免每次翻回来都 HEAD 一次)。</summary>
    private readonly HashSet<string> _autoTried = new(StringComparer.Ordinal);

    private bool _prefetchScheduling;
    private CancellationTokenSource? _loadCts;

    private DragMode _mode;
    private bool _mouseDown;
    private bool _settling;
    private int _slideEpoch;
    private Point _pressPoint;
    private Point _lastPoint;

    /// <summary>拖动翻页时右侧/左侧那张的下标; -1 = 没有。</summary>
    private int _neighborIndex = -1;

    private ViewerImage? _neighborImage;

    public ImagePreviewWindow()
    {
        InitializeComponent();

        PreviewImage.SizeChanged += (_, _) => UpdateZoomText();
        KeyDown += OnKey;
        Closed += OnClosed;
        UpdateToolbar();
    }

    /// <summary>单图预览(封面/头像/番剧封面等)。转调整组重载。</summary>
    public Task LoadAsync(string url, string? title = null)
        => LoadAsync(new[] { url }, 0, title);

    /// <summary>
    /// 加载并显示一组图片里的某一张。
    /// 空地址会被丢掉(下标随之换算), 交给窗口的永远是"干净的组 + 对得上的下标"。
    /// </summary>
    public async Task LoadAsync(IReadOnlyList<string>? urls, int index, string? title = null)
    {
        var (clean, target) = PreviewList.Normalize(urls, index);
        _urls = clean;
        _index = target;

        _prefetchGen++;
        _autoTried.Clear();
        _cache.Clear();
        CancelLoad();
        ResetSwipe();
        ResetView();
        _shownKey = "";
        _shownIsOriginal = false;
        _displayUrl = "";
        _originalBusy = false;
        SetStatus(null);
        PreviewImage.Source = null;
        BackdropImage.Source = null;
        PreviewImage.MaxWidth = double.PositiveInfinity;
        PreviewImage.MaxHeight = double.PositiveInfinity;

        _suggestedName = FileNameUtil.Sanitize(
            string.IsNullOrWhiteSpace(title) ? "image" : title!, "image");
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "图片预览" : title!;
        UpdateToolbar();

        if (_urls.Length == 0)
        {
            PreviewImage.Source = null;
            PreviewImage.MaxWidth = double.PositiveInfinity;
            PreviewImage.MaxHeight = double.PositiveInfinity;
            BackdropImage.Source = null;
            ShowMessage("没有可显示的图片", canRetry: false);
            return;
        }

        await LoadCurrentAsync();
    }

    // ------------------------------------------------------------ 加载当前张

    private async Task LoadCurrentAsync()
    {
        if (_urls.Length == 0) return;

        var gen = ++_loadGen;
        CancelLoad();
        _loadCts = new CancellationTokenSource();
        _originalBusy = false;
        ResetSwipe();

        var idx = _index;
        var url = _urls[idx];
        if (url.Length == 0)
        {
            ShowMessage("没有可显示的图片", canRetry: false);
            UpdateToolbar();
            return;
        }

        var previewKey = CacheKey(url, original: false);
        var originalKey = CacheKey(url, original: true);
        var hasPreview = ImageViewerPolicy.HasPreview(url);
        UpdateToolbar();

        // ① 原图已经在本窗缓存里: 同步上屏, 不再探测
        if (_cache.TryGet(originalKey, out var cachedOriginal))
        {
            Show(cachedOriginal, idx);
            StartPrefetch();
            return;
        }

        // ② 预览已缓存: 同步上屏, 之后异步决定要不要升级原图
        if (hasPreview && _cache.TryGet(previewKey, out var cachedPreview))
        {
            Show(cachedPreview, idx);
            StartPrefetch();
            _ = TryAutoUpgradeAsync(gen, url);
            return;
        }

        // ③ 还没有缓存: 保留上一张但压暗, 明说在加载
        if (PreviewImage.Source != null) PreviewImage.Opacity = LoadingDimOpacity;
        ShowMessage(hasPreview ? "正在加载预览图…" : "正在加载原图…", canRetry: false);

        if (!hasPreview)
        {
            await LoadOriginalAsync(gen, url);
            return;
        }

        BitmapImage? preview;
        try
        {
            preview = await CoverLoader.LoadAsync(
                ImageViewerPolicy.PreviewUrl(url),
                PreviewDecodeWidth,
                () => _closed || Volatile.Read(ref _loadGen) != gen,
                cacheInMem: false);
        }
        catch (Exception ex)
        {
            if (gen != _loadGen || _closed) return;
            App.ReportError(ex);
            preview = null;
        }

        if (gen != _loadGen || _closed) return;

        if (preview == null)
        {
            PreviewImage.Opacity = 1.0;
            ShowMessage("预览图加载失败", canRetry: true);
            UpdateToolbar();
            return;
        }

        var image = new ViewerImage(preview, null, isOriginal: false);
        _cache.Put(previewKey, image, image.Cost, previewKey);
        Show(image, idx);
        StartPrefetch();
        _ = TryAutoUpgradeAsync(gen, url);
    }

    /// <summary>
    /// 预览上屏后自动判断能否升级原图。
    /// ★ 体积未知/超过 8 MiB 时静默留在预览 —— 用户仍然有"查看原图"按钮, 不用为一张大图
    ///   在打开时白等一次下载。失败也不弹错误(预览已经在屏幕上, 维持现状最不打扰)。
    /// </summary>
    private async Task TryAutoUpgradeAsync(int gen, string url)
    {
        if (_closed || gen != _loadGen) return;
        if (!ImageViewerPolicy.HasPreview(url)) return;
        if (!_autoTried.Add(url)) return;

        var token = _loadCts?.Token ?? CancellationToken.None;
        SetOriginalBusy(true);
        try
        {
            var length = await OriginalImageLoader.ProbeLengthAsync(
                url, TimeSpan.FromSeconds(3), token);
            if (_closed || gen != _loadGen) return;
            if (length is not long bytes || bytes > ImageViewerPolicy.AutomaticOriginalBytes) return;

            var original = await OriginalImageLoader.LoadAsync(
                url, ImageViewerPolicy.AutomaticOriginalBytes,
                TimeSpan.FromSeconds(30), token);
            if (_closed || gen != _loadGen) return;

            var key = CacheKey(url, original: true);
            var image = new ViewerImage(original.Bitmap, original.Bytes, isOriginal: true);
            _cache.Put(key, image, image.Cost, key);
            _cache.Remove(CacheKey(url, original: false));
            Show(image, _index);
            if (original.Downscaled) SetStatus("大图已按显示上限缩小，保存仍为原图");
        }
        catch (OperationCanceledException)
        {
            // 切图/关窗主动取消, 不是错误
        }
        catch (ImageTooLargeException)
        {
            // 服务端声明的体积与实际不符: 留在预览
        }
        catch (ImageUnsupportedException)
        {
            // 原图格式/尺寸不可用: 留在预览
        }
        catch (TimeoutException)
        {
        }
        catch (HttpRequestException)
        {
        }
        catch (Exception ex)
        {
            if (!_closed && gen == _loadGen) App.ReportError(ex);
        }
        finally
        {
            if (!_closed && gen == _loadGen) SetOriginalBusy(false);
        }
    }

    /// <summary>
    /// 手动加载原图(以及"没有独立预览"时直接加载原图)。上限 32 MiB。
    /// 失败保留已有预览并给出分类提示; 没有任何图时在中间显示错误与重试。
    /// </summary>
    private async Task LoadOriginalAsync(int gen, string url)
    {
        var token = _loadCts?.Token ?? CancellationToken.None;
        SetOriginalBusy(true);
        try
        {
            var original = await OriginalImageLoader.LoadAsync(
                url, ImageViewerPolicy.MaxOriginalBytes,
                TimeSpan.FromSeconds(30), token);
            if (_closed || gen != _loadGen) return;

            var key = CacheKey(url, original: true);
            var image = new ViewerImage(original.Bitmap, original.Bytes, isOriginal: true);
            _cache.Put(key, image, image.Cost, key);
            _cache.Remove(CacheKey(url, original: false));
            Show(image, _index);
            if (original.Downscaled) SetStatus("大图已按显示上限缩小，保存仍为原图");
        }
        catch (OperationCanceledException)
        {
        }
        catch (ImageTooLargeException)
        {
            ReportOriginalFailure(
                gen, "原图超过安全加载上限（32 MiB／约 6711 万像素），请在官方页面查看");
        }
        catch (TimeoutException)
        {
            ReportOriginalFailure(gen, "原图加载超时，请重试");
        }
        catch (HttpRequestException)
        {
            ReportOriginalFailure(gen, "原图下载失败，请重试");
        }
        catch (IOException)
        {
            ReportOriginalFailure(gen, "原图下载失败，请重试");
        }
        catch (ImageUnsupportedException)
        {
            ReportOriginalFailure(gen, "原图无法读取，请重试");
        }
        catch (Exception ex)
        {
            if (!_closed && gen == _loadGen) App.ReportError(ex);
            ReportOriginalFailure(gen, "原图无法读取，请重试");
        }
        finally
        {
            if (!_closed && gen == _loadGen) SetOriginalBusy(false);
        }
    }

    private void ReportOriginalFailure(int gen, string message)
    {
        if (_closed || gen != _loadGen) return;
        PreviewImage.Opacity = 1.0;
        if (PreviewImage.Source != null) SetStatus(message);
        else ShowMessage(message, canRetry: true);
    }

    // ------------------------------------------------------------ 上屏与缓存

    /// <summary>
    /// 把一张位图放到画面层: 设置自然尺寸上限、换模糊铺底、回到适配基线、刷新工具条。
    /// ★ "完整显示"仍由 Uniform 布局保证, 这里没有任何手算的缩放比例。
    /// </summary>
    private void Show(ViewerImage image, int index)
    {
        if (index < 0 || index >= _urls.Length) return;

        using var _diagScope = DiagnosticsState.BeginUiOperation("预览大图上屏");

        _shownKey = CacheKey(_urls[index], image.IsOriginal);
        _shownIsOriginal = image.IsOriginal;
        _displayUrl = image.IsOriginal
            ? _urls[index]
            : ImageViewerPolicy.PreviewUrl(_urls[index]);

        _natW = image.Bitmap.Width > 0 ? image.Bitmap.Width : image.Bitmap.PixelWidth;
        _natH = image.Bitmap.Height > 0 ? image.Bitmap.Height : image.Bitmap.PixelHeight;

        PreviewImage.Source = image.Bitmap;
        PreviewImage.MaxWidth = _natW;
        PreviewImage.MaxHeight = _natH;
        PreviewImage.Opacity = 1.0;
        BackdropImage.Source = CreateBackdrop(image.Bitmap);

        HideMessage();
        SetStatus(null);
        ResetView();
        UpdateToolbar();
    }

    /// <summary>
    /// 模糊铺底: 把当前位图用 <see cref="TransformedBitmap"/> 缩到 ~96px 再交给 BlurEffect。
    /// ★ 直接拿 1280/8192 的位图去模糊, 每帧都要烧一张全屏位图; 缩图后成本可以忽略,
    ///   而 0.14 的透明度下肉眼分不出差别。
    /// </summary>
    private static BitmapSource CreateBackdrop(BitmapSource source)
    {
        try
        {
            var max = Math.Max(source.PixelWidth, source.PixelHeight);
            if (max <= 0) return source;

            var scale = Math.Min(1.0, 96.0 / max);
            var small = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            small.Freeze();
            return small;
        }
        catch
        {
            return source;
        }
    }

    private static string CacheKey(string url, bool original) => original ? url + "|o" : url + "|p";

    private string CurrentUrl
        => _urls.Length > 0 && _index >= 0 && _index < _urls.Length ? _urls[_index] : "";

    // ------------------------------------------------------------ 工具条状态

    private void UpdateToolbar()
    {
        var url = CurrentUrl;
        var hasPreview = url.Length > 0 && ImageViewerPolicy.HasPreview(url);
        var hasImage = PreviewImage.Source != null;

        // 只有"当前显示的是预览 + 存在独立原图"时才需要这个入口
        var showOriginal = hasPreview && !_shownIsOriginal && hasImage;
        OriginalGroup.Visibility = showOriginal ? Visibility.Visible : Visibility.Collapsed;
        OriginalButton.IsEnabled = showOriginal && !_originalBusy;
        OriginalButton.Content = _originalBusy ? "正在加载原图…" : "查看原图";

        SaveButton.IsEnabled = !_exporting && _displayUrl.Length > 0;
        CopyButton.IsEnabled = !_exporting && hasImage;
        SaveButton.ToolTip = _shownIsOriginal ? "保存图片" : "保存预览图";
        CopyButton.ToolTip = _shownIsOriginal ? "复制图片" : "复制预览图";

        FitButton.IsEnabled = hasImage;
        ActualSizeButton.IsEnabled = hasImage;
        ZoomInButton.IsEnabled = hasImage;
        ZoomOutButton.IsEnabled = hasImage;

        UpdateNavState();
    }

    private void UpdateNavState()
    {
        var multi = _urls.Length > 1;
        NavGroup.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        PrevButton.IsEnabled = multi && _index > 0;
        NextButton.IsEnabled = multi && _index + 1 < _urls.Length;
        IndexText.Text = multi ? $"{_index + 1} / {_urls.Length}" : "";
    }

    private void SetOriginalBusy(bool busy)
    {
        _originalBusy = busy;
        UpdateToolbar();
    }

    private void SetStatus(string? text)
    {
        StatusText.Text = text ?? "";
        StatusBorder.Visibility = string.IsNullOrWhiteSpace(text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ShowMessage(string text, bool canRetry)
    {
        MessageText.Text = text;
        RetryButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        MessagePanel.Visibility = Visibility.Visible;
    }

    private void HideMessage() => MessagePanel.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------ 邻图预取

    /// <summary>当前图一上屏就预取相邻的预览档, 把等待挪到"用户看当前这张"的时间里。</summary>
    private void StartPrefetch()
    {
        _prefetchGen++;
        SchedulePrefetch();
    }

    private void SchedulePrefetch()
    {
        if (_closed || _prefetchScheduling || _urls.Length <= 1) return;

        _prefetchScheduling = true;
        try
        {
            var gen = _prefetchGen;
            foreach (var offset in PreviewPreload.Order(_urls.Length, _index))
            {
                if (_prefetching.Count >= PreviewPreload.MaxConcurrent) return;

                var i = _index + offset;
                var url = _urls[i];
                var key = CacheKey(url, original: false);
                if (!ImageViewerPolicy.HasPreview(url)) continue;
                if (_cache.Contains(key) || _cache.Contains(CacheKey(url, original: true))) continue;
                if (!_prefetching.Add(key)) continue;

                _ = PrefetchOneAsync(gen, i, url, key);
            }
        }
        finally
        {
            _prefetchScheduling = false;
        }
    }

    private async Task PrefetchOneAsync(int gen, int index, string url, string key)
    {
        try
        {
            // ★ 预取**不传** abandoned: 用户切到这张时 CoverLoader 的 InFlight 会让两次请求
            //   共用同一个 Task; 预取若判"没人要", 会把用户正要看的那一次一起判死。
            var bitmap = await CoverLoader.LoadAsync(
                ImageViewerPolicy.PreviewUrl(url),
                PreviewDecodeWidth,
                null,
                cacheInMem: false);
            if (bitmap == null || _closed || gen != _prefetchGen) return;
            if (!PreviewPreload.IsWanted(_urls.Length, _index, index)) return;

            var image = new ViewerImage(bitmap, null, isOriginal: false);
            _cache.Put(key, image, image.Cost, _shownKey.Length > 0 ? _shownKey : key);
        }
        catch
        {
            // 预取是尽力而为: 失败时用户切到这张会走正常加载
        }
        finally
        {
            _prefetching.Remove(key);
            if (!_closed) SchedulePrefetch();
        }
    }

    // ------------------------------------------------------------ 缩放 / 平移

    private void ResetView()
    {
        ImageScale.ScaleX = 1;
        ImageScale.ScaleY = 1;
        ImageShift.X = 0;
        ImageShift.Y = 0;
        UpdateZoomText();
    }

    private void UpdateZoomText()
    {
        var percent = ImageViewerPolicy.ZoomPercent(
            ImageScale.ScaleX,
            PreviewImage.ActualWidth,
            _natW);
        ZoomText.Text = Math.Round(percent).ToString("0") + "%";
    }

    private void ApplyScale(double scale)
    {
        if (PreviewImage.Source == null || double.IsNaN(scale)) return;

        // 下限动态化: 当前已经低于 0.1(大图适配出来)时以当前值为下限,
        // 否则滚轮"缩小"会被 clamp 弹回, 表现为越滚越大。
        var min = Math.Min(0.1, ImageScale.ScaleX);
        var s = Math.Clamp(scale, min, 8.0);
        ImageScale.ScaleX = s;
        ImageScale.ScaleY = s;
        UpdateZoomText();
        ClampTranslation();
    }

    /// <summary>
    /// 把平移钳制到有效范围: 图比容器小 ⇒ 必须居中; 比容器大 ⇒ 边缘不得拖进容器内。
    /// 这样任何操作序列之后都能拖回完整视图。
    /// </summary>
    private void ClampTranslation()
    {
        if (_natW <= 0 || _natH <= 0) return;

        var hostW = ImageArea.ActualWidth;
        var hostH = ImageArea.ActualHeight;
        if (hostW <= 0 || hostH <= 0) return;

        var lw = PreviewImage.ActualWidth;
        var lh = PreviewImage.ActualHeight;
        if (lw <= 0 || lh <= 0)
        {
            ImageShift.X = 0;
            ImageShift.Y = 0;
            return;
        }

        var rw = lw * ImageScale.ScaleX;
        var rh = lh * ImageScale.ScaleY;

        ImageShift.X = rw <= hostW
            ? 0
            : Math.Clamp(ImageShift.X, -(rw - hostW) / 2, (rw - hostW) / 2);
        ImageShift.Y = rh <= hostH
            ? 0
            : Math.Clamp(ImageShift.Y, -(rh - hostH) / 2, (rh - hostH) / 2);
    }

    private void ApplyActualSize()
    {
        if (PreviewImage.Source == null) return;

        var layoutWidth = PreviewImage.ActualWidth;
        if (layoutWidth <= 0 || _natW <= 0) return;
        ApplyScale(_natW / layoutWidth);
    }

    private void ToggleActualSize()
    {
        if (PreviewImage.Source == null) return;

        if (Math.Abs(ImageScale.ScaleX - 1.0) < 0.01)
        {
            var layoutWidth = PreviewImage.ActualWidth;
            if (layoutWidth > 0 && _natW > layoutWidth) ApplyScale(_natW / layoutWidth);
        }
        else
        {
            ResetView();
        }
    }

    // ------------------------------------------------------------ 拖动 / 翻页

    private bool CanSwipe
        => _urls.Length > 1 &&
           PreviewImage.Source != null &&
           Math.Abs(ImageScale.ScaleX - 1.0) < 0.001;

    private void OnImageHostMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (_settling) return;

        if (e.ClickCount >= 2)
        {
            EndDrag();
            ResetSwipe();
            ToggleActualSize();
            e.Handled = true;
            return;
        }

        _mouseDown = true;
        _mode = DragMode.None;
        _pressPoint = e.GetPosition(ImageHost);
        _lastPoint = _pressPoint;
        ImageHost.CaptureMouse();
        e.Handled = true;
    }

    private void OnImageHostMouseMove(object sender, MouseEventArgs e)
    {
        if (!_mouseDown) return;

        var p = e.GetPosition(ImageHost);

        if (_mode == DragMode.None)
        {
            var dx = p.X - _pressPoint.X;
            var dy = p.Y - _pressPoint.Y;

            // 位移还很小: 不急着决定是翻页还是平移
            if (Math.Abs(dx) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(dy) < SystemParameters.MinimumVerticalDragDistance)
            {
                _lastPoint = p;
                return;
            }

            if (CanSwipe &&
                Math.Abs(dx) >= SwipeStartDistance &&
                Math.Abs(dx) > Math.Abs(dy) * 1.5)
            {
                _mode = DragMode.Swipe;
                BeginSwipe(dx < 0 ? 1 : -1);
            }
            else if (ImageScale.ScaleX > 1.0001)
            {
                _mode = DragMode.Pan;
                PreviewImage.Cursor = Cursors.SizeAll;
            }
            else
            {
                _lastPoint = p;
                return;
            }
        }

        if (_mode == DragMode.Swipe)
        {
            UpdateSwipe(p);
        }
        else if (_mode == DragMode.Pan)
        {
            ImageShift.X += p.X - _lastPoint.X;
            ImageShift.Y += p.Y - _lastPoint.Y;
        }

        _lastPoint = p;
        e.Handled = true;
    }

    private void OnImageHostMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        var p = e.GetPosition(ImageHost);
        var moved = Math.Abs(p.X - _pressPoint.X) > 2 || Math.Abs(p.Y - _pressPoint.Y) > 2;

        if (_mode == DragMode.Swipe)
        {
            var dy = Math.Abs(p.Y - _pressPoint.Y);
            var dx = Math.Abs(SlideShift.X);
            var threshold = Math.Clamp(ImageArea.ActualWidth * 0.15, 48, 100);
            var commit = _neighborImage != null &&
                         _neighborIndex >= 0 &&
                         dx >= threshold &&
                         dx > dy * 1.5;

            _mode = DragMode.None;
            EndDrag();
            _ = SettleSwipeAsync(commit);
            e.Handled = true;
            return;
        }

        if (_mode == DragMode.Pan) ClampTranslation();

        _mode = DragMode.None;
        EndDrag();

        // 点空白处关闭: 只有事件源真的是画面底(不是图片/提示/按钮)才算
        if (!moved && ReferenceEquals(e.OriginalSource, ImageHost))
        {
            Close();
            return;
        }

        e.Handled = true;
    }

    private void EndDrag()
    {
        _mouseDown = false;
        if (ImageHost.IsMouseCaptured) ImageHost.ReleaseMouseCapture();
        PreviewImage.Cursor = Cursors.Hand;
    }

    private void BeginSwipe(int delta)
    {
        var next = _index + delta;
        if (next < 0 || next >= _urls.Length)
        {
            ClearNeighbor(resetSlide: false);
            return;
        }

        _neighborIndex = next;
        var url = _urls[next];
        var key = CacheKey(url, original: false);

        if (_cache.TryGet(key, out var cached))
        {
            ShowNeighbor(cached, delta);
            return;
        }

        if (ImageViewerPolicy.HasPreview(url))
            _ = LoadNeighborPreviewAsync(next, delta, _loadGen);
    }

    private async Task LoadNeighborPreviewAsync(int next, int delta, int gen)
    {
        try
        {
            var bitmap = await CoverLoader.LoadAsync(
                ImageViewerPolicy.PreviewUrl(_urls[next]),
                PreviewDecodeWidth,
                () => _closed || Volatile.Read(ref _loadGen) != gen,
                cacheInMem: false);

            if (bitmap == null || _closed || gen != _loadGen || _mode != DragMode.Swipe)
                return;
            if (_neighborIndex != next) return;

            var image = new ViewerImage(bitmap, null, isOriginal: false);
            var key = CacheKey(_urls[next], original: false);
            _cache.Put(key, image, image.Cost, _shownKey.Length > 0 ? _shownKey : key);
            ShowNeighbor(image, delta);
        }
        catch
        {
            // 滑动期间的邻图加载失败: 保持空白页, 松手会回弹
        }
    }

    private void ShowNeighbor(ViewerImage image, int delta)
    {
        _neighborImage = image;
        NeighborImage.Source = image.Bitmap;

        var w = image.Bitmap.Width > 0 ? image.Bitmap.Width : image.Bitmap.PixelWidth;
        var h = image.Bitmap.Height > 0 ? image.Bitmap.Height : image.Bitmap.PixelHeight;
        NeighborImage.MaxWidth = w;
        NeighborImage.MaxHeight = h;

        var width = ImageArea.ActualWidth;
        NeighborShift.X = delta > 0 ? width : -width;
        NeighborImage.Visibility = Visibility.Visible;
    }

    private void UpdateSwipe(Point p)
    {
        var width = ImageArea.ActualWidth;
        if (width <= 0) return;

        var dx = p.X - _pressPoint.X;
        var targetDelta = dx < 0 ? 1 : -1;

        // 方向变了: 换到另一侧的邻图(缓存命中就立即可见)
        if (_neighborIndex != _index + targetDelta)
        {
            ClearNeighbor(resetSlide: false);
            BeginSwipe(targetDelta);
        }

        if (_neighborIndex < 0 || _neighborIndex >= _urls.Length)
        {
            SlideShift.X = 0;
            return;
        }

        SlideShift.X = Math.Clamp(dx, -width, width);
    }

    private async Task SettleSwipeAsync(bool commit)
    {
        var width = ImageArea.ActualWidth;
        var shift = SlideShift.X;
        var indexAtStart = _index;
        var next = _neighborIndex;
        var neighbor = _neighborImage;

        _settling = true;
        try
        {
            var target = commit ? Math.Sign(shift) * width : 0.0;
            if (!await AnimateSlideAsync(target)) return;

            if (_closed || _index != indexAtStart || _neighborIndex != next)
            {
                ClearNeighbor(resetSlide: true);
                return;
            }

            if (commit && neighbor != null && next >= 0)
            {
                // 先把邻图提为当前图, 再在同一帧把滑动层归零 —— 视觉上就是"滑到下一张"
                _index = next;
                _neighborIndex = -1;
                _neighborImage = null;
                NeighborImage.Source = null;
                NeighborImage.Visibility = Visibility.Collapsed;
                NeighborShift.X = 0;

                SlideShift.BeginAnimation(TranslateTransform.XProperty, null);
                SlideShift.X = 0;

                Show(neighbor, _index);
                UpdateToolbar();

                // 走统一入口: 命中缓存会同步上屏, 同时接上自动升级与预取
                _ = LoadCurrentAsync();
            }
            else
            {
                ClearNeighbor(resetSlide: true);
            }
        }
        finally
        {
            _settling = false;
        }
    }

    private async Task<bool> AnimateSlideAsync(double target)
    {
        var epoch = ++_slideEpoch;

        if (!SystemParameters.ClientAreaAnimation)
        {
            SlideShift.X = target;
            return true;
        }

        var animation = new DoubleAnimation(SlideShift.X, target, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        SlideShift.BeginAnimation(TranslateTransform.XProperty, animation);

        await Task.Delay(180);

        // 期间被重置(切图/缩放/尺寸变化): 不要再把滑动层设回旧目标
        if (epoch != _slideEpoch) return false;

        SlideShift.BeginAnimation(TranslateTransform.XProperty, null);
        SlideShift.X = target;
        return true;
    }

    private void ClearNeighbor(bool resetSlide)
    {
        _neighborIndex = -1;
        _neighborImage = null;
        NeighborImage.Source = null;
        NeighborImage.Visibility = Visibility.Collapsed;
        NeighborShift.X = 0;

        if (resetSlide)
        {
            _slideEpoch++;
            SlideShift.BeginAnimation(TranslateTransform.XProperty, null);
            SlideShift.X = 0;
        }
    }

    /// <summary>取消正在进行的拖动/回弹, 并把滑动层归零。切图、缩放、窗口尺寸变化都调它。</summary>
    private void ResetSwipe()
    {
        _slideEpoch++;
        SlideShift.BeginAnimation(TranslateTransform.XProperty, null);
        SlideShift.X = 0;

        if (_mode == DragMode.Swipe) EndDrag();
        _mode = DragMode.None;
        _settling = false;
        ClearNeighbor(resetSlide: false);
    }

    // ------------------------------------------------------------ 事件

    private void OnImageHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateZoomText();
        ClampTranslation();

        // 窗口尺寸变了, 邻图的偏移基准也变了: 直接取消这次滑动, 比算半截更稳
        if (_mode == DragMode.Swipe || _neighborIndex >= 0) ResetSwipe();
    }

    private void OnImageHostRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private void OnImageWheel(object sender, MouseWheelEventArgs e)
    {
        if (PreviewImage.Source == null) return;

        ResetSwipe();
        ApplyScale(ImageScale.ScaleX * (e.Delta > 0 ? 1.15 : 1 / 1.15));
        e.Handled = true;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                break;
            case Key.Left:
                Navigate(-1);
                e.Handled = true;
                break;
            case Key.Right:
                Navigate(+1);
                e.Handled = true;
                break;
            case Key.OemPlus or Key.Add:
                ApplyScale(ImageScale.ScaleX * 1.25);
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                ApplyScale(ImageScale.ScaleX / 1.25);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0:
                ApplyActualSize();
                e.Handled = true;
                break;
            case Key.F:
                ResetView();
                e.Handled = true;
                break;
        }
    }

    private void Navigate(int delta)
    {
        if (_urls.Length <= 1) return;

        var next = Math.Clamp(_index + delta, 0, _urls.Length - 1);
        if (next == _index) return;

        ResetSwipe();
        _index = next;
        UpdateToolbar();
        _ = LoadCurrentAsync();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnPrevClick(object sender, RoutedEventArgs e) => Navigate(-1);

    private void OnNextClick(object sender, RoutedEventArgs e) => Navigate(+1);

    private void OnFitClick(object sender, RoutedEventArgs e) => ResetView();

    private void OnActualSizeClick(object sender, RoutedEventArgs e) => ApplyActualSize();

    private void OnZoomInClick(object sender, RoutedEventArgs e)
        => ApplyScale(ImageScale.ScaleX * 1.25);

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
        => ApplyScale(ImageScale.ScaleX / 1.25);

    private void OnOriginalClick(object sender, RoutedEventArgs e)
    {
        if (_originalBusy || _urls.Length == 0) return;
        if (_shownIsOriginal) return;

        var url = _urls[_index];
        if (!ImageViewerPolicy.HasPreview(url)) return;

        _ = LoadOriginalAsync(_loadGen, url);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        HideMessage();
        _ = LoadCurrentAsync();
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var url = _displayUrl;
        if (_exporting || url.Length == 0) return;

        _exporting = true;
        UpdateToolbar();
        try
        {
            var path = await ImageDownloader.SaveAsync(url, _suggestedName);
            if (path == null)
            {
                SetStatus("保存失败，请检查网络或磁盘权限");
                Svc.Toast.Show("保存失败, 请检查网络或磁盘权限");
            }
            else
            {
                SetStatus("已保存: " + path);
                Svc.Toast.Show("已保存 " + Path.GetFileName(path));
            }
        }
        catch (Exception ex)
        {
            SetStatus("保存失败，请重试");
            Svc.Toast.Show("保存失败: " + ex.Message);
        }
        finally
        {
            _exporting = false;
            if (!_closed) UpdateToolbar();
        }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (PreviewImage.Source is not BitmapSource bitmap) return;

        try
        {
            Clipboard.SetImage(bitmap);
            SetStatus("图片已复制到剪贴板");
            Svc.Toast.Show("图片已复制到剪贴板");
        }
        catch
        {
            SetStatus("图片复制失败，请重试");
            Svc.Toast.Show("图片复制失败，请重试");
        }
    }

    // ------------------------------------------------------------ 生命周期

    private void CancelLoad()
    {
        var cts = _loadCts;
        _loadCts = null;
        if (cts == null) return;

        try { cts.Cancel(); }
        catch { /* 已释放 */ }
        try { cts.Dispose(); }
        catch { /* 忽略 */ }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _loadGen++;
        _prefetchGen++;
        CancelLoad();
        _cache.Clear();

        // 缓存里的位图每张 10~35MB, 关窗即放, 不等终结器
        PreviewImage.Source = null;
        BackdropImage.Source = null;
        NeighborImage.Source = null;
    }
}
