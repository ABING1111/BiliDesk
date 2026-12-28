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

public partial class PlayerWindow : PlayerSurface
{

    // ------------------------------------------------------------ 关闭

    /// <summary>单窗口模式: 窗口边缘属于主窗口, 覆盖层 HWND 跟着宿主可见性明确显隐。</summary>
    internal void NotifySurfaceVisibilityChanged(bool visible)
    {
        // 隐藏必须无条件执行：关闭/休眠时 _closing 已置 true，若也 return 会把 ForegroundWindow
        // （弹幕、音量气泡、控制栏/进度条）整块留在主界面上。
        if (!visible)
        {
            ApplyVideoOverlayVisibility(true);
            return;
        }
        if (_closing) return;
        SyncVideoOverlayWithVideoView(bringToTop: true);
        ApplyVideoOverlayVisibility(_isInfoExpand);
    }

    /// <summary>
    /// 把视频覆盖层从屏幕上摘下来。
    ///
    /// 覆盖层仍是 LibVLCSharp 的 ForegroundWindow, 但已经被改造成 PlayerWindow 的
    /// **子 HWND**。关闭时先退掉布局同步, 再清空内容并 Hide, 避免"秒关"后控制栏/弹幕
    /// 作为残影留在桌面上。
    /// </summary>
    /// <summary>暖池预热/休眠期间彻底压住 ForegroundWindow（弹幕/控制栏/提示浮层都在里面），正式打开再放开。</summary>
    internal void SetOverlaySuppressed(bool suppressed)
    {
        if (VideoView is MpvVideoView mv) mv.SuppressOverlayShow = suppressed;
        if (!suppressed) return;
        try { (_overlayKeyboardWindow ?? VideoView?.ForegroundWindow)?.Hide(); } catch { /* 尚未创建 */ }
    }

    private void DetachVideoOverlay()
    {
        UnhookVideoOverlayLayoutSync();
        _videoOverlayIntegrated = false;
        try { VideoView.Content = null; } catch { }
        try { _overlayKeyboardWindow?.Hide(); } catch { }
    }

    // ------------------------------------------------------------ 把浮层变成主窗口的子 HWND

    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int GWL_STYLE = -16;
    private const uint SwpNoCopyBits = 0x0100;
    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;
    /// <summary>窗口位置/尺寸**即将**变化(可在此改 WINDOWPOS 结构体拦下)。</summary>
    private const int WM_WINDOWPOSCHANGING = 0x0046;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    private bool _videoOverlayIntegrated;
    private bool _videoOverlayLayoutHooked;
    private HwndSource? _videoOverlayModalGuardSource;
    private bool _restoreOverlayAfterModal;

    /// <summary>
    /// 把 LibVLCSharp 的 ForegroundWindow 从独立顶层窗口改造成 PlayerWindow 的子 HWND。
    ///
    /// 为什么必须改 HWND 层级, 而不是只在拖动时同步或隐藏:
    ///   控制栏/弹幕在一个 AllowsTransparency 的 WPF Window 里。只要它还是顶层窗口,
    ///   Windows 的贴靠布局预览就只合成主窗口, 浮层会以清晰的原始像素留在预览外面。
    ///   改成子 HWND 后, 它会和视频 HWND 一起成为主窗口的一部分, 拖动、贴靠、任务栏
    ///   缩略图都按同一个窗口矩形合成。
    ///
    /// 实现: 保留库的 WPF 可视树与输入处理, 只把原生 HWND 的样式改为 WS_CHILD 并
    ///   SetParent 到 PlayerWindow。Windows 8+ 支持 layered child window, 因此 WPF 的
    ///   逐像素透明仍然有效(透明区能透出下面的视频 HWND)。
    /// </summary>
    private void IntegrateVideoOverlayIntoWindow(Window fw)
    {
        if (_closing || _videoOverlayIntegrated) return;
        try
        {
            var ownerHwnd = HostHandle;
            var overlayHwnd = new WindowInteropHelper(fw).Handle;
            if (ownerHwnd == IntPtr.Zero) return;
            if (overlayHwnd == IntPtr.Zero)
            {
                // OnLoaded 时库可能刚 new 出 ForegroundWindow, 还没 Show, 此时没有 HWND。
                // 等它真正实体化后再集成; 只订阅一次, 成功后由 Integrate 内部摘掉。
                fw.SourceInitialized -= OnVideoOverlaySourceInitialized;
                fw.IsVisibleChanged -= OnVideoOverlayVisibilityChanged;
                fw.SourceInitialized += OnVideoOverlaySourceInitialized;
                fw.IsVisibleChanged += OnVideoOverlayVisibilityChanged;
                return;
            }

            // owned window 语义会强制它保持顶层; 先解除, 再改样式/父窗口。
            var originalOwner = fw.Owner;
            var originalStyle = GetWindowLongPtr(overlayHwnd, GWL_STYLE);
            fw.Owner = null;
            var style = WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS | (fw.IsVisible ? WS_VISIBLE : 0);
            SetWindowLongPtr(overlayHwnd, GWL_STYLE, new IntPtr(style));
            SetParent(overlayHwnd, ownerHwnd);
            if (GetParent(overlayHwnd) != ownerHwnd)
            {
                // 极旧系统/异常窗口树上 SetParent 可能失败: 还原样式与 Owner, 不让浮层半残。
                SetWindowLongPtr(overlayHwnd, GWL_STYLE, originalStyle);
                if (originalOwner != null) fw.Owner = originalOwner;
                return;
            }

            // 先置位再动后续事件, 避免 Owner/IsVisible 变化触发重入集成。
            _videoOverlayIntegrated = true;
            // 库仍按"顶层窗口"订阅 LocationChanged/LayoutUpdated, 会用它自己的屏幕坐标
            // 覆盖子窗口位置。改成子窗口后必须摘掉这三条对齐路径, 由下面按客户区坐标同步。
            // 摘不干净(库每次 Show/模板重建都会重挂), 所以再挂一层原生兜底:
            //   模态拖动期间由 WM_WINDOWPOSCHANGING 把落点钉回布局算出来的矩形。
            DetachLibVlcOverlayAlignment(fw);
            HookOverlayWindowPosPin(fw);
            fw.SourceInitialized -= OnVideoOverlaySourceInitialized;
            fw.IsVisibleChanged -= OnVideoOverlayVisibilityChanged;
            HookVideoOverlayLayoutSync();
            SyncVideoOverlayWithVideoView(bringToTop: true);
        }
        catch { /* 集成失败时保留库原来的顶层浮层, 播放与键盘处理仍可用 */ }
    }

    private void OnVideoOverlaySourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window fw) IntegrateVideoOverlayIntoWindow(fw);
    }

    private void OnVideoOverlayVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Window { IsVisible: true } fw) IntegrateVideoOverlayIntoWindow(fw);
    }

    /// <summary>摘掉 LibVLCSharp 内部按顶层窗口坐标对齐的三个事件处理器。</summary>
    private static void DetachLibVlcOverlayAlignment(Window fw)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = fw.GetType();
        var host = type.GetField("_wndhost", flags)?.GetValue(fw) as Window;
        var background = type.GetField("_bckgnd", flags)?.GetValue(fw) as FrameworkElement;

        try
        {
            if (host != null && type.GetMethod("Wndhost_LocationChanged", flags) is { } moved)
                host.LocationChanged -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), fw, moved);
        }
        catch { /* 库内部实现变化时不影响已完成的子窗口集成 */ }

        if (background == null) return;
        try
        {
            if (type.GetMethod("Bckgnd_LayoutUpdated", flags) is { } layout)
                background.LayoutUpdated -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), fw, layout);
        }
        catch { }
        try
        {
            if (type.GetMethod("Bckgnd_SizeChanged", flags) is { } size)
                background.SizeChanged -= (SizeChangedEventHandler)Delegate.CreateDelegate(typeof(SizeChangedEventHandler), fw, size);
        }
        catch { }
    }

    private void HookVideoOverlayLayoutSync()
    {
        HookVideoOverlayModalGuard();
        if (_videoOverlayLayoutHooked) return;
        _videoOverlayLayoutHooked = true;
        VideoView.LayoutUpdated += OnVideoOverlayLayoutChanged;
        VideoView.SizeChanged += OnVideoOverlayLayoutChanged;
        DpiChanged += OnVideoOverlayDpiChanged;
    }

    private void UnhookVideoOverlayLayoutSync()
    {
        UnhookVideoOverlayModalGuard();
        UnhookOverlayWindowPosPin();
        // 单窗口模式的非客户区钩子挂在主窗口 HwndSource 上: 不摘掉会留住已关闭的播放器视图。
        if (_nonClientHookSource != null)
        {
            try { _nonClientHookSource.RemoveHook(NonClientHitTestHook); } catch { }
            _nonClientHookSource = null;
        }
        if (!_videoOverlayLayoutHooked) return;
        _videoOverlayLayoutHooked = false;
        VideoView.LayoutUpdated -= OnVideoOverlayLayoutChanged;
        VideoView.SizeChanged -= OnVideoOverlayLayoutChanged;
        DpiChanged -= OnVideoOverlayDpiChanged;
    }

    /// <summary>
    /// 拖动/缩放期间保护覆盖层。
    ///
    /// 模态移动/缩放(WM_ENTERSIZEMOVE)期间:
    ///   · 聆听态一直保留覆盖层(面板本身是不透明底色, 隐藏后会露出无画面的视频 HWND);
    ///   · 视频态只在"正常播放且没有任何视频区遮罩"时隐藏覆盖层(老策略);
    ///     有遮罩(缓冲/加载/失败/播完)或引擎不在 Playing/正在 seek 时**必须保留** ——
    ///     刚起播第一次缓冲时 mpv 还没有帧可露, 把 LoadingOverlay 连同浮层一起藏掉会露出白底,
    ///     缓冲结束才恢复(见 Helpers/PlayerModalOverlayPolicy)。
    /// 两种模式在模态期间都用布局坐标同步(见 <see cref="SyncVideoOverlayWithVideoView"/>),
    /// 并且在原生层钉住落点(见 <see cref="OnOverlayWindowPosChanging"/>)。
    /// </summary>
    private void HookVideoOverlayModalGuard()
    {
        try
        {
            var source = HwndSource.FromHwnd(HostHandle);
            if (source == null || ReferenceEquals(source, _videoOverlayModalGuardSource)) return;
            UnhookVideoOverlayModalGuard();
            _videoOverlayModalGuardSource = source;
            source.AddHook(OnVideoOverlayModalGuardWndProc);
        }
        catch { /* 钩子失败不影响播放, 布局/DPI 事件仍会同步 */ }
    }

    private void UnhookVideoOverlayModalGuard()
    {
        if (_videoOverlayModalGuardSource == null) return;
        try { _videoOverlayModalGuardSource.RemoveHook(OnVideoOverlayModalGuardWndProc); }
        catch { /* 句柄可能已经销毁 */ }
        _videoOverlayModalGuardSource = null;
    }

    private IntPtr OnVideoOverlayModalGuardWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_ENTERSIZEMOVE)
        {
            _overlayModalMoving = true;
            // 聆听态: 面板就是不透明底色本身, 藏了会露出白底视频 HWND, 所以保留它。
            //
            // 拖动漂移的两个来源:
            //   1) 子 HWND 的 SetWindowPos 坐标相对父客户区, 而模态循环里 Windows 直接改窗口屏幕位置,
            //      WPF 的 Left/Top 尚未跟上; 拿 PointToScreen 相减会把这段位移混进去再加一次。
            //      同步一律用布局坐标(见 SyncVideoOverlayWithVideoView), 与屏幕位置无关。
            //   2) LibVLCSharp 的 ForegroundWindow 仍订阅 LocationChanged/LayoutUpdated 并写 Left/Top;
            //      reparent 成 WS_CHILD 后那是客户区坐标, 于是每帧把位移再叠一次。
            //      见 OnOverlayWindowPosChanging。
            if (_isListenMode)
            {
                _restoreOverlayAfterModal = false;
                EnsureListenOverlayBackdropOpaque();
                SyncVideoOverlayWithVideoView();
                return IntPtr.Zero;
            }
            // 拖动/缩放期间不能露出"没有帧的视频区"(刚起播第一次缓冲时会整块变白):
            // 只要引擎不是干净的在播、或正显示视频区遮罩/正在跳转, 就保留浮层只做对齐。
            // 拖动漂移的两个来源与聆听态同一套处理: 布局坐标同步 + OnOverlayWindowPosChanging 钉位。
            if (ShouldKeepVideoOverlayDuringModal())
            {
                _restoreOverlayAfterModal = false;
                SyncVideoOverlayWithVideoView();
                return IntPtr.Zero;
            }
            _restoreOverlayAfterModal = _overlayKeyboardWindow is { IsVisible: true };
            try { _overlayKeyboardWindow?.Hide(); } catch { }
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            _overlayModalMoving = false;
            // 松手: 几何已落定, 再按布局坐标对齐一次(同一套算法, 没有"换算法"的接缝)。
            var restore = _restoreOverlayAfterModal;
            _restoreOverlayAfterModal = false;
            if (restore && !_closing && !_isInfoExpand)
                ApplyVideoOverlayVisibility(false);
            else
                SyncVideoOverlayWithVideoView();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 模态移动/缩放期间是否应保留视频区浮层窗口(不隐藏)。
    /// 判定本体在 <see cref="PlayerModalOverlayPolicy.ShouldKeepOverlay"/>: 聆听态 / 有遮罩 /
    /// 非 Playing(缓冲、加载、暂停、出错、播完) / 正在跳转, 任一成立就保留浮层。
    /// 只有"正常出帧 + 无遮罩 + 没在跳转"才沿用隐藏浮层的老策略。
    /// </summary>
    private bool ShouldKeepVideoOverlayDuringModal()
    {
        var seeking = _isSeeking || _pendingSeekMs >= 0 || _queuedSeekMs >= 0;
        return PlayerModalOverlayPolicy.ShouldKeepOverlay(
            listenMode: _isListenMode,
            maskVisible: IsVideoAreaMaskVisible(),
            playing: SafePlayerState() == PlayerEngineState.Playing,
            seeking: seeking);
    }

    /// <summary>视频区是否正显示任一全区域遮罩(加载/缓冲、失败、播完、聆听)。</summary>
    private bool IsVideoAreaMaskVisible()
    {
        static bool Visible(UIElement? element)
            => element != null && element.Visibility == Visibility.Visible;
        return Visible(LoadingOverlay) || Visible(FailOverlay) ||
               Visible(EndOverlay) || Visible(ListenOverlay);
    }

    /// <summary>
    /// 模态移动/缩放进行中，视频区变成“没有帧可安全裸露”（遮罩出现，或引擎已不在 Playing）。
    /// 若进入模态时已经按老策略把浮层藏掉了，这里立刻把浮层重新显示出来，让遮罩/界面盖住视频区，
    /// 不能等松手 —— 否则整个拖动过程露出的都是没有帧的浅色底。
    /// 浮层本来就显示着（进入时已按策略保留）则只需补一次几何同步。
    /// </summary>
    private void OnVideoAreaMaskVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (_closing || !_overlayModalMoving || !IsVideoAreaMaskVisible()) return;
        TryReshowOverlayDuringModal(needsCover: true);
    }

    /// <summary>
    /// 心跳里的兜底：拖动中途引擎进入缓冲/切换清晰度等非 Playing 态时，遮罩可能还要约 1 秒才弹出来；
    /// 这段时间若浮层已被隐藏，同样立刻叫回来（覆盖“拖到一半才卡顿”的窗口期）。
    /// </summary>
    private void EnsureOverlayCoveredDuringModalIfNotPlaying()
    {
        if (_closing || !_overlayModalMoving || _isListenMode) return;
        if (IsVideoAreaMaskVisible() || SafePlayerState() != PlayerEngineState.Playing)
            TryReshowOverlayDuringModal(needsCover: true);
    }

    /// <summary>
    /// 按 <see cref="PlayerModalOverlayPolicy.NeedsOverlayReshow"/> 决定是否把模态期间被隐藏的浮层叫回来。
    /// </summary>
    private void TryReshowOverlayDuringModal(bool needsCover)
    {
        var fw = _overlayKeyboardWindow ?? VideoView?.ForegroundWindow;
        if (fw == null) return;
        if (PlayerModalOverlayPolicy.NeedsOverlayReshow(_overlayModalMoving, !fw.IsVisible, needsCover, _isInfoExpand))
        {
            _restoreOverlayAfterModal = true;
            ApplyVideoOverlayVisibility(false);
        }
        else if (fw.IsVisible)
        {
            SyncVideoOverlayWithVideoView();
        }
    }

    /// <summary>
    /// 拖动/缩放期间**钉住**子浮层的落点。
    ///
    /// 为什么需要它: 把 ForegroundWindow reparent 成 WS_CHILD 之后,
    ///   LibVLCSharp 自己那三条对齐路径(<c>Wndhost_LocationChanged</c> / <c>Bckgnd_LayoutUpdated</c>
    ///   / <c>Bckgnd_SizeChanged</c>)并没有全摘掉 —— 它们写的是 <c>Left/Top</c>, 对顶层窗口是
    ///   屏幕坐标, 对 WS_CHILD 子窗口却是父客户区坐标。于是库每帧把"窗口在屏幕上的位置"
    ///   当成"相对父窗口的位置"写下去, 位移被反复叠加(窗口左移 100 ⇒ 库写 Left=100 ⇒
    ///   子窗口相对父窗口再偏 100 ⇒ 屏幕上偏 200), 按住窗口拖动时聆听画布会漂移。
    ///
    /// 修法选择: 不去和库抢着"摘干净所有订阅"(它每次 Show/模板重建都会重挂, 摘不彻底),
    ///   而是在原生层兜底 —— 模态循环期间的 <c>WM_WINDOWPOSCHANGING</c> 里, 把位置/尺寸
    ///   改回我们按布局算出来的值。它拦的是所有来源(库的 WPF 写入、Windows 自己的 Z 序调整),
    ///   不依赖反射细节; 改的是 `WINDOWPOS` 结构体本身, 不额外发 SetWindowPos, 不会和拖动循环打架;
    ///   库将来升级改了字段名也不会静默失效。
    /// 只钉位置/尺寸, 不动 Z 序与 SWP_* 标志位 —— 那些还要照常生效。
    /// </summary>
    private void HookOverlayWindowPosPin(Window fw)
    {
        try
        {
            var hwnd = new WindowInteropHelper(fw).Handle;
            if (hwnd == IntPtr.Zero) return;
            var source = HwndSource.FromHwnd(hwnd);
            if (source == null || ReferenceEquals(source, _overlayPosPinSource)) return;
            UnhookOverlayWindowPosPin();
            _overlayPosPinSource = source;
            source.AddHook(OnOverlayWindowPosChanging);
        }
        catch { /* 拿不到就退回"松手后对齐一次", 顶多拖动时偏, 不影响播放 */ }
    }

    private void UnhookOverlayWindowPosPin()
    {
        if (_overlayPosPinSource == null) return;
        try { _overlayPosPinSource.RemoveHook(OnOverlayWindowPosChanging); }
        catch { /* 句柄可能已销毁 */ }
        _overlayPosPinSource = null;
    }

    private HwndSource? _overlayPosPinSource;

    /// <summary>
    /// 模态拖动/缩放期间把子浮层的目标矩形改回布局算出来的值(见 <see cref="HookOverlayWindowPosPin"/>)。
    ///
    /// 视频态也钉: 那时浮层被 Hide 掉, 用户看不见, 但它的 HWND 照样会被库按屏幕坐标推到
    ///   "窗口左边界 × 2"的位置 —— 松手后 Show + 对齐虽然能拉回来, 中间那一帧仍会露一下
    ///   (全屏/最大化时尤其明显)。
    /// 只在模态循环里动手: 平时窗口没在动, 库与我们的算法结果一致, 不需要抢。
    /// </summary>
    private IntPtr OnOverlayWindowPosChanging(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam,
        ref bool handled)
    {
        if (msg != WM_WINDOWPOSCHANGING) return IntPtr.Zero;
        if (_closing || !_videoOverlayIntegrated || !_overlayModalMoving) return IntPtr.Zero;
        if (!TryComputeOverlayClientRect(out var x, out var y, out var w, out var h)) return IntPtr.Zero;

        // 必须用结构体读写, 不能手算字节偏移: WINDOWPOS 前两个成员是 HWND,
        //   在 x64 上各占 8 字节, 按 4 字节硬算会把 x/y 写进 hwndInsertAfter 里。
        var pos = Marshal.PtrToStructure<NativeWindowPos>(lParam);
        pos.X = x;
        pos.Y = y;
        pos.Cx = w;
        pos.Cy = h;
        Marshal.StructureToPtr(pos, lParam, false);
        return IntPtr.Zero;
    }

    /// <summary>Win32 <c>WINDOWPOS</c>。字段顺序/宽度必须与原生结构一致。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowPos
    {
        public IntPtr Hwnd;
        public IntPtr HwndInsertAfter;
        public int X;
        public int Y;
        public int Cx;
        public int Cy;
        public uint Flags;
    }

    /// <summary>
    /// 是否正处于"按住窗口拖动/拖边缘缩放"的模态循环(WM_ENTERSIZEMOVE → WM_EXITSIZEMOVE)。
    /// 模态期间由 <see cref="OnOverlayWindowPosChanging"/> 在原生层钉住子浮层的落点。
    /// </summary>
    private bool _overlayModalMoving;

    /// <summary>
    /// 用**布局坐标**算出子浮层应当占的客户区矩形(物理像素)。
    ///
    /// 为什么不用 PointToScreen: 子 HWND 的 SetWindowPos 坐标相对父客户区,
    ///   而 PointToScreen 给的是屏幕坐标 —— 两者相差父窗口自己的位置。模态拖动时 Windows
    ///   直接改窗口位置, WPF 的 Left/Top 还没跟上, 相减就混进这段位移量, 写回子窗口等于又加一次。
    ///   TransformToAncestor 只读排版结果, 与窗口在屏幕上的位置无关。
    /// 换算本体在 <see cref="VideoOverlayGeometry.TryClientRect"/>(纯函数, 有单测)。
    /// </summary>
    private bool TryComputeOverlayClientRect(out int x, out int y, out int width, out int height)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;

        var vv = VideoView;
        if (_closing || vv == null) return false;

        var w = vv.ActualWidth;
        var h = vv.ActualHeight;
        if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0) return false;

        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var transform = vv.TransformToAncestor(HostWindow);
            var origin = transform.Transform(new Point(0, 0));
            var end = transform.Transform(new Point(w, h));
            return VideoOverlayGeometry.TryClientRect(
                origin.X, origin.Y, end.X, end.Y, dpi.DpiScaleX, dpi.DpiScaleY,
                out x, out y, out width, out height);
        }
        catch
        {
            // 可视树正在拆解/切换显示器: 下一次布局/DPI 事件会再算一次。
            return false;
        }
    }

    /// <summary>
    /// 按**布局坐标**把子浮层铺到 VideoView 上(唯一改子浮层几何的地方)。
    ///
    /// 为什么全部走布局坐标而不是屏幕坐标: 见 <see cref="TryComputeOverlayClientRect"/>。
    ///   拖动、缩放、DPI 变化、多屏负坐标都由 TransformToAncestor + DPI 处理, 不需要
    ///   "模态期间换一套算法" —— 否则松手那一下会跳一格。
    /// </summary>
    private void SyncVideoOverlayWithVideoView(bool bringToTop = false)
    {
        if (_closing || !_videoOverlayIntegrated || VideoView == null ||
            _overlayKeyboardWindow is not { IsVisible: true } fw) return;

        try
        {
            var overlayHwnd = new WindowInteropHelper(fw).Handle;
            if (overlayHwnd == IntPtr.Zero) return;
            if (!TryComputeOverlayClientRect(out var x, out var y, out var w, out var h)) return;

            var flags = SwpNoActivate | SwpNoCopyBits | (bringToTop ? 0 : SwpNoZOrder);
            SetWindowPos(overlayHwnd, IntPtr.Zero, x, y, w, h, flags);
        }
        catch { /* 可视树正在拆解或切换显示器时跳过, 下一次布局/DPI 事件会再同步 */ }
    }

    /// <summary>
    /// 聆听态下把主窗口的视频区底色压成**不透明的「听视频」画布色**。
    ///
    /// 为什么需要: 面板是子 HWND, 主窗口重绘/子窗口重摆位之间总有几十毫秒的空档,
    ///   那段时间露出来的是 <c>VideoAreaRoot</c> 的 #01000000(近透明) —— 再往下就是
    ///   没有内容的 LibVLC 视频 HWND(白底)。聆听态本来就不显示画面, 所以这里可以
    ///   放心把它压成实色; 退出聆听时由 <see cref="RestoreListenOverlayBackdrop"/> 还原。
    /// 聆听画布固定深色(#141418, 与 Colors.Dark 同值, 浅色播放器主题也不再变白),
    ///   同一档笔刷也用于 ListenOverlay 的背景, 所以两层永远同色, 重摆位期间不会闪出另一种颜色的边。
    /// 用近黑而不是纯黑: 云母/亚克力下 DWM 把 GDI 纯黑当透明(见 VideoBackdropInterop 的说明),
    ///   深色档取的 #141418 也不是纯黑, 与本仓库一贯的做法一致。
    /// </summary>
    private void EnsureListenOverlayBackdropOpaque()
    {
        if (VideoAreaRoot == null) return;
        VideoAreaRoot.Background = PlayerChromeBrush("PlayerChromeListenSurfaceBrush",
            PlayerChromeBrush("PlayerChromeVideoBackdropBrush", VideoAreaBackBrush));
        // 只压 WPF 那一层还不够: 聆听态播的是纯音轨, libvlc 没有 vout,
        //   视频区底下那个原生宿主窗口(Static)就空着, 露出它自己的类默认背景(白)。
        //   WPF 层与原生层之间的重绘空档里就会闪白, 尺寸一变更明显。
        //   所以顺手把原生宿主也治成近黑 —— 与视频态用的是同一套 interop, 只是这里
        //   没有 vout 事件来触发它, 必须自己调。
        ApplyHwndHostLetterboxBackground();
    }

    private void RestoreListenOverlayBackdrop()
    {
        // 只在"没有别的东西要求它变黑"时还原(EOF 那层黑由 RestoreVideoAreaBackground 管)。
        if (VideoAreaRoot == null || _eofBlackActive) return;
        VideoAreaRoot.Background = VideoAreaBackBrush;
    }

    private void OnVideoOverlayLayoutChanged(object? sender, EventArgs e)
    {
        if (_closing || !_videoOverlayIntegrated || VideoView == null ||
            _overlayKeyboardWindow is not { IsVisible: true }) return;

        // 拖动/缩放期间也走同一套布局坐标 —— 见 TryComputeOverlayClientRect 的说明。
        SyncVideoOverlayWithVideoView();
    }

    private void OnVideoOverlayDpiChanged(object? sender, DpiChangedEventArgs e) => SyncVideoOverlayWithVideoView();

    /// <summary>
    /// 把键盘与鼠标侧键处理也挂到 VideoView 的那个浮动覆盖层窗口上。
    ///
    /// 为什么必须这么做: 弹幕层 + 播放控制栏渲染在 ForegroundWindow 里(见上面 airspace 的说明)。
    /// 它现在是主窗口的子 HWND, 但仍是独立的 HwndSource; 鼠标点视频区/控制栏会把焦点
    /// 交给它, 于是按键全部由它接收, PlayerWindow 的 PreviewKeyDown 一次都不会触发 ——
    /// 快捷键(空格/方向键/F/D)全哑。点一下右侧信息栏焦点回到 PlayerWindow 才恢复正常。
    ///
    /// 鼠标侧键是同一个道理: 指针在视频区上时, 事件属于那个浮动窗口, 根本不会路由到
    /// PlayerWindow —— 所以两个事件都要在这儿补一份。
    ///
    /// 与其在每次点击后抢回焦点(更容易和 Slider 拖动打架), 不如两个窗口共用一套处理:
    /// 谁拿到焦点都一样。属性是库的 private 成员, 拿不到就静默跳过。
    /// </summary>
    private void HookOverlayKeyboard()
    {
        if (_closing) return;
        try
        {
            if (VideoView.ForegroundWindow is not Window fw) return;
            if (ReferenceEquals(fw, _overlayKeyboardWindow)) return;
            _overlayKeyboardWindow = fw;
            IntegrateVideoOverlayIntoWindow(fw);
            // 覆盖层窗口不是 FluentWindow, 不会自动跟随 UiFont:
            //   控制栏与它里面的弹层(Popup)都被搬进这层覆盖窗口, 字体继承也跟着改到它身上 ——
            //   它的 FontFamily 是系统默认的 "Segoe UI" 栈, 既没有用户选的字体, 也没有
            //   UiFont.ScriptFallback(Tahoma)。阿拉伯/希伯来等脚本在 WPF 里不会自动回退,
            //   于是 lan_doc 为「العربية」的轨道只剩拼在后面的「 · AI」, 看着就是一个空白项。
            fw.FontFamily = UiFont.Current;
            fw.PreviewKeyDown += OnPreviewKeyDown;
            // 长按 → 的"松开"也挂上来: 键盘焦点压在视频区时, KeyDown/KeyUp 都属于这层
            //   浮动窗口(WPF 跨 HWND 不会把 KeyUp 送到播放器主窗口)。漏了这条, 长按会一直
            //   停在 3 倍速上。
            fw.PreviewKeyUp += OnPreviewKeyUp;
            fw.PreviewMouseDown += OnPreviewMouseDown;
            // 滚轮也要挂上来: 鼠标压在视频画面上时事件属于这层浮动窗口(见 OnVideoAreaMouseWheel)
            fw.PreviewMouseWheel += OnVideoAreaMouseWheel;
            // 激活点击补偿: 这层窗口不是激活窗口时, 点视频区的第一次点击只会把它激活,
            //   WPF 不会把这次点击报成鼠标事件 —— 表现就是"点一下只是把播放器叫到前面,
            //   再点一下才暂停"。见 OnOverlayActivated。
            fw.Activated += OnOverlayActivated;
            // 失焦兜底也必须挂上来: 点过视频区之后焦点就归这层覆盖窗口,
            //   这时切走整个程序, 主窗口早已是失活状态, 不会再收到 Deactivated ——
            //   只挂主窗口的话, 长按倍速的临时速率与浮层都不会被收掉。
            //   处理函数里有"是否还在播放器体系内"的延迟判定, 焦点在两层之间来回切不会误收。
            fw.Deactivated += OnPlayerDeactivated;
            // 这个窗口不该出现在任务栏里(它是跟随主窗口的装饰层)
            fw.ShowInTaskbar = false;
        }
        catch { /* 拿不到就算了, 键盘至少在主窗口里是可用的 */ }
    }

    /// <summary>
    /// 把视频区原生宿主窗口处理成"近黑底 + 不覆盖子窗口"。
    ///
    /// 根因: `VideoView` 是 <c>HwndHost</c>, 它下面由 LibVLCSharp/libvlc 建了一串同进程子窗口:
    ///   <code>
    ///     HwndWrapper[...]   ← HwndHost 宿主窗口
    ///       Static           ← LibVLCSharp 建的 VideoHwndHost 窗口   (白边/白闪的来源)
    ///       VLC video main   ← 铺满整个视频区
    ///       VLC video output ← 只盖住画面那一块
    ///   </code>
    ///   视频宽高比与视频区不一致时, `video output` 只占中间一条, 上下(或左右)剩下的区域
    ///   没有任何窗口画东西 ⇒ 露出 `Static` 的窗口类默认背景(白色)。
    ///   尺寸剧变(vout 重协商)时, `Static` 重绘还会把白底刷到视频子窗口上 ⇒ 整块白闪。
    ///
    /// 处理(见 <see cref="VideoBackdropInterop.EnsureLetterboxVideoHost"/>):
    ///   · `WS_CLIPCHILDREN`: 父窗口/Static 重绘时排除子窗口区域, 不把白底刷到画面上;
    ///   · 子类化 Static 的 `WM_ERASEBKGND` / `WM_PAINT`: 客户区被擦/重绘时直接填近黑;
    ///   · 父窗口 + Static 的类背景刷也设近黑: 兜住 libvlc 重新显示 Static 的瞬间。
    ///
    /// 近黑(#010101)不是纯黑: 云母/亚克力下整个客户区是 DWM 玻璃区, GDI 纯黑会被当透明,
    ///   黑边就会露出材质并在 resize 时闪(详见 VideoBackdropInterop 的类注释)。
    ///
    /// 不隐藏 Static: `ShowWindow(SW_HIDE)` 会把整个画面一起藏掉(不同 vout/显卡组合拓扑不一样)。
    /// 起播 / vout 重建 / 换清晰度 / 进出全屏后都要再调一次 —— 见 `Vout`、`Playing`
    ///   与 <see cref="StartVideoBackdropFix"/> 的调用点。
    /// </summary>
    private void ApplyHwndHostLetterboxBackground()
    {
        var hwnd = FindVideoStaticWindow();
        if (hwnd == IntPtr.Zero) return;

        // 不只刷父窗口类背景刷, 而是把 `Static` 自己治成"近黑底 + 不覆盖子窗口":
        //     · WS_CLIPCHILDREN: 父窗口/Static 重绘时不把白底刷到 `VLC video output` 上;
        //     · 子类化 WM_ERASEBKGND / WM_PAINT: 客户区被擦/重绘时直接填近黑。
        //   这样尺寸剧变时新暴露的区域是近黑的, 而不是 Static 的默认白底。
        VideoBackdropInterop.EnsureLetterboxVideoHost(hwnd);
    }

    // --- 起播后把视频区原生窗口底色刷成近黑(见 ApplyHwndHostLetterboxBackground) ---

    /// <summary>
    /// **短时守护**: 每 <see cref="VideoBackdropGuardIntervalMs"/> 检查一次 `Static` 有没有
    /// 又被 libvlc 显示出来, 是就立刻再藏一次。
    ///
    /// 为什么必须有它: libvlc 在 vout 建立 / 重建 / 首帧到达时会重新显示/重绘 `Static`,
    ///   白色也可能跟着回来。我们的 `EnsureLetterboxVideoHost` 在那一刻可能还没拿到句柄
    ///   (`Playing` 触发时 Static 往往还没建出来), 所以需要短时间反复套用。
    ///   靠"事件触发时刷一次"必然有竞态; 只有短时间反复确认才能把这段时间盖死。
    ///
    /// 为什么是"短时"而不是常驻: 起播/vout 重建之后约 2 秒内它才会折腾,
    ///   之后再频繁去摸原生窗口纯属浪费(也没必要给 DispatcherTimer 长期加活)。
    /// </summary>
    private DispatcherTimer? _videoBackdropGuard;
    private int _videoBackdropGuardTicks;

    /// <summary>守护检查间隔(ms)。比一帧长一点, 足够盖住"被重新显示"的窗口期。</summary>
    private const int VideoBackdropGuardIntervalMs = 120;

    /// <summary>守护跑多少拍收手。25 × 120ms = 3s, 覆盖 vout 重建 + 首帧那段。</summary>
    private const int VideoBackdropGuardTicks = 25;

    /// <summary>
    /// 启动短时守护(见 <see cref="RunVideoBackdropGuard"/>): 在接下来约 3 秒内反复套用
    /// "近黑底 + 不覆盖子窗口"的原生修复。尺寸剧变 / vout 重建 / 起播都要调一次。
    /// </summary>
    private void RunVideoBackdropGuard()
    {
        if (_closing) return;
        ApplyHwndHostLetterboxBackground();   // 立刻先来一次, 不等第一拍

        _videoBackdropGuard ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(VideoBackdropGuardIntervalMs)
        };
        _videoBackdropGuard.Tick -= OnVideoBackdropGuardTick;
        _videoBackdropGuard.Tick += OnVideoBackdropGuardTick;
        _videoBackdropGuardTicks = 0;
        _videoBackdropGuard.Stop();
        _videoBackdropGuard.Start();
    }

    private void OnVideoBackdropGuardTick(object? sender, EventArgs e)
    {
        if (_closing || ++_videoBackdropGuardTicks > VideoBackdropGuardTicks)
        {
            _videoBackdropGuard?.Stop();
            return;
        }
        ApplyHwndHostLetterboxBackground();
    }

    /// <summary>
    /// 起播 / vout 重建 / 尺寸剧变后, 把视频区原生窗口底色处理干净并启动短时守护。
    ///
    /// 为什么是"守护一段时间"而不是"刷几次就停":
    ///   `Playing` 触发时 `Static` 往往还没建出来(句柄 0); 建好之后 libvlc 还会在
    ///   首帧/重建时重新显示/重绘它。固定几拍的预算不够用, 所以是 3 秒内每 120ms
    ///   套用一次(见 <see cref="RunVideoBackdropGuard"/>)。
    /// </summary>
    private void StartVideoBackdropFix() => RunVideoBackdropGuard();

    /// <summary>
    /// 视频区边带(letterbox)与聆听态画布的底色修复入口（固定深色）。
    ///
    /// 播放器不再有"浅色背景模式"：浅色播放器主题只改组件配色，边带/聆听画布/全屏底
    ///   一律深色（见 Themes/Colors.*.xaml 同名键与 Helpers/VideoBackdropInterop 固定 #010101）。
    ///   本方法仍会在配色变化/起播/尺寸变化时调用，用来把原生 Static 宿主窗口刷成固定近黑。
    /// </summary>
    private void ApplyVideoBackdropTint()
    {
        if (_closing) return;
        if (_isFullscreen)
        {
            Background = FullscreenBackdropBrush;
            RootGrid.Background = FullscreenBackdropBrush;
        }
        ApplyHwndHostLetterboxBackground();
    }

    // ------------------------------------------------------------ resize 期间临时停用材质
    //
    // 云母/亚克力下改窗口大小画面会闪:
    //   近黑笔刷只解决了"黑边被 DWM 当透明"那一层; 画面本身仍会闪, 因为材质开启时
    //   整个客户区是 DWM 玻璃区(GlassFrameThickness = -1), 而播放器里有一个 HwndHost
    //   (LibVLC 的 video output)。WindowChrome + 玻璃区 + HwndHost 在连续 resize 时
    //   是 WPF 的已知闪烁组合(dotnet/wpf#1176、SO 6500336; 普通材质不透明, 所以没有)。
    //   ⇒ 尺寸变化期间把背景材质**临时收掉**(窗口落回普通不透明实色底), 尺寸稳定后
    //     再挂回去。这样视频区回到"普通材质"下那条已经验证稳定的路径 —— 不压黑布,
    //     画面照常可见, 只是拖动那一下右栏/顶栏的材质会暂时变成实色。

    /// <summary>尺寸稳定多久后把材质挂回来。180ms: 覆盖 DWM 最大化/还原动画的尾部。</summary>
    private const int BackdropResumeDelayMs = 180;

    private DispatcherTimer? _backdropResumeTimer;

    /// <summary>是否已经排了一次"延迟停材质"(见 <see cref="QueueBackdropSuspendForResize"/>)。</summary>
    private bool _backdropSuspendQueued;

    /// <summary>
    /// 启动/首次定位期间**不**因 SizeChanged 停材质。
    /// 打开播放器时窗口会按记忆尺寸做一次二次定位并触发 SizeChanged; 若当成用户 resize,
    ///   材质会先消失 180ms 再回来 —— 观感就是"打开播放器时材质闪一下"。
    ///   这个闸门在 OnLoaded 的首次布局跑完后才放开。
    /// </summary>
    private bool _backdropResizeArmed;

    /// <summary>
    /// 是否正处于"拖边缘缩放"的模态循环(WM_ENTERSIZEMOVE → WM_EXITSIZEMOVE)。
    /// 这个期间停掉的材质只在 EXITSIZEMOVE 后恢复: 用户可能拖一下停一下,
    ///   若按"尺寸静止 180ms"恢复, 下一次继续拖时又会先闪一帧。
    /// </summary>
    private bool _modalResizeInProgress;

    /// <summary>
    /// 尺寸变化开始: 临时停用背景材质(只停材质, 不盖黑布)。
    /// 材质本来就没开 / 已经停了 → 什么都不做。
    /// </summary>
    private void SuspendBackdropForResize()
    {
        if (_closing || BackdropSuspended) return;
        if (!IsBackdropMaterialActive) return;
        SetBackdropSuspended(true);
        // 非模态 resize(状态切换/Win+方向键/DPI)没有可靠的结束消息, 靠尺寸静止恢复;
        // 拖边缘的模态 resize 则等 EXITSIZEMOVE 统一恢复(见 _modalResizeInProgress)。
        if (!_modalResizeInProgress) ResumeBackdropAfterResize();
    }

    /// <summary>
    /// 没有走 WM_ENTERSIZEMOVE / 状态切换钩子的尺寸变化(Win+方向键吸附、DPI 变化等):
    /// 排到下一轮渲染前再停材质, 避免在 SizeChanged 里直接改 WindowChrome 造成重入。
    /// </summary>
    private void QueueBackdropSuspendForResize()
    {
        if (_closing || _backdropSuspendQueued || BackdropSuspended) return;
        _backdropSuspendQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _backdropSuspendQueued = false;
            if (!_closing) SuspendBackdropForResize();
        }), DispatcherPriority.Render);
    }

    /// <summary>
    /// 尺寸还在变(或刚变完): 把"恢复材质"的定时器往后推。
    /// 每次都续期, 所以只有尺寸真正稳定 <see cref="BackdropResumeDelayMs"/> 后才恢复。
    /// </summary>
    private void ResumeBackdropAfterResize()
    {
        if (_closing || !BackdropSuspended) return;
        _backdropResumeTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(BackdropResumeDelayMs)
        };
        _backdropResumeTimer.Tick -= OnBackdropResumeTick;
        _backdropResumeTimer.Tick += OnBackdropResumeTick;
        _backdropResumeTimer.Stop();
        _backdropResumeTimer.Start();
    }

    private void OnBackdropResumeTick(object? sender, EventArgs e)
    {
        _backdropResumeTimer?.Stop();
        if (_closing) return;
        SetBackdropSuspended(false);
    }

    /// <summary>
    /// 播放器窗口尺寸变化: 续期恢复定时器; 若还没停材质(非模态 resize),
    /// 补一次延迟停用。这里不能直接调 ApplyChrome —— SizeChanged 还在 WPF 布局里,
    /// 改 WindowChrome 会重入; 所以只排队(见 <see cref="QueueBackdropSuspendForResize"/>)。
    /// </summary>
    private void OnPlayerResizedForBackdrop()
    {
        if (_closing || !IsLoaded || !IsVisible) return;
        if (!_backdropResizeArmed) return;
        // 首次定位/全屏切稳定期里的 SizeChanged 不能当成用户 resize; 但已经停了材质时
        // 仍要续期恢复定时器(否则最大化动画中途材质会回来)。
        if (_placementSettling && !BackdropSuspended) return;
        // 模态拖边缘期间统一在 EXITSIZEMOVE 恢复; 中间每一次 SizeChanged 都不续期。
        if (_modalResizeInProgress) return;
        if (BackdropSuspended)
        {
            ResumeBackdropAfterResize();
            return;
        }
        if (WindowState == WindowState.Minimized) return;
        if (IsBackdropMaterialActive) QueueBackdropSuspendForResize();
    }

    /// <summary>
    /// 用户开始拖动/缩放(WM_ENTERSIZEMOVE)。
    /// 只有拖在窗口缩放带上才停材质: 拖标题栏只是移动窗口, 不该让材质闪一下消失。
    ///   判据用 <see cref="HitTestResizeEdge"/> —— 与视频区边缘缩放共用同一套边缘检测。
    /// </summary>
    protected override void OnModalResizeStarted()
    {
        if (_closing || !IsLoaded) return;
        if (HitTestResizeEdge() == 0) return;
        _modalResizeInProgress = true;
        // 上一轮 resize 的恢复定时器可能还在跑: 必须掐掉, 否则它会在这次拖动中途
        // 把材质挂回来, 又闪一下。
        _backdropResumeTimer?.Stop();
        SuspendBackdropForResize();
    }

    /// <summary>
    /// 找 libvlc 那个铺满视频区的 `Static` 窗口(白边的作者)。
    ///
    /// 反射路径有两处必须踩准(错一处修复就静默失效):
    ///   ① `VideoView` 自己不是 HwndHost —— 真正的宿主在私有字段 `_videoHwndHost`
    ///      (类型 `VideoHwndHost`)。
    ///   ② 该对象的句柄存在基类 `HwndHost._hwnd`, 类型是 `HandleRef`(不是 `IntPtr`),
    ///      必须读 `.Handle`, 只认 `IntPtr` 会永远拿到 0。
    ///   ③ 那个句柄拿到的正是 `Static` 子窗口本身(类名 `Static`, 父级才是
    ///      `HwndWrapper`) —— 它由 LibVLCSharp 的 VideoHwndHost 创建, 我们这侧可以安全地
    ///      改样式/子类化。处理入口见 <see cref="ApplyHwndHostLetterboxBackground"/>。
    ///   别用 `PresentationSource.FromVisual(VideoView)`: 那返回的是外层播放器窗口
    ///     的 HwndSource, 拿它改类背景刷会把主题底色一起改坏。
    /// </summary>
    private IntPtr FindVideoStaticWindow()
    {
        try
        {
            return VideoView is MpvVideoView mv ? mv.HostHandle : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// 把键盘焦点从原生子窗口抢回 WPF 树。
    /// 只有"WPF 侧完全没有焦点元素"时才动手 —— 那说明焦点落在 LibVLC 的原生视频窗口上了;
    /// 平时不能抢, 否则在评论框里打字时点一下视频区就丢焦点。
    /// </summary>
    private void RestoreKeyboardFocus()
    {
        if (_closing) return;
        try
        {
            if (Keyboard.FocusedElement == null) Keyboard.Focus(this);
        }
        catch { /* 忽略 */ }
    }

    // ------------------------------------------------------------ 激活点击补偿

    /// <summary>
    /// 覆盖层窗口被"点击"激活时, 补一次被它吞掉的视频区手势。
    ///
    /// 根因: 集成前 ForegroundWindow 是独立顶层窗口, 它不是激活窗口时, 点视频区的第一次点击
    ///   只用于把它激活, WPF 不会把这次点击报成 MouseDown/MouseUp(第一次只是把窗口叫到前面,
    ///   第二次才暂停)。现在它已集成为子 HWND, 通常不会再独立激活; 保留这条补偿作为
    ///   库/模板重建时的兼容兜底。
    ///
    /// 修法: 激活事件里若左键正按着、指针在视频区(且不在控制栏/跳过条/弹层上), 就起一个
    ///   40ms 的轮询:
    ///     · 正常手势一旦起步(第二下点击/双击) ⇒ 立即让位(_videoGestureActive/_suppressSingleClick);
    ///     · 按住不到 500ms 就松手 ⇒ 按单击处理, 播放/暂停;
    ///     · 按住 ≥ 500ms ⇒ 按长按快进处理(与 OnVideoAreaMouseLeftDown 同一阈值), 松手恢复速率。
    ///   轮询而不是"等一个 Up": 激活点击的 Up 也可能一起被吞, 不能依赖它。
    /// </summary>
    private void OnOverlayActivated(object? sender, EventArgs e)
    {
        if (_closing || _mpv == null) return;
        // 刚点过弹幕里的空降时间点: 这一下点击已经被"跳转"消费掉了,
        //   绝不能再补一次播放/暂停(否则视频跳过去又立刻暂停)。
        if (JustHandledDanmakuSeek()) return;
        // 小窗的窗口控件(issue #127; 拖动入口在上边缘):
        //   它们的点击不走下面"补一次暂停"那套, 各有各的处理; 而且必须排在 Mouse.LeftButton
        //   判定之前 —— 激活那一下 WPF 不派发鼠标消息, 它记录的按键状态可能还停在"松开"
        //   (排在后面时这个分支永远进不来)。
        if (IsPointerOnMiniDragEdge)
        {
            // 按在上边缘拖动带上: 当场起拖(这次点击已被激活吃掉, 不会派发 MouseDown)
            // 左右边缘/左右上角仍交给缩放: 与 OnVideoAreaMouseLeftDown 同一套排除规则,
            //   否则别的窗口在前台时按角上会变成移动窗口。
            var ht = HitTestResizeEdge();
            if ((ht is HtLeft or HtRight or HtTopLeft or HtTopRight) && TryBeginEdgeResize())
                return;
            BeginMiniWindowDrag();
            return;
        }
        if (IsPointerOnMiniBar)
        {
            // 按在小窗栏按钮上: 等松开补一次 Click
            QueueMiniBarButtonClick(BtnMiniRestore is { IsMouseOver: true } ? BtnMiniRestore : BtnMiniClose);
            return;
        }
        // 直播: 点画面本来就不该切播放/暂停, 这套"补一次被吞掉的单击"对直播没有意义
        // (issue #98 —— 只认控制栏按钮)。
        if (_isLive) return;
        // 聆听态由 ListenOverlay 自己接管按钮/滑杆点击(例如小窗未激活时点进度条或播放键),
        // 不能补一次"单击暂停", 否则点进度条会顺带把播放切停、点播放键会切两次。
        if (_isListenMode) return;
        // 播完页可见时同样不补: 那一下点击属于页面内容(推荐卡/动作按钮),
        //   补成"播放/暂停"就等于"点一下卡片先原地重播一次"(与 OnVideoAreaMouseLeftDown 同一个坑)。
        if (_endPageVisible) return;
        // 只认"鼠标按着把窗口激活": Alt+Tab / 程序自己激活时左键是松开的
        if (Mouse.LeftButton != MouseButtonState.Pressed) return;
        // 控制栏按钮 / 弹层上的点击有各自的处理, 不能补成"暂停"
        if (ControlBar != null && ControlBar.IsMouseOver) return;
        if (SkipNoticeBorder != null && SkipNoticeBorder.IsMouseOver) return;
        if (AnyPlayerPopupOpen) return;
        if (VideoAreaRoot != null && !VideoAreaRoot.IsMouseOver) return;

        _activationClickPending = true;
        _activationLongPress = false;
        _activationClickStartTick = Environment.TickCount64;
        _activationClickTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _activationClickTimer.Tick -= OnActivationClickTick;
        _activationClickTimer.Tick += OnActivationClickTick;
        _activationClickTimer.Start();
    }

    private void OnActivationClickTick(object? sender, EventArgs e)
    {
        if (!_activationClickPending) { StopActivationClickCompensation(); return; }
        // 这一下按下其实已经变成了"跳到弹幕时间点": 撤掉补偿, 别补暂停。
        if (JustHandledDanmakuSeek()) { StopActivationClickCompensation(); return; }
        // 正常手势已经起步(第二下点击会置 _videoGestureActive / _suppressSingleClick) ⇒ 让位
        if (_videoGestureActive || _suppressSingleClick) { StopActivationClickCompensation(); return; }

        var held = Environment.TickCount64 - _activationClickStartTick;
        if (Mouse.LeftButton == MouseButtonState.Pressed)
        {
            if (!_activationLongPress && held >= 500)
            {
                _activationLongPress = true;
                StartFastForward();
                ShowSpeedHint("倍速播放中", hold: true);
            }
            return;
        }

        // 已经松手: 短按补一次播放/暂停, 长按补一次"结束快进"
        if (_activationLongPress)
        {
            // 先清标记再收尾: 否则下面的 StopActivationClickCompensation 会认为
            //   "长按还活着", 再走一次 CancelFastForward 把刚亮的「已恢复」浮层掐掉。
            _activationLongPress = false;
            StopFastForward();
            ShowSpeedHint(RestoredSpeedText(), hold: false);
        }
        else if (held < 500)
        {
            OnPlayPauseClick(this, new RoutedEventArgs());
        }
        StopActivationClickCompensation();
    }

    /// <summary>
    /// 结束激活点击补偿(正常手势接管 / 鼠标离开 / 关窗)。长按态要先恢复速率。
    /// 长按态用 <see cref="CancelFastForward"/> 收尾, 把浮层一起收掉 ——
    ///   这条补偿路径的松手可能永远不来(指针已离开/窗口已切走), 只恢复速率会留下
    ///   一个「倍速播放中」的浮层挂在屏幕上。
    /// </summary>
    private void StopActivationClickCompensation()
    {
        if (_activationLongPress)
        {
            _activationLongPress = false;
            CancelFastForward();
        }
        _activationClickPending = false;
        _activationClickTimer?.Stop();
    }

    /// <summary>是否有一笔"被激活吞掉、等待补偿"的点击</summary>
    private bool _activationClickPending;

    /// <summary>这笔激活点击已经进入长按快进(见 <see cref="OnActivationClickTick"/>)</summary>
    private bool _activationLongPress;

    /// <summary>激活点击按下的时刻(TickCount64)</summary>
    private long _activationClickStartTick;

    private DispatcherTimer? _activationClickTimer;

    /// <summary>已经挂过键盘处理的覆盖层窗口(避免重复订阅)</summary>
    private Window? _overlayKeyboardWindow;
}
