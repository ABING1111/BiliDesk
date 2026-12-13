using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 综合动态卡的骨架占位(与 <see cref="DynamicCard"/> 同构)。
/// 纯展示, 行为都在 <see cref="SkeletonHost"/>。
///
/// ★ 单独开一个控件而不是复用 <see cref="SkeletonListRow"/>: 动态卡是"卡片外壳 + 整宽 16:9 封面"
///   的高卡, 列表行是"头像 + 三条线"的扁行, 两者一屏能铺的数量差一个数量级,
///   混用会让骨架消失时高度骤变(用户报的"很割裂")。详见 XAML 里的注释。
/// ★ 改 <see cref="DynamicCard"/> 的外壳度量(MaxWidth / Padding / 圆角 / 外边距)时,
///   这里的 XAML 必须一起改 —— SkeletonResourceContractTests 有双向断言钉着。
/// </summary>
public partial class SkeletonDynamicCard : UserControl
{
    public SkeletonDynamicCard() => InitializeComponent();
}
