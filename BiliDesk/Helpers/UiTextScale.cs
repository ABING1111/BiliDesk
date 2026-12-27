using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace BiliDesk.Helpers;

/// <summary>
/// 全局「字号 / 行距」缩放。
///
/// 与 <see cref="UiScale"/>(整窗按比例放大, 字、控件、间距、图片一起变大)不同,
/// 本类只放大文字本身(字号 + 行距按同一倍率放大), 控件与间距不动, 一屏能放下的条目数几乎不变。
/// 两个设置互不干扰、可以叠加: 系统 125% + 软件缩放 110% + 字号 120% 是合法组合。
///
/// 生效机制: 运行时令牌字典 + DynamicResource。XAML 里文字字号写成
/// <c>FontSize="{DynamicResource Fs12}"</c>、行距写成 <c>LineHeight="{DynamicResource Lh12}"</c>;
/// 本类在启动与改档时改写字典里的值(基准值 × 倍率), 所有引用自动重新解析, 不遍历可视树。
/// 不用"遍历窗口逐个改 FontSize": 那是 O(可视节点数) 且会漏掉按需创建的窗口(播放器/对话框)。
/// 不用 Style Setter + Binding: WPF 禁止 <c>Setter.Value</c> 用 Binding, DynamicResource 是唯一动态来源。
/// 字典在运行时新建并挂进 MergedDictionaries 末尾(同 ThemeService 的可变笔刷字典):
/// XAML 里的 ResourceDictionary 经 Application.Resources 只拿得到合并后的值, 拿不到可写实例。
///
/// 图标字体不参与缩放: "Segoe Fluent Icons / Segoe MDL2 Assets" 按方块尺寸设计,
/// 放大字号会把图标顶出容器(20×20 的格子里塞 26px 字形), 这类元素保留字面量字号。
///
/// 五档(紧凑 90 / 标准 100 / 大 110 / 更大 120 / 超大 130), 默认 110:
/// 正文大量使用 11~12.5px, 在 125% 缩放的 1080p 屏上偏小; 110% 把 11→12.1、12→13.2、
/// 12.5→13.8, 再大就会让封面上的时长胶囊、卡片标题这类紧凑元素被顶破。
/// </summary>
public static class UiTextScale
{
    // ------------------------------------------------------------ 档位(纯逻辑, 可单测)

    /// <summary>最小倍率(百分比)。再小正文就小到看不清, 这个功能也就没意义了。</summary>
    public const int MinPercent = 85;

    /// <summary>最大倍率(百分比)。再大会出现"卡片标题被压成三行、按钮文字溢出"。</summary>
    public const int MaxPercent = 140;

    /// <summary>默认倍率(百分比)。见类注释"档位与默认值"。</summary>
    public const int DefaultPercent = 110;

    /// <summary>设置页的分段档位。文案与倍率的对应关系只在这里定义一次。</summary>
    public static readonly IReadOnlyList<(int Percent, string Label)> Presets = new[]
    {
        (90, "紧凑"),
        (100, "标准"),
        (110, "大"),
        (120, "更大"),
        (130, "超大"),
    };

    /// <summary>把任意百分比夹进合法范围。</summary>
    public static int ClampPercent(int percent) => Math.Clamp(percent, MinPercent, MaxPercent);

    /// <summary>
    /// 老配置兼容: 0 / 负数(字段缺失或手改坏)一律回落默认档, 其余夹取。
    /// 与 SettingsStore 里 <c>s.UiScalePercent &lt;= 0 ? 100 : ...</c> 同一思路。
    /// </summary>
    public static int NormalizeStored(int percent) => percent <= 0 ? DefaultPercent : ClampPercent(percent);

    /// <summary>
    /// 基准值 × 倍率。取一位小数:
    /// 11 × 1.1 = 12.100000000000001 这种二进制浮点误差会让相邻两档算出"看起来一样"的值,
    /// 取到 0.1 既够精细(WPF 支持小数 DIP), 又让比较与日志可读。
    /// </summary>
    public static double Scale(double baseValue, int percent)
    {
        var scaled = baseValue * ClampPercent(percent) / 100.0;
        return Math.Round(scaled, 1, MidpointRounding.AwayFromZero);
    }

    // ------------------------------------------------------------ 令牌键(纯逻辑, 可单测)

    /// <summary>
    /// 字号 → 令牌键。9.5 → "Fs95", 12 → "Fs12", 13.5 → "Fs135"。
    /// 键里不能有点: XAML 的 <c>{DynamicResource Fs9.5}</c> 会把点当成路径的一部分,
    /// 查不到键且不报错(静默回落属性默认值), 所以统一用整数形式。
    /// </summary>
    public static string FontKey(double size) => "Fs" + Suffix(size);

    /// <summary>
    /// 行距 → 令牌键。参数是设计基准像素值(不是字号)。
    ///
    /// Lh 令牌按"基准像素"而不是按字号命名: 项目里有一批手工调过的行高(消息列表预览 17px、
    /// 动态正文 21/22px、弹幕提示 12px…), 它们与"字号 × 1.55"算出的不是同一个值
    /// (17/12.5 = 1.36)。若按字号命名, 转换时就得把它们改写成 1.55 倍, 等于放松定好的紧行距。
    /// 按基准像素命名后, 这些值原样保留(只跟着字号倍率一起放大)。
    /// </summary>
    public static string LineHeightKey(double basePixels) => "Lh" + Suffix(basePixels);

    private static string Suffix(double size)
        => ((int)Math.Round(size * 10, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    // ------------------------------------------------------------ 行距档位

    /// <summary>行距倍率下限(百分比, 相对各令牌的基准行高)。</summary>
    public const int MinLineSpacing = 85;

    /// <summary>行距倍率上限(百分比)。再大就会出现"两行之间能塞下第三行"的观感。</summary>
    public const int MaxLineSpacing = 150;

    /// <summary>默认行距倍率(百分比) = 就用各令牌自己的基准行高。</summary>
    public const int DefaultLineSpacing = 100;

    /// <summary>设置页「行距」的分段档位。</summary>
    public static readonly IReadOnlyList<(int Percent, string Label)> LineSpacingPresets = new[]
    {
        (90, "紧凑"),
        (100, "标准"),
        (115, "宽松"),
        (130, "很宽松"),
    };

    /// <summary>把行距倍率夹进合法范围。</summary>
    public static int ClampLineSpacing(int percent) => Math.Clamp(percent, MinLineSpacing, MaxLineSpacing);

    /// <summary>老配置兼容: 0 / 负数回落默认档, 其余夹取。</summary>
    public static int NormalizeStoredLineSpacing(int percent)
        => percent <= 0 ? DefaultLineSpacing : ClampLineSpacing(percent);

    /// <summary>
    /// 行高令牌的基准值表(像素)。每一项对应一个 <c>Lh&lt;基准&gt;</c> 令牌。
    /// 每个基准都由 <see cref="DefaultLineHeightBase"/> 或 XAML 里的手工值产生;
    /// 单测 <c>UiTextScaleTests</c> 会核对"XAML 里出现的每个 Lh 键都在这里", 漏登记时
    /// 对应的 Lh 键查不到, WPF 会静默回落属性默认值(行距设置对它们无效)。
    /// </summary>
    public static readonly IReadOnlyList<double> LineHeightBases = new[]
    {
        // 15 / 26 / 28 / 43 是 9.5 / 17 / 18 / 28 号字按 1.55 算出的基准, 单测「行距基准覆盖全部设计字号」钉住。
        12.0, 14.0, 15.0, 16.0, 17.0, 18.0, 19.0, 20.0, 21.0, 22.0, 23.0, 25.0, 26.0, 28.0,
        29.0, 31.0, 34.0, 37.0, 40.0, 43.0, 47.0,
    };

    /// <summary>
    /// 按字号算"默认行距基准"(未缩放, 取整)。1.55 是中文正文的常规行高(1.5~1.6),
    /// 比 WPF 的自然行距(约 1.33)松 —— 这正是"可读性更好"的主要来源。
    /// 只用于没手工定过行高的多行文本; 定过的保留原值(见 <see cref="LineHeightBases"/>)。
    /// 取整是为了让基准落在有限的几个令牌上(否则 12.5 号字会算出一个 19.375 的键)。
    /// </summary>
    public static double DefaultLineHeightBase(double size)
        => Math.Round(size * LineHeightRatio, 0, MidpointRounding.AwayFromZero);

    /// <summary>基准行距系数(见 <see cref="DefaultLineHeightBase"/>)。</summary>
    public const double LineHeightRatio = 1.55;

    /// <summary>
    /// 多行文本的"限行高度"令牌键: <c>Mh19x2</c> = 行高基准 19px 的 2 行高度。
    ///
    /// 参数是行高基准(不是字号): 必须与同一元素上的 <c>Lh</c> 令牌用同一个基准,
    /// 否则两者会各算各的 —— 例如正文行高是 19 而限高按 12.5×1.55×2=38.8 算,
    /// 2 行实际只要 38, 限高却给 38.8, 第三行会露出半行再被裁掉。
    /// 与 Lh 键的差异: Lh 用"十分之一"的整数形式(Lh190 = 19px), 因为行高可能是小数;
    /// 限高只用在"基准 × 行数"上, 基准已取整, 所以直接用整数(Mh19x2)更短也更易读。
    ///
    /// 为什么需要它: 卡片限行写 <c>MaxHeight="44"</c> 这种绝对像素时, 字号/行距变大后
    /// "2 行"的实际高度也变大 ⇒ 44 会在第二行中间切开(见 MessagesPage.xaml 里那段注释)。
    /// </summary>
    public static string ClampHeightKey(double basePixels, int lines)
        => "Mh" + ((int)Math.Round(basePixels, MidpointRounding.AwayFromZero))
                  .ToString(CultureInfo.InvariantCulture)
           + "x" + lines.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// XAML 里用到的全部文字字号(升序)。新增字号必须同步这里 ——
    /// 否则不会给它建令牌, 那处 DynamicResource 会静默回落默认值(12)。
    /// 由单测 <c>UiTextScaleTests</c> 与全部 XAML 里出现的 Fs/Lh 键对齐, 漏加会红。
    /// </summary>
    public static readonly IReadOnlyList<double> TextSizes = new[]
    {
        9, 9.5, 10, 10.5, 11, 11.5, 12, 12.5, 13, 13.5, 14, 14.5,
        15, 16, 17, 18, 19, 20, 22, 24, 26, 28, 30,
    };

    /// <summary>正文基准字号(= 窗口继承字号, 没写 FontSize 的元素用它)。</summary>
    public const double BaseSize = 12;

    /// <summary>
    /// 正文基准字号对应的令牌键(窗口级 FontSize 绑它)。
    /// 必须用 <see cref="FontKey"/> 算, 不能手写字面量 —— 键的形式是"十分之一字号"
    /// (12 → Fs120), 手写 "Fs12" 会查不到, 而 WPF 对查不到的 DynamicResource 不报错,
    /// 只是静默回落属性默认值(表现为继承字号的文本在改档时一动不动)。
    /// </summary>
    public static string BaseKey => FontKey(BaseSize);

    /// <summary>正文行距令牌键(按 12 号字算的默认行高基准)。</summary>
    public static string BaseLineHeightKey => LineHeightKey(DefaultLineHeightBase(BaseSize));

    /// <summary>
    /// 把一个代码创建的文字元素绑到字号令牌上(等价于 XAML 里的
    /// <c>FontSize="{DynamicResource FsN}"</c>)。
    ///
    /// 为什么需要它: 项目里有一批 TextBlock / Run 是在 C# 里 new 出来的(卡片右键菜单图标、
    /// 动态图集的"更多"、Markdown 正文块、下载窗的档位行…), 它们写的是局部值
    /// `FontSize = 13`。局部值优先级最高, 既不继承窗口字号、也不受 XAML 令牌影响 ——
    /// 不显式绑令牌的话, 那批文字永远停在设计字号上。
    /// 用 SetResourceReference 而不是直接赋算出的数值: 前者在改档时会自动重新解析。
    /// 参数收 <see cref="DependencyObject"/>: <see cref="TextBlock"/> 是 FrameworkElement,
    /// <see cref="Run"/> 是 FrameworkContentElement, 两者没有公共基类(除 DependencyObject),
    /// 所以分两种走; 它们用的是同一个附加属性 <see cref="TextElement.FontSizeProperty"/>
    /// (TextBlock 只是 AddOwner, 键完全一致)。
    /// </summary>
    public static void BindFontSize(DependencyObject element, double baseSize)
    {
        var key = FontKey(baseSize);
        switch (element)
        {
            case FrameworkElement fe:
                fe.SetResourceReference(TextElement.FontSizeProperty, key);
                break;
            case FrameworkContentElement fce:
                fce.SetResourceReference(TextElement.FontSizeProperty, key);
                break;
        }
    }

    /// <summary>
    /// 给代码创建的 TextBlock 绑字号 + 行高令牌(多行文本用)。
    /// </summary>
    public static void BindFontSizeAndLineHeight(TextBlock block, double baseSize)
    {
        block.SetResourceReference(TextElement.FontSizeProperty, FontKey(baseSize));
        block.SetResourceReference(TextBlock.LineHeightProperty, LineHeightKey(DefaultLineHeightBase(baseSize)));
    }

    /// <summary>
    /// 按行数给代码创建的 TextBlock 绑限高(等价于 XAML 的 <c>MaxHeight="{DynamicResource Mh19x2}"</c>)。
    /// </summary>
    public static void BindMaxLines(TextBlock block, double baseSize, int lines)
        => block.SetResourceReference(FrameworkElement.MaxHeightProperty,
                                      ClampHeightKey(DefaultLineHeightBase(baseSize), lines));

    /// <summary>
    /// 给只读富文本框(<see cref="RichTextBox"/> 的子类)绑行距 —— 评论 / 私信 / 简介正文用。
    ///
    /// <see cref="RichTextBox"/> 没有 <c>LineHeight</c> 依赖属性(TextElement 也没有;
    /// 只有 TextBlock 与声明在 Block 上的 Paragraph 有), 所以给 CommentText 写
    /// <c>LineHeight="{DynamicResource Lh190}"</c> 编译不过, XAML 里 TextBlock 的令牌也覆盖不到
    /// 这三处正文, 行距只能设在 <see cref="FlowDocument"/> / <see cref="Paragraph"/> 上。
    ///
    /// 设在 Document 上而不是每个 Paragraph: <c>Block.LineHeight</c> 的元数据是 <c>Inherits=True</c>,
    /// 且 <c>FlowDocument.LineHeightProperty</c> 与 <c>Block.LineHeightProperty</c> 是同一个 DP
    /// (OwnerType 都是 Block), 给 Document 设一次后新建的每个 Paragraph 都自动继承。
    ///
    /// 行框一律用 <see cref="LineStackingStrategy.BlockLineHeight"/>: 见方法体内注释 ——
    /// 默认的 MaxHeight 会让选区高亮只覆盖文字自然高度, 上下行之间露出行距空隙。
    /// 压缩行距下内联表情比令牌行高更高, 实际行高再与内联图片高度取大, 防止被裁。
    /// </summary>
    /// <param name="box">只读富文本框(CommentText / MessageText / LinkText)</param>
    public static void BindRichTextLineHeight(RichTextBox box)
    {
        // 用 SetResourceReference 绑令牌而不是写算出的数值: 改行距/字号时字典一变,
        // Document 上的这个引用会自动重新解析, 不需要订阅 Changed。
        //
        // ★ 必须用 BlockLineHeight, 不能用默认的 MaxHeight:
        //   MaxHeight 下 LineHeight 只拉高"行框", 而 WPF 画选区高亮用的是文字自然高度
        //   (约 1.33 × 字号), 行框比它高出的那截(默认行距 1.55 × 字号, 约 4~5px)就是透明空隙 ——
        //   表现为评论/消息/简介拖选时第一行与第二行高亮之间断开。
        //   BlockLineHeight 让行框高度严格等于 LineHeight, 选区高亮把行距整段填满、上下行连续。
        //
        //   行距压缩(如紧凑档 85%)时行高会小于内联表情(1.55 × 字号) —— BlockLineHeight 会把
        //   行框钉死在较小的值上, 表情底部超出控件高度被裁掉。所以实际行高还要取
        //   max(令牌行高, 内联图片高度), 内联高度由各控件在重建正文时通过
        //   SetRichTextInlineHeight 传入: 这里不再直接绑 Block.LineHeight, 而是先绑到
        //   私有 RawLineHeight, 再由回调与 InlineMinHeight 取大后写入 Block.LineHeight。
        var doc = box.Document;
        doc.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        doc.SetResourceReference(RawLineHeightProperty,
                                 LineHeightKey(DefaultLineHeightBase(DesignSizeOf(box.FontSize))));
    }

    /// <summary>行距令牌解析后的原始行高(未与内联图片高度取大)。只在 Document 上挂载。</summary>
    private static readonly DependencyProperty RawLineHeightProperty =
        DependencyProperty.RegisterAttached("RawLineHeight", typeof(double), typeof(UiTextScale),
            new PropertyMetadata(double.NaN, OnRichTextLineHeightInputChanged));

    /// <summary>正文里最高内联元素(表情图片)的高度; 没有内联图片时为 0。</summary>
    private static readonly DependencyProperty InlineMinHeightProperty =
        DependencyProperty.RegisterAttached("InlineMinHeight", typeof(double), typeof(UiTextScale),
            new PropertyMetadata(0.0, OnRichTextLineHeightInputChanged));

    private static void OnRichTextLineHeightInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FlowDocument doc) return;
        var raw = (double)doc.GetValue(RawLineHeightProperty);
        var inline = (double)doc.GetValue(InlineMinHeightProperty);
        double effective;
        if (double.IsNaN(raw))
            effective = inline > 0 ? inline : double.NaN;   // 令牌还没解析出来时退回自然行高
        else if (double.IsNaN(inline) || inline <= 0)
            effective = raw;
        else
            effective = Math.Max(raw, inline);
        doc.SetValue(Block.LineHeightProperty, effective);
    }

    /// <summary>
    /// 把正文里最高的内联元素高度告诉排版: BlockLineHeight 下实际 LineHeight 取
    /// max(行距令牌, 这个值), 避免内联表情图片被行框裁掉(见 BindRichTextLineHeight)。
    /// </summary>
    public static void SetRichTextInlineHeight(RichTextBox box, double inlineHeight)
    {
        if (double.IsNaN(inlineHeight) || inlineHeight < 0) inlineHeight = 0;
        box.Document.SetValue(InlineMinHeightProperty, inlineHeight);
    }

    /// <summary>量出文档里所有内联 UI 元素(表情图片)的最大高度, 供 SetRichTextInlineHeight 使用。</summary>
    public static double MeasureInlineHeight(FlowDocument document)
    {
        double max = 0;
        foreach (var block in document.Blocks)
            if (block is Paragraph p)
                max = Math.Max(max, MeasureInlineHeight(p.Inlines));
        return max;
    }

    private static double MeasureInlineHeight(InlineCollection inlines)
    {
        double max = 0;
        foreach (var inline in inlines)
        {
            if (inline is InlineUIContainer container && container.Child is FrameworkElement fe)
            {
                // Image 在 BuildEmote 里显式写了 Width/Height; Border 之类自动高度的
                // (UP 标)还没排版时 Height 是 NaN, 忽略即可 —— 它本来就比正文行高矮。
                double h = 0;
                if (!double.IsNaN(fe.Height) && fe.Height > 0) h = fe.Height;
                else if (!double.IsNaN(fe.MinHeight) && fe.MinHeight > 0) h = fe.MinHeight;
                if (h > max) max = h;
            }
            else if (inline is Span span)
            {
                var inner = MeasureInlineHeight(span.Inlines);
                if (inner > max) max = inner;
            }
        }
        return max;
    }

    /// <summary>
    /// 从控件当前渲染字号反推它的设计字号(即 XAML 里那个 Fs 令牌的基准值)。
    ///
    /// 为什么不能直接用 <c>box.FontSize</c> 当设计字号:
    /// FontSize 是已经乘过倍率的值。默认 110% 档下, XAML 写 <c>Fs140</c> 的控件
    /// FontSize 实际是 15.4。若拿 15.4 去算行高基准, 得到 <c>DefaultLineHeightBase(15.4)=24</c>,
    /// 键是 <c>Lh240</c> —— 而真正该用的是 <c>Lh220</c>(14 × 1.55 = 21.7 → 22)。
    /// 查不到的键 WPF 不报错, 只是静默回落默认行距, 表现又是"行距设置没反应"。
    ///
    /// 反推方式: 在 <see cref="TextSizes"/> 里找"按当前倍率缩放后等于 FontSize"的那一项。
    /// 用同一个 Scale 函数比对, 所以取整误差天然一致(14 → 15.4 在 110% 下能精确命中)。
    /// 找不到就按 <see cref="Percent"/> 除回去再取最近的档 —— 字体/主题把字号顶掉时兜底。
    /// </summary>
    public static double DesignSizeOf(double renderedFontSize)
    {
        if (renderedFontSize <= 0) return BaseSize;

        // ① 精确命中: 最常见的情况(XAML 里的字号都来自 TextSizes)
        foreach (var size in TextSizes)
            if (Math.Abs(Scale(size, Percent) - renderedFontSize) < 0.05) return size;

        // ② 兜底: 按倍率除回去, 再吸附到最近的登记档位(避免算出没登记的键)
        var raw = renderedFontSize * 100.0 / ClampPercent(Percent);
        var best = BaseSize;
        var bestDiff = double.MaxValue;
        foreach (var size in TextSizes)
        {
            var diff = Math.Abs(size - raw);
            if (diff >= bestDiff) continue;
            bestDiff = diff;
            best = size;
        }
        return best;
    }

    // ------------------------------------------------------------ 运行时字典

    /// <summary>
    /// 令牌字典在应用资源里的内部标识。
    /// 它不是给 XAML 用的 x:Key, 而是本类在 <c>Application.Resources</c> 里
    /// 给自己那本字典留的一个定位标记(见 <see cref="EnsureInitialized"/>)。
    /// </summary>
    private const string DictionaryKey = "__BiliDeskFontSizeTokens";

    private static ResourceDictionary? _dict;

    /// <summary>当前生效字号倍率(百分比)。</summary>
    public static int Percent { get; private set; } = DefaultPercent;

    /// <summary>当前生效行距倍率(百分比)。</summary>
    public static int LineSpacingPercent { get; private set; } = DefaultLineSpacing;

    /// <summary>字号是否处于默认档(设置页「恢复默认」按钮据此置灰)。</summary>
    public static bool IsDefault => Percent == DefaultPercent;

    /// <summary>行距是否处于默认档。</summary>
    public static bool IsDefaultLineSpacing => LineSpacingPercent == DefaultLineSpacing;

    /// <summary>
    /// 倍率变化。字典改值本身已经会自动通知所有 DynamicResource, 这个事件只给
    /// "需要重算的东西"用(<see cref="Views.Controls.TextClamp"/> 的限行高度、
    /// 设置页的说明文字)。
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// 保证令牌字典已经建好并挂上。幂等, 可以在任何时机反复调。
    ///
    /// 调用点(三处, 都是"必须有令牌才能解析"的边界):
    /// ① <see cref="Services.SettingsStore.Load"/> 末尾 —— 启动时按配置落定;
    /// ② <see cref="Views.FluentWindow"/> 构造函数 —— 兜住测试宿主
    /// (它们 <c>new App()</c> 但不跑完整启动流程, 没有 Load);
    /// ③ <see cref="SetPercent"/> 自己。
    /// 没有它时 DynamicResource 会静默回落默认值, 表现是"字号设置不起作用"。
    /// </summary>
    public static void EnsureInitialized()
    {
        if (_dict != null) return;
        var app = Application.Current;
        if (app == null) return;

        var dict = new ResourceDictionary();
        app.Resources.MergedDictionaries.Add(dict);
        // 留一个标记, 便于诊断/单测确认"确实挂上了"(值就是它自己)。
        app.Resources[DictionaryKey] = dict;
        _dict = dict;
        Fill();
    }

    /// <summary>
    /// 按百分比落定所有令牌。由 SettingsStore 在 Load 末尾与 SetUiTextScalePercent 里调用 ——
    /// 与 UiScale/UiFont/WheelScroll 是同一类"配置驱动的静态值"。
    /// </summary>
    public static void SetPercent(int percent)
    {
        EnsureInitialized();
        var v = ClampPercent(percent);
        var changed = v != Percent;
        Percent = v;
        Fill();
        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// 设置行距倍率并重算全部行距令牌。与 <see cref="SetPercent"/> 同一套路。
    /// 字号与行距是两个独立设置(可能只想让字大、不想更松), 但共用同一本字典。
    /// </summary>
    public static void SetLineSpacing(int percent)
    {
        EnsureInitialized();
        var v = ClampLineSpacing(percent);
        var changed = v != LineSpacingPercent;
        LineSpacingPercent = v;
        Fill();
        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// 把当前设置全量写进令牌字典。约 118 个 Double, 开销可忽略 ——
    /// 换来的是"任何时刻字典内容都等于当前设置", 不存在增量更新的漏项。
    ///
    /// 三类令牌:
    ///   ① <c>FsN</c>  = 字号 N × 字号倍率;
    ///   ② <c>LhN</c>  = 基准行高 N × 字号倍率 × 行距倍率;
    ///   ③ <c>MhNxK</c> = 某字号 K 行的限高(= 该字号行高 × K + 半像素余量)。
    ///
    /// ② 也要乘字号倍率: 行高是绝对像素, 只放松行距而不跟着字号放大, 结果就是"字变大了、
    /// 行距没变 ⇒ 行与行贴在一起", 正好与可读性的目标相反。
    /// ② 的基准值来自 <see cref="LineHeightBases"/>, 是设计时定好的那批紧行高,
    /// 不是"字号 × 系数"重算出来的(理由见该字段的注释)。
    ///
    /// 两处性能优化:
    /// ① <c>BeginInit/EndInit</c> 包住整批写入。逐键写时每写一个键 WPF 都要通知全可视树
    /// 重新解析该键的 DynamicResource(118 键 × 一次树遍历); EndInit 时一次性提交。
    /// ② 值没变就跳过(判断必须在 BeginInit 期间读旧值): 改行距时字号键不变,
    /// 改字号时 Mh 键全变, 只写真正变了的键。
    /// 不能只做 ② 不做 ①: 首次填充时所有键都是新的(全部要写), 那时只有 BeginInit 能救。
    /// </summary>
    private static void Fill()
    {
        var dict = _dict;
        if (dict == null) return;

        var spacing = ClampLineSpacing(LineSpacingPercent) / 100.0;

        // BeginInit/EndInit: 批量提交, 避免每个键各触发一次全树重新解析(见上方注释 ①)。
        dict.BeginInit();
        try
        {
            // ① 字号
            foreach (var size in TextSizes)
                Put(dict, FontKey(size), Scale(size, Percent));

            // ② 行高(基准像素 × 字号倍率 × 行距倍率)
            foreach (var basePx in LineHeightBases)
                Put(dict, LineHeightKey(basePx), Scale(basePx * spacing, Percent));

            // ③ 限行高度: 与 ② 同一个基准, 乘行数。
            foreach (var basePx in LineHeightBases)
            {
                var lineHeight = Scale(basePx * spacing, Percent);
                for (var lines = 1; lines <= 6; lines++)
                {
                    // 多给 0.5 的余量: 行高是理论值, 实际行框会因字体度量多出零点几像素,
                    // 不留余量时最后一行可能被切掉一像素(看起来像"半个字")。
                    Put(dict, ClampHeightKey(basePx, lines),
                        Math.Round(lineHeight * lines + 0.5, 1, MidpointRounding.AwayFromZero));
                }
            }
        }
        finally
        {
            dict.EndInit();
        }
    }

    /// <summary>
    /// 写入一个令牌, 值没变就跳过(见 <see cref="Fill"/> 的注释 ②)。
    /// 比较用容差而不是 <c>==</c>: 两处都经过 <see cref="Scale"/> 取一位小数,
    /// 理论上相等, 但浮点字面量比较不该赌这一点。
    /// 只在 BeginInit 期间调用 —— 那里的读取是"已提交的旧值", 正是要比较的对象。
    /// </summary>
    private static void Put(ResourceDictionary dict, string key, double value)
    {
        if (dict[key] is double old && Math.Abs(old - value) < 0.0005) return;
        dict[key] = value;
    }
}
