using System.Windows;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 深浅色切换的入口。
///
/// 卡顿根因已在 ThemeService 消掉(不换字典, 只改共享笔刷的 Color), 这里只剩切换模式。
/// 过渡效果由笔刷自己的 ColorAnimation 提供: 整屏颜色在 240ms 内平滑插值, 无快照、无位图。
///
/// 不做"遮罩/擦除"式过渡的原因: 任何需要把当前画面拍成一张图的方案, 都要付一次整窗渲染
/// (几十到几百毫秒的同步阻塞), 而且那张位图本身就是内存占用。
/// 纯颜色插值不需要知道屏幕长什么样, 只需要知道目标色。
/// </summary>
public static class ThemeTransition
{
    /// <summary>在浅色 / 深色之间切换。
    /// <paramref name="origin"/> 保留参数是为了不动调用点; 颜色过渡与点击位置无关。</summary>
    public static void ToggleLightDark(Window? window, Point? origin)
    {
        // 当前是"跟随系统"时, 就切到当前实际外观的反面 —— 用户的预期是"按一下换一种"
        var target = ThemeService.Instance.IsDark ? AppTheme.Light : AppTheme.Dark;
        SwitchWithRipple(window, origin, target);
    }

    /// <summary>切换到指定主题。</summary>
    public static void SwitchWithRipple(Window? window, Point? origin, AppTheme target)
        // 过渡由 ThemeService 里的 ColorAnimation 完成, 这里不需要窗口/坐标。
        => ThemeService.Instance.SetMode(target);
}
