using System;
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
        // ★ 全局界面字体的唯一入口(2026-11-14 起可自定义, 见 Helpers.UiFont):
        //   所有窗口都继承本类, 构造时读当前生效值; 运行中换字体由 UiFont.Changed 通知重设。
        //   图标字体不受影响 —— 它们是元素上的局部值, 优先级高于这里的继承值
        //   (Styles.xaml 隐式 TextBlock 样式那段长注释说的就是这件事)。
        FontFamily = UiFont.Current;
        // ★ 字号/行距令牌字典必须**在第一个窗口渲染之前**挂好(2026-12-05)。
        //   正常启动时 SettingsStore.Load 已经建过了(那里按配置落定倍率), 这里是兜底:
        //   探针/测试宿主只 new App() 拿资源、**不跑**完整启动流程, 没有 Load。
        //   少了它, 那些宿主里所有 {DynamicResource Fs12} 会静默回落属性默认值(12),
        //   看起来"字号设置不起作用"。方法本身幂等, 重复调无副作用。
        UiTextScale.EnsureInitialized();
        // ★ 窗口的基准字号也要跟着缩放(2026-12-05)。全项目有 322 个 TextBlock
        //   **没写 FontSize**(靠继承), 它们吃的是窗口这一层的值 —— 只改令牌不管这里,
        //   那批文字会原地不动, 表现是"设置页标题变大了、列表文字没变"。
        //   与上面 FontFamily 同一套路: 所有窗口继承本类, 一处设置全覆盖。
        //   ★ 用 DynamicResource 而不是 UiTextScale 的静态值: 用户改档时字典一变,
        //     窗口这一层自动重新解析, 不需要再写一遍"通知所有窗口"。
        SetResourceReference(FontSizeProperty, UiTextScale.BaseKey);
        SourceInitialized += OnSourceInitialized;
        // ★ 任务栏自动隐藏/换显示器等让"工作区"变化时, 最大化窗口会被系统重新摆放,
        //   但 WindowState 不变(不会触发 StateChanged) —— 尺寸一变就按新几何补一次内缩。
        SizeChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized) SyncMaximizedContentInset();
        };
        // ★ 软件缩放(2026-10-06): 内容一就绪就登记进 UiScale。
        //   用 Loaded 而不是 SourceInitialized —— 那时 Content 才真正挂上可视树,
        //   拿到的根元素才是最终会被渲染的那一个。
        //   ★ 具体缩哪棵子树由 ScaleRoot 决定(播放器只缩右侧信息栏, 见该属性的说明)。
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
    /// ★ 默认是**整窗内容**(Content)。
    /// ★★★ 播放器覆写成**只返回右侧信息栏**(见 PlayerWindow.ScaleRoot 的实测说明):
    ///   那个窗口的 LibVLC 把控制栏/弹幕层搬进了**一棵独立浮层可视树**, 而它用的 LibVLCSharp.WPF
    ///   3.8.0 不会跟着祖先缩放一起放大那层 ⇒ 整窗缩会让控制栏与视频区错开。
    ///   只缩信息栏(简介/操作栏/评论区/合集面板都在它里面)既满足"放大右栏"的需求, 又完全不碰视频。
    /// </summary>
    protected virtual FrameworkElement? ScaleRoot => Content as FrameworkElement;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 初始尺寸先夹进**当前鼠标所在显示器**的工作区, 再交给 WindowStartupLocation 居中。
        // ★ 为什么必须做(2026-11-03 修 issue #31): 主窗口/播放器默认 1280 宽, 竖屏副屏
        //   1080×1920@125% 只有 864 DIP 可用宽度 —— 不夹的话窗口一出现右边就少一截,
        //   右上角按钮直接跑到屏幕外, 用户连"铺满窗口/关闭"都点不到。
        // ★ 只改尺寸、不改 Left/Top: 定位仍由各窗口自己的 WindowStartupLocation 决定,
        //   避免与 CenterScreen/CenterOwner 抢。
        ClampInitialSizeToWorkArea();

        try
        {
            DwmInterop.SetRoundCorners(this);
            // 云母/亚克力的最终状态由 ApplyChrome 统一决定(两者都走 DWMWA_SYSTEMBACKDROP_TYPE,
            // 必须一个入口说了算, 否则"开亚克力又被 DisableMica 关掉"这类互相打架必现)
            // ★★★ 把 WS_CAPTION 补回来, 否则 DWM **不会播**最小化/最大化/还原的窗口过渡动画。
            //   本工程所有窗口都是 WindowStyle=None 的自绘标题栏, 这个样式位被摘掉了 ——
            //   这正是"最小化没动画、全屏硬切"的真根因(与本类那层已删的自绘动画无关)。
            //   实测数据见 DwmInterop.RestoreCaptionForDwmAnimation 的说明。
            //   ★ 时机必须在这里(句柄刚建好、还没 Show): 放到 Show 之后会被当成运行时改样式。
            DwmInterop.RestoreCaptionForDwmAnimation(this);
        }
        catch
        {
            // 忽略
        }

        // 无边框窗口要靠 WM_GETMINMAXINFO 把最大化限制在"工作区"里。
        // 挂不上也不致命 —— 只是最大化会盖住任务栏。
        // ★ 这个钩子必须是**实例方法**: 播放器全屏时要临时把最大化改成"整块显示器"
        //   (盖住任务栏), 静态方法读不到那个开关。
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

            // ★ 亚克力(实验性)与"禁用云母"共用 DWMWA_SYSTEMBACKDROP_TYPE, 所以必须在这里**一次决定**:
            //   开亚克力时不去禁云母(会被覆盖), 关亚克力时按老规矩禁掉 Mica。
            //   两处各写一遍必然出现"开了亚克力又被下一句关掉"。
            // ★★★ 亚克力只对**自绘边框窗口**生效(2026-10-05 修"浅色亚克力下收藏界面发黑"):
            //   SetAcrylicBackdrop 对没有 WindowChrome 的**系统标准窗口**会返回 false ——
            //   那种窗口要把客户区当普通内容画, 不能扩展玻璃(否则整个内容区被 DWM 当非客户区压黑)。
            //   ★ 所以必须**先看返回值再决定窗口底色**: 只有亚克力真的启用了, 才能把窗口背景设成透明
            //     (透明是靠底下的 DWM 合成层兜住的); 失败时一旦也设透明, 客户区就没有任何底色 —— 直接黑。
            //
            // ★★★ 三种材质各自的窗口底色策略**必须分开**(2026-11-12 两次返工才理清):
            //   ① 亚克力  = **半透明**: 窗口底色必须透明, 否则材质被盖住(等于没开)
            //   ② 云母/Alt = **不透明**(只采样一次壁纸, 从不透出后面的窗口): 窗口底色要**实色**,
            //      否则 DWM 那块灰透出来、再叠上半透明的 AppBackgroundBrush(#B3F3F3F3),
            //      页面就成了"30% 云母灰 + 70% 主题色"—— 用户看到的"有些地方发灰"。
            //   ③ 无材质  = 实色底
            //
            // ★★ 这里踩过一个**回归**(2026-11-12 用户报"云母材质失效"):
            //   我第一版修"发灰"时, 让云母和"无材质"一起走 else 分支 ——
            //   而那条分支里有 `DisableMica(this)`, **等于亲手把云母关掉了**。
            //   ⇒ 云母必须**单独一个分支**: 照常申请材质, 且窗口底色与亚克力一样要透明
            //     (理由见下面那段 —— 我中间试过给云母实色底, 那是把材质整个盖住, 必然失效)。
            var material = Svc.Settings.AcrylicMaterial;
            // ★★★ 2026-11-16: 播放器等窗口在 resize 期间可以临时停用材质(见 SetBackdropSuspended)。
            //   那种状态下按"无材质"走: 玻璃区与 backdrop 都必须收掉, 窗口落回普通不透明实色底。
            // ★★★ 2026-12-16: 再叠一条**永久**停用(见 AllowBackdropMaterial) —— 播放器覆写成 false,
            //   那个窗口从此一律按"无材质"走实色底(用户报"打开特殊材质后播放器背景页有概率是特殊材质")。
            //   两条理由合并成一个判据, 下面只用这一个变量: 否则很容易出现"某个分支忘了它、
            //   材质又被偷偷挂回去"的老问题(以前 _backdropSuspended 就是漏在 DisableMica 那行)。
            var suppressBackdrop = _backdropSuspended || !AllowBackdropMaterial;
            var wantAcrylic = !suppressBackdrop &&
                              Svc.Settings.AcrylicBackground && material == BackdropMaterial.Acrylic;
            var wantMica = !suppressBackdrop &&
                           Svc.Settings.AcrylicBackground &&
                           material is BackdropMaterial.Mica or BackdropMaterial.MicaAlt;

            // ★★★ 两个材质分支都必须**取返回值** —— 返回值 = "这个窗口的材质到底有没有真的挂上"。
            //   ★ 2026-10-12 修"云母下投币窗/收藏夹选择窗背景透出壁纸"(用户截图):
            //     这里原先**只有亚克力分支取返回值, 云母分支把返回值丢了**,
            //     而下面 `_acrylicActive = acrylicOn || wantMica` 照旧为 true —— 于是:
            //       · 这两个窗口都是**系统标准窗口**(XAML 没写 WindowStyle/WindowChrome),
            //         SetAcrylicBackdrop 对它们在**下发材质之前**就 return false
            //         (DwmInterop.cs: 对标准窗口扩展客户区玻璃会把内容区压黑, 见那里的说明);
            //       · ⇒ 材质**一个像素都没下上**, 窗口底却被设成 alpha=0 全透明;
            //       · ⇒ 页面层只有 70% 不透明的 AppBackgroundBrush, 剩下 30% **没有任何东西兜底**,
            //         直接透出桌面壁纸/后面的窗口 —— 就是截图里那层"灰蒙蒙"。
            //     ★ 为什么只在云母下看出来: 亚克力分支取了返回值 ⇒ 已回落到实色底(2026-10-05
            //       修"浅色亚克力下收藏界面发黑"时补上的), 云母分支漏了同一步。
            //   ★ 判据必须是**返回值**而不是 `wantMica`/`wantAcrylic`: 那两个只表示"用户想要什么",
            //     与"本窗口给不给得起"是两件事。取返回值才能让下面老老实实回落到实色底。
            var materialOn = false;
            if (suppressBackdrop)
            {
                // ★★★ 2026-11-16: 停用材质(resize 期间), 2026-12-16 起也覆盖"本窗口不要材质"。
                //   **必须走 SetAcrylicBackdrop(None)**: 它会把 GlassFrameThickness 从 -1 还原成
                //   (0,0,0,1), 并把 DWMWA_SYSTEMBACKDROP_TYPE 设回 None。只调 DisableMica 会把
                //   "材质类型"关掉, 但玻璃区仍在 —— 窗口仍然是个玻璃窗口, HwndHost 照样闪。
                DwmInterop.SetAcrylicBackdrop(this, BackdropMaterial.None);
            }
            else if (wantAcrylic)
                materialOn = DwmInterop.SetAcrylicBackdrop(this, material);
            else if (wantMica)
                // ★ 云母: 照样把材质下发给 DWM —— **这一步就是"启用云母"**。
                //   这里**绝不能**调 DisableMica, 那样等于把刚要开的云母又关掉。
                materialOn = DwmInterop.SetAcrylicBackdrop(this, material);

            // ★ 这里存的是"材质是否**真的**挂上了"(不只是用户想要): 后面靠它决定窗口底透明还是实色。
            //   注意它同时覆盖亚克力与云母 —— 两者都用窗口底透明, 所以失焦时都要改实色底
            //   (否则 DWM 会把材质回落成灰)。
            _acrylicActive = materialOn;

            // ★★★ 云母的窗口底色**也必须透明**(2026-11-12 用户报"云母依然没有生效"):
            //   DWM 的材质画在窗口内容**之下**, 窗口 Background 一旦不透明就把它完全盖住 ——
            //   材质"设上了"却一个像素都看不见, 表现就是"选了云母但毫无变化"。
            //   ★ 这与我上一版"给云母实色底"恰好相反: 那一版把材质整个盖住了, 所以必然失效。
            //     正确做法是 窗口底透明 + 页面层(70% 的 AppBackgroundBrush)把云母压成柔和的底,
            //     那 30% 的透明正好露出云母采样到的壁纸。
            //   ★ 与亚克力的差别只在**页面层**: 亚克力下页面底要压得很透(让磨砂质感透上来),
            //     云母下页面底保持 70% 就够 —— 既露出云母, 又不至于让 DWM 的灰压过主题色。
            //   ★ "发灰"那个老问题**不是**靠窗口底不透明解决的: 真正要防的是**失焦**时 DWM
            //     自己把材质回落成灰, 那由 UpdateAcrylicWindowBase 按激活态处理, 与这里无关。
            // ★ 这一段现在**只对"材质真的挂上了"的窗口**成立(见上面 materialOn):
            //   系统标准窗口(投币/收藏夹选择/登录/浏览器/更新提示)拿不到材质,
            //   于是走到下面的 else 分支拿实色底, 绝不再出现"没材质却全透明"。
            if (_acrylicActive)
            {
                // 窗口底透明, 让 DWM 的合成层露出来, 页面那层再叠上去。
                // ★ 失焦时不能还透明 —— 理由见 UpdateAcrylicWindowBase。
                // ★ 窗口还**没显示**时按"激活"处理: ApplyChrome 跑在 SourceInitialized(Show 之前),
                //   那一刻 IsActive 还是 false, 照它给底色会让"刚打开就被自己涂成实色",
                //   等 OnActivated 再变回透明 —— 观感是窗口亮起来时闪一下实色底。
                // ★ 这里**不做淡入**(animate: false): 它是主题/开关变化与启动路径, 要即时到位。
                UpdateAcrylicWindowBase(IsVisible ? IsActive : true, animate: false);
            }
            else
            {
                // 没开材质(无材质 / 亚克力没开 / 该窗口不支持材质): 一律回落普通实色背景。
                // ★ 这里才轮到 DisableMica: 材质的选择在函数开头已经统一决定了,
                //     只在"确实要关"时禁 —— 否则会把刚开的云母一起禁掉(2026-11-12 的那个回归)。
                //   ★ resize 临时停用材质时也要禁(此时 _backdropSuspended=true, 上面已走 None 分支)。
                if (!Svc.Settings.AcrylicBackground || suppressBackdrop)
                    DwmInterop.DisableMica(this);
                // ★★ 与 SetAcrylicBackdrop 里那次 HideNonClientDecorations **必须成对**(2026-10-17):
                //   材质开启时我们让 DWM 不画 caption 底与 1px 边框; 关掉材质后客户区不再是玻璃区,
                //   若不还原, 那条 caption 会以 DWM 的**默认浅灰**重新出现 —— 深色主题下就是
                //   窗口顶端一道白边, 比原来的问题更显眼。
                DwmInterop.RestoreNonClientDecorations(this);
                // ★ 必须先卸掉动画载体: 否则那个笔刷上还挂着 ColorAnimation,
                //   会在后台继续按旧目标改色(表现是主题切换后底色又自己跳一下)。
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
    /// ★ 名字里的"acrylic"是历史遗留(那时候只有亚克力一种材质); 现在它同时覆盖**云母**。
    /// ★ 判据是"返回值"而不是"用户想要哪种材质" —— 系统标准窗口(无 WindowChrome)
    ///   拿不到材质, 必须在这里如实为 false, 否则窗口底会被设成全透明、整窗透出桌面
    ///   (见 ApplyChrome 里 2026-10-12 那段说明)。
    /// </summary>
    private bool _acrylicActive;

    /// <summary>
    /// 是否处于「临时停用背景材质」状态(播放器 resize 期间用)。
    ///
    /// ★★★ 为什么需要它(2026-11-16, 用户报"云母/亚克力下改窗口大小画面依然闪"):
    ///   窗口一旦开了材质, <c>GlassFrameThickness</c> 就是 -1(整个客户区都是 DWM 玻璃区)。
    ///   播放器里还有一个 <c>HwndHost</c>(LibVLC 的 video output), 它和 DWM 的玻璃/backdrop
    ///   在尺寸连续变化时会互相抢帧 —— 表现就是视频画面/黑边在拖动窗口边缘时闪。
    ///   这是 WPF WindowChrome + HwndHost 的已知问题(见 dotnet/wpf#1176 / SO 6500336),
    ///   在普通材质(不透明窗口)下不会出现, 所以只能**在 resize 期间把材质临时收掉**。
    ///   ★ 只停材质、不盖黑布: 窗口落回普通不透明实色底, 视频照常可见; 尺寸稳定后
    ///     (见 PlayerWindow 的恢复定时器)再原样挂回去。
    /// </summary>
    private bool _backdropSuspended;

    /// <summary>
    /// 本窗口当前是否处于「resize 期间临时停用材质」状态。
    /// 子类据此决定要不要续期/恢复(见 PlayerWindow 的 resize 处理)。
    /// </summary>
    protected bool BackdropSuspended => _backdropSuspended;

    /// <summary>
    /// 本窗口**当前真的挂着**背景材质(云母/亚克力)。
    /// ★ 与 <see cref="BackdropSuspended"/> 不同: 这个看的是"实际挂上没有", 供子类在
    ///   resize 开始时判断"有没有必要停"。材质本来就没开时不要做任何事。
    /// </summary>
    protected bool IsBackdropMaterialActive => _acrylicActive;

    /// <summary>
    /// 本窗口**是否允许**挂背景材质(云母/亚克力)。默认允许; 覆写成 false 的窗口永远按
    /// "无材质"走 —— 不申请材质, 窗口底色一律实色。
    ///
    /// ★★★ 播放器覆写成 false(2026-12-16, 用户报"打开特殊材质时播放器背景页有概率是特殊材质"):
    ///   播放器里装着 libvlc 的视频 <c>HwndHost</c>, 而材质开启时 <c>GlassFrameThickness = -1</c>
    ///   把**整个客户区**变成 DWM 玻璃区 —— 玻璃区 + HwndHost 是 WPF 的已知随机闪烁/穿透组合
    ///   (dotnet/wpf#1176, 见 <see cref="SetBackdropSuspended"/> 的说明)。原来只在 resize 期间
    ///   临时停材质, 但"刚打开就露出材质"发生在 resize 之外(窗口首帧/二次定位/恢复最大化),
    ///   那套闸门收不住 ⇒ 播放器干脆永久不要材质。
    ///   ★ 与 <see cref="SetBackdropSuspended"/> 的区别: 那个是**临时**(尺寸稳定后恢复),
    ///     这个是**能力性**的 —— 与用户设置无关, 盖过设置。
    /// </summary>
    protected virtual bool AllowBackdropMaterial => true;

    /// <summary>
    /// 临时停用/恢复背景材质。**只应由播放器在 resize 期间调用**。
    ///
    /// ★ 停用时 <see cref="ApplyChrome"/> 会走"无材质"分支:
    ///   <c>SetAcrylicBackdrop(None)</c> 把 GlassFrameThickness 从 -1 还原成 (0,0,0,1)、
    ///   backdrop 设回 None, 再把窗口底色落回不透明实色 —— 窗口变成一个普通的不透明窗口。
    ///   **不能只调 DisableMica**: 那只关材质类型, 玻璃区还在, HwndHost 照样会闪。
    /// ★ 恢复时照常走 <see cref="ApplyChrome"/>, 材质/透明底/GlassFrameThickness 一起回来。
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
    /// ★ 为什么要单独持有它、而不是每次赋 <c>Brushes.Transparent</c>/资源笔刷:
    ///   要淡入就得**改 Color** —— 而 <c>Brushes.Transparent</c> 与色板里的笔刷都是**冻结**的,
    ///   冻结对象挂不了动画(BeginAnimation 会当场抛)。所以这里自己 new 一个可变的。
    /// </summary>
    private SolidColorBrush? _acrylicBaseBrush;

    /// <summary>底色淡入时长。150ms: 与设置页开关的 120ms 同量级, 够顺滑又不拖。</summary>
    private static readonly Duration AcrylicBaseFadeDuration = new(TimeSpan.FromMilliseconds(150));

    /// <summary>
    /// 亚克力窗口的"窗口底色"按**激活态**给。
    ///
    /// ★★★ 为什么需要它(2026-10-06, 用户第三次报"点别的窗口后变灰"的最终修法):
    ///   DWM 的 **Background Acrylic 材质在窗口失焦时会被自己替换成实色**, 这是**设计行为**,
    ///   不是 bug, 也没有任何 API 能阻止。微软文档原话([Acrylic material]):
    ///     "only background acrylic will replace its translucency and texture with a solid color:
    ///      When an app window on desktop deactivates."
    ///   ⇒ 结论: **挡不住就接管** —— 失焦时我们自己给一块**主题实色底**,
    ///     从而"变灰"变成"看起来像刻意进入的背景态"。聚焦时照旧全透明, 毛玻璃质感不变。
    ///
    /// ★ 实测证据(.probes/bd-probe-acrylic-inactive, build 26200, 每变体 2 轮, redcheck 全红):
    ///     backdrop=3(亚克力)        聚焦/失焦**都**读回 3, 但画面都是灰(221,222,223)
    ///     backdrop=3 + HOSTBACKDROPBRUSH=1   与不加**完全一样** ⇒ 上一轮那个"缓解方案"是**空操作**
    ///     backdrop=2(云母)          同样回落(文档也写明了) ⇒ 换云母解决不了
    ///   ⇒ 所以这里不再去 DWM/DWMWA 上找开关(找不到), 只改我们自己的窗口底色。
    ///
    /// ★ 为什么换窗口底色就能盖住: DWM 的材质画在窗口内容**之下**,
    ///   窗口 Background 一旦不透明, 材质就被内容盖住 —— 用户看到的是我们的主题色, 不是 DWM 的灰。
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

            // ★ 只动 **Alpha**, RGB 始终是主题实色的 RGB —— 这样淡入是一次干净的"透明度过渡";
            //   若直接用 Transparent(0,0,0,0) 去插值, RGB 会一起从黑拉到主题色,
            //   中途会泛出一层灰黑(比"生硬切换"更难看)。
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
            // ★★★ 必须显式给 From, 且**不要**先 BeginAnimation(null):
            //   先清动画会让属性立刻回落到"建笔刷时那个基准色", 而不是停在屏幕上正在显示的色,
            //   于是"实色 → 透明"会变成生硬跳变(而不是淡出)。
            //   带 From/To 的新动画直接替换旧动画, 不依赖基准值 —— 这正是 WPF 的 snapshot-and-replace 用法。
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
    /// ★ 播放器**全屏**时必须是 true: 全屏画面之外的所有缝隙都要求是纯黑
    ///   (见 PlayerWindow.ApplyFullscreenLayout 里对 Background / RootGrid 的赋值),
    ///   而全屏途中窗口失焦(比如点到别的显示器)会被失焦逻辑改成主题色 ⇒ 缝隙一片浅色。
    /// </summary>
    protected bool SuppressAcrylicActivationSwap { get; set; }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // animate: true —— 焦点变化走 150ms 淡入(用户要求的"更平滑")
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
    /// ★★★ 为什么需要它(2026-11-14, 用户报"全屏后窗口边缘显示少了一点点"):
    ///   Windows 最大化时会把窗口矩形撑成"工作区 + 每边一条不可见缩放边框" ——
    ///   本机 1920x1080@125% 实测 工作区 (0,0)-(1920,1020), 最大化窗口 (-9,-9)-(1929,1029)。
    ///   普通窗口的客户区仍是工作区(边框由非客户区吃掉); 但本工程是
    ///   WindowStyle=None + WindowChrome, WM_NCCALCSIZE 把非客户区压成 0 ⇒ 客户区 = 整个
    ///   窗口矩形 ⇒ 根内容比工作区每边大 7.2 DIP(9px / 1.25), 最外圈正好落在屏幕外:
    ///   表现就是四边各少一条。
    ///   ★ 播放器全屏例外: 它在最大化前摘掉了 WS_CAPTION(见 SuppressCaptionForFullscreen),
    ///     系统会把它精确摆到整块显示器上(实测窗口矩形 = 显示器矩形) ⇒ 这里算出来是 0。
    ///     这条通路仍然保留, 用来兜住"全屏却仍被补边框"的系统版本/显示配置差异。
    ///
    /// ★ 为什么不去改窗口几何: 实测三条路都走不通 ——
    ///   · 改 WM_GETMINMAXINFO 的 ptMaxSize/ptMaxPosition: 系统仍会补边框;
    ///   · 最大化后 SetWindowPos: WPF 的 Window 会立刻把几何压回去(实测矩形不动);
    ///   · 拦 WM_NCCALCSIZE 缩小客户区: 内容尺寸能对上, 但客户区原点偏移,
    ///     会破坏 WindowChrome 对标题栏/命中测试的坐标假设。
    ///   ⇒ 只能保持窗口不动, 给**内容**补内缩。这样 WPF 的坐标仍从屏幕 (0,0) 开始,
    ///     WindowChrome 的命中测试也仍然自洽(内容偏移量与窗口偏移量一致)。
    ///
    /// ★ 目标区域: 常规最大化 = 工作区(不盖任务栏); 播放器全屏(MaximizeCoversTaskbar)
    ///   = 整块显示器。播放器**不需要单独调用**: 它的全屏路径会先置这个开关再
    ///   Normal → Maximized, 状态变化必然走到这里(它同时摘掉了 WS_CAPTION,
    ///   系统会把窗口精确摆到显示器上, 因此实际算出来是 0)。
    ///
    /// ★ 幂等: 值没变就不赋(避免每次 StateChanged 都白触发一次布局)。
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

        // ★ 只有 WindowChrome 窗口需要补偿: WindowChrome 在 WM_NCCALCSIZE 里把非客户区压成 0,
        //   客户区 = 整个窗口矩形, 多出来的那圈边框才会落到屏幕外。
        //   普通窗口(系统标题栏/边框)的客户区仍等于工作区, 补了反而会缩一圈 —— 必须挡掉。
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
    /// ★★★ 2026-10-02 按用户要求"不再自己绘制动画", 这里以前那套 WPF 自绘过渡
    ///   (整窗 Scale + 淡入 + 动画期间挂 `BitmapCache` 把整棵树栅格化成一张 GPU 纹理,
    ///   200ms, 见旧探针 `bd-probe-{twitch,cardtwitch}`)已**整体删除**。
    ///   同一批删除的还有它专用的一整套配套机制 —— 它们只服务于那层自绘动画:
    ///     · `SuppressStateTransition`(播放器全屏用来关掉它的开关);
    ///     · `CardWallPanel.ConvergeVisibleThenHold` / `ReleaseHold`(动画期间冻结卡片树的"保持"开关);
    ///     · `Cover.SuspendVisualUpdates` / `ResumeVisualUpdates`(动画期间封面只记账不上屏的闸门);
    ///     · `DwmInterop.DisableWindowTransitions`(播放器原来把**系统**动画关掉, 好让"秒切"干净)。
    ///   **别复活其中任何一个**: 只要还有一处自绘动画/纹理, 就会与系统动画叠成"两段动画"(观感是拖沓或抽动)。
    ///
    /// ★ 注意:`DwmInterop.DisableWindowTransitions` 的删除方向与上面相反 —— 播放器全屏以前是
    ///   "秒切"(主动关掉系统动画), 现在正是要靠系统动画, 所以那里已改为**不再关**。
    ///
    /// ★ 2026-11-09: 每次状态变化只登记"缩放中"(CardWall.IsResizing), 由卡片墙的宽度
    ///   SizeChanged 不断续期, 尺寸稳定 220ms 后再走 ResizeSettled 收尾。
    /// ★ 2026-12-19: 最大化/还原这类**非模态的一次性宽度跳变**改为在卡片墙 SizeChanged
    ///   当帧 ConvergeForResize(见 CardWallPanel.OnWallResized): 等 220ms 会让旧卡宽在新墙宽下
    ///   先排成 5 列(还原时先 3 列)再跳回 4 列 —— 用户报的"最大化/还原时先五列又迅速四列"。
    ///   模态拖动(WM_ENTERSIZEMOVE)不受影响, 仍等 settle。
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        // ★ 必须先补内容内缩, 再让卡片墙按"缩小后的真实宽度"重排:
        //   最大化窗口本身比工作区每边大一圈(见 SyncMaximizedContentInset),
        //   不补的话最外圈内容落在屏幕外, 正是"全屏后窗口边缘少了一点点"。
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
    /// ★ 改这个值之后**必须**让窗口重新走一次最大化(先 Normal 再 Maximized):
    ///   WM_GETMINMAXINFO 只在窗口开始最大化/移动/缩放时发一次, 窗口已经处于 Maximized 时
    ///   再改这个开关不会有任何效果 —— 这正是"全屏进不去/任务栏还在"的坑。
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
            // 用户开始/结束"拖着窗口边缘改大小"。★ **不要设 handled** —— 这两个消息还有别人要处理
            // (WindowChrome 与 WPF 自己的排版), 吃掉会让拖动行为出问题。
            // 广播出去是为了让卡片墙把重算**合流**: 拖动期间跟着每一帧重算整墙卡片,
            // 就是用户说的"拖边缘很卡"。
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
    /// ★ 播放器覆写它来临时停用背景材质: DWM 的玻璃区 + LibVLC 的 HwndHost 在连续
    ///   改尺寸时会互相抢帧(见 <see cref="SetBackdropSuspended"/>), 普通材质下没这个问题。
    ///   默认空实现: 其它窗口没有 HwndHost, 不需要为它们改变行为。
    /// </summary>
    protected virtual void OnModalResizeStarted() { }

    /// <summary>
    /// 用户刚结束一次"拖动窗口 / 拖边缘缩放"的模态循环(WM_EXITSIZEMOVE)。
    ///
    /// ★ 播放器覆写它来落盘窗口大小/位置记忆: 这是窗口停在最终位置、最可靠的时刻
    ///   (拖动过程中每一帧都在变, 关窗时才采又可能被系统动画污染)。
    /// ★ 默认空实现: 其它窗口没有这个需求, 不应该因为基类加钩子而改变行为。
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
    /// ★★ 为什么必须显式挡无穷大：`Window.MaxWidth` / `MaxHeight` 的**默认值是
    ///   `double.PositiveInfinity`，不是 NaN**。曾经这里只写了 `> 0 && !IsNaN(...)`，
    ///   两个守卫都被无穷大放行 ⇒ `(int)Math.Ceiling(∞ * 1.25)` 溢出成 **`int.MinValue`**
    ///   （一个巨大的负数）并写进 `ptMaxTrackSize`。后果不是"限制失效"，而是
    ///   **窗口被永久钉死在 `ptMinTrackSize` 上**（2026-09-30 实测）：
    ///     ① 拖动边缘没有任何反应，一动就回弹到最小尺寸；
    ///     ② 点最大化只把窗口挪到屏幕左上角 (0,0)、尺寸仍是最小尺寸，看起来像"全屏失效"；
    ///     ③ 还原也回不到原尺寸（RestoreBounds 已经不可信了）。
    ///   离线复现方式见 `%TEMP%\bd-probe-refactor --win`：同一个窗口类、只切换"有没有钩子"，
    ///   对照组的最大化是 1936×1096（正常），被测组是 1325×825（＝最小尺寸）。
    /// </summary>
    private static int ToPhysicalPixels(double dip, double scale)
    {
        if (double.IsNaN(dip) || double.IsInfinity(dip) || dip <= 0) return 0;
        var px = dip * scale;
        if (px >= int.MaxValue) return int.MaxValue;
        return (int)Math.Ceiling(px);
    }

    /// <summary>
    /// 把最大化的位置与尺寸改成**工作区**(而不是整屏); <paramref name="coverTaskbar"/> 为 true 时
    /// 反过来改成**整块显示器**(播放器全屏用)。
    ///
    /// ptMaxPosition 是**相对显示器左上角**的偏移, 所以多显示器下要减掉 rcMonitor 的原点 ——
    /// 直接塞工作区的绝对坐标会把窗口甩到主屏上(副屏最大化时最明显)。
    /// 全屏那条路要的是整屏, 偏移正好是 0, 但这里仍按同一套公式写, 免得两条路各算一遍。
    ///
    /// 必须是**实例方法**: 下面要读窗口自己的 MinWidth/MinHeight/MaxWidth/MaxHeight 与 DPI。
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

            // ★★★ issue #65(2026-12-06): 自动隐藏任务栏时, 普通最大化会把客户区严丝合缝盖满
            //   整块显示器; Windows 据此判定"全屏"(SHQueryUserNotificationState = QUNS_BUSY),
            //   会**压制**自动隐藏任务栏的贴边弹出 —— 表现就是"最大化后鼠标推到底边, 任务栏不出来"。
            //   对策: 让最大化矩形在垂直方向留 1px(并下移一个"缩放边框"量, 抵消系统给最大化窗口
            //   每边补的那圈不可见边框), 使外框底边停在显示器底边上方 1px, 打破全屏判定。
            //   ★ 只对 WindowChrome 无边框窗口(主窗口/播放器)生效; 播放器真全屏(coverTaskbar=true)
            //     仍要盖住任务栏, 不走这条。
            //   ★ ptMaxSize 就是最终外框尺寸(2026-12-06 探针 maxgaprobe 实测, 系统不会再补边框),
            //     所以宽高各减 1 即可; 位置贴 (0,0), 外框就是 (0,0)-(显示器宽-1, 显示器高-1)。
            //   ★ 依据 DTV issue #184 的真机数据: 1919x1079 时 SHQueryUserNotificationState 恢复正常。
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            var autoHideTaskbar =
                !coverTaskbar && chrome != null && IsFullMonitor(info.Work, info.Monitor);
            // 探针/自测钩子: 开发机任务栏默认不自动隐藏, 用它强制走这条分支核对几何。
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
                mmi.MaxPosition.X = target.Left - info.Monitor.Left;
                mmi.MaxPosition.Y = target.Top - info.Monitor.Top;
                mmi.MaxSize.X = target.Right - target.Left;
                mmi.MaxSize.Y = target.Bottom - target.Top;
            }

            // ★★ 必须自己把 ptMinTrackSize 填上 —— 否则**全工程所有窗口的 MinWidth/MinHeight 都形同虚设**。
            //
            // 为什么: **WPF 是靠它自己的窗口过程在这个消息里按 MinWidth/MinHeight 填这两个字段的**,
            // 而 AddHook 挂的钩子跑在窗口过程**之前**, 我们又设了 `handled = true` ——
            // WPF 那一步就再也不会执行。实测(2026-09-30 探针): MinWidth=1060 的窗口, 发真
            // WM_GETMINMAXINFO 读回来 MinTrackSize 是 **0×0**, 于是用户能把主窗口一路拖到 330 多像素宽
            // (首页卡片被裁成一团)。ptMaxSize(最大化尺寸)一直是好的, 因为那个字段本来就由我们自己写。
            //
            // 单位陷阱: WM_GETMINMAXINFO 用**物理像素**, MinWidth/MinHeight 是 DIP ⇒ 必须乘 DPI。
            // 只填 MinTrackSize / (有 MaxWidth 时才填) MaxTrackSize: 不填的字段保持系统预填的默认值,
            // 别去覆盖成 0。
            //
            // ★ 还要**夹进工作区**: 屏幕比 MinWidth 还小时(1024 宽的屏 + 主窗口 MinWidth=1060),
            //   下限必须让位, 否则窗口既放不下也缩不动 —— 那正是"缩小界面时内容被裁掉"的另一种表现。
            //   下限存在的意义是"别小到没法用", 不是"在大不了的地方硬撑"。
            // ★★ 单位换算这一步有个**必须挡住无穷大**的坑, 见 ToPhysicalPixels。
            var dpi = VisualTreeHelper.GetDpi(this);
            var workW = target.Right - target.Left;
            var workH = target.Bottom - target.Top;

            var minW = ToPhysicalPixels(MinWidth, dpi.DpiScaleX);
            var minH = ToPhysicalPixels(MinHeight, dpi.DpiScaleY);
            if (minW > 0) mmi.MinTrackSize.X = Math.Min(minW, workW);
            if (minH > 0) mmi.MinTrackSize.Y = Math.Min(minH, workH);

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
