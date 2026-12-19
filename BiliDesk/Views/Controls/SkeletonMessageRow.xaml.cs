using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 私信右栏普通消息行的骨架占位(与对方气泡行同构)。
/// 纯展示, 显隐与动效在 <see cref="SkeletonHost"/>。
/// </summary>
public partial class SkeletonMessageRow : UserControl
{
    public SkeletonMessageRow() => InitializeComponent();
}
