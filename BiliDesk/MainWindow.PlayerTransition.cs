using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Views;
using BiliDesk.Views.Controls;

namespace BiliDesk;

/// <summary>
/// 单窗口模式: 从主界面切到播放器时的入场过渡(仿 iOS 从卡片展开 App)。
///
/// 为什么分两段, 而不是动画跑到一半时同步 new PlayerWindow():
///   实测本应用窗口里 WPF 的 RenderTransform 动画在 UI 线程同步阻塞(构造大 XAML ~200ms +
///   建 mpv 引擎 ~130ms)期间不会推进屏幕上的变换, 会卡在半路, 阻塞结束后又瞬间跳满 —— 观感就是卡。
///   所以:
///     第一段(UI 完全空闲, ~380ms): 只缩放"点击卡片封面 + 近黑视频底"到视频区矩形,
///       简单 From/To DoubleAnimation(CubicEase), 屏幕上每帧连续推进。
///     顶栏/右侧信息栏(含右下角工具列)从不参与缩放: 动画一开始就用固定在最终位置的实色外框/骨架
///     迅速盖住上一页残留内容; 第二段真实视图挂载起播后, 再把真实的顶栏+右栏按 1:1 静止快照淡入替换骨架,
///     渐变完成、下方真实播放器首帧也就绪后才撤过渡层 —— 右栏不会先空半秒再突然蹦出来。
/// </summary>
public partial class MainWindow
{
    private Window? _playerRevealOverlay;
    private FrameworkElement? _playerRevealContainer;
    private Image? _playerRevealCardCover;
    private Image? _playerRevealRealChromeImage;
    private ScaleTransform? _playerRevealScale;
    private TranslateTransform? _playerRevealTranslate;
    private DispatcherTimer? _playerRevealFallback;
    private TaskCompletionSource<bool>? _playerRevealExpandTcs;
    private TaskCompletionSource<bool>? _playerRevealChromeTcs;
    private DispatcherTimer? _playerRevealClipTimer;

    // 最近一次主界面点击的起始矩形(OuterRoot 坐标系)与圆角 —— 点击处理时记下, 打开播放器时消费。
    private Rect? _playerOpenClickRect;
    private double _playerOpenClickRadius = 8;
    private long _playerOpenClickAt;

    private static readonly TimeSpan PlayerOpenTransitionDuration = TimeSpan.FromMilliseconds(380);
    private static readonly TimeSpan PlayerOpenCoverFadeDuration = TimeSpan.FromMilliseconds(280);
    private const int PlayerOpenClickFreshMs = 2500;
    private const int PlayerRevealFallbackMs = 900;
    private const double PlayerTopBarHeight = 44;

    /// <summary>
    /// 记下"从哪儿点开的播放器": 视频卡片取封面方块(CoverCard), 其它按钮/列表项取自身矩形,
    /// 都不是就给鼠标附近一个小方块。只在主界面可见时记, 播放器前台/内嵌页里不覆盖。
    /// </summary>
    private void RecordPlayerOpenOrigin(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (RootGrid.Visibility != Visibility.Visible) return;
        if (OuterRoot.ActualWidth <= 1 || OuterRoot.ActualHeight <= 1) return;

        try
        {
            FrameworkElement? target = null;
            var radius = 10.0;
            for (var d = e.OriginalSource as DependencyObject; d != null; d = NextParent(d))
            {
                if (d is VideoCard card)
                {
                    target = card.FindName("CoverCard") as FrameworkElement ?? card;
                    radius = 8;
                    break;
                }
                if (d is ButtonBase button)
                {
                    target = button;
                    radius = Math.Min(button.ActualWidth, button.ActualHeight) * 0.24;
                    break;
                }
                if (d is ListBoxItem item)
                {
                    target = item;
                    radius = 10;
                    break;
                }
            }

            Rect rect;
            if (target != null && target.IsVisible && target.ActualWidth > 1 && target.ActualHeight > 1)
            {
                rect = target.TransformToAncestor(OuterRoot)
                    .TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
                if (rect.Width > OuterRoot.ActualWidth * 0.85 || rect.Height > OuterRoot.ActualHeight * 0.85)
                {
                    rect = SmallTileAround(e.GetPosition(OuterRoot));
                    radius = 16;
                }
            }
            else
            {
                rect = SmallTileAround(e.GetPosition(OuterRoot));
                radius = 16;
            }

            _playerOpenClickRect = ClampToClient(rect, OuterRoot.ActualWidth, OuterRoot.ActualHeight);
            _playerOpenClickRadius = Math.Max(4, Math.Min(radius, 28));
            _playerOpenClickAt = Environment.TickCount64;
        }
        catch
        {
            _playerOpenClickRect = null;
        }
    }

    private static Rect SmallTileAround(Point p)
        => new(p.X - 70, p.Y - 44, 140, 88);

    private static DependencyObject? NextParent(DependencyObject d)
        => VisualTreeHelper.GetParent(d) ?? (d is FrameworkContentElement fce ? fce.Parent : null);

    private static Rect ClampToClient(Rect r, double w, double h)
    {
        if (!double.IsFinite(r.X) || !double.IsFinite(r.Y) ||
            !double.IsFinite(r.Width) || !double.IsFinite(r.Height))
            return new Rect(w * 0.3, h * 0.3, Math.Max(24, w * 0.4), Math.Max(24, h * 0.35));

        var width = Math.Max(24, Math.Min(r.Width, w));
        var height = Math.Max(24, Math.Min(r.Height, h));
        var x = Math.Max(0, Math.Min(r.X, w - width));
        var y = Math.Max(0, Math.Min(r.Y, h - height));
        return new Rect(x, y, width, height);
    }

    private bool CanAnimatePlayerOpen()
        => IsLoaded && IsVisible && WindowState != WindowState.Minimized
           && RootGrid.Visibility == Visibility.Visible
           && !_embeddedMiniActive
           && OuterRoot.ActualWidth > 1 && OuterRoot.ActualHeight > 1;

    /// <summary>
    /// 提前起动画入口(PlayerService.Play 在创建播放器视图之前调用):
    /// 只跑封面缩放这一段; 缩放完成后由 PlayerService 再执行视图创建/起播并撤掉过渡层。
    /// </summary>
    internal bool TryBeginPlayerOpenTransitionEarly()
    {
        if (_playerRevealOverlay != null) return true;
        return TryBeginPlayerOpenTransition(view: null);
    }

    /// <summary>等封面展开段结束(取消/兜底时也会完成, 调用方需自行检查代次与窗口状态)。</summary>
    internal Task WaitForPlayerOpenExpandAsync()
        => _playerRevealExpandTcs?.Task ?? Task.CompletedTask;

    private bool TryBeginPlayerOpenTransition(PlayerWindow? view)
    {
        if (!CanAnimatePlayerOpen() || _playerRevealOverlay != null) return false;

        BitmapSource? snapshot;
        Brush backdrop;
        try
        {
            snapshot = CaptureClientSnapshot();
            backdrop = ResolveWindowBackdropBrush();
        }
        catch
        {
            return false;
        }
        if (snapshot == null) return false;

        var w = OuterRoot.ActualWidth;
        var h = OuterRoot.ActualHeight;
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
        var origin = PointToScreen(new Point(0, 0));

        var (startRect, startRadius) = ResolvePlayerOpenStart(w, h);
        var targetRect = view != null
            ? ResolveVideoRectFromView(view, w, h) ?? EstimateTargetVideoRect(w, h)
            : EstimateTargetVideoRect(w, h);
        var cardSource = CropSnapshot(snapshot, startRect, scaleX, scaleY);

        var root = new Grid { Width = w, Height = h, Background = backdrop };
        var pageImage = new Image
        {
            Source = snapshot,
            Stretch = Stretch.Fill,
            Width = w,
            Height = h,
            IsHitTestVisible = false,
        };
        RenderOptions.SetBitmapScalingMode(pageImage, BitmapScalingMode.LowQuality);
        root.Children.Add(pageImage);

        // 视频区最终位置的近黑实底(直角): 垫在缩放卡片下面, 前 90ms 快速淡入。
        // 这样圆角缺口或缩放尾段的细缝透出来的都是视频底色 #010101, 绝不会透出上一页卡片/文字。
        var videoFloor = new Border
        {
            Width = targetRect.Width,
            Height = targetRect.Height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(targetRect.X, targetRect.Y, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(1, 1, 1)),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        root.Children.Add(videoFloor);

        // 缩放容器里只有封面图和 #010101 底色 —— 没有右栏、没有工具列、没有顶栏。
        var sx = Math.Max(0.01, startRect.Width / targetRect.Width);
        var sy = Math.Max(0.01, startRect.Height / targetRect.Height);
        var container = new Grid
        {
            Width = targetRect.Width,
            Height = targetRect.Height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransformOrigin = new Point(0, 0),
            Background = new SolidColorBrush(Color.FromRgb(1, 1, 1)),
        };
        // 起始视觉圆角精确等于点击卡片圆角(startRadius / scale); 非等比缩放下 X/Y 分别补偿。
        container.Clip = new RectangleGeometry(
            new Rect(0, 0, targetRect.Width, targetRect.Height),
            Math.Max(1, startRadius / sx),
            Math.Max(1, startRadius / sy));

        if (cardSource != null)
        {
            var cardCover = new Image
            {
                Source = cardSource,
                Stretch = Stretch.Fill,
                Width = targetRect.Width,
                Height = targetRect.Height,
                IsHitTestVisible = false,
            };
            RenderOptions.SetBitmapScalingMode(cardCover, BitmapScalingMode.LowQuality);
            container.Children.Add(cardCover);
            _playerRevealCardCover = cardCover;
        }

        var scale = new ScaleTransform(sx, sy);
        var translate = new TranslateTransform(startRect.X, startRect.Y);
        var transform = new TransformGroup();
        transform.Children.Add(scale);
        transform.Children.Add(translate);
        container.RenderTransform = transform;
        root.Children.Add(container);

        // 静止外框图层(顶栏 + 右栏骨架): 从动画早期就盖住上一页残留内容; 位置与尺寸都是最终布局值, 不参与缩放。
        var chromeBackdrop = ResolveSolidChromeBackdropBrush();
        var chromeGrid = BuildPlayerChromePlaceholder(w, h, targetRect, chromeBackdrop);
        root.Children.Add(chromeGrid);

        // 真实 chrome 快照图层: 视图就绪后只画 TopBar 与 InfoPanel(不含视频区/缩放容器), 1:1 淡入盖住骨架。
        var realChromeImage = new Image
        {
            Stretch = Stretch.Fill,
            Width = w,
            Height = h,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        RenderOptions.SetBitmapScalingMode(realChromeImage, BitmapScalingMode.LowQuality);
        root.Children.Add(realChromeImage);

        var overlay = new Window
        {
            Title = "BiliDesk",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = false,
            Background = backdrop,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = root,
            Left = origin.X / scaleX,
            Top = origin.Y / scaleY,
            Width = w,
            Height = h,
            Topmost = Topmost,
        };
        // 显式落原生 GWLP_HWNDPARENT(Owner): WPF 在 ShowActivated=false 下有时只存托管 Owner 不写原生属主,
        // 导致过渡层被当成无主独立顶层窗口(EnumWindows GW_OWNER=0)。落原生属主后它始终跟随主窗口 Z 序与生命周期。
        overlay.SourceInitialized += (_, _) =>
        {
            try
            {
                var ovHwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
                var ownerHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (ovHwnd != IntPtr.Zero && ownerHwnd != IntPtr.Zero)
                    SetWindowLongPtrW(ovHwnd, -8, ownerHwnd);
            }
            catch { /* 失败不影响过渡层关闭兜底 */ }
        };
        try { overlay.Owner = this; } catch { /* 主窗口句柄还没就绪时退化为无主窗口 */ }

        _playerRevealOverlay = overlay;
        _playerRevealContainer = container;
        _playerRevealRealChromeImage = realChromeImage;
        _playerRevealScale = scale;
        _playerRevealTranslate = translate;
        // 提前起播路径需要把"封面已展开"这件事交给 PlayerService 做第二阶段; 直接播放已存在视图的路径自己收尾。
        _playerRevealExpandTcs = view == null
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;

        try
        {
            overlay.Show();
        }
        catch
        {
            CancelPlayerOpenTransition();
            return false;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scaleXAnim = new DoubleAnimation(sx, 1, PlayerOpenTransitionDuration) { EasingFunction = ease };
        if (view == null)
            scaleXAnim.Completed += (_, _) => CompletePlayerOpenExpand();
        else
            scaleXAnim.Completed += (_, _) => FinishPlayerRevealOverlay(overlay);

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(sy, 1, PlayerOpenTransitionDuration) { EasingFunction = ease });
        translate.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(startRect.X, targetRect.X, PlayerOpenTransitionDuration) { EasingFunction = ease });
        translate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(startRect.Y, targetRect.Y, PlayerOpenTransitionDuration) { EasingFunction = ease });

        if (_playerRevealCardCover != null)
        {
            _playerRevealCardCover.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, 0, PlayerOpenCoverFadeDuration)
                {
                    BeginTime = TimeSpan.FromMilliseconds(50),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
                });
        }

        // 视频区近黑底在前 90ms 淡入; 130ms 后撤掉圆角裁剪, 让尾段与交接阶段的四边完全贴平顶栏/右栏/窗口底。
        videoFloor.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(90))
        {
            BeginTime = TimeSpan.FromMilliseconds(10),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });

        _playerRevealClipTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(130) };
        var clipOverlay = overlay;
        _playerRevealClipTimer.Tick += (_, _) =>
        {
            _playerRevealClipTimer?.Stop();
            _playerRevealClipTimer = null;
            if (ReferenceEquals(clipOverlay, _playerRevealOverlay)) container.Clip = null;
        };
        _playerRevealClipTimer.Start();

        // 外框占位在动画一开始就用 140ms 快速淡入: 右侧立刻变成播放器的信息栏底, 不再留着上一页卡片等半秒。
        chromeGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
        {
            BeginTime = TimeSpan.FromMilliseconds(15),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });

        _playerRevealFallback ??= new DispatcherTimer(DispatcherPriority.Background);
        _playerRevealFallback.Interval = TimeSpan.FromMilliseconds(PlayerRevealFallbackMs);
        _playerRevealFallback.Tick -= OnPlayerRevealFallbackTick;
        _playerRevealFallback.Tick += OnPlayerRevealFallbackTick;
        _playerRevealFallback.Stop();
        _playerRevealFallback.Start();
        return true;
    }

    private Brush ResolveSolidChromeBackdropBrush()
    {
        var solid = (ResolveWindowBackdropBrush() as SolidColorBrush)?.Color
                    ?? Color.FromRgb(0xF3, 0xF3, 0xF3);
        var appBg = (TryFindResource("AppBackgroundBrush") as SolidColorBrush)?.Color ?? solid;
        var a = appBg.A / 255.0;
        var brush = new SolidColorBrush(Color.FromArgb(
            255,
            (byte)(appBg.R * a + solid.R * (1 - a)),
            (byte)(appBg.G * a + solid.G * (1 - a)),
            (byte)(appBg.B * a + solid.B * (1 - a))));
        brush.Freeze();
        return brush;
    }

    /// <summary>搭一个轻量的播放器外框骨架(顶栏 + 右栏底 + 几条占位条), 只用少量 Border, 不碰缩放。</summary>
    private static Grid BuildPlayerChromePlaceholder(double w, double h, Rect videoRect, Brush solidBg)
    {
        var rightX = videoRect.Right;
        var rightW = Math.Max(0, w - rightX);
        var root = new Grid
        {
            Width = w,
            Height = h,
            Opacity = 0,
            IsHitTestVisible = false,
        };

        Brush SkeletonBrush(string key, Color fallback)
        {
            try
            {
                if (Application.Current?.TryFindResource(key) is SolidColorBrush b) return b;
            }
            catch { }
            return new SolidColorBrush(fallback);
        }

        var fill = SkeletonBrush("ControlFillDefaultBrush", Color.FromRgb(0xDD, 0xDD, 0xDD));
        var divider = SkeletonBrush("DividerBrush", Color.FromArgb(0x30, 0x80, 0x80, 0x80));
        var accent = SkeletonBrush("AccentBrush", Color.FromRgb(0xFB, 0x72, 0x99));

        // 顶栏(不用 BorderThickness: WPF 的 Border.Background 不铺边框那 1px, 半透明分隔线会漏出底下的旧页面快照;
        // 实色底铺满整格, 分隔线画成内部子元素叠在实色底上)
        var topBorder = new Border
        {
            Width = w,
            Height = PlayerTopBarHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = solidBg,
        };
        var topGrid = new Grid();
        topGrid.Children.Add(new Border
        {
            Width = 180,
            Height = 13,
            CornerRadius = new CornerRadius(6),
            Background = fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(18, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        topGrid.Children.Add(new Border
        {
            Height = 1,
            Background = divider,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
        });
        topBorder.Child = topGrid;
        root.Children.Add(topBorder);

        if (rightW > 24)
        {
            var panel = new Border
            {
                Width = rightW,
                Height = Math.Max(0, h - PlayerTopBarHeight),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(rightX, PlayerTopBarHeight, 0, 0),
                Background = solidBg,
            };
            var stack = new StackPanel { Margin = new Thickness(20, 16, 20, 0) };
            // tab 行(一实一淡, 提示简介/评论结构)
            var tabRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 20) };
            tabRow.Children.Add(new Border { Width = 36, Height = 14, CornerRadius = new CornerRadius(4), Background = accent, Opacity = 0.85, Margin = new Thickness(0, 0, 22, 0) });
            tabRow.Children.Add(new Border { Width = 36, Height = 14, CornerRadius = new CornerRadius(4), Background = fill, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(tabRow);

            stack.Children.Add(new Border { Width = Math.Min(190, rightW - 48), Height = 20, CornerRadius = new CornerRadius(5), Background = fill, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) });
            stack.Children.Add(new Border { Width = Math.Min(120, rightW - 60), Height = 12, CornerRadius = new CornerRadius(4), Background = fill, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 24) });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 26) };
            for (var i = 0; i < 6; i++)
                actions.Children.Add(new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = fill, Margin = new Thickness(0, 0, 12, 0) });
            stack.Children.Add(actions);

            for (var i = 0; i < 3; i++)
            {
                stack.Children.Add(new Border { Width = Math.Max(80, rightW - 40), Height = 12, CornerRadius = new CornerRadius(4), Background = fill, Opacity = 0.55, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) });
            }
            var panelGrid = new Grid();
            panelGrid.Children.Add(stack);
            panelGrid.Children.Add(new Border
            {
                Width = 1,
                Background = divider,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
            });
            panel.Child = panelGrid;
            root.Children.Add(panel);
        }
        return root;
    }

    /// <summary>
    /// 把真实视图的 TopBar 与 InfoPanel 渲染成一张 1:1 静止快照, 以透明度渐变替换骨架占位。
    /// 视频区保持透明, 底下仍是缩放好的深色视频位(下面是真实播放器的加载遮罩), 工具列不会被缩放。
    /// </summary>
    internal async Task CrossfadeRevealChromeToRealViewAsync(int beginDelayMs, int durationMs)
    {
        var overlay = _playerRevealOverlay;
        var chromeImage = _playerRevealRealChromeImage;
        var view = _embeddedView;
        if (overlay == null || chromeImage == null || view == null || view.IsClosing) return;

        try
        {
            var w = OuterRoot.ActualWidth;
            var h = OuterRoot.ActualHeight;
            if (w <= 1 || h <= 1) return;

            // 简介/评论面板刚切 tab 会自己跑 170ms 的 Opacity 0→1 + 上浮入场(PlayContentTabEnter);
            // 若不先归到终态, 此刻截到的正文是半透明的, 等过渡层关掉又会再亮一遍。直接落到终态,
            // 由外面这层 170ms 的 chrome 整体交叉渐变来承担平滑过渡。
            foreach (var panelName in new[] { "IntroPanel", "CommentsPanel" })
            {
                if (view.FindName(panelName) is FrameworkElement panel &&
                    panel.Visibility == Visibility.Visible && panel.IsLoaded)
                {
                    panel.BeginAnimation(UIElement.OpacityProperty, null);
                    panel.Opacity = 1;
                    if (panel.RenderTransform is TranslateTransform tt)
                    {
                        tt.BeginAnimation(TranslateTransform.YProperty, null);
                        tt.Y = 0;
                    }
                }
            }
            view.UpdateLayout();

            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
            var pw = (int)Math.Ceiling(w * scaleX);
            var ph = (int)Math.Ceiling(h * scaleY);

            // 用 RenderTargetBitmap 整树截一次(ScrollViewer/详情内容才能完整截出; 单画子元素 VisualBrush 会漏 ScrollViewer 内容),
            // 再只裁出 TopBar 与 InfoPanel 两块贴到实色底上, 视频区保持透明交给底下的缩放视频位。
            var fullShot = new RenderTargetBitmap(pw, ph, 96 * scaleX, 96 * scaleY, PixelFormats.Pbgra32);
            fullShot.Render(view);
            fullShot.Freeze();

            var solidChromeBg = ResolveSolidChromeBackdropBrush();
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                DrawRevealChromeRegion(dc, view, view.FindName("TopBar") as FrameworkElement, solidChromeBg, fullShot, scaleX, scaleY);
                DrawRevealChromeRegion(dc, view, view.FindName("InfoPanel") as FrameworkElement, solidChromeBg, fullShot, scaleX, scaleY);
            }
            var bitmap = new RenderTargetBitmap(pw, ph, 96 * scaleX, 96 * scaleY, PixelFormats.Pbgra32);
            bitmap.Render(dv);
            bitmap.Freeze();
            chromeImage.Source = bitmap;
        }
        catch
        {
            return;
        }

        if (!ReferenceEquals(overlay, _playerRevealOverlay)) return;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _playerRevealChromeTcs = tcs;

        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(durationMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(beginDelayMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };
        anim.Completed += (_, _) =>
        {
            if (ReferenceEquals(tcs, _playerRevealChromeTcs)) _playerRevealChromeTcs = null;
            tcs.TrySetResult(true);
        };
        chromeImage.BeginAnimation(OpacityProperty, anim);

        // Completed 正常情况下 170ms 左右触发; 兜底最多多等 250ms, 绝不让过渡层卡住不退。
        await Task.WhenAny(tcs.Task, Task.Delay(durationMs + beginDelayMs + 250));
    }

    private static void DrawRevealChromeRegion(
        DrawingContext dc, Visual relativeTo, FrameworkElement? element, Brush solidBg,
        BitmapSource fullShot, double scaleX, double scaleY)
    {
        if (element == null || !element.IsVisible || element.ActualWidth <= 1 || element.ActualHeight <= 1) return;
        var rect = element.TransformToAncestor(relativeTo)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        if (rect.IsEmpty || rect.Width <= 1 || rect.Height <= 1) return;
        dc.DrawRectangle(solidBg, null, rect);

        var px = Math.Max(0, (int)Math.Round(rect.X * scaleX));
        var py = Math.Max(0, (int)Math.Round(rect.Y * scaleY));
        var cw = Math.Min(fullShot.PixelWidth - px, (int)Math.Round(rect.Width * scaleX));
        var ch = Math.Min(fullShot.PixelHeight - py, (int)Math.Round(rect.Height * scaleY));
        if (cw <= 0 || ch <= 0) return;
        var crop = new CroppedBitmap(fullShot, new Int32Rect(px, py, cw, ch));
        dc.DrawImage(crop, new Rect(rect.X, rect.Y, cw / scaleX, ch / scaleY));
    }

    private (Rect Rect, double Radius) ResolvePlayerOpenStart(double w, double h)
    {
        if (_playerOpenClickRect is Rect clicked &&
            Environment.TickCount64 - _playerOpenClickAt <= PlayerOpenClickFreshMs)
        {
            var rect = ClampToClient(clicked, w, h);
            var radius = Math.Max(4, Math.Min(Math.Max(8, _playerOpenClickRadius), Math.Min(rect.Width, rect.Height) * 0.45));
            _playerOpenClickRect = null;
            return (rect, radius);
        }

        var tileW = Math.Min(w * 0.4, 560);
        if (tileW < 160) tileW = Math.Max(60, w - 16);
        var tileH = Math.Min(h * 0.6, tileW * 9.0 / 16.0);
        var fallback = new Rect((w - tileW) / 2, (h - tileH) / 2, tileW, tileH);
        return (fallback, Math.Max(4, Math.Min(16, Math.Min(tileW, tileH) * 0.22)));
    }

    private Rect? ResolveVideoRectFromView(PlayerWindow view, double w, double h)
    {
        try
        {
            if (view.FindName("VideoView") is not FrameworkElement vv ||
                vv.ActualWidth <= 1 || vv.ActualHeight <= 1) return null;
            // 视图若已挂上可视树按实际位置; 尚未布局时返回 null 走估算。
            var pt = vv.TransformToVisual(OuterRoot).Transform(new Point(0, 0));
            if (double.IsFinite(pt.X) && double.IsFinite(pt.Y))
                return new Rect(pt.X, pt.Y, vv.ActualWidth, vv.ActualHeight);
        }
        catch { }
        return null;
    }

    private static Rect EstimateTargetVideoRect(double w, double h)
    {
        var rightW = PlayerInfoPanelWidth.ForScale(UiScale.Percent);
        if (w - rightW < PlayerInfoPanelWidth.VideoColumnMinWidth)
            rightW = Math.Max(0, w - PlayerInfoPanelWidth.VideoColumnMinWidth);
        var vw = Math.Max(80, w - rightW);
        var vh = Math.Max(60, h - PlayerTopBarHeight);
        return new Rect(0, PlayerTopBarHeight, vw, vh);
    }

    private void ResetPlayerRevealFields()
    {
        _playerRevealClipTimer?.Stop();
        _playerRevealClipTimer = null;
        _playerRevealFallback?.Stop();
        var expandTcs = _playerRevealExpandTcs;
        _playerRevealExpandTcs = null;
        expandTcs?.TrySetResult(true);
        var chromeTcs = _playerRevealChromeTcs;
        _playerRevealChromeTcs = null;
        chromeTcs?.TrySetResult(true);
        _playerRevealContainer = null;
        _playerRevealCardCover = null;
        _playerRevealRealChromeImage = null;
        _playerRevealScale = null;
        _playerRevealTranslate = null;
    }

    private void CompletePlayerOpenExpand()
    {
        // 兜底定时器不停: 第二段构造播放器与 chrome 交叉渐变期间万一卡住, 900ms 兜底仍会收掉过渡层。
        var tcs = _playerRevealExpandTcs;
        _playerRevealExpandTcs = null;
        tcs?.TrySetResult(true);
    }

    private void OnPlayerRevealFallbackTick(object? sender, EventArgs e)
    {
        if (_playerRevealOverlay == null)
        {
            _playerRevealFallback?.Stop();
            return;
        }
        FinishPlayerRevealOverlay(_playerRevealOverlay);
    }

    private void FinishPlayerRevealOverlay(Window overlay)
    {
        if (!ReferenceEquals(overlay, _playerRevealOverlay)) return;
        ResetPlayerRevealFields();
        _playerRevealOverlay = null;
        try { overlay.Close(); } catch { /* 主窗口可能已经把属主窗口一起关了 */ }
        ScheduleFocusPlayerAfterOverlayClosed();
    }

    private void ScheduleFocusPlayerAfterOverlayClosed()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_playerRevealOverlay != null || !IsEmbeddedPlayerForeground || _embeddedView == null) return;
            if (WindowState == WindowState.Minimized || !IsVisible) return;
            try
            {
                Keyboard.Focus(_embeddedView);
                _embeddedView.Focus();
            }
            catch { /* 窗口正在关闭时忽略 */ }
        }));
    }

    /// <summary>立刻结束入场过渡并撤掉过渡窗口(第二阶段切换完成、切后台、关闭、退出都走这里)。</summary>
    internal void CancelPlayerOpenTransition()
    {
        ResetPlayerRevealFields();
        var overlay = _playerRevealOverlay;
        _playerRevealOverlay = null;
        if (overlay != null)
        {
            try { overlay.Close(); } catch { /* 已随主窗口关闭 */ }
            ScheduleFocusPlayerAfterOverlayClosed();
        }
    }

    private BitmapSource? CaptureClientSnapshot()
    {
        var w = OuterRoot.ActualWidth;
        var h = OuterRoot.ActualHeight;
        if (w <= 1 || h <= 1) return null;

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
        var pw = (int)Math.Ceiling(w * scaleX);
        var ph = (int)Math.Ceiling(h * scaleY);
        if (pw <= 0 || ph <= 0) return null;

        var bitmap = new RenderTargetBitmap(pw, ph, 96 * scaleX, 96 * scaleY, PixelFormats.Pbgra32);
        bitmap.Render(OuterRoot);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource? CropSnapshot(BitmapSource snapshot, Rect dipRect, double scaleX, double scaleY)
    {
        try
        {
            var x = (int)Math.Round(dipRect.X * scaleX);
            var y = (int)Math.Round(dipRect.Y * scaleY);
            var cw = (int)Math.Round(dipRect.Width * scaleX);
            var ch = (int)Math.Round(dipRect.Height * scaleY);
            x = Math.Max(0, Math.Min(x, snapshot.PixelWidth - 1));
            y = Math.Max(0, Math.Min(y, snapshot.PixelHeight - 1));
            cw = Math.Max(1, Math.Min(cw, snapshot.PixelWidth - x));
            ch = Math.Max(1, Math.Min(ch, snapshot.PixelHeight - y));

            var source = new CroppedBitmap(snapshot, new Int32Rect(x, y, cw, ch));
            var copy = new RenderTargetBitmap(cw, ch, 96 * scaleX, 96 * scaleY, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawImage(source, new Rect(0, 0, cw, ch));
            copy.Render(dv);
            copy.Freeze();
            return copy;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private Brush ResolveWindowBackdropBrush()
    {
        try
        {
            return (Brush)FindResource(ThemeService.Instance.IsDark ? "WindowSolidDarkBrush" : "WindowSolidLightBrush");
        }
        catch
        {
            return Brushes.Black;
        }
    }
}
