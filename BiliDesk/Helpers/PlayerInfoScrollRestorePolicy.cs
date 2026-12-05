namespace BiliDesk.Helpers;

/// <summary>
/// 播放器历史换片时保持信息栏滚动位置的纯计算规则。
/// 视觉树不在单测里碰：调用方先按这些结果保持占位高度、补相关视频或恢复偏移。
/// </summary>
public static class PlayerInfoScrollRestorePolicy
{
    /// <summary>恢复原偏移所需的内容总高度(原位置 + 原视口)。</summary>
    public static double RequiredExtentHeight(double savedOffset, double viewportHeight)
        => Math.Max(0, savedOffset) + Math.Max(0, viewportHeight);

    /// <summary>新内容是否已经足够恢复原位置；0.5px 容差避免布局取整造成无谓补页。</summary>
    public static bool CanRestore(double extentHeight, double savedOffset, double viewportHeight)
        => extentHeight + 0.5 >= RequiredExtentHeight(savedOffset, viewportHeight);

    /// <summary>数据不足时只夹取一次，供 ScrollToVerticalOffset 使用。</summary>
    public static double ClampOffset(double requestedOffset, double extentHeight, double viewportHeight)
        => Math.Clamp(Math.Max(0, requestedOffset), 0,
            Math.Max(0, extentHeight - Math.Max(0, viewportHeight)));
}
