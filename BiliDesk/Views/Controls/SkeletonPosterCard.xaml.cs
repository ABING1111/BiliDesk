using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 竖封面海报卡的骨架占位(与 <see cref="BangumiCard"/> 同构)。
/// 纯展示, 行为都在 <see cref="SkeletonHost"/>。
/// </summary>
public partial class SkeletonPosterCard : UserControl
{
    public SkeletonPosterCard() => InitializeComponent();
}
