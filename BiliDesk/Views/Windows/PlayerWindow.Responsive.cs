using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

/// <summary>
/// 窄窗自适应: 窗口/视频区一路缩小时的三套降级, 全部只改
/// Visibility / MinWidth / 窗口最小尺寸, 不碰播放链路。
///
///   ① 信息栏自动收起: 拖边缘缩到常规下限时把右侧信息栏收掉, 窗口才得以继续缩到 320;
///      宽度回到下限 +80 时自动放回来(迟滞)。
///   ② 顶栏降级: 按窗口宽度收起「听视频」, 再收「上/下一条 + 铺满窗口」。
///   ③ 控制栏分级: 按视频区宽度 &lt;520 / &lt;450 / &lt;350 逐级收起次要项。
///
/// 为什么是"断点 + 改 Visibility"而不是 VisualState: 与 SetChapterCompact 同一套手法 ——
/// 播放器是纯 code-behind, 顶栏与控制栏都不在 MVVM 里。断点按实际布局宽度量出, 不要随意调。
/// </summary>
public partial class PlayerWindow : PlayerSurface
{
    // ------------------------------------------------------------ ① 信息栏自动收起

    /// <summary>
    /// 「信息栏因窗口太窄而自动收起」是否开着。
    ///
    /// 它不是用户按出来的开关, 是窗口宽度的结果 —— 拖右边缘缩到常规下限
    /// (<see cref="NormalWindowMinWidth"/>, 基线 840, 150% 软件缩放下是 920) 时自动收起,
    /// 让窗口能继续缩到 320 (<see cref="FillWindowMinWidth"/>); 再拖宽到下限 +80 才回来。
    /// 收栏要用"正在拖边缘"(_modalResizeInProgress)当条件:
    /// 进出全屏、退出详情栏展开时窗口也会被系统夹到 840, 那不是"想继续缩小";
    /// 只看宽度的话, 点一下「还原详情栏」就会被当场收掉信息栏。
    /// 与另外四个收栏开关的关系见 <see cref="ApplyInfoPanelState"/>: 它只是又一条"该收"的理由。
    /// 登记在 PersistentFields: 窗口级布局状态(同 _isFillWindow), 换片不该把它弹回去。
    /// </summary>
    private bool _isInfoAutoCollapsed;

    /// <summary>拖窄到常规下限即收栏。+4 是给 WM_GETMINMAXINFO 的物理像素取整留的余量。</summary>
    private static double InfoAutoCollapseDragWidth => NormalWindowMinWidth + 4;

    /// <summary>宽度回到这里才把信息栏放回来(迟滞 80 DIP, 免得在触发点附近反复收放)。</summary>
    private static double InfoAutoCollapseRestoreWidth => NormalWindowMinWidth + 80;

    /// <summary>
    /// 非拖拽路径(退出铺满窗口)的收栏阈值: 严格低于常规下限, **不含下限本身** ——
    /// 退出详情栏展开时窗口会被夹到正好等于下限, 那时不该收栏。
    /// 不是 const: 下限随软件缩放变宽(issue #161), 见 NormalWindowMinWidth。
    /// </summary>
    private static double InfoAutoCollapseIdleWidth => NormalWindowMinWidth - 4;

    // ------------------------------------------------------------ 拖边缘时临时放低窗口下限

    /// <summary>本次拖边缘是否把 MinWidth 临时放宽到了 <see cref="FillWindowMinWidth"/>。</summary>
    private bool _edgeResizeMinWidthRelaxed;

    /// <summary>
    /// 拖边缘缩放**启动之前**把窗口下限临时放宽到 320(<see cref="FillWindowMinWidth"/>)，
    /// 让"拖到 840 自动收起信息栏"之后能在**同一次拖动**里继续缩小。
    ///
    /// 根因: Windows 的原生 modal sizing 循环在 `WM_NCLBUTTONDOWN` 之后的第一次
    /// `WM_GETMINMAXINFO` 就把 min track 缓存住(消息顺序: NCLBUTTONDOWN → GETMINMAXINFO →
    /// ENTERSIZEMOVE → 每步 SIZE)。而 <see cref="RefreshInfoPanelAutoCollapse"/> 要等拖到下限
    /// 才把 MinWidth 改成 320, 这对已经在跑的循环无效 —— 窗口被缓存的 840 卡住,
    /// 表现就是"继续拖没反应, 得松手再按"。所以必须在循环启动前先把下限降下来。
    ///
    /// 两条进入原生缩放的路都要覆盖:
    ///   · 视频区盖住边缘(TryBeginEdgeResize 直接调 DefWindowProc) —— 调用前自己调本方法;
    ///   · 右侧信息栏盖住右边缘(WindowChrome 原生命中) —— 由 NonClientHitTestHook 拦
    ///     `WM_NCLBUTTONDOWN` 调本方法。
    ///
    /// 只对"信息栏可能自动收起"的常规布局放宽: 全屏/铺满/小窗/详情栏展开各有自己的下限
    /// (320/320/320/480), 不该被这里改动。
    /// 松手后由 <see cref="OnModalMoveResizeEnded"/> 调 ApplyInfoPanelState 把真实下限还回去。
    /// </summary>
    private void RelaxMinWidthForEdgeResize(int hitTest)
    {
        if (IsEmbeddedSurface || _closing || !IsLoaded) return;
        // 只处理能改变宽度的边/角(上/下边只改高度, 放宽宽度下限没有意义)
        if (hitTest is not (HtLeft or HtRight or HtTopLeft or HtTopRight or HtBottomLeft or HtBottomRight))
            return;
        // 只有常规布局(信息栏可能因窗口变窄而自动收起)才需要放宽; 其余布局下限本来就更低
        if (_isFullscreen || _isFillWindow || _isMiniWindow || _isInfoExpand) return;
        if (WindowState != WindowState.Normal) return;
        // 已经是低限(自动收起态)就不用动, 免得把"松手复位"也标记上
        if (MinWidth <= FillWindowMinWidth + 0.5) return;
        MinWidth = FillWindowMinWidth;
        _edgeResizeMinWidthRelaxed = true;
    }

    /// <summary>
    /// 按窗口宽度重算"要不要自动收信息栏", 真的变了才套用布局。
    ///
    /// <paramref name="widthShrinking"/> = 这次尺寸变化里**宽度确实变小了**
    /// (直接取 <c>SizeChangedEventArgs.WidthChanged</c>): 只拖高度/只挪位置不能被当成"想缩窄",
    /// 否则在 840 宽（卡着下限）时拉一下高度, 信息栏也会莫名其妙消失。
    /// </summary>
    private void RefreshInfoPanelAutoCollapse(double width, bool widthShrinking)
    {
        if (_closing) return;
        // 全屏/铺满/小窗/详情栏展开各有自己的收栏开关, 这里不参与判定;
        // 退出它们时由各自的收尾代码再调一次(见 ApplyFullscreenLayout / ToggleFillWindow /
        // ExitMiniWindow), 那时这些开关已经关掉了。
        if (_isFullscreen || _isFillWindow || _isMiniWindow || _isInfoExpand) return;
        if (width <= 0) return;

        // "拖窄到下限"必须三个条件同时成立: 宽度变小了、正在拖边缘(模态缩放)、
        // 宽度已经贴到 840。少一条都会误伤:
        //   · 少了 _modalResizeInProgress ⇒ 启动时按记忆尺寸先把 Width 赋成 700 再被 MinWidth
        //     夹回 840, 那一下也会被当成"想缩窄";
        //   · 少了 WidthChanged ⇒ 在 840 宽时拉一下高度, 信息栏也消失。
        var userShrinking = widthShrinking && _modalResizeInProgress;
        var collapse = _isInfoAutoCollapsed
            ? width < InfoAutoCollapseRestoreWidth
            : (userShrinking && width <= InfoAutoCollapseDragWidth) || width < InfoAutoCollapseIdleWidth;
        if (collapse == _isInfoAutoCollapsed) return;

        _isInfoAutoCollapsed = collapse;
        ApplyInfoPanelState();
    }

    // ------------------------------------------------------------ ② 顶栏降级

    /// <summary>
    /// 顶栏右列在窄窗里按宽度收起次要按钮。
    ///
    /// 阈值依据: 右列含听视频图标、四颗 34 图标按钮、窗口按钮(3×46)与左右边距,
    /// 两个阈值给标题保留约 50 DIP 的余量(否则窄窗标题几乎只剩省略号)。
    /// 听视频改成图标按钮后右列实际更窄, 但阈值暂不下调: 少让一次位只是顶栏更早收起一颗次要按钮,
    /// 下调反而让窄窗里的标题更挤。
    /// 让位顺序从最不重要开始: 听视频 → 上/下一条(Alt+←/→ 仍然可用) →
    /// 铺满窗口(窗口窄到这个程度时信息栏必然已自动收起, 这颗按钮已是空操作)。
    /// 窗口按钮(最小化/最大化/关闭)与标题永不让位 —— 标题只会被省略号截断。
    /// 「小窗」「窗口置顶」也不让位: 它们是窗口级控件, 收起了就只剩快捷键一条路。
    /// </summary>
    private const double TopBarCompactWidth = 514;
    private const double TopBarTinyWidth = 434;

    private void ApplyTopBarCompaction(double width)
    {
        if (BtnListen == null || BtnPrevVideo == null || BtnNextVideo == null
            || BtnFillWindow == null) return;
        var compact = width > 0 && width < TopBarCompactWidth;
        var tiny = width > 0 && width < TopBarTinyWidth;
        // 「听视频」的显隐有两个来源: 这里(窄窗) 与 UpdateListenButtonState(直播/本地没有音轨)。
        // 两边都收敛到这一句, 判断用 _listenUsable —— 否则谁后调用谁说了算,
        // 会出现"换成直播后按钮又冒出来"或反过来。
        BtnListen.Visibility = !compact && _listenUsable ? Visibility.Visible : Visibility.Collapsed;
        BtnPrevVideo.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        BtnNextVideo.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        BtnFillWindow.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------ ③ 窄视频区控制栏

    /// <summary>
    /// 视频区窄于这个宽度时, 控制栏先收起"弹幕区域"和音量滑杆这两个次要项。
    ///
    /// 背景(issue #31): 竖屏副屏 864 DIP, 右栏占 400 后视频只剩 464 DIP;
    /// 操作行放不下就会挤成一团甚至被裁掉。现在控制栏虽收窄成居中的悬浮胶囊,
    /// 但正常档给音量滑杆固定预留了 120px 展开位, 视频区 <520 时仍按原档位先收掉
    /// 音量滑杆(同时把音量区 Width 从 120 收到 40)与弹幕区域, 保证窄窗不挤。
    /// 用 VideoAreaRoot 的实际宽度判断而不是窗口宽度: 信息栏一收/一展、
    /// 窗口一拖, 视频列宽度都会变, 这个信号最直接。
    /// 上/下一个视频的两颗箭头不归这里管(它们放在顶栏「铺满窗口」右边),
    /// 顶栏本来就是另一套布局, 别为了它们动控制栏的阈值。
    /// </summary>
    private const double CompactControlBarWidth = 520;

    /// <summary>
    /// 视频区窄于这个宽度时, 再收起「倍速 + 清晰度 + 两条分隔线」。
    ///
    /// 倍速(39)与清晰度(40)是仅有的两个文字按钮, 也是这一档里最宽的两项;
    /// 两条分隔线(各 15)在只剩图标按钮时成了多余的竖线, 一起收掉。
    /// </summary>
    private const double TinyControlBarWidth = 450;

    /// <summary>
    /// 视频区窄于这个宽度时, 整块音量热区让位。
    /// 音量仍可用键盘 ↑/↓、M 静音或视频区滚轮调节, 这是让"最小窗口"不裁按钮的取舍。
    /// </summary>
    private const double MicroControlBarWidth = 350;

    /// <summary>正常档音量热区的固定宽度: 提前预留展开滑杆的位置, 展开时外层宽度不变、不推挤按钮。</summary>
    private const double VolumeHoverAreaReservedWidth = 120;

    /// <summary>窄档收起音量滑杆后, 音量热区只留"图标 + 一点余量"的宽度(原来 XAML 里 MinWidth 压到 40)。</summary>
    private const double VolumeHoverAreaCompactWidth = 40;

    /// <summary>宽屏下胶囊面板的舒适最小宽度(保留足够进度条行程与左右呼吸间距, 但不铺满全屏)。</summary>
    private const double ComfortableControlBarMinWidth = 620;

    private void OnVideoAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (BtnDanmakuArea == null || VolumeSlider == null) return;
        var width = e.NewSize.Width;
        ApplyControlBarTiers(width);
        // 播完页推荐网格按视频区宽度分档(4/3/2 列), 尺寸一变要重算(见 PlayerWindow.EndPage.cs)。
        QueueEndPageRelayout();
        // 字幕的字号/最大宽跟着视频区尺寸走(全屏/铺满/窄窗都要重算)
        ApplySubtitleStyle();
        // 章节胶囊: 窄窗收成图标按钮。
        // 阈值(820)比这里收弹幕区域/音量滑杆的 520 高 —— 章节胶囊是最"软"的一项,
        // 该在它们之前先让位; 但它只换形态不收入口(600px 的窗口里照样要能跳章)。
        SetChapterCompact(width > 0 && width < ChapterCompactWidth);

        // 展开态兜底: 视频区尺寸一变, LibVLCSharp 就会把浮层窗口重新摆位甚至重新 Show 出来,
        // 左上角会漏出一条闪动的播放器边。排到布局之后(Loaded)再藏一次: 当场藏的话库的摆位
        // 可能紧接着又把它显示出来。
        if (_isInfoExpand)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RehideVideoOverlayIfExpanded));

        // 聆听态: 尺寸一变, 浮层子 HWND 会被重新摆位, 中间那几十毫秒露出底下白底的视频 HWND
        // (改大小时白屏不停闪), 所以这里只压黑底色挡白底。
        // 这里不调 SyncVideoOverlayWithVideoView: 模态拖动的每一帧都会走到 SizeChanged,
        // 浮层落点由原生层的 WM_WINDOWPOSCHANGING 钉住(见 OnOverlayWindowPosChanging),
        // 在这里再补一次只是重复劳动, 而且会与拖动循环抢同一帧。
        if (_isListenMode)
        {
            EnsureListenOverlayBackdropOpaque();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_closing || !_isListenMode) return;
                EnsureListenOverlayBackdropOpaque();
            }));
        }
    }

    /// <summary>按视频区宽度把控制栏切到对应档位(窄窗逐级收起次要项)。</summary>
    private void ApplyControlBarTiers(double width)
    {
        if (BtnDanmakuArea == null || VolumeSlider == null) return;
        // MinWidth 不能写死 620: 窄视频区里 WPF 的 MinWidth 会压过父容器可用宽度, 把内层 Border 撑出屏幕。
        // 夹到「视频区宽 − 20 外边距」以内, 保证窄屏自动退化成贴边的自适应胶囊而不溢出。
        if (ControlBarPanel != null && width > 0)
            ControlBarPanel.MinWidth = Math.Min(ComfortableControlBarMinWidth, Math.Max(0, width - 20));

        var compact = width > 0 && width < CompactControlBarWidth;
        var tiny = width > 0 && width < TinyControlBarWidth;
        var micro = width > 0 && width < MicroControlBarWidth;

        BtnDanmakuArea.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        VolumeSlider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        // 窄窗收起滑杆时, 悬停展开出来的那截宿主宽度也要一起归零 ——
        // 否则滑杆没了, 却留着一块空白占着预留位。
        if (compact && VolumeSliderHost != null)
        {
            VolumeSliderHost.BeginAnimation(FrameworkElement.WidthProperty, null);
            VolumeSliderHost.Width = 0;
            HideVolumePctHint();
        }
        if (VolumeHoverArea != null)
        {
            VolumeHoverArea.Width = compact ? VolumeHoverAreaCompactWidth : VolumeHoverAreaReservedWidth;
            // 极窄: 整块音量让位(理由见 MicroControlBarWidth)。
            VolumeHoverArea.Visibility = micro ? Visibility.Collapsed : Visibility.Visible;
            if (micro)
            {
                AnimateVolumeHost(0);
                HideVolumePctHint();
            }
        }
        // 再窄一档: 两个文字按钮 + 分隔线让位(理由见 TinyControlBarWidth)。
        if (SpeedBtn != null) SpeedBtn.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        if (BtnQuality != null) BtnQuality.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        if (ControlBarSep1 != null) ControlBarSep1.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        if (ControlBarSep2 != null) ControlBarSep2.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
    }
}
