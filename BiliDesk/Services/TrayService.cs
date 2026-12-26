using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace BiliDesk.Services;

/// <summary>
/// 系统托盘图标(基于 WinForms NotifyIcon)。
///
/// 职责边界:
///   - 双击托盘: 显示/激活主界面;
///   - 右键菜单: 显示主界面 / 最小化到托盘 / 退出;
///   - 主窗口的关闭键默认就是"收进托盘"(设置里「关闭时最小化到托盘」默认打开,
///     关掉之后关闭键才是真的退出程序) —— 判断在 MainWindow.OnClosing 里,
///     这里只提供"收起来"和"真退出"两个动作。
///
/// 两个容易踩的点:
///   1. NotifyIcon 的事件都在自己的消息窗口线程上触发, 回调里必须用 Dispatcher 派发回
///      UI 线程再碰 WPF 对象;
///   2. 退出前必须 Dispose(并 Visible=false), 否则图标会以"幽灵"形式留在托盘区,
///      鼠标划过才消失 —— 那是 Explorer 还缓存着没人认领的 NOTIFYICONDATA。
/// </summary>
public class TrayService : IDisposable
{
    public static TrayService Instance { get; } = new();

    private System.Windows.Forms.NotifyIcon? _icon;
    private bool _disposed;

    // 托盘菜单"点菜单外任意位置就收起"靠一个全局低级鼠标钩子实现(原因见 OnTrayMenuOpened)。
    // 钩子只在菜单打开期间挂着、关闭立即摘除 —— 平时零开销。
    private IntPtr _trayMenuHwnd;
    private IntPtr _mouseOutsideHook;
    private LowLevelMouseProc? _mouseOutsideHookProc;

    public void Initialize()
    {
        if (_disposed || _icon != null) return;
        try
        {
            // NotifyIcon 的图标/气泡渲染仍需要 WinForms 的视觉样式(与下面的 WPF 菜单无关)
            System.Windows.Forms.Application.EnableVisualStyles();

            _icon = new System.Windows.Forms.NotifyIcon
            {
                Text = "BiliDesk",
                Visible = true,
                Icon = LoadAppIcon()
            };
            _icon.DoubleClick += (_, _) => ShowMainWindow();
            // 右键菜单用 WPF 的 ContextMenu(主题里有全局 ContextMenu/MenuItem 样式):
            // WinForms 的 ContextMenuStrip 是系统旧风格, 与应用内其它界面明显不一致。
            _icon.MouseUp += (_, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Right) ShowTrayMenu();
            };
        }
        catch (Exception ex)
        {
            // 托盘是锦上添花: 初始化失败只记日志, 绝不能挡住启动
            App.ReportError(ex);
            Dispose();
        }
    }

    private System.Windows.Controls.ContextMenu? _trayMenu;

    /// <summary>
    /// 在鼠标位置弹出 WPF 托盘菜单(主题样式来自 Themes/Styles.xaml 的全局 ContextMenu 样式)。
    /// 必须在 UI 线程构造/打开菜单: NotifyIcon 的事件跑在它自己的消息线程上。
    /// </summary>
    private void ShowTrayMenu()
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            _trayMenu ??= BuildTrayMenu();
            _trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _trayMenu.IsOpen = true;
        }));
    }

    private System.Windows.Controls.ContextMenu BuildTrayMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();
        // 点菜单外任意位置收起: 为什么不能用 WPF 自带的那套自动关闭, 见 OnTrayMenuOpened
        menu.Opened += OnTrayMenuOpened;
        menu.Closed += OnTrayMenuClosed;
        menu.Items.Add(MakeTrayItem("显示主界面", ShowMainWindow));
        menu.Items.Add(MakeTrayItem("最小化到托盘", MinimizeToTray));
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(MakeTrayItem("退出", ExitApp));
        return menu;
    }

    private static System.Windows.Controls.MenuItem MakeTrayItem(string header, Action onClick)
    {
        var item = new System.Windows.Controls.MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>
    /// 菜单弹出后: 记住弹出窗口句柄, 并挂一个全局低级鼠标钩子 —— 点菜单外任意位置就把菜单收起。
    ///
    /// 为什么非这样不可: 托盘菜单是从"主窗口已隐藏"的状态弹出的, 进程不在前台,
    /// WPF <see cref="System.Windows.Controls.ContextMenu"/> 自带的那套"点到外面自动关闭"
    /// 依赖鼠标捕获 + 前台激活 —— 实测这种场景下捕获/激活都建立不起来(连 SetForegroundWindow
    /// 都直接返回 false), 表现就是「点空白处关不掉, 只能点某一项」。低级鼠标钩子在菜单打开期间
    /// 接管全局按下事件, 不依赖前台, 稳定可靠; 菜单一关就摘钩, 不影响其它程序。
    /// </summary>
    private void OnTrayMenuOpened(object? sender, EventArgs e)
    {
        if (_trayMenu != null && PresentationSource.FromVisual(_trayMenu) is HwndSource src)
            _trayMenuHwnd = src.Handle;

        if (_mouseOutsideHook == IntPtr.Zero)
        {
            var proc = new LowLevelMouseProc(OnGlobalMouseDown);
            _mouseOutsideHookProc = proc; // 必须用字段持住委托, 否则被 GC 回收后钩子回调直接失效
            _mouseOutsideHook = SetWindowsHookEx(WH_MOUSE_LL, proc, IntPtr.Zero, 0);
        }
    }

    /// <summary>菜单关闭: 摘钩子、清句柄, 让下一次打开重新挂。</summary>
    private void OnTrayMenuClosed(object? sender, EventArgs e)
    {
        _trayMenuHwnd = IntPtr.Zero;
        UnhookMouseOutside();
    }

    private void UnhookMouseOutside()
    {
        if (_mouseOutsideHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseOutsideHook);
            _mouseOutsideHook = IntPtr.Zero;
        }
        _mouseOutsideHookProc = null;
    }

    /// <summary>低级鼠标钩子回调: 只在"按下"时判断落点是否在菜单窗口外, 是就收起菜单。</summary>
    private IntPtr OnGlobalMouseDown(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN)
                {
                    var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    if (IsOutsideTrayMenu(info.pt))
                    {
                        // 不吞这次点击(末尾照样 CallNextHookEx): 菜单先收起, 点击照常落到目标窗口,
                        // 和系统原生菜单手感一致。用 BeginInvoke 避免在钩子回调里重入 WPF。
                        var menu = _trayMenu;
                        if (menu is { IsOpen: true })
                            menu.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (menu.IsOpen) menu.IsOpen = false;
                            }));
                    }
                }
            }
        }
        catch
        {
            // 钩子回调里绝不能抛异常, 否则系统会直接把钩子摘掉, 菜单就再也关不掉了
        }
        return CallNextHookEx(_mouseOutsideHook, nCode, wParam, lParam);
    }

    /// <summary>落点是否在菜单弹出窗口之外(每次取实时窗口矩形, 菜单贴边翻转后依然准确)。</summary>
    private bool IsOutsideTrayMenu(POINT pt)
    {
        var hwnd = _trayMenuHwnd;
        if (hwnd == IntPtr.Zero && _trayMenu != null
            && PresentationSource.FromVisual(_trayMenu) is HwndSource src)
            hwnd = _trayMenuHwnd = src.Handle;

        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r))
            return false; // 拿不到窗口矩形时不敢乱关, 免得把"点菜单项"也误判成点外部

        return pt.X < r.Left || pt.X > r.Right || pt.Y < r.Top || pt.Y > r.Bottom;
    }

    // ---------------- Win32: 全局低级鼠标钩子 ----------------
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    /// <summary>图标直接从 exe 里抽(ApplicationIcon 就是 app.ico), 不用关心 pack URI 是否打包了 ico</summary>
    private static System.Drawing.Icon? LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            return string.IsNullOrEmpty(exe) ? null : System.Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch
        {
            return null; // 抽不到就显示默认空白图标, 功能不受影响
        }
    }

    /// <summary>
    /// 把主窗口显示到前台(托盘双击 / 再次双击 exe 两处共用)。
    /// 必须是 public: 单实例的"请显形"通知(App.OnStartup 里订阅)也要复用它 ——
    /// 两处各写一份必然出现"托盘能叫出来、双击 exe 叫不出来"这种不一致。
    /// </summary>
    public void ShowMainWindow()
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            // SvcWindow.Main 是我们显式登记的主窗口, 比 Application.MainWindow 可靠
            // (后者是 WPF 按"第一个创建的窗口"自动指认的)
            if (SvcWindow.Main is not Window win) return;
            // 小窗期间主窗口就是那枚置顶小窗: 明确要「显示主界面」时先还原并退回主界面页面。
            if (win is MainWindow { IsEmbeddedMiniActive: true } mainMini)
                mainMini.RestoreMainUiFromMini();
            if (win.WindowState == WindowState.Minimized)
                win.WindowState = WindowState.Normal;
            win.Show();
            win.Activate();
        }));
    }

    /// <summary>
    /// 把主窗口收进托盘(窗口 Hide, 进程继续跑)。
    ///
    /// 两条路径都走这里: 点右上角关闭键(MainWindow.OnClosing 在"关闭到托盘"开启时调),
    /// 以及设置页/托盘菜单里的「最小化到托盘」按钮 —— 行为必须完全一致, 否则会出现
    /// "按钮点一下收得进去, 关闭键收不进去"这种自相矛盾的表现。
    /// </summary>
    public void MinimizeToTray()
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            var win = SvcWindow.Main;
            if (win == null) return;
            win.Hide();
        }));
    }

    /// <summary>
    /// 发一条系统通知(托盘气泡)。
    ///
    /// 为什么用它而不是再做一套通知: 项目已经为了"关闭到托盘"持有 WinForms 的
    /// NotifyIcon(见类注释), 气泡就是它自带的能力, 复用不会多占一个托盘图标。
    /// 必须在托盘初始化过之后调才有用(<see cref="Initialize"/> 失败时 _icon 为 null)。
    /// 失败一律静默 —— 通知是锦上添花, 绝不能因为它把下载流程带崩。
    /// </summary>
    /// <param name="title">标题, 建议 ≤ 40 字(气泡标题超长会被系统截断)</param>
    /// <param name="message">正文, 建议 ≤ 80 字</param>
    /// <param name="icon">图标类型, 默认 Info</param>
    public void Notify(string title, string message,
        System.Windows.Forms.ToolTipIcon icon = System.Windows.Forms.ToolTipIcon.Info)
    {
        try
        {
            _icon?.ShowBalloonTip(5000, title, message, icon);
        }
        catch
        {
            // 系统策略关掉气泡 / 托盘未初始化: 静默忽略(应用内 Toast 已经给过反馈了)
        }
    }

    private void ExitApp()
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            // 标记"真的要退出": 关闭键那条"收进托盘"的分支靠它让路, 否则 Shutdown 会被
            // MainWindow.OnClosing 拦下来, 用户点了退出却什么都没发生。
            App.IsExiting = true;
            Dispose(); // 先摘图标再退出, 别给托盘区留幽灵
            app.Shutdown();
        }));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnhookMouseOutside(); // 退出时菜单若还开着, 别把钩子留在系统里
        try
        {
            if (_icon != null)
            {
                _icon.Visible = false;
                _icon.Dispose();
            }
        }
        catch { /* 退出阶段忽略 */ }
        _icon = null;
    }
}
