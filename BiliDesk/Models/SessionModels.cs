using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;

namespace BiliDesk.Models;

// ★ 2026-11-07 由 Models.cs 拆分而来(纯移动、零逻辑改动)。本文件: 会话(Session) / 屏蔽规则 / 应用设置持久化模型(AppSettings)

/// <summary>会话(登录 Cookie)</summary>
public class Session
{
    public string? SessData { get; set; }
    public string? BiliJct { get; set; }
    public string? DedeUserID { get; set; }
    public string? DedeUserIDCkMd5 { get; set; }
    public string? Buvid3 { get; set; }

    /// <summary>
    /// 设备指纹的第二半(buvid4)。
    ///
    /// ★ 必须持久化, 不能只放内存。推荐系统靠 (buvid3 + buvid4) 这一对认"这是同一台设备",
    ///   而 `x/frontend/finger/spi` **每次调用都发一对全新的** —— 实测: 即使把已有的
    ///   buvid3/buvid4 带上去, 它照样回吐两个新的, 不做 round-trip。所以只要不在本地存下来,
    ///   每次启动都会变成一台"从未见过的设备", 推荐模型每次都要从零冷启动,
    ///   表现就是"推的东西东一榔头西一棒槌"。
    /// 老配置没有这个字段 → 反序列化保持 null → 下次启动补上并落盘。
    /// </summary>
    public string? Buvid4 { get; set; }

    // ------------------------------------------------------------------
    // ★★★ 写操作(点赞/投币/收藏/三连)必需的风控 Cookie(2026-11-12 加)
    //
    // 背景: B 站的**读**接口只看 SESSDATA + buvid3/4 就放行, 但**写**接口还会看
    // 这一组"浏览器会话特征"。实测(探针 bd-probe-like, 登录态 nav 正常、只读
    // has/like 也正常): 缺它们时写接口间歇性返回 -352「被风控拦截」/ -403「账号异常」。
    //
    // ★ 为什么这与"扫码登录"有关: 旧流程从浏览器 Profile 里直接拿整套 Cookie,
    //   天然带着这些; 新登录流程(2026-10 引入扫码/账密)只挑了 6 个存进 session.json,
    //   其余全丢 —— 于是"换了登录方式之后点赞就不行了", 而登录态本身是好的。
    //
    // 值全部可空: 老配置没有这些字段, 缺了就只带能带的(退回到改动前的行为, 不会更坏)。
    public string? BNut { get; set; }
    public string? Sid { get; set; }
    public string? BuvidFp { get; set; }
    public string? Blsid { get; set; }
}

/// <summary>
/// 一条"一键屏蔽 UP 主"规则(落盘用)。
/// Name 只用于面板显示/UID 缺失时的兜底匹配; Mid &gt; 0 时优先按 UID 命中, UP 改名也拦得住。
/// </summary>
public class BlockedUpEntry
{
    public string Name { get; set; } = "";
    public long Mid { get; set; }
}

/// <summary>应用设置</summary>
public class AppSettings
{
    public AppTheme ThemeMode { get; set; } = AppTheme.System;

    /// <summary>
    /// 播放器浮层配色(2026-12-13)。与 <see cref="ThemeMode"/> 独立, 理由见
    /// <see cref="Models.PlayerChromeTheme"/> 的说明。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// 老配置缺这个字段 ⇒ 保持初始化值 FollowApp ⇒ 行为与新增本设置项之前一致。
    /// </summary>
    public PlayerChromeTheme PlayerChromeTheme { get; set; } = PlayerChromeTheme.FollowApp;
    /// <summary>
    /// 播放器音量(0~100)。用户调过一次就记住, 之后打开的每个视频都用它 ——
    /// 这就是"音量继承"(2026-11-12 用户要求"调节音量以后下一个视频的音量也一样")。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int PlayerVolume { get; set; } = 80;

    /// <summary>
    /// 优先高音质音轨(默认开)。开启时取流请求会带上 fnval=4048,
    /// 并在有 Hi-Res 无损(30251)/杜比(30250)音轨时优先使用; 普通视频仍是 192K AAC。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool PreferHighQualityAudio { get; set; } = true;

    /// <summary>
    /// 播放器音质档位(2026-11-06 新增, 控制栏音质按钮)。
    /// Auto = 沿用"无损 &gt; 杜比 &gt; 192K &gt; 132K &gt; 64K"自动排序;
    /// 指定档位时只取那一档, 不可用则降级。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public AudioTier PreferredAudioTier { get; set; } = AudioTier.Auto;

    /// <summary>
    /// 音频重采样档位(2026-11-22 新增)。默认 Compat: 完全交给 libvlc 默认策略，
    /// 优先保证包括蓝牙耳机在内的设备稳定播放; 用户仍可主动选择 Auto 或 Speex。
    /// 老配置没有这个字段 ⇒ 反序列化保留 Compat ⇒ 新安装默认使用兼容模式。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public AudioResamplerMode AudioResamplerMode { get; set; } = AudioResamplerMode.Compat;

    /// <summary>
    /// 下次打开视频时自动跳到此前的观看进度(默认开)。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool AutoResume { get; set; } = true;

    /// <summary>打开新视频时先显示评论。老配置缺省为 false, 仍从简介页进入。</summary>
    public bool OpenVideoOnComments { get; set; }

    /// <summary>
    /// 是否在播放器信息栏显示「相关视频」(默认开)。
    ///
    /// ★ 关闭后播放器不再请求相关视频接口, 信息栏也不显示那一块 ——
    ///   给"只想看当前视频、不要推荐干扰"的用户一个入口, 同时省掉一次接口请求。
    /// ★ 老配置没有这个字段 ⇒ 属性初始化值 true, 行为与改动前一致。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool ShowRelatedVideos { get; set; } = true;

    /// <summary>
    /// 骨架屏占位动效档位(2026-12-13, 默认跟随系统)。
    ///
    /// ★ 三档而不是 bool: "跟随系统"是最重要的默认语义 —— 用户在 Windows 里已经关掉了
    ///   「动画效果」(辅助功能), 程序再强制播呼吸动画就是逆行。详见 <see cref="Models.SkeletonMotionMode"/>。
    /// ★ 老配置没有这个字段 ⇒ 反序列化保留 FollowSystem ⇒ 行为与新增本设置项之前一致
    ///   (之前根本没有骨架屏, 所以"跟随系统"就是最保守的默认)。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public SkeletonMotionMode SkeletonMotionMode { get; set; } = SkeletonMotionMode.FollowSystem;

    /// <summary>
    /// 播放器右侧详情栏左缘那条「展开/收起」把手是否显示(默认**开**)。
    ///
    /// ★ 它把详情栏(标题/UP 主/操作栏/简介或评论)铺满整个窗口、盖住视频,
    ///   适合"只看评论/只看简介"的场景; 不需要的人可以在这里关掉, 那条窄条就不再出现。
    /// ★ 关闭只影响**入口**, 不影响已经展开的状态: 用户已经点开的仍然能靠 Esc 收回,
    ///   避免"关掉开关后卡在展开态出不来"(见 PlayerWindow.ApplyInfoPanelState)。
    /// ★ 老配置没有这个字段 ⇒ 属性初始化值 true ⇒ 行为与改动前一致。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool ShowInfoExpandGrip { get; set; } = true;

    /// <summary>
    /// 点楼中楼预览框时直接打开「图文动态式」评论卡片(默认**关**)。
    ///
    /// ★ 默认关 = 保持原行为(点楼中楼在右侧信息栏展开评论详情)。
    /// ★ 开启后: 点楼中楼直接在覆盖播放器的卡片里看整层楼(与右栏详情同一套数据)。
    /// ★ 老配置没有这个字段 ⇒ false ⇒ 与改动前一致。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool ThreadClickOpensCard { get; set; }

    /// <summary>
    /// 自动连播(2026-11-19 新增, 默认**开**)。
    ///
    /// ★ 播完后自动播下一条: 多P 视频先接下一个 P, 再接合集/番剧的下一集,
    ///   都没有才接「相关视频」列表。
    ///   换片前有 5 秒倒计时, 随时可取消(见 Helpers/AutoPlayPolicy)。
    /// ★ 默认开(用户 2026-11-19 拍板): 这是"接着看"的主流程, 不想要的人在设置里关掉即可。
    /// ★ 老配置没有这个字段 ⇒ 反序列化保留初始化值 true ⇒ 与"默认开启"一致。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool AutoPlayNext { get; set; } = true;

    /// <summary>
    /// 字幕自动显示(2026-11-15 新增, 默认关)。开启后播放器加载到字幕轨就自动按上次语言起显。
    /// ★ 老配置缺这个字段 ⇒ false ⇒ 与"从未开启"一致, 不需要版本兼容。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool SubtitleEnabled { get; set; }

    /// <summary>
    /// 字幕语言偏好(lan 代码, 如 zh-Hans / ai-zh)。空串 = 未选过。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public string SubtitleLan { get; set; } = "";

    /// <summary>
    /// 字幕字号缩放(80~160, 默认 100)。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int SubtitleFontPercent { get; set; } = 100;

    /// <summary>
    /// 是否记住播放器窗口大小**和位置**(默认开)。关闭后播放器每次都用 XAML 默认尺寸并居中.
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool RememberPlayerWindowSize { get; set; } = true;

    /// <summary>上次播放器窗口宽度(DIP; 0 = 尚未记录, 用默认 1280)。范围由 SettingsStore 夹取。</summary>
    public int PlayerWindowWidth { get; set; }

    /// <summary>上次播放器窗口高度(DIP; 0 = 尚未记录, 用默认 760)。范围由 SettingsStore 夹取。</summary>
    public int PlayerWindowHeight { get; set; }

    /// <summary>
    /// 上次播放器窗口左上角坐标(2026-11-07 新增; DIP; null = 尚未记录, 保持 CenterScreen 居中)。
    /// ★ 用可空接: 老配置没有这个字段 ⇒ null, 恰好就是"没记过"的语义, 不需要版本兼容;
    ///   也不能用 0 哨兵 —— (0,0) 是合法坐标(多屏布局常见), 会把没记过误判成记在原点。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int? PlayerWindowLeft { get; set; }

    /// <summary>上次播放器窗口左上角的 Y(DIP; null = 尚未记录, 保持居中)。契约同 <see cref="PlayerWindowLeft"/>。</summary>
    public int? PlayerWindowTop { get; set; }

    /// <summary>
    /// 上次关闭播放器时窗口是否处于**常规最大化**状态(2026-12-01 新增, 默认 false)。
    ///
    /// ★ 只表示"常规最大化"—— 全屏(F)/铺满窗口/小窗/详情栏展开这些播放模式不算,
    ///   它们是临时观看态, 重开时仍按常规窗口恢复(见 PlayerWindow 的落盘/恢复逻辑)。
    /// ★ 与 RememberPlayerWindowSize 共用开关: 关掉窗口记忆时既不读也不写。
    /// ★ 老配置没有这个字段 ⇒ false ⇒ 与"上次不是最大化"一致, 不需要版本兼容。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool PlayerWindowMaximized { get; set; }

    // ------------------------------------------------------------ 主界面窗口几何(issue #98)

    /// <summary>
    /// 是否记住主界面窗口大小与位置(默认开)。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool RememberMainWindowPlacement { get; set; } = true;

    /// <summary>上次主界面窗口宽度(DIP; 0 = 尚未记录, 用默认 1280)</summary>
    public int MainWindowWidth { get; set; }

    /// <summary>上次主界面窗口高度(DIP; 0 = 尚未记录, 用默认 800)</summary>
    public int MainWindowHeight { get; set; }

    /// <summary>上次主界面窗口左上角的 X(DIP; null = 尚未记录, 保持居中)。契约同 <see cref="PlayerWindowLeft"/>。</summary>
    public int? MainWindowLeft { get; set; }

    /// <summary>上次主界面窗口左上角的 Y(DIP; null = 尚未记录, 保持居中)</summary>
    public int? MainWindowTop { get; set; }

    // ------------------------------------------------------------ 图片查看器窗口几何

    /// <summary>
    /// 上次图片查看器窗口的宽度(DIP; 0 = 尚未记录, 用 XAML 默认 1120)。
    ///
    /// ★ 为什么需要它(2026-12-13 用户报"每次打开图片查看器都是全屏, 不记忆大小"):
    ///   查看器原先在 XAML 里写死 `WindowState="Maximized"`, 而且**没有任何几何记忆** ——
    ///   于是每点开一张图都铺满屏幕, 用户缩到合适大小后关掉, 下次又是全屏。
    ///   这里与播放器/主界面用同一套 `Helpers.PlayerWindowPlacement` 规则收口。
    /// ★ 老配置没有这个字段 ⇒ 反序列化保留 0 ⇒ "没记过", 首开按 XAML 的 1120×760 居中,
    ///   不需要版本兼容代码。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int ImageViewerWindowWidth { get; set; }

    /// <summary>上次图片查看器窗口的高度(DIP; 0 = 尚未记录, 用 XAML 默认 760)。契约同 <see cref="ImageViewerWindowWidth"/>。</summary>
    public int ImageViewerWindowHeight { get; set; }

    /// <summary>
    /// 上次图片查看器窗口左上角的 X(DIP; null = 尚未记录, 保持 CenterOwner 居中)。
    /// ★ 用可空而不是 0 哨兵: (0,0) 是合法坐标(多屏布局常见), 必须能区分"没记过"。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int? ImageViewerWindowLeft { get; set; }

    /// <summary>上次图片查看器窗口左上角的 Y(DIP; null = 尚未记录, 保持居中)。契约同 <see cref="ImageViewerWindowLeft"/>。</summary>
    public int? ImageViewerWindowTop { get; set; }

    /// <summary>
    /// 上次关闭图片查看器时窗口是否处于最大化(默认 false)。
    ///
    /// ★ 与 <see cref="ImageViewerWindowWidth"/> 分开一个字段: 几何与状态是两次独立判断
    ///   (用户可能只拖了位置、或在最大化与常规之间切换而不改尺寸), 合并会让"尺寸没变"
    ///   把状态变化一起吞掉。
    /// ★ 老配置没有这个字段 ⇒ false ⇒ 与"上次不是最大化"一致, 不需要版本兼容。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool ImageViewerWindowMaximized { get; set; }

    // ------------------------------------------------------------ 鼠标侧键翻页

    /// <summary>
    /// 鼠标侧键是否用于「返回上一页 / 前进下一页」(默认开)。
    ///
    /// ★ 这是"总开关": 关闭后 XButton1 / XButton2(或用户改成的其它鼠标键)不再翻页,
    ///   但各方向已选的键会保留, 下次重新打开原样恢复(见 Helpers.SideKeyNavigationPolicy)。
    /// ★ 老配置没有这个字段 ⇒ 反序列化保留初始化值 true ⇒ 行为与新增本设置项之前一致。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool SideKeyNavigationEnabled { get; set; } = true;

    /// <summary>
    /// 「返回上一页」绑定的鼠标键 token(默认 XButton1 = 后侧键)。
    /// ★ 取值见 <see cref="Helpers.SideKeyButton"/>: XButton1 / XButton2 / Middle / None。
    /// ★ 老配置没有这个字段 ⇒ 保留初始化值 XButton1 ⇒ 与改动前一致。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public string SideKeyBackButton { get; set; } = "XButton1";

    /// <summary>
    /// 「前进下一页」绑定的鼠标键 token(默认 XButton2 = 前侧键)。契约同 <see cref="SideKeyBackButton"/>。
    /// </summary>
    public string SideKeyForwardButton { get; set; } = "XButton2";

    /// <summary>
    /// LibVLC 网络缓冲(毫秒)。控制流式播放的预读深度: 越小越省内存, 越大越抗网络抖动。
    /// 老配置没有这个字段 ⇒ 反序列化保持初始化值(1000, 与旧版全局值一致)。
    /// 手改成 0/越界值由 SettingsStore 读取时夹回 300~3000。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int NetworkCachingMs { get; set; } = 1000;

    /// <summary>
    /// 缓冲策略(true=自动按带宽挑值, false=手动用 NetworkCachingMs)。
    /// ★ 用可空类型接: JSON 反序列化分不清"老配置没这个字段"和"明确写了 false",
    ///   null(=字段不存在)要按"自动"处理 —— 那是新配置的默认(见 SettingsStore.AutoBufferPolicy)。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool? AutoBufferPolicy { get; set; }

    /// <summary>
    /// LibVLC 视频输出模块(见 <see cref="VideoOutputMode"/>; 0=自动)。
    /// ★ 老配置没有这个字段 ⇒ 反序列化得到 0 = 自动, 正是期望的默认。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致;
    ///   越界值由 SettingsStore 读取时回落 Auto。
    /// </summary>
    public VideoOutputMode VideoOutputMode { get; set; } = VideoOutputMode.Auto;

    /// <summary>
    /// 是否允许 libvlc 使用硬件解码(默认 true)。
    /// ★ 用可空类型接: 老配置没有这个字段 ⇒ null ⇒ 按 true(默认开)处理,
    ///   不需要版本兼容代码(与 <see cref="AutoBufferPolicy"/> 同一套理由)。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool? HardwareDecodingEnabled { get; set; }

    /// <summary>
    /// 上次用的搜索类别(见 <see cref="ContentKind"/>: 0=视频 1=直播间 2=番剧 3=UP主)。
    /// 存 int 而不是枚举本身: JSON 里枚举按数字走, 老配置没有这个字段时默认 0(视频),
    /// 与搜索页的初始类别一致。★ 取值范围由 SettingsStore.SearchKind 夹取。
    /// </summary>
    public int LastSearchKind { get; set; }

    /// <summary>
    /// 上次长按倍速(鼠标长按视频区 / 长按快进键)用到的档位(2026-11-28, issue #131)。
    ///
    /// ★ 只可能是 1.5 / 2 / 3 三档之一(见 Helpers/FastForwardSpeedPolicy.Steps)。
    ///   老配置没有这个字段 ⇒ 反序列化保留初始化值 2.0 ⇒ 与改动前"固定 2x 起步"一致;
    ///   手改坏的越界值由 SettingsStore 读取时过 FastForwardSpeedPolicy.Normalize 收敛。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public float FastForwardRate { get; set; } = Helpers.FastForwardSpeedPolicy.Default;

    /// <summary>
    /// 旧字段(仅用于**读取**老配置, 兼容用)。
    ///
    /// ★★★ 2026-10-06 起"窗口背景材质"合并成了**一个**选择器(无/亚克力/云母/云母Alt),
    ///   真正的开关是 <see cref="AcrylicMaterial"/>(None = 关); 这个 bool 已降级为**派生值**
    ///   (由材质算出来, 落盘时同步写一份, 免得用户回退旧版本时状态丢失)。
    ///   ⇒ 代码里**别再按它判断开关**, 一律用 AcrylicMaterial。
    /// </summary>
    public bool AcrylicBackground { get; set; }

    /// <summary>
    /// 亚克力背景透明度——浅色主题(默认 30, 可调 0~50, 范围见 SettingsStore.AcrylicOpacityLightMin)。
    /// 数值越小越透明, 越大越不透明。只影响"页面底/侧边栏"这两层的透明度, 不影响卡片/浮层等实色块。
    /// ★ 默认值/范围与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int AcrylicOpacityLight { get; set; } = 30;

    /// <summary>
    /// 亚克力背景透明度——深色主题(默认 50, 可调 30~70, 范围见 SettingsStore.AcrylicOpacityDarkMin)。
    /// 深色底本身就更暗, 默认稍不透明一档。
    /// </summary>
    public int AcrylicOpacityDark { get; set; } = 50;

    /// <summary>
    /// **窗口背景材质**(2026-10-06 起是唯一的开关 + 变体选择, 与云母/云母Alt 平级)。
    ///   · None(1)   = 不用任何材质(普通纯色背景) —— 这就是"关闭"
    ///   · Mica(2)   = 云母(不透明, 只采样壁纸)
    ///   · Acrylic(3)= 亚克力(半透明磨砂, 实时透出桌面)
    ///   · MicaAlt(4)= 云母 Alt
    ///
    /// ★★★ 为什么是**可空**的: 老配置里根本没有这个字段, 而枚举默认值恰好是 None ——
    ///   那样就分不清"老用户(该按旧 bool 推导)"和"新用户显式选了无材质"。
    ///   可空之后: null = 老配置(缺字段, 走迁移), 有值 = 新配置。
    /// ★ 枚举值直接等于 DWMSBT_*, 见 <see cref="BackdropMaterial"/>。
    /// </summary>
    public BackdropMaterial? AcrylicMaterial { get; set; }

    /// <summary>
    /// 卡片页每行显示几列(0 = 自动, 按窗口宽度算)。范围见 Helpers/CardWall.FixedColumnsMin/Max。
    /// ★ 作用于**所有**卡片页(首页/历史/收藏/搜索/分区/稍后再看/关注/个人空间), 它们共用同一套卡片墙。
    /// </summary>
    public int CardColumns { get; set; }

    /// <summary>
    /// 「动态」页右栏的排版: false = 动态卡(单列: 头像 + 发布时间 + 视频), true = 卡片墙(多列网格)。
    ///
    /// ★ 默认 false(动态卡): 用户 2026-10-15 要求"右侧不要全是视频卡片, 要有视频结合时间和
    ///   头像的卡片"; 卡片墙是留给他按需切回去的那一档, 而不是默认档。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool FollowCardWall { get; set; }

    /// <summary>
    /// 软件缩放百分比(80~150, 默认 100)。把整个界面按比例放大/缩小, 与系统 DPI 无关。
    /// 范围见 Helpers/UiScale.MinPercent/MaxPercent。
    /// </summary>
    public int UiScalePercent { get; set; } = 100;

    /// <summary>
    /// 界面**文字**缩放百分比(85~140, 默认 110)。只放大字号与行距, 控件/间距/图片不动 ——
    /// 与上面的「软件缩放」是两件不同的事(那个整窗按比例放大)。
    /// 范围与默认值见 Helpers/UiTextScale.MinPercent/MaxPercent/DefaultPercent。
    /// ★ 老配置没有这个字段 ⇒ 反序列化保持初始化值 110 ⇒ 直接落到新的默认档,
    ///   不需要版本兼容代码。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int UiTextScalePercent { get; set; } = 110;

    /// <summary>
    /// 多行文本的行距倍率(85~150, 默认 100 = 用 Helpers/UiTextScale.LineHeightRatio)。
    /// 与字号缩放共用同一本令牌字典, 但**独立可调**: 有人只想让字大、不想更松。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int UiLineSpacingPercent { get; set; } = 100;

    /// <summary>
    /// 鼠标滚轮速度百分比(100 = 与系统默认一格的距离相同, 默认 250 = 2.5 倍)。
    /// 只放大"一格滑多远", 弹簧平滑由 Helpers/WheelScroll 统一施加。
    /// 范围见 Helpers/WheelScroll.MinPercent/MaxPercent。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public int WheelSpeedPercent { get; set; } = 250;

    /// <summary>
    /// 自定义**下载/缓存位置**(空串 = 用默认的系统「下载」文件夹)——
    /// 下载的视频(.mp4)与"图片另存为"都存到这里, 设置页那一行与离线缓存页显示的就是它。
    /// ★ 2026-10-11 由 <c>CacheRoot</c> 改名而来: 用户理解的"缓存位置"是"下载的视频存哪",
    ///   而封面图/短视频合流那些内部缓存用户看不见也不需要管, 已固定留在 %LocalAppData%。
    /// ★ 旧配置里的 <c>CacheRoot</c> 值**不迁移**(见 SettingsStore.Load 的兼容读取) ——
    ///   那条值过去指向用户数据目录下的 imgcache/vcache, 与"下载目录"语义完全不同,
    ///   拿来当下载目录会让已下好的视频"凭空消失"在设置页的显示里。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public string DownloadDir { get; set; } = "";

    /// <summary>
    /// 下载时随包保存弹幕(默认开)。写成 B 站兼容 XML, 与视频同目录、同名。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// 老配置缺这个字段 ⇒ 保持 true, 与新增本设置项之前(只下音视频)相比只多一个附属文件。
    /// </summary>
    public bool DownloadSaveDanmaku { get; set; } = true;

    /// <summary>
    /// 下载时随包保存字幕(默认开)。写成 SRT, 每条字幕轨一个文件。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool DownloadSaveSubtitles { get; set; } = true;

    /// <summary>
    /// 下载保存格式(默认合并 MP4)。老配置缺这个字段 ⇒ MuxedMp4, 行为与改动前一致。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public DownloadOutput DownloadOutput { get; set; } = DownloadOutput.MuxedMp4;

    /// <summary>弹幕开关(全局, 播放器不再提供弹幕按钮)</summary>
    public bool DanmakuEnabled { get; set; } = true;

    /// <summary>弹幕显示区域占比(25~100, 单位: 画面高度百分比)</summary>
    public int DanmakuAreaPercent { get; set; } = 25;

    /// <summary>弹幕智能屏蔽(过滤超长/刷屏弹幕, 降低卡顿)</summary>
    public bool DanmakuSmartFilter { get; set; } = true;

    /// <summary>
    /// 彩色弹幕。接口给的颜色非白时按原色渲染; 关掉之后所有弹幕统一白色。
    /// 默认开 —— 彩色弹幕是 B 站的既定玩法, 不看颜色等于丢信息。
    /// </summary>
    public bool DanmakuColorful { get; set; } = true;

    /// <summary>
    /// 弹幕关键词屏蔽规则 —— **2026-11-05 已删除**。
    /// ★ 老配置里还留着这条字段, 反序列化会直接忽略(未知成员不报错), 不需要迁移代码。
    /// </summary>

    /// <summary>
    /// 弹幕是否带**半透明圆角胶囊底衬**(2026-11-05 新增)。
    ///
    /// ★ 背景: 2026-10-07 用户要求去掉弹幕的长方形底衬(纯文字更清爽), 底衬被整个删掉,
    ///   但纯白字压在明亮画面上会看不清 —— 这次把底衬作为**可选项**加回来。
    /// ★ 2026-12-14 用户定稿默认配置: **关**(默认改用「重墨」描边, 不再垫胶囊)。
    /// ★ 与 <see cref="AppSettings.DanmakuPillBackground"/> 的**读写契约**, 两处必须一致。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保持属性初始化值(自动落到默认(关)), 不需要版本兼容。
    /// </summary>
    public bool DanmakuPillBackground { get; set; } = false;

    /// <summary>
    /// 弹幕文字的墨色效果(2026-12-14 新增): 重墨 / 描边 / 45°投影 / 关。
    ///
    /// ★ 默认「重墨」—— 属性初始化值引用 DanmakuTextEffects.Default, 所以老配置缺这个字段时
    ///   反序列化正好落到需求默认值, 不需要版本兼容代码; 已经显式存过档位的用户保持原选择。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public Helpers.DanmakuTextEffect DanmakuTextEffect { get; set; } = Helpers.DanmakuTextEffects.Default;

    /// <summary>
    /// 弹幕类型过滤(只显示勾选的类型)。四个独立开关而不是位标志: 界面上就是四个胶囊按钮,
    /// 位运算每次都要拆合容易写错; 存 JSON 时 bool 可读、老配置缺字段自动拿默认值。
    /// 默认全部 true —— 过滤是减法功能, 默认不该动用户能看到的弹幕。
    /// </summary>
    public bool DanmakuFilterScroll { get; set; } = true;

    /// <summary>固定弹幕(顶部/底部)</summary>
    public bool DanmakuFilterFixed { get; set; } = true;

    /// <summary>彩色弹幕(按颜色过滤; 与 DanmakuColorful 的"是否上色"是两件事)</summary>
    public bool DanmakuFilterColorful { get; set; } = true;

    /// <summary>高级弹幕(mode 7 高级 / 8 代码 / 9 BAS)</summary>
    public bool DanmakuFilterAdvanced { get; set; } = true;

    /// <summary>
    /// 弹幕不透明度(20~100)。★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**,
    /// 两处必须一致 —— 老配置缺这个字段时靠属性初始化值拿到 80, 不需要版本兼容。
    /// </summary>
    public int DanmakuOpacityPercent { get; set; } = 80;

    /// <summary>弹幕字号倍率(50~300)。与 SettingsStore 同名属性是读写契约。</summary>
    public int DanmakuFontScalePercent { get; set; } = 100;

    /// <summary>弹幕速度档位(0 最慢 ~ 4 最快)。与 SettingsStore 同名属性是读写契约。</summary>
    public int DanmakuSpeedLevel { get; set; } = 2;

    // ------------------------------------------------------------ 列表屏蔽(FilterService)

    /// <summary>
    /// 按标题屏蔽的关键词(手打, 包含匹配)。多个词用空格 / 逗号分隔。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public string FilterTitleKeyword { get; set; } = "";

    /// <summary>按 UP 主屏蔽的关键词(手打, 包含匹配)。与 SettingsStore 同名属性是读写契约。</summary>
    public string FilterUpKeyword { get; set; } = "";

    /// <summary>
    /// 卡片右键"屏蔽此 UP 主"加的一键规则。精确同名 + UID(见 FilterService)。
    /// 存 Name/Mid 两个字段而不是一个拼接串: UP 改名后 UID 仍然有效,
    /// 面板里又需要昵称给人看。★ 与 SettingsStore 同名属性是读写契约。
    /// </summary>
    public List<BlockedUpEntry> FilterBlockedUps { get; set; } = new();

    /// <summary>卡片右键"屏蔽此标题"加的一键规则(标题完全相同才命中)。</summary>
    public List<string> FilterBlockedTitles { get; set; } = new();

    /// <summary>
    /// 默认画质(qn)。用户在设置页**开始播放前**预先选定的清晰度档位,
    /// 每次起播都用它取流; 该档拿不到时自动降级(见 ApiClient.GetPlayUrlAsync)。
    /// 默认取 QualityPreference.DefaultQn(1080P) —— 与新增本设置项之前播放器里
    /// 写死的 qn=80 一致, 老用户升级后起播画质不变。
    /// </summary>
    public int PreferredQualityQn { get; set; } = QualityPreference.DefaultQn;

    /// <summary>
    /// 首页「推荐」tab 的算法来源(网页版 / App 端)。默认网页版。
    /// 老配置缺这个字段时保持初始化值, 自动落到 Web。
    /// </summary>
    public RecommendSource RecommendSource { get; set; } = RecommendSource.Web;

    /// <summary>
    /// 是否启用"跳过赞助片段"(SponsorBlock)。
    ///
    /// ★ **默认关**: 开启后每条视频的 BV 号都会被发到社区服务端(bsb.prts.cc 等镜像节点),
    /// 等于把"你在看什么"告诉第三方。这是真实的隐私代价, 必须由用户明确选择。
    ///
    /// (属性初始化就是 false —— 老配置缺这个字段时会保持初始化值, 自动落到"关"。)
    /// </summary>
    public bool SponsorBlockEnabled { get; set; }

    /// <summary>
    /// 要跳过的片段类别(逗号分隔, 存服务端的 category 原值)。
    /// 默认只勾"赞助广告" —— 那是这个功能的立身之本; 片头片尾/离题等属于个人口味, 交给用户自己开。
    /// 存字符串而不是位标志: 类别以后可能增删, 位标志会像枚举重排那样错位。
    /// </summary>
    public string SponsorBlockCategories { get; set; } = SponsorCategories.Sponsor;

    /// <summary>
    /// 主题色(强调色)。空串 = 用默认的 B 站粉(见 <see cref="Helpers.ThemeService.DefaultAccent"/>),
    /// 非空时是 `#RRGGBB` 形式。
    ///
    /// 为什么默认空串而不是直接存 "#FB7299": 默认色以后可能会调, 空串表示"跟着默认走",
    /// 老配置(没这个字段 → 空串)自动落到默认值, 用户显式选过的颜色才被记住。
    /// </summary>
    public string AccentColor { get; set; } = "";

    /// <summary>
    /// 界面字体(2026-11-14 新增)。空串 = 默认字体栈; 普通字体名 = 系统已安装字体;
    /// "file:目录名" = 导入的字体文件(存在 %LocalAppData%\BiliDesk\fonts 下)。
    /// 存储语义与清洗见 Helpers.UiFont。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// 老配置缺这个字段 ⇒ 空串 ⇒ 默认字体, 不需要版本兼容。
    /// </summary>
    public string UiFontFamily { get; set; } = "";

    /// <summary>
    /// 快捷键覆盖项(2026-11-28 新增): key = 操作 id(如 "player.mute"), value = 组合键
    /// (规范格式 "Ctrl+Shift+K")。
    ///
    /// ★ **只存改过的项**: 没出现的 id 一律用 Models/ShortcutCatalog 里的默认键 ——
    ///   这样以后新增快捷键、或调整默认键时, 老配置不会被莫名其妙地改写。
    /// ★ 空串 = 用户主动"清空绑定"(该操作不响应键盘), 与"没出现过"(使用默认键)是两件事,
    ///   所以清空必须留下这条记录, 不能直接删除。
    /// ★ 读取时的清洗见 Helpers.ShortcutMap.Build: 未知 id / 非法键 / 系统保留组合 /
    ///   互相冲突的项都会被丢掉, 脏配置不会变成"设置页显示 A、实际按出来是 B"。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public Dictionary<string, string>? Shortcuts { get; set; }

    /// <summary>
    /// 关闭主窗口时最小化到托盘(默认 true)。
    /// 关掉之后点右上角关闭键就是真的退出程序, 不再收到托盘里。
    /// 属性初始化就是 true —— 老配置缺这个字段时会保持初始化值, 于是"默认打开"自动成立。
    /// </summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// 用户已看过设置向导的标记(2026-12-13)。空串 = 从没看过, 非空 = 看过。
    ///
    /// ★ 只记"看过没有", 不记版本号: 向导对任何版本都是同一份, 是否再弹与版本无关。
    /// ★ 落盘键名沿用历史字段名 <c>OnboardingSeenVersion</c> —— 老配置里存的版本号读进来仍然非空,
    ///   等价于"看过", 所以升级上来的用户不会因为改名又被弹一次。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("OnboardingSeenVersion")]
    public string OnboardingSeen { get; set; } = "";

    /// <summary>
    /// 点击链接时用系统默认浏览器打开(默认 false = 用应用内置浏览器)。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// 老配置缺这个字段时保持初始化值 false, 行为与新增本设置项之前一致。
    /// </summary>
    public bool OpenLinksInExternalBrowser { get; set; }

    /// <summary>
    /// 启动后自动检查更新(默认 true)。
    /// 检查是匿名的 GitHub Releases 请求, 不带任何账号信息; 关掉后仍可在设置页手动检查。
    /// 老配置缺这个字段时保持初始化值 ⇒ "默认打开"自动成立, 不需要版本号兼容。
    /// </summary>
    public bool AutoCheckUpdate { get; set; } = true;

    /// <summary>解析后的生效镜像前缀（空=直连），由开关+预设+自定义地址计算；UpdateChecker 只读它</summary>
    public string UpdateMirror { get; set; } = "";

    /// <summary>是否启用更新镜像(默认 false = 直连 GitHub)</summary>
    public bool UpdateMirrorEnabled { get; set; }

    /// <summary>镜像预设: gh-proxy / 自定义（ghfast、ghproxy 实测不可用, 2026-11-29 移除）</summary>
    public string UpdateMirrorPreset { get; set; } = "gh-proxy";

    /// <summary>自定义镜像地址(仅预设=自定义时生效; 支持前缀或含 {url} 的模板)</summary>
    public string UpdateMirrorCustom { get; set; } = "";

    /// <summary>
    /// 用户点过「跳过此版本」的版本号(如 "1.2.0")。空 = 没跳过任何版本。
    /// 只对**自动**检查生效: 手动点「检查更新」说明用户就是想看, 一样会弹窗。
    /// </summary>
    public string SkippedVersion { get; set; } = "";

    /// <summary>
    /// 上一次「自动检查更新失败」提示窗弹出的时间(UTC)。空 = 从未提示过。
    /// 仅用于节流(24 小时内不再重复弹, 见 Helpers.UpdateFailurePolicy);
    /// ★ 与 Services/SettingsStore.cs 的同名属性是读写契约, 两处必须一致。
    /// </summary>
    public DateTimeOffset? LastUpdateFailureNoticeUtc { get; set; }

    /// <summary>
    /// 免登录 1080P(默认 true)。
    ///
    /// 未登录时在取流请求里补上 try_look + 四个 dm_img_* 设备指纹参数, 把匿名可见的
    /// 清晰度从 360P/480P 提到 720P/1080P —— 做法与参数依据见 ApiClient.ApplyTryLook。
    ///
    /// 默认 true 与 PiliPlus 一致: 只影响"未登录"这一种状态, 已登录用户按账号等级取流,
    /// 这个开关对它们没有任何作用(ApplyTryLook 会直接跳过)。
    /// 老配置缺这个字段时保持初始化值 ⇒ "默认打开"自动成立, 不需要版本号兼容。
    /// </summary>
    public bool NoLogin1080P { get; set; } = true;

    /// <summary>
    /// 是否开启**崩溃转储**(2026-11-28 新增, 默认关)。
    ///
    /// 原生层崩溃(libvlc 里的 0xc0000005)不是 .NET 异常, 全局兜底处理器一次都跑不到,
    /// errors.txt 里一个字都没有 —— 只能靠 minidump 定位(见 Services/CrashDumpService)。
    /// 老配置缺这个字段 ⇒ false ⇒ 默认关, 不需要版本兼容。
    /// ★ 与 Services/SettingsStore.cs 的同名属性是**读写契约**, 两处必须一致。
    /// </summary>
    public bool CrashDumpEnabled { get; set; }

    /// <summary>
    /// 视频线路(CDN)选择策略。默认**跟随服务端** ——
    /// 换 host 后部分线路的持续吞吐/抖动更差, 用户侧表现为播放中卡顿反而更多;
    /// 跟随服务端用接口原样返回的线路最稳。
    /// ★ 2026-11-21: "自动测速"已删除, 只剩 跟随服务端 / 手动指定。
    ///   旧配置里的 Auto 由 SettingsStore.ApplySanitized 归一成 ServerDefault。
    /// 详见 Services/CdnService.cs。
    /// </summary>
    public CdnSelectMode CdnMode { get; set; } = CdnSelectMode.ServerDefault;

    /// <summary>
    /// 手动模式下选定的 CDN Id(见 Models.CdnOption.All)。
    /// 存 Id 而不是 host: B 站换域名时 Id 不变, 老配置才不会失效。
    /// 读配置时用 CdnOption.ById 校验, 已下线的 Id 会被清成空串(退回跟随服务端)。
    /// </summary>
    public string CdnManualId { get; set; } = "";

    /// <summary>
    /// 屏蔽 PCDN(点对点分发)。默认开 —— PCDN 拿其他用户的带宽做节点, 速度不稳定;
    /// 实测同一档清晰度常规 CDN 吞吐高一倍以上。
    /// </summary>
    public bool BlockPcdn { get; set; } = true;
}
