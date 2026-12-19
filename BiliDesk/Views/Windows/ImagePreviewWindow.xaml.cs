using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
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

    /// <summary>模糊铺底强度: 深色画面下 0.14; 浅色画布下要更淡, 否则整片发灰(2026-12-19 浅色模式)。</summary>
    private const double BackdropOpacityDark = 0.14;
    private const double BackdropOpacityLight = 0.08;

    /// <summary>查看器主题切换按钮(底部工具条最后一组)字形: 太阳(E706)= 当前浅色, 月亮(E708)= 当前深色。
    /// ★ 别换成 E70B —— 那个字形是"一页折角的纸", 不是月亮(播放器侧实测确认过)。</summary>
    private const string ViewerThemeLightGlyph = "\uE706";
    private const string ViewerThemeDarkGlyph = "\uE708";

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

    /// <summary>
    /// 后台自动升级原图进行中(与 <see cref="_originalBusy"/> 分开记):
    /// 自动升级是静默行为, 不把按钮文字改成"正在加载原图…", 也不立即改变工具条的显隐,
    /// 而是保持上一张时的显隐把 <see cref="_autoUpgradeBusy"/> 期间的布局稳住
    /// (用户报"切图时底部控制栏像变长了, 图片加载出来又变回去")。
    /// </summary>
    private bool _autoUpgradeBusy;

    /// <summary>底部"查看原图"分组当前是否显示 —— 自动升级期间拿它当"保持现状"的基准。</summary>
    private bool _originalEntryVisible;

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

        // ★ 窗口几何记忆必须在 Show() 之前套用(2026-12-13): 晚于 Show 会先按 XAML 的
        //   1120×760 闪一下再跳到记忆尺寸。位置还要配合 WindowStartupLocation=Manual,
        //   否则 WPF 会用 CenterOwner 的居中结果覆盖手写的 Left/Top。
        ApplyRememberedWindowPlacement();
        SizeChanged += (_, _) => QueueWindowPlacementSave();
        LocationChanged += (_, _) => QueueWindowPlacementSave();
        SourceInitialized += OnPlacementSourceInitialized;
        Loaded += (_, _) => ReapplyRememberedPlacement();

        PreviewImage.SizeChanged += (_, _) => UpdateZoomText();
        KeyDown += OnKey;
        // 鼠标侧键 = 退出查看器(2026-12-15 用户要求"补上侧键退出")。挂在窗口隧道上,
        // 画面/工具条上的控件(会吃掉普通 MouseDown)也挡不住它。
        PreviewMouseDown += OnViewerPreviewMouseDown;
        Closed += OnClosed;
        // 图片查看器主题(2026-12-19): 顶栏渐变/铺底强度是代码取色, 要自己订阅重刷;
        // XAML 里的 ImageViewer* 笔刷走 DynamicResource 自动跟随。退订在 OnClosed。
        ThemeService.Instance.ImageViewerThemeChanged += OnViewerThemeChanged;
        ApplyViewerTheme();
        UpdateToolbar();
    }

    // ------------------------------------------------------------ 查看器主题(2026-12-19)

    /// <summary>底部工具条里的太阳/月亮按钮: 浅色 ↔ 深色, 点一次切一次。</summary>
    private void OnViewerThemeToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        // ★ 判据用解析后的 IsImageViewerLight(跟随应用主题时枚举值看不出当前是哪一种);
        //   写入的是**显式** Light/Dark, 不写 FollowApp —— 点了就该记住, 不被应用主题冲掉。
        var light = ThemeService.Instance.IsImageViewerLight;
        ThemeService.Instance.SetImageViewerTheme(
            light ? ImageViewerTheme.Dark : ImageViewerTheme.Light);
        // SetImageViewerTheme 会触发 ImageViewerThemeChanged, 但别指望事件顺序, 这里显式再刷一次。
        ApplyViewerTheme();
    }

    /// <summary>同步主题按钮的图标与提示(画的是当前状态, 与播放器顶栏同款)。</summary>
    private void UpdateViewerThemeButton()
    {
        if (ViewerThemeGlyph == null) return;
        var light = ThemeService.Instance.IsImageViewerLight;
        ViewerThemeGlyph.Text = light ? ViewerThemeLightGlyph : ViewerThemeDarkGlyph;
        BtnViewerTheme.ToolTip = light
            ? "查看器主题: 浅色（点击切换到深色）"
            : "查看器主题: 深色（点击切换到浅色）";
    }

    /// <summary>
    /// 把当前查看器配色(跟随应用主题解析后的生效值)落到代码取色的两处:
    /// 顶栏渐变(渐变笔刷不参与 ThemeService 换色)与模糊铺底强度。可重复调用。
    /// </summary>
    private void ApplyViewerTheme()
    {
        var light = ThemeService.Instance.IsImageViewerLight;
        TopBarScrim.Background = (Brush)FindResource(
            light ? "ViewerTopBarLightBrush" : "ViewerTopBarDarkBrush");
        BackdropImage.Opacity = light ? BackdropOpacityLight : BackdropOpacityDark;
        UpdateViewerThemeButton();
    }

    private void OnViewerThemeChanged() => ApplyViewerTheme();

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
        _autoUpgradeBusy = false;
        _originalEntryVisible = false;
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
        _autoUpgradeBusy = false;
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
            // ★ 先把"即将自动升级"标记立起来再 Show: UpdateToolbar 看到忙碌态会保持上一张的
            //   工具条显隐, 不会先露出"查看原图"等原图到了再收起(那正是切图时工具条变长的来源)。
            _autoUpgradeBusy = !_autoTried.Contains(url);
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

        // 预览上屏后就会尝试自动升级原图: 同样提前立起忙碌态, 让 Show 保持上一张的工具条显隐
        _autoUpgradeBusy = !_autoTried.Contains(url);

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
            _autoUpgradeBusy = false;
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
        if (!ImageViewerPolicy.HasPreview(url) || !_autoTried.Add(url))
        {
            // 没真正发起自动升级: 把调用方提前立起的忙碌态收掉, 让"查看原图"正常露出
            SetAutoUpgradeBusy(false);
            return;
        }

        var token = _loadCts?.Token ?? CancellationToken.None;
        SetAutoUpgradeBusy(true);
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
            if (!_closed && gen == _loadGen) SetAutoUpgradeBusy(false);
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

        // 只有"当前显示的是预览 + 存在独立原图"时才需要这个入口。
        // ★ 自动升级原图期间保持进入本次加载前的显隐(见 _autoUpgradeBusy / _originalEntryVisible):
        //   升级成功后按钮本来就要收起, 若在预览刚上屏那一帧先露出来再收起, 切图时底部工具条
        //   就会"变长一下又变回去"。等自动升级确定留在预览(原图超限/探测失败)后再一次性露出。
        var showOriginal = _autoUpgradeBusy
            ? _originalEntryVisible
            : hasPreview && !_shownIsOriginal && hasImage;
        _originalEntryVisible = showOriginal;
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

    private void SetAutoUpgradeBusy(bool busy)
    {
        _autoUpgradeBusy = busy;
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

                // 与 LoadCurrentAsync 的②③同一套: 新图是预览时会马上尝试自动升级,
                // 先立忙碌态让 Show 保持上一张的工具条显隐。
                var targetUrl = _urls[_index];
                if (ImageViewerPolicy.HasPreview(targetUrl) && !_autoTried.Contains(targetUrl))
                    _autoUpgradeBusy = true;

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

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        UpdateMaximizeGlyph();
    }

    /// <summary>最大化时图标变成"还原"(两个方框), 提示语也跟着换; 与 View/WindowButtons 同一套字形。</summary>
    private void UpdateMaximizeGlyph()
    {
        if (MaximizeGlyph == null) return;
        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "向下还原" : "最大化";
    }

    /// <summary>
    /// 鼠标侧键(拇指键) = 退出查看器(2026-12-15)。两边的侧键都认 —— 用户不必记哪边是"退",
    /// 看图时随手按一个就能关掉。★ 用隧道(Preview): 画面层自己的 MouseDown 处理会吃掉冒泡事件。
    /// </summary>
    private void OnViewerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1 || e.ChangedButton == MouseButton.XButton2)
        {
            e.Handled = true;
            Close();
        }
    }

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

        if (_autoUpgradeBusy)
        {
            // 自动升级期间"查看原图"可能因保持上一张的显隐而仍然可见:
            // 用户明确要原图时放弃后台自动升级, 改走手动原图(上限 32 MiB)。
            var gen = ++_loadGen;
            CancelLoad();
            _loadCts = new CancellationTokenSource();
            _autoUpgradeBusy = false;
            _ = LoadOriginalAsync(gen, url);
            return;
        }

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

    // ------------------------------------------------------------ 窗口几何记忆(2026-12-13)
    //
    // ★★★ 为什么需要这一节(用户报"每次打开图片查看器都是全屏, 不记忆大小"):
    //   查看器原来在 XAML 里写死 `WindowState="Maximized"`, 而且**完全没有**几何记忆 ——
    //   于是每点开一张图都铺满屏幕, 用户缩到合适大小后关掉, 下次又是全屏。
    //   现在改成"默认 1120×760 常规窗口 + 记住上次的大小/位置/最大化状态"。
    //
    // ★ 规则**完全复用**播放器与主界面那一套(Helpers/PlayerWindowPlacement), 不另写一份:
    //   按虚拟桌面夹取(多屏负坐标合法)、保证至少 160×120 可见。三个窗口同一套口径,
    //   免得以后某处悄悄漂移。
    //
    // ★ 采集时机与播放器一致: SizeChanged/LocationChanged 走 600ms 尾部防抖(拖动时每帧都来,
    //   直接写盘会卡拖动), 拖动结束(WM_EXITSIZEMOVE)立刻补一次。几何**只采进快照**,
    //   落盘只认快照 —— 绝不在关闭时读 RestoreBounds(那时它已被 WPF 清空, 见 _normalPlacement)。
    //   只在**常规态**采: 最大化/最小化时 ActualWidth/Height 是屏幕尺寸, 存进去下次就"一开就铺满"。

    /// <summary>几何落盘的尾部防抖(ms)。拖动时每帧都发 SizeChanged/LocationChanged。</summary>
    private const int PlacementSaveDelayMs = 600;

    /// <summary>记忆位置不可用时, 至少留多少可见面积(与播放器/主界面同一套救援标准)。</summary>
    private const double PlacementVisibleMinWidth = 160;
    private const double PlacementVisibleMinHeight = 120;

    private DispatcherTimer? _placementTimer;

    /// <summary>构造期套用的记忆位置(供 Loaded 时按真实 DPI 二次套用)。</summary>
    private PlayerWindowPlacement.PlacementRect? _rememberedPlacement;

    /// <summary>首次布局 + 二次定位结束前不采几何 —— 那时读到的是默认居中/半成品布局。</summary>
    private bool _placementArmed;

    /// <summary>
    /// 本次窗口是否应该在实体化后直接进入最大化(上次关闭时是最大化)。
    /// ★ 由 <see cref="ApplyRememberedWindowPlacement"/> 置位, 在 <c>SourceInitialized</c> 里兑现 ——
    ///   原因见 <see cref="OnPlacementSourceInitialized"/>。
    /// </summary>
    private bool _restoreMaximized;

    /// <summary>
    /// 最后一次"常规态"的完整几何(DIP)。最大化/最小化期间不更新。
    ///
    /// ★★★ 为什么必须自己存一份, 不能在关闭时读 <see cref="Window.RestoreBounds"/>
    ///   (2026-12-13 真机实测踩到): WPF 在 HWND 销毁时会**把 RestoreBounds 清成 Empty**,
    ///   而 `Closed` 事件恰好在那个时机之后到达 —— 探针实测:
    ///     Closed 之前  restore=120,90.4,980,700   (正常)
    ///     Closed 之中  restore=Empty             (已被清掉)
    ///   ⇒ 关闭时读它会得到 0 尺寸, 于是"最大化关闭 → 重开仍最大化"整条链路失效
    ///   (maximized 记成 false, 常规几何也写不进去)。播放器那边同样只认自己的快照
    ///   (见 PlayerWindow 的 _normalPlacement), 这里是同一套做法。
    /// </summary>
    private PlayerWindowPlacement.PlacementRect _normalPlacement;

    /// <summary>快照是否有效(0 尺寸 / NaN 都视为没有)。</summary>
    private bool _hasNormalPlacement;

    /// <summary>
    /// 套用设置里记住的窗口宽高、位置与最大化状态(构造函数里调, Show 之前)。
    ///
    /// ★ 没记过(宽或高为 0)就什么都不做 —— 保持 XAML 的 1120×760 + CenterOwner 居中,
    ///   这正是"首次使用"应有的样子(而不是以前那样一开就最大化)。
    /// ★ 尺寸要夹进**当前主屏工作区**: 用户换到更小的显示器/改过缩放后, 旧尺寸不能把窗口顶出屏幕。
    /// ★ 位置必须配合 WindowStartupLocation=Manual, 否则 WPF 会用 CenterOwner 覆盖手写的 Left/Top。
    /// ★ 最大化**不在这里设**: 构造期设会让 RestoreBounds 记成整屏尺寸(见
    ///   <see cref="OnPlacementSourceInitialized"/>), 这里只置标记, 等窗口实体化后兑现。
    /// </summary>
    private void ApplyRememberedWindowPlacement()
    {
        var w = Svc.Settings.ImageViewerWindowWidth;
        var h = Svc.Settings.ImageViewerWindowHeight;
        if (w <= 0 || h <= 0) return;

        var maxW = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 32);
        var maxH = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        Width = Math.Clamp((double)w, MinWidth, maxW);
        Height = Math.Clamp((double)h, MinHeight, maxH);

        // 没记过位置 ⇒ 保持 XAML 的 CenterOwner, 只还原大小。
        if (Svc.Settings.ImageViewerWindowLeft is not { } left ||
            Svc.Settings.ImageViewerWindowTop is not { } top) return;

        var virtualScreen = new PlayerWindowPlacement.PlacementRect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        var clamped = PlayerWindowPlacement.ClampToBounds(
            new PlayerWindowPlacement.PlacementRect(left, top, Width, Height),
            virtualScreen,
            PlacementVisibleMinWidth, PlacementVisibleMinHeight);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = clamped.Left;
        Top = clamped.Top;
        _rememberedPlacement = clamped;

        // 上次关闭时是最大化 ⇒ 这次也直接最大化(几何已写好, RestoreBounds 才是对的)。
        if (PlayerWindowPlacement.ShouldRestoreMaximized(
                rememberPlacement: true,
                savedMaximized: Svc.Settings.ImageViewerWindowMaximized,
                clamped, MinWidth, MinHeight))
        {
            // ★ 必须先把"最大化前"的常规几何存进快照: 一旦进入最大化, CaptureNormalPlacement
            //   就不再采(那时 ActualWidth/Height 是屏幕尺寸)。少了这一步, 用户"打开就最大化、
            //   直接关掉"会把常规几何整个丢掉, 下次只能退化成默认尺寸。
            _normalPlacement = clamped;
            _hasNormalPlacement = true;
            // ★★★ 这里**不能**直接 `WindowState = Maximized`(2026-12-13 真机探针实测):
            //   构造期 HWND 还没建出来, 此时设最大化会让 WPF 用"显示器尺寸"当 RestoreBounds,
            //   于是点还原时窗口变成整屏大小(探针实测 980 → 1536)。必须等窗口实体化
            //   (SourceInitialized, 几何已经落到 HWND 上)之后再最大化 —— 见
            //   OnPlacementSourceInitialized。播放器同样是在 Show 之后的路径里做的。
            _restoreMaximized = true;
        }
    }

    /// <summary>
    /// 窗口实体化(HWND 已建、几何已落上去)后兑现"上次是最大化"这件事。
    /// </summary>
    private void OnPlacementSourceInitialized(object? sender, EventArgs e)
    {
        // ★★★ 为什么最大化放在这里而不是构造期(2026-12-13 探针实测):
        //   构造期设 WindowState=Maximized 时 HWND 还不存在, WPF 会把 RestoreBounds 记成
        //   "整块显示器尺寸"(探针: 记下的 980×700 被换成 1536×816), 用户点还原就变成全屏大小。
        //   在 SourceInitialized(HWND 已建、几何已落上去)之后再最大化, RestoreBounds 才是
        //   我们刚写好的常规几何 —— "最大化关闭 → 重开最大化 → 还原回原尺寸"整条链路才对。
        if (!_restoreMaximized) return;
        _restoreMaximized = false;
        WindowState = WindowState.Maximized;
    }

    /// <summary>
    /// 窗口实体化后按真实 DPI 再套一次位置, 然后按"离它最近的显示器"确认可见性,
    /// 最后才放开几何采集。
    ///
    /// ★ 为什么必须再做一次(dotnet/wpf#4127): WPF 的 Left/Top 在窗口创建**之前**是按
    ///   "猜的显示器 DPI"换算的; PerMonitorV2 + 125%/150% 缩放下会换算错, 表现就是
    ///   "第一次打开(居中)正常, 第二次打开(按记忆定位)跑到左上角"。
    /// ★ 可见性兜底放到 Loaded 优先级: 等 WPF 处理完可能的 WM_DPICHANGED 再按真实显示器判断。
    /// </summary>
    private void ReapplyRememberedPlacement()
    {
        if (_rememberedPlacement is { } target)
        {
            Left = target.Left;
            Top = target.Top;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            EnsureVisibleOnScreen();
            // 放开采集闸门之前先采一次: 覆盖"用户打开后没动就关闭"这一最常见的情况。
            CaptureNormalPlacement();
            _placementArmed = true;
        }));
    }

    /// <summary>
    /// 副屏被拔掉 / 显示器重新排列后, 记忆点可能落在虚拟桌面的"洞"里(虚拟桌面矩形包含屏幕间隙)。
    /// 按真实显示器兜一次: 可见面积不足就把窗口居中到那块显示器的工作区。
    /// </summary>
    private void EnsureVisibleOnScreen()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
            if (screen == null) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
            var work = new PlayerWindowPlacement.PlacementRect(
                screen.WorkingArea.Left / scaleX,
                screen.WorkingArea.Top / scaleY,
                screen.WorkingArea.Width / scaleX,
                screen.WorkingArea.Height / scaleY);
            var actual = new PlayerWindowPlacement.PlacementRect(Left, Top, ActualWidth, ActualHeight);
            if (PlayerWindowPlacement.IntersectionArea(actual, work)
                >= PlacementVisibleMinWidth * PlacementVisibleMinHeight) return;

            var w = Math.Min(actual.Width, work.Width);
            var h = Math.Min(actual.Height, work.Height);
            Width = w;
            Height = h;
            Left = work.Left + (work.Width - w) / 2;
            Top = work.Top + (work.Height - h) / 2;
        }
        catch
        {
            // 拿不到屏幕/窗口句柄时保持现状: 位置记忆失败不该影响看图
        }
    }

    /// <summary>几何变化 → (重新)启动落盘定时器。首次定位/最大化期间由 <see cref="_placementArmed"/> 挡住。</summary>
    private void QueueWindowPlacementSave()
    {
        if (!_placementArmed) return;
        if (!IsLoaded || _closed || WindowState != WindowState.Normal) return;

        // ★ 先把这一帧的几何采进快照, 再排落盘: 拖动中每帧都会进来, 快照永远是最新的常规几何;
        //   而真正写盘由 600ms 防抖合并(见 OnPlacementSaveTick)。
        CaptureNormalPlacement();

        _placementTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(PlacementSaveDelayMs)
        };
        _placementTimer.Tick -= OnPlacementSaveTick;
        _placementTimer.Tick += OnPlacementSaveTick;
        _placementTimer.Stop();
        _placementTimer.Start();
    }

    private void OnPlacementSaveTick(object? sender, EventArgs e)
    {
        _placementTimer?.Stop();
        PersistWindowPlacement();
    }

    /// <summary>
    /// 用户刚结束一次"拖窗口 / 拖边缘"(WM_EXITSIZEMOVE)。
    /// ★ 这是常规几何最可靠的时刻: 模态循环结束、窗口已停在最终位置。在这里立刻落盘,
    ///   进程随后就算被杀也不会丢记忆。
    /// </summary>
    protected override void OnModalMoveResizeEnded()
    {
        base.OnModalMoveResizeEnded();
        if (_closed || !IsLoaded) return;
        CaptureNormalPlacement();
        PersistWindowPlacement();
    }

    /// <summary>
    /// 最大化/还原状态变化。
    /// ★ 只在"还原到常规态"时补采一次快照: 从最大化点还原后窗口会回到常规几何,
    ///   那之后用户可能直接关闭 —— 不补采的话快照还停在最大化之前那次的值上
    ///   (通常一样, 但系统可能按显示器几何重新摆放, 差值会被存进去)。
    /// ★ 进入最大化时**不采**: 那时 ActualWidth/Height 是屏幕尺寸, 采了就"一开就铺满"。
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        // 最大化/还原时切换右上角那颗按钮的图标与提示(与 WindowButtons 同款逻辑)。
        UpdateMaximizeGlyph();
        if (_closed || !IsLoaded) return;

        // 用 Loaded 优先级补采: 状态刚变化时 ActualWidth/Height 可能还是旧值。
        if (WindowState == WindowState.Normal)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_closed) return;
                CaptureNormalPlacement();
            }));
        }
    }

    /// <summary>
    /// 从当前窗口值采一份**常规态**快照。最大化/最小化/未布局时一律不采。
    /// ★ 这是几何记忆的唯一数据来源 —— 落盘只认这份快照, 绝不在关闭时读 RestoreBounds
    ///   (那时它已被 WPF 清空, 见 <see cref="_normalPlacement"/> 的实测说明)。
    /// </summary>
    private void CaptureNormalPlacement()
    {
        if (!IsLoaded || _closed) return;
        if (WindowState != WindowState.Normal) return;
        if (ActualWidth < 100 || ActualHeight < 100) return;

        var rect = new PlayerWindowPlacement.PlacementRect(Left, Top, ActualWidth, ActualHeight);
        if (!PlayerWindowPlacement.IsUsable(rect, 100, 100)) return;

        _normalPlacement = rect;
        _hasNormalPlacement = true;
    }

    /// <summary>
    /// 把**快照**里的常规几何 + 当前最大化状态写进设置。拖动结束/防抖到点/关闭都会调。
    ///
    /// ★ 几何与状态必须**同一时刻**写: 只写状态会让"最大化关闭"重开时还原到旧尺寸,
    ///   只写几何又会让最大化状态丢失(播放器那边同款理由, 见 PersistNormalPlacement)。
    /// ★ 最小化关闭: 不采、不写, 保留上一次的好值。
    /// </summary>
    private void PersistWindowPlacement()
    {
        _placementTimer?.Stop();

        if (_closed) return;
        // 最小化: 几何不可信, 保留上一次的好值(绝不写 0/屏幕尺寸进配置)。
        if (WindowState == WindowState.Minimized) return;
        if (!_hasNormalPlacement) return;

        Svc.Settings.SetImageViewerWindowPlacement(
            _normalPlacement.Width, _normalPlacement.Height,
            _normalPlacement.Left, _normalPlacement.Top);
        Svc.Settings.SetImageViewerWindowMaximized(WindowState == WindowState.Maximized);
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
        // ★ 关闭时**不再采几何**(这时 RestoreBounds 已被 WPF 清空, 见 _normalPlacement 的说明),
        //   只用已经采好的快照落盘。放在最前面: 后面拆画面层会让 ActualWidth/Height 归零。
        PersistWindowPlacement();

        _closed = true;
        ThemeService.Instance.ImageViewerThemeChanged -= OnViewerThemeChanged;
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
