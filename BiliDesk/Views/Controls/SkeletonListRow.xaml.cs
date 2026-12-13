using System.Windows;
using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 单行列表条目的骨架占位(评论 / 私信会话 / UP 列表 / 动态共用)。
///
/// ★ 纯展示: 显隐与动效在 <see cref="SkeletonHost"/>。
/// ★ 两个可调项做成依赖属性而不是常量, 是因为同一套版式要服务尺寸差很多的几处:
///   私信会话行左块约 40, UP 列表行约 36, 动态图集缩略图约 56。
/// </summary>
public partial class SkeletonListRow : UserControl
{
    /// <summary>左块是否画成圆(头像)而不是圆角方(封面缩略图)。</summary>
    public static readonly DependencyProperty AvatarOnlyProperty = DependencyProperty.Register(
        nameof(AvatarOnly), typeof(bool), typeof(SkeletonListRow),
        new PropertyMetadata(false, OnAvatarOnlyChanged));

    /// <summary>左块边长(DIP)。</summary>
    public static readonly DependencyProperty AvatarSizeProperty = DependencyProperty.Register(
        nameof(AvatarSize), typeof(double), typeof(SkeletonListRow),
        new PropertyMetadata(40.0));

    public SkeletonListRow() => InitializeComponent();

    public bool AvatarOnly
    {
        get => (bool)GetValue(AvatarOnlyProperty);
        set => SetValue(AvatarOnlyProperty, value);
    }

    public double AvatarSize
    {
        get => (double)GetValue(AvatarSizeProperty);
        set => SetValue(AvatarSizeProperty, value);
    }

    /// <summary>
    /// 圆形 = 圆角取边长的一半。★ 不能用 999: WPF 会把超过一半的圆角夹到一半,
    /// 看起来一样, 但设计器/探针读回来的值会是个假的巨大数字, 断言没法写。
    /// </summary>
    private static void OnAvatarOnlyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SkeletonListRow row) return;
        row.AvatarBlock.CornerRadius = (bool)e.NewValue
            ? new CornerRadius(row.AvatarSize / 2)
            : new CornerRadius(8);
    }
}
