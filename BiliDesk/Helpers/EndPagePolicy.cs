using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 播完页「相关推荐」网格的**纯换算逻辑**(不依赖 WPF, 可直接单测)。
///
/// ★ 为什么单独抽出来(与 <see cref="CardWall.ColumnsFor"/> 同款拆法):
///   "视频区多宽 → 几列 → 展示几条"一旦算错, 表现是"窄窗里卡片被压扁"或
///   "只有 3 条推荐却排出 4 列" —— 真机上一眼能看出来, 但很难定位是哪一层算错。
///   放进纯函数后, 边界(0 宽、超宽屏、推荐不足)可以穷举验证。
///
/// ★ 与右栏「相关视频」的区别: 那边是**竖排单列**(400px 信息栏里横排会挤爆标题),
///   这里是**铺满视频区的网格**, 所以按宽度分档取 2/3/4 列。两处共用同一份
///   <c>_relatedAll</c> 数据, 只是展示形态不同。
/// </summary>
public static class EndPagePolicy
{
    /// <summary>
    /// 播完页最多展示几条推荐。
    ///
    /// ★ 8 = 4 列 × 2 行, 与参考图一致: 再多会需要滚动才看得到第二屏,
    ///   而播完页的首要任务是"让人一眼挑一条继续看", 不是把 40 条全铺开。
    /// </summary>
    public const int MaxItems = 8;

    /// <summary>四列的最小可用宽度(DIP)。低于它标题会被压成两行以上。</summary>
    public const double FourColumnWidth = 1100;

    /// <summary>三列的最小可用宽度(DIP)。低于它就退回两列。</summary>
    public const double ThreeColumnWidth = 780;

    /// <summary>
    /// 按**内容可用宽度**算列数。
    /// ★ width &lt;= 0(还没布局)时按 2 列: 2 列在任何宽度下都不会溢出,
    ///   等真实宽度到了会由尺寸变化重新算一次。
    /// </summary>
    public static int ColumnsFor(double width)
    {
        if (double.IsNaN(width) || width <= 0) return 2;
        if (width >= FourColumnWidth) return 4;
        if (width >= ThreeColumnWidth) return 3;
        return 2;
    }

    /// <summary>
    /// 实际展示几条: 列数 × 2 行, 但不能超过推荐总数, 也不能超过 <see cref="MaxItems"/>。
    /// ★ available &lt;= 0(推荐还没回来/加载失败)返回 0 —— 调用方据此把整块收起,
    ///   而不是留一个空标题。
    /// </summary>
    public static int ItemCount(int columns, int available)
    {
        if (columns <= 0 || available <= 0) return 0;
        return Math.Min(Math.Min(columns * 2, available), MaxItems);
    }

    /// <summary>
    /// 自动续播卡片可见时, 点赞/投币/收藏是否有足够位置与 UP 信息、卡片同排。
    /// 宽度刚好相等也算放得下; 任一脏值都按放不下处理, 优先保住续播卡片。
    /// </summary>
    public static bool CanShowInteractionActions(
        double contentWidth, double leftMinWidth, double rightWidthWithoutInteractions, double interactionWidth)
    {
        if (double.IsNaN(contentWidth) || double.IsInfinity(contentWidth) || contentWidth <= 0 ||
            double.IsNaN(leftMinWidth) || double.IsInfinity(leftMinWidth) || leftMinWidth < 0 ||
            double.IsNaN(rightWidthWithoutInteractions) || double.IsInfinity(rightWidthWithoutInteractions) ||
            rightWidthWithoutInteractions < 0 ||
            double.IsNaN(interactionWidth) || double.IsInfinity(interactionWidth) || interactionWidth < 0)
            return false;

        return contentWidth >= leftMinWidth + rightWidthWithoutInteractions + interactionWidth;
    }
}
