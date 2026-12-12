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
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, heading ? 18 : 0, 0, heading ? 10 : 14),
            TextAlignment = TextAlignment.Left,
        };
        UiTextScale.BindFontSizeAndLineHeight(text, heading ? 19 : 14.5);
        text.SetResourceReference(TextElement.ForegroundProperty,
            heading ? "TextPrimaryBrush" : "TextPrimaryBrush");
        if (heading) text.FontWeight = FontWeights.SemiBold;
        FillInlines(text.Inlines, block);
        return text;
    }

    private FrameworkElement BuildQuote(ArticleBlock block)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 4),
        };
        UiTextScale.BindFontSizeAndLineHeight(text, 14);
        text.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
        FillInlines(text.Inlines, block);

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
        var text = new TextBlock
        {
            Text = block.PlainText,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = MonoFont,
            Margin = new Thickness(0),
        };
        UiTextScale.BindFontSizeAndLineHeight(text, 12.5);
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

    private void FillInlines(InlineCollection inlines, ArticleBlock block)
    {
        foreach (var run in block.Text)
        {
            if (run.Text.Length == 0) continue;
            if (!string.IsNullOrEmpty(run.Link))
            {
                inlines.Add(RichTextBuilder.CreateLink(run.Text, run.Link, this));
                continue;
            }

            var r = new Run(run.Text);
            if (run.Bold) r.FontWeight = FontWeights.SemiBold;
            if (run.Italic) r.FontStyle = FontStyles.Italic;
            if (run.Strike) r.TextDecorations = TextDecorations.Strikethrough;
            inlines.Add(r);
        }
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
