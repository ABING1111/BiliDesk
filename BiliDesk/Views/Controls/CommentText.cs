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
///   2. Document 的 PagePadding 取 RichTextBox 文档视图实际使用的值(5,0,5,0) ——
///      绝不运行时改它(否则触发 WPF 文本引擎 FailFast, 详见 DocumentPagePadding);
///   3. 控件不设 Height, 由内容决定。
/// </summary>
public class CommentText : RichTextBox
{
    /// <summary>
    /// RichTextBox 的文档视图在**排版阶段**会把 <see cref="FlowDocument.PagePadding"/>
    /// 固定成这个值(左右各 5, 上下 0)。
    ///
    /// ★★★ 2026-12-06 修"打开部分评论区闪退"(issue #155/#157/#158 的 WPF 文本引擎 FailFast):
    ///   以前是在构造函数里把 PagePadding 设成 0, 再用 <c>DependencyPropertyDescriptor</c>
    ///   **监听它的变化、一变回 5 就当场改回 0** —— 这正是崩溃根因:
    ///   WPF 的 <c>FlowDocumentView</c> 在**一次排版过程中**把 PagePadding 设成 5,0,5,0,
    ///   我们的 ValueChanged 监听在同一趟排版里又把它改成 0 —— **字宽因此变化、换行点跟着变**,
    ///   而 PTS 已经按旧宽度格式化过每一行了。渲染时
    ///   <c>TextParaClient.RenderSimpleLines</c> / <c>CreateLineVisual</c> 断言
    ///   <c>line.SafeLength == dcpLim - dcpFirst</c> 失败("Line length is out of sync"),
    ///   抛 <c>MS.Internal.Invariant.FailFast</c> —— FailFast 无法 catch, 进程直接消失,
    ///   所以 errors.txt / 崩溃转储里都看不到托管栈。只有"换行点恰好落在 5px 边界附近"的
    ///   评论才会崩, 所以表现为"**部分**评论区闪退"。
    ///   ★ 与 dotnet/wpf + MaaAssistantArknights #18772 是同一类问题: **绝不能在 WPF 已经
    ///     建立 PTS 排版状态之后再去改文档(文本树或影响换行的布局属性)**。
    ///   现在改为**从一开始就写成文档视图要的值**, 排版阶段不再发生任何变更(探针实测
    ///   PagePadding 变更次数 0)。代价是正文比控件左边多 5px 内边距 —— 与"进程直接消失"
    ///   相比这是可接受的视觉取舍(旧版靠运行时改回 0 才对齐, 而正是那一改导致崩溃)。
    /// </summary>
    internal static readonly Thickness DocumentPagePadding = new(5, 0, 5, 0);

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

    /// <summary>
    /// 正文里的「空降时间点」是否渲染成可点击的跳转文字(2026-12-12)。
    ///
    /// ★ 默认 true(播放器评论区开箱即用), 在**没有播放器上下文**的地方必须关掉:
    ///   动态详情页的评论(<see cref="CommentSection"/>)与消息页的评论卡片 —— 那里的
    ///   "03:45" 不属于任何正在播放的视频, 画成链接只会点了没反应。
    /// ★ 做成**可继承的附加属性**: 这些正文控件大量出现在 DataTemplate 里, 逐个实例写属性
    ///   既写不完也容易漏; 在页面根部写一次
    ///   <c>controls:CommentText.ShowTimestamps="False"</c> 就能覆盖整棵子树
    ///   (含模板生成的实例)。
    /// </summary>
    public static readonly DependencyProperty ShowTimestampsProperty =
        DependencyProperty.RegisterAttached("ShowTimestamps", typeof(bool), typeof(CommentText),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetShowTimestamps(DependencyObject element)
        => (bool)element.GetValue(ShowTimestampsProperty);

    public static void SetShowTimestamps(DependencyObject element, bool value)
        => element.SetValue(ShowTimestampsProperty, value);

    public bool ShowTimestamps
    {
        get => GetShowTimestamps(this);
        set => SetShowTimestamps(this, value);
    }

    /// <summary>
    /// 用户点了正文里的空降时间点。**冒泡路由事件** —— 播放器窗口 / 评论卡片窗在窗口级
    /// 挂一次 <see cref="UIElement.AddHandler(RoutedEvent,Delegate)"/> 就能覆盖所有模板实例,
    /// 不必逐处给 XAML 挂事件(右栏列表、详情、楼中楼、卡片共七处)。
    /// </summary>
    public static readonly RoutedEvent TimestampJumpEvent = EventManager.RegisterRoutedEvent(
        "TimestampJump", RoutingStrategy.Bubble,
        typeof(EventHandler<TimestampJumpEventArgs>), typeof(CommentText));

    public event EventHandler<TimestampJumpEventArgs> TimestampJump
    {
        add => AddHandler(TimestampJumpEvent, value);
        remove => RemoveHandler(TimestampJumpEvent, value);
    }

    /// <summary>空降时间点的强调色(不传则走链接的默认强调色, 见 RichTextBuilder.LinkBrushKey)。</summary>
    public static readonly DependencyProperty TimestampForegroundProperty = DependencyProperty.Register(
        nameof(TimestampForeground), typeof(Brush), typeof(CommentText),
        new PropertyMetadata(null, OnCommentChanged));

    public Brush? TimestampForeground
    {
        get => (Brush?)GetValue(TimestampForegroundProperty);
        set => SetValue(TimestampForegroundProperty, value);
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
        // ★ 空降时间点(2026-12-12): 用**普通 Run** 渲染, 在控件自己身上判定点击 ——
        //   不走 Hyperlink(它在只读文本框里会留下鼠标捕获, 导致"点一次之后点哪都跳")。
        //   Preview 阶段先拿到按下位置, 松开时再判定是不是同一次点击。
        PreviewMouseLeftButtonDown += OnTimestampMouseDown;
        PreviewMouseLeftButtonUp += OnTimestampMouseUp;
        Document = new FlowDocument
        {
            // ★★ 从一开始就写成文档视图排版时用的值(见 DocumentPagePadding 的崩溃说明)。
            //   写 0 会在第一次排版时被 FlowDocumentView 改成 5,0,5,0, 那一改就会让
            //   PTS 的行长度与重新格式化的行不一致 → FailFast。
            PagePadding = DocumentPagePadding,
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

        // ★★ PagePadding 不再挂**任何**运行时监听(旧的 DependencyPropertyDescriptor
        //   "变回 5 就拨回 0" 正是 #155/#157/#158 崩溃的根因 —— 见 DocumentPagePadding)。
        //   排版阶段零变更; 代价是正文左/右各多 5px 内边距(可接受)。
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
        // 可继承的 ShowTimestamps 变化(宿主在挂上后才知道支不支持跳转)时重建一次正文:
        // 已加载的控件必须排到渲染前, 不能当场改文本树(#155 的 FailFast)。
        else if (e.Property == ShowTimestampsProperty && IsLoaded) ScheduleRebuild();
    }

    /// <summary>把 Document 的行距绑到"当前设计字号"对应的行高令牌上(幂等)。</summary>
    private void SyncLineHeight()
    {
        var design = UiTextScale.DesignSizeOf(FontSize);
        if (Math.Abs(design - _lineHeightBoundFor) < 0.001) return;
        _lineHeightBoundFor = design;
        UiTextScale.BindRichTextLineHeight(this);
    }

    /// <summary>
    /// 离树(评论卡片被换成空模板 / 列表清空)时放掉文档内容。
    ///
    /// ★★★ 2026-12-06(同 #155 崩溃): **不能在 Unloaded 里同步 <c>Blocks.Clear()</c>** ——
    ///   模板切换(PlayerWindow.ReleaseCommentCard 把 ContentTemplate 换成空模板)时,
    ///   Unloaded 是在 WPF 的布局/视觉树重建过程中触发的, 这时清空文本树会让 PTS 已经
    ///   量好的行与随后的渲染对不上, 触发 TextParaClient 的 "Line length is out of sync"
    ///   FailFast(不可 catch, 进程直接消失)。改为排到渲染之后再清, 且若这棵树又被接回去
    ///   (容器复用)就直接跳过 —— 内容还新鲜, 没必要清。
    /// ★ 只清内容不销毁控件: 若这棵树随后又被接回去(容器复用), OnLoaded 会重建。
    /// </summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_contentReleased) return;
        _contentReleased = true;
        var doc = Document;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            // 已经又被加载回去了: 内容还在, 交给 OnLoaded/重建路径, 这里别清。
            if (!IsLoaded) doc.Blocks.Clear();
        }));
    }

    /// <summary>入树时: 内容被离屏释放过就按当前 Comment 重建(排到本帧渲染之前, 绝不在排版中改文本树)。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_contentReleased) ScheduleRebuild();
    }

    /// <summary>是否已排了一次重建(合并多次 Comment/尺寸变化, 避免重复清建)。</summary>
    private bool _rebuildScheduled;

    /// <summary>
    /// 把一次 <see cref="Rebuild"/> 排到 <see cref="System.Windows.Threading.DispatcherPriority.DataBind"/>。
    ///
    /// ★ DataBind 优先级**高于 Render**: 会赶在下一帧渲染之前把文档改好, 因此既不会出现
    ///   "内容晚一帧才出来", 又保证**绝不在 PTS 正在排版/渲染时改文本树**(#155 崩溃根因)。
    /// ★ 只排一次: 连续绑定/表情表补全会触发多次, 合并成一趟重建。
    /// </summary>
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
        _hasTimestamps = false;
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
    {
        // 已加载的控件若在绑定/属性变化时**同步**重建, 可能正好撞进 WPF 的排版/渲染过程,
        // 命中 PTS 的 "Line length is out of sync" FailFast(#155)。已加载时排到渲染前的一帧;
        // 还没加载(构造/首次生成容器)时立刻建, 不影响首屏高度与滚动位置。
        var self = (CommentText)d;
        if (self.IsLoaded) self.ScheduleRebuild();
        else self.Rebuild();
    }

    private void Rebuild()
    {
        // 数据变了 / 恢复内容时都算"已加载": 之后可以被再次离屏释放
        _contentReleased = false;
        // 这一份文档有没有时间点, 由下面的分段决定(见 _hasTimestamps 的说明)
        _hasTimestamps = false;

        // ★ PagePadding 由文档视图固定为 5,0,5,0(见 DocumentPagePadding); 这里不再用
        //   负边距之类的技巧去"抢"回那 5px —— Block.Margin 不接受负值, 而任何在排版中
        //   改宽度的做法都会重新触发 #155 的 FailFast。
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
        // ★ 空降时间点(2026-12-12)同理: 先看有没有冒号, 没有就完全跳过。
        var hasTimestamps = ShowTimestamps && TimestampParser.MightContainTimestamp(text);

        // 最常见的情况: 既没有表情、没有 @、也没有链接/时间点 ⇒ 整段一次加完
        if (!hasEmotes && !hasMentions && !hasLinks && !hasTimestamps)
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
                        AppendPlainSegment(p, segText, emotes, hasEmotes, item);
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

                AppendPlainSegment(p, segText, emotes, hasEmotes, item);
            }
        }
    }

    /// <summary>
    /// 写入一段**普通正文**: 先把「空降时间点」切成可点击文字, 剩下的文字再走表情切分。
    ///
    /// ★ 顺序必须是 时间点 → 表情: 表情短代码 <c>[xx]</c> 里不会出现合法时间点格式,
    ///   反过来 "03:45" 里也不可能出现短代码, 两条互不干扰, 但时间点先切能省掉
    ///   对时间点段的表情扫描。
    /// ★ 关闭 <see cref="ShowTimestamps"/> 时完全走旧路径(不扫、不建链接)。
    /// </summary>
    private void AppendPlainSegment(Paragraph p, string text,
        IReadOnlyDictionary<string, CommentEmote> emotes, bool hasEmotes, CommentItem? item)
    {
        if (!ShowTimestamps || !TimestampParser.MightContainTimestamp(text))
        {
            AppendTextWithEmotes(this, p, text, emotes, hasEmotes, item);
            return;
        }

        foreach (var segment in TimestampParser.Split(text))
        {
            if (segment.Milliseconds is { } milliseconds)
            {
                p.Inlines.Add(BuildTimestampRun(segment.Text, milliseconds));
                _hasTimestamps = true;
            }
            else
                AppendTextWithEmotes(this, p, segment.Text, emotes, hasEmotes, item);
        }
    }

    /// <summary>
    /// 把 "03:45" 做成**可点击的普通 Run**(不是 Hyperlink), 点击冒泡给宿主
    /// (播放器窗口 / 评论卡片窗)。
    ///
    /// ★★★ 为什么不用 Hyperlink(2026-12-12 用户实测"点一次之后点哪都跳转"):
    ///   只读 RichTextBox 里, Hyperlink 的按下会被文本框捕获, 而松开不一定送到链接;
    ///   一旦捕获留在链接上, Win32 的进程级捕获会把**之后所有点击**都重定向回它
    ///   ⇒ 表现为"点过一次时间点, 之后随便点哪都在跳"。项目里的网页链接同样踩过
    ///   (见 RichTextBuilder.CreateLink 的长注释), 那边靠延时释放捕获兜住。
    ///   时间点是我们自己的 UI 元素, 没必要跟这条链路缠斗: 改成普通 Run + 在
    ///   **宿主 RichTextBox 自己身上**判定"按下的位置是不是时间点", 完全不依赖
    ///   Hyperlink 的内建点击与捕获。
    /// </summary>
    private Run BuildTimestampRun(string text, long milliseconds)
    {
        var run = new Run(text)
        {
            Cursor = Cursors.Hand,
            TextDecorations = TextDecorations.Underline,
            ToolTip = $"跳转到 {TimestampParser.Format(milliseconds)}",
        };
        // 颜色走主题强调色(与链接一致); 显式传 TimestampForeground 时以它为准。
        if (TimestampForeground != null) run.Foreground = TimestampForeground;
        else run.SetResourceReference(TextElement.ForegroundProperty, RichTextBuilder.LinkBrushKey);
        SetTimestampMilliseconds(run, milliseconds);
        return run;
    }

    /// <summary>
    /// 时间点标记(毫秒, -1 = 不是时间点)。
    /// ★ 挂在 Run 上而不是维护一份"Run → 毫秒"的字典: 文档每次重建都会换一批 Run,
    ///   字典要跟着清、还容易漏; 挂在元素上生命周期天然一致。
    /// </summary>
    public static readonly DependencyProperty TimestampMillisecondsProperty =
        DependencyProperty.RegisterAttached("TimestampMilliseconds", typeof(long), typeof(CommentText),
            new PropertyMetadata(-1L));

    public static long GetTimestampMilliseconds(DependencyObject element)
        => (long)element.GetValue(TimestampMillisecondsProperty);

    public static void SetTimestampMilliseconds(DependencyObject element, long value)
        => element.SetValue(TimestampMillisecondsProperty, value);

    /// <summary>这个元素(或它的祖先 Run)是不是评论里的空降时间点 —— 楼中楼预览框据此让路。</summary>
    public static bool IsTimestampElement(DependencyObject? element)
        => VisualTreeUtil.FindAncestor<Run>(element, r => GetTimestampMilliseconds(r) >= 0) != null;

    /// <summary>"按下 → 松开"位移超过它就算拖选, 不当点击(与楼中楼预览框同一阈值)。</summary>
    private const double TimestampClickTolerance = 4;

    /// <summary>按下时命中的时间点(没命中为 null)。松开时靠它判断"同一次点击"。</summary>
    private Run? _timestampPressRun;

    /// <summary>
    /// 当前文档里有没有时间点(没时间点就不做文本命中测试 —— 绝大多数评论都没有,
    /// 点击时白跑一次 GetPositionFromPoint 不值得)。
    /// </summary>
    private bool _hasTimestamps;

    /// <summary>按下时命中的时间点毫秒。</summary>
    private long _timestampPressMs;

    /// <summary>按下的位置(相对本控件)。</summary>
    private Point _timestampPressPoint;

    private void OnTimestampMouseDown(object sender, MouseButtonEventArgs e)
    {
        _timestampPressRun = null;
        if (e.ChangedButton != MouseButton.Left || !ShowTimestamps || !_hasTimestamps) return;

        var run = TimestampRunAt(e.GetPosition(this));
        if (run == null) return;
        _timestampPressRun = run;
        _timestampPressMs = GetTimestampMilliseconds(run);
        _timestampPressPoint = e.GetPosition(this);
    }

    private void OnTimestampMouseUp(object sender, MouseButtonEventArgs e)
    {
        var run = _timestampPressRun;
        _timestampPressRun = null;
        if (run == null || e.ChangedButton != MouseButton.Left) return;

        var up = e.GetPosition(this);
        // 拖选(移开再松手 / 正文里已有选中内容)不算点击 —— 与楼中楼预览框同一条判据。
        if (Math.Abs(up.X - _timestampPressPoint.X) > TimestampClickTolerance
            || Math.Abs(up.Y - _timestampPressPoint.Y) > TimestampClickTolerance) return;
        if (!ReferenceEquals(TimestampRunAt(up), run)) return;
        if (!Selection.IsEmpty) return;

        // ★ 不设 e.Handled: 让只读 RichTextBox 自己把这次 Up 走完(它要在 Up 里释放鼠标捕获),
        //   吞掉反而可能把捕获留在文本框身上 —— 那正是"点一次之后点哪都跳"的根源之一。
        RaiseEvent(new TimestampJumpEventArgs(TimestampJumpEvent, this, _timestampPressMs, run.Text));
        ReleaseCaptureAfterClick();
    }

    /// <summary>
    /// 这一次点击已经判定完, 排到输入处理之后再兜一次鼠标捕获。
    /// ★ 只读 RichTextBox 在按下时会 CaptureMouse, 正常由它自己在 Up 里释放;
    ///   这里多一道"如果捕获还挂在正文/文本框上就收掉", 防的是历史坑:
    ///   捕获留在文本框上会让**之后所有点击**都被重定向给它
    ///   (网页链接那边表现为连环弹窗, 时间点这边就是"点哪都跳转")。
    /// </summary>
    private void ReleaseCaptureAfterClick()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            try
            {
                if (Mouse.Captured is not DependencyObject d) return;
                if (ReferenceEquals(d, this) || VisualTreeUtil.FindAncestor<CommentText>(d) == this)
                    Mouse.Capture(null);
            }
            catch
            {
                // 释放失败不影响功能, 下一次点击会重新判定
            }
        }));
    }

    /// <summary>取这个位置下面的时间点 Run; 不在时间点上返回 null。</summary>
    private Run? TimestampRunAt(Point pointInControl)
    {
        if (!ShowTimestamps || !_hasTimestamps) return null;
        // GetPositionFromPoint 在文字之外返回 null; 命中文字时 Parent 才是 Run
        // (行首/行尾的边界位置可能落在 Paragraph 上, 那不算命中, 可接受)。
        if (GetPositionFromPoint(pointInControl, snapToText: true)?.Parent is not Run run) return null;
        return GetTimestampMilliseconds(run) >= 0 ? run : null;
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

/// <summary>
/// 「点了评论正文里的空降时间点」(2026-12-12)。
/// ★ 带毫秒与原始文字: 播放器只需要毫秒, 原始文字留给"跳转失败/超出时长"之类的提示文案。
/// </summary>
public sealed class TimestampJumpEventArgs : RoutedEventArgs
{
    public long Milliseconds { get; }

    public string Text { get; }

    public TimestampJumpEventArgs(RoutedEvent routedEvent, object source, long milliseconds, string text)
        : base(routedEvent, source)
    {
        Milliseconds = milliseconds;
        Text = text ?? "";
    }
}
