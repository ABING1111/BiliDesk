using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 私信左栏会话行的骨架占位(与 MessagesPage 的会话行同构)。
/// 纯展示, 显隐与动效在 <see cref="SkeletonHost"/>。
/// </summary>
public partial class SkeletonMessageSessionRow : UserControl
{
    public SkeletonMessageSessionRow() => InitializeComponent();
}
