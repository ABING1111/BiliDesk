using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 专栏正文: 把 <see cref="ArticleDocument.Blocks"/> 画成段落 / 标题 / 引用 / 代码 / 图片。
///
/// ★ 为什么用代码构建 StackPanel 而不是 ItemsControl + DataTemplateSelector:
///   块类型多、每种版式都要独立间距/背景/圆角, 用模板选择器反而更绕; 这里与
///   <see cref="MarkdownView"/> 同一套做法, 块之间只靠 Margin 拉开。
/// ★ 2026-12-15: 文字块(段落/标题/引用/代码)改由 <see cref="ArticleText"/> 渲染,
///   正文从此可以自由拖选 / Ctrl+C / 右键复制; 图片与分割线版式保持不变。
/// </summary>
public sealed class ArticleBodyView : StackPanel
{
    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(
        nameof(Document), typeof(ArticleDocument), typeof(ArticleBodyView),
        new PropertyMetadata(null, (d, _) => ((ArticleBodyView)d).Rebuild()));

    public ArticleDocument? Document
    {
        get => (ArticleDocument?)GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    private static readonly FontFamily MonoFont = new("Consolas, Microsoft YaHei UI");
    private readonly List<FrameworkElement> _images = new();

    public ArticleBodyView()
    {
        SnapsToDevicePixels = true;
        SizeChanged += (_, _) => UpdateImageHeights();
    }

    private void Rebuild()
    {
        Children.Clear();
        _images.Clear();
        var doc = Document;
        if (doc == null) return;

        foreach (var block in doc.Blocks)
        {
            var element = BuildBlock(block);
            if (element != null) Children.Add(element);
        }
    }

    private FrameworkElement? BuildBlock(ArticleBlock block)
    {
        switch (block.Kind)
        {
            case ArticleBlockKind.Image:
                return BuildImage(block);
            case ArticleBlockKind.Divider:
                return new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 18, 0, 18),
                    Background = ResourceBrush("DividerBrush"),
                };
            case ArticleBlockKind.Code:
                return BuildCode(block);
            case ArticleBlockKind.Quote:
                return BuildQuote(block);
            case ArticleBlockKind.Heading:
                return BuildText(block, heading: true);
            default:
                return BuildText(block, heading: false);
        }
    }

    private FrameworkElement BuildText(ArticleBlock block, bool heading)
    {
        // 2026-12-15: 段落/标题改用只读 RichTextBox(ArticleText), 支持拖选 / Ctrl+C / 右键复制。
        var text = new ArticleText
        {
            Block = block,
            Margin = new Thickness(0, heading ? 18 : 0, 0, heading ? 10 : 14),
        };
        UiTextScale.BindFontSize(text, heading ? 19 : 14.5);
        text.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
        if (heading) text.FontWeight = FontWeights.SemiBold;
        return text;
    }

    private FrameworkElement BuildQuote(ArticleBlock block)
    {
        // 2026-12-15: 引用块同样换成可选中复制的富文本框(容器/边框/圆角保持原样)。
        var text = new ArticleText
        {
            Block = block,
            Margin = new Thickness(0, 4, 0, 4),
        };
        UiTextScale.BindFontSize(text, 14);
        text.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");

        return new Border
        {
            Margin = new Thickness(0, 8, 0, 14),
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Background = ResourceBrush("ControlFillDefaultBrush"),
            BorderBrush = ResourceBrush("AccentBorderFillBrush"),
            BorderThickness = new Thickness(3, 0, 1, 0),
            Child = text,
        };
    }

    private FrameworkElement BuildCode(ArticleBlock block)
    {
        // 2026-12-15: 代码块也换成可选中复制; 等宽字体/字号/底色由控件与容器沿用原设置。
        var text = new ArticleText
        {
            Block = block,
            FontFamily = MonoFont,
            Margin = new Thickness(0),
        };
        UiTextScale.BindFontSize(text, 12.5);
        text.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");

        return new Border
        {
            Margin = new Thickness(0, 8, 0, 14),
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(6),
            Background = ResourceBrush("ControlFillDefaultBrush"),
            BorderBrush = ResourceBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            Child = text,
        };
    }

    private FrameworkElement? BuildImage(ArticleBlock block)
    {
        if (block.Image is not { } image || string.IsNullOrEmpty(image.Url)) return null;

        var border = new Border
        {
            Margin = new Thickness(0, 8, 0, 16),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Background = ResourceBrush("PlaceholderBrush"),
            Cursor = Cursors.Hand,
            Tag = image,
        };
        Cover.SetSource(border, DynamicParser.MakeThumb(image.Url, 1200));
        Cover.SetFit(border, Cover.CoverFit.Contain);
        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            MediaActions.ShowImage(image.Url, "专栏图片", Window.GetWindow(this));
        };
        _images.Add(border);
        return border;
    }

    private void UpdateImageHeights()
    {
        var width = ActualWidth;
        if (width <= 0) return;
        foreach (var child in _images)
        {
            if (child is not Border { Tag: DynamicImage image } border) continue;
            var aspect = image.Width > 0 && image.Height > 0
                ? (double)image.Width / image.Height
                : 16.0 / 9.0;
            var height = Math.Min(width / aspect, 620);
            // ★ Height 的初值是 NaN，而 NaN 与任何数值比较都是 false ——
            //   只写差值判断会让首次设高被自己挡掉，图片永远是 0 高（项目里同一坑已踩过多次）。
            if (double.IsNaN(border.Height) || Math.Abs(border.Height - height) > 0.5)
                border.Height = height;
        }
    }

    private static Brush ResourceBrush(string key)
        => (Brush)Application.Current.FindResource(key);
}
