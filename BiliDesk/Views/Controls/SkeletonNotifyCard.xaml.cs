using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 官方通知卡片(msg_type=10)的骨架占位(与 MessagesPage 的 PeerNotify 同构)。
/// 纯展示, 显隐与动效在 <see cref="SkeletonHost"/>。
/// </summary>
public partial class SkeletonNotifyCard : UserControl
{
    public SkeletonNotifyCard() => InitializeComponent();
}
