using System;
using System.Windows;
using System.Windows.Controls;

namespace BiliDesk.Helpers;

/// <summary>
/// 把子元素的高度**按宽度与固定宽高比算出来**(2026-12-05, 播完页推荐卡用)。
///
/// ★ 为什么需要它: WPF 没有 CSS 的 <c>aspect-ratio</c>。播完页的推荐卡在
///   <see cref="System.Windows.Controls.Primitives.UniformGrid"/> 里, 每格宽度由
///   面板算出来, 卡片自己**拿不到**这个宽度去算高度 —— 写死高度会在宽屏/窄窗下
///   把封面拉扁或裁掉。
/// ★ 与卡片墙(CardWall.CoverHeight)的区别: 那套是"墙算好高度写在继承属性上",
///   要求卡片墙自己按列数算槽宽; 这里只是一个"宽度已知、高度按比例"的通用装饰器,
///   不依赖任何外层协议, 放进任何宽度受限的容器都能用。
/// ★ 只重写测量与排列, 不碰子元素的尺寸约束之外的东西: 子元素仍按 (宽, 宽/比例) 排,
///   圆角裁剪等仍由子元素自己负责。
/// </summary>
public class AspectRatioDecorator : Decorator
{
    /// <summary>宽 ÷ 高。默认 16/9(视频封面)。</summary>
    public static readonly DependencyProperty RatioProperty = DependencyProperty.Register(
        nameof(Ratio), typeof(double), typeof(AspectRatioDecorator),
        new FrameworkPropertyMetadata(16.0 / 9.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double Ratio
    {
        get => (double)GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    /// <summary>比例非法(0/负数/NaN)时退回 16/9 —— 高度 0 会让整张卡塌成一条线。</summary>
    private double SafeRatio
    {
        get
        {
            var r = Ratio;
            return double.IsNaN(r) || r <= 0.01 ? 16.0 / 9.0 : r;
        }
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child == null) return new Size();

        // 宽度不可用(父级给的是无限宽, 例如放在横向 StackPanel 里)时,
        // 退回子元素的自然宽度, 至少不会算出 0 高。
        var width = constraint.Width;
        if (double.IsInfinity(width) || double.IsNaN(width) || width <= 0)
            width = Child.DesiredSize.Width;

        var height = width / SafeRatio;
        Child.Measure(new Size(width, height));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // 排列用**最终**尺寸: UniformGrid 可能把格子拉得比测量时略宽/略窄,
        // 按 finalSize 铺满才能和相邻卡片对齐(高度差会被行高吸收, 不会留缝)。
        Child?.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
