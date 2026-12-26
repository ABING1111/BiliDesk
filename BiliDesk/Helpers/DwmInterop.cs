using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>DWM(桌面窗口管理器)互操作: 云母/Mica 背景、深色标题栏、亚克力等</summary>
public static class DwmInterop
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    // 本工程窗口是 WindowStyle=None + 自绘标题栏, DWM 不画非客户区,
    // 因此不需要 DWMWA_NCRENDERING_POLICY(2) 及其取值(DWMNCRP_USEWINDOWSTYLE=0 / DWMNCRP_DISABLED=1)。
    private const int DwmwaWindowCornerPreference = 33;
    // 不要为"失焦变灰"加回 DWMWA_USE_HOSTBACKDROPBRUSH(17): 它只是"自己用 Composition 画 host backdrop"
    // 的开关, 与失焦回落无关; 该问题在上层窗口底色里解决(见 SetAcrylicBackdrop 的说明)。

    // DWMSBT 值: 1=None 2=Mica 3=Acrylic 4=Tabbed
    private const int DwmWcpRound = 2;         // 圆角窗口

    // ---- 非客户区着色 ----
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    /// <summary>DWMWA_COLOR_NONE: 让 DWM 不画这一项(材质/桌面直接透上来)</summary>
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    /// <summary>DWMWA_COLOR_DEFAULT: 交还给系统默认配色</summary>
    private const int DwmColorDefault = unchecked((int)0xFFFFFFFF);

    // ---- 窗口样式(GWL_STYLE) ----
    private const int GWL_STYLE = -16;
    /// <summary>WS_CAPTION = WS_BORDER | WS_DLGFRAME(0x00C00000)</summary>
    private const long WS_CAPTION = 0x00C00000L;
    /// <summary>WS_SYSMENU = 0x00080000: 系统菜单。DWM 画"系统标题栏按钮"也要它</summary>
    private const long WS_SYSMENU = 0x00080000L;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern long GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern long SetWindowLongPtr(IntPtr hwnd, int index, long value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNozorder = 0x0004;
    private const uint SwpNoactivate = 0x0010;
    private const uint SwpFramechanged = 0x0020;

    public static IntPtr GetHwnd(Window window) => new WindowInteropHelper(window).Handle;

    /// <summary>是否为 Win11(Build 22000+)</summary>
    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>
    /// 把 <c>WS_CAPTION</c> 样式位补回给无边框窗口, 让 DWM 愿意播它自己的
    /// 最小化/最大化/还原过渡动画。
    ///
    /// `WindowStyle="None"` 会把 `WS_CAPTION` 从窗口样式里摘掉, 而 DWM 只对带标题栏样式位的窗口
    /// 播窗口过渡动画(最小化和全屏共用这一个样式位)。所以只删 `DisableWindowTransitions` 不够。
    ///
    /// 补样式位不会把系统标题栏画出来: `WindowChrome` 处理 `WM_NCCALCSIZE`, 把非客户区压成 0,
    /// 客户区仍铺满整窗。必须在窗口显示之前设置, `SourceInitialized`(句柄刚建好、WPF 还没 Show)是最后时机;
    /// 放到 `Loaded`/`Show` 之后会被 DWM 当成"运行时改样式", 动画可能已错过这一轮。
    ///
    /// 用 `SetWindowLongPtr` 而不是直接改 XAML 的 `WindowStyle`: 本项目所有窗口都靠
    /// `WindowStyle=None` + `WindowChrome` 做自绘标题栏, 改成 `SingleBorderWindow` 会让系统标题栏
    /// 与自绘栏打架(见 PlayerWindow 的注释)。只补样式位、不动 WPF 的 WindowStyle 才是安全的下手点。
    /// </summary>
    public static bool RestoreCaptionForDwmAnimation(Window window)
    {
        try
        {
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return false;

            var style = GetWindowLongPtr(hwnd, GWL_STYLE);
            if ((style & WS_CAPTION) == WS_CAPTION) return true;   // 已经有, 无需重设

            // 不能用 SetWindowLongPtr 的返回值判断成败 —— 它返回的是旧值, 而旧值完全可能恰好是 0。
            // 补完读回来核对才算数。
            SetWindowLongPtr(hwnd, GWL_STYLE, style | WS_CAPTION);
            return (GetWindowLongPtr(hwnd, GWL_STYLE) & WS_CAPTION) == WS_CAPTION;
        }
        catch
        {
            // 补不上不致命: 只是没有窗口过渡动画, 功能不受影响
            return false;
        }
    }

    private static bool SetAttr(IntPtr hwnd, int attr, int value)
    {
        try
        {
            return DwmSetWindowAttribute(hwnd, attr, ref value, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>开启/关闭深色标题栏</summary>
    public static bool SetDarkTitleBar(Window window, bool dark)
        => SetAttr(GetHwnd(window), DwmwaUseImmersiveDarkMode, dark ? 1 : 0);

    /// <summary>圆角窗口(Win11 默认就有, 显式设置一次更保险)</summary>
    public static void SetRoundCorners(Window window)
        => SetAttr(GetHwnd(window), DwmwaWindowCornerPreference, DwmWcpRound);

    /// <summary>关闭云母背景(深色模式下使用, 避免 Mica 透出系统浅色云母)。
    /// 返回 true 表示成功关闭。</summary>
    public static bool DisableMica(Window window)
    {
        try
        {
            if (!IsWindows11) return true;
            var hwnd = GetHwnd(window);
            // DWMSBT_AUTO=0, DWMSBT_NONE=1, DWMSBT_MAINWINDOW=2(Mica)
            return SetAttr(hwnd, DwmwaSystemBackdropType, 1);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------ 全局亚克力(实验性)

    /// <summary>DWMWA_SYSTEMBACKDROP_TYPE 的取值(与 Models.BackdropMaterial 的枚举值一一对应)</summary>
    // DWMSBT: 1=None 2=Mica 3=Acrylic 4=Tabbed —— 这里只用得到 None(关材质时),
    // Acrylic 等取值由 (int)material 直接透传, 不必逐个建常量。
    private const int DwmsbtNone = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    /// <summary>
    /// 按"是否开启材质 + 窗口当前状态"把系统标题栏按钮与 <c>WS_CAPTION</c> 同步到该有的样子。
    ///
    /// 规则:
    ///   · 开了材质 → 去掉 WS_SYSMENU(否则 DWM 会在客户区右上角再画一套系统标题栏按钮,
    ///     与自绘 WindowButtons 重叠, 见 <see cref="SetAcrylicBackdrop"/> 的说明);
    ///   · 没开材质 → 补回 WS_SYSMENU; 窗口处于 Normal 时补回 WS_CAPTION
    ///     (系统最小化/最大化过渡动画靠它), 最大化/全屏时不动(由 ApplyFullscreenLayout 自己管)。
    ///
    /// 必须单独开一个方法: 退全屏时"窗口状态还原"与"补 WS_CAPTION"有先后依赖 ——
    /// ApplyChrome 跑在还是 Maximized 的时刻, 那时补不回来; 必须等状态还原后再调一次这个。
    /// </summary>
    public static void SyncCaptionForAcrylic(Window window)
    {
        try
        {
            // AcrylicBackground 由材质派生("材质 != None"), 语义是"有没有用材质" ——
            // 云母/云母Alt 同样需要摘 WS_SYSMENU(它们也会让 DWM 画系统按钮), 不要改成"只有亚克力才算"。
            if (Svc.Settings.AcrylicBackground)
            {
                // 去掉 WS_SYSMENU —— DWM 便不再画系统标题栏按钮, 而 WS_CAPTION 保留,
                // 最小化/最大化/全屏的系统过渡动画也就在。不要改回摘 WS_CAPTION, 那会把动画一起摘掉。
                HideSystemCaptionButtons(window);
            }
            else
            {
                RestoreSystemCaptionButtons(window);
            }

            // WS_CAPTION 的去留只跟"是不是全屏/最大化"有关: 播放器全屏时摘掉是为了盖住任务栏
            // (见 SuppressCaptionForFullscreen), 退全屏(状态已还原成 Normal)时补回来, 动画才会恢复。
            // 必须在 WindowState 已经回到 Normal 之后调这个方法 —— ApplyChrome 跑在"还是 Maximized"的时刻, 那时补不回来。
            if (window.WindowState == WindowState.Normal) RestoreCaption(window);
        }
        catch
        {
            // 同步失败不致命: 顶多是少个过渡动画, 或(开亚克力时)多一套系统按钮
        }
    }

    /// <summary>
    /// 去掉 <c>WS_SYSMENU</c> —— 让 DWM 不画系统标题栏按钮。
    ///
    /// 不能摘 <c>WS_CAPTION</c>: 它是 DWM 播窗口过渡动画的依据, 摘了最小化/最大化/全屏的动画会一起消失。
    /// 系统按钮那套图形还额外要求 <c>WS_SYSMENU</c>(窗口菜单), 去掉它既能消掉重复按钮, 又不动动画所依赖的样式位。
    /// </summary>
    private static bool HideSystemCaptionButtons(Window window)
    {
        try
        {
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return false;
            var style = GetWindowLongPtr(hwnd, GWL_STYLE);
            if ((style & WS_SYSMENU) == 0) return true;
            SetWindowLongPtr(hwnd, GWL_STYLE, style & ~WS_SYSMENU);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNomove | SwpNosize | SwpNozorder | SwpNoactivate | SwpFramechanged);
            return (GetWindowLongPtr(hwnd, GWL_STYLE) & WS_SYSMENU) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把 <c>WS_SYSMENU</c> 补回来(关掉亚克力时)</summary>
    private static bool RestoreSystemCaptionButtons(Window window)
    {
        try
        {
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return false;
            var style = GetWindowLongPtr(hwnd, GWL_STYLE);
            if ((style & WS_SYSMENU) == WS_SYSMENU) return true;
            SetWindowLongPtr(hwnd, GWL_STYLE, style | WS_SYSMENU);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNomove | SwpNosize | SwpNozorder | SwpNoactivate | SwpFramechanged);
            return (GetWindowLongPtr(hwnd, GWL_STYLE) & WS_SYSMENU) == WS_SYSMENU;
        }
        catch
        {
            return false;
        }
    }


    /// <summary>
    /// 关掉 DWM 在客户区上叠的两样非客户区装饰: caption 底色与 1px 边框。
    ///
    /// 只在"整窗都是玻璃区"(材质开启, GlassFrameThickness=-1)时才需要 —— 那时 DWM 会把
    /// 客户区当成自己的地盘, 在顶端画一条 caption 底、沿外缘画一圈边框(约 36px / 1px)。
    /// 本工程是自绘标题栏 + 自绘内容, 这两样纯属多余: 轻则让顶部与下方差一档色("灰色长条"),
    /// 重则把内容最上面那一条吃掉。
    ///
    /// 用 <c>DWMWA_COLOR_NONE</c>(0xFFFFFFFE) 而不是涂成某个具体颜色:
    /// 涂色只能猜对当前主题, 而材质/页面底是动态的(透明度可调、深浅两套、失焦又会换底),
    /// 猜必然过期; COLOR_NONE 是"别画", 永远正确。
    /// 不影响系统行为: 窗口过渡动画靠 <c>WS_CAPTION</c> 样式位, 与这两个颜色属性无关。
    /// 失败静默: 顶多还是那条带, 不能因为"修外观"让窗口起不来。
    /// </summary>
    public static void HideNonClientDecorations(Window window)
    {
        try
        {
            if (!IsWindows11) return;
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return;
            SetAttr(hwnd, DwmwaCaptionColor, DwmColorNone);
            SetAttr(hwnd, DwmwaBorderColor, DwmColorNone);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>
    /// 把 caption/边框交还给系统默认配色(关掉材质时调)。
    ///
    /// 必须对称地还原: 否则关掉材质后窗口仍带着 COLOR_NONE, 而客户区已不是玻璃区,
    /// 那条 caption 会露出 DWM 的默认浅灰, 在深色主题下就是窗口顶端一道白边。
    /// </summary>
    public static void RestoreNonClientDecorations(Window window)
    {
        try
        {
            if (!IsWindows11) return;
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return;
            SetAttr(hwnd, DwmwaCaptionColor, DwmColorDefault);
            SetAttr(hwnd, DwmwaBorderColor, DwmColorDefault);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>
    /// 按选择的材质变体下发背景材质(Win11 实验性)。
    ///
    /// 参数用枚举而不是 bool: 系统没有任何 API 能改模糊半径(模糊是 DWM 写死的内部常量),
    /// 唯一官方开放、且观感差异明显的就是"用哪种材质"。所以把 <c>DWMWA_SYSTEMBACKDROP_TYPE</c>
    /// 这个选择器开放给用户, 见 BackdropMaterial。枚举值直接就是 DWMSBT_* 的取值, 不做映射。
    /// </summary>
    /// <param name="material">要下发的材质(仅云母/云母Alt/None; 已移除的亚克力传入时按 None 处理)</param>
    /// <returns>true 表示该窗口已按此材质设置好(调用方据此决定窗口底色)</returns>
    public static bool SetAcrylicBackdrop(Window window, BackdropMaterial material)
    {
        try
        {
            if (!IsWindows11) return false;
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return false;
            // 亚克力已移除: 任何遗留调用都不会把 DWMSBT=Acrylic 下发给 DWM。
            if (material == BackdropMaterial.Acrylic) material = BackdropMaterial.None;

            // 无材质 == 关闭: 复用下面"关闭"那条路(玻璃边距还原、材质置 None)
            var on = material != BackdropMaterial.None;
            // 关键: 客户区扩展必须走 WindowChrome.GlassFrameThickness, 不能只自己调 DwmExtendFrameIntoClientArea ——
            // 本工程窗口是 WindowStyle=None + WindowChrome, WindowChromeWorker 会在 SourceInitialized 之后
            // 按 GlassFrameThickness 自己再调一次那个 API, 把设的 -1 边距覆盖掉。结果: 材质类型设上了(读回是 3),
            // 但客户区没扩展, WPF 把整块画成不透明灰("开了亚克力却几乎没有, 只是偏灰")。
            // 只有 GlassFrameThickness = -1 才真正合成出桌面内容。
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(window);
            if (chrome != null)
            {
                var glass = on ? new Thickness(-1) : new Thickness(0, 0, 0, 1);
                if (chrome.GlassFrameThickness != glass) chrome.GlassFrameThickness = glass;

                // 材质开启 ⇒ 整个客户区是 DWM 玻璃区。此时 GDI 绘制的纯黑会被 DWM 当成全透明
                // (视频区的原生边带就是 GDI 画的) —— 所以 VideoBackdropInterop 的边带笔刷必须用
                // 近黑 #010101, 不能改回 0x000000。详见 VideoBackdropInterop 的类注释("云母/亚克力下黑边不断闪")。
            }
            else
            {
                // 没有 WindowChrome 的窗口不支持亚克力, 直接拒绝:
                // 本工程有两类窗口 —— 自绘边框(MainWindow / PlayerWindow, 都是 WindowStyle=None + WindowChrome)
                // 与系统标准窗口(收藏夹选择/登录/浏览器/更新提示, 用的是系统标题栏)。
                // ImagePreviewWindow 不在这两类里: 它是 WindowStyle=None 但没有 WindowChrome,
                // 系统按"真标题栏"给它算非客户区(会出现"右上角两个 X"); 它走到这里同样返回 false, 与标准窗口一样不参与材质。
                // 对标准窗口扩展客户区玻璃会把系统标题栏之外的内容区也变成非客户区, DWM 用系统材质覆盖它 ——
                // 浅色主题下 WPF 画的内容被压黑("收藏界面整个发黑")。
                // 所以这里返回 false, 让调用方(ApplyChrome)回落到普通实色背景。
                return false;
            }


            // 处理"右上角按钮重复": GlassFrameThickness=-1 把整个客户区纳入 DWM 合成后,
            // DWM 会自己也在右上角画一套系统标题栏按钮, 与自绘 WindowButtons 叠在一起。
            // 做法: 去掉 WS_SYSMENU(见 SyncCaptionForAcrylic) —— 不要动 WS_CAPTION,
            // 那是 DWM 播窗口过渡动画的依据, 摘了会让最小化/最大化/全屏都没动画。
            SyncCaptionForAcrylic(window);

            // 顶部"灰色长条"的根因与修法:
            // 根因不是 WPF 内容, 而是 DWM 自己画的 caption(标题栏)底色:
            //   · 材质开启 ⇒ GlassFrameThickness=-1 ⇒ 整个客户区成为 DWM 玻璃区;
            //   · 为了窗口过渡动画补回了 WS_CAPTION(见 RestoreCaptionForDwmAnimation);
            //   · ⇒ DWM 认为窗口"有标题栏", 在客户区顶端约一个标准标题栏高(125% DPI 下约 36 设备像素)
            //     的那一条上先画它自己的 caption 底色。
            // 默认 caption 色在浅色主题下是 #F3F3F3, 与页面底(#B3F3F3F3 叠在云母/亚克力上 ≈ #F1F5F1)
            // 几乎同色; 当系统开了标题栏强调色/深色标题栏/高对比主题、第三方美化工具改了 caption 色、
            // 或自定义主题色与页面底深浅差得远时, 它会变成明显的一道灰。
            // 修法: 把 DWMWA_CAPTION_COLOR 设成 DWMWA_COLOR_NONE —— 让 DWM 不画那一条(不影响材质与窗口动画)。
            // 不用"摘掉 WS_CAPTION"来修: 那会连带把最小化/最大化/全屏的系统过渡动画一起摘掉
            // (见 SuppressCaptionForFullscreen); COLOR_NONE 只关掉那一层底色, 样式位一律不动。
            // 边框同理: 客户区已扩到整窗, 那条 1px 的 DWM 边框会沿着窗口外缘压一圈,
            // 自绘界面不需要它 —— 圆角由 SetRoundCorners 负责, 阴影由 DWM 保留。
            HideNonClientDecorations(window);

            // "失焦变灰"在这个函数里修不了, 不要再往这里加代码:
            // DWM 的 Background Acrylic 材质在窗口失焦时会被替换成实色 —— 这是微软的设计行为, 不是 bug,
            // 也没有 API 能关掉(https://learn.microsoft.com/en-us/windows/apps/design/style/acrylic)。
            // 已验证无效、不要再试: DWMWA_USE_HOSTBACKDROPBRUSH(17)=1(与失焦回落无关)、
            // 失焦时重新下发 DWMWA_SYSTEMBACKDROP_TYPE(读回仍是 3, 画面仍灰)、
            // 换成云母 DWMSBT_MAINWINDOW(2)(同样会回落且本身不透明)。
            // 修法在上层: FluentWindow 按激活态切换自己的窗口底色(见 FluentWindow.UpdateAcrylicWindowBase) ——
            // 材质照旧申请, 失焦时用主题实色盖住 DWM 那块灰, 让"变灰"看起来像刻意进入的背景态。
            var value = on ? (int)material : DwmsbtNone;
            return SetAttr(hwnd, DwmwaSystemBackdropType, value);
        }
        catch
        {
            return false;
        }
    }

    // 不要加回 DisableWindowTransitions(DWMWA_TRANSITIONS_FORCEDISABLED=3): 它会静默掐掉该窗口的
    // DWM 过渡动画(窗口照常最大化, 只是没有过渡), 表现为"又变成硬切"。
    // 全屏动画现在依赖 DWM 自带的系统过渡, 自绘动画已全部移除。

    // ------------------------------------------------------------ 全屏盖任务栏

    /// <summary>
    /// 摘掉 <c>WS_CAPTION</c> 样式位。播放器进全屏时调; 退全屏用 <see cref="RestoreCaption"/>。
    ///
    /// Windows 外壳的全屏检测(FULLSCREENOBJECT/任务栏自动隐藏)只认"无标题栏样式 + 铺满显示器"的窗口:
    /// 带 WS_CAPTION 的窗口就算尺寸铺满整屏, 外壳仍当它是普通最大化窗口, 任务栏照常浮在上面。
    /// 全屏期间自绘标题栏整行已收成 0 高(见 PlayerWindow.ApplyFullscreenLayout), WS_CAPTION 没有可见作用;
    /// 所以进全屏时摘掉, 退全屏时由 <see cref="RestoreCaption"/> 补回来, 系统动画照旧。
    ///
    /// SetWindowLongPtr 之后必须跟一个 SetWindowPos(SWP_FRAMECHANGED), 否则新的样式
    /// 不会立刻反映到外壳的窗口判定上(样式改了但框架没重算, 任务栏该露还露)。
    /// </summary>
    public static bool SuppressCaptionForFullscreen(Window window)
    {
        try
        {
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return false;
            var style = GetWindowLongPtr(hwnd, GWL_STYLE);
            if ((style & WS_CAPTION) == 0) return true;   // 本来就没有, 无需动
            SetWindowLongPtr(hwnd, GWL_STYLE, style & ~WS_CAPTION);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNomove | SwpNosize | SwpNozorder | SwpNoactivate | SwpFramechanged);
            return (GetWindowLongPtr(hwnd, GWL_STYLE) & WS_CAPTION) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把 <c>WS_CAPTION</c> 补回来(退全屏用)。与 <see cref="RestoreCaptionForDwmAnimation"/> 相同的核对方式。</summary>
    public static bool RestoreCaption(Window window)
    {
        try
        {
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero) return false;
            var style = GetWindowLongPtr(hwnd, GWL_STYLE);
            if ((style & WS_CAPTION) == WS_CAPTION) return true;
            SetWindowLongPtr(hwnd, GWL_STYLE, style | WS_CAPTION);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNomove | SwpNosize | SwpNozorder | SwpNoactivate | SwpFramechanged);
            return (GetWindowLongPtr(hwnd, GWL_STYLE) & WS_CAPTION) == WS_CAPTION;
        }
        catch
        {
            return false;
        }
    }
}
