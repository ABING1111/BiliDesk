using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 横封面视频卡的骨架占位(与 <see cref="VideoCard"/> 同构)。
///
/// ★ 纯展示: 没有状态、没有事件、不参与命中测试。所有行为(显隐、动效、占位数量)
///   都在外层的 <see cref="SkeletonHost"/> 里, 本控件只负责"长成一张卡的样子"。
/// </summary>
public partial class SkeletonVideoCard : UserControl
{
    public SkeletonVideoCard() => InitializeComponent();
}
