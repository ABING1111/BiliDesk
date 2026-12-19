using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Services.Playback;
using BiliDesk.Views.Controls;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{

    // ------------------------------------------------------------ 弹幕显示区域

    private void OnDanmakuAreaClick(object sender, RoutedEventArgs e)
    {
        // 点一下展开, 再点一下收起(见 PlayerWindow.Controls.cs 的 HookPopupToggle)
        TogglePlayerPopup(DanmakuAreaPopup);
    }

    /// <summary>调整弹幕显示区域占比(弹幕只在画面上方 ratio 比例内滚动)</summary>
    private void OnDanmakuAreaChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var pct = (int)e.NewValue;
        _danmakuAreaRatio = pct / 100.0;
        // 占比不再在控制栏里摆小字(2026-11-14 图标化), 改成写进按钮的 ToolTip
        if (BtnDanmakuArea != null) BtnDanmakuArea.ToolTip = $"弹幕显示区域 {pct}%";
        if (DanmakuAreaValue != null) DanmakuAreaValue.Text = pct + "%";
        // ★ 初始化/程序同步期间只刷文字, 不落库 —— 否则 XAML 里的初始 Value=25
        //   会在 InitializeComponent() 时把用户存的值覆写成默认(见 _syncingDanmakuLook 的说明)。
        if (_syncingDanmakuLook) return;
        // 持久化到全局设置(设置页与播放器双向同步)
        Svc.Settings.UpdateDanmakuSettings(Svc.Settings.DanmakuEnabled, pct, Svc.Settings.DanmakuSmartFilter);
    }

    // ------------------------------------------------------------ 弹幕外观三项(2026-10-12)

    /// <summary>
    /// 三个外观滑杆的统一入口。
    ///
    /// ★ 为什么不直接写 Svc.Settings.UpdateDanmakuSettings 之后各改各的:
    ///   这三项**都要重算运行时状态**(ApplyDanmakuLook), 而重算的第一步就是比较新旧值。
    ///   于是最省事也最不容易漏的写法就是: 先落设置(它会广播 OnDanmakuSettingsChanged,
    ///   那里已经调了 ApplyDanmakuLook), 自己只负责把"这一行的数值文字"刷新掉。
    ///   两条路径(设置页改 / 播放器改)因此走的是同一段重算逻辑, 不会出现两边算法漂移。
    ///
    /// ★ 必须防回灌: 滑杆赋值也会触发 ValueChanged。同步控件时那个标志是必需的,
    ///   否则一次同步 → 一次事件 → 一次保存 → 一次广播 → 又同步, 虽然值同值不会死循环,
    ///   但每次开窗都会白白写一遍配置文件。
    /// </summary>
    private void OnDanmakuOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DanmakuOpacityValue != null) DanmakuOpacityValue.Text = ((int)e.NewValue) + "%";
        if (_syncingDanmakuLook) return;
        Svc.Settings.UpdateDanmakuSettings(
            Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
            opacityPercent: (int)e.NewValue);
    }

    private void OnDanmakuFontChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DanmakuFontValue != null) DanmakuFontValue.Text = ((int)e.NewValue) + "%";
        if (_syncingDanmakuLook) return;
        Svc.Settings.UpdateDanmakuSettings(
            Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
            fontScalePercent: (int)e.NewValue);
    }

    private void OnDanmakuSpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var level = (int)e.NewValue;
        // 显示的是"适中/较快"这类人话, 不是数字 —— 与用户给的截图一致
        if (DanmakuSpeedValue != null) DanmakuSpeedValue.Text = Helpers.DanmakuMotion.SpeedLabel(level);
        if (_syncingDanmakuLook) return;
        Svc.Settings.UpdateDanmakuSettings(
            Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
            speedLevel: level);
    }

    /// <summary>把外观三项的滑杆/数值同步到当前设置(开窗与设置页改动后各调一次)</summary>
    private void UpdateDanmakuLookTexts()
    {
        var s = Svc.Settings;
        // 回灌保护: 下面的赋值会触发 ValueChanged, 那三个处理器会写设置。
        // ★ 保存/恢复上一个值而不是无条件 false —— 本方法可能在"窗口初始化"的大闸门里被调用,
        //   直接置 false 会提前把闸门打开(2026-10-30)。
        var prev = _syncingDanmakuLook;
        _syncingDanmakuLook = true;
        try
        {
            if (DanmakuOpacitySlider != null) DanmakuOpacitySlider.Value = s.DanmakuOpacityPercent;
            if (DanmakuOpacityValue != null) DanmakuOpacityValue.Text = s.DanmakuOpacityPercent + "%";
            if (DanmakuFontSlider != null) DanmakuFontSlider.Value = s.DanmakuFontScalePercent;
            if (DanmakuFontValue != null) DanmakuFontValue.Text = s.DanmakuFontScalePercent + "%";
            if (DanmakuSpeedSlider != null) DanmakuSpeedSlider.Value = s.DanmakuSpeedLevel;
            if (DanmakuSpeedValue != null)
                DanmakuSpeedValue.Text = Helpers.DanmakuMotion.SpeedLabel(s.DanmakuSpeedLevel);

            // 胶囊底衬开关(2026-11-05): 按钮上的文字要跟着设置走。
            // 设置页改了它, 播放器这边也要立刻反映(否则两边说法不一致)。
            if (DanmakuPillButtonText != null)
                DanmakuPillButtonText.Text = s.DanmakuPillBackground ? "开" : "关";

            // 文字效果四档(2026-12-14): 选中态由 Tag 驱动样式触发器, 这里只负责标 Tag。
            UpdateDanmakuEffectChips();
        }
        finally
        {
            _syncingDanmakuLook = prev;
        }
    }

    /// <summary>
    /// 切换「胶囊底衬」(2026-11-05)。
    ///
    /// ★ 落库后由 SettingsStore 广播 DanmakuSettingsChanged → OnDanmakuSettingsChanged
    ///   → ApplyDanmakuLook 统一重算(泳道高 + 清屏重建), 所以这里**只管改设置**,
    ///   不自己写渲染逻辑 —— 免得两处各改一半(历史上"字号变了泳道没跟着变"就是这么漏的)。
    ///
    /// ★★★ 这两处都不是随手写的, 是实测出来的:
    ///   ① 触发源是 **Border, 不是 Button** —— 这个弹层是 StaysOpen=False, WPF 会替它
    ///      CaptureMouse(PopupRoot); 而 ButtonBase 在按下时 CaptureMouse() 抢走捕获,
    ///      结果是点击永远"完不成"(Click 不触发), 且捕获一直挂在按钮上 ——
    ///      **整个应用的点击从此全被它吃掉**(用户报的"点完之后光标变了、哪里都点不动")。
    ///   ② 事件是 **PreviewMouseLeftButtonDown, 不是 MouseLeftButtonUp** ——
    ///      同一个捕获机制下, 鼠标**抬起根本没被送进弹层的可视树**
    ///      (实测: Border 的 PreviewDown=1 / PreviewUp=0), 等 Up 等于永远等不到。
    /// </summary>
    private void OnDanmakuPillClick(object sender, MouseButtonEventArgs e)
    {
        var next = !Svc.Settings.DanmakuPillBackground;
        Svc.Settings.UpdateDanmakuSettings(
            Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
            pillBackground: next);
        // 广播没有触发(值没变)时也要把按钮文字刷一次, 否则点了没反应。
        UpdateDanmakuLookTexts();
    }

    /// <summary>
    /// 切换「弹幕描边」四档(2026-12-14)。
    ///
    /// ★ 与「胶囊底衬」同款: 落库后由 SettingsStore 广播 → OnDanmakuSettingsChanged
    ///   → ApplyDanmakuLook 统一清屏重建, 这里只管改设置 + 刷新选中态。
    /// ★ 仍然是 Border 而不是 RadioButton: 这个弹层 StaysOpen=False, ButtonBase 按下时
    ///   抢鼠标捕获的坑见 OnDanmakuPillClick 的详细说明 —— 换控件等于把那个 bug 再种一遍。
    /// </summary>
    private void OnDanmakuEffectClick(object sender, MouseButtonEventArgs e)
    {
        DanmakuTextEffect effect;
        if (ReferenceEquals(sender, DanmakuEffectHeavyChip)) effect = DanmakuTextEffect.HeavyInk;
        else if (ReferenceEquals(sender, DanmakuEffectOutlineChip)) effect = DanmakuTextEffect.Outline;
        else if (ReferenceEquals(sender, DanmakuEffectShadowChip)) effect = DanmakuTextEffect.Shadow45;
        else if (ReferenceEquals(sender, DanmakuEffectOffChip)) effect = DanmakuTextEffect.Off;
        else return;   // 未知来源不猜档位 —— 猜错会把用户设置改成"关"

        Svc.Settings.UpdateDanmakuSettings(
            Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
            textEffect: effect);
        // 广播没触发(点的是当前档)时也刷一遍, 保持"点了就有反馈"的观感一致。
        UpdateDanmakuLookTexts();
    }

    /// <summary>把四档效果的选中态同步到弹层按钮上(样式触发器读 Tag="selected")。</summary>
    private void UpdateDanmakuEffectChips()
    {
        var current = Svc.Settings.DanmakuTextEffect;
        Mark(DanmakuEffectHeavyChip, current == DanmakuTextEffect.HeavyInk);
        Mark(DanmakuEffectOutlineChip, current == DanmakuTextEffect.Outline);
        Mark(DanmakuEffectShadowChip, current == DanmakuTextEffect.Shadow45);
        Mark(DanmakuEffectOffChip, current == DanmakuTextEffect.Off);

        static void Mark(System.Windows.Controls.Border? chip, bool selected)
        {
            if (chip != null) chip.Tag = selected ? "selected" : null;
        }
    }

    // ------------------------------------------------------------ 视频区边缘缩放

    /// <summary>缩放带宽度(DIP), 与 XAML 里 WindowChrome 的 ResizeBorderThickness=6 一致</summary>
    private const double ResizeEdgeDip = 6;

    private const int WmNcLButtonDown = 0x00A1;

    // Win32 的 HT*(10~17), 给 DefWindowProc 判定缩放方向
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;

    /// <summary>
    /// 视频区按下左键时先走这里: 指针在缩放带里就发起系统缩放并返回 true,
    /// 调用方要吞掉这次按下 —— 它是"拖边缘", 不能顺带当成视频区手势(播放/暂停等)。
    ///
    /// 视频区把窗口的左/右/下边缘盖住了, WindowChrome 的缩放边框够不着, 这里手动补上"拖边缘改大小"。
    ///
    /// ★ 根因(2026-10-05 修"铺满窗口时窗口边缘无法拖动缩放"):
    ///   窗口是 WindowStyle=None + WindowChrome(ResizeBorderThickness=6), 那 6px 缩放带的
    ///   命中测试发生在 **PlayerWindow** 的窗口过程上。而视频区被 LibVLC 的两层 HWND 盖着:
    ///   ① VideoView 的原生视频子窗口; ② VideoView 的 ForegroundWindow(弹幕/控制栏所在的
    ///   透明覆盖子窗口, 见 DetachVideoOverlay 的说明)。鼠标压在这两层上时消息根本到不了
    ///   PlayerWindow, 缩放带形同虚设 —— 平时只有右侧信息栏那一边是纯 WPF 还能拖, 「铺满窗口」
    ///   把信息栏收掉后右边缘也被视频区盖住, 于是"整个窗口边缘都拖不动"。
    ///
    /// ★ 修法: 视频区左键按下时, 指针落在哪条缩放带就替系统发起哪个方向的缩放 ——
    ///   ReleaseCapture() 之后**直接调 DefWindowProc**(WM_NCLBUTTONDOWN + 对应 HT*)。
    ///   ★★ 必须"直接调 DefWindowProc", 不要改成 SendMessage 把消息发回主窗口:
    ///   实测(真窗口探针 .probes/bd-probe-edgeresize, 2026-10-05)合成的 WM_NCLBUTTONDOWN
    ///   会被 WPF/WindowChrome 的消息链吃掉, 根本走不到 DefWindowProc, 表现是"点了毫无反应";
    ///   直接调则与原生拖边缘完全同一条路(ENTER → SIZING… → EXITSIZE, FluentWindow 里
    ///   CardWall.NotifyModalResize 照常收到)。实测拖 120px: 窗口宽 1000 → 1120。
    /// </summary>
    private bool TryBeginEdgeResize()
    {
        if (_closing) return false;
        // 全屏/最大化时没有"改窗口大小"这回事, 交给原有手势
        if (_isFullscreen || WindowState != WindowState.Normal) return false;

        var ht = HitTestResizeEdge();
        if (ht == 0) return false;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return false;

        // ★★ 必须在进入原生缩放循环**之前**放宽窗口下限: 循环会在第一次 WM_GETMINMAXINFO 时
        //   把 min track 缓存住(见 RelaxMinWidthForEdgeResize 的真机实测), 事后再改 MinWidth 无效。
        RelaxMinWidthForEdgeResize(ht);

        // 手势状态全部作废: 缩放循环会把松开事件吃掉, 挂起的长按/单击不能再触发
        _singleClickTimer?.Stop();
        _longPressTimer?.Stop();
        _suppressSingleClick = true;

        // 先放掉 WPF 持有的鼠标捕获, 否则模态缩放循环拿不到鼠标
        ReleaseCapture();
        // ★ 2026-11-03: 拖边缘不再由 WPF 压黑遮罩 —— 白闪改由原生宿主窗口治理
        //   (VideoBackdropInterop.EnsureLetterboxVideoHost)。这里直接把"按在缩放带上"
        //   交给 DefWindowProc 进入系统模态缩放循环即可, 不再需要 ENTER/EXIT 的消息钩子。
        // 直接把"按在缩放带上"交给 DefWindowProc: 它进入系统模态缩放循环, 松开鼠标才返回
        DefWindowProc(hwnd, WmNcLButtonDown, (IntPtr)ht, IntPtr.Zero);
        return true;
    }

    /// <summary>
    /// 指针现在落在窗口四边/四角的哪条缩放带上, 返回 HT*(0 = 不在缩放带)。
    /// 用 Win32 的屏幕物理像素(GetCursorPos + GetWindowRect)而不是 WPF 坐标:
    /// 要判定的是**窗口**的边缘, 而事件来自另一层浮动窗口, 坐标原点/DPI 换算都不好拿。
    /// </summary>
    private int HitTestResizeEdge()
    {
        if (!GetCursorPos(out var pt)) return 0;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return 0;

        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var border = Math.Max(2, (int)Math.Ceiling(ResizeEdgeDip * scale));

        // ★ 必须先确认光标**落在窗口里**。下面的判据全是"离某条边多远 < border",
        //   而"远在窗口外"的坐标同样满足它(比如窗口在 y=100, 光标在 y=0 ⇒ top=true)
        //   ⇒ 不先框住范围的话, 光标移到窗口外也会被判成"在缩放带上"。
        //   实测踩到: 光标停在屏幕最顶端(y=0)时, 这个函数返回了非 0,
        //   于是视频区右键被当成"点在缩放带"而整个吞掉。
        if (pt.X < r.Left || pt.X > r.Right || pt.Y < r.Top || pt.Y > r.Bottom) return 0;

        var left = pt.X - r.Left < border;
        var right = r.Right - pt.X <= border;
        var top = pt.Y - r.Top < border;
        var bottom = r.Bottom - pt.Y <= border;

        if (top && left) return HtTopLeft;
        if (top && right) return HtTopRight;
        if (bottom && left) return HtBottomLeft;
        if (bottom && right) return HtBottomRight;
        if (left) return HtLeft;
        if (right) return HtRight;
        if (top) return HtTop;
        if (bottom) return HtBottom;
        return 0;
    }

    /// <summary>
    /// 鼠标在视频区移动时, 落在缩放带上就把指针换成对应的方向箭头 ——
    /// 原生缩放带会自动换指针, 但这里事件在浮动窗口里, 不给反馈就没人知道边缘能拖。
    /// (不在缩放带要换回普通箭头: 从边缘移回来时得变回去。)
    /// </summary>
    private void UpdateVideoAreaResizeCursor()
    {
        if (_closing || VideoAreaRoot == null) return;
        if (_isFullscreen || WindowState != WindowState.Normal) return;

        var ht = HitTestResizeEdge();

        // 小窗上边缘拖动带: 左右边缘与左右上角仍属于缩放带, 指针要显示对应的缩放箭头;
        // 其余上边缘区域是"按住移动窗口", 显示移动十字(见 OnVideoAreaMouseLeftDown)。
        if (_isMiniWindow && MiniWindowDragEdge != null)
        {
            MiniWindowDragEdge.Cursor = ht switch
            {
                HtLeft or HtRight => Cursors.SizeWE,
                HtTopLeft or HtBottomRight => Cursors.SizeNWSE,
                HtTopRight or HtBottomLeft => Cursors.SizeNESW,
                _ => Cursors.SizeAll,
            };
        }

        VideoAreaRoot.Cursor = ht switch
        {
            HtLeft or HtRight => Cursors.SizeWE,
            HtTop or HtBottom => Cursors.SizeNS,
            HtTopLeft or HtBottomRight => Cursors.SizeNWSE,
            HtTopRight or HtBottomLeft => Cursors.SizeNESW,
            _ => Cursors.Arrow,
        };
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint pt);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    // ------------------------------------------------------------ 视频区手势

    /// <summary>
    /// 点(或悬停)在带空降时间点的弹幕上时, 返回要跳转的毫秒; 没命中返回 null(2026-12-12)。
    ///
    /// ★ 为什么不能靠 WPF 命中测试: 弹幕层 <c>DanmakuCanvas</c> 是
    ///   <c>IsHitTestVisible=False</c> —— 它绝不能截走视频区手势(单击暂停/双击全屏/长按快进),
    ///   子元素因此也一样收不到鼠标事件。这里改为按**几何**判定:
    ///   每条在飞弹幕的位置都能用 <see cref="UIElement.TranslatePoint"/> 算出来, 它会把
    ///   Canvas.Left/Top 与 RenderTransform 的位移一起算进去, 和屏幕上看到的位置一致。
    /// ★ 只对带时间点的弹幕做几何计算(绝大多数弹幕直接跳过), 鼠标移动时开销可忽略。
    /// ★ 命中范围取**整条弹幕**(不是只取数字那几像素): 弹幕在动, 要求点中 "03:45" 这几个字
    ///   太难; 整条可点的观感与"点这条弹幕"一致, 也够精确。
    /// </summary>
    private long? HitDanmakuTimestamp(Point pointInVideoArea)
    {
        if (_closing || _isLive || _flying.Count == 0 || VideoAreaRoot == null) return null;

        // 倒序遍历: 后加入的画在上层, 与视觉叠放顺序一致
        for (var i = _flying.Count - 1; i >= 0; i--)
        {
            var f = _flying[i];
            if (f.TimestampMs is not { } milliseconds) continue;
            // 固定弹幕淡出到几乎看不见时不该还能点
            if (f.Element.Opacity < 0.25) continue;

            var size = f.Element.RenderSize;
            if (size.Width <= 0 || size.Height <= 0) continue;

            Point origin;
            try { origin = f.Element.TranslatePoint(new Point(0, 0), VideoAreaRoot); }
            catch { continue; }   // 元素正在离场/已脱离可视树

            if (pointInVideoArea.X < origin.X || pointInVideoArea.X > origin.X + size.Width) continue;
            if (pointInVideoArea.Y < origin.Y || pointInVideoArea.Y > origin.Y + size.Height) continue;
            return milliseconds;
        }

        return null;
    }

    /// <summary>
    /// 指针悬停在带空降时间点的弹幕上时给手型(2026-12-12)。
    /// ★ 只改写"箭头 / 手型"这两种状态: 缩放带上的 SizeWE 之类指针不能被覆盖,
    ///   否则贴边拖动时指针会乱跳; 控制栏自动隐藏时(光标为 None)也不能碰。
    /// </summary>
    private void UpdateDanmakuTimestampCursor(Point pointInVideoArea)
    {
        if (_closing || _controlsHidden || VideoAreaRoot == null) return;

        var cursor = VideoAreaRoot.Cursor;
        if (!ReferenceEquals(cursor, Cursors.Arrow) && !ReferenceEquals(cursor, Cursors.Hand)) return;

        VideoAreaRoot.Cursor = HitDanmakuTimestamp(pointInVideoArea) != null
            ? Cursors.Hand
            : Cursors.Arrow;
    }

    /// <summary>刚刚(600ms 内)是不是由"点弹幕时间点"消费过按下 —— 激活点击补偿必须让位。</summary>
    private bool JustHandledDanmakuSeek()
        => _danmakuSeekHandledAt >= 0 && Environment.TickCount64 - _danmakuSeekHandledAt < 600;

    /// <summary>
    /// 视频区左键按下。
    /// 手势优先级: 双击(全屏) > 长按(2x 快进) > 单击(播放/暂停)。
    ///
    /// WPF 的 ClickCount 在 Down 阶段就已经是 2, 但 Up 阶段同样是 2,
    /// 所以"双击"必须在 Down 里判定并置抑制标记, 让后面两次 Up 都不再排队单击动作。
    /// </summary>
    private void OnVideoAreaMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        // ★★★ 小窗的上边缘是它的"标题栏"(2026-11-28): 按住即拖动窗口。
        // ★ 必须排在 TryBeginEdgeResize 之前 —— 否则最上面 6px 会先被判成"拖上边缘改大小"。
        // ★ 左上/右上角与左右边缘仍让给缩放(用户反馈角上拖不动大小): 只有上边缘中部才是拖动区,
        //   压在缩放带上的按下会落到下面 TryBeginEdgeResize 去。
        // ★★★ 也必须排在**聆听态让路**之前(2026-12-13): 小窗里同时开着听视频时, 顶栏已收起,
        //   这条上边缘就是唯一能拖动窗口的地方 —— 先 return 会让小窗彻底拖不动
        //   (用户报"听视频小窗按上边缘拖不动")。它属于**窗口控件**, 不是视频区手势,
        //   所以放在聆听态闸门前面不违反那条"别把面板点击解释成播放/暂停"的规则。
        if (IsPointerOnMiniDragEdge)
        {
            var ht = HitTestResizeEdge();
            if (ht is not (HtLeft or HtRight or HtTopLeft or HtTopRight))
            {
                e.Handled = true;
                // 上一次单击的延迟播放/暂停与长按计时都要作废: 否则在 220ms 内接着按上边缘拖动,
                // 那颗单击定时器会在拖动途中把视频暂停掉(与 TryBeginEdgeResize 的收尾同理)。
                _singleClickTimer?.Stop();
                _longPressTimer?.Stop();
                StopActivationClickCompensation();
                BeginMiniWindowDrag();
                return;
            }
        }
        // ★★★ 聆听态: 整块画面被 ListenOverlay(音乐播放器面板)接管, 面板里全是可点控件
        //   (播放/暂停、±10 秒、进度条、倍速、音量…)。这层是**隧道**事件, 比面板里的按钮
        //   先跑 —— 不在这里让路的话, 每一次点面板都会先被记成"点了一下画面",
        //   松手 220ms 后再补一次播放/暂停:
        //     · 点播放键 = 暂停后又被自己播回来 ⇒ 用户看到的"点不动/无法暂停";
        //     · 点 +10 秒 = 跳转后 220ms 莫名暂停 ⇒ "快进会触发暂停"。
        //   面板自己的按钮有各自的 Click, 不需要视频区再解释一次。
        if (_isListenMode) return;
        // 落在窗口边缘缩放带里的按下是"拖边缘改大小", 不算视频区手势(见 TryBeginEdgeResize)
        if (TryBeginEdgeResize()) { e.Handled = true; return; }
        if (_mpv == null) return;
        // 点视频区会把焦点交给那层浮动覆盖窗口/原生视频窗口, 顺手把键盘焦点收回 WPF 树
        RestoreKeyboardFocus();
        // 点击控制栏(播放/清晰度/弹幕区域等)不作为视频区手势, 否则会误触发"单击暂停"
        if (ControlBar != null && ControlBar.IsMouseOver) return;
        // 跳过提示条上的点击(「撤回」按钮)同样不算视频区手势 ——
        // 它是覆盖层里除了控制栏之外唯一会吃掉左键的自绘元素, 不挡住就会"点撤回顺带切一次播放/暂停"。
        if (SkipNoticeBorder != null && SkipNoticeBorder.IsMouseOver) return;
        // 小窗的窗口控件上的按下同理(上边缘拖动带 / 还原 / 关闭各有各的处理,
        // 见 PlayerWindow.MiniWindow.cs)
        if (IsPointerOnMiniChrome) return;
        // ★ 弹层开着 ⇒ 这次按下属于浮层, 视频区手势**不起步**。
        //   这是整套防护的地基(见 _videoGestureActive 的说明): 不起步, 随后漏进来的
        //   那个孤立 Up 才会因为"没有配对 Down"而被丢掉。
        if (AnyPlayerPopupOpen) { _videoGestureActive = false; return; }
        // ★★ 播完页可见时, 这一下默认属于页面内容(推荐卡 / 动作按钮 / 滚动条), 不是视频区手势。
        //   必须不起步 ⇒ Up 时被当成"没有配对 Down"丢掉, 不会顺带触发
        //   "单击 = 重播"(用户点一张推荐卡却原地重播, 是这个页面最容易踩的坑)。
        //   ★ 不能 e.Handled = true: 按钮的 Click 要靠这次 Down/Up 配对, 吞掉就点不动了。
        //   ★★★ 2026-12-06 用户反馈「播完页双击无法进出全屏」: 播完页也要保留"双击 = 全屏切换"。
        //     只消费双击本身(不启动单击/长按), 并且只在**页面空白处**生效 —— 落在推荐卡/按钮上的
        //     双击仍原样交给按钮(第一下点击多半已经把用户带到新视频了, 不该再顺手切一次全屏)。
        if (_endPageVisible)
        {
            _videoGestureActive = false;
            _suppressSingleClick = false;
            if (e.ClickCount >= 2 && !IsEndPageInteractiveHit(e.OriginalSource as DependencyObject))
            {
                _suppressSingleClick = true;
                _singleClickTimer?.Stop();
                _longPressTimer?.Stop();
                _longPressFired = false;
                ToggleFullscreen();
                e.Handled = true;
            }
            return;
        }
        // ★★ 2026-12-12: 点在带「空降时间点」的弹幕上 ⇒ 直接跳到那个位置。
        //   必须排在正常手势起步之前 —— 否则这一次按下还会启动单击(暂停) / 长按(快进),
        //   松手时视频先暂停再被 seek, 用户会看到"卡一下"。
        //   ★ 不起步(_videoGestureActive=false) ⇒ 随后的 Up 会被当成"弹层余波"丢掉,
        //     不会再多排一次播放/暂停(与播完页那条同一个机制)。
        if (!_isLive && _mpv != null
            && HitDanmakuTimestamp(e.GetPosition(VideoAreaRoot)) is { } jumpMs)
        {
            _videoGestureActive = false;
            _singleClickTimer?.Stop();
            _longPressTimer?.Stop();
            // ★★ 必须撤掉"激活点击补偿"(见 PlayerWindow.VideoArea.cs 的 OnOverlayActivated):
            //   从别的程序切回来时, 这一下点击会先激活覆盖层窗口 —— 补偿计时器已经起跑,
            //   40ms 后看到"左键已松开"就会补一次播放/暂停。探针实测: 不撤的话
            //   "点了时间点, 视频跳过去又立刻暂停"。正常手势路径本来就会调这句,
            //   我们这个提前返回的分支同样要调。
            //   ★ 激活也可能发生在我们这一句**之后**(Windows 先派发按下再激活), 所以还要
            //     记时刻, 让补偿的两个入口都放行(见 JustHandledDanmakuSeek)。
            _danmakuSeekHandledAt = Environment.TickCount64;
            StopActivationClickCompensation();
            e.Handled = true;
            SeekToTimestamp(jumpMs);
            return;
        }
        // 正常手势起步 ⇒ 撤掉"激活点击补偿"(见 PlayerWindow.VideoArea.cs 的 OnOverlayActivated)
        StopActivationClickCompensation();
        // 记下"这一下是我起的" —— Up 里靠它识别弹层余波
        _videoGestureActive = true;

        // 双击: 立即全屏, 取消所有挂起的单击/长按动作, 并抑制后续 Up 的单击排队
        if (e.ClickCount >= 2)
        {
            _suppressSingleClick = true;
            _videoGestureActive = false;   // 这一下已被双击消费, 不再等 Up 配对
            _singleClickTimer?.Stop();
            _longPressTimer?.Stop();
            _longPressFired = false;
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        // 单击: 启动长按计时器, 单击的"播放/暂停"在 MouseUp 时延迟触发
        _suppressSingleClick = false;
        _longPressFired = false;
        _longPressTimer?.Stop();
        // ★ 直播没有"快进"这回事(StartFastForward 内部也有 _isLive 闸门) —— 不要起这个计时器。
        //   否则按住 500ms 会弹一句"倍速播放中", 而直播画面纹丝不动, 纯误导
        //   (2026-11-20, issue #98: 直播间里只允许控制栏按钮暂停, 手势一律不对直播起作用)。
        if (!_isLive)
        {
            _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _longPressTimer.Tick += (_, _) =>
            {
                _longPressTimer!.Stop();
                _longPressFired = true;
                // ★ 长按快进: 改倍速(SetRate)。为什么不用 seek 式、以及松手那点静音为何
                //   不值得用花招去治 —— 见 FastForwardRate 那段(含三个实测更糟的方案)。
                StartFastForward();
                // ★ 浮出提示(2026-10-13 用户要求): 长按快进是**无入口手势**,
                //   不提示的话用户只看到画面变快, 不知道发生了什么、也不知道松手会恢复。
                //   hold=true: 整个长按期间一直挂着, 松手时由 Up 那边换成"已恢复"并淡出。
                ShowSpeedHint("倍速播放中", hold: true);
                // 长按触发了, 不再触发单击
                _singleClickTimer?.Stop();
            };
            _longPressTimer.Start();
        }
    }

    /// <summary>视频区左键松开: 若是长按 → 恢复 1x; 否则延迟触发播放/暂停(给双击留窗口)</summary>
    private void OnVideoAreaMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        // ★ 聆听态: 这一下属于音乐播放器面板(见 Down 侧同一段说明), 原样放行给面板控件。
        if (_isListenMode) return;
        // ★★ 进度条拖动中(2026-11-20): 这次 Up 属于进度条, 必须原样放行。
        //   进度条捕获了鼠标, 而这里是**隧道**阶段的祖先 —— 比 Slider 自己的
        //   PreviewMouseLeftButtonUp 先跑。用户把指针拖出控制栏再松手时,
        //   ControlBar.IsMouseOver 已经是 false, 下面那句"没有配对 Down 的 Up"会把这次
        //   Up 当成弹层余波吞掉(Handled=true) ⇒ 进度条收不到松手 ⇒ _isSeeking 永远为真
        //   (进度条不再回写、控制栏不再自动隐藏)。所以这里必须先让路。
        if (_isSeeking) return;
        // ★★ 播完页可见时, 这次 Up 属于页面内容(按钮的 Click 靠 Down/Up 配对触发)。
        //   必须**不设 Handled** 直接放行: 下面那句"没有配对 Down 的 Up 一律吞掉"会把
        //   Handled 置 true, 而这是隧道阶段 —— 冒泡的 MouseLeftButtonUp 被抑制后,
        //   推荐卡/重播/点赞全部点不动(整页变成死的)。Down 那边已经不起步, 这里不必再管。
        if (_endPageVisible) return;
        // 与 Down 对称: 控制栏上的点击不触发单击暂停
        if (ControlBar != null && ControlBar.IsMouseOver) return;
        // 跳过提示条上的点击(「撤回」按钮)同样不算视频区手势 ——
        // 它是覆盖层里除了控制栏之外唯一会吃掉左键的自绘元素, 不挡住就会"点撤回顺带切一次播放/暂停"。
        if (SkipNoticeBorder != null && SkipNoticeBorder.IsMouseOver) return;
        // ★ 与 Down 对称: 小窗控件上的松开要原样放给它的按钮(Button 的 Click 靠这一次 Up 触发),
        //   在这里被当成"弹层余波"吞掉的话, 「还原」「关闭」就成了按不动的摆设。
        if (IsPointerOnMiniChrome) return;
        // ★★ 弹层余波(2026-10-13 第三轮修正, 前两轮都没修对):
        //   关闭清晰度/弹幕弹层那一次点击, Down 被弹层 HWND 吃掉, 只有 Up 漏进视频区。
        //   实测它到达时 IsOpen 已 false、Mouse.LeftButton 已 Released、Closed 还没来
        //   —— 三个"当前状态"信号全不可用(完整时间戳见 _videoGestureActive 的说明)。
        //   唯一可靠判据: **没有配对 Down 的 Up**。视频区手势由 Down 起步,
        //   没起步就来的 Up 必然是浮层漏过来的, 直接丢。
        //   不丢的后果有两个: 排一个"单击暂停"(收起列表视频自己暂停了);
        //   万一 Down 也漏进来, 长按计时器 500ms 后 SetRate(2.0) 无故快进。
        if (!_videoGestureActive) { e.Handled = true; return; }
        _videoGestureActive = false;

        _longPressTimer?.Stop();

        // 双击已被 Down 处理过(全屏), 这里直接吞掉, 绝不能再排一次播放/暂停
        if (_suppressSingleClick)
        {
            _suppressSingleClick = false;
            e.Handled = true;
            return;
        }

        // 长按结束: 恢复按下前的速率
        if (_longPressFired)
        {
            _longPressFired = false;
            // 恢复速率。★ 恢复到**按下前那个速率**(见 _rateBeforeFastForward), 不是写死 1x ——
            //   用户可能先用倍速按钮设了 1.5x。
            //   控制栏那颗倍速指示由 StopFastForward 一并改回原值(2026-11-21), 这里不要重复写。
            StopFastForward();
            // ★ 提示收场: 亮一下再淡出 —— 手势有始有终,
            //   用户才知道刚才那阵快进是自己按出来的、现在结束了。
            ShowSpeedHint(RestoredSpeedText(), hold: false);
            e.Handled = true;
            return;
        }

        // 单击延迟触发: 等一个双击判定窗口再执行播放/暂停。
        // 若这期间来了第二次点击, Down 里的 ClickCount>=2 分支会置 _suppressSingleClick
        // 并停掉本定时器, 因此双击不会同时触发暂停。
        _singleClickTimer?.Stop();
        _singleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer!.Stop();
            if (_suppressSingleClick) return;
            // 直播: 点画面不切播放/暂停(只认控制栏按钮), 见 Keyboard.cs 里空格那条说明。
            if (_isLive) return;
            OnPlayPauseClick(this, new RoutedEventArgs());
        };
        _singleClickTimer.Start();
    }

    /// <summary>
    /// 视频区右键按下: 只记下"这一下是我起的", 真正的动作在 Up(切换铺满窗口)。
    ///
    /// ★★ 2026-11-03 修复"右键收起视频详情页会错误触发 2 倍速":
    ///   之前这里挂过一条 500ms 长按计时器, 右键按住稍久就会 StartFastForward。
    ///   但右键的既定语义是"铺满窗口 / 收起右侧详情栏", 用户点它时按住的时间并不固定 ——
    ///   于是一次正常的收起动作只要稍慢就会莫名变成 2 倍速。
    ///   ⇒ 右键**不再参与**长按快进; 长按快进只保留在左键上(见 OnVideoAreaMouseLeftDown)。
    ///   两条手势的状态与计时器也因此彻底分开, 不再互相复位/抢用。
    /// ★ 与左键 Down 同款的成对判定(弹层余波防护)在这里照抄:
    ///   没有配对 Down 的 Up 一律丢弃, 这是唯一可靠的判据(见 AnyPlayerPopupOpen)。
    /// </summary>
    private void OnVideoAreaMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        // ★ 落在窗口边缘缩放带里就**不要**当成视频区手势, 但**也不能**调 TryBeginEdgeResize():
        //   它内部发的是 `WM_NCLBUTTONDOWN`(**左键**消息), 用右键去调等于"假装用户按了左键拖边框",
        //   会让系统进入模态缩放循环 —— 而那个循环等的是左键松开, 右键根本不会给它。
        //   ⇒ 这里只判断"在不在缩放带", 在就放行(交给窗口默认行为), 不启动任何东西。
        if (IsOnResizeEdge()) return;
        if (_mpv == null) return;
        RestoreKeyboardFocus();
        // 控制栏上的右键不算视频区手势(与左键同款理由)
        if (ControlBar != null && ControlBar.IsMouseOver) return;
        // 跳过提示条上的点击(「撤回」按钮)同样不算视频区手势 ——
        // 它是覆盖层里除了控制栏之外唯一会吃掉左键的自绘元素, 不挡住就会"点撤回顺带切一次播放/暂停"。
        if (SkipNoticeBorder != null && SkipNoticeBorder.IsMouseOver) return;
        if (IsPointerOnMiniChrome) return;
        // 播完页可见: 右键不该切"铺满窗口"(页面内容占满整个视频区, 那个开关在此时无意义)。
        // ★ 必须显式清 _rightGestureActive 并**不设 Handled**: 与 Down 侧其它早退分支一致,
        //   这次按下不算视频区手势, 后续那个 Up 会因为"没有配对 Down"被丢掉(不会误切铺满)。
        if (_endPageVisible) { _rightGestureActive = false; return; }
        // 弹层开着 ⇒ 这一下属于浮层, 不起步(地基, 见方法说明)
        if (AnyPlayerPopupOpen) { _rightGestureActive = false; return; }
        _rightGestureActive = true;
        e.Handled = true;   // 别让它冒泡成系统菜单
    }

    /// <summary>指针是否落在窗口边缘的缩放带上(只判断, 不启动缩放 —— 见 OnVideoAreaMouseRightDown)。</summary>
    private bool IsOnResizeEdge()
    {
        if (_isFullscreen || WindowState != WindowState.Normal) return false;
        return HitTestResizeEdge() != 0;
    }

    /// <summary>
    /// 视频区右键抬起: 切「铺满窗口 / 还原」(收起或展开右侧详情栏)。
    /// 没有配对 Down 的 Up 一律丢弃(那是弹层余波, 见 Down 的说明)。
    ///
    /// ★ 右键**不参与**长按快进(2026-11-03), 见 <see cref="OnVideoAreaMouseRightDown"/>。
    ///   所以这里不再检查 _longPressFired, 也不会误碰左键那条快进链。
    /// </summary>
    private void OnVideoAreaMouseRightUp(object sender, MouseButtonEventArgs e)
    {
        if (!_rightGestureActive) { e.Handled = true; return; }
        _rightGestureActive = false;
        if (_closing) return;
        // 播完页可见: 右键不切"铺满窗口"(与 Down 对称; 见 OnVideoAreaMouseRightDown)。
        if (_endPageVisible) return;
        // 走**同一个开关**(与顶栏按钮共享 _isFillWindow, 不复制逻辑)
        ToggleFillWindow();
        e.Handled = true;
    }

    /// <summary>鼠标离开视频区: 兜底, 防止按住时鼠标移出导致状态卡住</summary>
    private void OnVideoAreaMouseLeave(object sender, MouseEventArgs e)
    {
        _longPressTimer?.Stop();
        _singleClickTimer?.Stop();
        _suppressSingleClick = false;
        // ★ 手势状态一并复位: 鼠标移出去了, 这一次按下就不再属于视频区,
        //   之后即使漏一个 Up 进来也会因为"没有配对 Down"被正确丢掉。
        _videoGestureActive = false;
        // 激活点击补偿也一并撤掉: 指针已经离开视频区, 这一下不再属于它
        StopActivationClickCompensation();
        // 右键那一路同样复位: 按下后拖到视频区外再松手, Up 不会再来 ——
        // 不复位的话下一次孤立的 Up 会被误当成"配对成功"而切一次铺满。
        _rightGestureActive = false;
        if (_longPressFired)
        {
            _longPressFired = false;
            // 同 Up 那条路: 恢复按下前的速率(见 _rateBeforeFastForward)
            StopFastForward();
            // ★ 兜底路径也要收掉提示: 鼠标移出时 Up 不会再来了,
            //   不在这里收的话提示会一直挂在屏幕上(用户报过同类"提示不消失")。
            ShowSpeedHint(RestoredSpeedText(), hold: false);
        }
        // 兜底: 万一手势态已经乱了(比如 _longPressFired 被别处清掉), 快进态也不能留着。
        // ★ 用 CancelFastForward 时先判 _isFastForwarding: 上面那条分支刚播过「已恢复」,
        //   无条件收浮层会把那条收场提示立刻掐掉。
        if (_isFastForwarding) CancelFastForward();
        // 离开视频区: 播放中直接藏(倒计时都不用等), 暂停时保持常显
        if (ShouldHideControls()) HideControls();
    }

    // ------------------------------------------------------------ 控制栏自动隐藏

    /// <summary>
    /// 控制栏从有鼠标活动到自动隐藏的等待时长。
    /// ★ 2026-12-13 从 2400 收到 1800: 用户要求"减轻控制栏对画面的侵入性" —— 显示态本身
    ///   已经减负(去外发光/收尺寸), 停留时间也一起收短, 看片时画面更快回到干净状态。
    ///   再短就会"刚移过去就没了", 影响操作; 觉得急就只改这一个常量。
    /// </summary>
    private static readonly TimeSpan ControlsHideDelay = TimeSpan.FromMilliseconds(1800);
    private DispatcherTimer? _controlsHideTimer;
    private bool _controlsHidden;

    /// <summary>
    /// 视频区有鼠标移动 → 立即显示控制栏并重置倒计时。
    /// ControlBar 就挂在这个视频区 Grid 里(同一个 ForegroundWindow 浮层), 所以鼠标压在
    /// 控制栏上时 MouseMove 也会一路冒泡到这里 —— 不会被自己藏掉。
    /// </summary>
    private void OnVideoAreaMouseMove(object sender, MouseEventArgs e)
    {
        // ★★ 2026-12-06 用户反馈「播完页无法呼出播放进度条」: 播完页同样要能唤出控制栏。
        //   播完页把整块视频区盖住之后, 之前为了不遮挡页面内容把这一条也禁掉了 —— 结果
        //   用户想拖回去重看一段时没有任何入口, 只能点重播从头来。现在照常"移动即显示"
        //   并重置自动收起计时; 与播放态的唯一区别在隐藏判据上(见 ShouldHideControls):
        //   播完页不在播放, 必须靠"鼠标静止后自动收起", 否则控制栏会永久压在页面上。
        if (_controlsHidden) ShowControls();
        if (ShouldHideControls()) StartControlsHideCountdown();
        else _controlsHideTimer?.Stop();
        // 靠近窗口边缘时把指针换成缩放箭头(见 UpdateVideoAreaResizeCursor)
        UpdateVideoAreaResizeCursor();
        // 悬停在带空降时间点的弹幕上时换成手型(见 UpdateDanmakuTimestampCursor)
        UpdateDanmakuTimestampCursor(e.GetPosition(VideoAreaRoot));
    }

    /// <summary>
    /// 播完页上这次点击是否落在可交互控件上(推荐卡 / 动作按钮 / 滚动条)。
    /// ★ 只给「双击切全屏」做判据: 落在按钮上的双击属于按钮自己 —— 否则用户双击一张推荐卡
    ///   会在"跳到新视频"的同时切一次全屏(第一下点击多半已经触发跳转了)。
    /// </summary>
    private static bool IsEndPageInteractiveHit(DependencyObject? source)
    {
        if (source == null) return false;
        if (VisualTreeUtil.FindAncestor<ButtonBase>(source) != null) return true;
        if (VisualTreeUtil.FindAncestor<ScrollBar>(source) != null) return true;
        return false;
    }

    /// <summary>现在是否处于"应该隐藏控制栏"的状态: 播放中 / 播完页静止后自动隐藏。</summary>
    private bool ShouldHideControls()
    {
        if (_closing || _mpv == null) return false;
        // ★ 播完页不在播放, 但控制栏是用户自己唤出来的, 必须能在鼠标静止后自动收起 ——
        //   否则它会一直压在页面底部(这正是以前在这里加"播完页禁止唤出"的原因, 治标不治本)。
        //   其它非播放态(暂停 / 未起播)保持常显: 用户多半正要操作。
        if (!EngineIsPlaying && !_endPageVisible) return false;
        if (QualityPopup != null && QualityPopup.IsOpen) return false;
        if (DanmakuAreaPopup != null && DanmakuAreaPopup.IsOpen) return false;
        if (SpeedPopup != null && SpeedPopup.IsOpen) return false;
        if (SubtitlePopup != null && SubtitlePopup.IsOpen) return false;   // 字幕弹层开着别藏(2026-11-15)
        if (IsDanmakuSendPanelOpen) return false; // 正在发弹幕别把入口/面板藏了(2026-12-12)
        if (ChapterPopup != null && ChapterPopup.IsOpen) return false;     // 章节弹层同理(2026-11-21)
        if (_isSeeking) return false;                       // 拖进度条时别藏
        if (ControlBar.IsMouseOver) return false;           // 鼠标停在控制栏上(即使不动)也别藏
        if (LoadingOverlay != null && LoadingOverlay.Visibility == Visibility.Visible) return false;
        return true;
    }

    private void StartControlsHideCountdown()
    {
        if (!ShouldHideControls()) { _controlsHideTimer?.Stop(); return; }
        if (_controlsHideTimer == null)
        {
            _controlsHideTimer = new DispatcherTimer { Interval = ControlsHideDelay };
            _controlsHideTimer.Tick += (_, _) =>
            {
                _controlsHideTimer.Stop();
                // Tick 时状态可能已变(暂停/弹层开了): 不满足就再等下一轮鼠标活动
                if (ShouldHideControls()) HideControls();
            };
        }
        _controlsHideTimer.Stop();
        _controlsHideTimer.Start();
    }

    private void HideControls()
    {
        // 聆听态由 ListenOverlay 接管鼠标; 控制栏已收起, 再走自动隐藏会把光标藏掉。
        if (_isListenMode) return;
        if (_controlsHidden || _closing) return;
        _controlsHidden = true;
        _controlsHideTimer?.Stop();
        ControlBar.IsHitTestVisible = false;   // 隐形时不能再吃视频区的点击/滚轮
        // ★ 播完页上必须保留箭头: 整页都是可点内容, 把指针设成 None 等于"摸黑点卡片"。
        //   (ShowEndPage 也是把光标设成 Arrow; 这里不特判会在自动收起那一刻把指针藏掉。)
        VideoAreaRoot.Cursor = _endPageVisible
            ? System.Windows.Input.Cursors.Arrow
            : System.Windows.Input.Cursors.None;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0,
            TimeSpan.FromMilliseconds(180))
        { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
        ControlBar.BeginAnimation(OpacityProperty, fade);
        ControlBar.Opacity = 0;

        // 2026-11-14(重绘): 淡出的同时向下沉 8px —— 像"滑走"而不是原地变透明, 观感更连贯。
        // ★ FillBehavior.Stop: 动画一结束 Y 就回到基准值 0 —— 此刻已经全透明, 看不出跳回。
        if (ControlBarShift != null)
        {
            var down = new System.Windows.Media.Animation.DoubleAnimation(0, 8,
                TimeSpan.FromMilliseconds(180))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            ControlBarShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, down);
        }

        // 底部进度线: 控制栏淡出下沉的同时淡入(2026-12-19)。播完页/聆听态由状态判据挡住。
        RefreshMiniProgressVisibility(animate: true);
    }

    private void ShowControls()
    {
        if (_isListenMode) return;
        _controlsHideTimer?.Stop();
        if (!_controlsHidden)
        {
            // 没藏着也要确保可见(动画/其它路径可能把透明度留成中间值)
            if (ControlBar.Opacity < 1) { ControlBar.BeginAnimation(OpacityProperty, null); ControlBar.Opacity = 1; }
            ControlBar.IsHitTestVisible = true;
            VideoAreaRoot.Cursor = System.Windows.Input.Cursors.Arrow;
            // 没在隐藏态也收一下底部进度(例如刚退出聆听、或被别的路径直接调到这里)。
            RefreshMiniProgressVisibility(animate: true);
            return;
        }
        _controlsHidden = false;
        VideoAreaRoot.Cursor = System.Windows.Input.Cursors.Arrow;
        ControlBar.BeginAnimation(OpacityProperty, null);
        ControlBar.Opacity = 1;
        ControlBar.IsHitTestVisible = true;

        // 从下方 8px 处滑回原位(与 HideControls 的下沉对称)
        if (ControlBarShift != null)
        {
            ControlBarShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
            ControlBarShift.Y = 0;
            var up = new System.Windows.Media.Animation.DoubleAnimation(8, 0,
                TimeSpan.FromMilliseconds(180))
            {
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            ControlBarShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, up);
        }

        // 控制栏回来, 底部进度线让位(2026-12-19): 淡出后 Collapsed。
        RefreshMiniProgressVisibility(animate: true);
    }

    // ------------------------------------------------------------ 缓存当前视频

    private void OnCacheClick(object sender, RoutedEventArgs e)
    {
        if (_closing || string.IsNullOrEmpty(_currentBvid)) return;
        // 与卡片右键"下载视频"同一条链路: 弹选择窗(清晰度 + 保存位置) → 后台下载。
        // ★ 下载是**一次性**动作(不像点赞可来回切), 所以这里等结果、成功后把按钮染成绿色
        //   并换成"已下载" —— 设计稿 v4 第 07 节把下载归为"拿走"这一组, 色相是绿。
        //   失败/取消不动按钮(保持中性), 有对话框自己的提示兜底。
        var bvid = _currentBvid;
        _ = DownloadFromPlayerAsync(bvid);
    }

    /// <summary>下载并收尾按钮状态(见 OnCacheClick)。</summary>
    private async Task DownloadFromPlayerAsync(string bvid)
    {
        try
        {
            // ★ 传当前实际清晰度做默认档、传当前 cid(播放器手里就有, 不用再查详情),
            //   这样用户"看着 1080P 点下载"时菜单里默认就是 1080P。
            // ★ 分 P 列表也一并传入: 下载窗据此支持多选, 不必再查一次详情。
            var episodes = _pages
                .Where(page => page.Cid > 0)
                .Select(page => new DownloadEpisode
                {
                    Index = page.Page > 0 ? page.Page : _pages.IndexOf(page) + 1,
                    Cid = page.Cid,
                    Title = page.DisplayTitle,
                    DurationMs = page.DurationSec > 0 ? page.DurationSec * 1000L : 0
                })
                .ToList();
            var saved = await DownloadActions.ShowAndDownloadAsync(
                bvid, _currentCid, VideoTitleText.Text, _currentQn, this, _coverUrl,
                episodes.Count > 1 ? episodes : null, _currentCid);
            if (_closing) return;
            // 期间用户可能已经换片: 只给"还是当前这条"的按钮点绿
            if (saved.Count > 0 && string.Equals(bvid, _currentBvid, StringComparison.Ordinal))
                MarkCacheDownloaded();
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>
    /// 把下载按钮标成"已下载"(绿)。
    /// ★ 走 UpdateActionCounts 收口, 不在这里自己刷颜色 —— 否则"绿色"会有两个出口,
    ///   迟早出现"这里绿了那里又灰回去"。
    /// </summary>
    private void MarkCacheDownloaded()
    {
        _cacheDownloaded = true;
        UpdateActionCounts();
        if (BtnCache != null) BtnCache.ToolTip = "已下载";
    }

    // ------------------------------------------------------------ 弹幕

    // --- 弹幕轨道状态(消除重叠的核心) ---
    //
    // 旧实现每条弹幕都 Rand.Next 取一个纵坐标, 弹幕一多必然层层叠在一起。
    // 现在把显示区域切成固定高度的"泳道"(lane), 每条滚动弹幕占据一条泳道;
    // 分配时选择"最早可用"的泳道, 并校验与同泳道前一条弹幕的间距,
    // 保证同一泳道里后一条不会追上(追尾)前一条。
    private double _laneHeight = DefaultLaneHeight();   // 单条泳道高度(随字号联动)
    private double[]? _laneFreeAt;                 // 每条泳道的"可用时间点"(秒, 播放时间轴)
    private double[]? _laneLastWidth;              // 每条泳道最后一条弹幕的宽度
    private double _lastLaneCalcWidth;             // 上次计算泳道时的画布宽度(尺寸变化时重算)
    private double _lastLaneCalcHeight;

    // ---- 外观三项(不透明度 / 字号 / 速度), 2026-10-12 新增 ----
    //
    // ★ 三者的落点各不相同, 所以各有各的重算代价, 别一股脑"改了就清画布":
    //   · 字号    → 改字号必须**重建泳道**: 泳道高是字号推出来的, 不重建的话
    //               新弹幕按新字号画、泳道却还是旧高度, 弹幕就会上下叠在一起
    //               (这正是 DanmakuLaneRatio 那条注释要防的历史 bug)。
    //   · 速度    → 横穿时长变了, 泳道的"可用时间"与追尾校验全部作废, 也必须重建,
    //               否则新弹幕会被按旧速度判成"追上了前一条"而被整批丢弃。
    //   · 不透明度 → 只改基线透明度, 不影响布局, 因此可以**就地改**, 不必清屏;
    //               这一条对"用户正在拖滑杆"很关键 —— 拖一次就闪一次是不能接受的。
    private double _danmakuFontSize = DefaultFontSize();     // 当前实际字号
    private double _danmakuOpacity = 0.8;                    // 基线不透明度 0~1
    private int _danmakuSpeedLevel = 2;                      // 速度档位
    private double _danmakuScrollSeconds = Helpers.DanmakuMotion.ScrollSeconds(2);  // 滚动横穿时长
    private double _danmakuFixedSeconds = Helpers.DanmakuMotion.FixedSeconds(2);    // 固定停留时长

    /// <summary>
    /// 弹幕字体(2026-11-14 新增): 跟随全局界面字体(Helpers.UiFont)。
    /// ★ 必须显式设到每条弹幕的 TextBlock 上(见 AddDanmaku): 弹幕层在 LibVLC 的独立浮层
    ///   可视树里, 不跟 FluentWindow 的字体继承走。
    /// ★ 与字号同一类是**设置驱动的派生量**: 字体变了字宽就变, 泳道追尾校验失效,
    ///   所以 ApplyDanmakuLook 把它归入"清屏重建"那一档。
    /// </summary>
    private FontFamily _danmakuFont = Helpers.UiFont.Current;

    /// <summary>
    /// 是否给弹幕加**半透明圆角胶囊底衬**(2026-11-05 新增)。
    ///
    /// ★ 默认**关**(2026-12-14 用户定稿: 默认走「重墨」描边, 不再垫胶囊);
    ///   打开就是 2026-11-05 加回来的半透明圆角底衬, 关闭是 2026-10-07 之后的纯文字观感。
    /// ★ 它是**用户偏好** ⇒ 必须登记在 PersistentFields 里(换片保持),
    ///   否则启动自检会点名, 且换片后设置会被重置。
    /// </summary>
    private bool _danmakuPill = false;

    /// <summary>
    /// 弹幕文字的墨色效果(2026-12-14 新增): 重墨 / 描边 / 45°投影 / 关。
    ///
    /// ★ 它是**用户偏好**, 由 ApplyDanmakuLook 从全局设置同步; 换片时不清(PersistentFields)。
    /// ★ 切换效果要清屏重建: 在飞的那些要么是 TextBlock(关)、要么是带旧粗细的几何控件,
    ///   就地改不了 —— 见 ApplyDanmakuLook 的分档。
    /// </summary>
    private DanmakuTextEffect _danmakuTextEffect = DanmakuTextEffects.Default;

    /// <summary>
    /// 同步弹幕外观滑杆时的回灌保护。
    /// 见 <see cref="UpdateDanmakuLookTexts"/>: 赋 Value 会触发 ValueChanged。
    ///
    /// ★★★ 初值必须是 **true**(2026-10-30 修"弹幕字号/覆盖面永远回到默认"):
    ///   XAML 里四个滑杆都写了初始 `Value`(25 / 80 / 100 / 2) 且挂了 `ValueChanged` ——
    ///   `InitializeComponent()` 装载这些初始值时会**立刻触发**四个处理器, 把用户的设置
    ///   覆写成默认值。构造函数后面再从设置里读, 读到的已经是刚被覆写的 25/80/100/2。
    ///   闸门从一开始就关着, 等构造函数把滑杆同步成用户的真实设置后才打开。
    /// </summary>
    private bool _syncingDanmakuLook = true;

    /// <summary>基准弹幕字号(倍率 100% 时的值)</summary>
    private const double DanmakuBaseFontSize = 24;

    private static double DefaultFontSize() => DanmakuBaseFontSize;

    /// <summary>
    /// 默认泳道高(字号 × 系数)。字段初始化器要用到, 所以给个静态入口。
    ///
    /// ★ 按"**关胶囊**"算(2026-12-14 用户定稿默认: 底衬关 + 重墨描边): 这个值只是给
    ///   "设置还没读进来之前"的极短窗口用的 —— 真正生效的泳道高由 ApplyDanmakuLook
    ///   无条件同步(它必须无条件, 否则设置等于默认值时会早退, 泳道高就停在旧值上)。
    /// </summary>
    private static double DefaultLaneHeight()
        => Helpers.DanmakuMotion.LaneHeight(DanmakuBaseFontSize, pill: false);


    // ★★★ 滚动/固定弹幕的时长不再是常量(2026-10-12 加了「弹幕速度」设置),
    //   改为按当前档位算出来存在 _danmakuScrollSeconds / _danmakuFixedSeconds,
    //   见 Helpers.DanmakuMotion.ScrollSeconds / FixedSeconds(那边是纯函数, 可单测)。
    //   ★ 下面所有用旧常量名的地方都必须换成实例字段 —— 漏一处就是"速度滑块拖了没反应"。
    // 屏幕上的滚动弹幕上限(内存/渲染保护)
    private const int MaxOnScreenDanmaku = 80;

    /// <summary>基准弹幕字号(2026-10-11 用户要求"弹幕字体调大一些": 18 → 24)。</summary>
    /// <remarks>
    /// 原来这个值直接写在 AddDanmaku 里, 而泳道高 _laneHeight 又另写了一个 28 ——
    /// 两个数没有任何关联, 调字号必得漏掉泳道, 于是弹幕上下压在一起。现在两者都由
    /// <see cref="Helpers.DanmakuMotion.LaneHeight"/> 推出来, 改字号只需要改这一处。
    /// ★ 2026-10-12 起它不再是"写死的值", 而是 100% 档位的基准, 实际字号
    ///   = 本值 × (用户的字号百分比 / 100), 见 <see cref="_danmakuFontSize"/>。
    /// ★ 2026-10-13 删掉了这里的别名常量 `DanmakuFontSize`(它只是 = DanmakuBaseFontSize,
    ///   全项目无引用): 两个名字指同一个值, 改字号时"该改哪一个"会让人停一下。
    ///   真正的定义在文件上方(见 DanmakuBaseFontSize)。
    /// </remarks>
    //
    // ★ 泳道高系数本身搬到了 Helpers/DanmakuMotion.cs(LaneRatio / PillLaneRatio):
    //   2026-11-05 加"胶囊底衬"后, 泳道高要看**有没有底衬**取两个不同的系数,
    //   而这个值必须能被探针单独验(见 .probes/bd-probe-danmaku), 放在窗口里就没法测。

    // ---- 在飞的弹幕(位移由**视频时钟**驱动, 不再用 WPF 动画) ----
    //
    // ★★★ 2026-10-11 用户报"视频暂停时弹幕不动"——原话是"视频暂停时弹幕不动"(即要停),
    //   根因是原来用 DoubleAnimation 起滚动: WPF 动画走合成线程 + 墙钟, 与播放器状态无关。
    //
    //   为什么没有用"暂停动画"来修(这的路子全都实测堵死, 见 .probes/bd-probe-animfreeze):
    //     · Animation / AnimationStorage / AnimationClock 全是 internal, 外部拿不到;
    //     · SpeedRatio 只在 AnimationTimeline 上, 而 CreateClock() 返回的基类时钟上没有它
    //       ⇒ "begin 之后再回来改 SpeedRatio"在公开 API 里根本走不通;
    //     · 唯一公开的暂停入口 Storyboard.Pause, 在"动画挂在 Border 的 RenderTransform 上"
    //       这种写法下实测**静默无效**(GetCurrentTime 直接报"Storyboard 未应用到该对象")。
    //
    //   所以改成: 每帧从 EngineTimeMs 取真实媒体时间, 自己算该到哪儿。
    //   这样"暂停"根本不是一个需要处理的状态 —— 媒体时间不前进, 弹幕自然就不动;
    //   顺带还白送了 seek(清表重建)与拖进度条时的正确重同步。
    private readonly List<FlyingDanmaku> _flying = new();
    private bool _danmakuClockAttached;

    // ---- 弹幕时钟: Stopwatch 走时 + 低频校准(2026-11 修"弹幕滑动很卡, 几帧几帧地跳") ----
    //
    // ★★★ 第一版是**每帧**直接读 `EngineTimeMs`(还多读了一次 `EngineLengthMs` 判断有没有媒体)。
    //   那是两次**跨语言边界的原生调用 × 每帧 60 次** = 每秒 120 次 P/Invoke,
    //   足以把渲染回调拖慢 ⇒ 用户看到的就是"弹幕几帧几帧地跳"。
    //   ★ 教训: `CompositionTarget.Rendering` 里**一次原生调用都不能有**。
    //     判"是不是还在放媒体"这类检查更不能放这里 —— 它每帧都跑, 哪怕它自己认为很便宜。
    //   ⇒ 改成: 用 `Stopwatch` 自己走时(纯本地), 只在 `OnMpvTimeChanged`(约 4Hz)校准一次,
    //     暂停/恢复由 `_mp.Paused` 冻结/解冻。既零 P/Invoke, 又跟得上真实媒体时间
    //     (seek 会在下一个 TimeChanged 立刻纠偏)。
    private readonly Stopwatch _dmWatch = Stopwatch.StartNew();
    /// <summary>上次校准到的媒体时间(秒)</summary>
    private double _dmClockMedia;
    /// <summary>校准那一刻 <see cref="_dmWatch"/> 的毫秒读数 —— 走时的起点</summary>
    private long _dmClockStamp;
    /// <summary>是否在走时。暂停/未播放时为 false, 此时弹幕时钟就是 _dmClockMedia</summary>
    private bool _dmClockRunning;

    /// <summary>
    /// 当前时钟是不是**直播模式**(2026-11-17 新增)。
    ///
    /// ★ 直播模式下**不接受** `EngineTimeMs` 校准 —— 见 <see cref="StartLiveDanmakuClock"/> 的说明。
    /// ★ 它描述的是"这一路片源的时钟来源", 因此换片时必须复位(由 StopLiveDanmaku 清)。
    /// </summary>
    private bool _dmClockLive;

    /// <summary>
    /// 走时期间的**播放倍速**。外推必须乘上它, 否则倍速播放时弹幕会一顿一顿。
    ///
    /// ★★★ 2026-10-12 修用户报的"倍速下弹幕滑动不连贯、卡顿":
    ///   弹幕时钟是"校准点 + 墙钟流逝"外推出来的, 而**媒体时间在 2 倍速下走得比墙钟快一倍**。
    ///   乘 1.0 的话外推值始终落后真实媒体时间, 每约 250ms 被校准强行拉回一次 ——
    ///   表现就是弹幕匀速前进一小段、然后**突然跳**一截, 即"不连贯/卡顿"。
    ///   倍速越大越明显(0.5x 则反过来, 外推跑太快、每次校准往回拽)。
    ///
    /// ★ 取值时机: 每次校准(<see cref="CalibrateDanmakuClock"/>)时读一次 `EngineRate` ——
    ///   那是约 4Hz 的低频事件, 一次原生调用不心疼; 而这里(逐帧路径)必须是**纯本地字段读取**。
    ///   切换倍速后最迟 250ms 内就会被下一次校准刷新, 肉眼看不出来。
    private double _dmClockRate = 1.0;

    /// <summary>
    /// 当前弹幕时钟(媒体秒)。每帧调用, **零原生调用** —— 只做一次 Stopwatch 读数 + 一次乘加。
    ///
    /// ★ 算式本体在 <see cref="Helpers.DanmakuMotion.Extrapolate"/> 里(纯函数, 探针可断言) ——
    ///   这里只负责"取当前墙钟读数"这一步, 保持热路径不碰任何非托管资源。
    /// </summary>
    private double DanmakuClock() => _dmClockRunning
        ? Helpers.DanmakuMotion.Extrapolate(
            _dmClockMedia, (_dmWatch.ElapsedMilliseconds - _dmClockStamp) / 1000.0, _dmClockRate)
        : _dmClockMedia;

    /// <summary>
    /// 用播放器推来的真实媒体时间校准一次(顺带把走时起点重置到"现在")。
    /// 只在 <c>OnMpvTimeChanged</c> 里调 —— 那是约 4Hz 的低频事件, 一帧一次的原生调用在这里不心疼。
    /// </summary>
    private void CalibrateDanmakuClock(double mediaSeconds)
    {
        // ★★★ 直播**不校准**(2026-11-17 修"直播弹幕位移卡顿"):
        //   点播的 `EngineTimeMs` 是精确到毫秒、连续推进的时间轴, 拿它校准只会消掉外推误差。
        //   而直播流的时间轴是**按块上报、带抖动、缓冲后会前跳**的 —— 每次校准都等于把
        //   外推值硬拽一下, 而校准是 2Hz(见 UpdateProgressUi 的直播分支), 于是弹幕就是
        //   "匀速走一小段 → 突然跳一截", 也就是用户看到的卡顿。
        //   直播弹幕本来就是"到达即显示", 没有时间轴语义, 位移只需要一个**单调平滑的墙钟**;
        //   暂停/恢复由 SetDanmakuClockRunning 冻结/续跑。所以这里直接忽略媒体时间。
        if (_dmClockLive) return;

        // ★★★ 软校准(2026-11-17 修"弹幕滑动几帧几帧地跳"):
        //   原来这里直接把 _dmClockMedia 赋成实测值 —— 每 4Hz 硬拽一次, 于是"匀速走一段
        //   → 突然跳一截"。现在只吃掉偏差的一部分(见 DanmakuMotion.Calibrate):
        //   小偏差不动, 中等偏差按 25% 收敛, 超过 1.5s 视为 seek 直接对齐。
        //   ★ 偏差要用"此刻的外推值"来算, 不能用 _dmClockMedia —— 两者差着一次 Stopwatch
        //     走时, 拿旧基准算会让每次校准都残留一点, 收敛永远差一口气。
        var current = DanmakuClock();
        _dmClockMedia = Helpers.DanmakuMotion.Calibrate(current, mediaSeconds);
        _dmClockStamp = _dmWatch.ElapsedMilliseconds;
        // ★ 顺便刷新倍速(这里读原生 Rate 是低频路径, 不违反"逐帧零 P/Invoke"那条铁律)。
        //   Rate 偶尔会返 0(切换/初始化的一瞬), 那时按 1x 走, 别让外推停摆。
        var rate = EngineRate;
        _dmClockRate = rate > 0 ? rate : 1.0;
        _dmClockRunning = true;
    }

    /// <summary>
    /// 切到**直播时钟模式**(2026-11-17 新增): 只走墙钟外推, 不再被直播的媒体时间硬拽。
    ///
    /// ★ 必须在 <c>Playing</c> 里调用, 而不是等 500ms 的进度心跳:
    ///   进直播间时 `_dmClockRunning` 还是 false, 而直播弹幕的上屏条件是
    ///   <c>EngineIsPlaying &amp;&amp; _dmClockRunning</c>(见 OnLiveDanmakuPumpTick) ——
    ///   不在这里把它立起来, 起播后的头几百毫秒收到的弹幕就只进右侧列表、不上屏,
    ///   这正是用户说的"进直播间要等一会才出现弹幕"。
    ///
    /// ★ 顺序: **先**刷新倍速, 再 SetDanmakuClockRunning。后者会以"此刻所见"落定基准
    ///   (位置连续, 不会把在飞弹幕甩到右边缘); 而倍速必须在此之前定下来 ——
    ///   否则从 2x 的点播切进 1x 的直播时, 时钟会按旧倍速走(直播没有校准来纠偏, 会一直快一倍)。
    /// </summary>
    private void StartLiveDanmakuClock()
    {
        if (_closing || _mpv == null || !_isLive) return;

        _dmClockLive = true;
        // 直播没有倍速调节(StartFastForward 对直播直接返回), 但 Rate 是 MediaPlayer 的属性、
        // 不随 Media 重置 —— 上一条点播留下的 2x 会原样带进来, 所以这里必须显式读一次。
        float rate;
        try { rate = EngineRate; }
        catch { rate = 1.0f; }          // 原生对象可能已失效
        _dmClockRate = rate > 0 ? rate : 1.0;

        SetDanmakuClockRunning(true);
        // SetDanmakuClockRunning 在"本来就在走"时会早退, 这里兜一次底,
        // 保证上屏条件里的 _dmClockRunning 一定为真。
        _dmClockRunning = true;
    }

    /// <summary>
    /// 暂停/恢复时冻结/解冻弹幕时钟。
    ///
    /// ★★★ **暂停时必须冻结在"当前外推值", 不能直接读 `EngineTimeMs`**(2026-11-11 用户报
    ///   "暂停时弹幕会突然向后移动一点"): 校准是约 4Hz 的 TimeChanged 驱动的, 两次校准之间
    ///   弹幕钟按墙钟外推; 若外推快于实际播放(缓冲/掉帧时 TimeChanged 间隔被拉长), 冻结那一刻
    ///   `EngineTimeMs` 就落后于外推值 ⇒ 弹幕整体回跳一小段。冻结语义应当是"停在此刻所见",
    ///   即当前的 DanmakuClock() 读数, 而不是重新取一次媒体时间。
    /// ★ 恢复时**也**以暂停时的冻结值为基准直接续跑, 不重新读 `EngineTimeMs`:
    ///   暂停没 seek 的话两者本就几乎相等, 而读 `EngineTimeMs` 若略小于冻结值,
    ///   恢复瞬间弹幕又会回跳一次(与暂停回跳同机理)。真正需要纠偏的场景(seek)
    ///   由 TimeChanged → CalibrateDanmakuClock 在 250ms 内自然收敛, 不必抢这一帧。
    /// </summary>
    private void SetDanmakuClockRunning(bool running)
    {
        if (running == _dmClockRunning || _closing || _mpv == null) return;
        // 两侧都不额外取媒体时间: 冻结取"此刻所见", 恢复从"冻结处"续跑。
        // 基准重置到"现在"是必须的 —— Stopwatch 一直在走, 不重置恢复瞬间会前跳一大段。
        _dmClockMedia = DanmakuClock();
        _dmClockStamp = _dmWatch.ElapsedMilliseconds;
        _dmClockRunning = running;
    }

    /// <summary>
    /// 倍速刚被改变时立刻同步弹幕时钟的倍速(而不是等下一次 4Hz 校准)。
    ///
    /// ★ 为什么需要它: <see cref="_dmClockRate"/> 是在校准里刷新的, 而校准约 250ms 一次。
    ///   用户点"倍速"那一瞬到下一次校准之间, 弹幕仍按旧倍速外推 —— 2x 时约 250ms 的
    ///   位置偏差, 下一次校准会**突然拽回去**, 那一顿仍然看得见。
    ///   ★ 做法与暂停/恢复同款: 先把当前外推值**落定**(重置基准), 再换速率 ——
    ///     这样位置连续, 只是速度从这一刻起变了, 不会有跳变。
    ///   ★ 必须在**改 Rate 之前**调用: 否则读到的还是旧速率, 等于没换。
    /// </summary>
    private void SyncDanmakuClockRate(float newRate)
    {
        if (_closing || _mpv == null) return;
        // 先把"此刻所见"落成新的校准点(位置连续), 再换速率
        _dmClockMedia = DanmakuClock();
        _dmClockStamp = _dmWatch.ElapsedMilliseconds;
        _dmClockRate = newRate > 0 ? newRate : 1.0;
    }

    /// <summary>屏幕上正在飞的一条弹幕</summary>
    private sealed class FlyingDanmaku
    {
        public Border Element = null!;
        public TranslateTransform Translate = null!;
        /// <summary>上屏那一刻的媒体时间(秒)。位移 = f(当前媒体时间 - 它)</summary>
        public double SpawnClock;
        /// <summary>滚动: 横穿总时长。固定: 停留总时长。</summary>
        public double TotalSeconds;
        /// <summary>滚动弹幕自身宽度(用于算"完全离开左侧"的位置)</summary>
        public double Width;
        /// <summary>true = 顶部/底部固定弹幕(不动横向, 只按时间淡出)</summary>
        public bool IsFixed;

        /// <summary>
        /// 这条弹幕正文里的空降时间点(毫秒, null = 没有)。点击命中后跳到这里。
        /// ★ 记在"在飞条目"上而不是 Border.Tag: 命中判定本来就是按在飞条目算几何的,
        ///   放一起时生命周期天然一致(弹幕离场时随条目一起丢掉)。
        /// </summary>
        public long? TimestampMs;
    }

    // 顶部/底部固定弹幕的占用时间表(避免固定在同一个位置互相压住)
    private readonly List<(double until, int slot)> _topSlots = new();
    private readonly List<(double until, int slot)> _bottomSlots = new();

    /// <summary>
    /// 判定"弹幕游标"与播放位置之间有多大的时间错位才算失配(秒)。
    ///
    /// 取 1.5: 正常播放时游标最多落后一个心跳(TimeChanged 通常 0.25~0.5s 一跳),
    /// 远小于这个阈值, 所以绝不会误判成 seek; 而真实 seek 的错位是"几秒到几分钟"量级。
    /// </summary>
    private const double DanmakuCursorToleranceSec = 1.5;

    /// <summary>
    /// 游标是否已与播放位置失配 —— 失配了就该重新二分定位。
    ///
    /// 游标 <c>_indexInLib</c> 的不变式是"指向第一条还没发出去的弹幕", 正常播放时它总是
    /// 满足 last &lt;= current &lt;= next。失配只有两种, 都发生在位置突变之后:
    ///   · <c>next</c> 在很远的地方 ⇒ 用户**往回**跳了;
    ///   · <c>last</c> 在很远的地方 ⇒ 用户**往前**跳了。
    ///
    /// ★ 后半条以前是漏的(旧代码只判了 next), 而它恰好是会出事的那个: 往前跳之后,
    ///   游标还指着跳转前那一条, 它连同后面**整段**弹幕都满足 time &lt;= current,
    ///   DispatchDanmaku 的 while 循环会在一帧里全部发出来 —— 几百条同屏 = 糊屏 + 卡顿。
    ///   同一个坑还有第二个触发口: 弹幕是异步加载的, 等它回来时播放已经过去一段时间,
    ///   而 _indexInLib 刚被置 0, 于是从头到当前时刻的弹幕一次性全发。
    ///
    /// 纯函数(不碰实例状态), 探针/单测可以直接喂几组三元组断言, 不必起播放器。
    /// </summary>
    private static bool IsDanmakuCursorStale(double currentSeconds, double lastSentTime, double nextTime)
        => lastSentTime > currentSeconds + DanmakuCursorToleranceSec
        || nextTime < currentSeconds - DanmakuCursorToleranceSec;

    private async Task LoadDanmakuAsync(long cid)
    {
        if (cid <= 0) return;
        try
        {
            // 传视频总时长, 让接口只拉真正需要的分段(6 分钟一段), 长视频不再白拉几十个请求。
            // ★ 2026-12-05: 条数上限随视频时长放宽 —— 原来固定 6000, 几小时的长视频
            //   后半段弹幕会被整体丢弃(接口按时间序填满就停); 现在由 DanmakuQuota 决定上限,
            //   超限时按段均分配额抽样, 保证整条时间轴上都有弹幕。
            var durationSec = _totalMs > 0 ? (int)(_totalMs / 1000) : 0;
            var max = DanmakuQuota.MaxForDuration(durationSec);
            var list = await Svc.Api.GetDanmakuAsync(cid, durationSec, max);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_closing) return;
                // 原始列表按时间排好序存下来, 供后续"改过滤设置立即重算"使用。
                // ★ 接口返回的已经按时间排好(见 GetDanmakuAsync), 不必再 OrderBy 复制一份。
                _danmakuRaw.Clear();
                _danmakuRaw.AddRange(list);

                _danmaku.Clear();
                _danmaku.AddRange(ApplyDanmakuFilter(_danmakuRaw));
                // ★ 2026-12-12: 本机发送成功的弹幕不在接口返回里(视频弹幕没有回推通道),
                //   重新加载/重算过滤后必须把它们并回时间轴, 否则"自己发的那条"会凭空消失。
                MergeMyDanmaku();
                _indexInLib = 0;
                ResetLanes();
            });
        }
        catch { /* 静默 */ }
    }

    /// <summary>
    /// 用当前的屏蔽设置重新过滤一遍已加载的弹幕(设置页改动时调用)。
    /// 不重新请求接口, 只重算内存里的列表; 会尽量保持当前播放位置附近的索引,
    /// 避免重算后弹幕"从头再刷一遍"或者整段卡住。
    /// </summary>
    private void RefilterDanmaku()
    {
        if (_closing || _danmakuRaw.Count == 0) return;

        var currentSeconds = _mpv != null ? EngineTimeMs / 1000.0 : 0;

        _danmaku.Clear();
        _danmaku.AddRange(ApplyDanmakuFilter(_danmakuRaw));

        // 本机发出去的那几条同样要并回来(见 LoadDanmakuAsync 里的说明)
        MergeMyDanmaku();

        // 重算索引: 让游标落在"当前时间之后的第一条", 这样接下来的弹幕会正常滚出来,
        // 而不是把已经播过的部分再补一遍。
        _indexInLib = LowerBound(_danmaku, currentSeconds);
        ResetLanes();
        DanmakuCanvas.Children.Clear();
    }

    /// <summary>
    /// 弹幕过滤。
    /// 智能屏蔽开启时: 过滤超长弹幕 + 相同文本的刷屏(只留前 N 条) + 纯符号/空白;
    /// 关闭时只做最基本的安全过滤(去空白), 其余全部保留。
    /// ★ 关键词屏蔽已于 2026-11-05 整条链路删除(设置项 + 存储字段 + 解析器),
    ///   所以这里只剩"智能屏蔽"与"类型过滤"两件事。
    /// </summary>
    private static IEnumerable<RawDanmaku> ApplyDanmakuFilter(IEnumerable<RawDanmaku> list)
    {
        var s = Svc.Settings;
        var smart = s.DanmakuSmartFilter;

        // 类型过滤(滚动/固定/彩色/高级): 四项全开 = 不过滤。
        // ★ 用"是否全开"而不是"是否有任一项关闭"来判断能不能跳过 —— 后者写反过一次,
        //   表现是默认状态下弹幕全没了。
        var typeFilter = !(s.DanmakuFilterScroll && s.DanmakuFilterFixed
                           && s.DanmakuFilterColorful && s.DanmakuFilterAdvanced);

        // 两件事都没开就原样返回, 省掉一次完整遍历
        if (!smart && !typeFilter) return list;
        return FilterCore(list, smart, typeFilter,
            s.DanmakuFilterScroll, s.DanmakuFilterFixed,
            s.DanmakuFilterColorful, s.DanmakuFilterAdvanced);

        static IEnumerable<RawDanmaku> FilterCore(
            IEnumerable<RawDanmaku> src,
            bool smart,
            bool typeFilter,
            bool allowScroll,
            bool allowFixed,
            bool allowColorful,
            bool allowAdvanced)
        {
            var seen = new Dictionary<string, int>();
            foreach (var d in src)
            {
                if (string.IsNullOrWhiteSpace(d.Text)) continue;

                // 类型过滤: 用户没勾的类型直接丢弃(与智能屏蔽解耦)
                if (typeFilter && !IsTypeAllowed(d, allowScroll, allowFixed, allowColorful, allowAdvanced))
                    continue;

                if (smart)
                {
                    // 超长弹幕(>30 字)会占满一整条泳道, 智能屏蔽下直接丢弃
                    if (d.Text.Length > 30) continue;
                    // 相同文本刷屏: 最多保留 4 条, 再多就是复读机
                    seen.TryGetValue(d.Text, out var n);
                    if (n >= 4) continue;
                    seen[d.Text] = n + 1;
                }
                yield return d;
            }
        }
    }

    /// <summary>
    /// 这条弹幕是否在用户勾选的类型里。
    ///
    /// 类型划分(与 B 站客户端的分类口径一致):
    ///   · 滚动 = mode 1/2/3/6(6 在解析时已被归一成 1)
    ///   · 固定 = mode 4(底部)/5(顶部)
    ///   · 高级 = mode 7(高级)/8(代码)/9(BAS) —— 这类会自己画图形/动画, 和普通弹幕不同源
    ///   · 彩色 = 颜色非白(0xFFFFFF)。它与"彩色弹幕"显示开关是两件事:
    ///     那个决定"彩色要不要按原色画", 这个决定"彩色要不要出现"。
    ///
    /// ★ 四个维度是**或**的关系: 只要命中的类型里有任意一项被允许就放行。
    ///   一条弹幕可能同时是"滚动 + 彩色", 关掉滚动但留着彩色时它应该还在。
    /// </summary>
    private static bool IsTypeAllowed(RawDanmaku d,
        bool allowScroll, bool allowFixed, bool allowColorful, bool allowAdvanced)
    {
        var colorful = d.Color != 0xFFFFFF && d.Color != 0;

        // 滚动类(1/2/3)与高级类(7/8/9)之外的 mode 都算固定(4/5), 未知 mode 也归固定 ——
        // 宁可多显示一条, 也别让接口新增的 mode 变成"凭空消失的弹幕"
        switch (d.Mode)
        {
            case 1: case 2: case 3: return allowScroll || (colorful && allowColorful);
            case 7: case 8: case 9: return allowAdvanced || (colorful && allowColorful);
            default: return allowFixed || (colorful && allowColorful);
        }
    }

    private void DispatchDanmaku()
    {
        if (!_danmakuOn || _closing || _mpv == null || EngineLengthMs <= 0) return;
        var currentSeconds = EngineTimeMs / 1000.0;
        // ★★★ 2026-11-21: 这里**不再**校准弹幕时钟(原来在 this 位置调 CalibrateDanmakuClock)。
        //   本方法是"发弹幕"的入口, 第一句就按 `!_danmakuOn` 早退 —— 关掉弹幕之后时钟
        //   再也得不到校准, 永远停在 0。字幕曾经借这个时钟取时间, 于是"关弹幕看网课"
        //   就表现为字幕一直停在第一句。
        //   校准只跟"媒体时间推进"有关, 与弹幕开关无关, 现在统一在 OnTimeChanged 里做
        //   (见 PlayerWindow.Playback.cs)。

        // 游标与播放位置必须同步, 否则下面的 while 会在一帧里把跨越的整段弹幕全发出来(刷屏)。
        // 往回跳、往前跳、以及"弹幕加载完成时播放已经过去一段时间"这三种失配都在这里收敛,
        // 判据见 IsDanmakuCursorStale 的说明。边界值用 ±∞ 兜住"还没有上一条 / 已经没有下一条"。
        var lastSentTime = _indexInLib > 0 ? _danmaku[_indexInLib - 1].Time : double.NegativeInfinity;
        var nextTime = _indexInLib < _danmaku.Count ? _danmaku[_indexInLib].Time : double.PositiveInfinity;
        if (IsDanmakuCursorStale(currentSeconds, lastSentTime, nextTime))
        {
            _indexInLib = LowerBound(_danmaku, currentSeconds);
            ResetLanes();
        }

        // ★ 诊断标记(2026-12-05): 只在"这一次要连发很多条"时才打标记。
        //   DispatchDanmaku 是高频路径(随 TimeChanged 走), 无条件打标记就变成每拍一次加锁 ——
        //   那正是我们想避免的开销。真正会卡住的恰恰是"一次涌出几十条"的突发
        //   (跳转 / 追帧 / 直播堆积), 所以按**实际发出的条数**分流:
        //   正常播放每拍只发 0~2 条, 越过阈值才把这个标记挂上。
        //   ★ 标记是**边发边挂**的(不预先扫一遍数条数): 预先扫会把这个热路径变成两趟,
        //     而标记只对"已经发生的突发"有意义 —— 第 9 条发出时挂上就够用了。
        IDisposable? burstScope = null;
        var sent = 0;
        try
        {
            while (_indexInLib < _danmaku.Count && _danmaku[_indexInLib].Time <= currentSeconds)
            {
                if (sent == DanmakuBurstMarkThreshold)
                    burstScope = DiagnosticsState.BeginUiOperation("弹幕突发上屏");

                var item = _danmaku[_indexInLib];
                AddDanmaku(item.Text, item.Mode, item.Time, item.Color, mine: item.IsMine);
                _indexInLib++;
                sent++;
            }
        }
        finally
        {
            burstScope?.Dispose();
        }
    }

    /// <summary>
    /// 一次派发里发出多少条就认为发生了"突发", 给它挂上诊断标记(见 DispatchDanmaku)。
    /// ★ 取 8: 正常 1x 播放每拍(约 100~500ms)只会发 0~2 条; 越过它说明发生了跳转、
    ///   追帧或直播堆积 —— 那些正是"弹幕一涌而上"卡一下的时刻。
    /// </summary>
    private const int DanmakuBurstMarkThreshold = 8;

    /// <summary>二分查找第一条 time >= 目标时间的弹幕下标</summary>
    private static int LowerBound(List<RawDanmaku> list, double target)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (list[mid].Time < target) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>画布尺寸变化或跳转后重置泳道占用状态</summary>
    private void ResetLanes()
    {
        _topSlots.Clear();
        _bottomSlots.Clear();
        _laneFreeAt = null;      // 下次渲染时按新尺寸重建
        _laneLastWidth = null;   // 与 _laneFreeAt 同生共死, 避免留下长度不匹配的残影数据
        _lastLaneCalcWidth = 0;
        _lastLaneCalcHeight = 0;
        // ★ 在飞的弹幕一并收掉(2026-10-11): 跳转之后旧的弹幕必须立刻消失, 否则它们的
        //   SpawnClock 还停在跳转前的位置, elapsed 会变成负数/极大值 —— 前者被钳成 0
        //   (满屏弹幕突然全挤在右边缘), 后者直接被判定为"已飞完"集体闪没。
        //   收掉之后 DispatchDanmaku 会按新位置重新派发, 这才是"跳过去就该看到那边的弹幕"。
        if (_flying.Count > 0)
        {
            foreach (var f in _flying) DanmakuCanvas?.Children.Remove(f.Element);
            _flying.Clear();
        }
    }

    /// <summary>
    /// 按当前画布尺寸重建泳道数组。
    /// 泳道数 = 显示区域高度 / 单条弹幕高度。字号固定 18px, 加上上下 padding
    /// 约 28px 一条, 所以一条 1080P 视频的 25% 区域大约能容纳 8~10 条泳道。
    /// </summary>
    private void EnsureLanes()
    {
        var w = DanmakuCanvas.ActualWidth;
        var h = DanmakuCanvas.ActualHeight;
        if (h <= 0) return;

        // 尺寸没变则复用现有泳道, 保留占用状态(避免每帧重建导致弹幕重叠)
        if (_laneFreeAt != null && Math.Abs(w - _lastLaneCalcWidth) < 1 &&
            Math.Abs(h - _lastLaneCalcHeight) < 1)
            return;

        var areaHeight = h * _danmakuAreaRatio;
        var laneCount = Math.Max(1, (int)(areaHeight / _laneHeight));

        _laneFreeAt = new double[laneCount];
        _laneLastWidth = new double[laneCount];
        _lastLaneCalcWidth = w;
        _lastLaneCalcHeight = h;

        // 新泳道全部立即可用
        for (var i = 0; i < laneCount; i++) _laneFreeAt[i] = 0;
    }

    /// <summary>
    /// 计算一条弹幕应该落在哪条泳道。
    ///
    /// 判定逻辑(参考主流弹幕实现):
    ///   1. 优先选"当前时间点上, 上一条弹幕已经完全离开画面右侧"的泳道;
    ///   2. 否则选"上一条弹幕虽然还在屏幕上, 但按速度算不会被后一条追上"的泳道;
    ///   3. 都不满足则返回 -1, 表示这条弹幕暂时没有位置 —— 直接丢弃(不叠在一起)。
    ///
    /// 追尾校验: 前一条弹幕在屏幕上占据 [x1, x1+w1], 后一条从右边缘 x=W 出发。
    /// 两者速度相同(都在 DanmakuScrollSeconds 内走完 W+wi), 所以只要保证
    /// 后一条出发时前一条的右边缘已经离开足够距离, 就永远不会追上。
    /// </summary>
    private int AllocateRollingLane(double width, double currentSeconds)
    {
        EnsureLanes();
        if (_laneFreeAt == null || _laneFreeAt.Length == 0) return -1;

        var canvasWidth = DanmakuCanvas.ActualWidth;
        if (canvasWidth <= 0) return -1;

        // 弹幕从左(或右)走到完全离开所需时间 = _danmakuScrollSeconds(随速度档位变)
        // 速度(像素/秒) = (canvasWidth + width) / _danmakuScrollSeconds
        var speed = (canvasWidth + width) / _danmakuScrollSeconds;

        var bestLane = -1;
        var bestFreeAt = double.MaxValue;

        for (var i = 0; i < _laneFreeAt.Length; i++)
        {
            var freeAt = _laneFreeAt[i];

            if (freeAt <= currentSeconds)
            {
                // 该泳道在"当前时刻"已经是空的 —— 立刻用它, 后面不用再看了。
                // 注意: 这里**不能**加 "freeAt >= bestFreeAt 就 continue" 这类提前剪枝:
                // 空泳道之间无从比较优劣(都是空的), 剪枝只会让本该复用的泳道被判成不可用,
                // 结果是弹幕被无谓丢弃(表现为"弹幕变稀了")。
                bestLane = i;
                bestFreeAt = freeAt;
                break;
            }

            // 泳道仍在占用中: 算一下前一条弹幕此刻的左边缘是否已经滚出足够距离。
            // 只有"当前候选中 freeAt 最早(最先腾空)"的泳道才值得继续评估,
            // 这样一趟循环就能挑出"最该复用的那条"。
            if (freeAt >= bestFreeAt) continue;

            // remaining: 前一条还要占住右侧入口多久
            var remaining = freeAt - currentSeconds;
            // 前一条弹幕此刻的左边缘位置(近似: 按自身速度反推)
            var prevWidth = _laneLastWidth != null && i < _laneLastWidth.Length ? _laneLastWidth[i] : width;
            var prevSpeed = (canvasWidth + prevWidth) / _danmakuScrollSeconds;
            var prevElapsed = _danmakuScrollSeconds - remaining;
            var prevLeft = canvasWidth - prevElapsed * prevSpeed;
            // 后一条从 canvasWidth 出发; 只要前一条的右边缘(prevLeft + prevWidth) 与
            // 后一条的左边缘(canvasWidth) 之间留有安全间距, 就不会视觉重叠
            if (prevLeft + prevWidth + 12 <= canvasWidth)
            {
                bestLane = i;
                bestFreeAt = freeAt;
            }
        }

        return bestLane;
    }

    /// <summary>分配顶部/底部固定弹幕的位置(轮转, 避免连续多条压在同一行)</summary>
    private int AllocateFixedSlot(List<(double until, int slot)> table, double currentSeconds, int slotCount)
    {
        // 清掉已过期的占用
        table.RemoveAll(x => x.until <= currentSeconds);

        for (var s = 0; s < slotCount; s++)
        {
            if (table.All(x => x.slot != s))
            {
                table.Add((currentSeconds + _danmakuFixedSeconds, s));
                return s;
            }
        }
        return -1; // 顶/底位置全满, 丢弃
    }

    /// <summary>
    /// 渲染一条弹幕。
    /// mode: 1/2/3 滚动(从右往左), 4 底部固定, 5 顶部固定。
    /// 其余少见模式(BAS/代码弹幕)统一按滚动处理, 避免出现空白占位。
    ///
    /// 性能上两条铁律(违反任何一条, 高弹幕量视频就会掉帧):
    ///   1. **不挂 Effect**: 每个带 DropShadowEffect 的元素都要独立做一次位图合成,
    ///      几十条弹幕同屏就是几十次全像素处理。
    ///      ★ 2026-11-05: 底衬(半透明黑胶囊)作为**可选项**加回来了, 但它只是一次
    ///        矩形填充, 成本远低于阴影 —— **仍然不许挂 Effect**;
    ///   2. **动画只动 RenderTransform**: 动 Canvas.Left 每帧都要走一遍 Canvas 布局,
    ///      动 TranslateTransform 只发生在合成线程的变换矩阵上, 完全不碰布局。
    ///   3. **几何描边/投影的弹幕必须挂 BitmapCache**(2026-12-14): 点阵字形(WPF 的 GlyphRun)
    ///      有字形缓存, 而 BuildGeometry 出来的轮廓每帧平移都要重新光栅化 —— 不挂缓存时
    ///      30 条同屏 34fps、60 条 17fps; 挂上后回到 111/106fps(实测见下面 border.CacheMode 的注释)。
    /// </summary>
    /// <param name="spawnClock">
    /// 显式指定的出生时刻(秒)。null = 取当前弹幕时钟(点播与绝大多数调用)。
    /// ★ 直播的批量出队会传它: 一个 tick 里上屏的几条必须共用**同一个**基准时间,
    ///   再各自加一点偏移; 否则每条都自己读一次时钟, 它们的先后就变成"CPU 执行顺序"。
    /// </param>
    /// <param name="mine">
    /// 本机用户自己发的弹幕(2026-12-12): 加金色描边 + "我"徽标, 划过时一眼能认出来。
    /// ★ 只影响外观, 不改变泳道/速度/位置计算 —— 它仍是一条普通滚动弹幕。
    /// </param>
    private void AddDanmaku(string text, int mode, double time, uint color = 0xFFFFFF,
        double? spawnClock = null, bool mine = false)
    {
        if (DanmakuCanvas == null || string.IsNullOrEmpty(text)) return;
        if (DanmakuCanvas.ActualWidth <= 0 || DanmakuCanvas.ActualHeight <= 0) return;
        // 屏幕弹幕上限, 防止高弹幕量视频把内存和渲染拖垮
        if (DanmakuCanvas.Children.Count >= MaxOnScreenDanmaku) return;

        // ★ 用弹幕时钟(已被 TimeChanged 校准过, 2026-11-21 起校准不再挂在 DispatchDanmaku 上), 不再读 `EngineTimeMs`:
        //   这里虽是低频路径, 但它与逐帧推进必须是**同一个时间源**, 否则新弹幕的出生点
        //   和在飞弹幕算 elapsed 的基准会差一次 Stopwatch 走时, 表现为"新弹幕进场位置偏一点"。
        var currentSeconds = spawnClock ?? DanmakuClock();
        if (currentSeconds <= 0) currentSeconds = time;   // 还没起播(极少见): 退回这条弹幕自带的时间

        // ★★★ 底衬(2026-11-05): 曾经整块删掉(2026-10-07 用户要求"弹幕文字有长方形背景阴影, 移除它"),
        //   现在作为**可选项**加回来, 默认开 —— 纯白字压在明亮画面上会看不清。
        //   关闭时走的是**原路径**: Background=null、CornerRadius 不设、内边距也回到旧的
        //   (6,1,6,1), 观感与 2026-10-07 之后**逐像素一致**, 不会"关掉还留个淡淡的框"。
        //
        //   ★ Padding **保留**(两种模式都保留): 它不是装饰, 而是参与 width 计算(见下面的 Measure),
        //     泳道分配与"追尾校验"都拿这个宽度当"这条弹幕要占多宽"。
        //     去掉它会让相邻弹幕的横向间距归零, 密集时文字首尾相接糊成一片。
        //   ★ 绝不给它挂 DropShadowEffect: 违反上面第 1 条铁律(几十条同屏 = 几十次全像素合成)。
        //
        // ★★★ 文字效果(2026-12-14): 重墨/描边/45°投影不走 Effect, 走**字形几何描边**
        //   (见 Views/Controls/DanmakuOutlinedText 的说明)。关档仍用原来的 TextBlock,
        //   观感与新增本设置之前逐像素一致。
        var mainBrush = DanmakuBrush(color);

        // ★ 空降时间点(2026-12-12): 弹幕正文里写了 "03:45" 这类时间点时, 点这条弹幕
        //   就跳到那个位置(命中判定见 HitDanmakuTimestamp)。
        //   ★ 直播不参与: 直播的时间轴不是从 0 开始、也不可 seek, 跳过去没有意义。
        var timestamp = default(TimestampParser.TimestampSpan);
        var hasTimestamp = !_isLive && TimestampParser.TryFindFirst(text, out timestamp);

        // ★ 先把"一条弹幕由哪几段组成"整理出来, 两条渲染路径(TextBlock / 几何描边)共用同一份:
        //   各段颜色/字重/下划线只定义一次, 不会出现"关档正常、描边档时间点没下划线"这类漂移。
        var runs = new List<DanmakuTextRun>(4);

        if (mine)
        {
            // "我"徽标: 金色加粗 + 一个空格, 与正文拉开距离。
            // ★ 独立成段而不是在正文前拼字符串: 徽标要独立着色, 拼进一段就只能跟着正文一个颜色。
            runs.Add(new DanmakuTextRun("我 ", DanmakuMineAccentBrush, FontWeights.SemiBold, false));
        }

        if (hasTimestamp)
        {
            // 时间点那截单独着色 + 下划线: 弹幕层 IsHitTestVisible=False, 没有这层视觉提示
            // 用户根本不知道它能点(见 XAML 里弹幕层那条铁律)。
            if (timestamp.Start > 0)
                runs.Add(new DanmakuTextRun(text[..timestamp.Start], mainBrush, FontWeights.Normal, false));
            runs.Add(new DanmakuTextRun(
                text.Substring(timestamp.Start, timestamp.Length),
                DanmakuTimestampBrush, FontWeights.SemiBold, true));
            var tail = timestamp.Start + timestamp.Length;
            if (tail < text.Length)
                runs.Add(new DanmakuTextRun(text[tail..], mainBrush, FontWeights.Normal, false));
        }
        else
        {
            runs.Add(new DanmakuTextRun(text, mainBrush, FontWeights.Normal, false));
        }

        FrameworkElement content;
        if (_danmakuTextEffect == DanmakuTextEffect.Off)
        {
            // 关: 原路径。仍然是一个 TextBlock + Inlines, 只是各段改成由 runs 统一生成。
            var textBlock = new TextBlock
            {
                Foreground = mainBrush,
                FontSize = _danmakuFontSize,
                // 跟随全局界面字体(2026-11-14): 弹幕层不跟窗口继承走, 必须显式设(见 _danmakuFont)
                FontFamily = _danmakuFont
            };
            foreach (var run in runs)
            {
                textBlock.Inlines.Add(new System.Windows.Documents.Run(run.Text)
                {
                    Foreground = run.Foreground,
                    FontWeight = run.Weight,
                    TextDecorations = run.Underline ? TextDecorations.Underline : null
                });
            }
            content = textBlock;
        }
        else
        {
            // 重墨/描边/45°投影: 几何在控件内部建一次, 之后每帧只动 Border 的 RenderTransform。
            content = new DanmakuOutlinedText(runs, _danmakuFont, _danmakuFontSize, _danmakuTextEffect);
        }

        var border = new Border
        {
            Padding = _danmakuPill ? DanmakuPillPadding : DanmakuPlainPadding,
            // ★ 基线不透明度: 压在亮画面上的白字太实反而晃眼, 这里给用户一个可调的档。
            //   滚动弹幕此后不会再被改 Opacity, 所以这里设一次就够;
            //   固定弹幕的淡出是"在这个基线上再乘一个系数"(见 OnDanmakuRendering)。
            //   ★ 底衬画在**同一个 Border** 上 ⇒ 它的透明度跟着这个 Opacity 一起走,
            //     固定弹幕淡出时是"文字与胶囊一起淡", 不会出现"字淡了黑块还杵在那"。
            Opacity = _danmakuOpacity,
            // RenderTransform 在这里预置好, 滚动弹幕直接拿它做位移动画
            RenderTransform = new TranslateTransform(0, 0),
            Child = content
        };

        // ★★★ 2026-12-14 帧率优化: 给这条弹幕挂**位图缓存**(BitmapCache)。
        //   起因: 新增的「弹幕描边」档(2026-12-14 定稿默认: 重墨)是**几何**绘制(FormattedText.BuildGeometry + 描边笔),
        //   WPF 逐帧平移它时每一帧都要把整段字形轮廓重新光栅化 —— 用与产品同构的透明浮层探针
        //   (danmakuprobe: 960×540 透明窗口 + Canvas + 真实 DanmakuOutlinedText + 逐帧 TranslateTransform.X)
        //   实测: 30 条同屏 34fps → 挂缓存后 111fps; 60 条 17fps → 106fps; CPU/帧 55ms → 4ms。
        //   重墨/45°投影同理(35/60fps → 111fps); 「关」的 TextBlock 档本来就够快, 但挂上
        //   缓存后 CPU/帧从 ~6.2ms 降到 ~4.6ms(同屏 60 条), 所以统一挂 —— 只留一条代码路径。
        //   ★ 原理: 缓存把这条弹幕(含胶囊底衬与文字)烘焙成一张位图, 之后每帧只改
        //     TranslateTransform 平移位图, 不再重画字形。位图在**上屏渲染时**才真正生成(一次)。
        //   ★ RenderAtScale 必须跟着 DPI: 默认 1.0 是"1 像素 / DIP", 在 150% 缩放的屏上
        //     等于把位图放大 1.5 倍贴上去, 字会发虚 —— 取当前屏幕的 DPI 缩放即 1:1 物理像素。
        //   ★ 不动 Opacity: 固定弹幕的淡出仍是每帧改 Opacity(缓存内容不含它, 由合成层叠加),
        //     OnDanmakuRendering 里"值没变就不写"(DanmakuFramePolicy)对固定弹幕的收益照旧。
        var dpiScale = 1.0;
        try { dpiScale = VisualTreeHelper.GetDpi(DanmakuCanvas).DpiScaleX; }
        catch { /* 还没挂进可视树(极罕见): 按 1.0 缓存 */ }
        if (dpiScale <= 0 || double.IsNaN(dpiScale) || double.IsInfinity(dpiScale)) dpiScale = 1.0;
        border.CacheMode = new BitmapCache(dpiScale);

        if (mine)
        {
            // 自己的弹幕: 金色描边 + 深色底衬(不论胶囊开关)。
            // ★ 不开 DropShadowEffect(见上面铁律 1): 描边与徽标已经足够醒目,
            //   而一圈发光会让几十条同屏时多出几十次全像素合成。
            border.BorderBrush = DanmakuMineBorderBrush;
            border.BorderThickness = new Thickness(DanmakuMineBorderThickness);
            border.Background = DanmakuMineFillBrush;
            border.CornerRadius = new CornerRadius(_danmakuPill ? 0 : 6);
        }

        if (_danmakuPill && !mine)
        {
            // 胶囊底衬: 半透明黑 + 全圆角。
            // ★ 笔刷**只建一次**(静态冻结): 几千条弹幕各 new 一个笔刷就是几千个对象,
            //   还得各自走一遍 Freeze —— 与 DanmakuBrush 那套缓存是同一个道理。
            border.Background = DanmakuPillBrush;
        }

        DanmakuCanvas.Children.Add(border);
        border.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = Math.Max(1, border.DesiredSize.Width);

        if (_danmakuPill)
        {
            // ★ 真正的"胶囊": 圆角半径 = 高度的一半 ⇒ 左右两端正好是半圆。
            //   必须**测量之后**才能算 —— 高度取决于字号与内边距, 构造时还不知道。
            //   (CornerRadius 超过高度一半时 WPF 会自动按比例缩, 但先量后算更直白。)
            border.CornerRadius = new CornerRadius(border.DesiredSize.Height / 2.0);
        }

        if (mode == 5 || mode == 4)
        {
            RenderFixed(border, mode, currentSeconds,
                hasTimestamp ? timestamp.Milliseconds : null);
        }
        else
        {
            RenderRolling(border, width, currentSeconds,
                hasTimestamp ? timestamp.Milliseconds : null);
        }
    }

    // ---- 胶囊底衬的常量(2026-11-05) ----

    /// <summary>
    /// 纯文字模式的内边距(与 2026-10-07 之后的行为**完全一致**, 一个数都没动)。
    /// </summary>
    private static readonly Thickness DanmakuPlainPadding = new(6, 1, 6, 1);

    /// <summary>
    /// 胶囊模式的内边距: 左右比纯文字宽(底衬要包住文字, 留出呼吸位), 上下留出高度。
    ///
    /// ★ 上下内边距是**必须的**, 不是装饰: 胶囊要比纯文字高, 而泳道高要跟着长
    ///   (见 DanmakuMotion.LaneHeight), 否则相邻胶囊会上下压在一起。
    /// </summary>
    private static readonly Thickness DanmakuPillPadding = new(12, 3, 12, 3);

    /// <summary>
    /// 胶囊底衬的笔刷: 55% 黑(与 2026-10-07 之前那条"长方形底衬"的 60% 接近, 但更轻)。
    ///
    /// ★ 冻结 + 复用: 同 <see cref="DanmakuWhiteBrush"/> 的理由(几千条弹幕不该各 new 一个笔刷)。
    /// </summary>
    private static readonly Brush DanmakuPillBrush = MakeFrozen(Color.FromArgb(0x8C, 0, 0, 0));

    // ------------------------------------------------------------ 自己的弹幕(2026-12-12)

    /// <summary>自己的弹幕描边宽度。取 1.2 而不是 1: 高分屏缩放下 1px 线容易糊成灰边。</summary>
    private const double DanmakuMineBorderThickness = 1.2;

    /// <summary>金色描边: 压在任意视频画面上都能看清, 且不与"彩色弹幕"的任意颜色撞车。</summary>
    private static readonly Brush DanmakuMineBorderBrush = MakeFrozen(Color.FromRgb(0xFF, 0xC5, 0x3D));

    /// <summary>"我"徽标的颜色, 比描边亮一档, 便于在深色底衬上读出来。</summary>
    private static readonly Brush DanmakuMineAccentBrush = MakeFrozen(Color.FromRgb(0xFF, 0xD5, 0x66));

    /// <summary>
    /// 自己的弹幕底衬: 深色(接近纯黑)而不是金色半透明 ——
    /// 白字压在亮画面上必须靠深底衬保证可读, 金色只用来做描边与徽标。
    /// </summary>
    private static readonly Brush DanmakuMineFillBrush = MakeFrozen(Color.FromArgb(0xC0, 0x1A, 0x14, 0x00));

    /// <summary>
    /// 弹幕正文里「空降时间点」那一截的颜色(2026-12-12)。
    /// ★ 金色 + 下划线: 弹幕本身可以是任意颜色, 只靠颜色区分不出来; 下划线才是
    ///   "这一截能点"的主信号(与自己的弹幕描边同一色系, 避免多出一种视觉语言)。
    /// </summary>
    private static readonly Brush DanmakuTimestampBrush = MakeFrozen(Color.FromRgb(0xFF, 0xD5, 0x66));

    // ------------------------------------------------------------ 彩色弹幕

    /// <summary>白色笔刷只建一次(绝大多数弹幕都是白的, 不必每条都 new)</summary>
    private static readonly Brush DanmakuWhiteBrush = MakeFrozen(Colors.White);

    /// <summary>
    /// 颜色 → 笔刷的缓存。
    ///
    /// 为什么必须缓存: 一个热门视频几千条弹幕, 每条都 new SolidColorBrush 会产生几千个
    /// 笔刷对象(还都要走一遍 Freeze), 而实际用到的颜色通常只有几十种 ——
    /// 命中缓存的成本接近零, 也顺带避免了大量小对象给 GC 添麻烦。
    /// 用普通 Dictionary 即可: 只在 UI 线程读写, 且颜色种类天然有限。
    /// </summary>
    private readonly Dictionary<uint, Brush> _danmakuBrushes = new();

    /// <summary>
    /// 取弹幕文字色。
    /// 0xRRGGBB 是接口原样给的十进制颜色(16777215 = 白) —— 白就是默认色,
    /// 直接复用共享笔刷; 非白即"彩色弹幕", 按值上色。
    /// 关掉"彩色弹幕"设置时一律白: 有些视频满屏五颜六色反而看不清内容。
    /// </summary>
    private Brush DanmakuBrush(uint color)
    {
        if (!_danmakuColorful || color == 0xFFFFFF || color == 0) return DanmakuWhiteBrush;

        if (_danmakuBrushes.TryGetValue(color, out var cached)) return cached;

        var brush = MakeFrozen(Color.FromRgb(
            (byte)((color >> 16) & 0xFF),
            (byte)((color >> 8) & 0xFF),
            (byte)(color & 0xFF)));
        _danmakuBrushes[color] = brush;
        return brush;
    }

    private static Brush MakeFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>
    /// 滚动弹幕: 分泳道 + 横向滚动。
    ///
    /// ★ 这里**不起任何 WPF 动画**, 只把这条弹幕登记进 <see cref="_flying"/>,
    ///   位置由 <see cref="OnDanmakuRendering"/> 按视频时钟每帧算。理由见 _flying 的说明。
    /// </summary>
    private void RenderRolling(Border border, double width, double currentSeconds,
        long? timestampMs = null)
    {
        var lane = AllocateRollingLane(width, currentSeconds);
        if (lane < 0)
        {
            // 没有可用泳道 —— 宁可丢弃也不叠在一起(这正是"大量重叠"的根治点)
            DanmakuCanvas.Children.Remove(border);
            return;
        }

        // 记录该泳道的占用信息, 供后续追尾校验使用
        _laneFreeAt![lane] = currentSeconds + _danmakuScrollSeconds;
        if (_laneLastWidth != null) _laneLastWidth[lane] = width;

        Canvas.SetTop(border, 6 + lane * _laneHeight);

        var canvasWidth = DanmakuCanvas.ActualWidth;
        // 预置到"刚好在画面右侧外", 第一帧就是进场位置(下方每帧会立刻覆盖成精确值)
        var translate = new TranslateTransform(canvasWidth, 0);
        border.RenderTransform = translate;

        TrackFlying(new FlyingDanmaku
        {
            Element = border,
            Translate = translate,
            SpawnClock = currentSeconds,
            TotalSeconds = _danmakuScrollSeconds,
            Width = width,
            TimestampMs = timestampMs,
        });
    }

    /// <summary>顶部/底部固定弹幕: 居中停留数秒后淡出(透明度同样由视频时钟算, 不用动画)</summary>
    private void RenderFixed(Border border, int mode, double currentSeconds,
        long? timestampMs = null)
    {
        var canvasWidth = DanmakuCanvas.ActualWidth;
        var canvasHeight = DanmakuCanvas.ActualHeight * _danmakuAreaRatio;

        var slotCount = Math.Max(1, (int)(canvasHeight / _laneHeight));
        var table = mode == 5 ? _topSlots : _bottomSlots;
        var slot = AllocateFixedSlot(table, currentSeconds, slotCount);
        if (slot < 0)
        {
            DanmakuCanvas.Children.Remove(border);
            return;
        }

        border.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = border.DesiredSize.Width;
        Canvas.SetLeft(border, Math.Max(0, (canvasWidth - width) / 2));

        // 顶部从上往下排, 底部从下往上排
        var top = mode == 5
            ? 6 + slot * _laneHeight
            : Math.Max(6, canvasHeight - 6 - (slot + 1) * _laneHeight);
        Canvas.SetTop(border, top);

        // 横向不需要位移, 但 TranslateTransform 仍要挂一个: 逐帧代码按同一套逻辑处理两种弹幕
        var translate = new TranslateTransform(0, 0);
        border.RenderTransform = translate;
        border.Opacity = 1;

        TrackFlying(new FlyingDanmaku
        {
            Element = border,
            Translate = translate,
            SpawnClock = currentSeconds,
            TotalSeconds = _danmakuFixedSeconds,
            IsFixed = true,
            TimestampMs = timestampMs,
        });
    }

    /// <summary>登记一条在飞的弹幕, 并确保逐帧推进器已经挂上</summary>
    private void TrackFlying(FlyingDanmaku f)
    {
        _flying.Add(f);
        StartDanmakuClock();
    }

    /// <summary>挂上逐帧推进器。CompositionTarget.Rendering 是**静态**事件, 必须在关窗时解绑</summary>
    private void StartDanmakuClock()
    {
        if (_danmakuClockAttached || _closing) return;
        _danmakuClockAttached = true;
        CompositionTarget.Rendering += OnDanmakuRendering;
    }

    private void StopDanmakuClock()
    {
        if (!_danmakuClockAttached) return;
        _danmakuClockAttached = false;
        CompositionTarget.Rendering -= OnDanmakuRendering;
    }

    /// <summary>
    /// 逐帧推进所有在飞的弹幕。
    ///
    /// ★ 时间的唯一来源是 EngineTimeMs(真实媒体时间, 毫秒精度), 不是墙钟。
    ///   于是"视频暂停"这件事**根本不需要分支**: 媒体时间不前进 ⇒ elapsed 不变 ⇒ 位置不变。
    ///   这正是原来用 DoubleAnimation 做不到的地方(那个走合成线程墙钟, 跟播放器无关)。
    ///
    /// 反过来在播放时它还顺带修好了另一件事: 弹幕现在与画面**帧同步**,
    /// 拖进度条后 DispatchDanmaku 检测到游标失效会 ResetLanes(连带清空 _flying),
    /// 所以不会看到"老弹幕从旧位置继续飞"。
    /// </summary>
    private void OnDanmakuRendering(object? sender, EventArgs e)
    {
        if (_flying.Count == 0)
        {
            // 一条都没在飞就没必要继续挂在渲染回调上(它每帧都会被调, 空转也是成本)
            StopDanmakuClock();
            return;
        }
        if (_closing) return;

        // ★ 时钟冻结(暂停/缓冲)时位置不会变, 没必要每帧遍历几十条去重算 ——
        //   而且这里每帧都在跑, 空转的成本会直接落在 UI 线程上(2026-11-17)。
        //   ★ 只冻结就返回, 不动 _flying: 恢复播放时 SetDanmakuClockRunning 会从
        //     "冻结处"续跑, 弹幕位置连续, 不会跳。
        if (!_dmClockRunning) return;

        // ★ 只读一次本地 Stopwatch, **一次原生调用都不做**(见 _dmWatch 那段说明)
        var now = DanmakuClock();
        var canvasWidth = DanmakuCanvas?.ActualWidth ?? 0;
        // 倒序删: 末尾先走完, 正好与"新弹幕追加在尾部"的写入方向相反, 不会出现漏删
        for (var i = _flying.Count - 1; i >= 0; i--)
        {
            var f = _flying[i];
            var elapsed = now - f.SpawnClock;
            if (elapsed < 0) elapsed = 0;   // 刚上屏/刚重建泳道时的取整误差, 不让它闪到画面外

            // ★ 2026-12-12 渲染压力优化: **值没变就不写**。
            //   一次依赖属性写入会让渲染线程重画那个元素 ⇒ 写没变的值就是白付一次重绘。
            //   固定弹幕在淡出之前 FixedOpacity 恒为 1.0 ⇒ 乘完基线是常数 ⇒ 每帧都在白写。
            //   判据见 Helpers/DanmakuFramePolicy(纯函数, 有单测)。
            if (f.IsFixed)
            {
                // ★★★ 必须**乘**基线不透明度, 不能直接赋值(2026-10-12 加不透明度时踩到):
                //   原来这一行是把 Opacity 直接设成淡出系数(0~1)。用户一旦把"不透明度"调到
                //   80%, 固定弹幕到了淡出阶段就会被这一行**覆盖回 100%** —— 表现为
                //   "滑杆拖了没用, 只有滚动弹幕变淡, 顶/底的始终全不透明"。
                //   现在 Opacity = 用户基线 × 淡出系数, 两个设置才真正叠加。
                var opacity = Helpers.DanmakuFramePolicy.FixedOpacity(
                    elapsed, f.TotalSeconds, _danmakuOpacity);
                if (Helpers.DanmakuFramePolicy.ShouldWriteOpacity(f.Element.Opacity, opacity))
                    f.Element.Opacity = opacity;
            }
            else
            {
                var x = Helpers.DanmakuMotion.RollingX(canvasWidth, f.Width, elapsed, f.TotalSeconds);
                if (Helpers.DanmakuFramePolicy.ShouldWritePosition(f.Translate.X, x))
                    f.Translate.X = x;
            }

            if (Helpers.DanmakuMotion.IsFinished(elapsed, f.TotalSeconds))
            {
                DanmakuCanvas?.Children.Remove(f.Element);
                _flying.RemoveAt(i);
            }
        }
    }

    /// <summary>切换弹幕开关(控制栏按钮 / 快捷键 D), 并同步到全局设置</summary>
    private void ToggleDanmaku()
    {
        _danmakuOn = !_danmakuOn;
        Svc.Settings.UpdateDanmakuSettings(_danmakuOn, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter);
        Svc.Toast.Show(_danmakuOn ? "弹幕已开启" : "弹幕已关闭");
        if (!_danmakuOn)
        {
            DanmakuCanvas.Children.Clear();
            ResetLanes();
        }
        UpdateDanmakuButton();
    }

    /// <summary>控制栏上的弹幕开关按钮</summary>
    private void OnDanmakuToggleClick(object sender, RoutedEventArgs e) => ToggleDanmaku();

    /// <summary>
    /// 刷新弹幕按钮的文案与可用状态。
    ///
    /// ★ 2026-11-13 起**直播也可用**(接了直播间 WebSocket 弹幕), 只剩本地文件没有弹幕可放
    ///   (离线缓存里没有弹幕文件), 按钮置灰 —— 留一个按了没反应的按钮比没有按钮更糟。
    /// 注意这里给 TextBlock 设的是**局部值** Foreground: 全局那个隐式 TextBlock 样式会压过继承值,
    /// 所以"关"态的灰字必须显式写在元素上(见 MEMORY 里那条隐式样式的坑)。
    /// </summary>
    private void UpdateDanmakuButton()
    {
        if (DanmakuBtnText == null || BtnDanmaku == null) return;

        // ★ 必须是 `_isLive || !_isLocalPlayback`, 不能写成 `!_isLocalPlayback`:
        //   直播入口 PlayLive() 会把 _isLocalPlayback 也置 true(为了跳过互动/上报),
        //   只判它会把刚接好的直播弹幕按钮又置灰。
        var usable = _isLive || !_isLocalPlayback;
        BtnDanmaku.IsEnabled = usable;
        BtnDanmaku.Opacity = usable ? 1.0 : 0.4;

        // ★ 2026-11-14 控制栏图标化: 不再换文案(图标按钮里没有文字位), 状态由**颜色 + 斜线**表达
        //   —— 开 = 主文字色且无斜线, 关 = 压暗并划一道左上→右下的斜线。
        //   只压暗颜色不够显眼, 那道斜线才是"关了"的主信号(与静音图标同一套语义)。
        // ★ 2026-12-13: 颜色改从 PlayerChrome* 取(控制栏有深浅两套配色), 不再写死白系 ——
        //   浅色控制栏上白图标等于看不见。PlayerChromeChanged 时会重跑本方法。
        var iconBrush = _danmakuOn
            ? PlayerChromeBrush("PlayerChromeTextPrimaryBrush", Brushes.White)
            : PlayerChromeBrush("PlayerChromeIconOffBrush", Brushes.Gray);
        DanmakuBtnText.Foreground = iconBrush;
        if (DanmakuOffSlash != null)
        {
            // 斜线沿用图标同一支刷子: 两处颜色永远一致, 不会出现"图标灰了线还是白的"
            DanmakuOffSlash.Stroke = iconBrush;
            DanmakuOffSlash.Visibility = _danmakuOn ? Visibility.Collapsed : Visibility.Visible;
        }
        BtnDanmaku.ToolTip = _danmakuOn ? "弹幕: 开 (D)" : "弹幕: 关 (D)";
    }

    /// <summary>全局弹幕设置变化(来自设置页): 同步播放器运行时状态</summary>
    private void OnDanmakuSettingsChanged()
    {
        if (_closing) return;
        _danmakuOn = Svc.Settings.DanmakuEnabled;
        // 彩色弹幕开关: 它不影响"哪些弹幕该显示", 只影响颜色 —— 但已上屏的那些是带着
        // 旧颜色的, 所以下面照样要走一遍 RefilterDanmaku 把画布清掉重画。
        _danmakuColorful = Svc.Settings.DanmakuColorful;
        UpdateDanmakuButton();
        _danmakuAreaRatio = Svc.Settings.DanmakuAreaPercent / 100.0;
        if (DanmakuAreaSlider != null) DanmakuAreaSlider.Value = Svc.Settings.DanmakuAreaPercent;
        if (BtnDanmakuArea != null) BtnDanmakuArea.ToolTip = $"弹幕显示区域 {Svc.Settings.DanmakuAreaPercent}%";
        if (DanmakuAreaValue != null) DanmakuAreaValue.Text = Svc.Settings.DanmakuAreaPercent + "%";

        // 外观三项(不透明度/字号/速度)。每项的重算代价不同, 由 ApplyDanmakuLook 内部判断,
        // 这里统一调一次即可 —— 播放器和设置页改的是同一批字段, 不该各写一套同步。
        ApplyDanmakuLook();
        UpdateDanmakuLookTexts();

        // 区域占比变了 => 可用泳道数变了, 必须重建泳道, 否则弹幕会溢出到区域外
        ResetLanes();
        if (!_danmakuOn)
        {
            DanmakuCanvas.Children.Clear();
            return;
        }
        // 智能屏蔽 / 类型过滤都可能刚被改过: 用新规则重算一遍已加载的弹幕,
        // 让用户在设置页改开关时看到播放器里的即时效果。
        RefilterDanmaku();
    }

    /// <summary>
    /// 把「不透明度 / 字号 / 速度 / 胶囊底衬 / 字体」五项设置落到运行时, 并只做**必要**的重算。
    ///
    /// ★ 为什么不一律"改了就清屏重建":
    ///   · 不透明度: 就地改每个在飞弹幕的 Opacity 即可。不清屏 ——
    ///     用户是**拖着滑杆**在调的, 每动一格就闪一次是不能接受的。
    ///   · 字号/速度/胶囊底衬/字体/文字效果: 会让泳道表与追尾校验失效, 必须重建并清掉旧弹幕,
    ///     否则要么弹幕叠在一起, 要么新弹幕被旧判定整批丢弃(看起来就是"弹幕没了")。
    ///     ★ 胶囊底衬也在这一档: 它的**内边距/宽度/圆角**都变了, 在飞的那些按旧尺寸
    ///       继续飞会与新弹幕重叠(底衬还比原来宽, 追尾校验的宽度也不准了)。
    ///     ★ 字体(2026-11-14)同理: 换字体后字宽变了, 在飞弹幕的实测宽度全部作废。
    ///     ★ 文字效果(2026-12-14)同理: 在飞的那条要么是 TextBlock(关)、要么是带固定
    ///       粗细的几何控件, 外观已烘焙进元素本身, 换档只能重建(见 AddDanmaku)。
    ///
    /// 六项都没变时直接返回 —— 设置页里改"关键词屏蔽"也会走到这里, 不该白清一次屏。
    /// </summary>
    private void ApplyDanmakuLook()
    {
        var s = Svc.Settings;
        var nextOpacity = Helpers.DanmakuMotion.OpacityFromPercent(s.DanmakuOpacityPercent);
        var nextFont = Helpers.DanmakuMotion.FontSizeFromPercent(s.DanmakuFontScalePercent, DanmakuBaseFontSize);
        var nextLevel = Math.Clamp(s.DanmakuSpeedLevel,
            Helpers.DanmakuMotion.MinSpeedLevel, Helpers.DanmakuMotion.MaxSpeedLevel);
        var nextPill = s.DanmakuPillBackground;
        var nextEffect = Helpers.DanmakuTextEffects.Normalize(s.DanmakuTextEffect);
        var nextFamily = Helpers.UiFont.Current;

        var opacityChanged = Math.Abs(nextOpacity - _danmakuOpacity) > 0.001;
        var fontChanged = Math.Abs(nextFont - _danmakuFontSize) > 0.01;
        var speedChanged = nextLevel != _danmakuSpeedLevel;
        var pillChanged = nextPill != _danmakuPill;
        var effectChanged = nextEffect != _danmakuTextEffect;
        // UiFont 每次换字体都 new 一个 FontFamily, 引用不同即变化(同值时 SetFromSettings 不会广播)
        var familyChanged = !ReferenceEquals(nextFamily, _danmakuFont);

        // ★★★ 泳道高是"字号 × 胶囊开关"的**派生量**, 所以这里**无条件**同步 ——
        //   放在早退之前是关键: 否则"设置恰好等于默认值"时会早退, 泳道高就停在字段
        //   初始值上(那个初始值必须与默认配置一致 —— 2026-12-14 起默认底衬关, 按无胶囊算)。
        //   一旦初始值与默认配置对不上(例如默认胶囊开却按无胶囊算), 相邻胶囊会上下压在一起
        //   —— 正是"字号改了泳道没跟着改"那类历史 bug 的同一形状。
        _laneHeight = Helpers.DanmakuMotion.LaneHeight(nextFont, nextPill);

        if (!opacityChanged && !fontChanged && !speedChanged && !pillChanged
            && !effectChanged && !familyChanged) return;

        _danmakuOpacity = nextOpacity;
        _danmakuFontSize = nextFont;
        _danmakuSpeedLevel = nextLevel;
        _danmakuScrollSeconds = Helpers.DanmakuMotion.ScrollSeconds(nextLevel);
        _danmakuFixedSeconds = Helpers.DanmakuMotion.FixedSeconds(nextLevel);
        _danmakuPill = nextPill;
        _danmakuTextEffect = nextEffect;
        _danmakuFont = nextFamily;

        // 不透明度不需要清屏: 基线字段改完, 在飞的弹幕在下一帧自然按新基线渲染
        // (固定弹幕的 Opacity 每帧被"基线 × 淡出系数"覆写, 所以只改基线就够)。

        if (fontChanged || speedChanged || pillChanged || effectChanged || familyChanged)
        {
            // 布局变了, 在飞的那些按旧尺寸/旧速度继续飞会突然错位, 一并清掉
            ResetLanes();
            DanmakuCanvas.Children.Clear();
            _flying.Clear();
            if (_danmakuOn) StartDanmakuClock();
        }
    }

    /// <summary>
    /// 全局界面字体变化(2026-11-14, 来自设置页): 弹幕跟随同一字体。
    /// 窗口本体的字体由 FluentWindow 基类重设; 弹幕层在独立浮层可视树里不跟继承走,
    /// 所以这里显式走一遍外观重算(字宽变了 ⇒ 清屏重建, 见 ApplyDanmakuLook)。
    /// </summary>
    private void OnUiFontChanged()
    {
        if (_closing) return;
        // 视频区覆盖层(ForegroundWindow)不是 FluentWindow, 不跟窗口字体继承走;
        // 不在这里同步, 换字体后控制栏弹层里的 RTL 字幕名会重新变成空白项。
        if (_overlayKeyboardWindow != null) _overlayKeyboardWindow.FontFamily = UiFont.Current;
        ApplyDanmakuLook();
    }

    /// <summary>
    /// 全局字号/行距变化(2026-12-05)。
    ///
    /// ★ 窗口本体的文字**不需要**这里处理: XAML 用的是 DynamicResource, 字典一改值
    ///   WPF 自己就重新解析了。这里只补两处**代码算出来**的:
    ///   ① 倍速 HUD 的档位文字(ApplySpeedOsdRow 每次整份覆盖 FontSize, 资源引用压不住);
    ///   ② 弹幕层 —— 它在 LibVLC 的独立浮层可视树里, 且字号由 DanmakuFontScalePercent
    ///      单独控制, **刻意不跟** 全局字号(弹幕大小是观看距离的事, 与界面可读性无关)。
    ///      所以这里不动弹幕, 只记一条日志便于诊断。
    /// </summary>
    private void OnTextScaleChanged()
    {
        if (_closing) return;
        SyncSpeedOsdChips(animate: false);
        // 130% 及以上: 右栏六项操作从单行切成 3×2(见 PlayerInfoLayoutPolicy)。
        ApplyActionBarLayout();

        // 播完页互动按钮可能因窄窗收起; 字号变化后旧缓存宽度失效。
        // 先恢复并清缓存, 布局后由 ApplyEndHeaderResponsive 按新字号重新判断,
        // Background 优先级会在渲染前完成, 不会闪出一帧旧布局。
        if (_endPageVisible && EndInteractionActions?.Visibility == Visibility.Collapsed)
        {
            SetEndInteractionActionsVisible(true);
            _endInteractionActionsWidth = 0;
        }
        QueueEndHeaderRelayout();
    }
}
