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
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace BiliDesk.Views;

// ★★★ 本类原有 7215 行单文件, 2026-11-07 拆成 17 个 partial 分片(**纯移动、零逻辑改动**)。
//   动机: 单文件已经大到"方法列表都要靠工具翻"的程度, 按职责切片后:
//     · 改某个功能只需要打开对应分片 —— 弹幕在 Danmaku.cs, 评论在 Comments.cs, 关闭在 Lifetime.cs;
//     · partial 只是同一个类在编译期的拼接, private 互访与运行时行为完全不变;
//     · 反射自检(VerifyResetCoverage 的 DeclaredOnly 扫描、TimerFields)与 partial 不冲突。
//   分片清单:
//     .Fields.cs      字段(全部状态)          .Ctor.cs       构造函数
//     .Loading.cs     播放入口与加载          .Playback.cs   播放控制与 seek
//     .Controls.cs    气泡/音量/倍速/画质      .Danmaku.cs   弹幕全链路
//     .Keyboard.cs    键盘与返回              .Fullscreen.cs 全屏/铺满/窗口记忆
//     .Actions.cs     三连/关注/收藏          .Listen.cs     听视频
//     .States.cs      互动状态刷新            .Comments.cs   评论加载与排序
//     .Season.cs      合集与分P               .CommentActions.cs 评论互动
//     .Toast.cs       Toast                   .VideoArea.cs  视频区 HWND/背景
//     .Lifetime.cs    关闭/定时器清理/诊断    .Recovery.cs   卡顿自愈/地址保鲜
//     .Subtitle.cs    字幕(CC/AI)全链路
/// <summary>
/// 原生视频播放器窗口 (LibVLC 内核): 不再使用 WebView2, 视频流由 B 站 playurl 接口获取
/// 周边 UI 仍然是 WPF 原生(标题/UP 主卡片/点赞/收藏/评论/弹幕层), 视觉与应用主题一致
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>
    /// 播放器**只让右侧信息栏参与**全局软件缩放(2026-10-06 用户决定): 视频画面与顶栏都保持原尺寸。
    ///
    /// ★ 为什么不能缩整窗: 本窗口的**视频区是原生 HWND**(HwndHost), 而 LibVLCSharp.WPF 还会把
    ///   `VideoView.Content`(控制栏 + 弹幕层)**搬进一棵独立的覆盖层可视树(子 HWND)**。整窗加 LayoutTransform
    ///   时那棵浮层树跟不上, 实测会与视频区错位 195×186px(还正好差一个系统 DPI 的 1/1.25):
    ///   `.probes/bd-probe-uiscale-player`。视频 HWND 本身其实是**跟得上**变换的(实测 0px 偏差),
    ///   出问题的只有浮层 —— 但浮层里有控制栏, 错位不可接受。
    /// ★ 所以缩放的落点是 <see cref="InfoPanel"/>: 右侧那一列(标题/UP 主卡/操作栏/
    ///   简介与评论 Tab/评论列表, 以及盖在它上面的合集面板与 Toast)全在它里面。
    ///   LayoutTransform 只把内部按 1/倍率 排版再放大 ⇒ 字与控件变大、可见条目变少。
    /// ★★★ 列宽**必须跟着倍率一起长**(issue #161): 列宽固定 400 时, 125% 缩放下面板
    ///   只有 320 逻辑宽(DIP), 而字号缩放放大的是逻辑字号 —— 文字相对面板变宽,
    ///   最宽的「稍后再看」「N人正在看」会被 ScrollViewer 横向裁掉。
    ///   现在列宽 = 400 × 倍率(见 Helpers.PlayerInfoPanelWidth), 面板逻辑宽恒为 400,
    ///   内部版式与 100% 时逐像素一致, 只是整体放大。
    ///   代价: 缩放 >100% 时视频区相应变窄 —— 这是"右侧信息栏参与缩放"的既有取舍。
    /// </summary>
    protected override FrameworkElement? ScaleRoot => InfoPanel;

    /// <summary>
    /// 播放器**永不使用**窗口背景材质(云母/亚克力), 一律实色底(2026-12-16)。
    ///
    /// ★ 修的是用户报的「打开特殊材质时, 播放器背景页有概率是特殊材质」:
    ///   材质开启时 <c>GlassFrameThickness = -1</c> 把整个客户区变成 DWM 玻璃区, 而播放器里
    ///   装着 libvlc 的视频 <c>HwndHost</c> —— 玻璃区 + HwndHost 在 WPF 里是已知的随机
    ///   闪烁/穿透组合(dotnet/wpf#1176)。原来只在 resize 期间临时停材质
    ///   (<see cref="PlayerWindow"/> 的 SuspendBackdropForResize), 但"刚打开就露材质"发生在
    ///   resize 之外, 那套闸门盖不住 ⇒ 干脆不给这个窗口申请材质(见 FluentWindow.AllowBackdropMaterial)。
    /// ★ 连带的页面底色: 页面底原来挂 AppBackgroundBrush, 而它在材质下会被 ThemeService
    ///   换成"壁纸色调 + 半透明"(见 ComputeSurfaceColors) —— 窗口不申请材质了, 页面底却还是
    ///   材质色, 播放器看起来仍然是"特殊材质" ⇒ 页面底改用不吃材质覆盖的
    ///   PlayerPageBackgroundBrush(见 Colors.*.xaml 同名键与 PlayerLightThemeContractTests)。
    /// ★ 不要为了"好看一点"把这里改回 true: 那等于把 HwndHost + 玻璃区那个随机瑕疵放回来。
    /// </summary>
    protected override bool AllowBackdropMaterial => false;

    private readonly LibVLC _libVLC;
    private readonly MediaPlayer _mp;
    private readonly DispatcherTimer _progressTimer;
    private string _currentBvid = "";
    /// <summary>当前播的是离线缓存里的本地文件(没有 aid/cid, 也没有在线互动)</summary>
    private bool _isLocalPlayback;

    /// <summary>
    /// 本窗口的播放缓存会话(issue #67): 远端点播流改走本地回环 Range 代理, 把 libVLC
    /// 实际拉过的字节留在磁盘, 回退时直接命中本地、不再回源; 窗口关闭时整体清掉。
    /// null = 未启用/监听启动失败 → 回退直连(播放行为与旧版一致)。
    /// </summary>
    private PlaybackCacheSession? _playCacheSession;

    /// <summary>是否已尝试创建缓存会话 —— 只试一次, 失败就不再反复尝试(避免每次换片都重建/刷日志)。</summary>
    private bool _playCacheSessionTried;

    /// <summary>
    /// 本地文件章节的**读取代次**(2026-11-28): 本地文件的章节是读文件拿的, 读盘在后台
    /// 线程做, 读完才回 UI 线程落地 —— 这中间用户可能已经换了片或关了窗口,
    /// 用它把过期结果作废(与字幕的 gen 防串同款)。
    /// ★ 窗口级**单调**计数(同 <c>_loadGen</c>): 换片**不清**, 每次打开本地文件自己 ++。
    /// </summary>
    private int _localChapterGen;

    /// <summary>
    /// 当前播的是**直播间**。和本地文件一样没有 aid/cid, 所以互动/评论/进度上报都不做;
    /// 单独留一个标志只是为了把提示文案和进度条形态区分开(直播没有总时长, 进度条要禁用)。
    /// </summary>
    private bool _isLive;
    private long _liveRoomId;

    /// <summary>
    /// 直播清晰度 qn(0 = 服务端默认档位)。
    /// ★ 与 <see cref="_currentQn"/> 分开: 后者是"点播清晰度", 直播的 qn 是另一套编码
    ///   (80/150/250/400/10000/20000…)。直播重连/重播时沿用这里选过的档, 换片源归零。
    /// </summary>
    private int _liveQn;
    private long _currentCid;
    private long _ownerMid;
    private string _ownerName = "";
    /// <summary>UP 主头像地址(供右键"看大图/保存"使用, 显示时只用其缩放后的位图)</summary>
    private string _ownerFace = "";
    private long _aid;
    private long _totalMs;
    private bool _isSeeking;

    /// <summary>
    /// 跳转后的"宽限期"截止时刻(`Environment.TickCount64`)。
    ///
    /// 为什么需要: LibVLC 的 `Position`/`Time` **不会**在设置之后立刻反映新位置 ——
    /// 它得先重建解复用器、把目标位置附近的片段拉回来才能报出新时间。而进度定时器每 500ms
    /// 就会把 `_mp.Position` 回写到进度条上, 于是刚点完进度条就被"打回"到旧位置的刻度上,
    /// 用户看到的是"点了没反应", 过一会儿又突然跳过去。短视频(十几秒)尤其明显 ——
    /// 6 秒的视频里 0.5 秒的心跳间隔相当于整段时长的 8%。
    /// 宽限期内不参与回写, 并在这段时间里直接把滑块钉在跳转目标上。
    /// </summary>
    private long _seekGraceUntil;

    /// <summary>已经播到结尾(此时不 Stop, 而是盖一层"重播"遮罩, 见 OnEndReached)</summary>
    private bool _ended;

    /// <summary>
    /// "播完后的跳转"已经发起过 —— 用来**挡住同一次点击的第二条路**。
    ///
    /// ★★★ 2026-11-05 修「播完显示重播页 → 点进度条跳转 → 画面全黑、重播按钮消失、
    ///   但没有画面」的根因。
    ///
    ///   机理(探针 bd-probe-eofseek 实锤):
    ///     ① EOF 时 <see cref="OnEndReached"/> **刻意不调 `_mp.Stop()`**, 那条 input 就停在
    ///        ENDED 状态(实测 `state=Ended` / `vout=0`), vout 已被拆掉 —— 这正是"重播页"
    ///        需要一层不透明黑遮罩盖住白底的原因(见 RestoreVideoAreaBackground)。
    ///     ② 对一条 **ENDED 的 input** 发 seek, libvlc 只是把 `Time` 改成目标值当回执,
    ///        **不会重建任何东西**: 探针实测 `state` 一直是 Ended、`vout=0`、位置纹丝不动。
    ///     ③ 而 `MarkSeekIssued` 里那句 `EndOverlay.Visibility = Collapsed` 已经把"重播页"
    ///        收起来了 —— 于是"重播按钮消失"、遮罩没了、vout 又不在 ⇒ **屏幕上只剩一片黑**。
    ///        (底层那层 EOF 黑手势层还压着, 所以是纯黑而不是白。)
    ///
    ///   ⇒ 结论: **在已结束的 input 上, seek 是无效操作**。要让画面回来只能起一条
    ///     **全新的 input**(与"点重播"走同一条路)。这条判断由 <see cref="_ended"/> 负责。
    ///
    /// ★ 本字段负责的是**另一件事**: 同一次点进度条会被 WPF 走**两条路**
    ///   (ValueChanged + Thumb.DragCompleted)。这条在 2026-11-20 重做拖动后**已不复存在**
    ///   (拖动由代码接管, 松手只发一次 seek, 见 FinishProgressScrub), 但闸门保留 ——
    ///   重建 Media 那条路径仍可能被别的入口(方向键连按、跳过片段)在同一时刻重入。
    ///   历史原因: 第一条走重建路径时已经把 `_ended` 清掉了, 第二条若按普通 seek 处理,
    ///   就会对**刚起播的新 input** 再发一次 seek —— 正好把它的解复用器打断,
    ///   于是"画面卡住/又要缓冲一次"; 更糟的是它可能落在新 input 还没稳定的窗口里,
    ///   把 :start-time 定位好的落点又冲掉(就是"回到开头 8 秒"那类问题)。
    ///
    /// ★ 它在**三个点**被清掉, 缺一不可:
    ///   ① <see cref="MarkSeekIssued"/> —— 新 input 已起播并打上跳转看门狗, 从此
    ///      重复触发由那个看门狗自带的"同目标忽略"规则接手(见 SeekTo 开头的判定);
    ///   ② <see cref="RestoreEndedOverlay"/> —— 重建失败退回"已播完"态, 此时用户
    ///      还要能再点进度条, 不能被这个闸一直拦着;
    ///   ③ <see cref="ResetForNewMedia"/> / <see cref="EnterReplayState"/> —— 换片与
    ///      重播之后它描述的是上一条视频的旧事, 必须清。
    /// </summary>
    private bool _seekAfterEndedGuard;

    /// <summary>
    /// 跳转后的宽限期时长: 这段时间内不把上报的位置回写到进度条。
    ///
    /// 原设计前提是"跳转刚发出时 Position 还是旧值, 回写会把用户刚点的位置顶掉"。
    /// 但 2026-09-25 实测表明前提不成立 —— LibVLC 的 Time/Position 在 seek 发出的 **100ms 内
    /// 就变成目标值**(那只是"已受理"回执, 画面还没动)。所以这个宽限期现在的实际作用只剩
    /// "兜底": 等待期本来就已经由看门狗(watchdog 分支提前 return)挡住回写了, 这里多一层保险,
    /// 防"看门狗因暂停态提前放行"那一瞬间滑块被回写摆动。
    /// 保留它是因为成本为零; 但**别再引用"Position 还是旧值"这个已被证伪的说法**。
    /// </summary>
    private const int SeekGraceMs = 500;

    // --- 跳转看门狗 ---
    // LibVLC 的 seek 是异步的: 网络流上偶尔会"丢"一次跳转指令(解复用器重建失败/片段拉取慢),
    // 表现为"拖了进度条要等好几秒甚至永远不动"。看门狗在跳转发出后盯着 _mp.Time,
    // 迟迟没到目标就重发一次(最多 SeekRetryMax 次), 等待太久就给出缓冲提示。
    private long _pendingSeekMs = -1;     // 待确认的跳转目标(毫秒), -1 = 没有
    private long _seekDeadline;           // 本次跳转的确认截止时刻(TickCount64)
    private int _seekRetries;             // 已重发的次数

    /// <summary>
    /// 本次跳转是否已经"重建 Media 救过一次"(2026-10-17 手术新增)。
    ///
    /// ★★★ 这个预算必须**跨重建存活**, 绝不能在重建后复位 —— 否则会无限循环(2026-10-17
    ///   实测用户报"快进后无限缓冲"): 重建 → Playing → MarkSeekIssued 把 _seekRetries 清零
    ///   → 补跳又失败 → 再重建 …… 每轮都要重新拉一次流, 而进度条照样在跑,
    ///   用户看到的就是"永远缓冲不完"。**重建救不回来的 DASH 长跳就该如实放弃**
    ///   (停在真实位置), 好过让播放器无限重试。
    ///
    ///   因此复位只发生在**用户真正发起一次新跳转**时(见 <see cref="SeekTo"/>),
    ///   重建路径自己不碰它。
    /// </summary>
    private bool _seekRebuildTried;

    /// <summary>
    /// "落点弹回起点"的连续确认值(-1 = 尚未观察到)。
    ///
    /// ★★★ 2026-10-31 修"长视频有时快进进度条失效、回到起点"的第二层兜底:
    ///   看门狗的既有判据是"距目标 900ms 以内才算到位", 而"跳 30 分钟 → 落回片子开头"
    ///   的偏差是分钟级, 永远进不了这个窗口 —— 于是每 2.5s 重发一次、重发 2 次、再重建
    ///   一次, 全部落回开头; 重建后 MarkSeekIssued 又把 _seekRetries 清零, 再来一轮 ……
    ///   用户看到的是**无限缓冲**。修法: 落点连续两次同时远离"跳转前位置"与"目标"
    ///   (即跳到了**别处**)时, 不再重试同一条 input, 直接重建 Media 一次 ——
    ///   重建=起新 input, 是"换片/切清晰度"那条一直好用的路。重建预算
    ///   (<see cref="_seekRebuildTried"/>)仍然只给一次, 防循环。
    /// </summary>
    private long _seekBounceSeenMs = -1;

    /// <summary>
    /// 本次"落点弹回别处"第一次被观察到的时刻(TickCount64, -1 = 当前没有候选)。
    ///
    /// ★★★ 2026-11-05 修"点进度条快进 → 一直闪正在缓冲 → 最后回到开头 8 秒":
    ///   原来的判据只要求**连续两次心跳**同时远离起点与目标(等待期粒度 100ms ⇒ 200ms),
    ///   而 libvlc 在 seek 受理后本来就会把 Time 先**冲过目标、再回退 1.5s 左右**逐步爬回。
    ///   这个正常过渡会被 900ms 的到位窗口排除, 于是 200ms 就被误判成"弹回别处"→ 重建 Media;
    ///   重建后同样的过渡再来一次, 用户看到的就是**反复缓冲 + 闪屏**, 最后 Input 被折腾到开头。
    ///   修法: 弹回必须**持续** <see cref="SeekBounceConfirmMs"/> 才算数, 正常的回退过渡
    ///   会在确认期内走出"远离目标"状态, 自动作废。重建预算仍然只给一次。
    /// </summary>
    private long _seekBounceAt = -1;

    /// <summary>最近一次 seek 发出的时刻(TickCount64, -1 = 本片还没发过)。</summary>
    private long _seekIssuedAt = -1;

    /// <summary>最近一次 seek 的目标(毫秒, -1 = 本片还没发过)。</summary>
    private long _lastSeekTargetMs = -1;

    /// <summary>
    /// 重建时"<c>:start-time</c> 没定位成功"的补救预算(每次重建只给一次)。
    ///
    /// ★★★ 2026-11-20(用户报"长视频拖进度条回到开头, 时好时坏"):
    ///   重建路径把目标交给 Media 的 `:start-time`, 让解复用器在 open 阶段定位。
    ///   但**换过 host 的 fMP4 流**上有相当比例会"起播了却定位不到", 实测现象是
    ///   位置恒为 0、libvlc 原生日志 `stream 0 ... partial file`, 随后立刻 EOF。
    ///   同一份签名只换视频 host 的成功率(mirrorali/mirrorhw/mirrorbd 5/5,
    ///   mirroraliov / estgoss 0/5, 见 .probes/bd-probe-vlcseek)解释了"时好时坏":
    ///   当次选到哪条线路, 决定了这次拖进度条灵不灵。
    ///
    ///   所以起播后要**验证**定位是否真的生效; 没生效就换成"正常起播 + 设 Time"
    ///   再试一次(实测该路径在 :start-time 失败的线路上能成功)。
    ///   预算只给一次, 防"重建 → 失败 → 再重建"死循环。
    /// </summary>
    private bool _startTimeRebuildRetried;

    /// <summary>
    /// 当前这条 input 是不是"用 <c>:start-time</c> 定位重建出来的"。
    /// ★ 用来判断下一次 EOF 该怎么救: 这种 input 若"起播了却停在 0", 说明定位没生效,
    ///   再拿 :start-time 重建一次只会同样失败 —— 必须换成"正常起播 + 设 Time"。
    /// </summary>
    private bool _rebuiltViaStartTime;

    /// <summary>
    /// 本次恢复进度是否由 Media 的 <c>:start-time</c> 完成(重建路径用)。
    ///
    /// ★ 为什么要单独记: 起播后 Playing 事件里如果**再**设一次 <see cref="MediaPlayer.Time"/>,
    ///   等于在解复用器刚打开、还没稳定的窗口里打断它 —— 实测这正是"重建后补跳又落回开头"
    ///   的来源。走 start-time 时只 MarkSeekIssued 钉 UI / 启动看门狗, 不再二次设 Time。
    /// ★ 2026-11-20: 它现在**不再恒为 true**。`:start-time` 在某些线路上会静默失效
    ///   (见 <see cref="_rebuiltViaStartTime"/>), 那时重建会改走"正常起播 + 设 Time",
    ///   本字段随之为 false —— 正是那条"二次设 Time"的路。
    /// </summary>
    private bool _resumeByStartTime;

    /// <summary>
    /// "EOF 反而是 seek 没落地"的补救预算(每次用户 seek 只给一次)。
    /// 见 OnEndReached 里那条"跳转中绝不自救"的说明。
    /// </summary>
    private bool _eofSeekRebuildTried;

    /// <summary>
    /// 提前 EOF 的最后兜底(从头起播一次)是否已经用过。
    /// 见 <see cref="PlaybackEndPolicy"/>: 连"续播/重建到目标"都救不回来时只允许再从头试一次,
    /// 之后必须落到失败重试态 —— 绝不能再循环重建, 也不能显示"已播完"。
    /// </summary>
    private bool _eofFallbackToStartTried;

    /// <summary>
    /// 本次 <see cref="_resumeAfterSwitchMs"/> 是不是"用户明确要跳到的 seek 目标"
    /// (而不是"续播 / 换清晰度恢复进度")。
    ///
    /// ★★★ 2026-11-29(修"长视频拖进度条回到初始位置"的又一处漏网):
    ///   <c>Playing</c> 里对续播会做"太靠片尾 / 超过 98% 就当看完, 从头播"的处理。
    ///   那对**续播**是对的(避免一打开就播完), 但**对用户拖进度条是错的** ——
    ///   90 分钟的视频只要拖进最后 2%(约 1 分 49 秒)就会被这条规则改成 0,
    ///   表现就是"拖到后面又回到初始位置"。用户明确指定的跳转只应夹到安全上界, 绝不能归零。
    /// </summary>
    private bool _resumeIsSeekTarget;

    /// <summary>
    /// 进度条按下那一刻的值(松手时比对, 判断"有没有真的挪动过", 见 <see cref="FinishProgressScrub"/>)。
    /// </summary>
    private double _progressDragStartValue;

    /// <summary>
    /// 这次按下之后滑块**真的被移动过**(2026-11-20 起: 按下即置真, 松手清掉)。
    ///
    /// ★ 历史: 旧实现靠 WPF 的 <c>IsMoveToPointEnabled</c>, 点击轨道也会走完整拖动流程,
    ///   于是需要这个标志区分"点一下轨道"与"拖着走"(见旧版 OnProgressDragDelta)。
    ///   现在按下/移动/松开全部由代码接管(见 OnProgressSliderPreviewMouseDown),
    ///   按下那一刻就已经把滑块移到指针处 —— 它现在只用于
    ///   <see cref="OnProgressValueChanged"/> 判断"拖动中要不要刷气泡"。
    /// </summary>
    private bool _progressDragMoved;

    /// <summary>
    /// seek 静音: 跳转后视频画面要等缓冲(几百 ms~几秒), 但音频解复用快, 会**先出声** ——
    /// 用户听到的是"画面还黑着/冻着, 声音已经播到那边去了"。所以 seek 一发出就静音,
    /// 画面确认到位(或放弃/换片/播完)再恢复。-1 = 当前没有处于 seek 静音。
    /// </summary>
    private int _seekMuteSavedVolume = -1;
    private const int SeekRetryMax = 2;
    private const long SeekConfirmWindowMs = 900;  // "偏早/跑偏"判别的起步窗口(到位容差见 SeekSettledToleranceMs)

    /// <summary>
    /// "到位"判定的实际容差(毫秒)。比 <see cref="SeekConfirmWindowMs"/> 宽:
    /// libvlc 受理 seek 后 Time 会先冲过目标再回退 ~1.5s, 900ms 会把这个正常过渡当成"没到位",
    /// 进而喂给弹回判据。3s 以内且位置在推进, 对用户就是"已经跳过去了"(DASH 分片本身
    /// 也常有 4~5s 的落点偏早, 见 SeekLandingMinEarlyMs)。
    /// </summary>
    private const long SeekSettledToleranceMs = 3_000;

    /// <summary>弹回判据的持续时间: 落点必须连续这么久都同时远离起点与目标, 才认定为整体失效。</summary>
    private const long SeekBounceConfirmMs = 1_500;

    /// <summary>一次 seek 从发出到"重发/重建"的等待上限。必须大于正常回退过渡(~2.2s)。</summary>
    private const long SeekConfirmTimeoutMs = 3_500;

    /// <summary>
    /// 远端 fMP4 长视频: "seek 已被受理、位置已 ACK 到目标, 但画面还没恢复"的最长耐心(毫秒)。
    ///
    /// ★★★ 2026-11-29(修"长视频拖进度条回到初始位置", 用户提供 BV1pB15zkET9 复现):
    ///   用 LibVLC 对真实片源实测, 这种远端 fMP4(哪怕只有 480P)一次深跳从发出到画面真正
    ///   在目标处出帧, **稳定要 6~10 秒甚至更久**(`Time` 先 ACK 到目标, 然后原地不动一大段)。
    ///   旧看门狗把"ACK 到目标但还没动"当成"没落地", 3.5s 就开始重发、10.5s 直接重建 ——
    ///   而重建又把位置打回 0 从头再来, 用户看到的就是"拖完回到开头"。
    ///   ⇒ 只要位置还钉在目标附近没离开, 就**只等不动手**(显示"正在缓冲…"), 给足这个窗口;
    ///     超过才允许重建一次(用"正常起播 + 设 Time", 不再用 :start-time)。
    /// </summary>
    private const long SeekLandingPatienceMs = 30_000;

    /// <summary>EOF 时把"最近一次 seek 还没落地"视作假 EOF 的时间窗。</summary>
    private const long SeekEofRecoverWindowMs = 15_000;

    /// <summary>最近一次 seek 的目标与实际位置差多少才算"根本没落地"(毫秒)。</summary>
    private const long SeekEofRecoverMinMissMs = 60_000;


    /// <summary>
    /// 判定"位置确实离开了跳转前那一点"的容差(毫秒)。
    ///
    /// 1500ms 的依据: 它只需要把"停在原处"(seek 被丢弃)与"落到别处"(分片边界)分开,
    /// 而 LibVLC 一旦真的受理了 seek, 位置会直接跳到几秒~几分钟以外 —— 实测 60s 的跳转
    /// 落在 55.2s、150s 的落在 145.7s, 都远超这个容差; 反过来"丢弃"时长视频里位置一动不动。
    /// 取太小会把 DASH 的"落点偏早"误判成丢失, 取太大则反过来漏掉真正的丢失。
    /// </summary>
    private const long SeekLandingToleranceMs = 1500;

    /// <summary>
    /// "落地但偏早"允许的**最大**偏早幅度(毫秒)。
    ///
    /// 真实偏早是秒级(实测 60s→55.2s = 4.8s、150s→145.7s = 4.3s), 取 30s 已经很宽松。
    /// 超过它就不是"落到前一个分片边界", 而是 seek 根本没落地(位置跑到片子别处去了)。
    /// ★ 2026-10-17 加这条的原因: 原来的判据没有上界, 把"落到开头 5s"(目标 329s)当成
    ///   "落地偏早"认账, 于是不重试 ⇒ 用户看到"拉过去又跳回去"。见 UpdateProgressUi。
    /// </summary>
    private const long SeekLandingMaxEarlyMs = 30_000;

    /// <summary>
    /// "落地但偏早"允许的**最小**偏早幅度(毫秒)。
    /// 与 <see cref="SeekConfirmWindowMs"/> 同量级: 比这更近就算"到位", 不必再区分。
    /// </summary>
    private const long SeekLandingMinEarlyMs = 3_000;

    /// <summary>
    /// 上一次心跳里"位置同时远离跳转起点与目标"的那个值(-1 = 上一次不满足)。
    /// 用来给"落地但偏早"做**连续两次采样**确认, 见 UpdateProgressUi 里的说明。
    /// </summary>
    private long _seekElsewhereSeenMs = -1;

    /// <summary>
    /// 上一次观察到的播放位置。**不是**用来判断"接近目标"的, 而是用来判断"位置有没有真的在走" ——
    /// 见 UpdateProgressUi 里那段"为什么不能只看 Time 接近目标"的说明。
    /// </summary>
    private long _seekObservedMs = -1;

    /// <summary>
    /// 本次跳转**发出之前**的位置(取自 TimeChanged 的最后一次真实上报)。
    ///
    /// 用途只有一个: 把"seek 被 LibVLC 丢了"和"seek 生效了、但落点明显偏早"分开 ——
    ///   · 位置还停在 <c>_seekFromMs</c> 附近  ⇒ 丢了, 该重发(见 UpdateProgressUi 的看门狗);
    ///   · 位置已经离开 <c>_seekFromMs</c> 且也不在目标附近 ⇒ 其实是落到了目标之前的分片边界
    ///     (远端 DASH 双流的固有行为), 该**收手**, 不能重发。
    ///
    /// ★ 为什么必须分开(2026-09-28 探针实测, 见下方 SeekLandingToleranceMs 的说明):
    ///   把这种情况当成"丢失"重发, 每次重发都会让 LibVLC 重建整个 input(重新建连 + 重新预缓冲),
    ///   把本来已经在正常前进的播放又打回去 —— 实测一次 5 秒的跳转因此被拖到 7.5 秒以上。
    /// </summary>
    private long _seekFromMs = -1;

    /// <summary>
    /// 跳转后多久还没到位就弹加载动画。
    ///
    /// 900ms 是实测出来的: 正常跳转"画面冻住"的时间实测为 470ms(本地/合流单文件)~
    /// 800ms(远端 DASH 双流), 阈值必须高于它, 否则每次正常跳转都会闪一下提示。
    /// 超过 900ms 还没动, 那就真的是在缓冲了, 这时候给反馈才有意义。
    /// </summary>
    private const long SeekBufferingDelayMs = 900;

    /// <summary>
    /// 跳转等待期的进度心跳间隔。
    /// 到位判定和缓冲提示都只在心跳里跑, 平时的 500ms 粒度太粗 —— 等满一跳才提示,
    /// 用户已经先看到了"冻住"。等待期改成 100ms: 提示能在阈值附近立刻出现, 到位判定也更细。
    /// </summary>
    private static readonly TimeSpan ProgressTickSeeking = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ProgressTickIdle = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 缓冲提示文案。"跳转卡住"和"播放中途卡住"共用同一条 —— 对用户来说都是"在缓冲",
    /// 而且收起时要用它判断"这张遮罩是不是我弹的"(别误收"正在切换清晰度"那种)。
    /// </summary>
    private const string BufferingText = "正在缓冲…";

    // ------------------------------------------------------------ 播放中途卡顿的自愈
    //
    // ★★★ 2026-11-14(issue #81「长时间播放/听视频后卡在正在缓冲」):
    //   以前卡顿检测只负责**弹提示**, 从不尝试救 —— 而真正卡住的是 LibVLC 那条
    //   HTTP/fMP4 input(长连接被 CDN 静默掐断后读线程永久阻塞, 连 EncounteredError
    //   都不会来)。用户唯一能自救的办法就是切一下「听视频」(内部是 Stop + 新 Media),
    //   这个类就是把那套手动操作自动化。决策逻辑在 Services/StallRecoveryPolicy.cs。

    /// <summary>卡顿提示的"进阶"文案: 已经卡了 6 秒以上, 正在自动重连。(与 BufferingText 同属"我们自己弹的遮罩")</summary>
    private const string StallReconnectingText = "网络卡顿，正在重连…";

    /// <summary>卡顿自愈的决策状态机(阈值/退避/上限全在里面, 纯逻辑可单测)</summary>
    private readonly StallRecoveryPolicy _stallPolicy = new();

    /// <summary>一次自愈重建(含可能的重取地址)是否正在进行 —— 防同一段卡顿叠出两条重建</summary>
    private bool _stallRecoveryInFlight;

    // ------------------------------------------------------------ 画面输出冻结的自愈
    //
    // ★★★ 2026-11-22(issue #119「鼠标点画面暂停时随机卡死」):
    //   点画面与空格最终都走同一个 `_mp.Pause()`, 所以不是暂停逻辑的差异。真正的原因在
    //   打包的 libvlc 3.0.24: 显示池需要超过 30 个 slice 时, 它对 NVIDIA 一律退回一个
    //   “刚好够解码器用”的内部输出池; 暂停帧 + 显示缓冲帧把池占满后, 恢复时创建不出新的
    //   DecoderOutputView —— 音频继续、画面永冻。
    //   上游 VLC 3.0.25 才修(videolan/vlc#30187), NuGet 目前只有 3.0.24。
    //   ⇒ 这里用 `MediaStats.DisplayedPictures`(vout 真正出帧的次数)做看门狗: 音频时钟在走、
    //     displayed 却连续 4 秒不涨 ⇒ 判定画面停住, 用软解重建一次当前 input。
    //     决策逻辑在 Services/VoutFreezePolicy.cs(纯逻辑, 可单测)。

    /// <summary>画面冻结自愈的决策状态机</summary>
    private readonly VoutFreezePolicy _voutPolicy = new();

    /// <summary>一次画面冻结自愈是否正在进行(防和心跳/卡顿自愈叠出两条重建)</summary>
    private bool _voutRecoveryInFlight;

    /// <summary>上一次采样 MediaStats 的时刻(TickCount64; 心跳是 500ms, 这里降频到 1s)</summary>
    private long _lastVoutSampleAt = -1;

    /// <summary>本片是否已经提示过“自动恢复放弃”(只弹一次, 别每个心跳刷 Toast)</summary>
    private bool _voutGiveUpToasted;

    /// <summary>画面冻结自愈时的遮罩文案(与“正在缓冲”“网络卡顿”区分开, 便于日志与收尾判断)</summary>
    private const string VoutRecoveringText = "画面卡住，正在恢复…";

    /// <summary>MediaStats 采样间隔(毫秒)。1 秒足够判定 4 秒冻结, 又不给心跳添负担。</summary>
    private const long VoutSampleIntervalMs = 1_000;

    // ------------------------------------------------------------ 音频卡顿 / 掉线的自愈
    //
    // ★★★ 2026-11-29(用户报「播放视频容易音频卡顿, 小概率前进后退几下能好,
    //   有时只能退出视频重新进入, 暂时无法稳定复现」):
    //   现有两套看门狗都盖不住这个故障 ——
    //     · 卡顿自愈(StallRecoveryPolicy)只看 `_mp.Time`: 本故障里视频是主时钟、照常推进,
    //       所以它永远不触发;
    //     · 画面冻结自愈(VoutFreezePolicy)只看 `DisplayedPictures`: 本故障画面恰恰是好的;
    //     · HealAudioIfDead 只认 `AudioTrack == -1`, 对"音轨选着但缓冲一直丢 / 输出卡住"无能为力。
    //   ⇒ 用 MediaStats 的音频计数补上第三套: 丢缓冲判定「卡顿」、计数停住判定「掉线」,
    //     逐级用「重选音轨(廉价) → 重建 input(等于退出重进)」恢复。
    //     判定逻辑全在 Services/AudioHealthPolicy.cs(纯逻辑, 可单测); 这里只负责采样与执行。

    /// <summary>音频健康看门狗的判定状态机(阈值/沉降/预算全在里面)</summary>
    private readonly AudioHealthPolicy _audioPolicy = new();

    /// <summary>一次音频自愈是否正在进行(防和心跳 / 卡顿自愈 / 画面冻结自愈叠出两条重建)</summary>
    private bool _audioRecoveryInFlight;

    /// <summary>上一次采样音频 MediaStats 的时刻(TickCount64; 心跳 500ms, 这里降频到 1s)</summary>
    private long _lastAudioSampleAt = -1;

    /// <summary>本片是否已经提示过"音频自动恢复放弃"(只弹一次, 别每拍刷 Toast)</summary>
    private bool _audioGiveUpToasted;

    /// <summary>本片是否已经记录过"拿不到音频统计"(只记一次, 免得日志每秒一行)</summary>
    private bool _audioStatsUnavailableLogged;

    /// <summary>音频自愈时的遮罩文案(与"正在缓冲""画面卡住"区分开, 便于日志与收尾判断)</summary>
    private const string AudioRecoveringText = "音频卡顿，正在恢复…";

    /// <summary>音频 MediaStats 采样间隔(毫秒)。1 秒足够判定 5 秒卡死, 又不给心跳添负担。</summary>
    private const long AudioSampleIntervalMs = 1_000;

    // ------------------------------------------------------------ 音频掉线兜底(2026-12-05, issue #150)
    //
    // ★ 为什么在 AudioHealthPolicy 之外再加一层: 那套依赖 MediaStats 音频计数, 而 B 站点播是
    //   DASH 双流 + :input-slave 音轨, slave 音频不保证把计数汇进主 Media 统计 —— 统计拿不到时
    //   它只会记一次日志然后永不动作, 恰好在"声音彻底没了"时失明。本层改用不依赖统计的
    //   AudioTrackCount / Volume 判"本片曾有过音频、后来 aout 消失"。判定逻辑全在
    //   Services/AudioOutagePolicy.cs(纯逻辑, 可单测); 这里只负责采样与执行。
    // ★ 不碰 MediaPlayer.Mute: 本机读数不可靠(见 Lifetime.cs), 不能用也不能改。

    /// <summary>与 MediaStats 无关的 aout/音轨掉线看门狗(阈值/沉降/预算全在里面)</summary>
    private readonly AudioOutagePolicy _audioOutagePolicy = new();

    /// <summary>本片是否已经提示过"音频掉线自动恢复放弃"(只弹一次, 别每拍刷 Toast)</summary>
    private bool _audioOutageGiveUpToasted;

    /// <summary>
    /// seek 静音"该恢复却没恢复"的持续计时(TickCount64; -1 = 没有)。见 EnforceSeekMuteRecovery:
    /// 任何漏调 ClearSeekWatchdog 的路径都会把音量永久钉在 0, 表现正是"画面正常但没声、调音量无效"。
    /// </summary>
    private long _seekMuteStuckSince = -1;

    // ------------------------------------------------------------ 播放地址保鲜
    //
    // ★ B 站 playurl 地址里带 deadline(Unix 秒), 实测有效期只有**约 2 小时**
    //   (本机日志: 取流 03:29 UTC, deadline 05:28 UTC)。而用户"挂着听几个小时"的
    //   场景必然跨过它 —— 一旦过期, 任何需要新建连接的动作(reconnect / 重建 / seek
    //   触发的 Range 请求)都会 403, 且没有任何恢复手段(项目从不重取 playurl)。
    //   ⇒ 这里记下有效期, 由 500ms 心跳在到期前**只更新"将来重建用"的那份地址**,
    //     绝不动当前在播的 input(见 CdnService 里"播放中途不换源"的约定)。

    /// <summary>当前片源的候选线路(playurl 的 backups)。卡顿重建时可以换一条试试。</summary>
    private readonly List<string> _backups = new();

    /// <summary>当前播放地址的签名到期时刻(Unix 秒; 0 = 地址里没有 deadline / 已失效)</summary>
    private long _playUrlDeadline;

    /// <summary>最近一次取到播放地址的时刻(Environment.TickCount64)。地址里没有 deadline 时的兜底计时。</summary>
    private long _playUrlFetchedAt;

    /// <summary>最近一次触发"重取地址"的时刻(Environment.TickCount64), 用来节流失败重试</summary>
    private long _urlRefreshAttemptAt;

    /// <summary>是否有一轮"重取地址"正在飞(防连点/防与卡顿自愈叠在一起)</summary>
    private bool _urlRefreshInFlight;

    /// <summary>最近一次**成功**换到新地址的时刻(Environment.TickCount64; 0 = 本次播放还没换过)。
    /// 只在"真的拿到新地址"时更新 —— EncounteredError 的自救靠它判断"错误可能与地址过期有关"。</summary>
    private long _playUrlRefreshedAt;

    /// <summary>本次播放是否已经用过"出错后自动重建"那一次预算(防无限循环)</summary>
    private bool _errorRecoveryTried;

    /// <summary>签名到期前多久开始刷新地址(秒)。10 分钟足够一次请求往返 + 一次重建</summary>
    private const long UrlRefreshLeadSeconds = 600;

    /// <summary>地址里没有 deadline 时的兜底刷新间隔(90 分钟) —— 宁可多换一次, 不能让长播放裸奔</summary>
    private const long UrlRefreshFallbackMs = 90 * 60 * 1000;

    /// <summary>重取地址失败后的重试间隔(60 秒), 避免每个心跳都打一次接口</summary>
    private const long UrlRefreshRetryMs = 60 * 1000;

    // --- 提前结束的自救(片源在离结尾不远处 EOF) ---
    // 历史上这条逻辑是为"DASH 音轨(input-slave)先于视频 EOF"写的。2026-11-05 查明:
    // 真凶其实是 libvlc 的 mp4 demux **读不出 B 站 fMP4 的最后一个分片**(见 BuildMedia
    // 里 `:demux=avformat` 的说明) —— 画面和声音会一起在离结尾 1.5~2.4s 处结束。
    // 换 avformat 后这个 EOF 已经消失, 但这里仍保留"从断点续播"的兜底:
    // 远端流因网络/服务端截断而提前 EOF 时, 它还能把剩下的几秒接上。
    // 次数 + 推进距离双保险, 防"片源确实更短"时陷入无限续播循环。
    //
    // ★ 尾部截断(2026-10-01, 用户报"结尾不断缓冲 + 进度条回退重播几秒前内容"的修复):
    //   离结尾太近时**绝不自救**。原因链: ① 续播要重建 input, 必然重新预缓冲(黑屏);
    //   ② 续播的 seek 在远端 DASH 双流上落点固定偏早 4.5~5s(见 notes-player-internals.md),
    //     所以每次自救都是"回退 5 秒重播已看过的内容"; ③ 播完回退的那几秒又 EOF,
    //     再触发一次自救 —— 推进距离检查被"回退"本身满足, 于是缓冲+回退反复最多 3 次。
    //   ★★ 阈值取 10s(2026-10-01 第二次校准): 第一版 6.5s 实测不够 —— 用户实测一条
    //     08:39 的视频, EOF 点在剩 7s 处, 表现 = 黑屏缓冲几秒 → 重建后续播点若音轨
    //     已物理缺失 → 立刻再 EOF → 重播遮罩, 纯白等一趟。
    //   ★ 2026-11-05 之后这 10s 不再是为"B 站音轨缺口"留的(缺口是 demux bug, 已修);
    //     它现在的意义是"最后 10s 内任何提前 EOF 都不值得重建"(重建的黑屏比少几秒更糟)。
    private long _lastKnownMs;            // TimeChanged 报告的最后位置(EOF 后 _mp.Time 会归零, 不能用)
    private int _eofResumeCount;
    private long _lastEofResumeMs;
    private const int EofResumeMax = 3;
    private const long EofResumeMinAdvanceMs = 2000;
    /// <summary>
    /// 尾部静默区宽度(毫秒)。距结尾不足这个距离时, 三件事都不做:
    ///   ① EOF 不自救(重建 input 只会黑屏缓冲一趟);
    ///   ② 卡顿检测不报"正在缓冲"(收尾阶段的短暂停滞是常态);
    ///   ③ 进度显示改用"卡住起点 + 墙钟×倍速"外推(让进度条平滑走完最后一程)。
    /// ★ 2026-11-05: 造成"最后几秒没声音"的 fMP4 最后分片 bug 已由 avformat 修掉,
    ///   这个常量不再需要覆盖"音轨缺口上限"; 保留 10s 只是给残余的远端截断留缓冲。
    /// </summary>
    private const long TailQuietZoneMs = 10000;

    /// <summary>
    /// 视频区手势层的常态底色(#01000000 —— 近透明但可命中鼠标)。
    ///
    /// ★★ 2026-10-13 的回归教训: 我曾为了"盖住 letterbox 白底"把它改成**不透明黑**,
    ///   结果用户报"视频播放时全黑"。层级搞反了 —— 这一层在 VideoView.Content
    ///   (浮层窗口)里, 位于 vout HWND **之上**, 不透明会盖住**视频画面**而不是白底。
    ///   想盖 vout 白底要用独立的遮罩层(EndOverlay / LoadingOverlay / FailOverlay 那几层,
    ///   平时 Collapsed), 手势层必须保持近透明。
    ///
    /// EOF 时手势层会切黑盖住露出白底的 vout HWND(见 OnEndReached), 起播时用它还原。
    /// </summary>
    private static readonly Brush VideoAreaBackBrush = CreateVideoAreaBackBrush();

    /// <summary>
    /// EOF(播完)时手势层是否压成了不透明黑。
    ///
    /// ★ 2026-11-03 起播放器**不再**为"改窗口大小/最大化/全屏"压黑布 —— 那些白闪改由
    ///   原生宿主窗口(`VideoBackdropInterop.EnsureLetterboxVideoHost`)在根上治掉。
    ///   剩下唯一需要压黑的路径就是 EOF: 那时 vout 被拆掉, 视频 HWND 会露出白底,
    ///   而"重播"遮罩是半透明的, 不垫一层黑就会变成"浅色主题下一片白"。
    /// </summary>
    private bool _eofBlackActive;

    private static Brush CreateVideoAreaBackBrush()
    {
        // 近透明黑(#01000000): 见 VideoAreaBackBrush 的说明 —— 绝不能改成不透明,
        // 那会盖住视频画面(2026-10-13 实测回归: 用户看到整个画面全黑)。
        // 之所以不是完全透明: 背景全透明时鼠标事件会穿透, 手势就收不到了。
        var b = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x01, 0, 0, 0));
        b.Freeze();
        return b;
    }

    /// <summary>
    /// 撤掉 EOF 时压上的不透明黑, 把手势层还原成常态的近透明底。
    ///
    /// ★ 2026-11-03: 这是**唯一**还允许切黑手势层的路径(播完时 vout 被拆掉, 会露白底)。
    ///   改窗口大小/最大化/全屏的白闪已经改由 <see cref="ApplyHwndHostLetterboxBackground"/>
    ///   在原生宿主窗口上治理, 不再走这里。
    /// </summary>
    private void RestoreVideoAreaBackground()
    {
        if (VideoAreaRoot == null || !_eofBlackActive) return;
        _eofBlackActive = false;
        VideoAreaRoot.Background = VideoAreaBackBrush;
    }

    private bool _danmakuOn = true;

    /// <summary>是否显示彩色弹幕(全局设置)。关掉之后所有弹幕统一白色, 只看内容不受颜色干扰。</summary>
    private bool _danmakuColorful = true;

    // 弹幕条目类型见 Helpers/RawDanmaku(时间秒 / 文本 / 模式 / 颜色)
    private readonly List<RawDanmaku> _danmaku = new();

    /// <summary>
    /// 未经过滤的原始弹幕(按时间有序)。
    /// 保留它是为了让"设置页改了智能屏蔽/类型过滤"能在不重新请求接口的前提下立刻重算
    /// _danmaku —— 否则用户想试一种过滤就得重新拉一遍弹幕, 体验很差
    /// (而且长视频要连拉几十个分段)。
    /// </summary>
    private readonly List<RawDanmaku> _danmakuRaw = new();
    private int _indexInLib;
    private string? _lastPlayUrl;

    /// <summary>
    /// 当前直播档位下的**全部候选线路**(主线路 + 备用 CDN, 按接口顺序)。
    /// ★ 2026-12-05: 以前只留 <c>url_info[0]</c> 一条, 线路劣化时重连还是取同一条 ⇒ 反复断流。
    ///   现在断流重连会轮换 host(见 <see cref="PickNextLiveUrl"/>)。
    /// </summary>
    private List<string> _liveUrlCandidates = new();

    /// <summary>线路轮换游标: 上一次用的是候选里的第几条。</summary>
    private int _liveUrlIndex;

    /// <summary>
    /// 上一次用的音轨地址(DASH 才有, 单文件源为 null)。
    /// 留着它只为一件事: 「重播」。DASH 的音视频是两个文件, 重播必须原样重建这个组合,
    /// 否则重播会变成"只有画面没有声音"。
    /// </summary>
    private string? _lastAudioUrl;

    // --- 关闭流程状态 ---
    // _closing:     关闭流程一开始就置位, 用于拦住所有 LibVLC 原生回调与尚未跑完的异步流程。
    //               LibVLC 的事件都在它自己的内部线程上触发, 不受 WPF 关闭顺序保护,
    //               若不拦住, 窗口销毁后回调仍会访问已释放的原生对象(0xc0000005 访问违例)。
    // _teardownDone: 原生资源拆解完成标记, 让第二次 Close() 能正常放行。
    private volatile bool _closing;
    private bool _teardownDone;

    /// <summary>
    /// 当前 Media input 的代次(每次 <see cref="PlayMedia"/> / 换片 +1)。
    ///
    /// ★ 为什么需要(2026-11-19, issue #88 的"偶现"): LibVLC 的事件在它自己的线程上触发,
    ///   再经 <see cref="System.Windows.Threading.Dispatcher"/> 异步派发到 UI 线程。用户换片
    ///   恰好撞上旧 input 的 EOF 时, 那条 **旧事件** 会排在新片加载之后才执行 ——
    ///   于是新视频刚起来就被盖上"已播完"。事件回调在**触发那一刻**记下代次,
    ///   派发体里比对不上就直接丢弃, 旧 input 的 Ending/TimeChanged 再也污染不到新片。
    /// ★ 只增不清: 它是窗口级单调计数, 换片不清(否则旧事件可能"撞"回同一个值)。
    /// </summary>
    private volatile int _mediaEpoch;
    // 是否已在 VlcCore 登记本窗口的 MediaPlayer(构造函数中途抛异常时可能没登记, 避免计数漂移)
    private bool _playerRegistered;

    // --- 清晰度 ---
    /// <summary>
    /// 本视频已知可用的清晰度档位(从高到低), 清晰度弹层的唯一数据源。
    /// ★ 同一视频内**只增不减**(见 QualityMenuPolicy): ≤720P 走 durl 时接口只回低档,
    ///   直接替换会把 1080P/4K 抹掉。换视频由 ResetForNewMedia 整体清空。
    /// </summary>
    private readonly List<(int qn, string label)> _qualities = new();

    /// <summary>
    /// 本次播放**请求**的清晰度(qn)。
    ///
    /// ★ 2026-10-04 起它的初值不再是写死的 80, 而是用户设置里的「默认画质」
    ///   (见 SettingsStore.PreferredQualityQn)。每个片源开始时由
    ///   <see cref="ResetForNewMedia"/> 重新快照一次 —— 所以用户在设置页改完再点开
    ///   下一个视频就生效, 不需要重启。
    /// ★ 起播完成后这里会被换成**实际拿到**的档位(见 FillQualityMenu): 该档不存在或
    ///   没有权限时 B 站会降级返回别的档, 之后"切清晰度"的基准应该是实际在播的那一档。
    /// </summary>
    private int _currentQn = QualityPreference.DefaultQn;
    private bool _switchingQuality;
    private bool _fillingQualityMenu;
    // 切换清晰度后要恢复到的进度(>0 生效, 起播后清零)
    private long _resumeAfterSwitchMs;

    // --- 弹幕显示区域占比(默认 25%, 即弹幕只占画面上方 1/4) ---
    private double _danmakuAreaRatio = 0.25;

    // --- 点赞状态(用于点赞/取消点赞切换) ---
    private bool _isLiked;
    // --- 关注状态(用于关注/取消关注切换) ---
    private bool _isFollowed;
    // --- 进度条 UI 回写保护(避免定时器刷新触发 ValueChanged 造成 seek 循环) ---
    private bool _updatingSlider;

    /// <summary>收藏动作进行中, 防止连点导致 add/del 交叉</summary>
    private bool _favBusy;

    /// <summary>
    /// 当前视频的收藏夹列表缓存。查询点亮态和打开勾选窗原本各请求一次,
    /// 这里共用同一份结果; 换片 / 收藏提交成功 / 账号切换后由
    /// <see cref="InvalidateFavFolderCache"/> 作废。
    /// ★★ 写回时必须校验请求期间没有换片(见 RefreshFavStateAsync), 否则会把上一条的
    ///   列表挂到新 aid 上 —— 这份缓存会驱动勾选窗的预勾选与 add/del 差集。
    /// </summary>
    private List<FavFolder>? _favFolders;
    private long _favFoldersAid;

    /// <summary>当前视频是否已在「稍后再看」里(用于按钮的点亮态)</summary>
    private bool _isInWatchLater;

    /// <summary>当前视频是否已投过币(用于投币按钮的点亮态)</summary>
    private bool _isCoined;

    /// <summary>稍后再看的加入/移出进行中, 防止连点把 add/del 交叉发出去</summary>
    private bool _watchLaterBusy;
    /// <summary>操作栏计数(2026-09-26 起操作栏是"图标 + 数量", 不再是"点赞/投币/收藏"三个字)</summary>
    private long _likeCount;
    private long _coinCount;
    private long _favCount;
    private bool _isFavorited;
    // 当前视频标题(收藏夹选择窗的副标题用; 窗口 Title 带 " - BiliDesk" 后缀不能直接用)
    private string _videoTitle = "";

    /// <summary>
    /// 当前视频封面地址。「听视频」聆听态拿它当画面锚点。
    /// 跟 _videoTitle 一样属于"这一片"的属性, 换片必须清。
    /// </summary>
    private string _coverUrl = "";

    /// <summary>
    /// 当前 UP 头像已解码的位图(<see cref="LoadUpAvatarAsync"/> 回填)。
    /// 用途: 播完页那枚 44px 圆框要贴同一张头像 —— 不复用就得为它再下载/解码一次。
    /// ★ 引用类型, 自检本来不审; 换片时由新的加载覆盖, 不需要单独清。
    /// </summary>
    private System.Windows.Media.Imaging.BitmapSource? _upAvatarBitmap;

    /// <summary>
    /// UP 主头像加载的代次(每次发起加载 / 换片源 +1)。
    ///
    /// ★★ 不能拿 <see cref="_mediaEpoch"/> 当这道闸(2026-12-10 用户报"有些 UP 主头像不显示"):
    ///   _mediaEpoch 在**每次 PlayMedia 起一条新 input** 时都会 +1, 包括本条视频自己的首次起播。
    ///   而头像下载/解码与取流起播是**并行**的 —— 起播一快(或头像那张图稍慢), 慢到的头像就会
    ///   被误判成"上一条的"丢掉; 只有磁盘缓存里已有、秒回的头像才稳赢。用户看到的就是
    ///   "有些人的头像出得来、有些人的出不来"(第一次加载的 UP 最容易中)。
    ///   所以这里单独一个代次: 只有"头像目标真的变了"(新发起一次加载 / 换片源)才 +1。
    /// </summary>
    private int _upAvatarGen;

    /// <summary>
    /// UP 主粉丝/获赞统计的代次(每次发起加载 / 换片源 +1)。
    ///
    /// ★ 与 <see cref="_upAvatarGen"/> 同一个思路: 换片后上一条视频的 card 响应可能才回来,
    ///   不设闸就会把「别人的粉丝数」写进新片的第二行 —— 直播/本地文件尤其明显
    ///   (那两种根本没发起过请求, 只会被残留结果覆盖)。
    /// </summary>
    private int _upStatsGen;

    // --- 视频区手势: 单击播放暂停 / 双击全屏 / 长按快进 ---
    private DispatcherTimer? _longPressTimer;     // 检测长按 >= 500ms
    private DispatcherTimer? _singleClickTimer;   // 单击延迟执行(给双击留判定窗口)
    private bool _longPressFired;                  // 当前是否处于长按快进态
    // 双击抑制标记: 第二次点击(Down, ClickCount>=2)到达时置位, 让随后的 Up 不再启动单击定时器。
    // 没有这个标记时: Down 阶段虽然停掉了单击定时器, 但 Up 阶段又会新建一个,
    // 于是双击会先全屏、再在 ~200ms 后补一次播放/暂停 —— 就是"双击既暂停又全屏"的根因。
    private bool _suppressSingleClick;

    // --- 长按快进: **改倍速(SetRate)** ---
    //
    // ★★★ 2026-10-16 定稿: 长按快进回到 SetRate。曾经改过一次 seek 式, 已撤回。
    //
    // 为什么撤掉 seek 式(用户实机反馈"画面和音频均卡顿"):
    //   周期性向前 seek 每 400ms 就要重定位解复用器、重建 DASH 音视频两路、重解码关键帧,
    //   **画面和音频各被反复打断** —— 这是结构性的, 调参数救不了(实测平均 1.9x 也救不了手感)。
    //   而"倍速按钮 2x"是顺滑的(用户对照验证过): SetRate 只改 scaletempo 的 scale,
    //   不重建滤镜链、不打散解码 —— 顺滑度是 SetRate 天生就有的。
    //
    // SetRate 的代价: libvlc 在速率生效时会丢一次音频输出缓冲, 原生日志打
    //   `playback way too late: flushing buffers`。**实测(探针 bd-probe-rateguard2)这个代价比想象中小**:
    //     松手后真正的停顿只有 **0.25~0.5s**(吞吐比 0.79~1.12), 不是曾经以为的 2 秒。
    //     之前听到的"2 秒"其实是: 松手瞬间 OS 缓冲里还排着已解码音频,
    //     它仍在**以 2 倍速**播完(实测按住期间吞吐达正常 1.3x 的 3.4 倍)⇒ 听感像"还在快进",
    //     等它播空才是那一小段静音。
    //
    // ★ 三个"缓解"手段实测**全都更糟**, 别再试:
    //     · 松手前先压音量再改 rate(prewarm)  → 停顿 2.25s、吞吐比 0.01
    //     · 按住期间全程静音(muteheld)        → 停顿 2.00s、吞吐比 0.27
    //     · 松手不改 rate 只补一次 seek(norestore) → 停顿 1.50s
    //   即: 什么都不做(base, 停顿 0.25~0.5s)就是最优解。
    //
    // ★ 2026-11-21 修"长按倍速时控制栏倍速与实际不同步": 长按期间控制栏的倍速文字
    //   **跟着临时倍速走**(StartFastForward / TryStepFastForwardSpeed 会改它), 松手再由
    //   StopFastForward 改回原值。旧版故意不碰 SpeedText, 结果长按 3x 时控制栏还写着 1.0x。
    /// <summary>
    /// 长按快进的**默认**倍速。仅在 settings.json 里没有记忆值时用到
    /// (见 <see cref="RememberedFastForwardRate"/>)。★★★ 2026-11-28(issue #131) 之前
    /// 这是唯一来源 —— 每次长按都从 2x 起步、松手再抹回 2x, 用户切到 3x 的档位留不下来。
    /// </summary>
    private const float FastForwardRate = Helpers.FastForwardSpeedPolicy.Default;

    /// <summary>
    /// 长按快进**记住的**档位(2026-11-28, issue #131)。
    ///
    /// ★ 来源是 settings.json(SettingsStore.FastForwardRate), 每次长按开始时现读 ——
    ///   不缓存在窗口字段里, 免得出现"设置页改了但已经开着的播放器还用旧值"这种分裂。
    /// ★ 读到的值已经由 SettingsStore 在 Load 时 Normalize 过, 这里再收一次是防
    ///   "运行期被别处直接赋了脏值"(该属性是 public set, 与 PlayerVolume 同一口径)。
    /// </summary>
    private static float RememberedFastForwardRate
        => Helpers.FastForwardSpeedPolicy.Normalize(Svc.Settings.FastForwardRate);

    /// <summary>当前是否处于"长按快进"中(速率已被切成 <see cref="_fastForwardTarget"/>)。</summary>
    private bool _isFastForwarding;

    /// <summary>
    /// 长按快进开始: 切到 <see cref="_fastForwardTarget"/>(默认取记住的档位, 首次是 2x)。
    ///
    /// ★ 2026-11-21: 长按期间 ↑/↓ 可以在 1.5x / 2x / 3x 间改这个目标
    ///   (见 TryStepFastForwardSpeed), 但**不影响**松手恢复值。
    ///
    /// ★ 松手时要恢复到的速率由 <c>_rateBeforeFastForward</c> 记住 —— 不能写死 1.0f:
    ///   用户可能先用倍速按钮设了 1.5x, 写死会让松手后悄悄变成 1x。
    ///   (旧版就有这个 bug, 2026-10-16 一并对齐。)
    /// </summary>
    private float _rateBeforeFastForward = 1.0f;

    /// <summary>
    /// 本次长按实际要切到的倍速。
    ///
    /// ★ 2026-11-28(issue #131): 改为**记住上一次选的档位**。旧行为(2026-11-21)是
    ///   "固定从 2x 起步且不记忆", 用户实测后明确要求改成记忆 —— 常用 3x 的人每次长按
    ///   都要重新滚一格, 反而更麻烦。
    ///   记忆值存在 settings.json(SettingsStore.FastForwardRate), 跨视频、跨重启都保留;
    ///   切档时立刻写回(见 TryStepFastForwardSpeed), 不依赖松手那一下 ——
    ///   松手路径可能走不到(关窗/换片/失焦)。
    /// ★ 与"正片当前倍速"仍然无关: 长按永远切成三档之一, 松手再恢复正片原速率。
    ///   (旧实现取 max(2.0, 当前倍速), 长按开始时的档位会随正片倍速漂移, 与"固定三档"矛盾。)
    /// ★ 浮层与控制栏都读这个值, 保证"看到的倍速 = 实际切到的倍速"。
    /// </summary>
    private float _fastForwardTarget = FastForwardRate;

    /// <summary>
    /// 开始长按快进(改倍速)。见上方那段说明为什么用 SetRate 而不是 seek。
    /// ★ 起步档位取记住的档位(<see cref="RememberedFastForwardRate"/>), 两个入口
    ///   (鼠标长按视频区 / 长按快进键)共用这一个入口, 不再各自持有写死的默认值。
    /// </summary>
    private void StartFastForward()
    {
        if (_closing || _mp == null) return;
        // 直播没有"加速往前放"这回事(本来就一直在最新处); 播完了也没有
        if (_isLive || _ended) return;

        try { _rateBeforeFastForward = _mp.Rate; }
        catch { _rateBeforeFastForward = 1.0f; }
        if (_rateBeforeFastForward <= 0) _rateBeforeFastForward = 1.0f;

        // ★ 2026-11-28(issue #131): 起步档位 = 记住的档位(第一次是 2x)。
        //   正片本身已经 >3x 时, 长按仍会切到记住的这一档(松手恢复原速) ——
        //   与旧版 max(2.0, 当前) 的区别是: 这里的档位来自**用户上次的选择**, 不随片源漂移。
        _fastForwardTarget = RememberedFastForwardRate;

        // ★ 2026-11-21: 清掉滚轮累计余量 —— 长按期间滚轮改为切档(见 OnVideoAreaMouseWheel),
        //   把上一次调音量攒下的零头带进来, 会让"刚滚一下"立刻跳一档, 手感像误触。
        _wheelAccum = 0;

        _isFastForwarding = true;
        // ★ 顺序: 先让弹幕时钟按新倍速落定当前值, 再真正 SetRate(同 OnSpeedClick 那条说明)
        SyncDanmakuClockRate(_fastForwardTarget);
        try { _mp.SetRate(_fastForwardTarget); }
        catch { StopFastForward(); return; }
        // ★★★ 2026-11-21 修"长按倍速时控制栏倍速与实际不同步": 控制栏那颗倍速按钮显示的
        //   是**当前实际播放速率**, 长按把它切成临时倍速之后必须一起改; 松手由 StopFastForward
        //   改回原值。旧版故意不碰它, 于是长按 3x 时控制栏还写着 1.0x, 看起来像"倍速没生效"。
        UpdateSpeedText(_fastForwardTarget);
    }

    /// <summary>停止长按快进: 恢复按下前的速率。</summary>
    private void StopFastForward()
    {
        if (!_isFastForwarding) return;
        _isFastForwarding = false;
        // ★ 关窗路径不恢复速率: 那里 _closing 已置位, 而且这个窗口的 MediaPlayer
        //   马上就要被 Dispose —— 再去碰它是"访问已释放原生指针"的来源(0xc0000005),
        //   恢复了也没有意义(播放器跟窗口一起没了)。
        if (_closing || _mp == null) return;
        var back = _rateBeforeFastForward > 0 ? _rateBeforeFastForward : 1.0f;
        // 同 StartFastForward: 先落定弹幕时钟, 再改速率
        SyncDanmakuClockRate(back);
        try { _mp.SetRate(back); } catch { /* 播放器已失效 */ }
        // ★ 2026-11-28(issue #131): 收尾**不再**把档位抹回 2x, 而是重新同步成记住的档位 ——
        //   它此刻应该就是刚才切到的那个值(切档时已写回配置)。这样既保持了"这个字段只描述
        //   本次长按"的语义, 又不会把用户的偏好覆盖掉。
        _fastForwardTarget = RememberedFastForwardRate;
        // 控制栏倍速指示跟着回到原值(与 StartFastForward 的临时提速对称)。
        // ★ 不传参数: 读播放器**实际**速率, 万一上面 SetRate 失败(片源切换中)也不会显示成
        //   "已经恢复了"而实际还在临时倍速上。
        UpdateSpeedText();
        // ★ 2026-10-31: 变速收尾也是音轨偶发掉线的暴露点(同 seek 后没声的机理)。
        //   挂一次带宽限期的自愈检查, 命中才动手(见 HealAudioIfDead)。
        HealAudioIfDead("fastforward-end");
    }

    /// <summary>
    /// 外部打断(窗口失焦 / 鼠标移出视频区 / 换片)时结束长按倍速: 恢复速率, 并**立刻收掉浮层**。
    ///
    /// ★ 只调 <see cref="StopFastForward"/> 不够: 这些路径拿不到配对的 KeyUp / MouseUp,
    ///   也就走不到正常的「已恢复 x」收场 —— 而 hold:true 显示的浮层**没有**自动淡出计时器,
    ///   于是速率恢复了、浮层却一直挂在屏幕上。用户复现(2026-11-21): 长按倍速时 Alt+Tab,
    ///   切回来还写着「倍速播放中 + 三档选择器」, 实际已经是原速。
    /// ★ 这里用"立刻收"而不是"亮一下已恢复": 打断发生时用户已经不在看这个窗口,
    ///   补收场提示只会在切回来时变成残影(鼠标移出那条路是用户还看着屏幕, 所以仍用提示)。
    /// </summary>
    private void CancelFastForward()
    {
        if (_isFastForwarding) StopFastForward();
        HideSpeedOsd();
    }

    // --- SponsorBlock(跳过社区标注的赞助 / 片头片尾片段) ---
    // 原始数据(未过滤, 含所有类别)与"按当前设置挑出来的"分开存:
    // 用户在设置页改类别时, 用原始数据就能立刻重算, 不必再问一次第三方服务。
    private IReadOnlyList<SponsorSegment> _sponsorRaw = Array.Empty<SponsorSegment>();
    private IReadOnlyList<SponsorSegment> _sponsorActive = Array.Empty<SponsorSegment>();

    /// <summary>
    /// 已经处理过的片段 UUID(自动跳过过的, 以及被用户「撤回」的)。
    /// 处理过就不再自动跳 —— 否则用户一点撤回就又被跳走, 撤回等于无效。
    /// </summary>
    private readonly HashSet<string> _sponsorHandled = new(StringComparer.Ordinal);

    /// <summary>最近一次自动跳过的片段(「撤回」要用它算回到哪一秒)</summary>
    private SponsorSegment? _lastSkipSeg;
    private DispatcherTimer? _skipNoticeTimer;

    /// <summary>
    /// 本次取片段请求的取消源: 换片 / 关窗要能立刻掐掉, 别让上一个视频的查询继续跑。
    /// </summary>
    private CancellationTokenSource? _sponsorCts;

    /// <summary>片段剩余不足这么多毫秒时不跳: 跳到片段末尾只前进一点点, 反而像画面抽了一下</summary>
    private const long SponsorMinRemainMs = 500;

    // ------------------------------------------------------------ 播放稳定性(2026-12-15, issue #171)

    /// <summary>
    /// pending 期间连发 seek 的"静默期"(毫秒): 最后一笔到来后等这么久没有新目标,
    /// 才把最终目标发出去。键盘连按 5 下会被合并成一次, 不再把 libvlc 的解复用器反复打断。
    /// </summary>
    private const long SeekCoalesceQuietMs = 200;

    /// <summary>pending 期间排队的最新 seek 目标(-1 = 无)。由进度心跳的 FlushQueuedSeek 提交。</summary>
    private long _queuedSeekMs = -1;

    /// <summary>排队目标进入"静默期"的截止时刻(TickCount64)。</summary>
    private long _queuedSeekQuietUntil;

    /// <summary>频繁原地 seek 的止血策略(引用类型, 换片时 Reset)。见 SeekStabilityPolicy。</summary>
    private readonly SeekStabilityPolicy _seekStormPolicy = new();

    /// <summary>本次暂停开始的时刻(TickCount64; 0 = 当前未暂停)。用于长暂停恢复判定。</summary>
    private long _pausedAtTick;

    /// <summary>长暂停恢复的重建正在进行中(防重入)。</summary>
    private bool _longPauseResumeInFlight;
}
