using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>一块显示器的物理像素矩形(与 Win32 RECT / MonitorInfo.rcMonitor 同坐标系)。</summary>
public readonly record struct ScreenBounds(int Left, int Top, int Right, int Bottom);

/// <summary>普通最大化时, ptMaxSize 需要在哪些方向各少给 1px。</summary>
public readonly record struct MaxSizeGuard(bool Width, bool Height);

/// <summary>
/// 判断"系统补的隐形缩放边框会不会把最大化窗口撑到相邻显示器上", 决定 WM_GETMINMAXINFO 的
/// ptMaxSize 要不要在对应方向少给 1px。
///
/// 背景(实测, 100% 与 200% 缩放均验证):
/// Windows 执行最大化时, 若请求尺寸**等于**工作区, 会把最终窗口外框四边各撑大一条不可见缩放边框
/// (100% 8px = 4+4, 125% 约 9px, 200% 13px = 5+8), 位置也各外扩同样像素;
/// 只要请求比工作区小哪怕 1px, 系统就按字面摆放、不再补边框(IsZoomed 仍为 true,
/// 系统动画 / Snap / 还原 / 任务栏行为全不变)。
///
/// 本工程主窗口是 WindowStyle=None + WindowChrome, 客户区 = 整个窗口矩形。工作区边上紧贴另一块
/// 显示器(左右或上下)时, 被撑大的那 13px 会落到邻屏上: 窗口跨两块显示器后, WPF 的合成/渲染会切到
/// "窗口所到之处"的适配器上 —— 混合显卡机型上主屏是独显、副屏是核显时, 整窗渲染被切到核显,
/// 首页信息流从 ~100fps 掉到 ~55-65fps(DropShadowEffect 再把每帧耗时放大)。
/// 让 ptMaxSize 少 1px → 窗口严格留在本屏内 → 不跨屏 → 不再被切走。
///
/// 只在"撑大后真的会碰到别的显示器"时才少这 1px: 单屏(或邻屏离得比边框还远)时保持原样请求工作区,
/// 走完全原生的最大化, 不引入任何 1px 差异。判断只看几何, 不依赖适配器型号(DeviceString 本地化、脆弱)。
///
/// 只对 <b>WindowChrome 无边框窗口</b>生效(见 <see cref="ShouldApplyGuard"/>): 这类窗口客户区 =
/// 整个窗口外框, 补出去的边框才会把整窗渲染带到邻屏。标准系统标题栏窗口(如 BrowserWindow /
/// UpdatePromptWindow)的非客户区自己吸收隐形边框, 若也减 1px, 系统按字面摆放外框 → 不可见边框
/// 落进屏幕, 可见窗口反而四周内缩(左/上被不可见边框占掉、右/下露出桌面缝)。
///
/// 必须是纯函数(不碰 WPF / Win32 类型): 测试工程明确不引用 WPF, 只测纯逻辑。
/// </summary>
public static class MaxSizeEdgeGuard
{
    /// <summary>请求的矩形是否与工作区逐边完全相等(物理像素)。相等时系统才会补隐形缩放边框。</summary>
    public static bool RequestEqualsWork(
        int targetLeft, int targetTop, int targetRight, int targetBottom,
        int workLeft, int workTop, int workRight, int workBottom)
        => targetLeft == workLeft && targetTop == workTop
           && targetRight == workRight && targetBottom == workBottom;

    /// <summary>
    /// 守卫的适用前提: 请求 == 工作区(系统才会补边框) <b>且</b> 是 WindowChrome 无边框窗口
    /// (与 FluentWindow 里 autoHideTaskbar / forceGap 分支的 <c>chrome != null</c> 同口径)。
    /// 标准系统标题栏窗口不适用, 见类注释。
    /// </summary>
    public static bool ShouldApplyGuard(bool requestEqualsWork, bool hasWindowChrome)
        => requestEqualsWork && hasWindowChrome;

    /// <summary>
    /// <paramref name="overflow"/> 传系统会补出去的边框像素(由调用方按目标显示器 DPI 取 SM_CXSIZEFRAME +
    /// SM_CXPADDEDBORDER, 至少给 1); <paramref name="otherMonitors"/> 传**除本显示器以外**的其它显示器矩形。
    ///
    /// 判定: 把工作区四边各外扩 <paramref name="overflow"/> 后, 若与某块显示器相交 →
    /// 它在左右(或斜对角) → Width=true; 它在上下(或斜对角) → Height=true。
    /// 只跟工作区横向/纵向真实重叠的上下/左右摆放不会误触发另一条轴。
    /// 退化矩形(宽高 ≤ 0)忽略, 防止脏数据把守卫误开成"永远少 1px"。
    /// </summary>
    public static MaxSizeGuard Compute(
        int workLeft, int workTop, int workRight, int workBottom,
        int overflow,
        IReadOnlyList<ScreenBounds>? otherMonitors)
    {
        if (overflow < 1) overflow = 1;
        if (otherMonitors == null || otherMonitors.Count == 0)
            return new MaxSizeGuard(false, false);

        var guardWidth = false;
        var guardHeight = false;
        foreach (var m in otherMonitors)
        {
            if (m.Right <= m.Left || m.Bottom <= m.Top) continue;

            // 外扩后的窗口矩形会不会碰到这块显示器
            if (!(m.Right > workLeft - overflow && m.Left < workRight + overflow
                  && m.Bottom > workTop - overflow && m.Top < workBottom + overflow))
                continue;

            // 它在左右(边界外或隔着 ≤ overflow 的缝) → 宽度要少给 1px; 在上下 → 高度要少给 1px;
            // 斜对角同时满足两条 → 两个方向都少 1px(保守)
            if (m.Left >= workRight || m.Right <= workLeft) guardWidth = true;
            if (m.Top >= workBottom || m.Bottom <= workTop) guardHeight = true;

            if (guardWidth && guardHeight) break;
        }

        return new MaxSizeGuard(guardWidth, guardHeight);
    }
}