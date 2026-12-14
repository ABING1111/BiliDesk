using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using BiliDesk.Helpers;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 设置向导里的预览图元：全部用**真实笔刷**画，不依赖任何位图。
///
/// ★ 为什么不用截图：这些预览要跟着主题（浅/深）与强调色一起变，位图做不到。
///   取色是"构建时取一次"，所以向导在主题变化时会整页重建（见 OnboardingWindow.OnThemeChanged）。
///
/// ★ Build(id) 是唯一入口：数据层（Models/OnboardingCatalog）只存字符串 Id，不持有任何 UI 类型，
///   测试工程不引用 WPF 仍然能跑那些逻辑。
/// </summary>
internal static class OnboardingIllustrations
{
    private static Brush Res(string key)
        => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;

    private static Color AccentColor
        => Res("AccentBrush") is SolidColorBrush scb ? scb.Color : Color.FromRgb(0xFB, 0x72, 0x99);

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
            case "done-mark": return DoneMark();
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
    /// 三张迷你窗口：浅 / 深 / 跟随系统（左浅右深）。
    /// ★ 预览里的窗口用**固定**的浅/深色值，不跟当前主题走 —— 这一页就是让人比较两者长什么样，
    ///   跟着当前主题变就三张全一样了。外框仍走当前主题，深色模式下不突兀。
    /// </summary>
    public static FrameworkElement ThemeMock(string kind)
    {
        var light = Color.FromRgb(0xF4, 0xF5, 0xF7);
        var dark = Color.FromRgb(0x17, 0x17, 0x1A);

        var canvas = new Grid();

        if (kind == "system")
        {
            canvas.Children.Add(new Border
            {
                Background = new LinearGradientBrush(light, dark, new Point(0, 0), new Point(1, 0)),
            });
            canvas.Children.Add(new Border
            {
                Height = 15,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new LinearGradientBrush(Colors.White, Color.FromRgb(0x23, 0x23, 0x27),
                    new Point(0, 0), new Point(1, 0)),
            });
        }
        else
        {
            var bg = kind == "dark" ? dark : light;
            canvas.Children.Add(new Border { Background = new SolidColorBrush(bg) });
            canvas.Children.Add(new Border
            {
                Height = 15,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(kind == "dark" ? Color.FromRgb(0x23, 0x23, 0x27) : Colors.White),
            });
        }

        var content = new UniformGrid { Columns = 2, Margin = new Thickness(9, 23, 9, 9) };
        content.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 5, 0),
            Background = new SolidColorBrush(kind == "dark"
                ? Color.FromRgb(0x2C, 0x2C, 0x32)
                : Color.FromRgb(0xE4, 0xE6, 0xEA)),
        });
        content.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(kind == "system"
                ? Color.FromRgb(0x2C, 0x2C, 0x32)
                : kind == "dark" ? Color.FromRgb(0x2C, 0x2C, 0x32) : Color.FromRgb(0xE4, 0xE6, 0xEA)),
        });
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

    // ------------------------------------------------------------ 强调色

    /// <summary>色板圆点（"system" = 虚线圈 + 实心点）。</summary>
    public static FrameworkElement SwatchDot(string hex)
    {
        if (hex == "system")
        {
            // ★ 不写死 34×34：外层 Border 的内框（40 - 边框 2×2 - 内边距 2×1）就是 34。
            //   写死尺寸而内框更小会触发 WPF 的**布局裁剪**（元素被裁到布局槽），
            //   圆点会被削成"扇形"—— 正是用户 2026-12-13 报的"颜色是扇形的、选择框是圆的"。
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

    public static FrameworkElement SkipBar(bool on)
    {
        var grid = new Grid { Margin = new Thickness(14) };
        grid.Children.Add(new Border
        {
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = Res("DividerBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        // 已播部分（半透明强调色）
        grid.Children.Add(new Border
        {
            Height = 10,
            Width = on ? 60 : 120,
            CornerRadius = new CornerRadius(5),
            Background = Tint(AccentColor, 0.55),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (on)
        {
            // 被跳过的那一段：实心强调色
            grid.Children.Add(new Border
            {
                Height = 10,
                Width = 70,
                CornerRadius = new CornerRadius(5),
                Background = Res("AccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(64, 0, 0, 0),
            });
            grid.Children.Add(new TextBlock
            {
                Text = "已跳过",
                FontSize = 11,
                Foreground = Res("AccentTextStrongBrush"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
            });
        }

        var frame = Frame(96);
        frame.Child = grid;
        return frame;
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
    /// ★ 视口尺寸固定、图元自己放大后被裁切 —— "整窗放大后能看到的条目变少"就是这个效果。
    ///   不能用 Viewbox：它会把每一档等比缩回同一尺寸，五张图看起来一模一样。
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
    /// 弹幕预览带：**跟着四个设置实时变**（用户 2026-12-13 报"按钮上面的框一点都不动"）。
    ///
    /// ★ 画法与播放器保持一致（PlayerWindow.Danmaku 的 AddDanmaku）:
    ///   · 底衬 = 55% 黑(#8C000000) + **全圆角**(圆角半径 = 量出来的高度 / 2)；
    ///   · 胶囊内边距 12,3（纯文字模式 6,1）；
    ///   · 不透明度作用在**整个弹幕项**上（文字与底衬一起淡，不是只淡底衬）；
    ///   · 字号 = 基准 15 × 用户档位。
    ///   之前这里画的是"淡强调色圆角块"，与真实弹幕底衬完全不像 —— 用户一眼就看出来了。
    /// ★ 背景是一块深色"画面"（视频底色），因为真实弹幕是白字压在视频上的：
    ///   用浅色卡片当底，白字要么看不见、要么与真实观感无关。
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
                // ★ 预览底现在固定是亮色（见上方 Background），占位字不能用主题色：
                //   深色主题下 TextTertiaryBrush 是浅灰，压在亮底上几乎看不清。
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
                // ★ 用**真实控件**画预览：与播放器同一套几何描边/投影，
                //   向导里看到的粗细和右下阴影就是实际观感（跟着字号一起缩放）。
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
            // ★ 与播放器同一套算法：圆角半径 = 高度的一半（量完才知道高度）。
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
    /// 相关视频开关的示意：左"播放区" + 右"推荐列表"。
    /// 开 = 右侧有列表、播放区窄；关 = 播放区铺满、列表消失 —— 差别一眼看得出来。
    /// </summary>
    public static FrameworkElement RelatedMock(bool on)
    {
        var grid = new Grid { Margin = new Thickness(10, 12, 10, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (on)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        // 播放区（深色小窗 + 一条强调色进度条）
        var player = new Grid();
        player.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        player.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        player.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = Tint(PillBrushColor, on ? 0.75 : 0.5),
        });
        var bar = new Grid { Height = 4, Margin = new Thickness(0, 4, 0, 0) };
        bar.Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = Res("DividerBrush") });
        bar.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = Res("AccentBrush"),
            Width = on ? 30 : 60,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        Grid.SetRow(bar, 1);
        player.Children.Add(bar);
        Grid.SetColumn(player, 0);
        grid.Children.Add(player);

        if (!on)
        {
            var frameOn = Frame(96);
            frameOn.Child = grid;
            return frameOn;
        }

        // 推荐列表：三条（第一条用强调色标出"当前选中"）
        var list = new StackPanel();
        for (var i = 0; i < 3; i++)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = i == 0 ? Res("AccentSoftFillStrongBrush") : Res("DividerBrush"),
            });
            var lines = new StackPanel { Margin = new Thickness(4, 3, 0, 0) };
            lines.Children.Add(new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = Res("DividerBrush"),
                Margin = new Thickness(0, 0, i == 0 ? 0 : 8, 3),
            });
            lines.Children.Add(new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = Res("DividerBrush"),
                Margin = new Thickness(0, 0, 12, 0),
            });
            Grid.SetColumn(lines, 1);
            row.Children.Add(lines);
            list.Children.Add(row);
        }
        Grid.SetColumn(list, 2);
        grid.Children.Add(list);

        var frame = Frame(96);
        frame.Child = grid;
        return frame;
    }

    /// <summary>深色"画面"底色的纯色版本（相关视频页的播放区用）。</summary>
    private static readonly Color PillBrushColor = Color.FromRgb(0x2A, 0x2A, 0x32);

    // ------------------------------------------------------------ 完成页

    public static FrameworkElement DoneMark()
    {
        var grid = new Grid { Width = 68, Height = 68 };
        grid.Children.Add(new Ellipse { Fill = Res("AccentBrush") });
        grid.Children.Add(new TextBlock
        {
            Text = "\uE73E",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 28,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return grid;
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
