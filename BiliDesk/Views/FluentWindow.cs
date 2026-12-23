using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Views;

/// <summary>
/// Fluent 窗口基类: 圆角 + 深色标题栏 + 跟随主题的纯色背景
/// 统一使用纯色背景(WindowSolidLight/DarkBrush), 避免 Mica 与半透明内容叠加导致的色彩不一致
///
/// 另外在这里统一处理"无边框窗口最大化"这件事(见 ApplyWorkingAreaLimit):
/// 主窗口和播放器都用 WindowStyle=None + WindowChrome 自绘标题栏, 而 WPF 自己的最大化
/// 会把窗口撑到显示器**整屏**大小(各方向多出调整边框的量), 结果是任务栏被压住、底部内容看不见。
/// </summary>
public class FluentWindow : Window, IWindowStateTransitionAware
{
    private bool _hooked;

    public FluentWindow()
    {
        // 全局界面字体的唯一入口(可自定义, 见 Helpers.UiFont): 所有窗口继承本类, 构造时读当前生效值;
        // 运行中换字体由 UiFont.Changed 通知重设。图标字体不受影响 —— 它们是元素上的局部值,
        // 优先级高于这里的继承值(见 Styles.xaml 隐式 TextBlock 样式)。
        FontFamily = UiFont.Current;
        // 字号/行距令牌字典必须在第一个窗口渲染之前挂好。正常启动时 SettingsStore.Load 已按配置建过,
        // 这里兜底: 只 new App() 拿资源、不走完整启动流程的宿主没有 Load, 少了它所有
        // {DynamicResource Fs12} 会静默回落到默认值 12。方法幂等, 重复调无副作用。
        UiTextScale.EnsureInitialized();
        // 窗口基准字号也要跟着缩放: 未写 FontSize 的 TextBlock 靠继承吃这一层的值, 只改令牌不管这里,
        // 那批文字会原地不动。用 DynamicResource 而非静态值, 改档时字典一变窗口层自动重解析。
        SetResourceReference(FontSizeProperty, UiTextScale.BaseKey);
        SourceInitialized += OnSourceInitialized;
        // 任务栏自动隐藏/换显示器导致工作区变化时, 最大化窗口会被系统重新摆放, 但 WindowState 不变
        // (不触发 StateChanged) —— 尺寸一变就按新几何补一次内缩。
        SizeChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized) SyncMaximizedContentInset();
        };
        // 软件缩放: 内容一就绪就登记进 UiScale。用 Loaded 而不是 SourceInitialized ——
        // 那时 Content 才真正挂上可视树, 拿到的根元素才是最终会被渲染的那一个。
        // 具体缩哪棵子树由 ScaleRoot 决定(播放器只缩右侧信息栏, 见该属性的说明)。
        Loaded += (_, _) =>
        {
            var root = ScaleRoot;
            if (root != null) UiScale.Register(root);
            // 启动即最大化(或从上次状态恢复成最大化)时也要补内缩 —— 见 SyncMaximizedContentInset
            SyncMaximizedContentInset();
        };
    }

    /// <summary>
    /// 把窗口的初始 Width/Height 夹进当前鼠标所在显示器的工作区(单位 DIP)。
    ///
    /// 只处理"尺寸大于工作区"这一种情况; 小窗口、手动定位、CenterOwner 等一概不碰。
    /// 取鼠标所在屏而不是主屏: 用户从副屏任务栏/副屏上的主窗口打开播放器时,
    /// 新窗口默认就落在副屏上, 夹的应该是副屏的工作区。
    /// </summary>
    private void ClampInitialSizeToWorkArea()
    {
        try
        {
            var screen = System.Windows.Forms.Screen.FromPoint(
                System.Windows.Forms.Cursor.Position);
            var dpi = VisualTreeHelper.GetDpi(this);
            var workW = screen.WorkingArea.Width / dpi.DpiScaleX;
            var workH = screen.WorkingArea.Height / dpi.DpiScaleY;
            if (workW <= 0 || workH <= 0) return;

            if (!double.IsNaN(Width) && Width > workW) Width = workW;
            if (!double.IsNaN(Height) && Height > workH) Height = workH;

            // 极小屏/夸张缩放下, XAML 里写死的 MinWidth 可能比工作区还宽。
            // 此时下限让位 —— 否则窗口仍然会超出屏幕, 用户拖都拖不回来。
            if (!double.IsNaN(MinWidth) && MinWidth > workW) MinWidth = workW;
            if (!double.IsNaN(MinHeight) && MinHeight > workH) MinHeight = workH;
        }
        catch
        {
            // 拿不到屏幕信息就保持 XAML 尺寸, 不因尺寸优化影响启动
        }
    }

    /// <summary>
    /// 本窗口参与全局「软件缩放」的根元素。**返回 null = 本窗口整体不参与缩放。**
    ///
    /// 默认是整窗内容(Content)。
    /// 播放器覆写成只返回右侧信息栏(见 PlayerWindow.ScaleRoot): 那个窗口的 LibVLC 把控制栏/弹幕层
    /// 搬进了一棵独立浮层可视树, 而 LibVLCSharp.WPF 3.8.0 不会跟着祖先缩放一起放大那层 ⇒
    /// 整窗缩会让控制栏与视频区错开。只缩信息栏既满足"放大右栏", 又完全不碰视频。
    /// </summary>
    protected virtual FrameworkElement? ScaleRoot => Content as FrameworkElement;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 初始尺寸先夹进**当前鼠标所在显示器**的工作区, 再交给 WindowStartupLocation 居中。
        // 为什么必须做(issue #31): 主窗口/播放器默认 1280 宽, 竖屏副屏 1080×1920@125%
        // 只有 864 DIP 可用宽度 —— 不夹的话窗口右边会超出屏幕, 右上角按钮点不到。
        // 只改尺寸、不改 Left/Top: 定位仍由各窗口自己的 WindowStartupLocation 决定,
        // 避免与 CenterScreen/CenterOwner 抢。
        ClampInitialSizeToWorkArea();

        try
        {
            DwmInterop.SetRoundCorners(this);
            // 云母/亚克力的最终状态由 ApplyChrome 统一决定(两者都走 DWMWA_SYSTEMBACKDROP_TYPE,
            // 必须一个入口说了算, 否则"开亚克力又被 DisableMica 关掉"这类互相打架必现)
            // 把 WS_CAPTION 补回来, 否则 DWM 不会播最小化/最大化/还原的窗口过渡动画。
            // 本工程所有窗口都是 WindowStyle=None 的自绘标题栏, 这个样式位被摘掉了。
            // 时机必须在这里(句柄刚建好、还没 Show): 放到 Show 之后会被当成运行时改样式。
            // 详见 DwmInterop.RestoreCaptionForDwmAnimation。
            DwmInterop.RestoreCaptionForDwmAnimation(this);
        }
        catch
        {
            // 忽略
        }

        // 无边框窗口要靠 WM_GETMINMAXINFO 把最大化限制在"工作区"里。
        // 挂不上也不致命 —— 只是最大化会盖住任务栏。
        // 这个钩子必须是实例方法: 播放器全屏时要临时把最大化改成"整块显示器"
        // (盖住任务栏), 静态方法读不到那个开关。
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero) HwndSource.FromHwnd(handle)?.AddHook(WndProc);
        }
        catch
        {
            // 忽略
        }

        if (!_hooked)
        {
            _hooked = true;
            ThemeService.Instance.ThemeChanged += OnThemeChanged;
            Svc.Settings.AcrylicChanged += OnAcrylicChanged;
            Svc.Settings.LayoutChanged += OnLayoutChanged;
            UiFont.Changed += OnUiFontChanged;
        }
        ApplyChrome();
    }

    private void OnThemeChanged() => ApplyChrome();

    /// <summary>全局界面字体变化(来自设置页): 重设本窗口字体, 子元素靠继承自动跟随</summary>
    private void OnUiFontChanged() => FontFamily = UiFont.Current;

    /// <summary>全局亚克力开关变化(来自设置页): 所有已开窗口都要立刻跟着换背景</summary>
    private void OnAcrylicChanged() => ApplyChrome();

    /// <summary>
    /// 影响布局的设置变化(列数/软件缩放)。列数由 CardWall 自己重算, 这里只管缩放 ——
    /// 缩放必须由本窗口重新施加一次(LayoutTransform 是**每个根元素各自持有**的, 不是全局资源)。
    /// </summary>
    private void OnLayoutChanged() => UiScale.ApplyAll();

    // protected: 播放器退出全屏时要主动把窗口底色从"全屏黑"还原成主题色
    protected void ApplyChrome()
    {
        try
        {
            var dark = ThemeService.Instance.IsDark;
            DwmInterop.SetDarkTitleBar(this, dark);

            // 亚克力(实验性)与"禁用云母"共用 DWMWA_SYSTEMBACKDROP_TYPE, 所以必须在这里一次决定:
            // 开亚克力时不去禁云母(会被覆盖), 关亚克力时按规矩禁掉 Mica。两处各写一遍必然互相打架。
            // 亚克力只对自绘边框窗口生效: SetAcrylicBackdrop 对没有 WindowChrome 的系统标准窗口返回 false ——
            // 那种窗口要把客户区当普通内容画, 不能扩展玻璃(否则整个内容区被 DWM 当非客户区压黑)。
            // 所以必须先看返回值再决定窗口底色: 只有亚克力真的启用了才能把窗口背景设成透明
            // (透明靠底下的 DWM 合成层兜住); 失败时若也设透明, 客户区没有任何底色 —— 直接黑。
            //
            // 三种材质的窗口底色策略必须分开:
            //   ① 亚克力  = 半透明: 窗口底色必须透明, 否则材质被盖住(等于没开)
            //   ② 云母/Alt = 不透明(只采样一次壁纸): 窗口底色要透明露出材质, 页面层用 70% 的
            //      AppBackgroundBrush 压成柔和的底; 若窗口底给实色, 材质被整个盖住, 选了云母却毫无变化
            //   ③ 无材质  = 实色底
            // 云母必须单独一个分支: 照常申请材质且不能调 DisableMica, 否则刚开的云母会被关掉。
            var material = Svc.Settings.AcrylicMaterial;
            // 临时停用(播放器在 resize 期间, 见 SetBackdropSuspended)按"无材质"走:
            // 玻璃区与 backdrop 都必须收掉, 窗口落回普通不透明实色底。
            var wantAcrylic = !_backdropSuspended &&
                              Svc.Settings.AcrylicBackground && material == BackdropMaterial.Acrylic;
            var wantMica = !_backdropSuspended &&
                           Svc.Settings.AcrylicBackground &&
                           material is BackdropMaterial.Mica or BackdropMaterial.MicaAlt;

            // 两个材质分支都必须取返回值 —— 返回值 = 这个窗口的材质到底有没有真的挂上。
            // 判据必须是返回值而不是 `wantMica`/`wantAcrylic`(那两个只表示设置里选了哪种材质):
            // 系统标准窗口(无 WindowChrome, 如投币窗/收藏夹选择窗)下发材质前就 return false,
            // 若照旧记成 true, 窗口底会被设成全透明, 70% 不透明的页面底之外直接透出桌面壁纸。
            var materialOn = false;
            if (_backdropSuspended)
            {
                // 临时停用材质(resize 期间)必须走 SetAcrylicBackdrop(None): 它会把 GlassFrameThickness 从 -1 还原成
                // (0,0,0,1), 并把 DWMWA_SYSTEMBACKDROP_TYPE 设回 None。只调 DisableMica 会把
                // "材质类型"关掉, 但玻璃区仍在 —— 窗口仍然是个玻璃窗口, HwndHost 照样闪。
                DwmInterop.SetAcrylicBackdrop(this, BackdropMaterial.None);
            }
            else if (wantAcrylic)
                materialOn = DwmInterop.SetAcrylicBackdrop(this, material);
            else if (wantMica)
                // 云母: 照样把材质下发给 DWM —— 这一步就是"启用云母"。
                // 这里绝不能调 DisableMica, 那样等于把刚要开的云母又关掉。
                materialOn = DwmInterop.SetAcrylicBackdrop(this, material);

            // 存的是"材质是否真的挂上了"(不只是设置项): 后面靠它决定窗口底透明还是实色。
            // 同时覆盖亚克力与云母 —— 两者都用窗口底透明, 所以失焦时都要改实色底
            // (否则 DWM 会把材质回落成灰)。
            _acrylicActive = materialOn;

            // 只有材质真的挂上了的窗口才走透明底(见上面 materialOn): 系统标准窗口(投币/收藏夹选择/
            // 登录/浏览器/更新提示)拿不到材质, 走到下面的 else 分支拿实色底, 不会出现"没材质却全透明"。
            // 云母与亚克力的差别只在页面层: 亚克力下页面底要压得很透(让磨砂质感透上来),
            // 云母下页面底保持 70% 就够。"发灰"不是靠窗口底不透明解决的 —— 真正要防的是失焦时
            // DWM 自己把材质回落成灰, 那由 UpdateAcrylicWindowBase 按激活态处理, 与这里无关。
            if (_acrylicActive)
            {
                // 窗口底透明, 让 DWM 的合成层露出来, 页面那层再叠上去。
                // 失焦时不能还透明 —— 理由见 UpdateAcrylicWindowBase。
                // 窗口还没显示时按"激活"处理: ApplyChrome 跑在 SourceInitialized(Show 之前),
                // 那一刻 IsActive 还是 false, 照它给底色会让刚打开的窗口被涂成实色, 等 OnActivated
                // 再变回透明 —— 观感是窗口亮起来时闪一下实色底。
                // 这里不做淡入(animate: false): 它是主题/开关变化与启动路径, 要即时到位。
                UpdateAcrylicWindowBase(IsVisible ? IsActive : true, animate: false);
            }
            else
            {
                // 没开材质(无材质 / 亚克力没开 / 该窗口不支持材质): 一律回落普通实色背景。
                // 这里才轮到 DisableMica: 材质的选择在函数开头已经统一决定了,
                // 只在确实要关时禁 —— 否则会把刚开的云母一起禁掉。resize 临时停用材质时也要禁。
                if (!Svc.Settings.AcrylicBackground || _backdropSuspended)
                    DwmInterop.DisableMica(this);
                // 与 SetAcrylicBackdrop 里那次 HideNonClientDecorations 必须成对:
                // 材质开启时我们让 DWM 不画 caption 底与 1px 边框; 关掉材质后客户区不再是玻璃区,
                // 若不还原, 那条 caption 会以 DWM 的默认浅灰重新出现 —— 深色主题下就是窗口顶端一道白边。
                DwmInterop.RestoreNonClientDecorations(this);
                // 必须先卸掉动画载体: 否则那个笔刷上还挂着 ColorAnimation,
                // 会在后台继续按旧目标改色(表现是主题切换后底色又自己跳一下)。
                StopAcrylicBaseAnimation();
                // 统一纯色背景, 深浅主题用各自的 WindowSolid* 资源
                Background = dark
                    ? (Brush)FindResource("WindowSolidDarkBrush")
                    : (Brush)FindResource("WindowSolidLightBrush");
            }
        }
        catch
        {
            // 忽略主题应用异常
        }
    }

    /// <summary>
    /// 本窗口是否**真的**挂上了材质(即 <c>SetAcrylicBackdrop</c> 返回 true)。
    /// 名字里的"acrylic"是历史遗留, 它同时覆盖云母。
    /// 判据是"返回值"而不是"设置里选了哪种材质" —— 系统标准窗口(无 WindowChrome)
    /// 拿不到材质, 必须在这里如实为 false, 否则窗口底会被设成全透明、整窗透出桌面
    /// (见 ApplyChrome 里的说明)。
    /// </summary>
    private bool _acrylicActive;

    /// <summary>
    /// 是否处于「临时停用背景材质」状态(播放器 resize 期间用)。
    ///
    /// 为什么需要它: 窗口一旦开了材质, <c>GlassFrameThickness</c> 就是 -1(整个客户区都是 DWM 玻璃区)。
    /// 播放器里还有一个 <c>HwndHost</c>(LibVLC 的 video output), 它和 DWM 的玻璃/backdrop
    /// 在尺寸连续变化时会互相抢帧 —— 表现就是云母/亚克力下改窗口大小时视频画面/黑边闪烁。
    /// 这是 WPF WindowChrome + HwndHost 的已知问题(见 dotnet/wpf#1176 / SO 6500336),
    /// 在普通材质(不透明窗口)下不会出现, 所以只能在 resize 期间把材质临时收掉。
    /// 只停材质、不盖黑布: 窗口落回普通不透明实色底, 视频照常可见; 尺寸稳定后
    /// (见 PlayerWindow 的恢复定时器)再原样挂回去。
    /// </summary>
    private bool _backdropSuspended;

    /// <summary>
    /// 本窗口当前是否处于「resize 期间临时停用材质」状态。
    /// 子类据此决定要不要续期/恢复(见 PlayerWindow 的 resize 处理)。
    /// </summary>
    protected bool BackdropSuspended => _backdropSuspended;

    /// <summary>
    /// 本窗口**当前真的挂着**背景材质(云母/亚克力)。
    /// 与 <see cref="BackdropSuspended"/> 不同: 这个看的是"实际挂上没有", 供子类在
    /// resize 开始时判断"有没有必要停"。材质本来就没开时不要做任何事。
    /// </summary>
    protected bool IsBackdropMaterialActive => _acrylicActive;

    /// <summary>
    /// 临时停用/恢复背景材质。**只应由播放器在 resize 期间调用**。
    ///
    /// 停用时 <see cref="ApplyChrome"/> 会走"无材质"分支:
    /// <c>SetAcrylicBackdrop(None)</c> 把 GlassFrameThickness 从 -1 还原成 (0,0,0,1)、
    /// backdrop 设回 None, 再把窗口底色落回不透明实色 —— 窗口变成一个普通的不透明窗口。
    /// 不能只调 DisableMica: 那只关材质类型, 玻璃区还在, HwndHost 照样会闪。
    /// 恢复时照常走 <see cref="ApplyChrome"/>, 材质/透明底/GlassFrameThickness 一起回来。
    /// </summary>
    protected void SetBackdropSuspended(bool suspended)
    {
        if (_backdropSuspended == suspended) return;
        _backdropSuspended = suspended;
        ApplyChrome();
    }

    /// <summary>
    /// 亚克力窗口底色的可变动画笔(动画载体)。
    ///
    /// 为什么要单独持有它、而不是每次赋 <c>Brushes.Transparent</c>/资源笔刷:
    /// 要淡入就得改 Color —— 而 <c>Brushes.Transparent</c> 与色板里的笔刷都是冻结的,
    /// 冻结对象挂不了动画(BeginAnimation 会当场抛)。所以这里自己 new 一个可变的。
    /// </summary>
    private SolidColorBrush? _acrylicBaseBrush;

    /// <summary>底色淡入时长。150ms: 与设置页开关的 120ms 同量级, 够顺滑又不拖。</summary>
    private static readonly Duration AcrylicBaseFadeDuration = new(TimeSpan.FromMilliseconds(150));

    /// <summary>
    /// 亚克力窗口的"窗口底色"按**激活态**给。
    ///
    /// 为什么需要它: DWM 的 Background Acrylic 材质在窗口失焦时会被自己替换成实色, 这是设计行为,
    /// 没有任何 API 能阻止(微软文档 [Acrylic material]: "only background acrylic will replace its
    /// translucency and texture with a solid color: When an app window on desktop deactivates.")。
    /// 挡不住就接管 —— 失焦时我们自己给一块主题实色底, 让"变灰"看起来像刻意进入的背景态;
    /// 聚焦时照旧全透明, 毛玻璃质感不变。
    /// 不靠 DWM/DWMWA 开关(云母同样回落, HOSTBACKDROPBRUSH 也无效), 只改窗口底色:
    /// DWM 的材质画在窗口内容之下, 窗口 Background 一旦不透明就把材质盖住, 看到的是主题色而非 DWM 的灰。
    /// </summary>
    /// <param name="active">窗口当前是否处于激活(前台)态</param>
    /// <param name="animate">是否用 150ms 淡入过渡(仅焦点变化时用; 主题/开关变化要即时到位)</param>
    private void UpdateAcrylicWindowBase(bool active, bool animate)
    {
        // 播放器全屏时窗口底色必须保持纯黑(见 SuppressAcrylicActivationSwap), 不许被这里改掉
        if (SuppressAcrylicActivationSwap) return;
        try
        {
            var solid = ThemeWindowSolidColor();

            // 只动 Alpha, RGB 始终是主题实色的 RGB —— 这样淡入是一次干净的"透明度过渡";
            // 若直接用 Transparent(0,0,0,0) 去插值, RGB 会一起从黑拉到主题色,
            // 中途会泛出一层灰黑(比"生硬切换"更难看)。
            var target = active
                ? Color.FromArgb(0x00, solid.R, solid.G, solid.B)     // 全透明(alpha=0)
                : Color.FromArgb(0xFF, solid.R, solid.G, solid.B);    // 主题实色

            // 首次调用 / 不要求动画: 直接给到位, 不建动画
            if (_acrylicBaseBrush == null || !animate)
            {
                StopAcrylicBaseAnimation();
                _acrylicBaseBrush = new SolidColorBrush(target);
                Background = _acrylicBaseBrush;
                return;
            }

            // 动画路径: 从**当前有效色**(含上一段动画的当前帧)插值到目标色。
            // 必须显式给 From, 且不要先 BeginAnimation(null):
            // 先清动画会让属性立刻回落到"建笔刷时那个基准色", 而不是停在屏幕上正在显示的色,
            // 于是"实色 → 透明"会变成生硬跳变(而不是淡出)。
            // 带 From/To 的新动画直接替换旧动画, 不依赖基准值 —— 这正是 WPF 的 snapshot-and-replace 用法。
            var from = _acrylicBaseBrush.Color;   // 有动画时读到的就是当前帧的插值结果
            _acrylicBaseBrush.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(from, target, AcrylicBaseFadeDuration)
                {
                    FillBehavior = FillBehavior.HoldEnd,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
        catch
        {
            // 取不到资源/挂不上动画都不致命: 顶多这次不做过渡
        }
    }

    /// <summary>卸掉底色笔刷上的动画并清空载体(关亚克力、或要走"直接给底色"那条路时调)</summary>
    private void StopAcrylicBaseAnimation()
    {
        if (_acrylicBaseBrush == null) return;
        _acrylicBaseBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        _acrylicBaseBrush = null;
    }

    /// <summary>当前主题的窗口实色底(单一样本来处: 色板里的 WindowSolid*Brush)</summary>
    private Color ThemeWindowSolidColor()
        => FindResource(ThemeService.Instance.IsDark ? "WindowSolidDarkBrush" : "WindowSolidLightBrush")
           is SolidColorBrush scb
            ? scb.Color
            : (ThemeService.Instance.IsDark
                ? Color.FromRgb(0x20, 0x20, 0x20)     // 兜底值, 与 Colors.Dark.xaml 一致
                : Color.FromRgb(0xF3, 0xF3, 0xF3));   // 兜底值, 与 Colors.Light.xaml 一致

    /// <summary>
    /// 置 true 可让"失焦换底色"这套处理停手。
    ///
    /// 播放器全屏时必须是 true: 全屏画面之外的所有缝隙都要求是纯黑
    /// (见 PlayerWindow.ApplyFullscreenLayout 里对 Background / RootGrid 的赋值),
    /// 而全屏途中窗口失焦(比如点到别的显示器)会被失焦逻辑改成主题色 ⇒ 缝隙一片浅色。
    /// </summary>
    protected bool SuppressAcrylicActivationSwap { get; set; }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // animate: true —— 焦点变化走 150ms 淡入, 过渡更平滑
        if (_acrylicActive) UpdateAcrylicWindowBase(true, animate: true);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_acrylicActive) UpdateAcrylicWindowBase(false, animate: true);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_hooked) ThemeService.Instance.ThemeChanged -= OnThemeChanged;
        Svc.Settings.AcrylicChanged -= OnAcrylicChanged;
        Svc.Settings.LayoutChanged -= OnLayoutChanged;
        UiFont.Changed -= OnUiFontChanged;
        UiScale.Unregister(ScaleRoot);
        base.OnClosed(e);
    }

    // ------------------------------------------------------------ 最大化时的内容内缩

    /// <summary>进入最大化之前的根内容 Margin(通常是 0), 退出时原样还回去。</summary>
    private Thickness _contentBaseMargin;
    private bool _contentBaseMarginCaptured;

    /// <summary>
    /// 最大化期间把根内容往里收一圈, 抵消 Windows 给"带缩放边框的窗口"多出来的窗口矩形。
    ///
    /// 为什么需要它: Windows 最大化时会把窗口矩形撑成"工作区 + 每边一条不可见缩放边框"
    /// (1920x1080@125% 下工作区 (0,0)-(1920,1020), 最大化窗口 (-9,-9)-(1929,1029))。
    /// 普通窗口的客户区仍是工作区(边框由非客户区吃掉); 但本工程是 WindowStyle=None + WindowChrome,
    /// WM_NCCALCSIZE 把非客户区压成 0 ⇒ 客户区 = 整个窗口矩形 ⇒ 根内容比工作区每边大
    /// 7.2 DIP(9px / 1.25), 最外圈落在屏幕外, 四边各少一条。
    /// 实测(100%/200% 缩放): 系统只在"请求尺寸 == 工作区"时才补这圈边框; 只要小 1px 就按字面摆放。
    /// 所以 ApplyWorkingAreaLimit 在工作区边上紧贴别的显示器时会把 ptMaxSize 少给 1px(根治"窗口外溢到
    /// 邻屏 → WPF 整窗切到邻屏的适配器渲染"), 那种情况下窗口 = 工作区 − 1px, 这里算出来是 0;
    /// 不邻屏(单屏)时保持原样请求, 仍是被撑大的矩形, 由这里的内容内缩把那圈边框裁回来。
    /// 不能用的两条路: 最大化后再 SetWindowPos 会被 WPF 压回去; 拦 WM_NCCALCSIZE 缩小客户区会破坏
    /// WindowChrome 的坐标/命中测试假设。所以窗口不动, 只给内容补内缩, WPF 坐标与命中测试仍自洽。
    /// 目标区域: 常规最大化 = 工作区; 播放器全屏(MaximizeCoversTaskbar)= 整块显示器。
    /// 播放器全屏前摘掉了 WS_CAPTION(见 SuppressCaptionForFullscreen), 系统把它精确摆到整块
    /// 显示器上, 这里算出来是 0; 这条通路仍保留, 用来兜住"全屏却仍被补边框"的系统/显示差异。
    /// 幂等: 值没变就不赋(避免每次 StateChanged 都白触发一次布局)。
    /// </summary>
    private void SyncMaximizedContentInset()
    {
        if (Content is not FrameworkElement root) return;

        // 第一次调用时记住原始 Margin: 退出最大化要原样还回去, 不能一律清成 0
        // (个别窗口的根内容自带边距)。
        if (!_contentBaseMarginCaptured)
        {
            _contentBaseMargin = root.Margin;
            _contentBaseMarginCaptured = true;
        }

        var margin = _contentBaseMargin;

        // 只有 WindowChrome 窗口需要补偿: WindowChrome 在 WM_NCCALCSIZE 里把非客户区压成 0,
        // 客户区 = 整个窗口矩形, 多出来的那圈边框才会落到屏幕外。
        // 普通窗口(系统标题栏/边框)的客户区仍等于工作区, 补了反而会缩一圈 —— 必须挡掉。
        if (WindowState == WindowState.Maximized && System.Windows.Shell.WindowChrome.GetWindowChrome(this) != null)
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var windowRect))
                {
                    var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                    if (monitor != IntPtr.Zero)
                    {
                        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                        if (GetMonitorInfo(monitor, ref info))
                        {
                            // 全屏要的是整块显示器, 常规最大化只占工作区(任务栏照常露着)
                            var target = MaximizeCoversTaskbar ? info.Monitor : info.Work;
                            var dpi = VisualTreeHelper.GetDpi(this);
                            var inset = WindowMaximizeInset.Compute(
                                windowRect.Left, windowRect.Top, windowRect.Right, windowRect.Bottom,
                                target.Left, target.Top, target.Right, target.Bottom,
                                dpi.DpiScaleX, dpi.DpiScaleY);

                            margin = new Thickness(
                                _contentBaseMargin.Left + inset.Left,
                                _contentBaseMargin.Top + inset.Top,
                                _contentBaseMargin.Right + inset.Right,
                                _contentBaseMargin.Bottom + inset.Bottom);
                        }
                    }
                }
            }
            catch
            {
                // 拿不到几何就保持原 Margin: 顶多还是原来那条边, 不能让窗口起不来
                margin = _contentBaseMargin;
            }
        }

        if (!NearlyEqual(root.Margin, margin))
            root.Margin = margin;
    }

    private static bool NearlyEqual(Thickness a, Thickness b)
        => Math.Abs(a.Left - b.Left) < 0.01
        && Math.Abs(a.Top - b.Top) < 0.01
        && Math.Abs(a.Right - b.Right) < 0.01
        && Math.Abs(a.Bottom - b.Bottom) < 0.01;

    // ------------------------------------------------------------ 最大化 / 还原

    /// <summary>
    /// 最大化/还原的动画**完全交给 Windows 自己播**(DWM 的窗口过渡)。
    ///
    /// 不要在这里或卡片墙/封面/播放器里加 WPF 自绘过渡(整窗 Scale + 淡入 + BitmapCache 栅格化等):
    /// 只要还有一处自绘动画/纹理, 就会与系统动画叠成"两段动画"(观感拖沓或抽动)。
    /// 同理, 播放器全屏也不要再调 <c>DwmInterop.DisableWindowTransitions</c> 关掉系统动画。
    ///
    /// 每次状态变化只登记"缩放中"(CardWall.IsResizing), 由卡片墙的宽度 SizeChanged 不断续期,
    /// 尺寸稳定 220ms 后再走 ResizeSettled 收尾。但最大化/还原这类非模态的一次性宽度跳变
    /// 不等 220ms, 而是在卡片墙 SizeChanged 当帧 ConvergeForResize(见 CardWallPanel.OnWallResized),
    /// 否则旧卡宽在新墙宽下会先排成 5 列(还原时先 3 列)再跳回 4 列。模态拖动仍等 settle。
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        // 必须先补内容内缩, 再让卡片墙按"缩小后的真实宽度"重排:
        // 最大化窗口本身比工作区每边大一圈(见 SyncMaximizedContentInset),
        // 不补的话最外圈内容落在屏幕外。
        SyncMaximizedContentInset();

        // 启动阶段(IsLoaded 之前)不处理; 最小化不处理(窗口本来就不可见)
        if (!IsLoaded) return;
        if (WindowState == WindowState.Minimized) return;
        if (Content is not FrameworkElement) return;

        // 置位"缩放中": 模态拖动由稳定后的 ResizeSettled 收尾; 最大化/还原这次
        // 非模态宽度跳变会在卡片墙 SizeChanged 里当帧收敛(见 CardWallPanel.OnWallResized)。
        CardWall.NotifyLayoutResize();
    }

    /// <summary>跨屏/改缩放后目标矩形与 DPI 都变了, 内缩量要按新值重算</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        SyncMaximizedContentInset();
    }

    // ------------------------------------------------------------ 拖动缩放: 让重活先让路

    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;

    /// <summary>标题栏双击 / 系统菜单 / 任务栏"最大化/还原"都从这里进来(SC_* 命令)</summary>
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;
    private const int SC_MAXIMIZE = 0xF030;
    private const int SC_RESTORE = 0xF120;

    // ------------------------------------------------------------ 最大化尺寸修正

    private const int WM_GETMINMAXINFO = 0x0024;

    /// <summary>取"离这个窗口最近的显示器"(多显示器时按窗口当前所在的那块算)</summary>
    private const int MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>取窗口的**物理像素**矩形 —— 最大化内缩靠它和目标区域相减(见 SyncMaximizedContentInset)</summary>
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref NativeRect monitorRect, IntPtr data);

    /// <summary>枚举所有显示器的物理像素矩形 —— 供最大化防越界判断邻屏(见 MaxSizeEdgeGuard)</summary>
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    // 不可见缩放边框的两个组成部分(GetSystemMetricsForDpi 的索引), 实测: 200% → 5 + 8 = 13px; 100% → 4 + 4 = 8px
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private const int MDT_EFFECTIVE_DPI = 0;

    /// <summary>取单块显示器的有效 DPI(Win8.1+ shcore.dll); 取不到由调用方兜底。</summary>
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>
    /// "请求尺寸 == 工作区"时 Windows 会在最大化窗口四边各撑出去的物理像素
    /// = 缩放边框(SM_CX/CYSIZEFRAME) + 填充边框(SM_CXPADDEDBORDER)。
    /// DPI 优先取<paramref name="monitor"/>这块**目标显示器**的有效 DPI(GetDpiForMonitor, X/Y 分开算再取大值);
    /// 取不到(老系统/无 shcore)退回 WPF 视觉当前 DPI; GetSystemMetricsForDpi 也取不到时退回 100% 档实测值 8。
    /// 用目标显示器 DPI 而不是视觉当前 DPI: 窗口刚跨屏 / DPI 改变过程中, WPF 视觉 DPI 可能还没跟上。
    /// </summary>
    private int MaximizeOverflowPixels(IntPtr monitor)
    {
        try
        {
            uint dpiX = 0, dpiY = 0;
            var haveMonitorDpi = false;
            try
            {
                haveMonitorDpi = monitor != IntPtr.Zero
                    && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out dpiX, out dpiY) == 0
                    && dpiX >= 96 && dpiY >= 96;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }

            if (!haveMonitorDpi)
            {
                var dpiNow = VisualTreeHelper.GetDpi(this);
                var sx = dpiNow.DpiScaleX > 0 ? dpiNow.DpiScaleX : 1.0;
                var sy = dpiNow.DpiScaleY > 0 ? dpiNow.DpiScaleY : 1.0;
                dpiX = (uint)Math.Max(96, Math.Round(96 * sx));
                dpiY = (uint)Math.Max(96, Math.Round(96 * sy));
            }

            var frameX = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpiX);
            var frameY = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpiY);
            var padX = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpiX);
            var padY = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpiY);
            var px = Math.Max(frameX + padX, frameY + padY);
            return px > 0 ? px : 8;
        }
        catch
        {
            return 8;
        }
    }

    /// <summary>除 <paramref name="self"/> 这块以外的其它显示器矩形。取不到就返回空表(等同于"不邻屏", 保持原生行为)。</summary>
    private static List<ScreenBounds> GetOtherMonitorBounds(IntPtr self)
    {
        var list = new List<ScreenBounds>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr hdc, ref NativeRect rect, IntPtr data) =>
            {
                if (handle != self)
                    list.Add(new ScreenBounds(rect.Left, rect.Top, rect.Right, rect.Bottom));
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // 枚举失败就按"不邻屏"处理: 顶多维持现状(原生最大化), 不能让窗口最大化失败
        }
        return list;
    }

    /// <summary>工作区与显示器矩形是否完全一致(任务栏自动隐藏 / 无任务栏时成立)。</summary>
    private static bool IsFullMonitor(NativeRect work, NativeRect monitor)
        => work.Left == monitor.Left && work.Top == monitor.Top
        && work.Right == monitor.Right && work.Bottom == monitor.Bottom;

    /// <summary>
    /// 最大化时**盖住任务栏**(把最大化尺寸从"工作区"放大到"整块显示器")。
    ///
    /// 为什么需要它: <see cref="ApplyWorkingAreaLimit"/> 是给主窗口那种"普通最大化"定的规矩 ——
    /// 最大化应当只占工作区, 不该压住任务栏。但播放器的全屏是另一回事: 它要的就是**全屏**,
    /// 任务栏必须被盖住。两件事共用同一个 WM_GETMINMAXINFO 钩子, 所以在这里开一个开关。
    ///
    /// 改这个值之后必须让窗口重新走一次最大化(先 Normal 再 Maximized):
    /// WM_GETMINMAXINFO 只在窗口开始最大化/移动/缩放时发一次, 窗口已经处于 Maximized 时
    /// 再改这个开关不会有任何效果 —— 这正是"全屏进不去/任务栏还在"的坑。
    /// </summary>
    protected bool MaximizeCoversTaskbar { get; set; }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            ApplyWorkingAreaLimit(hwnd, lParam, MaximizeCoversTaskbar);
            handled = true;
        }
        else if (msg == WM_SYSCOMMAND)
        {
            // 标题栏双击 / 系统菜单 / 任务栏右键的"最大化/还原"在改状态**之前**走这里。
            // 提前通知子类, 让播放器在 WPF 发 SizeChanged/LocationChanged 之前进入几何稳定期
            // (还原最大化时事件先于 StateChanged 到达, 见 IWindowStateTransitionAware)。
            var command = wParam.ToInt32() & 0xFFF0;
            if (command == SC_MAXIMIZE || command == SC_RESTORE || command == SC_MINIMIZE)
                OnWindowStateTransitionStarting();
            // 不设 handled: 继续交给 DefWindowProc 完成真正的最大化/还原
        }
        else if (msg == WM_ENTERSIZEMOVE || msg == WM_EXITSIZEMOVE)
        {
            // 用户开始/结束"拖着窗口边缘改大小"。不要设 handled —— 这两个消息还有别人要处理
            // (WindowChrome 与 WPF 自己的排版), 吃掉会让拖动行为出问题。
            // 广播出去是为了让卡片墙把重算合流: 拖动期间跟着每一帧重算整墙卡片会很卡。
            var entering = msg == WM_ENTERSIZEMOVE;
            CardWall.NotifyModalResize(entering);
            // 开始/结束拖动缩放都通知子类: 播放器用它临时停用背景材质, 避免 DWM glass +
            // HwndHost 在 resize 时闪(见 FluentWindow.SetBackdropSuspended 的说明)。
            if (entering) OnModalResizeStarted();
            // 结束拖动/缩放时通知子类: 播放器用它把"常规窗口几何"落盘(见 PlayerWindow)。
            else OnModalMoveResizeEnded();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 用户刚**开始**一次"拖动窗口 / 拖边缘缩放"的模态循环(WM_ENTERSIZEMOVE)。
    ///
    /// 播放器覆写它来临时停用背景材质: DWM 的玻璃区 + LibVLC 的 HwndHost 在连续
    /// 改尺寸时会互相抢帧(见 <see cref="SetBackdropSuspended"/>), 普通材质下没这个问题。
    /// 默认空实现: 其它窗口没有 HwndHost, 不需要为它们改变行为。
    /// </summary>
    protected virtual void OnModalResizeStarted() { }

    /// <summary>
    /// 用户刚结束一次"拖动窗口 / 拖边缘缩放"的模态循环(WM_EXITSIZEMOVE)。
    ///
    /// 播放器覆写它来落盘窗口大小/位置记忆: 这是窗口停在最终位置、最可靠的时刻
    /// (拖动过程中每一帧都在变, 关窗时才采又可能被系统动画污染)。
    /// 默认空实现: 其它窗口没有这个需求, 不应该因为基类加钩子而改变行为。
    /// </summary>
    protected virtual void OnModalMoveResizeEnded() { }

    /// <summary>
    /// 窗口状态**即将**变化(最大化/还原/最小化), 在 WPF 发 SizeChanged 之前调用。
    /// 播放器覆写它进入几何稳定期 —— 原因见 <see cref="IWindowStateTransitionAware"/>。
    /// </summary>
    protected virtual void OnWindowStateTransitionStarting() { }

    /// <summary>供 WindowButtons 这类"只知道 Window"的控件在改状态前调用。</summary>
    void IWindowStateTransitionAware.OnWindowStateTransitionStarting() => OnWindowStateTransitionStarting();

    /// <summary>
    /// DIP → 物理像素。**NaN / 无穷大 / 非正数一律返回 0**，即"这一侧没设限制"。
    ///
    /// 为什么必须显式挡无穷大：`Window.MaxWidth` / `MaxHeight` 的默认值是
    /// `double.PositiveInfinity`，不是 NaN。若只写 `> 0 && !IsNaN(...)`，无穷大能通过守卫，
    /// `(int)Math.Ceiling(∞ * 1.25)` 会溢出成 `int.MinValue` 并写进 `ptMaxTrackSize`，
    /// 后果不是"限制失效"，而是窗口被永久钉死在 `ptMinTrackSize` 上：
    /// 拖动边缘一动就回弹到最小尺寸，点最大化只挪到屏幕左上角 (0,0)，还原也回不到原尺寸。
    /// </summary>
    private static int ToPhysicalPixels(double dip, double scale)
    {
        if (double.IsNaN(dip) || double.IsInfinity(dip) || dip <= 0) return 0;
        var px = dip * scale;
        if (px >= int.MaxValue) return int.MaxValue;
        return (int)Math.Ceiling(px);
    }

    /// <summary>
    /// ptMaxPosition 是**相对显示器左上角**的偏移, 所以多显示器下要减掉 rcMonitor 的原点 ——
    /// 直接塞工作区的绝对坐标会把窗口甩到主屏上(副屏最大化时最明显)。
    /// 全屏那条路要的是整屏, 偏移正好是 0, 但这里仍按同一套公式写, 免得两条路各算一遍。
    ///
    /// 必须是**实例方法**: 下面要读窗口自己的 MinWidth/MinHeight/MaxWidth/MaxHeight 与 DPI。
    ///
    /// 正常最大化请求 = 工作区本身, 但实测: 请求**等于**工作区时, Windows 会把最终窗口外框四边各撑大一条
    /// 不可见缩放边框(100% 8px = 4+4 / 125% 约 9px / 200% 13px = 5+8)。主屏是多屏布局里的中间一块
    /// (左右或上下贴着别的显示器)时, 被撑出去的 13px 就落到邻屏上 —— 窗口跨两块显示器后, WPF 会把
    /// 整窗渲染切到窗口所到之处的适配器: 混合显卡机型上主屏独显、副屏核显 ⇒ 首页信息流从 ~100fps 掉到
    /// ~55-65fps(实测 Intel 3D 引擎 69.7%, 跨屏 GPU 采样; DropShadowEffect 再把每帧耗时放大)。
    /// 只要请求比工作区小哪怕 1px, 系统就按字面摆放、不再补边框, 且 IsZoomed 仍为 true —— 系统动画 /
    /// Snap / 还原 / 任务栏行为一概不变(100% 与 200% 缩放均实测: 现状 (−8,−8)-(3848,2120) /
    /// (−13,−13)-(3853,2077) → 少 1px 后 (0,0)-(3839,2111) / (0,0)-(3839,2063))。
    ///
    /// 自适应的前提(见 MaxSizeEdgeGuard): 只有"工作区边界上真的贴着另一块显示器"才把对应方向少给 1px;
    /// 单屏或邻屏之间有缝时保持原样请求工作区, 走完全原生的最大化 —— 不给单屏用户引入任何 1px 差异。
    /// 且只对 WindowChrome 无边框窗口生效(标准系统标题栏窗口不参与, 否则可见窗口反而内缩, 见分支内注释)。
    /// 看几何不看适配器型号(DeviceString 随系统语言变化, 太脆弱; 同适配器多屏时少 1px 也无害)。
    ///
    /// 同理覆盖"播放器全屏 + 任务栏自动隐藏"的边界: 此时 work == monitor, coverTaskbar 请求的整屏尺寸
    /// 恰好等于工作区, 也会被撑大 → 同一守卫兜住(有任务栏时 work != monitor, 请求 ≠ 工作区, 系统按字面
    /// 执行, 窗口正好是整块显示器, 不受影响)。
    ///
    /// 单位陷阱: WM_GETMINMAXINFO 全是物理像素; 这里只在像素上 ±1, 200% 缩放 ≈ 0.5 DIP、100% = 1px, 不可感。
    /// </summary>
    private void ApplyWorkingAreaLimit(IntPtr hwnd, IntPtr lParam, bool coverTaskbar)
    {
        try
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return;

            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return;

            var target = coverTaskbar ? info.Monitor : info.Work;
            var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);

            // issue #65: 自动隐藏任务栏时, 普通最大化会把客户区严丝合缝盖满整块显示器;
            // Windows 据此判定"全屏"(SHQueryUserNotificationState = QUNS_BUSY), 会压制自动隐藏任务栏的
            // 贴边弹出 —— 表现就是"最大化后鼠标推到底边, 任务栏不出来"。
            // 对策: 让最大化矩形垂直方向留 1px(并下移一个缩放边框量抵消系统补的不可见边框),
            // 使外框底边停在显示器底边上方 1px, 打破全屏判定。ptMaxSize 就是最终外框尺寸, 宽高各减 1。
            // 依据 DTV issue #184: 1919x1079 时 SHQueryUserNotificationState 恢复正常。
            // 只对 WindowChrome 无边框窗口(主窗口/播放器)生效; 播放器真全屏(coverTaskbar=true)不走这条。
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            var autoHideTaskbar =
                !coverTaskbar && chrome != null && IsFullMonitor(info.Work, info.Monitor);
            // 自测钩子: 开发机任务栏默认不自动隐藏, 用它强制走这条分支核对几何。
            var forceGap = !coverTaskbar && chrome != null
                && Environment.GetEnvironmentVariable("BILIDESK_FORCE_TASKBAR_AUTOHIDE") == "1";

            if (autoHideTaskbar || forceGap)
            {
                var track = MaximizeTaskbarGap.Compute(
                    info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top);
                mmi.MaxPosition.X = 0;
                mmi.MaxPosition.Y = 0;
                mmi.MaxSize.X = track.SizeX;
                mmi.MaxSize.Y = track.SizeY;
            }
            else
            {
                var sizeX = target.Right - target.Left;
                var sizeY = target.Bottom - target.Top;

                // 防越界守卫: 请求尺寸 == 工作区时系统才会补隐形边框(见上方说明)。
                // 普通最大化 target 恒等于工作区; 播放器全屏 target=整块显示器, 只有 work==monitor
                // (任务栏自动隐藏)时才等于工作区。只有这种前提才需要判断邻屏。
                var requestEqualsWork = MaxSizeEdgeGuard.RequestEqualsWork(
                    target.Left, target.Top, target.Right, target.Bottom,
                    info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
                // 只对 WindowChrome 无边框窗口生效(与上面 autoHideTaskbar / forceGap 的 chrome != null 同口径):
                // 标准系统标题栏窗口(BrowserWindow / UpdatePromptWindow 等)的非客户区自己吸收隐形边框,
                // 若也减 1px, 系统按字面摆放外框 → 不可见边框落进屏幕, 可见窗口反而四周内缩、右/下漏桌面缝。
                // 该判定是纯函数(MaxSizeEdgeGuard.ShouldApplyGuard), 有单测; Win32 侧调用本身无法单测。
                if (MaxSizeEdgeGuard.ShouldApplyGuard(requestEqualsWork, chrome != null))
                {
                    // 系统"请求==工作区"时会补出去的边框像素, 按目标显示器 DPI 量: 100% 4+4=8, 200% 5+8=13
                    var overflow = MaximizeOverflowPixels(monitor);
                    var guard = MaxSizeEdgeGuard.Compute(
                        info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom,
                        overflow,
                        GetOtherMonitorBounds(monitor));
                    if (guard.Width) sizeX = Math.Max(1, sizeX - 1);
                    if (guard.Height) sizeY = Math.Max(1, sizeY - 1);
                }

                mmi.MaxPosition.X = target.Left - info.Monitor.Left;
                mmi.MaxPosition.Y = target.Top - info.Monitor.Top;
                mmi.MaxSize.X = sizeX;
                mmi.MaxSize.Y = sizeY;
            }

            // 必须自己把 ptMinTrackSize 填上 —— 否则全工程所有窗口的 MinWidth/MinHeight 都形同虚设。
            // WPF 是靠自己的窗口过程在这个消息里按 MinWidth/MinHeight 填这两个字段的,
            // 而 AddHook 挂的钩子跑在窗口过程之前, 我们又设了 `handled = true` —— WPF 那一步就不会执行,
            // 结果 MinTrackSize 是 0×0, 主窗口能被拖到三百多像素宽(首页卡片被裁成一团)。
            // 单位陷阱: WM_GETMINMAXINFO 用物理像素, MinWidth/MinHeight 是 DIP ⇒ 必须乘 DPI。
            // 只填 MinTrackSize / (有 MaxWidth 时才填) MaxTrackSize: 不填的字段保持系统预填的默认值。
            // 下限还要夹进**最终的最大化尺寸**: 屏幕比 MinWidth 还小时(1024 宽的屏 + 主窗口 MinWidth=1060),
            // 下限必须让位, 否则窗口既放不下也缩不动; 防越界守卫把 MaxSize 压到 工作区−1 后, 夹取目标
            // 必须是 mmi.MaxSize 而不是 target 尺寸, 否则还会出现 MinTrackSize > MaxSize 的边界。
            // 单位换算这一步有个必须挡住无穷大的坑, 见 ToPhysicalPixels。
            var dpi = VisualTreeHelper.GetDpi(this);

            var minW = ToPhysicalPixels(MinWidth, dpi.DpiScaleX);
            var minH = ToPhysicalPixels(MinHeight, dpi.DpiScaleY);
            if (minW > 0) mmi.MinTrackSize.X = Math.Min(minW, mmi.MaxSize.X);
            if (minH > 0) mmi.MinTrackSize.Y = Math.Min(minH, mmi.MaxSize.Y);

            var maxW = ToPhysicalPixels(MaxWidth, dpi.DpiScaleX);
            var maxH = ToPhysicalPixels(MaxHeight, dpi.DpiScaleY);
            if (maxW > 0) mmi.MaxTrackSize.X = Math.Min(maxW, mmi.MaxSize.X);
            if (maxH > 0) mmi.MaxTrackSize.Y = Math.Min(maxH, mmi.MaxSize.Y);

            Marshal.StructureToPtr(mmi, lParam, true);
        }
        catch
        {
            // 修不了就交给系统按默认来(顶多最大化盖住任务栏), 绝不能因此抛异常
        }
    }
}
