using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 视频区子浮层(VideoView 的 ForegroundWindow)的**落点换算**: 从 WPF 布局坐标算出
/// 子 HWND 在父窗口客户区里的物理像素矩形。
///
/// ★ 为什么单独抽成纯函数(2026-12-13 修"听视频面板越拖越偏"):
///   这个矩形一旦算错, 表现就是"面板跑到播放器外面去了", 而且**只在拖动/缩放时**出现 ——
///   真机上很难复现, 更难判断是"算错了"还是"被别的东西又挪了一次"。
///   把换算抽出来, 边界(负原点 / 端点反向 / 0 尺寸 / NaN / 缩放为 0)就能被穷举验证,
///   窗口里只留事件接线与 <c>SetWindowPos</c>。
///
/// ★★ 为什么必须用**布局坐标**而不是 <c>PointToScreen</c>:
///   子 HWND 的 <c>SetWindowPos</c> 坐标是**相对父窗口客户区**的, 而
///   <c>PointToScreen</c> 给的是**屏幕**坐标, 中间差着父窗口自己的位置。
///   模态拖动(WM_ENTERSIZEMOVE 的循环)期间, 窗口的屏幕位置由 Windows 直接改,
///   而 WPF 的 <c>Left/Top</c> 还没跟上 —— 两个读数一个旧一个新, 相减就混进了
///   这段位移量, 再写回子窗口等于把位移**又加了一次**(实测 x 变成窗口左边界的两倍)。
///   <c>TransformToAncestor</c> 只读排版结果, 与窗口在屏幕上的位置无关, 天然免疫。
/// </summary>
public static class VideoOverlayGeometry
{
    /// <summary>
    /// 把"子元素左上/右下两个角在祖先坐标系里的 DIP 坐标"换算成**客户区物理像素矩形**。
    /// </summary>
    /// <param name="originX">左上角 X(DIP, 相对父窗口客户区)</param>
    /// <param name="originY">左上角 Y(DIP)</param>
    /// <param name="endX">右下角 X(DIP) —— 允许小于 originX(带镜像/负缩放时会出现)</param>
    /// <param name="endY">右下角 Y(DIP)</param>
    /// <param name="scaleX">DIP → 物理像素的 X 倍率(DPI 缩放)</param>
    /// <param name="scaleY">DIP → 物理像素的 Y 倍率</param>
    /// <param name="x">客户区物理像素 X</param>
    /// <param name="y">客户区物理像素 Y</param>
    /// <param name="width">物理像素宽</param>
    /// <param name="height">物理像素高</param>
    /// <returns>
    /// false = 这次量不出可信矩形(布局还没算完 / 元素被折叠 / 缩放非法),
    /// 调用方应当**保持原状**而不是拿 0 去写 —— 写 0 会让子窗口缩成一条线, 那一帧就是黑屏。
    /// </returns>
    public static bool TryClientRect(double originX, double originY, double endX, double endY,
        double scaleX, double scaleY, out int x, out int y, out int width, out int height)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;

        // ★ 非有限值一律判"量不出来": 布局未完成时 ActualWidth 可能是 NaN,
        //   直接 Math.Round 会抛 OverflowException(在 UI 线程上就是一次闪退)。
        if (!double.IsFinite(originX) || !double.IsFinite(originY) ||
            !double.IsFinite(endX) || !double.IsFinite(endY)) return false;
        // 缩放读到 NaN/无穷(可视树正在拆解)同样不可信 —— 宁可这一拍不动。
        if (!double.IsFinite(scaleX) || !double.IsFinite(scaleY)) return false;

        // 缩放为 0/负数按 1 处理: 宁可位置差一点, 也不要算出 0 宽或负宽。
        if (!(scaleX > 0)) scaleX = 1;
        if (!(scaleY > 0)) scaleY = 1;

        var left = Math.Min(originX, endX) * scaleX;
        var top = Math.Min(originY, endY) * scaleY;
        var w = Math.Abs(endX - originX) * scaleX;
        var h = Math.Abs(endY - originY) * scaleY;

        if (!(w >= 1) || !(h >= 1)) return false;

        // ★ 用 AwayFromZero 而不是 Math.Round 的默认(银行家舍入): 后者把 600.5 舍成 600、
        //   601.5 舍成 602, 相邻两帧可能一进一退, 拖动时看着像"轻微抖动"。
        x = (int)Math.Round(left, MidpointRounding.AwayFromZero);
        y = (int)Math.Round(top, MidpointRounding.AwayFromZero);
        width = (int)Math.Round(w, MidpointRounding.AwayFromZero);
        height = (int)Math.Round(h, MidpointRounding.AwayFromZero);

        // 取整后可能塌成 0(亚像素宽的子元素): 同样视为"量不出来"。
        return width > 0 && height > 0;
    }
}
