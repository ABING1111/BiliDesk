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

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{

    public PlayerWindow() : this("") { }
    public PlayerWindow(string bvid)
    {
        // ★ 诊断标记(2026-12-05): 建一个播放器窗口要解析 393KB 的 XAML + 初始化原生库,
        //   是已知最慢的 UI 路径之一。冻结看门狗靠这个标记判断"卡在哪"
        //   (见 DiagnosticsState.BeginUiOperation)。
        //   ★ 必须包住整个构造 —— 只在某一段打标记会漏掉真正慢的那一段。
        using var _ctorScope = DiagnosticsState.BeginUiOperation("打开播放器窗口");

        InitializeComponent();
        // 评论正文里的「空降时间点」点击 → 跳到视频对应位置(见 PlayerWindow.Comments.cs)
        HookCommentTimestampJump();
        // ★ 软件缩放(issue #161): 信息栏列宽与窗口下限都要先按当前倍率落一次,
        //   而且必须在 ApplyRememberedPlayerWindowPlacement **之前** —— 否则 150% 缩放下
        //   XAML 的 MinWidth=840 会先把记忆尺寸夹在 840, 面板 600 + 视频 320 放不下,
        //   面板右侧会被窗口边缘切掉。OnLoaded 里的 ApplyInfoPanelState 会再同步一次。
        RightColumn.Width = new GridLength(InfoPanelColumnWidth);
        MinWidth = NormalWindowMinWidth;
        // 窗口大小/位置记忆(2026-11-03 新增大小, 2026-11-07 增加位置): 必须在 Show() 之前套用,
        // 否则会先按 XAML 的 1280×760 闪一下再跳成记忆尺寸。SizeChanged/LocationChanged 用来
        // 持续记录"最后一次常规状态"的几何(全屏/最大化/铺满期间不记), 关闭时统一落盘
        // (见 SavePlayerWindowPlacement)。
        ApplyRememberedPlayerWindowPlacement();
        // ★ 窗口实体化(HWND 建好、几何已落到窗口上)之后再兑现"上次是最大化"(2026-12-15)。
        //   构造期就设 Maximized 会让 WPF 把 RestoreBounds 记成整块工作区 —— 用户双击标题栏
        //   还原时窗口只是从"最大化"变成"同样大的窗口", 看起来毫无反应。详见
        //   OnPlayerSourceInitialized 与 ApplyRememberedMaximizedState 的说明。
        SourceInitialized += OnPlayerSourceInitialized;
        SizeChanged += OnPlayerSizeChanged;
        LocationChanged += OnPlayerLocationChanged;
        Closed += OnClosed;
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        // 松开 → 时结束"长按倍速"(见 OnPreviewKeyUp)
        PreviewKeyUp += OnPreviewKeyUp;
        // 切窗口时兜底结束所有"按住才成立"的加速态(见 OnPlayerDeactivated)
        Deactivated += OnPlayerDeactivated;
        // 鼠标侧键返回: 挂在窗口上, 也挂在视频区那层浮动覆盖窗口上(见 HookOverlayKeyboard)
        PreviewMouseDown += OnPreviewMouseDown;
        Svc.Toast.Shown += OnToast;
        Svc.Session.Changed += UpdateButtonState;
        // 评论表情墙: 选中表情 → 插到输入框光标处(见 OnCommentEmotePicked)
        if (CommentEmoteWall != null) CommentEmoteWall.EmotePicked += OnCommentEmotePicked;
        // 收藏夹列表是账号维度的: 换账号后同一 aid 的缓存也不能复用(见 InvalidateFavFolderCache)
        Svc.Session.Changed += InvalidateFavFolderCache;
        // ★ 软件缩放(issue #161)的订阅放在 OnLoaded(而不是这里): 基类 FluentWindow 是在
        //   SourceInitialized 里订阅同一事件的, 这里订阅会**先于**基类执行 —— 那时新的
        //   LayoutTransform 还没落到 InfoPanel 上, 列宽会按"新倍率 + 旧变换"先排一次。
        //   放到 Loaded(晚于基类的 Loaded 注册)才能保证"先放内容、再给地方"。

        // 这里**不再**关掉这个窗口的 DWM 过渡动画。
        // ★★★ 2026-10-02 按用户要求"全屏动画改用 Windows 系统自带的": 以前为了让"秒切"干净,
        //   在 SourceInitialized 里调 DwmInterop.DisableWindowTransitions 把系统那段窗口缩放动画
        //   关掉了 —— 那正是"全屏没有动画、硬切一下"的原因。现在反过来, 让 DWM 自己播这段过渡。
        //   ★ 别再把 DisableWindowTransitions 调回来: 它一开, 系统动画就被掐掉, 全屏又变成硬切。
        //   (主窗口的最大化/还原同理 —— 见 FluentWindow.OnStateChanged。)

        // 清晰度/弹幕区域/倍速弹层的定位目标**必须代码直连**: XAML 的 ElementName 绑定在
        // VideoView 的 ForegroundWindow 浮层里解析失败(内容被移进另一个可视树后名字
        // 查找断链), PlacementTarget 为空 → 弹层跑到了浮层左上角(真机截图实证)。
        // 同时右缘对齐: Placement=Top 默认左缘对齐, 这几个弹层在控制栏右段, 左对齐偏丑;
        // Opened 时量出宽度差做负偏移, 弹层右缘与按钮右缘平齐。
        QualityPopup.PlacementTarget = BtnQuality;
        DanmakuAreaPopup.PlacementTarget = BtnDanmakuArea;
        // 倍速弹层(2026-11-03 自定义倍速): 与清晰度弹层同款, 右缘对齐 SpeedBtn。
        SpeedPopup.PlacementTarget = SpeedBtn;
        // 字幕弹层(2026-11-15): 同款, 右缘对齐 BtnSubtitle。
        SubtitlePopup.PlacementTarget = BtnSubtitle;
        // 右缘对齐(弹层右缘 = 按钮右缘)。注意必须等弹层布局完成后再量宽:
        // Opened 那一刻 ActualWidth 还是 0, 偏移会算成正数把弹层推出窗口右缘(真机实证)。
        // Loaded 优先级在 Popup 自身布局跑完之后, 那时 ActualWidth 才可信。
        QualityPopup.Opened += (_, _) => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                RightAlignPopup(QualityPopup, BtnQuality)));
        DanmakuAreaPopup.Opened += (_, _) => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                RightAlignPopup(DanmakuAreaPopup, BtnDanmakuArea)));
        SubtitlePopup.Opened += (_, _) => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                RightAlignPopup(SubtitlePopup, BtnSubtitle)));
        // 章节弹层(2026-11-21): 入口在控制栏左段(时间旁边), 左缘对齐即可 —— 弹层宽 304,
        // 从那里往右铺不会出窗。打开时滚到当前章: 五小时的课程有几十章, 默认停在第一条
        // 上等于"打开就找不到自己在哪"。
        ChapterPopup.PlacementTarget = BtnChapters;
        ChapterPopup.Opened += (_, _) => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (ChapterList?.SelectedItem != null)
                    ChapterList.ScrollIntoView(ChapterList.SelectedItem);
            }));
        SpeedPopup.Opened += (_, _) => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                RightAlignPopup(SpeedPopup, SpeedBtn);
                // 当前倍速可能是列表底部的预设(如 3x/4x): 打开时滚到高亮项,
                // 否则用户看到的永远是列表顶部, 以为没选中。
                if (SpeedList.SelectedItem != null) SpeedList.ScrollIntoView(SpeedList.SelectedItem);
            }));
        // ★ 弹层「点一下展开, 再点一下收起」(2026-11-14): 四个入口统一登记。
        //   StaysOpen=False 的弹层在"再点入口按钮"那一下会被 WPF 先行自动收起,
        //   Click 到达时 IsOpen 恒为 false —— 旧写法(无条件置 true / 取反 IsOpen)一律展开,
        //   用户报的"点击一律是打开"就是它。两层防线的接线见 HookPopupToggle。
        HookPopupToggle(QualityPopup, BtnQuality);
        HookPopupToggle(DanmakuAreaPopup, BtnDanmakuArea);
        HookPopupToggle(SpeedPopup, SpeedBtn);
        HookPopupToggle(SubtitlePopup, BtnSubtitle);
        HookPopupToggle(PagesPopup, BtnPages);
        // 分P 弹层(2026-11-22): 位置改由代码摆, 锚在**不滚动**的 InfoContentHost 上。
        // ★ 不能再用 Placement=Bottom + PlacementTarget=BtnPages: 按钮在 InfoPanel 的
        //   ScrollViewer 里, 滚轮一滚按钮就移动, WPF 的 Popup 会跟着 PlacementTarget 重新定位 ——
        //   用户报的"分P 面板随滚轮一起向下移动"就是它。
        // ★ 锚点换成信息栏外层后, 打开时按按钮的当前屏幕坐标算一次偏移(见 PositionPagesPopupAtButton);
        //   同时页面一滚就收起弹层(见 OnInfoScrollChanged) —— 它不会跟着滚动走, 也不会
        //   悬在滚动后的无关内容上。顺带把弹层夹回窗口内(见该方法)。
        PagesPopup.PlacementTarget = InfoContentHost;
        PagesPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
        PagesPopup.Opened += (_, _) => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(PositionPagesPopupAtButton));
        HookPopupToggle(ChapterPopup, BtnChapters);
        // ★ 视频区手势判定仍直接用"是否开着"作判据(见 AnyPlayerPopupOpen), 不订阅 Closed:
        //   2026-10-13 第一版在这里订阅过 Closed 记时间窗, 实测证明 Closed 晚于视频区的
        //   Up(70ms), 时间窗一次都没生效过 —— 已删除。
        //   ★ 别与上面入口按钮的"再点收起"混为一谈: 那条路记收起时刻用的是 IsOpen 的
        //   依赖属性变更回调(与赋值同步触发, 不等 Closed 事件), 正是为了绕开这里记录的
        //   "Closed 迟到"坑 —— 两种机制各管各的判定, 互不依赖。
        // 主题无需在此订阅: FluentWindow 基类已监听 ThemeChanged 并重建窗体 chrome,
        // 播放器自身的 DynamicResource 会随之自动刷新。之前这里多订阅了一次且从不退订,
        // 导致每个关闭过的播放器窗口都无法被 GC 回收。
        // 弹幕设置(全局): 初始化运行时状态, 并订阅设置页的变更
        _danmakuOn = Svc.Settings.DanmakuEnabled;
        _danmakuColorful = Svc.Settings.DanmakuColorful;
        _danmakuAreaRatio = Svc.Settings.DanmakuAreaPercent / 100.0;
        Svc.Settings.DanmakuSettingsChanged += OnDanmakuSettingsChanged;
        // 界面字体(2026-11-14): 弹幕层在独立浮层可视树里, 不跟窗口字体继承走,
        // 换字体时要显式走一遍外观重算(见 OnUiFontChanged)。窗口本体由 FluentWindow 基类负责。
        Helpers.UiFont.Changed += OnUiFontChanged;
        // 字号/行距(2026-12-05): 窗口本体的 DynamicResource 会自动刷新, 但倍速 HUD 是
        // **代码算出来的数值**(见 ApplySpeedOsdRow —— 那里每次切档都整份覆盖 FontSize,
        // 用资源引用会被局部值永久压掉), 所以倍率变了要主动重刷一次。
        Svc.Settings.TextScaleChanged += OnTextScaleChanged;
        // 外观三项(不透明度/字号/速度)在此**首次**从设置里读出来。
        // 构造函数里字段还是编译期默认值(80% / 100% / 适中), 不走这一步的话,
        // 那些把旧值存进配置的用户(比如不透明度存的是 40%)开播放器会先按默认值起播,
        // 直到下一次改动才纠正 —— 表现为"设置里明明是 40%, 播放器却先亮一下再变暗"。
        ApplyDanmakuLook();
        UpdateDanmakuLookTexts();

        // 相关视频卡片点一下就换片(2026-10-12)。命令在 XAML 的 DataTemplate 里绑,
        // 所以必须是窗口的**属性**(DataContext 就是 this), RelativeSource 才找得到。
        PlayRelatedCommand = new Helpers.RelayCommand(PlayRelated);

        // 右栏操作栏单行/3×2 回退: 构造期先按当前字号摆一次, 之后由 OnTextScaleChanged 重算。
        ApplyActionBarLayout();
        // 展开铺满窗口时, 新布局的内容列限宽 720(含边距)居中; 右下 FAB 跟着内容列右边对齐。
        InfoPanel.SizeChanged += (_, _) => UpdateInfoChromeAlignment();

        // 跳过赞助片段: 开关/类别一变就重算(关掉要立刻停, 改类别要立刻生效)
        Svc.Settings.SponsorBlockChanged += OnSponsorSettingsChanged;
        // 字幕设置(2026-11-15): 字号/开关在设置页改了要立刻反映到播放中的窗口
        Svc.Settings.SubtitleSettingsChanged += OnSubtitleSettingsChanged;
        // 进度条色块是按像素摆的, 控件一改宽度就得重画(窗口缩放、切全屏、控制栏重排都会触发)。
        // 重画成本只有几个 Rectangle, 不必做节流。
        SponsorMarks.SizeChanged += (_, _) => RenderSponsorMarks();
        // 章节刻度是按像素摆的, 控件一改宽度就得重画(窗口缩放、切全屏、控制栏重排都会触发)。
        // 一章一个刻度, 成本可忽略, 不做节流。
        ChapterMarks.SizeChanged += (_, _) => RenderChapterMarks();
        // 控制栏收起时的底部进度线(2026-12-19): 同一套刻度/填充按整宽换算, 尺寸一变就得重排。
        MiniProgressLayer.SizeChanged += (_, _) => OnMiniProgressGeometryChanged();
        // 显示相关视频: 开关一变, 已打开的信息栏立即隐藏/重新加载(2026-11-14)
        Svc.Settings.RelatedVideosChanged += OnRelatedVideosSettingChanged;
        // 自动连播(2026-11-19): 开关一变, 已打开的播放器立刻收掉/补上连播队列
        Svc.Settings.AutoPlayNextChanged += OnAutoPlayNextSettingChanged;
        // 详情栏展开把手(2026-11-28): 开关一变, 已打开的播放器立刻显示/隐藏那条把手
        Svc.Settings.InfoExpandGripChanged += OnInfoExpandGripSettingChanged;
        // 播放器浮层配色(2026-12-13): 设置里切「跟随主题 / 深色 / 浅色」时,
        // XAML 里的 DynamicResource 会自己刷新, 但**代码取色**的那几处(播放/暂停图标、
        // 弹幕与字幕开关的灰态、章节刻度)必须显式重刷 —— 见 OnPlayerChromeChanged。
        Helpers.ThemeService.Instance.PlayerChromeChanged += OnPlayerChromeChanged;
        if (DanmakuAreaSlider != null) DanmakuAreaSlider.Value = Svc.Settings.DanmakuAreaPercent;
        // ★ 到这里四个滑杆都已经同步成"用户的真实设置", 才打开回灌闸门。
        //   在这之前的所有 ValueChanged 都只刷文字、不落库 —— 否则 XAML 里的初始
        //   Value(25/80/100/2)会在 InitializeComponent() 时把用户设置整个覆写成默认。
        _syncingDanmakuLook = false;
        UpdateDanmakuButton();

        // 字幕(2026-11-15): 字号滑杆初值 + 按钮初始态(轨道要等换片加载, 这里只摆外观)。
        // ★ 必须在打开回灌闸门前完成: 与弹幕滑杆同理, XAML 的初始 Value(100)不能把
        //   用户设置(比如 140%)覆写回默认。
        if (SubtitleFontSlider != null)
        {
            _subtitleFontSliderSyncing = true;
            try { SubtitleFontSlider.Value = Svc.Settings.SubtitleFontPercent; }
            finally { _subtitleFontSliderSyncing = false; }
        }
        if (SubtitleFontValue != null) SubtitleFontValue.Text = Svc.Settings.SubtitleFontPercent + "%";
        UpdateSubtitleDelayText();
        UpdateSubtitleButton();

        // 播放引擎（libmpv）改为宿主 HWND 就绪后惰性创建，见 PlayerWindow.Mpv.cs
        // （EnsureMpvEngine / InitMpvOnLoaded；事件映射也在那里）。
        _currentBvid = bvid;
        // ★ 这条构造函数路径(直接带 bvid new 出窗口)**不走 ResetForNewMedia**
        //   —— 而 _currentQn 的字段初值是"内置默认档"而不是用户设置。
        //   漏了这一句的结果是: 带 bvid 直接打开的第一个视频永远按内置默认档起播,
        //   用户在设置页选的「默认画质」要到第二条视频才生效(极难定位的那种"设置时灵时不灵")。
        ApplyPreferredQuality();
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _progressTimer.Tick += (_, _) =>
        {
            UpdateProgressUi();
            // 跳过判定挂在同一个心跳上, 不另开定时器: 100ms/500ms 两种间隔它都会跟着走。
            // 必须在 UpdateProgressUi 之后 —— 后者在"跳转等待期"会提前 return, 而这里的
            // 判据(_pendingSeekMs)本来就要求"上一次跳转已经确认", 顺序正好对得上。
            MaybeSkipSponsorSegment();
            // 当前章节(胶囊文案)也挂在同一条心跳上(2026-11-21): 章节是"跟着播放位置走"的
            // 纯显示, 独立定时器没有任何收益, 反而多一个要清理的计时器。
            UpdateChapterUi();
            // 听视频面板的进度/时间/上一集按钮挂在同一条心跳上(聆听态才执行)。
            UpdateListenProgressUi();
            UpdateListenTransportState();
            // 播放地址保鲜(2026-11-14, issue #81): B 站 playurl 签名只有约 2 小时,
            // 长播放必须在到期前后台换一条新地址, 否则断流后重建会直接 403。
            MaybeRefreshPlayUrl();
        };
        _progressTimer.Start();

        // 音量: 从设置里读"上一次调到的音量"(2026-11-12 音量继承)。
        // ★ 这里必须是**读设置**, 不能写死 80 —— 写死的表现是"每个视频都要重调一遍音量",
        //   而用户调过的偏好应该跟着走到下一个视频。
        // ★ 也**不能**只依赖"复用同一个窗口时不重置": PlayerService 关窗重开时
        //   构造路径同样会跑到这里, 那时读的仍是设置, 所以两条路都对。
        _volumeCache = Svc.Settings.PlayerVolume;
        if (_mpv != null) EngineVolume = _volumeCache;
        // ★★★ 滑块的 Value 也必须一起给(2026-11-12 用户报"进入下一个视频时音量条仍是 80%"):
        //   XAML 里写死 `Value="80"`, 而上面只改了 _volumeCache 与原生音量, **没碰滑块** ——
        //   于是声音确实是继承的那个值, 滑块却停在 80, 用户看到的就是"没继承"。
        //   ★ 必须放在 _mp 就绪之后: 滑块此时已在可视树里, 赋 Value 会触发 OnVolumeChanged,
        //     那条路会再写一次 _volumeCache/原生音量(同值回写, 无副作用), 正好对齐。
        if (VolumeSlider != null) VolumeSlider.Value = _volumeCache;

        // 播放器存活登记（内存回收避让用；对应旧 VlcCore.RegisterPlayer）。
        Services.Playback.PlayerRuntime.RegisterPlayer();
        _runtimeRegistered = true;

        // 换片重置覆盖度自检: 新增了状态字段却忘了归类, 会在 errors.txt 里被点出来(仅 DEBUG)
        VerifyResetCoverage();
    }

}
