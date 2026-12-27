using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using BiliDesk.Helpers;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 设置向导里的预览图元：全部用真实笔刷画，不依赖任何位图。
///
/// 为什么不用截图：这些预览要跟着主题（浅/深）与强调色一起变，位图做不到。
/// 取色是"构建时取一次"，所以向导在主题变化时会整页重建（见 OnboardingWindow.OnThemeChanged）。
///
/// Build(id) 是唯一入口：数据层（Models/OnboardingCatalog）只存字符串 Id，不持有任何 UI 类型，
/// 测试工程不引用 WPF 仍然能跑那些逻辑。
/// </summary>
internal static class OnboardingIllustrations
{
    private static Brush Res(string key)
        => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;

    private static Color AccentColor
        => Res("AccentBrush") is SolidColorBrush scb ? scb.Color : Color.FromRgb(0xFB, 0x72, 0x99);

    /// <summary>按卡片底色判深/浅（不依赖 ThemeService 状态，渲染探针只换资源字典时也能取对）。</summary>
    private static bool IsDarkPalette()
        => Res("CardBackgroundBrush") is SolidColorBrush scb
           && scb.Color.R * 0.299 + scb.Color.G * 0.587 + scb.Color.B * 0.114 < 128;

    private static SolidColorBrush Tint(Color c, double alpha)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    private static Border Frame(double height) => new()
    {
        Height = height,
        CornerRadius = new CornerRadius(10),
        Background = Res("ControlFillDefaultBrush"),
        BorderBrush = Res("DividerBrush"),
        BorderThickness = new Thickness(1),
        ClipToBounds = true,
    };

    /// <summary>按预览 Id 生成图元。认不出来的 Id 返回空占位，不抛异常（免得一页打不开整窗）。</summary>
    public static FrameworkElement Build(string? id)
    {
        if (string.IsNullOrEmpty(id)) return new Border { Height = 1 };

        var colon = id.IndexOf(':');
        var head = colon < 0 ? id : id[..colon];
        var tail = colon < 0 ? "" : id[(colon + 1)..];

        switch (head)
        {
            case "mini-client": return MiniClient();
            case "material": return MaterialMock(tail);
            case "windowmode": return WindowModeMock(tail == "single");
            case "accent-preview": return AccentPreview();
            case "danmaku": return BuildDanmaku(tail);
            case "related": return RelatedMock(tail == "on");
            case "theme": return ThemeMock(tail);
            case "font": return FontSample(tail != "system");
            case "skip": return SkipBar(tail == "on");
            case "text": return TextSample(ParseDouble(tail, 1.0));
            case "scale": return ScaleMock(ParseDouble(tail, 1.0));
            case "grid": return GridMock((int)ParseDouble(tail, 0));
            case "next": return NextMock(tail == "on");
            case "close": return CloseMock(tail == "tray");
            case "quality":
            {
                var slash = tail.IndexOf('/');
                return slash < 0
                    ? QualityBadge(tail, "")
                    : QualityBadge(tail[..slash], tail[(slash + 1)..]);
            }
            default: return new Border { Height = 1 };
        }
    }

    private static double ParseDouble(string s, double fallback)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    // ------------------------------------------------------------ 主题

    /// <summary>
    /// 主题卡片预览：浅色 / 深色各画一张完整迷你窗口；「跟随系统」画左右两张
    /// （一浅一深）并在中间叠一枚「自动」徽标。
    /// 旧版用一整块白到黑的横向渐变表示跟随系统，中间发灰、内容块还被切成两半，
    /// 看不出是"两套完整外观按系统切换"。
    /// 预览里的窗口用固定的浅/深色值，不跟当前主题走 —— 这一页就是让人比较两者长什么样。
    /// </summary>
    public static FrameworkElement ThemeMock(string kind)
        => kind == "system" ? ThemeSystemMock() : ThemeSolidMock(kind == "dark");

    private static readonly Color ThemeLightBg = Color.FromRgb(0xF4, 0xF5, 0xF7);
    private static readonly Color ThemeLightBar = Colors.White;
    private static readonly Color ThemeLightCard = Color.FromRgb(0xE4, 0xE6, 0xEA);
    private static readonly Color ThemeDarkBg = Color.FromRgb(0x17, 0x17, 0x1A);
    private static readonly Color ThemeDarkBar = Color.FromRgb(0x23, 0x23, 0x27);
    private static readonly Color ThemeDarkCard = Color.FromRgb(0x2C, 0x2C, 0x32);

    private static FrameworkElement ThemeSolidMock(bool dark)
    {
        var canvas = new Grid
        {
            Background = new SolidColorBrush(dark ? ThemeDarkBg : ThemeLightBg),
        };
        canvas.Children.Add(new Border
        {
            Height = 15,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(dark ? ThemeDarkBar : ThemeLightBar),
        });

        var content = new UniformGrid { Columns = 2, Margin = new Thickness(9, 23, 9, 9) };
        for (var i = 0; i < 2; i++)
        {
            content.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Margin = i == 0 ? new Thickness(0, 0, 5, 0) : new Thickness(0),
                Background = new SolidColorBrush(dark ? ThemeDarkCard : ThemeLightCard),
            });
        }
        canvas.Children.Add(content);

        return new Border
        {
            Height = 88,
            CornerRadius = new CornerRadius(8),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Margin = new Thickness(2, 0, 2, 0),
            Child = canvas,
        };
    }

    private static FrameworkElement ThemeSystemMock()
    {
        var root = new Grid { Height = 88, Margin = new Thickness(2, 0, 2, 0) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var light = ThemeMiniWindow(dark: false);
        light.Margin = new Thickness(0, 8, 0, 8);
        Grid.SetColumn(light, 0);
        root.Children.Add(light);

        var dark = ThemeMiniWindow(dark: true);
        dark.Margin = new Thickness(0, 8, 0, 8);
        Grid.SetColumn(dark, 2);
        root.Children.Add(dark);

        // 徽标压在两张窗口的交界处：明确说明"选哪一套由系统决定"，而不是用户手动二选一。
        var badge = new Border
        {
            Width = 38,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = Res("AccentBrush"),
            BorderBrush = Res("CardBackgroundBrush"),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "自动",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res("TextOnAccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumnSpan(badge, 3);
        root.Children.Add(badge);
        return root;
    }

    private static Border ThemeMiniWindow(bool dark)
    {
        var bg = dark ? ThemeDarkBg : ThemeLightBg;
        var bar = dark ? ThemeDarkBar : ThemeLightBar;
        var card = dark ? ThemeDarkCard : ThemeLightCard;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(new Border { Background = new SolidColorBrush(bar) });

        var content = new UniformGrid { Columns = 2, Margin = new Thickness(5, 6, 5, 5) };
        content.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 3, 0),
            Background = new SolidColorBrush(card),
        });
        content.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(card),
        });
        Grid.SetRow(content, 1);
        root.Children.Add(content);

        return new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(bg),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = root,
        };
    }

    // ------------------------------------------------------------ 强调色

    /// <summary>色板圆点（"system" = 虚线圈 + 实心点）。</summary>
    public static FrameworkElement SwatchDot(string hex)
    {
        if (hex == "system")
        {
            // 不写死 34×34：外层 Border 的内框（40 - 边框 2×2 - 内边距 2×1）就是 34。
            // 写死尺寸而内框更小会触发 WPF 的布局裁剪（元素被裁到布局槽），
            // 圆点会被削成"扇形"。
            var ring = new Grid();
            ring.Children.Add(new Ellipse
            {
                Stroke = Res("TextTertiaryBrush"),
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 2, 2 },
            });
            ring.Children.Add(new Ellipse { Width = 13, Height = 13, Fill = Res("TextTertiaryBrush") });
            return ring;
        }

        // 圆点自己**伸展**填满内框（Ellipse 默认 Stretch=Fill），不设固定尺寸。
        return new Grid
        {
            Children = { new Ellipse { Fill = new SolidColorBrush(ParseColor(hex)) } },
        };
    }

    private static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Colors.Gray; }
    }

    /// <summary>色板页右侧的"标签 / 进度条 / 按钮 / 开关"预览，全部用当前强调色。</summary>
    public static FrameworkElement AccentPreview()
    {
        var panel = new StackPanel();

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        tabs.Children.Add(new Border
        {
            BorderBrush = Res("AccentBrush"),
            BorderThickness = new Thickness(0, 0, 0, 3),
            Padding = new Thickness(0, 0, 0, 6),
            Margin = new Thickness(0, 0, 22, 0),
            Child = new TextBlock
            {
                Text = "首页",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res("TextPrimaryBrush"),
            },
        });
        foreach (var s in new[] { "动态", "历史" })
            tabs.Children.Add(new TextBlock
            {
                Text = s,
                FontSize = 15,
                Foreground = Res("TextTertiaryBrush"),
                Margin = new Thickness(0, 0, 22, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        panel.Children.Add(tabs);

        var track = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = Res("DividerBrush"),
            Margin = new Thickness(0, 0, 0, 18),
        };
        var fill = new Grid();
        fill.Children.Add(track);
        fill.Children.Add(new Border
        {
            Height = 6,
            Width = 150,
            CornerRadius = new CornerRadius(3),
            Background = Res("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        panel.Children.Add(fill);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = Res("AccentBrush"),
            Padding = new Thickness(18, 8, 18, 8),
            Child = new TextBlock { Text = "关注", FontSize = 13, Foreground = Brushes.White },
        });

        var sw = new Grid { Width = 44, Height = 26, HorizontalAlignment = HorizontalAlignment.Right };
        sw.Children.Add(new Border { CornerRadius = new CornerRadius(13), Background = Res("AccentBrush") });
        sw.Children.Add(new Ellipse
        {
            Width = 20,
            Height = 20,
            Fill = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 3, 0),
        });
        Grid.SetColumn(sw, 2);
        row.Children.Add(sw);
        panel.Children.Add(row);

        return new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = Res("ControlFillDefaultBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(22),
            Height = 150,
            Child = panel,
        };
    }

    // ------------------------------------------------------------ 字体

    public static FrameworkElement FontSample(bool builtin)
    {
        var family = builtin
            ? UiFont.DefaultFamily
            : new FontFamily("Microsoft YaHei UI, Microsoft YaHei");

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        foreach (var line in new[] { "看视频", "更舒服" })
            stack.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 26,
                FontWeight = FontWeights.Bold,
                FontFamily = family,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = Res("TextPrimaryBrush"),
            });

        var frame = Frame(96);
        frame.Child = stack;
        return frame;
    }

    // ------------------------------------------------------------ 广告跳过

    private static readonly Color AdAmber = Color.FromRgb(0xF0, 0xA0, 0x20);
    private static readonly Color AdAmberText = Color.FromRgb(0xFF, 0xD1, 0x8A);
    private static readonly Color VideoStageA = Color.FromRgb(0x26, 0x25, 0x31);
    private static readonly Color VideoStageB = Color.FromRgb(0x17, 0x17, 0x20);

    /// <summary>
    /// 广告跳过页的两种预览：迷你播放器画面 + 三段式时间线。
    /// 旧版只有两根没有语义的进度条，看不出哪一段是广告、开与关差在哪；
    /// 现在用固定的琥珀色标出「广告」片段，开启时画面里出现真实产品样式的
    /// 「已跳过广告 … 撤回」提示，时间线上用强调色弧线跨过广告段、播放点落在后面。
    /// 未开启时不用强调色，避免和卡片选中态的强调色边框混淆。
    /// </summary>
    public static FrameworkElement SkipBar(bool on)
    {
        var frame = Frame(96);
        var root = new Grid { Margin = new Thickness(10) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var stage = new Border
        {
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            Background = new LinearGradientBrush(VideoStageA, VideoStageB, new Point(0, 0), new Point(1, 1)),
            Padding = new Thickness(8, 0, 8, 0),
            Child = BuildSkipStageContent(on),
        };
        root.Children.Add(stage);

        var timeline = new Grid { Height = 18, Margin = new Thickness(0, 7, 0, 0) };
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34, GridUnitType.Star) });
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(25, GridUnitType.Star) });
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(41, GridUnitType.Star) });

        var track = new Grid { Height = 6, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var w in new[] { "34*", "2", "25*", "2", "41*" })
            track.ColumnDefinitions.Add(ToColumn(w));

        // 正片段用中性色，广告段用琥珀色：颜色语义固定，不随"开启/关闭"改变。
        track.Children.Add(SkipTrackSegment(0, new CornerRadius(3, 0, 0, 3), Res("TextTertiaryBrush"), 0.42));
        track.Children.Add(SkipTrackSegment(2, new CornerRadius(2), new SolidColorBrush(AdAmber), 0.95));
        track.Children.Add(SkipTrackSegment(4, new CornerRadius(0, 3, 3, 0), Res("TextTertiaryBrush"), 0.42));
        timeline.Children.Add(track);

        if (on)
        {
            // 跳过弧线：从广告段起点上方跨到终点（左右各探出几像素盖住缝隙）。
            var arc = new Border
            {
                Height = 12,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(-5, 0, -5, 0),
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                BorderBrush = Res("AccentBrush"),
                BorderThickness = new Thickness(1.6, 1.6, 1.6, 0),
            };
            Grid.SetColumn(arc, 2);
            timeline.Children.Add(arc);

            timeline.Children.Add(SkipPlayhead(4, HorizontalAlignment.Left, new Thickness(-5, 0, 0, -2),
                Res("AccentBrush")));
        }
        else
        {
            timeline.Children.Add(SkipPlayhead(2, HorizontalAlignment.Center, new Thickness(0, 0, 0, -2),
                Res("TextTertiaryBrush")));
        }

        Grid.SetRow(timeline, 1);
        root.Children.Add(timeline);
        frame.Child = root;
        return frame;
    }

    private static ColumnDefinition ToColumn(string star)
    {
        if (star.EndsWith("*", StringComparison.Ordinal))
            return new ColumnDefinition
            {
                Width = new GridLength(double.Parse(star[..^1], CultureInfo.InvariantCulture), GridUnitType.Star),
            };
        return new ColumnDefinition
        {
            Width = new GridLength(double.Parse(star, CultureInfo.InvariantCulture)),
        };
    }

    private static FrameworkElement BuildSkipStageContent(bool on)
    {
        if (on)
        {
            var text = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = "已跳过广告 12 秒",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF7)),
                VerticalAlignment = VerticalAlignment.Center,
            });
            text.Children.Add(new TextBlock
            {
                Text = "  ·  ",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center,
            });
            text.Children.Add(new TextBlock
            {
                Text = "撤回",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            return new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x12, 0x12, 0x18)),
                BorderBrush = Tint(AccentColor, 0.36),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 4, 8, 4),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = text,
            };
        }

        return new Border
        {
            Background = Tint(AdAmber, 0.20),
            BorderBrush = Tint(AdAmber, 0.55),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(9, 4, 9, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "广告播放中",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(AdAmberText),
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private static Border SkipTrackSegment(int column, CornerRadius radius, Brush brush, double opacity)
    {
        var segment = new Border
        {
            CornerRadius = radius,
            Background = brush,
            Opacity = opacity,
        };
        Grid.SetColumn(segment, column);
        return segment;
    }

    private static FrameworkElement SkipPlayhead(int column, HorizontalAlignment align, Thickness margin, Brush stroke)
    {
        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = Brushes.White,
            Stroke = stroke,
            StrokeThickness = 2.25,
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = margin,
        };
        Grid.SetColumn(dot, column);
        return dot;
    }

    // ------------------------------------------------------------ 字号 / 缩放

    /// <summary>文字缩放样本：同一视口里按倍率放大字号（容器固定高，放大后被裁切）。</summary>
    public static FrameworkElement TextSample(double scale)
    {
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "Aa",
                    FontSize = 19 * scale,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Res("TextPrimaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                new TextBlock
                {
                    Text = "正文",
                    FontSize = 12 * scale,
                    Foreground = Res("TextTertiaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 0),
                },
            },
        };

        var frame = Frame(96);
        frame.Child = stack;
        return frame;
    }

    /// <summary>
    /// 五档缩放的对照：同一份内容放进固定视口，按倍率放大。
    /// 视口尺寸固定、图元自己放大后被裁切 —— "整窗放大后能看到的条目变少"就是这个效果。
    /// 不能用 Viewbox：它会把每一档等比缩回同一尺寸，五张图看起来一模一样。
    /// </summary>
    public static FrameworkElement ScaleMock(double scale)
    {
        var content = new Grid
        {
            Width = 104,
            Height = 72,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(scale, scale),
        };
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(11) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new Grid { Margin = new Thickness(4, 3, 4, 0) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        head.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = Res("TextTertiaryBrush"),
            Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 28,
        });
        var btn = new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = Res("AccentBrush"),
            Opacity = 0.85,
        };
        Grid.SetColumn(btn, 1);
        head.Children.Add(btn);
        content.Children.Add(head);

        var body = new Grid { Margin = new Thickness(4, 2, 4, 4) };
        for (var c = 0; c < 4; c++)
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var r = 0; r < 3; r++)
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        for (var r = 0; r < 3; r++)
            for (var c = 0; c < 4; c++)
            {
                var cell = new Border
                {
                    CornerRadius = new CornerRadius(1.5),
                    Margin = new Thickness(1.2),
                    Background = r == 0 && c == 0 ? Res("AccentSoftFillStrongBrush") : Res("DividerBrush"),
                };
                Grid.SetColumn(cell, c);
                Grid.SetRow(cell, r);
                body.Children.Add(cell);
            }

        Grid.SetRow(body, 1);
        content.Children.Add(body);

        var frame = Frame(96);
        frame.Child = new Grid { ClipToBounds = true, Children = { content } };
        return frame;
    }

    // ------------------------------------------------------------ 卡片网格

    /// <summary>一行 n 个等宽卡片 —— 个数越多每张越窄，一眼看出"每行几个"。</summary>
    public static FrameworkElement GridMock(int cols)
    {
        var auto = cols <= 0;
        var n = auto ? 4 : cols;

        var row = new Grid { Margin = new Thickness(10, 14, 10, 14) };
        for (var i = 0; i < n; i++)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (var i = 0; i < n; i++)
        {
            var bar = new Border
            {
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(i == 0 ? 0 : 2, 0, i == n - 1 ? 0 : 2, 0),
                Background = Res("DividerBrush"),
            };
            // 自动档：最后一张半透明 = "随窗口宽度变化"（还可能再挤进来一张）
            if (auto && i == n - 1) bar.Opacity = 0.3;
            Grid.SetColumn(bar, i);
            row.Children.Add(bar);
        }

        var frame = Frame(96);
        frame.Child = row;
        return frame;
    }

    // ------------------------------------------------------------ 画质

    public static FrameworkElement QualityBadge(string top, string sub)
    {
        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        panel.Children.Add(new TextBlock
        {
            Text = top,
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = Res("TextPrimaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = sub,
            FontSize = 11,
            Foreground = Res("TextTertiaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var frame = Frame(96);
        frame.Child = panel;
        return frame;
    }

    // ------------------------------------------------------------ 连播 / 关闭

    public static FrameworkElement NextMock(bool on)
    {
        var grid = new Grid { Margin = new Thickness(12) };
        grid.Children.Add(new Border
        {
            Width = 62,
            Height = 44,
            CornerRadius = new CornerRadius(6),
            Background = Res("DividerBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (on)
        {
            grid.Children.Add(new TextBlock
            {
                Text = "\uE76C",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
                Foreground = Res("AccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            grid.Children.Add(new Border
            {
                Width = 62,
                Height = 44,
                CornerRadius = new CornerRadius(6),
                BorderBrush = Res("AccentBrush"),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else
        {
            grid.Children.Add(new TextBlock
            {
                Text = "\u2016",
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Foreground = Res("TextTertiaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            });
        }

        var frame = Frame(96);
        frame.Child = grid;
        return frame;
    }

    public static FrameworkElement CloseMock(bool tray)
    {
        var frame = Frame(96);
        frame.Child = new TextBlock
        {
            Text = tray ? "\uE7F4" : "\uE711",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 26,
            Foreground = tray ? Res("AccentBrush") : Res("TextTertiaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return frame;
    }

    // ------------------------------------------------------------ 弹幕预览带

    /// <summary>
    /// 弹幕预览带：跟着四个设置实时变。
    ///
    /// 画法与播放器保持一致（PlayerWindow.Danmaku 的 AddDanmaku）:
    ///   · 底衬 = 55% 黑(#8C000000) + 全圆角(圆角半径 = 量出来的高度 / 2)；
    ///   · 胶囊内边距 12,3（纯文字模式 6,1）；
    ///   · 不透明度作用在整个弹幕项上（文字与底衬一起淡，不是只淡底衬）；
    ///   · 字号 = 基准 15 × 用户档位。
    /// </summary>
    private static FrameworkElement BuildDanmaku(string spec)
    {
        // spec = "on,pill,opacity,fontScale,textEffect" (第 5 段可省略, 省略时用默认档)
        var parts = (spec ?? "").Split(',');
        var enabled = parts.Length < 1 || parts[0] != "0";
        var pill = parts.Length < 2 || parts[1] != "0";
        var opacity = 100;
        if (parts.Length >= 3 && int.TryParse(parts[2], out var op)) opacity = op;
        var fontScale = 100;
        if (parts.Length >= 4 && int.TryParse(parts[3], out var fs)) fontScale = fs;
        var effect = DanmakuTextEffects.Default;
        if (parts.Length >= 5 && int.TryParse(parts[4], out var ef))
            effect = DanmakuTextEffects.Normalize((DanmakuTextEffect)ef);
        return DanmakuPreview(enabled, pill, opacity, fontScale, effect);
    }

    public static FrameworkElement DanmakuPreview(bool enabled, bool pill, int opacityPercent, int fontScalePercent,
        DanmakuTextEffect textEffect = DanmakuTextEffects.Default)
    {
        var frame = new Border
        {
            Height = 76,
            CornerRadius = new CornerRadius(12),
            // 一块"亮画面的视频"：浅色渐变 —— 弹幕描边/投影都是**深色墨圈**，
            // 压在全黑底上根本看不出来；用亮底才看得出四档的差别（真实视频也多为亮画面）
            Background = new LinearGradientBrush(
                Color.FromRgb(0xD8, 0xE2, 0xEE), Color.FromRgb(0x8C, 0x9E, 0xB8),
                new Point(0, 0), new Point(1, 1)),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };

        if (!enabled)
        {
            frame.Child = new TextBlock
            {
                Text = "弹幕已关闭",
                FontSize = 13,
                // 预览底固定是亮色（见上方 Background），占位字不能用主题色：
                // 深色主题下 TextTertiaryBrush 是浅灰，压在亮底上几乎看不清。
                Foreground = new SolidColorBrush(Color.FromRgb(0x3C, 0x46, 0x56)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.8,
            };
            return frame;
        }

        var canvas = new Canvas();
        var size = 15 * (fontScalePercent / 100.0);
        var alpha = Math.Clamp(opacityPercent, 0, 100) / 100.0;

        var items = new (string Text, double X, double Y)[]
        {
            ("前方高能", 16, 9),
            ("这个剪辑绝了", 168, 12),
            ("2333333", 322, 38),
        };

        foreach (var (text, x, y) in items)
        {
            FrameworkElement glyph;
            if (textEffect == DanmakuTextEffect.Off)
            {
                glyph = new TextBlock
                {
                    Text = text,
                    FontSize = size,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                };
            }
            else
            {
                // 用真实控件画预览：与播放器同一套几何描边/投影，
                // 向导里看到的粗细和右下阴影就是实际观感（跟着字号一起缩放）。
                glyph = new DanmakuOutlinedText(
                    new[] { new DanmakuTextRun(text, Brushes.White, FontWeights.SemiBold, false) },
                    UiFont.Current, size, textEffect);
            }

            if (!pill)
            {
                // 纯文字模式：无底衬，只有文字本身带不透明度
                glyph.Opacity = alpha;
                Canvas.SetLeft(glyph, x);
                Canvas.SetTop(glyph, y);
                canvas.Children.Add(glyph);
                continue;
            }

            var host = new Border
            {
                Padding = new Thickness(12, 3, 12, 3),
                Background = PillBrush,
                Child = glyph,
                Opacity = alpha,
            };
            // 与播放器同一套算法：圆角半径 = 高度的一半（量完才知道高度）。
            host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            host.CornerRadius = new CornerRadius(host.DesiredSize.Height / 2.0);
            Canvas.SetLeft(host, x);
            Canvas.SetTop(host, y);
            canvas.Children.Add(host);
        }

        frame.Child = canvas;
        return frame;
    }

    /// <summary>胶囊底衬：55% 黑（与 PlayerWindow.Danmaku 的 DanmakuPillBrush 完全一致）。</summary>
    private static readonly Brush PillBrush = MakePillBrush();

    private static Brush MakePillBrush()
    {
        var b = new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0));
        b.Freeze();
        return b;
    }

    // ------------------------------------------------------------ 相关视频

    /// <summary>
    /// 相关视频开关的示意：左「播放区」+ 右「信息栏」，两栏列宽在开/关两种状态下完全一致。
    /// 开 = 信息栏里有简介与相关推荐列表；关 = 只有简介、其余留白，整块更清爽。
    /// 关闭相关视频**不会**让播放区变宽（真实播放器里视频区宽度固定，收起的是信息栏里的推荐区块），
    /// 所以这里不能按开关状态改变播放区列宽。
    /// </summary>
    public static FrameworkElement RelatedMock(bool on)
    {
        var grid = new Grid { Margin = new Thickness(9, 10, 9, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.9, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 播放区：两种状态共用同一列宽与同一进度（不随开关变宽/变窄）
        var player = new Grid();
        player.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        player.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        player.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = Tint(PillBrushColor, 0.82),
        });
        var bar = new Grid { Height = 4, Margin = new Thickness(0, 4, 0, 0) };
        bar.Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = Res("DividerBrush") });
        bar.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = Res("AccentBrush"),
            Width = 42,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        Grid.SetRow(bar, 1);
        player.Children.Add(bar);
        Grid.SetColumn(player, 0);
        grid.Children.Add(player);

        // 信息栏：固定宽度、固定位置的独立面板；关闭相关视频只清空它的下半块
        var info = new Border
        {
            Background = Res("CardBackgroundBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 5, 6, 5),
            Child = BuildRelatedInfoPanel(on),
        };
        Grid.SetColumn(info, 2);
        grid.Children.Add(info);

        var frame = Frame(96);
        frame.Child = grid;
        return frame;
    }

    private static FrameworkElement BuildRelatedInfoPanel(bool on)
    {
        var panel = new StackPanel();

        // 简介信息（两种状态都在）：作者/标题与一行元信息
        panel.Children.Add(new Border
        {
            Width = 34,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = Res("TextPrimaryBrush"),
            Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        panel.Children.Add(new Border
        {
            Width = 24,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = Res("TextTertiaryBrush"),
            Opacity = 0.42,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 3, 0, 0),
        });

        if (!on)
        {
            // 没有相关视频时简介整段展开，下半块留白：信息栏更清爽，但面板尺寸不变
            panel.Children.Add(new Border
            {
                Width = 38,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = Res("TextTertiaryBrush"),
                Opacity = 0.28,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 7, 0, 0),
            });
            panel.Children.Add(new Border
            {
                Width = 30,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = Res("TextTertiaryBrush"),
                Opacity = 0.22,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 3, 0, 0),
            });
            return panel;
        }

        // 相关推荐：三条「封面 + 两行标题」（第一条用强调色标出当前条目）
        var list = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
        for (var i = 0; i < 3; i++)
        {
            var row = new Grid { Height = 10, Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(17) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            row.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(2.5),
                Background = i == 0 ? Res("AccentSoftFillStrongBrush") : Res("TextTertiaryBrush"),
                Opacity = i == 0 ? 1 : 0.25,
            });

            var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            lines.Children.Add(new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = Res("TextTertiaryBrush"),
                Opacity = i == 0 ? 0.55 : 0.40,
                Margin = new Thickness(0, 0, i == 0 ? 2 : 8, 0),
            });
            lines.Children.Add(new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = Res("TextTertiaryBrush"),
                Opacity = 0.26,
                Margin = new Thickness(0, 2, 12, 0),
            });
            Grid.SetColumn(lines, 2);
            row.Children.Add(lines);
            list.Children.Add(row);
        }
        panel.Children.Add(list);
        return panel;
    }

    /// <summary>深色"画面"底色的纯色版本（相关视频页的播放区用）。</summary>
    private static readonly Color PillBrushColor = Color.FromRgb(0x2A, 0x2A, 0x32);

    // ------------------------------------------------------------ 窗口材质

    /// <summary>
    /// 材质卡片预览：同一块示意壁纸 + 同一套迷你窗口，只改变窗口底色与表面层次。
    /// 纯色 = 主题实色底（不取壁纸色）；云母 = 用当前壁纸的色相染底、卡片与侧栏层次更分明；
    /// 云母 Alt = 同一色相但染色更淡、卡片与侧栏更平。
    /// 色相直接取自 <see cref="DesktopTint"/>（与设置真正生效时同一来源），所以用户桌面是什么色调，
    /// 三个选项之间的偏色关系就是什么；仍标注「示意」——实际观感随壁纸变化。
    /// </summary>
    public static FrameworkElement MaterialMock(string kind)
    {
        var dark = IsDarkPalette();
        var alt = kind == "mica-alt";
        var mica = kind is "mica" or "mica-alt";
        var chroma = dark ? DesktopTint.DarkChroma : DesktopTint.LightChroma;

        var windowColor = !mica
            ? (dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3))
            : DesktopTint.TintedBase(dark ? 0.18 : 0.93, alt ? chroma * 0.38 : chroma * 1.05);
        var sideColor = MixColor(windowColor, dark ? Colors.White : Colors.Black,
            dark ? (alt ? 0.018 : 0.040) : (alt ? 0.015 : 0.038));
        var cardColor = MixColor(windowColor, Colors.White,
            dark ? (alt ? 0.045 : 0.090) : (alt ? 0.45 : 0.72));
        var lineColor = MixColor(windowColor, dark ? Colors.White : Colors.Black, dark ? 0.22 : 0.14);

        var window = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(windowColor),
            BorderBrush = new SolidColorBrush(dark
                ? Color.FromArgb(70, 255, 255, 255)
                : Color.FromArgb(48, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Margin = new Thickness(10, 11, 10, 8),
            Effect = new DropShadowEffect
            {
                BlurRadius = 9,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.24,
                Color = Colors.Black,
            },
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(13) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 标题栏
        var title = new Grid { Background = new SolidColorBrush(sideColor) };
        title.Children.Add(new Border
        {
            Width = 22,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(lineColor),
            Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        });
        var dots = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };
        for (var i = 0; i < 3; i++)
            dots.Children.Add(new Ellipse
            {
                Width = 2.5,
                Height = 2.5,
                Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0),
                Fill = new SolidColorBrush(lineColor),
                Opacity = 0.65,
            });
        title.Children.Add(dots);
        layout.Children.Add(title);

        // 左侧栏 + 内容区
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var side = new StackPanel
        {
            Background = new SolidColorBrush(sideColor),
            Margin = new Thickness(0),
        };
        side.Children.Add(new Border
        {
            Width = 10,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = Res("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 6),
        });
        for (var i = 0; i < 2; i++)
            side.Children.Add(new Border
            {
                Width = i == 0 ? 11 : 8,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(lineColor),
                Opacity = 0.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 4),
            });
        Grid.SetColumn(side, 0);
        body.Children.Add(side);

        var content = new Grid { Margin = new Thickness(5, 5, 5, 4) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(new Border
        {
            Width = 30,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(lineColor),
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        var cards = new UniformGrid { Columns = 2, Rows = 1, Margin = new Thickness(0, 5, 0, 0) };
        for (var i = 0; i < 2; i++)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(cardColor),
                Margin = new Thickness(0, 0, i == 0 ? 3 : 0, 0),
            };
            if (i == 0)
            {
                card.Child = new Border
                {
                    Width = 2.5,
                    CornerRadius = new CornerRadius(1.25),
                    Background = Res("AccentBrush"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(4, 5, 0, 5),
                    Opacity = 0.9,
                };
            }
            cards.Children.Add(card);
        }
        Grid.SetRow(cards, 1);
        content.Children.Add(cards);
        Grid.SetColumn(content, 1);
        body.Children.Add(content);

        Grid.SetRow(body, 1);
        layout.Children.Add(body);
        window.Child = layout;

        var wallA = DesktopTint.TintedBase(0.78, 0.16);
        var wallB = DesktopTint.TintedBase(0.44, 0.20);
        return new Border
        {
            Height = 96,
            CornerRadius = new CornerRadius(10),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Background = new LinearGradientBrush(wallA, wallB, new Point(0, 0), new Point(1, 1)),
            Child = window,
        };
    }

    private static Color MixColor(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    // ------------------------------------------------------------ 单窗口 / 多窗口

    /// <summary>
    /// 播放窗口模式：单窗口 = 主窗口里直接嵌着播放区；多窗口 = 主窗口后面叠一个带独立标题栏的播放器窗口。
    /// 右上角标出「1 个窗口 / 2 个窗口」—— 多窗口只是另开播放器，仍然一次只播一条。
    /// </summary>
    public static FrameworkElement WindowModeMock(bool single)
    {
        var root = new Grid
        {
            Width = 190,
            Height = 78,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (single)
        {
            root.Children.Add(BuildSingleWindow());
            root.Children.Add(WindowCountBadge("1 个窗口"));
        }
        else
        {
            root.Children.Add(BuildBackMainWindow());
            root.Children.Add(BuildFrontPlayerWindow());
            root.Children.Add(WindowCountBadge("2 个窗口"));
        }

        var frame = Frame(96);
        frame.Child = root;
        return frame;
    }

    private static Border WindowCountBadge(string text) => new()
    {
        Background = Res("OverlaySurfaceBrush"),
        BorderBrush = Res("DividerBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(6, 2, 6, 3),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        },
    };

    private static FrameworkElement WindowNav()
    {
        var nav = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        nav.Children.Add(new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(2.5),
            Background = Res("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6),
        });
        for (var i = 0; i < 2; i++)
            nav.Children.Add(new Border
            {
                Width = i == 0 ? 9 : 7,
                Height = 3.5,
                CornerRadius = new CornerRadius(1.75),
                Background = Res("TextTertiaryBrush"),
                Opacity = i == 0 ? 0.55 : 0.35,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 4),
            });

        return new Border
        {
            Background = Res("SideBarBackgroundBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = nav,
        };
    }

    private static Border VideoSurface()
    {
        var video = new Grid();
        video.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new LinearGradientBrush(VideoStageA, VideoStageB, new Point(0, 0), new Point(1, 1)),
            ClipToBounds = true,
        });
        video.Children.Add(new TextBlock
        {
            Text = "\uE768",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 11,
            Foreground = Brushes.White,
            Opacity = 0.92,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 0, 0),
        });
        video.Children.Add(new Border
        {
            Width = 24,
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Background = Res("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(5, 0, 0, 4),
        });
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Background = new SolidColorBrush(VideoStageB),
            Child = video,
        };
    }

    private static FrameworkElement BuildSingleWindow()
    {
        var win = new Border
        {
            Width = 190,
            Height = 78,
            CornerRadius = new CornerRadius(8),
            Background = Res("CardBackgroundBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var nav = WindowNav();
        Grid.SetColumn(nav, 0);
        layout.Children.Add(nav);

        var content = new Grid { Margin = new Thickness(7, 6, 7, 6) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(new Border
        {
            Width = 42,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = Res("TextPrimaryBrush"),
            Opacity = 0.68,
            HorizontalAlignment = HorizontalAlignment.Left,
        });

        var body = new Grid { Margin = new Thickness(0, 5, 0, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.9, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var player = VideoSurface();
        Grid.SetColumn(player, 0);
        body.Children.Add(player);

        // 右侧信息栏：三条占位（标题 + 两条元信息）
        var info = new StackPanel();
        foreach (var width in new[] { 36.0, 28.0, 22.0 })
            info.Children.Add(new Border
            {
                Width = width,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = Res("TextTertiaryBrush"),
                Opacity = 0.42,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 5),
            });
        Grid.SetColumn(info, 2);
        body.Children.Add(info);

        Grid.SetRow(body, 1);
        content.Children.Add(body);
        Grid.SetColumn(content, 1);
        layout.Children.Add(content);
        win.Child = layout;
        return win;
    }

    private static FrameworkElement BuildBackMainWindow()
    {
        var win = new Border
        {
            Width = 126,
            Height = 70,
            CornerRadius = new CornerRadius(7),
            Background = Res("CardBackgroundBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var nav = WindowNav();
        Grid.SetColumn(nav, 0);
        layout.Children.Add(nav);

        var content = new Grid { Margin = new Thickness(5, 6, 5, 5) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(new Border
        {
            Width = 28,
            Height = 3.5,
            CornerRadius = new CornerRadius(1.75),
            Background = Res("TextPrimaryBrush"),
            Opacity = 0.62,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        var cards = new UniformGrid { Columns = 2, Rows = 1, Margin = new Thickness(0, 5, 0, 0) };
        for (var i = 0; i < 2; i++)
            cards.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = Res("ControlFillDefaultBrush"),
                BorderBrush = Res("DividerBrush"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, i == 0 ? 3 : 0, 0),
            });
        Grid.SetRow(cards, 1);
        content.Children.Add(cards);
        Grid.SetColumn(content, 1);
        layout.Children.Add(content);
        win.Child = layout;
        return win;
    }

    private static FrameworkElement BuildFrontPlayerWindow()
    {
        var win = new Border
        {
            Width = 110,
            Height = 62,
            CornerRadius = new CornerRadius(7),
            Background = Res("CardBackgroundBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Effect = new DropShadowEffect
            {
                BlurRadius = 10,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.28,
                Color = Colors.Black,
            },
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var title = new Grid { Background = Res("CardBackgroundBrush") };
        title.Children.Add(new Border
        {
            Width = 18,
            Height = 2.5,
            CornerRadius = new CornerRadius(1.25),
            Background = Res("TextTertiaryBrush"),
            Opacity = 0.6,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0),
        });
        var titleDots = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        for (var i = 0; i < 2; i++)
            titleDots.Children.Add(new Ellipse
            {
                Width = 2.5,
                Height = 2.5,
                Margin = new Thickness(i == 0 ? 0 : 2.5, 0, 0, 0),
                Fill = Res("TextTertiaryBrush"),
                Opacity = 0.6,
            });
        title.Children.Add(titleDots);
        layout.Children.Add(title);

        var player = VideoSurface();
        player.Margin = new Thickness(4, 2, 4, 4);
        Grid.SetRow(player, 1);
        layout.Children.Add(player);

        win.Child = layout;
        return win;
    }

    // ------------------------------------------------------------ 展示页的迷你客户端

    public static FrameworkElement MiniClient()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧导航条
        var navStack = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        navStack.Children.Add(new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(6),
            Background = Res("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 14),
        });
        for (var i = 0; i < 4; i++)
            navStack.Children.Add(new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(4),
                Background = i == 0 ? Res("AccentSoftFillStrongBrush") : Res("DividerBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 12),
            });

        var nav = new Border
        {
            Background = Res("SideBarBackgroundBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = navStack,
        };
        Grid.SetColumn(nav, 0);

        var content = new Grid { Margin = new Thickness(18, 16, 18, 16) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        head.Children.Add(new Border
        {
            Width = 92,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            Background = Res("TextPrimaryBrush"),
            Opacity = 0.75,
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new Border
        {
            Width = 150,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = Res("ControlFillDefaultBrush"),
            Margin = new Thickness(20, 0, 0, 0),
        });
        content.Children.Add(head);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });

        var cards = new UniformGrid { Columns = 2, Rows = 2 };
        for (var i = 0; i < 4; i++)
            cards.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = Res("ControlFillDefaultBrush"),
                Margin = new Thickness(0, 0, 8, 8),
            });
        Grid.SetColumn(cards, 0);
        body.Children.Add(cards);

        var hero = new Grid();
        hero.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        hero.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        hero.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Res("ControlFillDefaultBrush"),
        });
        var bar = new Grid { Margin = new Thickness(0, 8, 0, 0), Height = 5 };
        bar.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = Res("DividerBrush") });
        bar.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = Res("AccentBrush"),
            Width = 130,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        Grid.SetRow(bar, 1);
        hero.Children.Add(bar);
        Grid.SetColumn(hero, 2);
        body.Children.Add(hero);

        Grid.SetRow(body, 1);
        content.Children.Add(body);

        Grid.SetColumn(content, 1);
        grid.Children.Add(nav);
        grid.Children.Add(content);

        return new Border
        {
            Height = 270,
            CornerRadius = new CornerRadius(14),
            Background = Res("CardBackgroundBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = grid,
        };
    }
}
