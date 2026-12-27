using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BiliDesk.Models;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 把 <see cref="OnboardingPage"/> 渲染成一棵可视树。
///
/// 为什么这里用代码搭而不是 XAML：四种选项形态（卡片 / 色板 / 竖排行 / 胶囊）× 14 个选项页是
/// 数据驱动的组合，写成 XAML 要靠一堆 DataTemplate + 模板选择器才能表达同一件事；
/// 而这些图元的尺寸、间距在这套设计里是固定值（960×640 的画布），代码里一屏能看完。
/// 窗口骨架（进度条 / 主体 / 底部按钮）仍然是 XAML，见 Views/Windows/OnboardingWindow.xaml。
///
/// 字号在这里是固定值、不走 UiTextScale 令牌：向导的版式按 960×640 设计，
/// 左边文案栏固定 340px；跟着 130% 字号一起放大会让标题折成两行、把预览图挤出可视区。
/// 预览图元本身（字号/缩放/列数三页）更是设计死的尺寸，所以整个窗口统一用固定字号。
/// </summary>
internal static class OnboardingPageRenderer
{
    private static Brush Res(string key)
        => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;

    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    /// <summary>渲染一页。<paramref name="onSelect"/> 在用户点某个选项时回调（参数是被点的选项）。</summary>
    public static FrameworkElement Render(OnboardingPage page, Action<OnboardingOption> onSelect)
    {
        if (page.Showcase)
            return page.Slug == "done" ? BuildDone(page) : BuildWelcome(page);
        return BuildTwoColumn(page, onSelect);
    }

    // ------------------------------------------------------------ 展示式（欢迎 / 完成）

    // 完成页：纯文字居中（见 BuildDone）。

    /// <summary>
    /// 完成页：纯文字居中排版，不再放右侧示意图 ——
    /// 标语 + 一句说明 + 三枚已保存标记已经足够收尾，页面也更安静。
    /// </summary>
    private static FrameworkElement BuildDone(OnboardingPage page)
    {
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 620,
        };

        var tag = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 18),
        };
        tag.Children.Add(new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = Res("AccentSoftFillStrongBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "\uE73E",
                FontFamily = IconFont,
                FontSize = 10.5,
                Foreground = Res("AccentTextStrongBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        tag.Children.Add(Text(page.Eyebrow, 12, "AccentBrush", FontWeights.SemiBold,
            margin: new Thickness(8, 0, 0, 0), valign: VerticalAlignment.Center));
        stack.Children.Add(tag);

        stack.Children.Add(Text(page.Title, 34, "TextPrimaryBrush", FontWeights.Bold,
            lineHeight: 1.28, margin: new Thickness(0, 0, 0, 14), align: TextAlignment.Center));
        stack.Children.Add(Text(page.Body, 15.5, "TextSecondaryBrush",
            lineHeight: 1.7, margin: new Thickness(0, 0, 0, 24), align: TextAlignment.Center));

        var saved = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        saved.Children.Add(BuildDoneChip("外观已保存"));
        saved.Children.Add(BuildDoneChip("播放已保存"));
        saved.Children.Add(BuildDoneChip("窗口已保存"));
        stack.Children.Add(saved);

        return stack;
    }

    private static FrameworkElement BuildDoneChip(string label)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new TextBlock
        {
            Text = "\uE73E",
            FontFamily = IconFont,
            FontSize = 9.5,
            Foreground = Res("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = Res("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0),
        });

        return new Border
        {
            Background = Res("ControlFillDefaultBrush"),
            BorderBrush = Res("DividerBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 5, 10, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Child = content,
        };
    }

    /// <summary>
    /// 欢迎页：左文案 / 右示意图。
    /// 不做成单列：640 高的窗口里放不下"品牌行 + 大标题 + 三行要点 + 一张 270 高的示意图"。
    /// </summary>
    private static FrameworkElement BuildWelcome(OnboardingPage page)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(BuildBrandRow());
        copy.Children.Add(Text(page.Eyebrow, 12, "AccentBrush", FontWeights.SemiBold,
            margin: new Thickness(0, 0, 0, 10)));
        copy.Children.Add(Text(page.Title, 29, "TextPrimaryBrush", FontWeights.Bold,
            lineHeight: 1.2, margin: new Thickness(0, 0, 0, 12)));
        copy.Children.Add(Text(page.Body, 15, "TextSecondaryBrush", lineHeight: 1.7,
            margin: new Thickness(0, 0, 0, 18)));

        if (page.Points.Count > 0)
        {
            var list = new StackPanel();
            foreach (var point in page.Points)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
                row.Children.Add(new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    Fill = Res("AccentBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                });
                row.Children.Add(Text(point, 13.5, "TextPrimaryBrush", lineHeight: 1.5));
                list.Children.Add(row);
            }
            copy.Children.Add(list);
        }

        Grid.SetColumn(copy, 0);
        grid.Children.Add(copy);

        var visual = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (!string.IsNullOrEmpty(page.PreviewId))
            visual.Children.Add(OnboardingIllustrations.Build(page.PreviewId));
        Grid.SetColumn(visual, 2);
        grid.Children.Add(visual);

        return grid;
    }

    private static FrameworkElement BuildBrandRow()
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 20), HorizontalAlignment = HorizontalAlignment.Left };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var logo = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Center,
            // 资源 URI 必须带程序集名，否则宿主会按入口程序集解析（与设置页关于卡一致）
            Background = new ImageBrush(new System.Windows.Media.Imaging.BitmapImage(
                new Uri("pack://application:,,,/BiliDesk;component/Assets/app.png")))
            {
                Stretch = Stretch.UniformToFill,
            },
        };
        Grid.SetColumn(logo, 0);
        row.Children.Add(logo);

        var text = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Text("BiliDesk", 14, "TextPrimaryBrush", FontWeights.SemiBold));
        text.Children.Add(Text("非官方、非商业的第三方客户端", 12, "TextTertiaryBrush",
            margin: new Thickness(0, 2, 0, 0)));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        return row;
    }

    // ------------------------------------------------------------ 两栏（2–12）

    private static FrameworkElement BuildTwoColumn(OnboardingPage page, Action<OnboardingOption> onSelect)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(Text(page.Eyebrow, 12, "AccentBrush", FontWeights.SemiBold,
            margin: new Thickness(0, 0, 0, 10)));
        copy.Children.Add(Text(page.Title, 29, "TextPrimaryBrush", FontWeights.Bold,
            lineHeight: 1.2, margin: new Thickness(0, 0, 0, 12)));
        copy.Children.Add(Text(page.Body, 15, "TextSecondaryBrush", lineHeight: 1.7));
        Grid.SetColumn(copy, 0);
        grid.Children.Add(copy);

        var options = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(page.PreviewId))
        {
            var extra = OnboardingIllustrations.Build(page.PreviewId);
            extra.Margin = new Thickness(0, 0, 0, page.Compact ? 12 : 18);
            options.Children.Add(extra);
        }

        foreach (var group in page.Groups)
            options.Children.Add(BuildGroup(group, onSelect, page.Compact));

        Grid.SetColumn(options, 2);
        grid.Children.Add(options);

        return grid;
    }

    private static FrameworkElement BuildGroup(OnboardingGroup group, Action<OnboardingOption> onSelect,
        bool compact = false)
    {
        // 紧凑页（弹幕页）：组间距 16→10、标题下 8→6、说明下 8→4，胶囊高度在 BuildChips 里收紧
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, compact ? 10 : 16) };

        if (!string.IsNullOrEmpty(group.Title))
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, compact ? 6 : 8) };
            head.Children.Add(new Border
            {
                Width = 3.5,
                Height = 14,
                CornerRadius = new CornerRadius(2),
                Background = Res("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            head.Children.Add(Text(group.Title, 13.5, "TextPrimaryBrush", FontWeights.Bold,
                margin: new Thickness(8, 0, 0, 0)));
            panel.Children.Add(head);

            if (!string.IsNullOrEmpty(group.Note))
                panel.Children.Add(Text(group.Note, 12, "TextTertiaryBrush",
                    margin: new Thickness(0, 0, 0, compact ? 4 : 8)));
        }

        switch (group.Layout)
        {
            case OnboardingLayout.Swatches:
                panel.Children.Add(BuildSwatches(group, onSelect));
                break;
            case OnboardingLayout.Rows:
                panel.Children.Add(BuildRows(group, onSelect));
                break;
            case OnboardingLayout.Chips:
                panel.Children.Add(BuildChips(group, onSelect, compact));
                break;
            default:
                panel.Children.Add(BuildCards(group, onSelect));
                break;
        }

        return panel;
    }

    // ------------------------------------------------------------ 卡片网格

    private static FrameworkElement BuildCards(OnboardingGroup group, Action<OnboardingOption> onSelect)
    {
        var wrap = new UniformGrid { Columns = group.Columns, Rows = 1 };
        foreach (var option in group.Options)
        {
            var stack = new StackPanel();
            if (!string.IsNullOrEmpty(option.PreviewId))
            {
                var preview = OnboardingIllustrations.Build(option.PreviewId);
                preview.Margin = new Thickness(0, 0, 0, 10);
                stack.Children.Add(preview);
            }
            stack.Children.Add(Text(option.Label, 13.5,
                option.IsSelected() ? "TextPrimaryBrush" : "TextSecondaryBrush",
                option.IsSelected() ? FontWeights.SemiBold : FontWeights.Normal,
                align: TextAlignment.Center));

            if (!string.IsNullOrEmpty(option.Note))
                stack.Children.Add(Text(option.Note, 11.5, "TextTertiaryBrush",
                    align: TextAlignment.Center, margin: new Thickness(0, 2, 0, 0)));

            var card = new Border
            {
                CornerRadius = new CornerRadius(16),
                BorderThickness = new Thickness(option.IsSelected() ? 1.5 : 1),
                BorderBrush = Res(option.IsSelected() ? "AccentBrush" : "InputBorderBrush"),
                Background = option.IsSelected() ? Res("ControlFillDefaultBrush") : Brushes.Transparent,
                Padding = new Thickness(14),
                Margin = new Thickness(0, 0, 14, 0),
                Child = stack,
                Cursor = Cursors.Hand,
            };
            card.MouseLeftButtonUp += (_, e) => { e.Handled = true; onSelect(option); };
            wrap.Children.Add(card);
        }
        return wrap;
    }

    // ------------------------------------------------------------ 色板行

    /// <summary>色板：圆点 + 下方标签，不加卡片外框（7 列时卡片太窄会把圆裁掉）。</summary>
    private static FrameworkElement BuildSwatches(OnboardingGroup group, Action<OnboardingOption> onSelect)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var option in group.Options)
        {
            var selected = option.IsSelected();
            var cell = new StackPanel { Margin = new Thickness(0, 0, 10, 0), Width = 56, Cursor = Cursors.Hand };

            var ring = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(20),
                BorderThickness = new Thickness(2),
                BorderBrush = selected ? Res("AccentBrush") : Brushes.Transparent,
                // 内边距 1 + 边框 2 ⇒ 内框 34, 与圆点直径一致(见 OnboardingIllustrations.SwatchDot)
                Padding = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = OnboardingIllustrations.SwatchDot(option.SwatchHex ?? "#000000"),
            };
            cell.Children.Add(ring);

            cell.Children.Add(new TextBlock
            {
                Text = option.Label,
                FontSize = 11.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Res(selected ? "TextPrimaryBrush" : "TextTertiaryBrush"),
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
            });

            cell.MouseLeftButtonUp += (_, e) => { e.Handled = true; onSelect(option); };
            panel.Children.Add(cell);
        }
        return panel;
    }

    // ------------------------------------------------------------ 竖排行

    /// <summary>
    /// 多选项页的竖排行：每行 [预览] [标签] [选中圈]。
    /// 为什么不用卡片网格：5 列时每张只有 ~90 宽，预览图元被挤成一条，
    /// 看不出"80 和 150 差在哪"。行式布局把宽度留给预览，差异才看得见。
    /// 预览容器固定 120×62、不能包 Viewbox：Viewbox 会把每一档等比缩回同一尺寸。
    /// </summary>
    private static FrameworkElement BuildRows(OnboardingGroup group, Action<OnboardingOption> onSelect)
    {
        var panel = new StackPanel();
        foreach (var option in group.Options)
        {
            var selected = option.IsSelected();
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });

            if (!string.IsNullOrEmpty(option.PreviewId))
            {
                var preview = OnboardingIllustrations.Build(option.PreviewId);
                preview.Width = 120;
                preview.Height = 62;
                preview.Margin = new Thickness(0, 0, 12, 0);
                preview.HorizontalAlignment = HorizontalAlignment.Left;
                preview.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(preview, 0);
                row.Children.Add(preview);
            }

            var label = Text(option.Label, 14,
                selected ? "TextPrimaryBrush" : "TextSecondaryBrush",
                selected ? FontWeights.SemiBold : FontWeights.Normal,
                valign: VerticalAlignment.Center);
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            var dot = new Grid { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
            dot.Children.Add(new Ellipse
            {
                Width = 18,
                Height = 18,
                Stroke = Res(selected ? "AccentBrush" : "InputBorderBrush"),
                StrokeThickness = 1.5,
            });
            if (selected)
                dot.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = Res("AccentBrush") });
            Grid.SetColumn(dot, 2);
            row.Children.Add(dot);

            var host = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(selected ? 1.5 : 1),
                BorderBrush = Res(selected ? "AccentBrush" : "InputBorderBrush"),
                Background = selected ? Res("ControlFillDefaultBrush") : Brushes.Transparent,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 0, 6),
                Child = row,
                Cursor = Cursors.Hand,
            };
            host.MouseLeftButtonUp += (_, e) => { e.Handled = true; onSelect(option); };
            panel.Children.Add(host);
        }
        return panel;
    }

    // ------------------------------------------------------------ 胶囊

    private static FrameworkElement BuildChips(OnboardingGroup group, Action<OnboardingOption> onSelect,
        bool compact = false)
    {
        var chips = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var option in group.Options)
        {
            var selected = option.IsSelected();
            var chip = new Border
            {
                Height = compact ? 30 : 34,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(18, 0, 18, 0),
                Margin = new Thickness(0, 0, 8, 0),
                Background = Res(selected ? "AccentSoftFillBrush" : "InputBackgroundBrush"),
                BorderBrush = Res(selected ? "AccentBrush" : "InputBorderBrush"),
                BorderThickness = new Thickness(selected ? 1.5 : 1),
                Child = Text(option.Label, 13,
                    selected ? "AccentTextStrongBrush" : "TextSecondaryBrush",
                    selected ? FontWeights.SemiBold : FontWeights.Normal,
                    align: TextAlignment.Center, valign: VerticalAlignment.Center),
                Cursor = Cursors.Hand,
            };
            chip.MouseLeftButtonUp += (_, e) => { e.Handled = true; onSelect(option); };
            chips.Children.Add(chip);
        }
        return chips;
    }

    // ------------------------------------------------------------ 小工具

    private static TextBlock Text(string text, double size, string brush, FontWeight? weight = null,
        double lineHeight = 1.55, Thickness? margin = null, TextAlignment align = TextAlignment.Left,
        VerticalAlignment valign = VerticalAlignment.Top) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight ?? FontWeights.Normal,
        Foreground = Res(brush),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = size * lineHeight,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Margin = margin ?? new Thickness(0),
        TextAlignment = align,
        VerticalAlignment = valign,
    };
}
