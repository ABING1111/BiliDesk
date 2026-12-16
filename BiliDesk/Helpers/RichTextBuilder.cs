using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// FlowDocument 的构建小工具: 逐段写入文字(含 emoji 字体回退) + 造可点击的链接。
///
/// ★ 为什么抽出来: 评论区(<see cref="Views.Controls.CommentText"/>)、播放器简介、
///   图文动态正文(<see cref="Views.Controls.LinkText"/>)三处都要同一套排版规则,
///   各写一份的话 emoji 崩溃的修复(见 <see cref="AppendText"/>)迟早只落在其中一处。
/// </summary>
public static class RichTextBuilder
{
    /// <summary>emoji 字形专用字体(见 <see cref="AppendText"/> 里的崩溃说明)。</summary>
    private static readonly FontFamily EmojiFont = new("Segoe UI Symbol");

    /// <summary>链接的默认颜色资源键(主题换肤时 DynamicResource 会自动跟随)。</summary>
    public const string LinkBrushKey = "AccentTextBrush";

    /// <summary>
    /// 把一段文本拆成"普通文字 / emoji"两类 Run 后加进段落。
    ///
    /// ★ 2026-11-04 修"打开评论详情页卡死": WPF 的 FlowDocument 在**走字体回退**渲染
    ///   某些带变体选择符(U+FE0F)的 emoji 时会 FailFast(WindowsBase!TextParaClient.CreateLineVisual)。
    ///   实测 "🖐️" 连写 7 个、或 "👍️" 连写 8 个就必崩; 把该 Run 的 FontFamily 显式设成
    ///   **Segoe UI Symbol** 后同一段文字正常排版(20 个连写也稳)。
    ///   ★ 不用 Segoe UI Emoji: 它是彩色字体, 这台机器上的 WPF RichTextBox 渲染它时整行空白
    ///     (探针 bd-probe-emoji-render 实测); Symbol 是单色字形, 显示不如彩色 emoji 好看,
    ///     但至少能看到、也不会崩。
    ///   所以这里按 grapheme cluster 切分, 只给 emoji 那一截指定 emoji 字体,
    ///   普通文字(含数字/中英文)仍走继承来的界面字体, 观感不变。
    /// </summary>
    public static void AppendText(Paragraph p, string text,
        Brush? foreground = null, FontWeight? weight = null)
        => AppendInlines(p.Inlines, text, foreground, weight);

    /// <summary>
    /// 与 <see cref="AppendText(Paragraph,string,Brush?,FontWeight?)"/> 完全相同, 只是写到
    /// 任意的 <see cref="InlineCollection"/> 上 —— 私信气泡用的是 TextBlock(需要"宽度贴合文字"),
    /// 而 TextBlock 的 Inlines 与 Paragraph 的 Inlines 是同一个类型。
    /// ★ 抽这一层是为了让 emoji 那条崩溃修复只有**一份**: 两个重载各写一遍的话,
    ///   下次再修就只会修到其中一个。
    /// </summary>
    public static void AppendInlines(InlineCollection inlines, string text,
        Brush? foreground = null, FontWeight? weight = null)
    {
        if (text.Length == 0) return;

        // ★ 2026-12-15 修 issue #175: 组合用记号(U+3099 等)紧跟在一个字符后面时,
        //   WPF 的 PTS 会把它当合法断点 → RenderSimpleLines 的 Line length 断言 FailFast。
        //   给这类 grapheme cluster 加一个 WORD JOINER 就断不开。(见 GuardCombiningMarks)
        text = GuardCombiningMarks(text);

        // 快路径: 绝大多数评论没有 unicode emoji, 不切分、不建额外 Run, 保持原来的排版开销。
        if (!ContainsEmoji(text))
        {
            var plain = new Run(text);
            if (foreground != null) plain.Foreground = foreground;
            if (weight.HasValue) plain.FontWeight = weight.Value;
            inlines.Add(plain);
            return;
        }

        var normal = new StringBuilder();
        var emoji = new StringBuilder();

        void Flush(StringBuilder sb, bool isEmoji)
        {
            if (sb.Length == 0) return;
            var run = new Run(sb.ToString());
            if (isEmoji) run.FontFamily = EmojiFont;
            if (foreground != null) run.Foreground = foreground;
            if (weight.HasValue) run.FontWeight = weight.Value;
            inlines.Add(run);
            sb.Clear();
        }

        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var cluster = (string)e.Current;
            if (IsEmojiCluster(cluster))
            {
                Flush(normal, false);
                emoji.Append(cluster);
            }
            else
            {
                Flush(emoji, true);
                normal.Append(cluster);
            }
        }
        Flush(normal, false);
        Flush(emoji, true);
    }

    /// <summary>
    /// 把一段**普通文字**写进内联集合, 途中遇到表情短代码就换成内联图片。
    ///
    /// ★ 2026-11-28 新增: 动态正文(/图文/转发原文)的表情走这一份, 与私信气泡
    ///   (<see cref="Views.Controls.MessageText"/>)同一套切分规则 —— 短代码最长 40、
    ///   只认表情表里真实存在的那些, 表里没有的 `[xxx]` 原样当文字, 不吞用户写的方括号。
    /// ★ 表情是**自定义图片**(大会员/联动表情没有 Unicode 对应), 只能内联进文字流;
    ///   普通文字仍交给 <see cref="AppendInlines"/>, 保留 emoji 字体回退的崩溃修复。
    /// ★ 解析出来的链接段不要传进来: 地址里的 `[xx]` 是查询参数, 不是表情。
    /// </summary>
    public static void AppendTextWithEmotes(InlineCollection inlines, string text,
        IReadOnlyDictionary<string, MsgEmote>? emotes, double fontSize)
    {
        if (text.Length == 0) return;

        // 没有表情表 ⇒ 不扫、不建多余对象(动态正文多数没有表情)
        if (emotes == null || emotes.Count == 0)
        {
            AppendInlines(inlines, text);
            return;
        }

        foreach (var seg in MsgContentParser.Split(text, emotes))
        {
            if (seg.IsEmote && seg.Emote != null)
                inlines.Add(BuildEmoteInline(seg.Emote, fontSize));
            else
                AppendInlines(inlines, seg.Text);
        }
    }

    /// <summary>把一个表情做成内联图片(尺寸跟着字号走, 图片异步加载)。</summary>
    private static InlineUIContainer BuildEmoteInline(MsgEmote emote, double fontSize)
    {
        // 与私信气泡同一档比例: 小表情约为一行文字高, 大表情(游戏联动那类)再大一档
        var scale = emote.Size > 1 ? 2.4 : 1.55;
        var side = Math.Round((fontSize > 0 ? fontSize : 12.5) * scale);

        var image = new Image
        {
            Width = side,
            Height = side,
            Stretch = Stretch.Uniform,
            // 行内图片的垂直对齐: 不写会贴着基线往上顶, 看起来像错行
            VerticalAlignment = VerticalAlignment.Center,
        };

        // ★ 表情源图通常只有 20~40px, 按 40 解码就够 —— 走 CoverLoader 的量化档位,
        //   一张十几 KB。**不要**用 Cover.ImageSource(它按 512 解码, 一张表情就 1MB)。
        _ = LoadEmoteAsync(image, emote.Url);

        return new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center };
    }

    private static async Task LoadEmoteAsync(Image image, string url)
    {
        var bmp = await CoverLoader.LoadAsync(url, 40);
        if (bmp != null) image.Source = bmp;
    }

    /// <summary>
    /// 这段文本里有没有需要单独指定 emoji 字体的字符。
    /// 供调用方判断"要不要走切分路径"(评论区的快路径就是这么用的)。
    /// </summary>
    public static bool ContainsEmoji(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (IsEmojiRune(rune.Value)) return true;
        return false;
    }

    /// <summary>WORD JOINER: 零宽、不可见、禁止在其两侧断行。</summary>
    private const char WordJoiner = '\u2060';

    /// <summary>
    /// 给含**组合用记号**的 grapheme cluster 里每个组合用记号前插一个 WORD JOINER。
    ///
    /// ★★★ 2026-12-15 修 issue #175「观看特定视频出现闪退」的根因在这里:
    ///   该视频有一条楼中楼回复，正文以「回复 @゙゙哈 :…」开头 —— 昵称第一个字符是
    ///   U+3099 COMBINING KATAKANA-HIRAGANA VOICED SOUND MARK（组合用记号，Mn）。
    ///   WPF 的 PTS 把这串组合符前面当成**合法断点**，分行后重新 FormatLine 得到的
    ///   line.SafeLength 与 PTS 的 lineDesc.dcpLim - lineDesc.dcpFirst 不符 →
    ///   <c>TextParaClient.RenderSimpleLines</c> 的
    ///   <c>Invariant.Assert(line.SafeLength == lineDesc.dcpLim - lineDesc.dcpFirst,
    ///   "Line length is out of sync")</c> → Environment.FailFast（事件 1025，故障模块
    ///   WindowsBase.dll，不可 catch）→ 进程直接消失。用户看到的就是"卡加载，后闪退"。
    ///   ★ 探针实测复现条件:
    ///     · 同一段文字、同一宽度(304)下，只有内置字体栈(DouyinSans/HarmonyOS)会崩，
    ///       换成系统字体栈就不崩 —— 所以不能改成全局换字体（观感会变）。
    ///     · 去掉/替换这两个 U+3099 就不崩；把 U+3099 接到别的字后面也一样崩(@ 无关)。
    ///     · 在组合符前插 U+2060 WORD JOINER 后，同一段文字/同一字体/同一宽度 正常排版。
    ///   ★ 为什么要放在 <see cref="AppendInlines"/> 这一个总入口:
    ///     评论正文(普通段/@提及/链接文字)、楼中楼前缀、私信气泡、动态正文……
    ///     全部都会走这里，一处兜住所有文本来源。
    ///   ★ 只给**非 emoji 的 cluster** 加: emoji cluster 里的 U+FE0F/ZWJ 也是 Mn/Cf，
    ///     一旦被 WJO 切开，会让 <see cref="IsEmojiCluster"/> 的 emoji 字体回退路径失灵。
    /// </summary>
    public static string GuardCombiningMarks(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (!HasCombiningMark(text)) return text;

        var sb = new StringBuilder(text.Length + 8);
        var changed = false;
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var cluster = (string)e.Current;
            if (cluster.Length <= 1 || IsEmojiCluster(cluster))
            {
                sb.Append(cluster);
                continue;
            }
            for (var i = 0; i < cluster.Length; i++)
            {
                if (i > 0 && IsCombiningMark(cluster[i]) && cluster[i - 1] != WordJoiner)
                {
                    sb.Append(WordJoiner);
                    changed = true;
                }
                sb.Append(cluster[i]);
            }
        }
        return changed ? sb.ToString() : text;
    }

    private static bool HasCombiningMark(string text)
    {
        foreach (var ch in text)
            if (IsCombiningMark(ch)) return true;
        return false;
    }

    private static bool IsCombiningMark(char ch)
        => CharUnicodeInfo.GetUnicodeCategory(ch) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    /// <summary>
    /// 这个 grapheme cluster 是不是 emoji(需要用 emoji 字体单独渲染)。
    /// 判据放宽一点: 增补平面字符 + 变体选择符/ZWJ/键帽组合符都算 ——
    /// 漏掉一个就可能把上面的 WPF 崩溃重新引回来。
    /// </summary>
    private static bool IsEmojiCluster(string cluster)
    {
        foreach (var rune in cluster.EnumerateRunes())
            if (IsEmojiRune(rune.Value)) return true;
        return false;
    }

    private static bool IsEmojiRune(int v)
    {
        // 增补平面的 emoji 区块(1F000~1FAFF) + 变体选择符 / ZWJ / 键帽组合符.
        // ★ 不用"v > 0xFFFF"一把抓: 那会把 CJK 扩展 B 区(𠀀 这类)也塞进 emoji 字体,
        //   虽然通常能回退, 但没必要让生僻汉字走错字体。
        //
        // ★★ 2026-12-06 补齐 **BMP 里的 emoji**(此前只认增补平面 + 变体选择符):
        //   很多常用表情是 BMP 字符、且**不带 U+FE0F**(❤ ✨ ✅ ⭐ ⚡ ❗ ❌ ☀ ✊ ✌ ☺ ♦ ♥ …),
        //   旧判据把它们当普通文字塞进普通 Run, 于是又走 WPF 的自动字体回退 →
        //   重新命中 FlowDocument 的 "Line length is out of sync" FailFast(#155 的"部分评论区")。
        //   这里把各表情符号块显式纳入, 让它们和增补平面 emoji 一样直接落到 Segoe UI Symbol。
        //   (按 Unicode 的 emoji 数据块取, 不做单字符白名单 —— 白名单永远会漏。)
        return (v >= 0x1F000 && v <= 0x1FAFF)   // 增补符号与象形文字(大部分彩色 emoji)
               || (v >= 0x2600 && v <= 0x27BF)   // 杂项符号 + 装饰符号(Dingbats)
               || (v >= 0x2B00 && v <= 0x2BFF)   // 杂项符号与箭头(⭐ ⭕ ⬆ ⬇ …)
               || (v >= 0x2300 && v <= 0x23FF)   // 杂项技术符号(⌚ ⏰ ⏳ ⏩ ⏸ …)
               || (v >= 0x25A0 && v <= 0x25FF)   // 几何图形(▪ ▫ ◻ ◼ ▶ ◀ …)
               || v == 0x203C || v == 0x2049 || v == 0x2139   // ‼ ⁉ ℹ
               || v == 0x3030 || v == 0x303D || v == 0x3297 || v == 0x3299 // 〰 〽 ㊗ ㊙
               || v == 0xFE0F || v == 0xFE0E || v == 0x200D || v == 0x20E3; // 变体选择符 / ZWJ / 键帽
    }

    /// <summary>
    /// 造一个可点击的**网页链接**(Hyperlink)。
    ///
    /// ★ 不用 NavigateUri: 那会走 WPF 的 RequestNavigate, 默认交给系统浏览器 ——
    ///   用户要的是**内置浏览器**, 所以自己接 Click 走 <see cref="LinkLauncher"/>。
    /// ★ 颜色用 SetResourceReference: 主题换肤时链接色跟着强调色走, 不用逐处重设。
    /// ★ 宿主控件必须是 <c>IsDocumentEnabled = true</c> 的只读 RichTextBox, 否则点不动。
    ///
    /// ★★ 点击判定为什么这么绕(2026-11-14 探针 bd-probe-link 实测钉下来的):
    ///   ① 只读 RichTextBox 里, 鼠标按下会被**文本框**捕获 —— 松开事件到不了 Hyperlink,
    ///      真正触发的是 WPF 内建的那次 Click。所以只接 PreviewMouseLeftButtonUp 会漏。
    ///   ② 拖选文字时那次内建 Click **照样会来**。只看"Up 的位移"挡不住,
    ///      必须在 Click 里也问一次"松开点离按下点多远", 否则用户选一段话就把浏览器点开了。
    ///   ③ 在链接外松开时 Click 不会来, 按下点会残留 —— 下一次正常单击会被误判成拖选,
    ///      表现是"这个链接点了没反应"。所以宿主控件松开后延迟清一次。
    /// </summary>
    public static Hyperlink CreateLink(string displayText, string url, DependencyObject host,
        Brush? foreground = null)
        => CreateHyperlink(displayText,
            () => LinkLauncher.OpenInBrowser(url, Window.GetWindow(host)),
            host, foreground, underline: true, toolTip: url);

    /// <summary>
    /// 造一个可点击的**@提及**(Hyperlink): 点击跳对方的 UP 主主页。
    ///
    /// ★ 与网页链接共用同一套点击 / 拖选 / 捕获处理(见 <see cref="CreateHyperlink"/>),
    ///   避免"在只读 RichTextBox 里点一下却把鼠标捕获卡住"的老坑。
    /// ★ 不画下划线、用传入的强调色 —— 与 B 站网页版"@昵称只是变色"的观感一致。
    /// </summary>
    public static Hyperlink CreateMentionLink(string displayText, Action onClick,
        DependencyObject host, Brush foreground, string? toolTip = "查看 TA 的主页")
        => CreateHyperlink(displayText, onClick, host, foreground, underline: false, toolTip: toolTip);

    /// <summary>
    /// 可点击内联项的公共实现: 外观 + 去重 + 拖选判定 + 释放鼠标捕获。
    /// ★ <paramref name="onClick"/> 是真正的动作(打开链接 / 跳主页), 由两个公开方法注入;
    ///   点击判定那套绕法是**为了只读 RichTextBox** 专门踩出来的, 两条路径都要完整保留。
    /// </summary>
    private static Hyperlink CreateHyperlink(string displayText, Action onClick, DependencyObject host,
        Brush? foreground, bool underline, string? toolTip)
    {
        var link = new Hyperlink { Cursor = System.Windows.Input.Cursors.Hand };
        if (foreground != null)
            link.Foreground = foreground;
        else
            link.SetResourceReference(TextElement.ForegroundProperty, LinkBrushKey);
        link.TextDecorations = underline ? TextDecorations.Underline : null;

        // ★ 文字本身也要走 emoji 字体回退: 链接地址里虽然极少有 emoji, 但 **@提及的昵称**
        //   是真实用户名 —— B 站昵称里带 emoji 很常见。以前这里直接 new Run 绕过了
        //   AppendInlines 的 emoji 拆分, 带 emoji 的昵称会重新触发 WPF FlowDocument 的
        //   字体回退 FailFast(见 AppendText 的说明)。统一走 AppendInlines。
        AppendInlines(link.Inlines, displayText, foreground);

        // ★★ 同一次点击可能走到两条路: ① 下面自己接的 PreviewMouseLeftButtonUp;
        //   ② WPF 只读 RichTextBox 内建的 Hyperlink 点击(会再抛一次 Click)。
        //   实测: 在 RichTextBox 里, **Up 不会送到 Hyperlink**(鼠标被文本框捕获),
        //   真正触发的是 ② 那条内建 Click。所以两条路都要接, 并用时间戳去重 ——
        //   宁可少触发一次, 也不能一次点击做两遍动作。
        long lastOpenTicks = 0;
        void Open()
        {
            var now = Environment.TickCount64;
            if (now - lastOpenTicks < LinkDedupMs) return;
            lastOpenTicks = now;
            onClick();
        }

        // ★★ 拖选文字的判定必须**同时**挂在两条路上:
        //   在链接上按下 → 拖到别处 → 松开, 那是"选中这段文字", 不该触发动作。
        //   实测(探针 bd-probe-link): RichTextBox 里的 Up 只到文本框, 到不了 Hyperlink,
        //   所以只看 Up 的位移拦不住 —— 必须在内建 Click 里也问一次"松开点离按下点多远"。
        //
        // ★ 坐标一律相对**宿主控件**(RichTextBox)量: Hyperlink 是 FrameworkContentElement,
        //   对它调 Mouse.GetPosition 在 RichTextBox 里量出来的不是屏幕上的实际位移
        //   (探针实测拖了 60px 仍判成 0), 会漏判成"单击"。
        var reference = host as System.Windows.IInputElement ?? link;
        Point? down = null;
        // ★ 拖选后 WPF 仍会抛一次 Click: 用这个标记把"这一次 Click 吃掉"。
        //   不能只靠 down 是否为 null —— Click 必须能看出"刚才那一下是拖选"。
        var suppressNextClick = false;
        link.PreviewMouseLeftButtonDown += (_, e) =>
        {
            down = e.GetPosition(reference);
            suppressNextClick = false;
        };

        bool DraggedAway()
        {
            if (down is not { } d) return false;
            var now = System.Windows.Input.Mouse.GetPosition(reference);
            if (Math.Abs(now.X - d.X) > LinkClickTolerance
                || Math.Abs(now.Y - d.Y) > LinkClickTolerance)
                return true;
            // 兜底: 正文里已经有选中内容 ⇒ 用户是在选文字, 不是点链接
            return host is System.Windows.Controls.RichTextBox { Selection.IsEmpty: false };
        }

        link.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!link.IsEnabled) return;
            var dragged = DraggedAway();
            if (dragged)
            {
                // ★ 不清 down: 紧接着 WPF 还会抛一次 Click, 那一次必须也能判出"这是拖选"。
                //   清掉的话 Click 看到 down=null 就当成单击, 动作照样触发(探针实测踩过)。
                suppressNextClick = true;
                return;
            }
            down = null;
            e.Handled = true;
            Open();
        };

        // ★★ 兜底释放鼠标捕获。
        //
        //   根因(2026-11-14 探针 bd-probe-browser-click 实测):
        //     · 在只读 RichTextBox 里按下链接时, Hyperlink 会 CaptureMouse()(为了判定拖选/单击);
        //     · 而松开事件被文本框截走, **Up 到不了 Hyperlink** ⇒ 捕获永远不释放;
        //     · Win32 的鼠标捕获是**全局**的: 捕获留在 Hyperlink 上之后, 之后**所有**点击
        //       都被重定向给它 —— 包括点刚开出来的浏览器窗口、点那个窗口的关闭按钮;
        //     · 于是每点一下又开一个新内置浏览器窗口。网页没加载出来时窗口是空白的,
        //       用户会到处点, 表现得尤其明显(用户报的正是这个)。
        //   ⇒ 松开时排一次"本次输入处理完之后再释放"(见 ReleaseCaptureLater)。
        //     不能当场释放: 那会把 Hyperlink 正在进行的拖选判定打断。
        //   ★ 只挂 Up: 探针实测按下那一刻捕获还是 null(捕获发生在更晚的处理阶段),
        //     Down 里释放是空操作; Up 这一次才真正收得掉。
        link.PreviewMouseLeftButtonUp += (_, _) => ReleaseCaptureLater(link, host);

        // ★ 这条才是 RichTextBox 里真正会触发的那条(见上)。
        //   ★ 2026-12-09: 捕获释放也必须挂在这条上。只挂 PreviewMouseLeftButtonUp 时,
        //     只读 RichTextBox 会把 Up 自己吃掉(见上面 ①), 释放永远不执行 ⇒ 点 @跳主页后
        //     文本框仍握着进程级捕获, 之后点哪都被重定向回链接, 表现为"点任意位置又跳一次主页"。
        //   ★ 拖选时它也照样会来: 先看拖选标记, 再看"松开点离按下点多远";
        //     键盘触发(没有按下记录)照常放行。
        link.Click += (_, e) =>
        {
            // 无论这次 Click 是否被拖选逻辑吃掉, 都安排一次捕获清理。
            ReleaseCaptureLater(link, host);

            var suppressed = suppressNextClick;
            suppressNextClick = false;
            var dragged = DraggedAway();
            down = null;
            if (suppressed || dragged) return;
            e.Handled = true;
            Open();
        };

        // ★ 不在宿主控件上挂"松开就清"的处理器: 评论区正文每次重建都会造一批新链接,
        //   挂在宿主上的处理器没人摘, 会随滚动不断累积(内存与事件分发双输)。
        //   上面两条路已经覆盖了所有会留下残留按下点的顺序:
        //     · 在链接上松开 → Up 到了就清(或置 suppress 交给 Click 清);
        //     · 在链接外松开 → Click 不来, 但下一次在链接上按下会先重置 down。

        // 悬停时给出"这条能点"的提示(网页链接给地址, @提及给"查看主页")。
        link.ToolTip = toolTip;
        return link;
    }

    /// <summary>"按下 → 松开"位移超过它就算拖选, 不当点击(与楼中楼预览框同一个阈值)。</summary>
    private const double LinkClickTolerance = 4;

    /// <summary>
    /// 延迟释放鼠标捕获(捕获者是这条链接, 或承载它的只读 RichTextBox)。
    ///
    /// ★ 为什么要"延迟": WPF 在**自己的**鼠标处理里捕获鼠标, 我们在隧道阶段
    ///   当场释放会把它的拖选/单击判定打断。排到输入优先级之后, 等它做完再收尾。
    /// ★ 为什么必须释放: 见 <see cref="CreateLink"/> 里那段根因说明 ——
    ///   捕获留在链接/文本框上会让之后**所有**点击都被重定向回它,
    ///   网页链接表现为连环弹窗, @提及表现为"点任意位置又跳一次主页"。
    /// ★ 为什么还要看 <paramref name="host"/>: WPF 的 RichTextBox 在 MouseLeftButtonDown
    ///   时捕获的是**文本框自己**(实测/文档均如此), 只判断 <c>captured == link</c> 会永远清不掉。
    /// ★ 只在捕获确实属于这条链接/它的宿主时释放: 别的控件(滚动条拖动、弹层)不该被抢。
    /// </summary>
    private static void ReleaseCaptureLater(Hyperlink link, DependencyObject host)
    {
        var dispatcher = link.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            try
            {
                var captured = System.Windows.Input.Mouse.Captured;
                if (captured == null) return;

                if (ReferenceEquals(captured, link) || ReferenceEquals(captured, host))
                {
                    System.Windows.Input.Mouse.Capture(null);
                    return;
                }

                // 文本框内部的可视元素(FlowDocumentView 等)也可能成为捕获者:
                // 只要仍挂在这个宿主 RichTextBox 下面, 就一起收掉。
                if (captured is DependencyObject d
                    && VisualTreeUtil.FindAncestor<RichTextBox>(d) == host)
                {
                    System.Windows.Input.Mouse.Capture(null);
                }
            }
            catch
            {
                // 释放失败不影响功能(下一次点击会重新判定)
            }
        }));
    }

    /// <summary>
    /// 同一次点击的去重窗口(ms)。
    /// ★ 自己接的 Preview 与 WPF 内建的 Hyperlink 点击可能各触发一次, 这个窗口把它们并成一次。
    /// </summary>
    private const long LinkDedupMs = 400;
}
