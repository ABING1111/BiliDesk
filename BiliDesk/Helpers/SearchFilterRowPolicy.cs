using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 搜索页左上角「类别胶囊 + 排序圆」与居中搜索卡的横向避让规则(纯函数)。
///
/// ★ 起因(2026-12-10, 用户报"搜索栏展开有概率会被左侧筛选图案遮挡"):
///   搜索卡收起态宽 440、展开态宽 520, 居中布局会让它的左缘在展开时**左移 40px**。
///   旧的避让判断只看"当前"左缘, 收起态算得下就保持类别胶囊可见 —— 等用户聚焦、
///   搜索卡一展开, 排序圆(或类别胶囊)就压到搜索框左缘上。窗口宽度刚好落在
///   「收起放得下、展开放不下」的 40px 区间时必现, 所以看起来"有概率"。
///
/// 这里把几何规则单独抽出来, 让 <see cref="Views.Pages.SearchPage"/> 在**展开前**
/// 就能用展开态的目标宽度预判, 同时给单测一个不依赖 WPF 的判据。
/// </summary>
public static class SearchFilterRowPolicy
{
    /// <summary>筛选行距离页面左缘的固定左外边距(见 SearchPage.xaml 那层 Grid 的 Margin)。</summary>
    public const double LeftMargin = 36;

    /// <summary>类别胶囊与排序圆之间的间隙(见 SearchPage.xaml, 写在胶囊右外边距上)。</summary>
    public const double CapsuleGap = 8;

    /// <summary>
    /// 没有排序圆时的容差: 原设计里类别胶囊本来就会和搜索框擦边 1~2px, 不能因此就把它收起。
    /// 有排序圆时容差为 0 —— 圆是硬边, 压住搜索框一眼就脏。
    /// </summary>
    public const double NoSortTolerance = 4;

    /// <summary>
    /// 居中搜索卡的左缘 = (页面宽 - 搜索卡宽) / 2。
    /// 页面还没布局(<paramref name="pageWidth"/> ≤ 0)时返回 <see cref="double.NaN"/>。
    /// </summary>
    public static double SearchLeft(double pageWidth, double searchWidth)
        => pageWidth > 0 && searchWidth > 0 ? (pageWidth - searchWidth) / 2 : double.NaN;

    /// <summary>
    /// 类别胶囊能不能保持可见。
    /// </summary>
    /// <param name="searchLeft">当前/目标状态下搜索卡的左缘(展开时必须是展开后的左缘)。</param>
    /// <param name="kindWidth">类别胶囊实测宽度(不含外边距)。</param>
    /// <param name="sortDiameter">排序圆直径(收起态 = 类别胶囊高度)。</param>
    /// <param name="sortVisible">排序圆当前是否可见(只在已搜过视频时出现)。</param>
    /// <param name="compact">窗口是否处于 Compact 档(整行收起)。</param>
    public static bool KindTabsFit(
        double searchLeft, double kindWidth, double sortDiameter, bool sortVisible, bool compact)
    {
        if (compact) return false;
        if (double.IsNaN(searchLeft) || kindWidth <= 0.5) return false;

        var neededRight = LeftMargin + kindWidth +
                          (sortVisible ? CapsuleGap + sortDiameter : 0);
        var tolerance = sortVisible ? 0 : NoSortTolerance;
        return neededRight <= searchLeft + tolerance;
    }
}
