using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 普通最大化窗口的**最大化尺寸**(ptMaxSize, 物理像素)。
/// 位置一律贴显示器左上角(0,0), 所以不需要位置字段。
/// </summary>
public readonly record struct MaxTrack(int SizeX, int SizeY);

/// <summary>
/// 自动隐藏任务栏场景下, 让"普通最大化"不要严丝合缝盖满整块显示器。
///
/// 为什么需要它(issue #65): Windows 判断"前台是不是全屏应用"看的是客户区是否精确盖满整块显示器,
/// 命中时 <c>SHQueryUserNotificationState()</c> 返回 <c>QUNS_BUSY(2)</c>, 外壳会主动压制自动隐藏
/// 任务栏的贴边弹出 —— 表现就是"最大化后鼠标推到屏幕底边, 任务栏不出来"。本工程是
/// <c>WindowStyle=None + WindowChrome</c>, 任务栏自动隐藏时 <c>rcWork == rcMonitor</c>, 普通最大化
/// 正好盖满显示器。只要窗口比显示器各边短 1px 即可规避(实测 0,0→1919,1079 时 QUNS 正常, 约 300ms 弹出)。
///
/// WM_GETMINMAXINFO 的 ptMaxSize 就是最终外框尺寸(给 ptMaxPosition.Y=9 / ptMaxSize.Y=1061 得到
/// rect=(0,9)-(1920,1070), 系统不额外补边框), 所以直接把宽高各减 1, 不要再加减"缩放边框"补偿。
///
/// 纯函数、不碰 WPF(测试工程不引用 WPF), 与 <see cref="WindowMaximizeInset"/> 同一套路数。
/// </summary>
public static class MaximizeTaskbarGap
{
    /// <summary>
    /// 求自动隐藏任务栏时最大化窗口的 (宽, 高): 显示器尺寸各减 1 物理像素。
    /// </summary>
    public static MaxTrack Compute(int monitorWidth, int monitorHeight)
    {
        var w = monitorWidth > 1 ? monitorWidth - 1 : 1;
        var h = monitorHeight > 1 ? monitorHeight - 1 : 1;
        return new MaxTrack(w, h);
    }
}
