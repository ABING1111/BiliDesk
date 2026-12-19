using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 「这次宽度变化算不算用户改了窗口大小」的判定。
///
/// 卡片墙的宽度会被两类原因改变:
///   · 用户改窗口(拖边 / 最大化还原 / 跨 DPI 显示器): 等尺寸稳定后一次性收敛
///     (逐帧收敛会把卡片抽起来, 见 <see cref="CardWall.IsResizing"/>);
///   · 页面内部版式(竖向滚动条出现/消失 ≈18px、导航栏在 Compact 档收窄 72→60、页面内边距按档位切换):
///     必须当帧收敛, 否则卡片还按旧槽宽折行, 要等 220ms 的 settle 才跳回正确列数。
/// 判据取宿主窗口的宽度: 窗口没变宽/变窄, 就一定是页面内部版式变化。
///
/// 本类只管"两次读数之间窗口宽度有没有变", 取窗口、记账都在
/// <see cref="CardWall.WindowResized"/> 里。纯函数, 可单测(见 ResizeSignalTests)。
/// </summary>
public static class ResizeSignal
{
    /// <summary>
    /// 窗口宽度差到什么程度才算"变了"(DIP)。取 0.5 是布局的取整粒度:
    /// WPF 的布局尺寸在 DIP 上按 0.5 对齐, 更小的差异不可能是窗口真的动了。
    /// </summary>
    public const double Tolerance = 0.5;

    /// <summary>
    /// <paramref name="windowWidth"/> 与上次记下的 <paramref name="lastWindowWidth"/> 相比,
    /// 是不是一次真正的窗口宽度变化。
    ///
    /// 上次值为 0 / 非法时返回 false —— 那是首次播种(墙还没记过窗口宽度),
    /// 不能因此把"滚动条出现"误判成缩放。这时候宁可走当帧收敛那条路(多算一次目标值),
    /// 也不要白等 220ms。
    /// </summary>
    public static bool IsWindowWidthChange(double lastWindowWidth, double windowWidth)
    {
        if (double.IsNaN(lastWindowWidth) || double.IsNaN(windowWidth)) return false;
        if (lastWindowWidth <= 0) return false;          // 还没播种
        if (windowWidth <= 0) return false;              // 窗口还没量出来
        return Math.Abs(windowWidth - lastWindowWidth) >= Tolerance;
    }
}
