using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Views;
using BiliDesk.Views.Controls;

namespace BiliDesk;

/// <summary>
/// 单窗口模式: 从主界面切到播放器时的轻量入场过渡。
///
/// 关键原则:
///   · 不再对整窗/整棵播放器视图做 RenderTargetBitmap 截图（高 DPI 下每张几十 MB，同步光栅化会直接卡帧并制造 LOH GC）；
///   · 不再额外创建顶层临时 Window；过渡层就是 OuterRoot 内的普通 Grid 覆盖层；
///   · 封面放进一个会变的圆角裁剪窗口: 窗口从卡片矩形缓动到视频区矩形、圆角同步收到 0；
///     图内封面始终等比铺满 + 居中裁切(与卡片同一套裁切), 不做非等比拉伸；
///   · 展开通道统一用 Timeline 自带的加速度/减速度比例(见 <see cref="PlayerOpenMotion"/>), 零速度起步、长减速收尾；
///   · 右栏只放少量 Border 搭的静止骨架, 不参与缩放；
///   · 第一段只做封面展开（~240ms），此时 PlayerService 已经在并行预取详情/取流；
///   · 真实播放器挂载并回填卡片种子信息后，整层用缓出曲线短淡出（~150ms）露出真实视图，不截任何位图。
/// </summary>
public partial class MainWindow
{
    private Grid? _playerRevealOverlay;
    private DispatcherTimer? _playerRevealFallback;
    private TaskCompletionSource<bool>? _playerRevealExpandTcs;
    private TaskCompletionSource<bool>? _playerRevealChromeTcs;

    // 最近一次主界面点击的起始矩形 + 已解码封面源（两者都来自已存在的卡片，不新渲染任何位图）。
    private Rect? _playerOpenClickRect;
    private double _playerOpenClickRadius = 8;
    private long _playerOpenClickAt;
    private ImageSource? _playerOpenCoverSource;

    private const int PlayerOpenClickFreshMs = 2500;
    private const int PlayerRevealFallbackMs = 1200;
    private const double PlayerTopBarHeight = 44;

    /// <summary>
    /// 记下"从哪儿点开的播放器": 视频卡片取封面方块(CoverCard)，其它按钮/列表项取自身矩形，
    /// 都不是就给鼠标附近一个小方块。只在主界面可见时记，播放器前台/内嵌页里不覆盖。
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
            ImageSource? coverSource = null;
            for (var d = e.OriginalSource as DependencyObject; d != null; d = NextParent(d))
            {
                if (d is VideoCard card)
                {
                    target = card.FindName("CoverCard") as FrameworkElement ?? card;
                    radius = 8;
                    // 直接复用卡片当前已解码的封面位图（CoverBox.Background 是 ImageBrush），零截图成本。
                    if (card.FindName("CoverBox") is Border coverBox &&
                        coverBox.Background is ImageBrush { ImageSource: { } src })
                    {
                        coverSource = src;
                    }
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
                    coverSource = null;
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
            _playerOpenCoverSource = coverSource;
        }
        catch
        {
            _playerOpenClickRect = null;
            _playerOpenCoverSource = null;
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

    /// <summary>提前起动画入口(PlayerService.Play 在创建播放器视图之前调用)。</summary>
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

        try
        {
            var w = OuterRoot.ActualWidth;
            var h = OuterRoot.ActualHeight;
            var (startRect, startRadius) = ResolvePlayerOpenStart(w, h);
            var targetRect = view != null
                ? ResolveVideoRectFromView(view, w, h) ?? EstimateTargetVideoRect(w, h)
                : EstimateTargetVideoRect(w, h);
            var solidChromeBg = ResolveSolidChromeBackdropBrush();
            var coverSource = _playerOpenCoverSource;

            // 根覆盖层：就是普通 WPF Grid，挂进 OuterRoot，不创建第二个顶层窗口。
            var root = new Grid
            {
                Width = w,
                Height = h,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = solidChromeBg,
                IsHitTestVisible = false,
                ClipToBounds = true,
            };
            Panel.SetZIndex(root, 100);

            // 视频区最终位置的近黑底（直角），垫在裁剪窗口下面：窗口还没铺满时先让视频区暗下来，尾段圆角缺口只露近黑。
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

            // 裁剪窗口容器里只有封面图 + 近黑底：没有右栏、没有工具列、没有顶栏。
            // container 铺满整窗，真正可见的是随动画变化的圆角裁剪窗口(container.Clip)：
            // 窗口从卡片矩形过渡到视频区矩形、圆角同步收到 0；封面图在窗口内等比铺满并居中裁切。
            var container = new Grid
            {
                Width = w,
                Height = h,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Color.FromRgb(1, 1, 1)),
                IsHitTestVisible = false,
            };
            var clip = new RectangleGeometry(startRect, startRadius, startRadius);
            container.Clip = clip;

            ScaleTransform? coverScale = null;
            TranslateTransform? coverTranslate = null;
            var coverScaleFrom = 1.0;
            var coverScaleTo = 1.0;
            var coverXFrom = 0.0;
            var coverXTo = 0.0;
            var coverYFrom = 0.0;
            var coverYTo = 0.0;

            if (coverSource != null && coverSource.Width > 1 && coverSource.Height > 1 &&
                double.IsFinite(coverSource.Width) && double.IsFinite(coverSource.Height))
            {
                var srcW = coverSource.Width;
                var srcH = coverSource.Height;
                var from = PlayerOpenMotion.CoverPlacement(
                    startRect.X, startRect.Y, startRect.Width, startRect.Height, srcW, srcH);
                var to = PlayerOpenMotion.CoverPlacement(
                    targetRect.X, targetRect.Y, targetRect.Width, targetRect.Height, srcW, srcH);
                coverScaleFrom = from.Scale;
                coverScaleTo = to.Scale;
                coverXFrom = from.OffsetX;
                coverXTo = to.OffsetX;
                coverYFrom = from.OffsetY;
                coverYTo = to.OffsetY;

                var cardCover = new Image
                {
                    Source = coverSource,
                    // 元素尺寸 1:1 等于源图宽高(不变形)；等比铺满交给 RenderTransform 的等比缩放，居中裁切交给裁剪窗口。
                    Stretch = Stretch.Fill,
                    Width = srcW,
                    Height = srcH,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    IsHitTestVisible = false,
                };
                RenderOptions.SetBitmapScalingMode(cardCover, BitmapScalingMode.LowQuality);
                coverScale = new ScaleTransform(coverScaleFrom, coverScaleFrom);
                coverTranslate = new TranslateTransform(coverXFrom, coverYFrom);
                var coverTransform = new TransformGroup();
                coverTransform.Children.Add(coverScale);
                coverTransform.Children.Add(coverTranslate);
                cardCover.RenderTransform = coverTransform;
                container.Children.Add(cardCover);
            }
            root.Children.Add(container);

            // 静止外框骨架（顶栏 + 右栏）：位置尺寸都是最终值，不参与动画；从 T=0 就直接盖住旧页面。
            var chromeGrid = BuildPlayerChromePlaceholder(w, h, targetRect, solidChromeBg);
            chromeGrid.Opacity = 1;
            root.Children.Add(chromeGrid);

            OuterRoot.Children.Add(root);
            _playerRevealOverlay = root;
            var expandTcs = view == null
                ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            _playerRevealExpandTcs = expandTcs;
            _playerOpenCoverSource = null;

            var expandDuration = TimeSpan.FromMilliseconds(PlayerOpenMotion.ExpandDurationMs);

            // 裁剪窗口：矩形与圆角共用同一条加速/减速曲线。视觉圆角从 startRadius 平滑收到 0，
            // 不再用定时器在尾段硬删 Clip(那会在圆角还很大时整块跳成直角)。
            var clipAnim = new RectAnimation(startRect, targetRect, new Duration(expandDuration))
            {
                AccelerationRatio = PlayerOpenMotion.AccelerationRatio,
                DecelerationRatio = PlayerOpenMotion.DecelerationRatio,
            };
            if (expandTcs != null)
            {
                // 只认自己这一次的 TCS: 旧过渡被取消后它残留的动画若晚到 Completed, 不能把新一次过渡提前放行。
                clipAnim.Completed += (_, _) =>
                {
                    if (ReferenceEquals(expandTcs, _playerRevealExpandTcs)) CompletePlayerOpenExpand();
                };
            }
            clip.BeginAnimation(RectangleGeometry.RectProperty, clipAnim);
            clip.BeginAnimation(RectangleGeometry.RadiusXProperty, CreatePlayerOpenAnimation(startRadius, 0, expandDuration));
            clip.BeginAnimation(RectangleGeometry.RadiusYProperty, CreatePlayerOpenAnimation(startRadius, 0, expandDuration));

            // 封面：等比缩放 + 中心平移(与卡片同一种居中裁切)，全程不拉伸。
            if (coverScale != null && coverTranslate != null)
            {
                coverScale.BeginAnimation(ScaleTransform.ScaleXProperty, CreatePlayerOpenAnimation(coverScaleFrom, coverScaleTo, expandDuration));
                coverScale.BeginAnimation(ScaleTransform.ScaleYProperty, CreatePlayerOpenAnimation(coverScaleFrom, coverScaleTo, expandDuration));
                coverTranslate.BeginAnimation(TranslateTransform.XProperty, CreatePlayerOpenAnimation(coverXFrom, coverXTo, expandDuration));
                coverTranslate.BeginAnimation(TranslateTransform.YProperty, CreatePlayerOpenAnimation(coverYFrom, coverYTo, expandDuration));
            }

            videoFloor.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(PlayerOpenMotion.FloorFadeInMs)))
                {
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
                });

            _playerRevealFallback ??= new DispatcherTimer(DispatcherPriority.Background);
            _playerRevealFallback.Interval = TimeSpan.FromMilliseconds(PlayerRevealFallbackMs);
            _playerRevealFallback.Tick -= OnPlayerRevealFallbackTick;
            _playerRevealFallback.Tick += OnPlayerRevealFallbackTick;
            _playerRevealFallback.Stop();
            _playerRevealFallback.Start();
            return true;
        }
        catch
        {
            try { CancelPlayerOpenTransition(); } catch { }
            return false;
        }
    }

    /// <summary>
    /// 展开通道共用的速度曲线：前段加速(零速度起步) + 中段匀速 + 后段长减速(零速度收尾)。
    /// 全部用 Timeline 自带能力，不挂自定义缓动回调，动画可留在渲染线程独立推进。
    /// </summary>
    private static DoubleAnimation CreatePlayerOpenAnimation(double from, double to, TimeSpan duration)
        => new(from, to, new Duration(duration))
        {
            AccelerationRatio = PlayerOpenMotion.AccelerationRatio,
            DecelerationRatio = PlayerOpenMotion.DecelerationRatio,
        };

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

    /// <summary>轻量骨架（顶栏 + 右栏底 + 几条占位条）：只用少量 Border，不碰缩放、不截图。</summary>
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
    /// 真实视图已挂载（且右栏已填入当前片的种子信息/骨架）后，把过渡覆盖层做一次短淡出。
    /// 不截任何位图、不强制 UpdateLayout、不等待网络详情；过渡层只是 Opacity 1→0。
    /// </summary>
    internal async Task CrossfadeRevealChromeToRealViewAsync(int beginDelayMs, int durationMs)
    {
        var overlay = _playerRevealOverlay;
        if (overlay == null) return;

        // 进入第二阶段：兜底计时从这一刻重新计时，旧计时不能半路砍掉淡出。
        if (_playerRevealFallback != null)
        {
            _playerRevealFallback.Stop();
            _playerRevealFallback.Interval = TimeSpan.FromMilliseconds(Math.Max(200, beginDelayMs + durationMs + 500));
            _playerRevealFallback.Start();
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _playerRevealChromeTcs = tcs;
        try
        {
            // 退场层用缓出(不是缓入缓出): EaseInOut 在短淡出里前 1/4 几乎看不出变化、尾段又拖沓，
            // 接在展开后的停顿上像"卡了一下才淡"；缓出立刻开始退场、尾段自动减速贴合。
            var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(Math.Max(1, durationMs)))
            {
                BeginTime = TimeSpan.FromMilliseconds(Math.Max(0, beginDelayMs)),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            anim.Completed += (_, _) =>
            {
                if (ReferenceEquals(tcs, _playerRevealChromeTcs)) _playerRevealChromeTcs = null;
                if (ReferenceEquals(overlay, _playerRevealOverlay)) FinishPlayerRevealOverlay(overlay);
                tcs.TrySetResult(true);
            };
            overlay.BeginAnimation(UIElement.OpacityProperty, anim);
        }
        catch
        {
            if (ReferenceEquals(overlay, _playerRevealOverlay)) FinishPlayerRevealOverlay(overlay);
            tcs.TrySetResult(true);
            return;
        }

        // Completed 正常在 begin+duration 左右触发；兜底最多多等 400ms，绝不让过渡层卡住不退。
        await Task.WhenAny(tcs.Task, Task.Delay(Math.Max(0, beginDelayMs) + Math.Max(1, durationMs) + 400));
        if (ReferenceEquals(overlay, _playerRevealOverlay)) FinishPlayerRevealOverlay(overlay);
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
            if (view.FindName("VideoView") is FrameworkElement vv &&
                vv.ActualWidth > 1 && vv.ActualHeight > 1)
            {
                var pt = vv.TransformToVisual(OuterRoot).Transform(new Point(0, 0));
                if (double.IsFinite(pt.X) && double.IsFinite(pt.Y))
                    return new Rect(pt.X, pt.Y, vv.ActualWidth, vv.ActualHeight);
            }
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
        _playerRevealFallback?.Stop();
        var expandTcs = _playerRevealExpandTcs;
        _playerRevealExpandTcs = null;
        expandTcs?.TrySetResult(true);
        var chromeTcs = _playerRevealChromeTcs;
        _playerRevealChromeTcs = null;
        chromeTcs?.TrySetResult(true);
    }

    private void CompletePlayerOpenExpand()
    {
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

    private void FinishPlayerRevealOverlay(Grid overlay)
    {
        if (!ReferenceEquals(overlay, _playerRevealOverlay)) return;
        ResetPlayerRevealFields();
        _playerRevealOverlay = null;
        try
        {
            overlay.BeginAnimation(UIElement.OpacityProperty, null);
            OuterRoot.Children.Remove(overlay);
        }
        catch { /* 主窗口可能已关闭 */ }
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

    /// <summary>立刻结束入场过渡并撤掉覆盖层（切后台、关闭、退出、新点击顶掉旧过渡都走这里）。</summary>
    internal void CancelPlayerOpenTransition()
    {
        var overlay = _playerRevealOverlay;
        ResetPlayerRevealFields();
        _playerRevealOverlay = null;
        if (overlay != null)
        {
            try
            {
                overlay.BeginAnimation(UIElement.OpacityProperty, null);
                OuterRoot.Children.Remove(overlay);
            }
            catch { /* 已随主窗口关闭 */ }
            ScheduleFocusPlayerAfterOverlayClosed();
        }
    }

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
