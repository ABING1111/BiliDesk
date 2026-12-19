using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 互动消息(回复我的 / @我的 / 收到的赞)卡片的骨架占位。
/// 纯展示, 显隐与动效在 <see cref="SkeletonHost"/>。
/// </summary>
public partial class SkeletonFeedCard : UserControl
{
    public SkeletonFeedCard() => InitializeComponent();
}
