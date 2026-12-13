using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using BiliDesk.Helpers;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 弹幕里的一段同格式文字(颜色 / 粗细 / 下划线)。
/// ★ 弹幕正文会混进"我"徽标、空降时间点这类独立着色的小段, 所以用"若干段"来描述一条弹幕,
///   而不是一个纯字符串 —— 描边必须覆盖所有段, 且各段仍按自己的颜色填充。
/// </summary>
internal readonly record struct DanmakuTextRun(
    string Text,
    Brush Foreground,
    FontWeight Weight,
    bool Underline);

/// <summary>
/// 带"墨色效果"的弹幕文字(2026-12-14 新增): 重墨 / 描边 / 45°投影。
///
/// ★★★ 为什么不用 DropShadowEffect / 多层 TextBlock 叠边:
///   · Effect: 每条弹幕独立做一次全像素合成, 几十条同屏时直接拖垮渲染 —
///     这正是 PlayerWindow.Danmaku 里那条"绝不挂 Effect"的铁律要防的;
///   · 叠 4~8 个偏移 TextBlock: 可视树与字形排版都翻几倍, 且偏移出来的边是"重影"而不是
///     真正的外圈(转角发虚、字形内部的小孔会被糊住)。
///   ⇒ 这里把文字转成 <see cref="Geometry"/>, **一次**用画笔描外圈、再填字面:
///     一次性建好几何(上屏时), 之后每帧只是移动 RenderTransform, 不再重建任何东西。
///
/// ★ 代价: 转成几何的文字不走 ClearType(见 FormattedText.BuildGeometry 的官方说明)。
///   弹幕层挂着在透明浮层窗口上, 本来也拿不到 ClearType 的子像素收益, 观感无损失。
///
/// ★ 测量/渲染用**同一套 FormattedText**: 描边几何与填充几何同源, 不会出现
///   "字面在这里、描边差半像素"的双影。字宽同时用于泳道追尾校验(见 AddDanmaku).
/// </summary>
internal sealed class DanmakuOutlinedText : FrameworkElement
{
    private static readonly Brush InkBrush = MakeFrozen(Colors.Black);

    /// <summary>45°投影的颜色: 70% 黑。再深会抢字面的注意力, 再浅在亮画面上看不见。</summary>
    private static readonly Brush ShadowBrush = MakeFrozen(Color.FromArgb(0xB4, 0, 0, 0));

    /// <summary>
    /// 描边笔的缓存。键 = 线宽 × 10 的整数, 同一字号下几十条弹幕共用一支冻结笔。
    /// ★ 只在 UI 线程读写(元素在可视树里, 由 UI 线程建/删), 不需要锁。
    /// </summary>
    private static readonly Dictionary<int, Pen> InkPens = new();

    private readonly IReadOnlyList<DanmakuTextRun> _runs;
    private readonly FontFamily _fontFamily;
    private readonly double _fontSize;
    private readonly DanmakuTextEffect _effect;

    private readonly List<RunLayout> _layouts = new(4);
    private Size _contentSize;
    private bool _layoutValid;

    /// <summary>一段文字的排版与几何(建一次, 之后只被读取)。</summary>
    private sealed class RunLayout
    {
        public FormattedText Formatted = null!;
        public Brush Foreground = Brushes.White;
        public double X;
        public Geometry? Geometry;
    }

    public DanmakuOutlinedText(
        IReadOnlyList<DanmakuTextRun> runs,
        FontFamily fontFamily,
        double fontSize,
        DanmakuTextEffect effect)
    {
        _runs = runs;
        _fontFamily = fontFamily;
        _fontSize = fontSize > 0 ? fontSize : 1;
        _effect = DanmakuTextEffects.Normalize(effect);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureLayout();
        return _contentSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        EnsureLayout();
        if (_layouts.Count == 0) return;

        var effect = DanmakuTextEffects.Normalize(_effect);

        if (effect == DanmakuTextEffect.Shadow45)
        {
            // ★ 先画影子、后画字面: 字面不透明, 重叠的那一部分被自然盖住,
            //   不会出现"影子透过空心笔画"的脏边。
            var offset = DanmakuTextEffects.ShadowOffset(effect, _fontSize);
            if (offset > 0)
            {
                dc.PushTransform(new TranslateTransform(offset, offset));
                foreach (var run in _layouts)
                    if (run.Geometry is { } geometry)
                        dc.DrawGeometry(ShadowBrush, null, geometry);
                dc.Pop();
            }
        }
        else
        {
            // ★ 描边先于填充: 画笔以轮廓为中心, 内侧那半会被随后画上去的字面盖住,
            //   露在外面的正好是 OutlineThickness 指定的厚度(所以线宽要 ×2)。
            var thickness = DanmakuTextEffects.OutlineThickness(effect, _fontSize);
            if (thickness > 0)
            {
                var pen = InkPen(thickness * 2);
                foreach (var run in _layouts)
                    if (run.Geometry is { } geometry)
                        dc.DrawGeometry(null, pen, geometry);
            }
        }

        foreach (var run in _layouts)
            if (run.Geometry is { } geometry)
                dc.DrawGeometry(run.Foreground, null, geometry);
    }

    /// <summary>
    /// 排版 + 建几何。只在上屏后第一次测量/渲染时跑一次; DPI 变化时重建。
    ///
    /// ★ 两趟: 第一趟量出各段宽度与**共同基线**, 第二趟才能把每段放在正确的坐标上 ——
    ///   不同字重("我"徽标/时间点半粗)的行高可能差一点点, 逐段各按自己的基线画会错位。
    /// </summary>
    private void EnsureLayout()
    {
        if (_layoutValid) return;

        var pixelsPerDip = 1.0;
        try { pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip; }
        catch { /* 元素还没挂进可视树时用 1.0, 上屏后的测量会拿到真实 DPI */ }
        if (pixelsPerDip <= 0 || double.IsNaN(pixelsPerDip)) pixelsPerDip = 1.0;

        _layouts.Clear();
        double width = 0, height = 0, baseline = 0;

        foreach (var run in _runs)
        {
            if (string.IsNullOrEmpty(run.Text)) continue;

            var formatted = new FormattedText(
                run.Text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(_fontFamily, FontStyles.Normal, run.Weight, FontStretches.Normal),
                _fontSize,
                run.Foreground,
                pixelsPerDip);

            if (run.Underline) formatted.SetTextDecorations(TextDecorations.Underline);

            _layouts.Add(new RunLayout
            {
                Formatted = formatted,
                Foreground = run.Foreground,
                X = width,
            });

            // ★ 带尾随空格量宽: "我 " 这个徽标的空格是排版的一部分, 不算进去会和正文贴在一起。
            width += formatted.WidthIncludingTrailingWhitespace;
            height = Math.Max(height, formatted.Height);
            baseline = Math.Max(baseline, formatted.Baseline);
        }

        foreach (var run in _layouts)
        {
            run.Geometry = run.Formatted.BuildGeometry(
                new Point(run.X, baseline - run.Formatted.Baseline));
        }

        _contentSize = new Size(width, height);
        _layoutValid = true;
    }

    /// <summary>
    /// DPI(跨屏拖动/缩放变化)变了: 字形按新 DPI 度量会得到不同的亚像素宽度,
    /// 旧几何与旧尺寸都作废, 必须重排 —— 否则拖到另一块屏后描边会与字面错开。
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _layoutValid = false;
        _layouts.Clear();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private static Pen InkPen(double width)
    {
        // 量化到 0.1px: 同一字号只建一支笔; 差异小于 0.1px 肉眼看不出。
        var key = (int)Math.Round(width * 10, MidpointRounding.AwayFromZero);
        if (InkPens.TryGetValue(key, out var cached)) return cached;

        var pen = new Pen(InkBrush, key / 10.0)
        {
            // 字形轮廓转角很多, 默认的斜接会在尖角处戳出长刺; 圆接才是"墨圈"的样子。
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        InkPens[key] = pen;
        return pen;
    }

    private static Brush MakeFrozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}