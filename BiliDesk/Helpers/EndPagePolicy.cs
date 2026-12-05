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

    /// <summary>内容列的最大宽度(DIP)。与 XAML 里内层 StackPanel 的 MaxWidth 一致。</summary>
    public const double MaxContentWidth = 1180;

    // ---------------------------------------------------------------- 内边距

    /// <summary>宽窗下播完页的左右内边距。</summary>
    public const double WideHorizontalPadding = 48;

    /// <summary>
    /// 窄窗下的左右内边距。
    ///
    /// ★ 为什么需要两档(2026-12-05 用户报"窗缩到最小时右侧被截断"): 旧版恒定 48+48=96,
    ///   最小窗口视频区只有 320 DIP ⇒ 内容只剩 224, 头部那一行(头像+关注 / 动作栏)与
    ///   连播卡片都放不下, 而 ScrollViewer 关掉了横向滚动 ⇒ **超出部分直接被裁掉**。
    ///   窄窗把留白降到 16+16=32, 内容宽度直接多出 64 DIP。
    /// </summary>
    public const double NarrowHorizontalPadding = 16;

    /// <summary>视频区窄于这个宽度就换窄内边距。</summary>
    public const double NarrowPaddingWidth = 600;

    /// <summary>
    /// 按视频区宽度取左右内边距。
    /// ★ 脏值(NaN/未布局)按窄窗算: 窄内边距在任何宽度下都不会把内容挤出去。
    /// </summary>
    public static double HorizontalPaddingFor(double width)
        => double.IsNaN(width) || width < NarrowPaddingWidth
            ? NarrowHorizontalPadding
            : WideHorizontalPadding;

    /// <summary>
    /// 内容列的可用宽度: 视频区宽 − 左右内边距, 并且不超过 <see cref="MaxContentWidth"/>
    /// (内层 StackPanel 是居中的, 超宽屏上两侧各留一半空白)。
    /// ★ 头部自适应与推荐列数都按这个值算 —— 用视频区宽度算会**高估**可用空间,
    ///   正是"看起来算得下、实际被挤出去"的来源。
    /// </summary>
    public static double ContentWidthFor(double width)
    {
        if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0) return 0;
        var pad = HorizontalPaddingFor(width);
        return Math.Min(Math.Max(0, width - pad * 2), MaxContentWidth);
    }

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
    /// 根据视口高度决定推荐显示几行(1~2)。
    /// 高度不足时减少第二行，而不是缩放整页 —— UP 信息与操作控件必须保持原始大小。
    /// </summary>
    public static int RowsFor(double viewportHeight, double contentWidth, int columns)
    {
        if (double.IsNaN(viewportHeight) || double.IsInfinity(viewportHeight) ||
            double.IsNaN(contentWidth) || double.IsInfinity(contentWidth) ||
            viewportHeight <= 0 || contentWidth <= 0 || columns <= 0)
            return 1; // 未布局/脏值: 先只放一行，避免裁切

        const double nonGridHeight = 110; // 标题 + UP/动作栏 + 间距的保守预留
        const double cardGap = 14;
        var cardWidth = Math.Max(1, (contentWidth - cardGap * (columns - 1)) / columns);
        var cardHeight = cardWidth * 9 / 16 + cardGap;
        var rows = (int)Math.Floor((viewportHeight - nonGridHeight) / cardHeight + 0.001);
        return Math.Clamp(rows, 1, 2);
    }

    /// <summary>
    /// 实际展示几条: 列数 × 行数, 但不能超过推荐总数, 也不能超过 <see cref="MaxItems"/>。
    /// ★ available &lt;= 0(推荐还没回来/加载失败)返回 0 —— 调用方据此把整块收起,
    ///   而不是留一个空标题。
    /// </summary>
    public static int ItemCount(int columns, int available, int rows = 2)
    {
        if (columns <= 0 || available <= 0 || rows <= 0) return 0;
        return Math.Min(Math.Min(columns * Math.Min(rows, 2), available), MaxItems);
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
