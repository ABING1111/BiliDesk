using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 弹出式评论卡片的覆盖几何与宿主可用性判定(纯逻辑, 不依赖 WPF 类型, 便于单测)。
///
/// ★ 卡片窗是**独立顶层窗口**(跨越播放器视频区的 airspace), 它必须和播放器
///   客户端矩形严格重合, 遮罩才能完整压住画面、点遮罩关闭才不会漏到视频上。
///   这里把"覆盖矩形 = 播放器矩形"和"播放器还能不能承载卡片"收敛成纯函数,
///   窗口侧只负责把结果套到 Left/Top/Width/Height。
/// </summary>
public static class CommentCardPlacement
{
    /// <summary>遮罩矩形的内边距(卡片与窗口边缘之间留一点呼吸感; 也用于卡片 MaxHeight 计算)。</summary>
    public const double EdgePadding = 32;

    /// <summary>用播放器的 Left/Top/宽/高算出覆盖矩形(与播放器完全一致)。宽高不为负。</summary>
    public static (double X, double Y, double Width, double Height) Overlay(
        double left, double top, double width, double height)
        => (left, top, Math.Max(0, width), Math.Max(0, height));

    /// <summary>
    /// 把 owner **客户区**的屏幕物理矩形换算成 DIP 覆盖矩形(2026-12-04, 修最大化错位)。
    ///
    /// ★ 为什么不能再用 <c>owner.Left/Top</c>:
    ///   窗口最大化后, WPF 的 <c>Left/Top</c> 仍停留在**最大化之前**的位置(还原矩形),
    ///   而 <c>ActualWidth/ActualHeight</c> 却是当前(最大化)尺寸。两者一混, 覆盖窗就被
    ///   平移到"还原左上角 + 屏宽"—— 卡片右移、遮罩/阴影贴不到窗口边缘。
    ///   客户区左上角的屏幕坐标(PointToScreen / ClientToScreen 得到)才是当前真实位置。
    ///
    /// ★ 物理像素 ÷ 每 DIP 像素 = DIP。scale 非法(0/负)时按 1 处理。
    /// </summary>
    public static (double X, double Y, double Width, double Height) OverlayFromClient(
        double clientOriginXPhysical, double clientOriginYPhysical,
        double clientWidthPhysical, double clientHeightPhysical,
        double dpiScaleX, double dpiScaleY)
    {
        var sx = dpiScaleX > 0 ? dpiScaleX : 1;
        var sy = dpiScaleY > 0 ? dpiScaleY : 1;
        return Overlay(
            clientOriginXPhysical / sx, clientOriginYPhysical / sy,
            clientWidthPhysical / sx, clientHeightPhysical / sy);
    }

    /// <summary>卡片内容可用高度 = 覆盖高度减去上下留白(永远不为负)。</summary>
    public static double CardMaxHeight(double overlayHeight)
        => Math.Max(0, overlayHeight - EdgePadding * 2);

    /// <summary>
    /// 播放器是否还适合承载卡片: 必须可见、且不是最小化。
    /// 最小化时客户端矩形是 0/无意义, 卡片会缩成一个点或飘在奇怪位置 —— 直接关掉更稳。
    /// </summary>
    public static bool OwnerUsable(bool isVisible, bool isMinimized)
        => isVisible && !isMinimized;
}
