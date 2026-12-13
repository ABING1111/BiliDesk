using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 专栏正文里的**一段可自由选中复制**的富文本(段落 / 标题 / 引用 / 代码)。
///
/// ★══ 2026-12-15 新增: 用户要求「给专栏正文加上自由复制的能力」══
///   原来正文用 <see cref="TextBlock"/> 画 —— 排版没问题, 但 TextBlock **不能选中**,
///   整篇专栏除了「复制链接」之外一个字的文本都拷不出来。
///   这里换成只读的 <see cref="RichTextBox"/>: 自带拖选 / Ctrl+C / 双击选词 / 右键复制,
///   同时又保留行内样式(加粗/斜体/删除线)与可点链接(用户名、B 站内链)。
///
/// ★ 与 <see cref="LinkText"/> 的分工: 那个只吃**纯文字 + 自动识别 URL**;
///   专栏正文的每段是**带样式的 Run 列表**(可能含显式链接), 所以单独做一个控件,
///   把 <see cref="ArticleBlock.Text"/> 逐段翻译成 Inline。
///
/// ★ 高度自适应的三件事与 CommentText / LinkText 完全一致(少一件就会被裁行):
///   ① VerticalScrollBarVisibility=Disabled —— 撑高而不是滚动;
///   ② Document.PagePadding 固定为文档视图排版用的 5,0,5,0, 绝不在排版阶段改它
///      (否则触发 WPF 文本引擎的 'Line length is out of sync' FailFast, 见 CommentText.DocumentPagePadding);
///   ③ 控件不设 Height, 由内容决定。
/// ★ 滚轮交给外层页面(正文页本身就是一个 ScrollViewer), 见 <see cref="RichTextWheel"/>。
/// </summary>
public sealed class ArticleText : RichTextBox
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(
        nameof(Block), typeof(ArticleBlock), typeof(ArticleText),
        new PropertyMetadata(null, (d, _) => ((ArticleText)d).ScheduleRebuild()));

    /// <summary>要渲染的正文块(段落/标题/引用/代码)。</summary>
    public ArticleBlock? Block
    {
        get => (ArticleBlock?)GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public ArticleText()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        // ★ 只读 RichTextBox 默认 IsDocumentEnabled=false, 里面的 Hyperlink 点不动
        IsDocumentEnabled = true;
        // 透明掉系统底色/边框, 才能像 TextBlock 一样融进正文(选中高亮仍由系统给)
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        // 高度由内容撑开, 不要内部滚动条
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Cursor = Cursors.IBeam;
        IsTabStop = false;
        FocusVisualStyle = null;
        RichTextWheel.ForwardToParent(this);

        Document = new FlowDocument
        {
            // ★★ 从一开始就写成文档视图排版时用的值(见类注释 ②), 绝不在排版阶段改它。
            PagePadding = CommentText.DocumentPagePadding,
            // 别让 FlowDocument 自作主张加列宽(窄栏里的文字会提前换行)
            ColumnWidth = double.PositiveInfinity
        };

        // 右键: 选了片段就复制片段, 没选就复制本段全文(与 LinkText / 简介一致的复制能力)。
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "复制" };
        copy.Click += (_, _) =>
        {
            var text = string.IsNullOrEmpty(Selection?.Text) ? (Block?.PlainText ?? "") : Selection!.Text;
            if (text.Length == 0) return;
            try { Clipboard.SetText(text); } catch { /* 剪贴板被占用, 忽略 */ }
        };
        menu.Items.Add(copy);
        ContextMenu = menu;

        SyncLineHeight();
    }

    /// <summary>上次绑行距时用的设计字号(0 = 还没绑过)。见 CommentText.OnPropertyChanged。</summary>
    private double _lineHeightBoundFor;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // 字号走 DynamicResource, 用户改字号时属性会变; 行距令牌要跟着换成对应基准的键。
        if (e.Property == TextElement.FontSizeProperty) SyncLineHeight();
    }

    /// <summary>把 Document 的行距绑到"当前设计字号"对应的行高令牌上(幂等)。RichTextBox 没有 LineHeight, 只能设在 Document 上。</summary>
    private void SyncLineHeight()
    {
        var design = UiTextScale.DesignSizeOf(FontSize);
        if (Math.Abs(design - _lineHeightBoundFor) < 0.001) return;
        _lineHeightBoundFor = design;
        UiTextScale.BindRichTextLineHeight(this);
    }

    /// <summary>是否已排了一次重建(合并 Block 连续变化)。</summary>
    private bool _rebuildScheduled;

    private void ScheduleRebuild()
    {
        // 已加载时排到渲染前的一帧重建, 避免在 WPF 排版过程中改文本树(#155 FailFast)。
        if (!IsLoaded) { Rebuild(); return; }
        if (_rebuildScheduled) return;
        _rebuildScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(() =>
        {
            _rebuildScheduled = false;
            Rebuild();
        }));
    }

    private void Rebuild()
    {
        var p = new Paragraph { Margin = new Thickness(0) };
        Document.Blocks.Clear();
        Document.Blocks.Add(p);

        var block = Block;
        if (block == null) return;

        foreach (var run in block.Text)
        {
            if (run.Text.Length == 0) continue;

            if (!string.IsNullOrEmpty(run.Link))
            {
                var link = RichTextBuilder.CreateLink(run.Text, run.Link, this);
                if (run.Bold) link.FontWeight = FontWeights.SemiBold;
                if (run.Italic) link.FontStyle = FontStyles.Italic;
                if (run.Strike) link.TextDecorations = TextDecorations.Strikethrough;
                p.Inlines.Add(link);
                continue;
            }

            // 无行内样式: 直接写(走 RichTextBuilder 的 emoji 拆分, 避免 FlowDocument 字体回退 FailFast)。
            if (!run.Bold && !run.Italic && !run.Strike)
            {
                RichTextBuilder.AppendInlines(p.Inlines, run.Text);
                continue;
            }

            // 有样式: 包一层 Span, 让样式继承到内部所有 Run(含 emoji 拆分出来的那段)。
            var span = new Span();
            RichTextBuilder.AppendInlines(span.Inlines, run.Text);
            if (run.Bold) span.FontWeight = FontWeights.SemiBold;
            if (run.Italic) span.FontStyle = FontStyles.Italic;
            if (run.Strike) span.TextDecorations = TextDecorations.Strikethrough;
            p.Inlines.Add(span);
        }
    }
}
