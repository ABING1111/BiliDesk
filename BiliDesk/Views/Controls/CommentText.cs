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
using BiliDesk.Services;
using BiliDesk.Utils;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 评论正文(带 B 站表情与可点链接), 支持**拖选复制**。
///
/// 表情是自定义图片, 只能内联进文字流(InlineUIContainer)。之前用 TextBlock 承载 ——
/// TextBlock 不能选中, 评论区只能靠右键"复制评论文字"兜底, 用户明确要回拖选复制。
/// 换成只读的 RichTextBox: 同样支持 InlineUIContainer, 还自带选中 / Ctrl+C / 拖拽选择。
///
/// ★ 2026-11-14 加链接识别: 正文里的 http(s)/www./B 站域名渲染成 Hyperlink,
///   单击用**内置浏览器**打开(见 RichTextBuilder.CreateLink / LinkLauncher)。
///   因此本控件必须 <c>IsDocumentEnabled = true</c>, 否则只读框里的链接点不动。
///
/// 性能说明: RichTextBox 比 TextBlock 重, 但评论区一屏就几十条且列表有虚拟化,
/// 这份开销换复制能力是值得的。
///
/// 高度自适应的三件事(少一件内容就会被裁掉一行):
///   1. VerticalScrollBarVisibility=Disabled —— 让文档把高度撑开而不是滚动;
///   2. Document 的 PagePadding 清零 —— RichTextBox 默认给它留一圈边距;
///   3. 控件不设 Height, 由内容决定。
/// </summary>
public class CommentText : RichTextBox
{
    /// <summary>
    /// PagePadding 变更监听的 handler(存成字段才能 RemoveValueChanged)。
    /// ★★ 2026-11-17 修"评论区越滚越卡": DependencyPropertyDescriptor.AddValueChanged
    ///   会**强引用**目标 Document(且 handler 捕获控件自身), 从不 Remove 的话,
    ///   每一轮"离屏换空模板 → 回来换回原模板"都会永久泄漏一整棵旧
    ///   RichTextBox + FlowDocument + 内联表情位图 —— 热门区滚几分钟就是几百份,
    ///   Gen2 越滚越大、GC 越来越频繁, 表现就是滑动持续掉帧。
    ///   现在 Unloaded 时摘监听并清空 Blocks, Loaded 时重挂/重建(见 OnUnloaded/OnLoaded)。
    /// </summary>
    private readonly EventHandler _pagePaddingHandler;

    /// <summary>PagePadding 监听当前是否挂着(防重复订阅/重复摘除)。</summary>
    private bool _pagePaddingHooked;

    /// <summary>
    /// 正文内容是否已被"离屏释放"。
    ///
    /// ★ 为什么需要: 评论区是无限加载的, 但没有虚拟化(容器不会销毁)。每条评论的
    ///   RichTextBox + FlowDocument + 内联表情/图片一旦生成就常驻内存, 滚几十页后
    ///   能涨到 100~200MB。这里只释放**文档内容**(视觉树和控件本身保留), 由播放器
    ///   按滚动位置对离屏卡片调用 <see cref="ReleaseContent"/>, 回到视野附近再
    ///   <see cref="RestoreContent"/> 重建。
    /// </summary>
    private bool _contentReleased;

    /// <summary>上次绑行距时用的设计字号(0 = 还没绑过)。避免每次 FontSize 变化都白绑一次。</summary>
    private double _lineHeightBoundFor;

    /// <summary>
    /// ★★★ 为什么行距要单独处理(2026-12-05 修"设置页切换行距没变化"):
    ///   <see cref="RichTextBox"/> **没有** LineHeight 依赖属性 —— 它不在继承链上
    ///   (真机反射核对: RichTextBox 没有, TextBlock / Paragraph / FlowDocument 有)。
    ///   所以 XAML 里那批 <c>LineHeight="{DynamicResource LhN}"</c> 令牌**完全覆盖不到**
    ///   评论区正文, 行距只能设在 Document 上(见 <see cref="UiTextScale.BindRichTextLineHeight"/>)。
    /// ★ 而 Document 上的行距键由**设计字号**算出, 不能拿运行时的 FontSize(已乘倍率)去算 ——
    ///   那样会算出没登记的键, 静默失效。反推逻辑见 <see cref="UiTextScale.DesignSizeOf"/>。
    /// </summary>

    public static readonly DependencyProperty CommentProperty = DependencyProperty.Register(
        nameof(Comment), typeof(CommentItem), typeof(CommentText),
        new PropertyMetadata(null, OnCommentChanged));

    public CommentItem? Comment
    {
        get => (CommentItem?)GetValue(CommentProperty);
        set => SetValue(CommentProperty, value);
    }

    /// <summary>
    /// 正文前面的那一小截(楼中楼方框里的"用户名：" / "用户名 回复 @XX")。
    ///
    /// 为什么做成控件自己的属性、而不是在外面另摆一个 TextBlock: 前缀必须和正文处在
    /// **同一个文字流**里, 才能出现"用户名：内容…"同一行、超宽自动折行的效果;
    /// 摆成两个控件的话前缀永远独占一行, 白白多出一行高度。
    /// </summary>
    public static readonly DependencyProperty PrefixProperty = DependencyProperty.Register(
        nameof(Prefix), typeof(string), typeof(CommentText),
        new PropertyMetadata("", OnCommentChanged));

    public string Prefix
    {
        get => (string)GetValue(PrefixProperty);
        set => SetValue(PrefixProperty, value);
    }

    /// <summary>前缀的颜色。XAML 里传 DynamicResource, 主题切换时跟着变。</summary>
    public static readonly DependencyProperty PrefixForegroundProperty = DependencyProperty.Register(
        nameof(PrefixForeground), typeof(Brush), typeof(CommentText),
        new PropertyMetadata(null, OnCommentChanged));

    public Brush? PrefixForeground
    {
        get => (Brush?)GetValue(PrefixForegroundProperty);
        set => SetValue(PrefixForegroundProperty, value);
    }

    /// <summary>
    /// @提及的高亮色(2026-10-30 新增)。XAML 里传 DynamicResource(强调色), 主题切换时跟着变。
    /// ★ 传 null 就不做 @ 高亮(默认行为) —— 这样"用别处"不会突然多出一堆蓝色。
    /// </summary>
    public static readonly DependencyProperty MentionForegroundProperty = DependencyProperty.Register(
        nameof(MentionForeground), typeof(Brush), typeof(CommentText),
        new PropertyMetadata(null, OnCommentChanged));

    public Brush? MentionForeground
    {
        get => (Brush?)GetValue(MentionForegroundProperty);
        set => SetValue(MentionForegroundProperty, value);
    }

    public CommentText()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        // 选中态的视觉: 只读框默认还有一层系统底色, 透明掉, 让它融进评论卡片
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Cursor = Cursors.IBeam;
        IsTabStop = false;
        FocusVisualStyle = null;
        // ★ 只读 RichTextBox 默认 IsDocumentEnabled=false, 里面的 Hyperlink **点不动**
        //   (鼠标压上去连手型都不给)。正文里的链接要能点开, 必须显式打开。
        IsDocumentEnabled = true;
        Document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            // 别让 FlowDocument 自作主张加列宽(窄栏里的文字会提前换行)
            ColumnWidth = double.PositiveInfinity
        };

        // ★ 只读富文本框不该自己滚(滚动条是 Disabled), 折叠被 MaxHeight 压住时
        //   内部滚动区会抢走滚轮 —— 统一交给外层页面, 见 RichTextWheel。
        RichTextWheel.ForwardToParent(this);

        // 右键: 选了片段就复制片段, 没选就复制整条
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "复制" };
        copy.Click += (_, _) =>
        {
            var text = string.IsNullOrEmpty(Selection?.Text) ? Comment?.Content ?? "" : Selection!.Text;
            if (text.Length == 0) return;
            try { Clipboard.SetText(text); } catch { /* 剪贴板被占用, 忽略 */ }
        };
        menu.Items.Add(copy);
        ContextMenu = menu;

        // ★★ 钉住 PagePadding = 0(2026-10-31 修"正文和昵称不对齐")。
        //
        //   构造函数里给 FlowDocument.PagePadding 写的 0 **撑不过第一次排版**:
        //   文档视图(FlowDocumentView)在排版阶段会把它改回默认的 5, 每个 LineVisual
        //   因此被推到 X=+5 —— 探针 bd-probe-commentalign 实测: 昵称墨迹从 X=39 起,
        //   正文墨迹从 X=44 起, 整条正文比昵称右缩 5px, 上下看着不齐。
        //   ★ 构造后再设一次也挡不住(重置发生在排版阶段, 不是赋值阶段),
        //     所以这里挂属性变更监听: 只要它被改回 5 就拨回 0。
        //     (DependencyPropertyDescriptor 走的是 DependencyProperty 的实际变更,
        //      排版阶段的修改也会触发; 只在非 0 时才赋值, 不会造成死循环。)
        // ★★ 2026-11-17: handler 存字段 + Loaded/Unloaded 成对挂摘(见 _pagePaddingHandler),
        //   否则 DPD 的强引用会把每次被模板替换销毁的旧文档永久钉在内存里。
        _pagePaddingHandler = (_, _) =>
        {
            if (Document.PagePadding != default)
                Document.PagePadding = new Thickness(0);
        };
        HookPagePadding();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        // ★ 行距(2026-12-05): RichTextBox 没有 LineHeight, 必须设在 Document 上。
        //   XAML 里的 FontSize 令牌变化后字号会变, 行高基准也要跟着换键 —— 见 OnPropertyChanged。
        SyncLineHeight();
    }

    /// <summary>
    /// 字号变化时重绑行距键。
    ///
    /// ★ 为什么必须挂这个: 行高令牌按"基准像素"命名, 基准 = 设计字号 × 1.55。
    ///   同一个控件在不同 XAML 里用不同字号(Fs125/Fs130/Fs140/Fs150 —— 评论正文、
    ///   楼中楼、播放器评论区各不相同), 行距必须绑到**与自身字号对应**的那个键。
    ///   只绑一次固定键的话, Fs150 的评论会用到 Fs140 的行高(略紧), 反之则略松。
    /// ★ 用 OnPropertyChanged 而不是订阅 UiTextScale.Changed: FontSize 走 DynamicResource,
    ///   字典一变 WPF 就改 FontSize 属性, 这里自然被调到(探针实测确实会触发);
    ///   订阅全局事件则每个控件实例都要挂/摘, 还得管内存泄漏。
    /// </summary>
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

    private void HookPagePadding()
    {
        if (_pagePaddingHooked) return;
        _pagePaddingHooked = true;
        DependencyPropertyDescriptor.FromProperty(FlowDocument.PagePaddingProperty, typeof(FlowDocument))
            .AddValueChanged(Document, _pagePaddingHandler);
    }

    private void UnhookPagePadding()
    {
        if (!_pagePaddingHooked) return;
        _pagePaddingHooked = false;
        DependencyPropertyDescriptor.FromProperty(FlowDocument.PagePaddingProperty, typeof(FlowDocument))
            .RemoveValueChanged(Document, _pagePaddingHandler);
    }

    /// <summary>
    /// 离树(评论卡片被换成空模板 / 列表清空)时: 摘掉 DPD 监听、放掉文档内容。
    /// ★ 换模板释放路径(PlayerWindow.ReleaseCommentCard)只丢控件引用、不清 Blocks ——
    ///   没有这一步, 旧文档和表情位图会随 DPD 强引用永久泄漏(见 _pagePaddingHandler)。
    /// ★ 只清内容不销毁控件: 若这棵树随后又被接回去(容器复用), OnLoaded 会重建。
    /// </summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UnhookPagePadding();
        if (!_contentReleased)
        {
            _contentReleased = true;
            Document.Blocks.Clear();
        }
    }

    /// <summary>入树时重挂监听; 内容被离屏释放过就按当前 Comment 重建。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        HookPagePadding();
        if (_contentReleased) Rebuild();
    }

    /// <summary>
    /// 释放正文的文档内容(离屏评论用)。
    ///
    /// ★ 只清 <c>Document.Blocks</c>, **不销毁控件**: 清空后 RichTextBox 的高度会塌成 0,
    ///   所以调用方必须先把外层卡片容器的高度冻结住, 否则下面的评论会整体上移、滚动位置会跳。
    /// ★ 表情图片、内联图片都随 Blocks 一起被放掉; 文字与表情数据仍在 CommentItem 里,
    ///   恢复时不需要重新请求评论区接口。
    /// </summary>
    public void ReleaseContent()
    {
        if (_contentReleased) return;
        _contentReleased = true;
        Document.Blocks.Clear();
    }

    /// <summary>把离屏释放掉的正文重建回来(从 CommentItem 重新排版)。</summary>
    public void RestoreContent()
    {
        if (!_contentReleased) return;
        _contentReleased = false;
        Rebuild();
    }

    private static void OnCommentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((CommentText)d).Rebuild();

    private void Rebuild()
    {
        // 数据变了 / 恢复内容时都算"已加载": 之后可以被再次离屏释放
        _contentReleased = false;

        var p = new Paragraph { Margin = new Thickness(0) };
        Document.Blocks.Clear();
        Document.Blocks.Add(p);

        var item = Comment;
        var text = item?.Content ?? "";

        // 前缀(用户名那一截)先入流: 它与正文同行混排、一起折行。
        // ★ 2026-12-05 修"楼中楼区域 UP 主标识不显示": UP 主的 UP 标插在"昵称"与"尾部(：/空格)"
        //   之间, 而不是把 "[UP]" 当普通文字混进前缀 —— 那样它和昵称同色同字号, 用户看到的
        //   只是"昵称的一部分", 认不出是身份标(楼中楼方框/详情截图反馈)。
        //   前缀由 CommentItem.ReplyPrefix 生成(= 昵称 + 尾部), 所以按昵称长度切一刀即可;
        //   拿不到昵称 / 前缀不是以它开头时**整段原样输出**, 绝不吞字。
        var prefix = Prefix ?? "";
        if (prefix.Length > 0)
        {
            var prefixName = item?.UserName ?? "";
            if (item?.IsUp == true && prefixName.Length > 0
                && prefix.Length > prefixName.Length
                && prefix.StartsWith(prefixName, StringComparison.Ordinal))
            {
                RichTextBuilder.AppendText(p, prefixName, PrefixForeground, FontWeights.SemiBold);
                p.Inlines.Add(BuildUpBadge());
                RichTextBuilder.AppendText(p, prefix.Substring(prefixName.Length),
                    PrefixForeground, FontWeights.SemiBold);
            }
            else
            {
                RichTextBuilder.AppendText(p, prefix, PrefixForeground, FontWeights.SemiBold);
            }
        }

        if (text.Length == 0) return;

        var emotes = item?.Emotes ?? (IReadOnlyDictionary<string, CommentEmote>)new Dictionary<string, CommentEmote>();
        var mentionBrush = MentionForeground;
        var hasEmotes = emotes.Count > 0;
        // ★ @ 高亮只在"传了颜色"且"正文里确实有 @"时才做 —— 没传颜色就别扫,
        //   扫了也白扫(而且 Split 会多跑一遍)。
        var hasMentions = mentionBrush != null && text.Contains('@');
        // ★ 链接同理: 绝大多数评论没有链接, 先做一次便宜的"可能含链接"判断,
        //   免得每条评论都白跑一遍切分(评论区是无限加载的)。
        var hasLinks = LinkParser.MightContainLink(text);

        // 最常见的情况: 既没有表情、没有 @、也没有链接 ⇒ 整段一次加完
        if (!hasEmotes && !hasMentions && !hasLinks)
        {
            RichTextBuilder.AppendText(p, text);
            return;
        }

        // ---------------------------------------------------------------
        // 依次按 **链接 → @提及 → 表情** 三层切分:
        //   · 链接段做成 Hyperlink, 点击走内置浏览器(地址里可能带 @, 所以链接必须最先切,
        //     否则 "https://x.com/@user" 会被 @ 切成两半);
        //   · 剩下的文字再按 @ 提及切段: **有 members 映射时做成可点击链接(跳对方主页)**,
        //     没有映射时保持原来的"只染色";
        //   · 最后的普通文字扫表情短代码, 换成内联图片。
        // ---------------------------------------------------------------
        var linkSegments = hasLinks
            ? LinkParser.Split(text)
            : new List<LinkSegment> { new(text, false, "") };

        var members = item?.MentionMids;
        var hasMentionTargets = hasMentions && members != null && members.Count > 0;

        foreach (var link in linkSegments)
        {
            if (link.IsLink)
            {
                // ★ 链接段不再扫表情: 地址里的 [xx] 是查询参数, 不是表情。
                p.Inlines.Add(RichTextBuilder.CreateLink(link.Text, link.Url, this));
                continue;
            }

            // 有结构化 @ 目标(content.members): 按准确昵称切分, Mid>0 的段做成可点链接。
            // ★ 用 members 的 "@昵称" 精确匹配, 而不是通用扫描 —— 中文正文里昵称后常无分隔符,
            //   通用规则会把后面的字一起吞进昵称(见 MentionParser.SplitByMembers)。
            if (hasMentionTargets)
            {
                foreach (var (segText, mid) in MentionParser.SplitByMembers(link.Text, members))
                {
                    if (mid > 0)
                    {
                        var targetMid = mid;
                        p.Inlines.Add(RichTextBuilder.CreateMentionLink(
                            segText, () => OpenMention(targetMid), this, mentionBrush!));
                    }
                    else
                    {
                        AppendTextWithEmotes(this, p, segText, emotes, hasEmotes, item);
                    }
                }
                continue;
            }

            // 没有 members 映射: 保持旧行为 —— 通用扫描 + 提及段只染强调色(不可点)。
            var segments = hasMentions
                ? MentionParser.Split(link.Text)
                : new List<(string Text, bool IsMention)> { (link.Text, false) };

            foreach (var (segText, isMention) in segments)
            {
                if (isMention)
                {
                    // 提及段: 整段(含 @)染成强调色。★ 里面**不再**处理表情 ——
                    //   昵称里出现表情短代码的概率极低, 真出现了也只是显示成字面文本, 可接受。
                    RichTextBuilder.AppendText(p, segText, mentionBrush);
                    continue;
                }

                AppendTextWithEmotes(this, p, segText, emotes, hasEmotes, item);
            }
        }
    }

    /// <summary>
    /// 点正文里的 @提及 → 打开对方 UP 主主页(与头像点击同一套导航)。
    /// ★ mid 来自接口 content.members(见 CommentItem.MentionMids), 不是按昵称猜的。
    /// ★ 宿主窗口拿不到(控件已离树/正在销毁)时静默返回, 不抛异常。
    /// </summary>
    private void OpenMention(long mid)
    {
        if (mid <= 0) return;
        var win = Window.GetWindow(this);
        if (win == null) return;
        new NavigationDispatcher(win).OpenUserSpace(mid.ToString());
    }

    /// <summary>
    /// 把一段**普通文本**加进段落, 途中遇到表情短代码就换成内联图片。
    /// </summary>
    private static void AppendTextWithEmotes(CommentText self, Paragraph p, string text,
        IReadOnlyDictionary<string, CommentEmote> emotes, bool hasEmotes, CommentItem? owner)
    {
        if (!hasEmotes || emotes.Count == 0)
        {
            RichTextBuilder.AppendText(p, text);
            return;
        }

        var buffer = new System.Text.StringBuilder();

        void FlushText()
        {
            if (buffer.Length == 0) return;
            RichTextBuilder.AppendText(p, buffer.ToString());
            buffer.Clear();
        }

        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '[')
            {
                var end = text.IndexOf(']', i + 1);
                // 短代码最短也是 "[x]" 三位; 太长的不可能是表情, 免得为一堆 "[" 反复 IndexOf
                if (end > i && end - i <= 40)
                {
                    var sign = text.Substring(i, end - i + 1);
                    if (emotes.TryGetValue(sign, out var emote))
                    {
                        FlushText();
                        if (owner != null) p.Inlines.Add(self.BuildEmote(emote, owner));
                        i = end + 1;
                        continue;
                    }
                }
            }
            buffer.Append(text[i]);
            i++;
        }
        FlushText();
    }

    /// <summary>
    /// 楼中楼前缀里的 UP 标(内联小方块)。
    ///
    /// ★ 2026-12-05 修"楼中楼区域 UP 主标识不显示": 前缀以前把 "[UP]" 当普通文字拼进正文流,
    ///   方框/详情里它与昵称同色同字号 —— 看到的是"昵称的一部分", 而不是身份标。
    ///   这里改成与评论列表页 UpBadgeStyle **同款**的实心粉色圆角块(#FB7299 + 白字),
    ///   插在昵称与冒号/空格之间, 并把正文流里的 "[UP]" 去掉(见 CommentItem.ReplyPrefix)。
    /// ★ 颜色写死、不跟主题强调色走: 身份标跟着主题变绿/变黄会认不出是"UP 主"
    ///   (与 PlayerWindow.xaml 的 LevelBadgeStyle/UpBadgeStyle 同一理由)。
    /// ★ 只能用 InlineUIContainer 承载(Border 进不了 FlowDocument 的纯文字流);
    ///   表情也是这么内联的, 所以与既有排版路径一致, 不额外引入渲染分支。
    /// </summary>
    private InlineUIContainer BuildUpBadge()
    {
        var label = new TextBlock
        {
            Text = "UP",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // 与列表页 UP 标同为 9 号字, 走字号令牌 —— 用户调大字号时跟着放大。
        // 行高也必须显式绑定: TextBlock 会从所在的 FlowDocument 继承正文行高(约 20px),
        // 小字号文字的墨迹却只占顶部约 10px, 粉色方块因此被撑高、文字贴顶。
        // BlockLineHeight 让文字在自己的紧凑行盒里垂直居中, 不再跟随正文行距。
        UiTextScale.BindFontSizeAndLineHeight(label, 9);
        label.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

        var badge = new Border
        {
            Background = UpBadgeBrush,
            CornerRadius = new CornerRadius(3),
            // 与列表页 UpBadgeStyle 的 Padding/Margin 基本一致; 只把左边距挪到 inline 上,
            // 让它与昵称之间留一点空隙, 冒号紧跟在后面
            Padding = new Thickness(4, 0, 4, 1),
            // 右边留 2px: 紧跟着的冒号/空格贴着圆角会显得挤, 与 B 站网页版 "昵称 [UP]：" 的观感一致
            Margin = new Thickness(4, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            Child = label,
        };

        return new InlineUIContainer(badge) { BaselineAlignment = BaselineAlignment.Center };
    }

    /// <summary>
    /// UP 标的底色(#FB7299, B 站官方粉)。冻结成静态共享笔刷:
    /// 楼中楼里 UP 主本人的回复很少, 但每次重建都 new 一个 SolidColorBrush 没必要。
    /// </summary>
    private static readonly Brush UpBadgeBrush = CreateUpBadgeBrush();

    private static Brush CreateUpBadgeBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xFB, 0x72, 0x99));
        brush.Freeze();
        return brush;
    }

    /// <summary>把一个表情做成内联图片。图片异步加载, 加载完再赋值(期间按占位尺寸撑住行高)</summary>
    private InlineUIContainer BuildEmote(CommentEmote emote, CommentItem owner)
    {
        // 尺寸跟着字号走: 小表情比文字略高一点, 大表情(meta.size=2, 游戏联动那类)再大一档
        // ★ 与私信气泡(MessageText)共用同一份计算, 别各写一遍 —— 见 MsgContentParser.EmoteSide
        var side = MsgContentParser.EmoteSide(FontSize, emote.Size);

        var image = new Image
        {
            Width = side,
            Height = side,
            Stretch = Stretch.Uniform,
            // 行内图片的垂直对齐: 不写会贴着基线往上顶, 看起来像错行
            VerticalAlignment = VerticalAlignment.Center
        };

        // 表情图片很小(源图通常 20~40px), 解码宽度给 40 就够 —— 走的是量化后的 64 档,
        // 一张只占十几 KB。**不要**用 Cover.ImageSource(它按 512 解码, 一张表情就要 1MB)。
        _ = LoadEmoteAsync(image, emote.Url, owner);

        return new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center };
    }

    private async System.Threading.Tasks.Task LoadEmoteAsync(Image image, string url, CommentItem owner)
    {
        var bmp = await CoverLoader.LoadAsync(url, 40);
        if (bmp == null) return;
        // 控件可能已经被复用到另一条评论上(列表虚拟化), 那就丢弃这次结果
        if (!ReferenceEquals(Comment, owner)) return;
        image.Source = bmp;
    }
}
