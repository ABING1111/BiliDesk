using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 搜索页左上角「搜索分类 + 排序圆」这一行与居中搜索卡的横向避让规则(纯函数)。
///
/// ★ 起因(2026-12-10, 用户报"搜索栏展开有概率会被左侧筛选图案遮挡"):
///   搜索卡收起态宽 440、展开态宽 520, 居中布局会让它的左缘在展开时**左移 40px**。
///   旧的避让判断只看"当前"左缘, 收起态算得下就保持类别胶囊可见 —— 等用户聚焦、
///   搜索卡一展开, 排序圆(或类别胶囊)就压到搜索框左缘上。窗口宽度刚好落在
///   「收起放得下、展开放不下」的 40px 区间时必现, 所以看起来"有概率"。
///
/// ★★ 2026-12-13 用户要求"搜索页位置不够时, 把搜索分类也做成一个按钮而不是直接隐藏,
///   点击后展开; 展开位置不够就隐藏搜索框"。所以这里的判据从"显不显示"改成了
///   **"摊开成整条胶囊"还是"收成一颗圆钮"** —— 分类这一行永远不会整个消失:
///
///     ① 整条胶囊 + 排序圆都放得下 ⇒ 摊开(<see cref="FullCapsuleFits"/> = true);
///     ② 放不下 ⇒ 分类收成一颗与排序圆等高的圆钮(<see cref="RowMode.Compact"/>),
///        点开才长成整条胶囊;
///     ③ 圆钮 + 排序圆在最窄窗口里也可能挤 ⇒ 这时把**排序圆**让掉(排序只在视频类别下
///        有意义, 优先级低于分类), 分类圆钮仍然常驻;
///     ④ 圆钮点开后的宽度由宿主页面拿 <see cref="RowRight"/> 预判, 压到搜索框就把
///        搜索框整个藏起来(用户定的规则)。
///
/// 这里把几何规则单独抽出来, 让 <see cref="Views.Pages.SearchPage"/> 在**展开前**就能用
/// 目标宽度预判, 同时给单测一个不依赖 WPF 的判据。
/// </summary>
public static class SearchFilterRowPolicy
{
    /// <summary>筛选行距离页面左缘的固定左外边距(见 SearchPage.xaml 那层 Grid 的 Margin)。</summary>
    public const double LeftMargin = 36;

    /// <summary>搜索分类与排序圆之间的间隙(见 SearchPage.xaml, 写在分类胶囊的右外边距上)。</summary>
    public const double CapsuleGap = 8;

    /// <summary>
    /// 没有排序圆时的容差: 原设计里分类胶囊本来就会和搜索框擦边 1~2px, 不能因此就把它收起。
    /// 有排序圆时容差为 0 —— 圆是硬边, 压住搜索框一眼就脏。
    /// </summary>
    public const double NoSortTolerance = 4;

    /// <summary>搜索分类这一行当前的形态。</summary>
    public enum RowMode
    {
        /// <summary>整条胶囊摊开, 五枚类别 tab 直接可点。</summary>
        Full,

        /// <summary>收成一颗圆钮(与排序圆等高), 点击后展开成整条胶囊。</summary>
        Compact,
    }

    /// <summary>
    /// 居中搜索卡的左缘 = (页面宽 - 搜索卡宽) / 2。
    /// 页面还没布局(<paramref name="pageWidth"/> ≤ 0)时返回 <see cref="double.NaN"/>。
    /// </summary>
    public static double SearchLeft(double pageWidth, double searchWidth)
        => pageWidth > 0 && searchWidth > 0 ? (pageWidth - searchWidth) / 2 : double.NaN;

    /// <summary>
    /// 整条分类胶囊(五枚 tab 常驻)放不放得下。
    /// </summary>
    /// <param name="searchLeft">当前/目标状态下搜索卡的左缘(展开时必须是展开后的左缘)。</param>
    /// <param name="kindWidth">整条胶囊实测宽度(不含外边距)。</param>
    /// <param name="sortDiameter">排序圆直径(收起态 = 分类胶囊高度)。</param>
    /// <param name="sortVisible">排序圆是否要显示(只在已搜过视频时出现)。</param>
    public static bool FullCapsuleFits(
        double searchLeft, double kindWidth, double sortDiameter, bool sortVisible)
    {
        if (double.IsNaN(searchLeft) || kindWidth <= 0.5) return false;

        var neededRight = LeftMargin + kindWidth +
                          (sortVisible ? CapsuleGap + sortDiameter : 0);
        var tolerance = sortVisible ? 0 : NoSortTolerance;
        return neededRight <= searchLeft + tolerance;
    }

    /// <summary>
    /// 收成圆钮时, 排序圆还放不放得下。零容差: 两颗圆都是硬边, 挤在一起一眼就脏。
    /// ★ 排序圆让位的前提是**分类圆钮不许再让** —— 用户 2026-12-13 明确要求分类不能直接消失。
    /// ★ 这里**不能**沿用 <see cref="NoSortTolerance"/>: 两颗圆都是硬边, 探针实测哪怕只差 0.5 DIP
    ///   在截图里也看得出来。分类胶囊那 4px 是"老设计一直擦边"的历史妥协, 圆没有这个包袱 ——
    ///   差一点就让排序圆让位(它收起后整行只剩分类圆, 干净)。
    /// ★ 只在**最小窗口**(约 840)里会走到"让位"这一支: 那里搜索卡展开后左缘 130, 而两颗圆
    ///   (36 + 46.15 + 8 + 46.15 = 136.3)确实排不下。分类圆钮常驻、排序让位 —— 与用户
    ///   2026-12-13 的优先级一致(分类必须有入口, 排序是次要的)。
    /// </summary>
    /// <param name="searchLeft">搜索卡左缘(展开态用展开后的左缘)。</param>
    /// <param name="circleDiameter">分类圆钮直径(= 胶囊高度)。</param>
    /// <param name="sortDiameter">排序圆直径。</param>
    public static bool SortFits(
        double searchLeft, double circleDiameter, double sortDiameter)
    {
        if (double.IsNaN(searchLeft) || circleDiameter <= 0.5) return false;
        return LeftMargin + circleDiameter + CapsuleGap + sortDiameter <= searchLeft;
    }

    /// <summary>
    /// 这一行的右缘(x 坐标) = 左外边距 + 分类胶囊宽 + (排序圆可见 ? 间隙 + 直径 : 0)。
    /// 宿主用它预判"点开分类圆钮 / 展开排序胶囊之后会不会压到搜索框"。
    /// </summary>
    public static double RowRight(double capsuleWidth, double sortDiameter, bool sortVisible)
        => LeftMargin + capsuleWidth + (sortVisible ? CapsuleGap + sortDiameter : 0);

    /// <summary>
    /// 按几何结论给出这一行该用什么形态。
    /// </summary>
    public static RowMode ModeFor(
        double searchLeft, double kindWidth, double sortDiameter, bool sortVisible)
        => FullCapsuleFits(searchLeft, kindWidth, sortDiameter, sortVisible)
            ? RowMode.Full
            : RowMode.Compact;
}
