using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Utils;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 带链接识别的正文(播放器简介 / 图文动态正文 / 转发原文)。
///
/// ★ 为什么用只读 RichTextBox: 链接要做成 <see cref="Hyperlink"/> 才点得动,
///   而 Hyperlink 只存在于文字流里 —— TextBlock/TextBox 都不行(TextBlock 没有选中能力,
///   TextBox 放不了内联元素)。评论区(<see cref="CommentText"/>)也是同一条理由。
/// ★ 与 <see cref="SelectableText"/> 的分工: 那个是纯文本的轻量只读框;
///   这里需要"文字 + 可点链接"混排, 才用更重的 FlowDocument。
/// ★ 保留 TextBox 时代的行为: 拖选 / Ctrl+C / 右键复制 / 高度由内容撑开(无内部滚动条)。
/// </summary>
public class LinkText : RichTextBox
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(LinkText),
        new PropertyMetadata("", OnTextChanged));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>
    /// 正文里的表情: 短代码(`[脱单doge]`) → 图片。
    ///
    /// ★ 2026-11-28 修"图文动态正文不显示表情": 动态接口只给纯文本 + 表情表,
    ///   这里在链接切分之后再扫短代码, 换成内联图片(见 RichTextBuilder.AppendTextWithEmotes)。
    /// ★ 链接段不扫表情: URL 里的 `[xx]` 是查询参数, 不是表情。
    /// </summary>
    public static readonly DependencyProperty EmotesProperty = DependencyProperty.Register(
        nameof(Emotes), typeof(IReadOnlyDictionary<string, MsgEmote>), typeof(LinkText),
        new PropertyMetadata(null, OnTextChanged));

    public IReadOnlyDictionary<string, MsgEmote>? Emotes
    {
        get => (IReadOnlyDictionary<string, MsgEmote>?)GetValue(EmotesProperty);
        set => SetValue(EmotesProperty, value);
    }

    public LinkText()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        // ★ 只读 RichTextBox 默认 IsDocumentEnabled=false, 里面的 Hyperlink 点不动
        IsDocumentEnabled = true;
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        // 高度由内容撑开: 折叠/展开靠外部的 MaxHeight 控制, 不要内部滚动条
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Cursor = Cursors.IBeam;
        IsTabStop = false;
        FocusVisualStyle = null;
        // ★ 折叠时外层 MaxHeight 会把内部滚动区压成"可滚", 滚轮必须交给外层页面。
        RichTextWheel.ForwardToParent(this);
        Document = new FlowDocument
        {
            // ★★ 一开始就写成文档视图排版时用的值(5,0,5,0), 绝不在排版阶段再改它 ——
            //   否则会触发 WPF 文本引擎的 "Line length is out of sync" FailFast,
            //   详见 CommentText.DocumentPagePadding 的崩溃说明(#155/#157/#158)。
            PagePadding = CommentText.DocumentPagePadding,
            // 别让 FlowDocument 自作主张加列宽(窄栏里的文字会提前换行)
            ColumnWidth = double.PositiveInfinity
        };

        // 右键: 选了片段就复制片段, 没选就复制全文(与简介旧版 TextBox 的复制能力对齐)
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "复制" };
        copy.Click += (_, _) =>
        {
            var selected = Selection?.Text;
            // ★ 用文档里的实际文字兜底, 而不是 Text 依赖属性: 正文可能是外部直接塞进
            //   Document 的(与 Text 不同步), 这时 Text 是空的, 复制会"什么都没发生"。
            var text = string.IsNullOrEmpty(selected) ? DocumentText() : selected;
            if (text.Length == 0) return;
            try { Clipboard.SetText(text); } catch { /* 剪贴板被占用, 忽略 */ }
        };
        menu.Items.Add(copy);
        ContextMenu = menu;

        // ★★ PagePadding 不再挂运行时监听: 旧版"变回 5 就拨回 0"会在排版过程中改文档宽度,
        //   触发 TextParaClient 的 "Line length is out of sync" FailFast(#155/#157/#158)。
        //   排版阶段零变更; 代价是正文左/右各多 5px 内边距(可接受)。

        // ★ 行距(2026-12-05 修"设置页切换行距没变化"): RichTextBox 没有 LineHeight,
        //   必须设在 Document 上, 再靠 Block.LineHeight 的 Inherits 传给每个段落。
        //   详见 UiTextScale.BindRichTextLineHeight 的说明。
        SyncLineHeight();
    }

    /// <summary>上次绑行距时用的设计字号(0 = 还没绑过)。</summary>
    private double _lineHeightBoundFor;

    /// <summary>字号变化时重绑行距键(理由见 CommentText.OnPropertyChanged)。</summary>
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextElement.FontSizeProperty) SyncLineHeight();
    }

    /// <summary>把 Document 的行距绑到"当前设计字号"对应的行高令牌上(幂等)。</summary>
    private void SyncLineHeight()
    {
        var design = UiTextScale.DesignSizeOf(FontSize);
        if (Math.Abs(design - _lineHeightBoundFor) < 0.001) return;
        _lineHeightBoundFor = design;
        UiTextScale.BindRichTextLineHeight(this);
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // 已加载时排到渲染前的一帧重建, 避免在 WPF 排版/渲染过程中改文本树(#155 FailFast)。
        var self = (LinkText)d;
        if (self.IsLoaded) self.ScheduleRebuild();
        else self.Rebuild();
    }

    /// <summary>是否已排了一次重建(合并 Text/Emotes 连续变化)。</summary>
    private bool _rebuildScheduled;

    private void ScheduleRebuild()
    {
        if (_rebuildScheduled) return;
        _rebuildScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(() =>
        {
            _rebuildScheduled = false;
            Rebuild();
        }));
    }

    /// <summary>把文档里所有文字取出来(右键"复制全文"用; 不依赖 Text 依赖属性)。</summary>
    private string DocumentText()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var block in Document.Blocks)
            if (block is Paragraph p) AppendInlines(p.Inlines, sb);
        return sb.ToString();
    }

    private static void AppendInlines(InlineCollection inlines, System.Text.StringBuilder sb)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run r: sb.Append(r.Text); break;
                case Span s: AppendInlines(s.Inlines, sb); break;
            }
        }
    }

    private void Rebuild()
    {
        // PagePadding 由文档视图固定为 5,0,5,0(见 CommentText.DocumentPagePadding),
        // 不再用负边距去抢那 5px(Block.Margin 不接受负值, 且排版中改宽度会触发 #155 FailFast)。
        var p = new Paragraph { Margin = new Thickness(0) };
        Document.Blocks.Clear();
        Document.Blocks.Add(p);

        var text = Text ?? "";
        if (text.Length == 0) return;

        // 绝大多数正文没有链接: 先做一次便宜的判断, 再决定要不要逐段切
        if (!LinkParser.MightContainLink(text))
        {
            RichTextBuilder.AppendTextWithEmotes(p.Inlines, text, Emotes, FontSize);
            return;
        }

        foreach (var seg in LinkParser.Split(text))
        {
            if (seg.IsLink)
            {
                // 链接段不扫表情: URL 里的 [xx] 是查询参数, 不是表情
                p.Inlines.Add(RichTextBuilder.CreateLink(seg.Text, seg.Url, this));
            }
            else
            {
                RichTextBuilder.AppendTextWithEmotes(p.Inlines, seg.Text, Emotes, FontSize);
            }
        }
    }
}
