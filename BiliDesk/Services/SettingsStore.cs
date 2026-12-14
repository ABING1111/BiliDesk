using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>应用设置存储(settings.json)</summary>
public class SettingsStore
{
    public static SettingsStore Instance { get; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    public AppTheme ThemeMode { get; set; } = AppTheme.System;

    /// <summary>
    /// 播放器浮层(控制栏 / 弹层 / 气泡 / OSD / 小窗栏)的配色(2026-12-13, 默认跟随应用主题)。
    ///
    /// ★ 与 <see cref="ThemeMode"/> 独立: 播放器浮层压在视频画面上, 可读性场景与界面不同 ——
    ///   有人要"深色界面 + 深色控制栏", 也有人要"亮色界面 + 浅色控制栏"。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留初始化值 FollowApp ⇒ 行为与新增前一致。
    /// ★ 与 <see cref="Models.AppSettings.PlayerChromeTheme"/> 是读写契约, 两处必须一致。
    /// </summary>
    public PlayerChromeTheme PlayerChromeTheme { get; set; } = PlayerChromeTheme.FollowApp;

    /// <summary>
    /// 窗口背景材质的**可选定值**(设置页那四个胶囊; 顺序就是界面顺序)。
    /// ★ 把"无"放在第一个: 它等价于以前的"亚克力开关关掉", 用户一眼能找到关闭项。
    /// </summary>
    public static readonly BackdropMaterial[] MaterialChoices =
    {
        BackdropMaterial.None, BackdropMaterial.Acrylic, BackdropMaterial.Mica, BackdropMaterial.MicaAlt
    };

    /// <summary>
    /// 当前背景材质(2026-10-06 起是**唯一**的开关+变体选择, 四种平级)。
    /// ★ 是否启用材质 = <c>AcrylicMaterial != None</c>。
    /// </summary>
    public BackdropMaterial AcrylicMaterial { get; set; } = BackdropMaterial.None;

    /// <summary>
    /// 是否启用了背景材质(由材质派生, 不再单独存储)。
    /// ★ 保留它是因为有多处旧调用点读这个语义; 一律由 <see cref="AcrylicMaterial"/> 算出来,
    ///   保证两者**不可能**不一致(以前是两个独立字段, 迟早对不上)。
    /// </summary>
    public bool AcrylicBackground => AcrylicMaterial != BackdropMaterial.None;

    /// <summary>
    /// 亚克力透明度——浅色主题的**可调范围**(用户 2026-10-06 定: 0~50)。
    ///
    /// ★ 语义: 这就是**页面底的不透明度** —— 0% 等于页面底全透(桌面直接透出来, 文字压在壁纸上),
    ///   50% 等于一半实色。数值越小越透、亚克力感越强。
    /// ★ 为什么两端不做成 0~100: 上限 100% 时页面底完全不透明, 亚克力一点都看不见,
    ///   等于白开了这个开关; 所以上限收到 50, 保证"在任何可调位置都看得出亚克力"。
    /// ★★★ **下限 0 是这个设计的核心**(2026-10-17 回归教训, 别再改):
    ///   "亚克力"这个材质的**全部意义就是半透明**。上一轮我为了修"发脏",
    ///   在 ApplyAcrylicSurfaces 里给亚克力加了一个"不透明度下限 0.70" ——
    ///   结果亚克力直接变成不透明材质, 用户当场反馈"亚克力现在不透明了"。
    ///   ⇒ **绝对不要**在这里面再加任何下限/上限/映射把用户的选择往中间拉:
    ///     滑杆给多少, 页面底就该是多少(双叠由 ThemeService.ToOverlayAlpha 反解)。
    ///     "发闷/显脏"要用**颜色**解决(把灰换成白), 不能用"提高不透明度"解决。
    /// ★ 范围只写在这里一处: Load 的兜底、setter 的夹取、设置页滑杆的上下限、默认值
    ///   **全部**引用它, 免得以后有人只改一处(会出现"滑杆能拉但存不进去", 或默认值落在范围外
    ///   导致滑杆被顶死在端点)。
    /// </summary>
    public const int AcrylicOpacityLightMin = 0;
    /// <inheritdoc cref="AcrylicOpacityLightMin"/>
    public const int AcrylicOpacityLightMax = 50;

    /// <summary>
    /// 亚克力透明度——深色主题的可调范围(30~70)。整体比浅色高一档:
    /// 深色底本来就暗, 压太低会和壁纸糊在一起、分不出层次。
    /// </summary>
    public const int AcrylicOpacityDarkMin = 30;
    /// <inheritdoc cref="AcrylicOpacityDarkMin"/>
    public const int AcrylicOpacityDarkMax = 70;

    /// <summary>
    /// 亚克力背景透明度——浅色主题(默认 30, 可调 0~50)。数值越小越透明, 越大越不透明。
    /// 只影响"页面底/侧边栏"这两层的透明度, 不影响卡片/浮层等实色块。
    /// ★ 默认 30 是历史沿用值: 亚克力这套最早写死的就是 0x4D(≈30%), 观感验证过。
    /// </summary>
    public int AcrylicOpacityLight { get; set; } = 30;

    /// <summary>
    /// 亚克力背景透明度——深色主题(默认 50, 可调 30~70)。深色主题取区间中值:
    /// 深色底不透明度给太低会整片发糊, 给太高又会盖掉壁纸的层次。
    /// </summary>
    public int AcrylicOpacityDark { get; set; } = 50;

    /// <summary>
    /// 卡片页每行显示几列(0 = 自动, 按窗口宽度算)。
    ///
    /// ★ 为什么要给用户定死列数的能力: 自动列数是"按宽度尽量塞", 在宽屏上会一直加到 6~8 列、
    ///   每张卡很小; 用户可能就想固定 4 列。所以给一个"我就要 N 列"的选项(0 保持原有自动行为)。
    /// ★ 范围与夹取见 <see cref="Helpers.CardWall.FixedColumnsMin"/> —— 只写在那里一处。
    /// </summary>
    public int CardColumns { get; set; }

    /// <summary>
    /// 「动态」页右栏的排版(2026-10-15 新增): false = 动态卡(单列, 头像+发布时间+视频),
    /// true = 卡片墙(多列网格)。默认动态卡, 见 AppSettings 的同名属性。
    ///
    /// ★ 这是**用户偏好**: 点一次切换就记住, 重启/切页回来还是他选的那档 ——
    ///   与"卡片列数"同一类(改了立刻落盘, 不跟着片源/页面走)。
    /// </summary>
    public bool FollowCardWall { get; set; }

    /// <summary>
    /// 软件缩放百分比(默认 100 = 不缩放)。范围见 <see cref="Helpers.UiScale.MinPercent"/>。
    ///
    /// ★ 与"系统 DPI 缩放"是两件事: 那个由 Windows 管、作用于所有程序;
    ///   这个是本程序自己按百分比缩放界面(给"系统 125% 但还想再大一点"这类需求用)。
    /// </summary>
    public int UiScalePercent { get; set; } = 100;

    /// <summary>
    /// 界面**文字**缩放百分比(默认 110)。只放大字号与行距, 控件/间距/图片不动。
    /// 范围/默认值见 <see cref="Helpers.UiTextScale"/> —— 只写在那里一处。
    ///
    /// ★ 与上面的 <see cref="UiScalePercent"/> 是**两件事**, 别合并:
    ///   那个是整窗按比例放大(LayoutTransform, 字与控件一起变), 这个只动文字。
    ///   用户抱怨"字小"时真正要的是这个 —— 整窗放大会把一屏的条目数一起减掉。
    /// ★ 与 Models/AppSettings.UiTextScalePercent 是**读写契约**, 两处必须一致。
    /// </summary>
    public int UiTextScalePercent { get; set; } = Helpers.UiTextScale.DefaultPercent;

    /// <summary>
    /// 多行文本的行距倍率(默认 100)。与字号缩放共用同一本令牌字典, 但独立可调。
    /// ★ 与 Models/AppSettings.UiLineSpacingPercent 是**读写契约**, 两处必须一致。
    /// </summary>
    public int UiLineSpacingPercent { get; set; } = Helpers.UiTextScale.DefaultLineSpacing;

    /// <summary>
    /// 鼠标滚轮速度百分比(默认 250 = 系统默认每格距离的 2.5 倍, 100 = 与原生相同)。
    /// 范围/默认值见 <see cref="Helpers.WheelScroll"/> —— 只写在那里一处。
    ///
    /// ★ 与"条目滚动"无关: 虚拟化列表按条滚, 保持引擎原生(见 Helpers/WheelScroll 的说明)。
    /// ★ 它不是"改个资源"那种轻量变更: 生效值落在 WheelScroll 的静态字段上,
    ///   滚轮事件里直接读, 所以这里只需要同步一次 + 落盘。
    /// </summary>
    public int WheelSpeedPercent { get; set; } = Helpers.WheelScroll.DefaultPercent;

    /// <summary>
    /// **自定义下载/缓存位置**(空串 = 用默认的系统「下载」文件夹)。
    /// 下载的视频与"图片另存为"都存到这里(见 <see cref="AppPaths.DownloadDir"/>)。
    /// ★ 2026-10-11 由 <c>CacheRoot</c> 改名而来, 语义从"内部缓存根"改成"下载目录"
    ///   —— 用户理解的"缓存位置"就是"下载的视频存哪"(见 AppPaths.DownloadDir 的说明)。
    /// ★ 内部缓存(imgcache/vcache)不再暴露, 固定在 <see cref="AppPaths.DataDir"/>。
    /// ★ 读取时一律过 <see cref="AppPaths.NormalizeDir"/> 校验: 目录不存在/非法路径
    ///   就让下载回落默认目录, 而不是把脏路径带到下游去抛异常。
    /// </summary>
    public string DownloadDir { get; set; } = "";

    /// <summary>
    /// 下载时是否随包保存弹幕(默认开)。与 <see cref="Models.AppSettings.DownloadSaveDanmaku"/>
    /// 是读写契约; 下载窗的勾选默认值来自这里。
    /// </summary>
    public bool DownloadSaveDanmaku { get; set; } = true;

    /// <summary>下载时是否随包保存字幕(默认开)。</summary>
    public bool DownloadSaveSubtitles { get; set; } = true;

    /// <summary>下载保存格式: 0 = 合并 MP4(默认), 1 = 音视频分轨。</summary>
    public DownloadOutput DownloadOutput { get; set; } = DownloadOutput.MuxedMp4;

    /// <summary>弹幕开关(全局)</summary>
    public bool DanmakuEnabled { get; set; } = true;

    /// <summary>弹幕显示区域占比(25~100)</summary>
    public int DanmakuAreaPercent { get; set; } = 25;

    /// <summary>弹幕智能屏蔽</summary>
    public bool DanmakuSmartFilter { get; set; } = true;

    /// <summary>彩色弹幕(关掉则统一白色)</summary>
    public bool DanmakuColorful { get; set; } = true;

    /// <summary>
    /// 弹幕关键词屏蔽 —— **2026-11-05 已删除**。
    ///
    /// ★ 字段本身**保留在存储层**(不再读取/写入)是为了老配置不报错: settings.json 里
    ///   还留着这条, 反序列化时多一个字段不会出错, 直接忽略即可。
    ///   真正删掉的是"生效链路"(设置项 + 播放器过滤分支 + 解析器)。
    /// </summary>

    /// <summary>
    /// 弹幕类型过滤: 只显示勾选的类型(滚动/固定/彩色/高级)。
    ///
    /// ★ 为什么用"四个 bool"而不是一个位标志/枚举串:
    ///   · 界面上就是四个独立开关(截图里的胶囊按钮), 位运算每次都要拆合, 容易写错;
    ///   · 存 JSON 时 bool 可读、老配置缺字段自动拿默认值, 不需要版本兼容代码;
    ///   · 与 DanmakuColorful 那种"单项开关"语义一致 —— 新增一类只要加一个 bool。
    /// ★ 默认全部显示(true): 过滤是"减法"功能, 默认不该动用户能看到的弹幕。
    /// </summary>
    public bool DanmakuFilterScroll { get; set; } = true;

    /// <summary>固定弹幕(顶部/底部)</summary>
    public bool DanmakuFilterFixed { get; set; } = true;

    /// <summary>彩色弹幕(与"彩色弹幕"显示开关不同: 这里是从过滤角度决定"要不要放行")</summary>
    public bool DanmakuFilterColorful { get; set; } = true;

    /// <summary>高级弹幕(mode 7 高级 / 8 代码 / 9 BAS)</summary>
    public bool DanmakuFilterAdvanced { get; set; } = true;

    /// <summary>弹幕不透明度(20~100)。★ 缺这条时白字压在亮画面上完全看不见</summary>
    public int DanmakuOpacityPercent { get; set; } = 80;

    /// <summary>弹幕字号(缩放百分比, 50~300)。★ 与泳道高联动, 见 DanmakuLaneRatio</summary>
    public int DanmakuFontScalePercent { get; set; } = 100;

    /// <summary>
    /// 弹幕速度档位(0 最慢 ~ 4 最快)。
    ///
    /// ★ 为什么用**整数档位**而不是"倍数/百分比":
    ///   B 站客户端也是档位(慢/较快/适中/快/极快), 而弹幕的横穿时长直接决定
    ///   同一条泳道能不能塞下两条(见 AllocateRollingLane 的追尾校验)。
    ///   存成百分比看着更"精确", 但换算出来的秒数会出现 7.7s 这种值,
    ///   滑杆每动一格观感几乎不变, 用户只会觉得"滑块失灵"。
    ///   整数档 → 一一对应的秒数, 改动幅度看得见。
    /// 升序: 档位越大越快。
    /// </summary>
    public int DanmakuSpeedLevel { get; set; } = 2;

    /// <summary>
    /// 弹幕是否带**半透明圆角胶囊底衬**(2026-11-05 新增)。
    ///
    /// ★ 背景: 2026-10-07 用户要求去掉弹幕的长方形底衬(纯文字更清爽), 底衬被整个删掉。
    ///   但纯白字压在明亮画面上会看不清 —— 这次把它作为**可选项**加回来。
    /// ★ 2026-12-14 用户定稿默认配置: **关**(默认改用「重墨」描边, 不再垫胶囊)。
    /// ★ 与 AppSettings.DanmakuPillBackground 是**读写契约**, 两处必须一致。
    /// ★ 老配置缺这个字段 → 反序列化保持属性初始化值 → 自动落到默认(关), 不需要版本兼容。
    /// </summary>
    public bool DanmakuPillBackground { get; set; } = false;

    /// <summary>
    /// 弹幕文字的墨色效果(2026-12-14 新增): 重墨 / 描边 / 45°投影 / 关。
    ///
    /// ★ 默认「重墨」: 初始化值引用 DanmakuTextEffects.Default ⇒ 老配置缺字段时反序列化
    ///   保留初始化值, 自动落到默认, 不需要版本兼容代码。
    /// ★ 与 AppSettings.DanmakuTextEffect 是**读写契约**, 两处必须一致。
    /// </summary>
    public DanmakuTextEffect DanmakuTextEffect { get; set; } = DanmakuTextEffects.Default;

    // ------------------------------------------------------------ 列表屏蔽(FilterService)

    /// <summary>按标题屏蔽的关键词(包含匹配, 空格/逗号分隔)。与 AppSettings 同名属性是读写契约。</summary>
    public string FilterTitleKeyword { get; set; } = "";

    /// <summary>按 UP 主屏蔽的关键词(包含匹配)。与 AppSettings 同名属性是读写契约。</summary>
    public string FilterUpKeyword { get; set; } = "";

    /// <summary>一键屏蔽的 UP 主(精确同名 + UID)。与 AppSettings 同名属性是读写契约。</summary>
    public List<BlockedUpEntry> FilterBlockedUps { get; set; } = new();

    /// <summary>一键屏蔽的标题(完全相同才命中)。与 AppSettings 同名属性是读写契约。</summary>
    public List<string> FilterBlockedTitles { get; set; } = new();

    /// <summary>
    /// 默认画质(qn)。用户在设置页**开始播放前**预先选定的清晰度,
    /// 之后每次点开视频/换集都用它起播; 该档不可用时自动降级(见 ApiClient.GetPlayUrlAsync)。
    /// ★ 默认取 <see cref="QualityPreference.DefaultQn"/>(1080P) —— 与新增本设置项之前
    ///   播放器里写死的 qn=80 一致, 老用户升级后起播画质不变。
    /// 老配置没有这个字段 → 反序列化保持属性初始化值 → 自动落到默认档。
    /// </summary>
    public int PreferredQualityQn { get; set; } = QualityPreference.DefaultQn;

    /// <summary>
    /// 首页「推荐」用哪套算法: 网页版(wbi/index/top/feed/rcmd) 或
    /// App 端(app.bilibili.com/x/v2/feed/index)。
    ///
    /// ★ 默认网页版: App 端接口按历史实测对第三方客户端可能返回更通用的内容,
    ///   保持 Web 为默认不会让老用户升级后突然换一套推荐池。用户可在设置页切换。
    /// </summary>
    public RecommendSource RecommendSource { get; set; } = RecommendSource.Web;

    /// <summary>是否启用"跳过赞助片段"(默认关, 原因见 AppSettings.SponsorBlockEnabled)</summary>
    public bool SponsorBlockEnabled { get; set; }

    /// <summary>要跳过的片段类别(逗号分隔的服务端 category 原值)</summary>
    public string SponsorBlockCategories { get; set; } = SponsorCategories.Sponsor;

    /// <summary>
    /// 主题色(强调色)的 `#RRGGBB`。空 = 用默认的 B 站粉。
    /// 老配置没有这个字段 → 反序列化保持初始化值(空串) → 自动落到默认色。
    /// </summary>
    public string AccentColor { get; set; } = "";

    /// <summary>
    /// 界面字体(2026-11-14 新增)。存储语义(单字段 + 哨兵):
    /// 空串 = 默认字体栈; 普通字体名 = 系统已安装字体; "file:目录名" = 导入的字体文件。
    /// 详见 Helpers.UiFont 的类注释。
    /// ★ 与 <see cref="Models.AppSettings.UiFontFamily"/> 是读写契约, 两处必须一致。
    /// 老配置没有这个字段 → 反序列化保持初始化值(空串) → 自动落到默认字体。
    /// </summary>
    public string UiFontFamily { get; set; } = "";

    /// <summary>
    /// 快捷键覆盖项(2026-11-28 新增): 操作 id → 规范组合键; 空串 = 主动清空绑定。
    /// 未出现的 id = 使用 ShortcutCatalog 的默认键。
    /// ★ 读盘时由 <see cref="Helpers.ShortcutMap.Build"/> 清洗(未知 id / 非法键 /
    ///   系统保留组合 / 冲突项一律丢弃), 所以这里的键值永远是"能直接拿去匹配"的。
    /// ★ 与 <see cref="Models.AppSettings.Shortcuts"/> 是读写契约, 两处必须一致。
    /// </summary>
    public Dictionary<string, string> Shortcuts { get; set; } = new();

    /// <summary>关闭主窗口时是否最小化到托盘。
    ///
    /// 默认 **true**: 点右上角关闭键只是把窗口收进托盘(进程继续跑, 双击托盘图标恢复),
    /// 要真正退出得走托盘右键菜单的「退出」。这是用户在 2026-09-24 明确要求的行为 ——
    /// 但必须给一个关掉的入口: 有一部分用户不接受"点了关闭程序还在后台跑"。
    /// </summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// 用户**已看过**设置向导的标记（空串 = 从没看过，非空 = 看过）。
    ///
    /// ★ 2026-12-13 起**不再存版本号**：只记"看过没有"，与版本无关（用户要求"任意版本都用同一个向导"）。
    /// ★ 落盘键名仍是历史字段名 <c>OnboardingSeenVersion</c>（见 Models.AppSettings.OnboardingSeen 上的
    ///   JsonPropertyName）—— 老配置里的版本号字符串读进来仍然非空，等价于"看过"，不需要迁移。
    /// ★ 与 <see cref="Models.AppSettings.OnboardingSeen"/> 是读写契约，两处必须一致。
    /// </summary>
    public string OnboardingSeen { get; set; } = "";

    /// <summary>
    /// 是否需要弹设置向导：没看过就弹，看过就不再弹（不看版本号，见 OnboardingCatalog.IsDue）。
    /// </summary>
    public bool NeedsOnboarding => Models.OnboardingCatalog.IsDue(OnboardingSeen);

    /// <summary>标记已看过并同步落盘（关掉向导 = 完成，点 × / Esc / 末页按钮都走这里）。</summary>
    public void MarkOnboardingSeen()
    {
        if (!NeedsOnboarding) return;
        OnboardingSeen = Models.OnboardingCatalog.SeenMarker;
        // ★ 同步落盘：向导随时会被关掉，异步写盘排在"下次启动之后"就等于没写。
        SaveNow();
    }

    /// <summary>
    /// 点击正文里的链接时用系统默认浏览器打开。
    ///
    /// 默认 **false**(用应用内置浏览器): 内置 WebView2 共用登录态, 打开 B 站页面不用再登录。
    /// 但有些用户更想要系统浏览器(插件 / 下载 / 密码管理都在那边), 所以给一个开关。
    /// 只影响 <see cref="LinkLauncher.OpenWebBrowser"/> 的入口; 内置浏览器里的
    /// "在浏览器中打开"按钮始终走系统浏览器, 不受它影响。
    /// ★ 2026-12-13 起 B 站视频 / 番剧 / 直播链接**不经过这个开关**: 它们由
    ///   <see cref="BiliMediaRouter"/> 直接在应用内播放(见 <see cref="LinkLauncher.OpenInBrowser"/>)。
    /// ★ 与 <see cref="Models.AppSettings.OpenLinksInExternalBrowser"/> 是读写契约。
    /// </summary>
    public bool OpenLinksInExternalBrowser { get; set; }

    /// <summary>启动后自动检查更新(默认开; 关掉后仍可在设置页手动检查)</summary>
    public bool AutoCheckUpdate { get; set; } = true;

    /// <summary>解析后的生效镜像前缀(空 = 直连 GitHub), 由开关+预设+自定义地址计算</summary>
    public string UpdateMirror { get; set; } = "";

    /// <summary>是否启用更新镜像(默认 false = 直连 GitHub)</summary>
    public bool UpdateMirrorEnabled { get; set; }

    /// <summary>镜像预设: gh-proxy / 自定义（ghfast、ghproxy 实测不可用, 2026-11-29 移除）</summary>
    public string UpdateMirrorPreset { get; set; } = "gh-proxy";

    /// <summary>自定义镜像地址(仅预设=自定义时生效; 支持前缀或含 {url} 的模板)</summary>
    public string UpdateMirrorCustom { get; set; } = "";

    /// <summary>用户点过「跳过此版本」的版本号(空 = 没跳过; 只影响自动检查, 见 UpdateChecker.AutoCheckAsync)</summary>
    public string SkippedVersion { get; set; } = "";

    /// <summary>
    /// 上一次「自动检查更新失败」提示窗弹出的时间(UTC); 空 = 从未提示过。
    /// 只用于失败提示的 24 小时节流(见 Helpers.UpdateFailurePolicy), 不影响其它逻辑。
    /// ★ 与 Models/AppSettings 的同名属性是读写契约。
    /// </summary>
    public DateTimeOffset? LastUpdateFailureNoticeUtc { get; set; }

    /// <summary>
    /// 免登录 1080P(默认开)。未登录时给取流请求补 try_look + dm_img_* 四件套,
    /// 把匿名可见清晰度从 360P/480P 提到 720P/1080P —— 依据见 ApiClient.ApplyTryLook。
    /// </summary>
    public bool NoLogin1080P { get; set; } = true;

    /// <summary>
    /// 是否开启**崩溃转储**(2026-11-28 新增)。
    ///
    /// ★ 为什么需要它: 用户报的"窗口冻住 → 进程消失"是原生层崩溃(典型是 libvlc 里的
    ///   0xc0000005), 那不是 .NET 异常, 我们的兜底处理器一次都不会跑 ——
    ///   errors.txt 里一个字都没有, 事件查看器也只有一句"应用程序错误"。
    ///   开了转储, 原生崩溃时会写出一个 minidump, 拿到它就能直接看到崩在哪条原生调用上
    ///   (见 <see cref="CrashDumpService"/>)。
    ///
    /// ★ 默认**关**: 崩溃时写转储要占磁盘(约 300KB)也会拖慢崩溃处理,
    ///   而绝大多数用户不会遇到这类问题。遇到"必现的卡死"时再打开即可。
    /// ★ 这个开关是"用户意图"的记录; 真正落地要装上进程内的异常处理器
    ///   (见 <see cref="ApplyCrashDumpSetting"/>)。
    /// ★ 与 <see cref="Models.AppSettings.CrashDumpEnabled"/> 是读写契约。
    /// </summary>
    public bool CrashDumpEnabled { get; set; }

    // ----------------- CDN(线路)设置 -----------------
    // 详见 Models/CdnOption.cs 与 Services/CdnService.cs

    /// <summary>
    /// 线路选择策略(默认跟随服务端)。
    /// ★ 2026-11-21: "自动测速"已删除, 只剩 跟随服务端 / 手动指定。
    ///   旧配置里的 Auto 由 <see cref="ApplySanitized"/> 归一成 ServerDefault。
    /// </summary>
    public CdnSelectMode CdnMode { get; set; } = CdnSelectMode.ServerDefault;

    /// <summary>手动模式下选定的 CDN Id(见 CdnOption.All; 空/失效时退回跟随服务端)</summary>
    public string CdnManualId { get; set; } = "";

    /// <summary>
    /// 屏蔽 PCDN(点对点分发)。默认**开** —— PCDN 拿其他用户的带宽做节点,
    /// 速度不稳定且对他人有影响; 实测同一档清晰度常规 CDN 吞吐高一倍以上。
    /// </summary>
    public bool BlockPcdn { get; set; } = true;

    /// <summary>
    /// 播放器音量(0~100), 跨视频继承 —— 调一次, 之后打开的每个视频都是这个音量。
    ///
    /// ★ 为什么不做"关窗即还原成 80": 用户的音量偏好是**长期**的(有人常年 30%, 有人常年
    ///   满格), 每个视频都要重调一遍纯属折腾。0 也照样存 —— 那是用户主动静音的,
    ///   下次打开还该是静音(与"静音键"的语义一致)。
    /// ★ 与 <see cref="Models.AppSettings.PlayerVolume"/> 是读写契约, 两处必须一致。
    /// </summary>
    public int PlayerVolume { get; set; } = 80;

    /// <summary>
    /// 上次长按倍速(鼠标长按视频区 / 长按快进键)用到的档位(2026-11-28, issue #131)。
    ///
    /// ★ 与 <see cref="Models.AppSettings.FastForwardRate"/> 是读写契约, 两处必须一致。
    /// ★ 只可能是 1.5 / 2 / 3 三档之一: 写入走 <see cref="SetFastForwardRate"/>
    ///   (先 Normalize 再存), 读取由 ApplySanitized 过 FastForwardSpeedPolicy.Normalize。
    ///   手改配置写成 2.5 也不会流进播放器, 否则 OSD 的三个档位胶囊会一个都不亮。
    /// </summary>
    public float FastForwardRate { get; set; } = Helpers.FastForwardSpeedPolicy.Default;

    /// <summary>
    /// 优先高音质音轨(默认开)。开启后取流请求带 fnval=4048,
    /// 有 Hi-Res 无损 / 杜比音轨时优先选它们; 普通视频仍回落到 192K AAC。
    /// 与 <see cref="Models.AppSettings.PreferHighQualityAudio"/> 是读写契约。
    /// </summary>
    public bool PreferHighQualityAudio { get; set; } = true;

    /// <summary>
    /// 播放器音质档位(2026-11-06, 控制栏音质按钮)。
    /// 与 <see cref="Models.AppSettings.PreferredAudioTier"/> 是读写契约。
    /// </summary>
    public AudioTier PreferredAudioTier { get; set; } = AudioTier.Auto;

    /// <summary>
    /// 音频重采样档位(2026-11-22 新增)。默认 Compat: 完全交给 libvlc 默认策略，
    /// 优先保证播放兼容性与稳定性; 已有配置中的合法选择保持不变。
    /// 与 <see cref="Models.AppSettings.AudioResamplerMode"/> 是读写契约。
    /// </summary>
    public AudioResamplerMode AudioResamplerMode { get; set; } = AudioResamplerMode.Compat;

    /// <summary>
    /// 下次打开视频时自动跳到此前的观看进度(默认开)。
    /// 关闭后仍然记录进度, 只是不自动跳转 —— 给"想从头再看一遍"的用户留一个入口。
    /// </summary>
    public bool AutoResume { get; set; } = true;

    /// <summary>打开新视频时先显示评论。播放器在换稿件时读取, 不切换当前正在看的标签。</summary>
    public bool OpenVideoOnComments { get; set; }

    /// <summary>
    /// 是否在播放器信息栏显示「相关视频」(默认开)。
    ///
    /// ★ 关闭后: 播放器不请求 /x/web-interface/archive/related, 信息栏也不显示那一块。
    ///   相关视频是后台补充信息, 关掉不影响正在播放的视频本身。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留属性初始化值 true ⇒ 行为与改动前一致。
    /// ★ 与 <see cref="Models.AppSettings.ShowRelatedVideos"/> 是读写契约。
    /// </summary>
    public bool ShowRelatedVideos { get; set; } = true;

    /// <summary>
    /// 骨架屏占位动效档位(2026-12-13, 默认跟随系统)。
    ///
    /// ★ FollowSystem 读的是 <c>SystemParameters.ClientAreaAnimation</c>, 与项目里
    ///   已有的系统动效判据一致(见 ImagePreviewWindow.AnimateSlideAsync)。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留 FollowSystem ⇒ 与新增本设置项之前一致。
    /// ★ 与 <see cref="Models.AppSettings.SkeletonMotionMode"/> 是读写契约。
    /// </summary>
    public SkeletonMotionMode SkeletonMotionMode { get; set; } = SkeletonMotionMode.FollowSystem;

    /// <summary>
    /// 播放器右侧详情栏左缘那条「展开/收起」把手是否显示(默认**开**)。
    ///
    /// ★ 关掉之后那条 14×88 的窄条不再出现(详情栏仍是常规的 400 宽),
    ///   给"从来不展开详情栏"的用户一个干净的右栏。
    /// ★ 关闭只影响**入口**: 已经处于展开态的窗口保持原状, 由 Esc 或重新打开开关处理 ——
    ///   否则用户会在"展开态 + 把手消失"的情况下找不到出口。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留属性初始化值 true ⇒ 行为与改动前一致。
    /// ★ 与 <see cref="Models.AppSettings.ShowInfoExpandGrip"/> 是读写契约。
    /// </summary>
    public bool ShowInfoExpandGrip { get; set; } = true;

    /// <summary>
    /// 点楼中楼预览框时直接打开评论卡片(默认**关**)。
    /// ★ 行为在点击那一刻读本属性, 无需广播事件(改完立即生效)。
    /// ★ 与 <see cref="Models.AppSettings.ThreadClickOpensCard"/> 是读写契约。
    /// </summary>
    public bool ThreadClickOpensCard { get; set; }

    /// <summary>
    /// 自动连播(2026-11-19 新增, 默认**开**)。
    ///
    /// ★ 播完后自动播下一条: 多P 视频先接下一个 P, 再接合集/番剧的下一集,
    ///   都没有才接「相关视频」列表。
    ///   换片前有 5 秒倒计时, 随时可取消(见 Helpers/AutoPlayPolicy)。
    /// ★ 关闭相关视频显示时, 播放器**仍然**会取一次相关视频 —— 那是连播的固定队列,
    ///   只是不往信息栏里显示。所以"关掉推荐"与"关掉连播"是两件事。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留初始化值 true ⇒ 与"默认开启"一致。
    /// ★ 与 <see cref="Models.AppSettings.AutoPlayNext"/> 是读写契约。
    /// </summary>
    public bool AutoPlayNext { get; set; } = true;

    /// <summary>
    /// 字幕: 有字幕的视频自动显示(默认**关** —— 字幕是"有人要"的增强功能, 默认开会对
    /// "只看画面"的用户多一层遮挡; 想要的用户在播放器点一次 CC 就记住了)。
    /// ★ 老配置缺这个字段 ⇒ false ⇒ 与"从未开启"一致, 不需要版本兼容。
    /// ★ 与 <see cref="Models.AppSettings.SubtitleEnabled"/> 是读写契约。
    /// </summary>
    public bool SubtitleEnabled { get; set; }

    /// <summary>字幕语言偏好(lan 代码)。空串 = 还没选过, 自动选轨走 PickPreferred 的默认序。</summary>
    /// <summary>★ 与 <see cref="Models.AppSettings.SubtitleLan"/> 是读写契约。</summary>
    public string SubtitleLan { get; set; } = "";

    /// <summary>字幕字号(缩放百分比, 80~160)。默认 100。★ 与 <see cref="Models.AppSettings.SubtitleFontPercent"/> 是读写契约。</summary>
    public int SubtitleFontPercent { get; set; } = 100;

    /// <summary>字幕字号的合法下限(与播放器弹层滑杆的 Minimum 保持一致, 别各写一个)</summary>
    public const int SubtitleFontMinPercent = 80;

    /// <summary>字幕字号的合法上限</summary>
    public const int SubtitleFontMaxPercent = 160;

    /// <summary>
    /// 是否记住播放器窗口大小**和位置**(默认开)。
    ///
    /// ★ 关掉后: 播放器每次打开都用 XAML 里的默认 1280×760 并按 CenterScreen 居中,
    ///   也不再写盘 —— 给"不想让窗口被上次操作影响"的用户一个干净入口(多显示器/演示场景常见)。
    /// ★ 位置记忆(2026-11-07 新增)与大小共用这一个开关: 用户的心智是同一件事 ——
    ///   "我摆好的窗口, 下次打开还是那样", 大小归大小、位置归位置拆成两个开关反而难解释。
    /// ★ 会记住**常规最大化**状态(2026-12-01): "最大化后直接关掉、下次还是最大化" 是用户的
    ///   合理预期(此前重开总会退回常规窗口, 用户报为"最大化后窗口大小没记住")。但全屏(F)/
    ///   铺满窗口/小窗/详情栏展开这些**播放模式**仍不记 —— 它们是临时观看态, 不该带到下次。
    /// </summary>
    public bool RememberPlayerWindowSize { get; set; } = true;

    /// <summary>上一次播放器窗口的宽度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int PlayerWindowWidth { get; set; }

    /// <summary>上一次播放器窗口的高度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int PlayerWindowHeight { get; set; }

    /// <summary>
    /// 上一次播放器窗口左上角的 X(DIP; null = 还没记过, 保持 CenterScreen 居中)。
    /// ★ 用可空而不是 0 哨兵: (0,0) 本身是合法坐标(多屏布局里常见), 必须能区分"没记过"。
    /// </summary>
    public int? PlayerWindowLeft { get; set; }

    /// <summary>上一次播放器窗口左上角的 Y(DIP; null = 还没记过, 保持 CenterScreen 居中)</summary>
    public int? PlayerWindowTop { get; set; }

    /// <summary>
    /// 上次关闭播放器时窗口是否处于**常规最大化**状态(2026-12-01 新增, 默认 false)。
    /// ★ 只记常规最大化; 全屏/铺满窗口/小窗/详情栏展开不算(那些是临时观看态)。
    /// ★ 与 <see cref="RememberPlayerWindowSize"/> 共用开关: 关掉窗口记忆时既不读也不写。
    /// ★ 与 <see cref="Models.AppSettings.PlayerWindowMaximized"/> 是读写契约。
    /// </summary>
    public bool PlayerWindowMaximized { get; set; }

    // ------------------------------------------------------------ 主界面窗口几何(issue #98)

    /// <summary>
    /// 是否记住**主界面**窗口大小与位置(2026-11-20, issue #98; 默认开)。
    /// ★ 与播放器的开关**独立**: 用户可能只想让播放器记忆、主界面固定, 反之亦然;
    ///   合并成一个开关会让"我只想改播放器"变成两边一起变。
    /// ★ 同样不记最大化状态: 那是临时态, 不该带到下一次启动。
    /// </summary>
    public bool RememberMainWindowPlacement { get; set; } = true;

    /// <summary>上一次主界面窗口的宽度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int MainWindowWidth { get; set; }

    /// <summary>上一次主界面窗口的高度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int MainWindowHeight { get; set; }

    /// <summary>上一次主界面窗口左上角的 X(DIP; null = 还没记过, 保持 CenterScreen 居中)。契约同 <see cref="PlayerWindowLeft"/>。</summary>
    public int? MainWindowLeft { get; set; }

    /// <summary>上一次主界面窗口左上角的 Y(DIP; null = 还没记过, 保持 CenterScreen 居中)</summary>
    public int? MainWindowTop { get; set; }

    // ------------------------------------------------------------ 图片查看器窗口几何

    /// <summary>
    /// 上一次图片查看器窗口的宽度(DIP; 0 = 还没记过, 用 XAML 默认 1120)。
    /// ★ 与 <see cref="Models.AppSettings.ImageViewerWindowWidth"/> 是读写契约。
    /// </summary>
    public int ImageViewerWindowWidth { get; set; }

    /// <summary>上一次图片查看器窗口的高度(DIP; 0 = 还没记过, 用 XAML 默认 760)。契约同上。</summary>
    public int ImageViewerWindowHeight { get; set; }

    /// <summary>上一次图片查看器窗口左上角的 X(DIP; null = 还没记过, 保持 CenterOwner 居中)。契约同 <see cref="PlayerWindowLeft"/>。</summary>
    public int? ImageViewerWindowLeft { get; set; }

    /// <summary>上一次图片查看器窗口左上角的 Y(DIP; null = 还没记过, 保持居中)</summary>
    public int? ImageViewerWindowTop { get; set; }

    /// <summary>
    /// 上次关闭图片查看器时窗口是否处于最大化(默认 false)。
    /// ★ 与几何分开存: 尺寸与状态是两次独立判断, 合并会让"尺寸没变"吞掉状态变化
    ///   (与 <see cref="PlayerWindowMaximized"/> 同一套理由)。
    /// ★ 与 <see cref="Models.AppSettings.ImageViewerWindowMaximized"/> 是读写契约。
    /// </summary>
    public bool ImageViewerWindowMaximized { get; set; }

    // ------------------------------------------------------------ 鼠标侧键翻页

    /// <summary>
    /// 鼠标侧键是否用于「返回上一页 / 前进下一页」(默认开)。
    /// ★ 与 <see cref="Models.AppSettings.SideKeyNavigationEnabled"/> 是读写契约。
    /// </summary>
    public bool SideKeyNavigationEnabled { get; set; } = true;

    /// <summary>
    /// 「返回上一页」绑定的鼠标键 token(默认 XButton1)。
    /// ★ 与 <see cref="Models.AppSettings.SideKeyBackButton"/> 是读写契约。
    /// </summary>
    public string SideKeyBackButton { get; set; } = SideKeyNavigationPolicy.DefaultBackToken;

    /// <summary>
    /// 「前进下一页」绑定的鼠标键 token(默认 XButton2)。
    /// ★ 与 <see cref="Models.AppSettings.SideKeyForwardButton"/> 是读写契约。
    /// </summary>
    public string SideKeyForwardButton { get; set; } = SideKeyNavigationPolicy.DefaultForwardToken;

    /// <summary>主界面窗口记忆尺寸的合法下限(与 MainWindow.xaml 的 MinWidth/MinHeight 一致)</summary>
    public const int MainWindowMinWidth = 840;

    /// <inheritdoc cref="MainWindowMinWidth"/>
    public const int MainWindowMinHeight = 660;

    /// <summary>播放器窗口记忆尺寸的合法下限(与 PlayerWindow 的 FillWindowMin 一致, 防止存入不可用的小窗)</summary>
    public const int PlayerWindowMinWidth = 320;

    /// <inheritdoc cref="PlayerWindowMinWidth"/>
    public const int PlayerWindowMinHeight = 200;

    /// <summary>播放器窗口记忆尺寸的上限: 手改配置可能塞进离谱值, 挡住避免下次开到屏幕外</summary>
    public const int PlayerWindowMaxWidth = 10000;

    /// <inheritdoc cref="PlayerWindowMaxWidth"/>
    public const int PlayerWindowMaxHeight = 10000;

    /// <summary>
    /// 播放器窗口记忆坐标的绝对值上限。真实多屏布局的虚拟桌面坐标远到不了这个量级
    /// (±32768 是 Win32 坐标的硬边界), 它只用来拦手改配置塞进的离谱值。
    /// </summary>
    public const int PlayerWindowPosLimit = 100000;

    /// <summary>
    /// 图片查看器窗口记忆尺寸的合法下限(与 ImagePreviewWindow.xaml 的 MinWidth/MinHeight 一致)。
    /// ★ 上限直接复用播放器那组(<see cref="PlayerWindowMaxWidth"/> / <see cref="PlayerWindowMaxHeight"/>)
    ///   与 <see cref="PlayerWindowPosLimit"/>: 两个窗口的合法区间本来就一样, 各写一份只会漂移。
    /// </summary>
    public const int ImageViewerWindowMinWidth = 480;

    /// <inheritdoc cref="ImageViewerWindowMinWidth"/>
    public const int ImageViewerWindowMinHeight = 340;

    /// <summary>
    /// LibVLC 的网络缓冲(毫秒)。
    ///
    /// ★ 2026-10-30 实测(探针 bd-probe-startcfix, 同一路 DASH):
    ///   `:network-caching=300` 与 `3000` 的"时间开始推进"分别是 1.07s / 0.96s ——
    ///   在**起播阶段几乎测不出差别**(缓存是按网络速度灌的, 不是按播放速度等)。
    ///   它真正影响的是**播放中的抗抖动余量**: 值越小越省内存/延迟低, 越大越能扛网络抖动。
    ///   所以默认保持旧的 1000 不动(不拿卡顿风险换一个测不出来的收益), 只把它开放给用户调。
    /// ★ 只对网络流生效; 按媒体加 `:network-caching=`, 改完下一条视频生效,
    ///   不需要重建 LibVLC 实例(全局值见 VlcCore.Get, 作为没有媒体选项时的兜底)。
    /// ★ 越界值(手改配置)由 <see cref="SettingsStore"/> 读取时夹回范围内。
    /// </summary>
    public int NetworkCachingMs { get; set; } = 1000;

    /// <summary>网络缓冲可选下限: 再低在丢包链路上会频繁卡顿</summary>
    public const int NetworkCachingMinMs = 300;

    /// <summary>网络缓冲可选上限: 弱网兜底档</summary>
    public const int NetworkCachingMaxMs = 3000;

    /// <summary>网络缓冲的默认值(与 1.3.2 及之前的全局值一致)</summary>
    public const int NetworkCachingDefaultMs = 1000;

    /// <summary>
    /// 缓冲策略(2026-11-01 新增): 自动按带宽/码率挑缓冲值, 还是手动用固定值。
    ///
    /// ★ 默认**自动**: 决策依据见 Services/BufferPolicy.cs —— 实测(探针 bd-probe-startcfix)
    ///   缓冲值对起播几乎无影响, 真正影响的是播放中的抗抖动余量, 而"该留多少余量"
    ///   恰恰取决于网络状况: 固定 1000ms 在快线上浪费内存与延迟, 在慢线上又不够扛抖动。
    ///   最坏情况(测速失败/没测过)自动档回落 1000, 与旧默认一致 —— 风险面极小。
    ///   想要完全旧行为的用户切到"手动"即可(那档恒用 NetworkCachingMs)。
    /// </summary>
    public bool AutoBufferPolicy { get; set; } = true;

    /// <summary>设置缓冲策略并落盘</summary>
    public void SetAutoBufferPolicy(bool auto)
    {
        if (AutoBufferPolicy == auto) return;
        AutoBufferPolicy = auto;
        Save();
    }

    /// <summary>
    /// LibVLC 的视频输出模块(2026-11-20, issue #98)。
    ///
    /// ★ 默认 <see cref="Models.VideoOutputMode.Auto"/>: 让 libvlc 自己挑(Windows 上通常 direct3d11)。
    /// ★ 为什么把它做成设置: 用户报"启动后首次打开视频, NVIDIA App 的叠加层弹出来,
    ///   像是被识别成游戏"。叠加层挂在"创建了 D3D 交换链"的进程上, 而这条链路由 vout 插件决定;
    ///   OpenGL 输出通常不创建 DXGI 交换链, 可作为规避手段。本机没有 NVIDIA App 无法复现,
    ///   所以只提供**可切换 + 可回退**, 不声称已根除(它是 NVIDIA 侧的行为)。
    /// ★ LibVLC 是进程级单例: 运行中改这项不生效, 必须重启应用(设置页的 Hint 会写明)。
    /// </summary>
    public VideoOutputMode VideoOutputMode { get; set; } = VideoOutputMode.Auto;

    /// <summary>设置视频输出模块并落盘(未定义的值回落 Auto)</summary>
    public void SetVideoOutputMode(VideoOutputMode mode)
    {
        if (!Enum.IsDefined(typeof(VideoOutputMode), mode)) mode = VideoOutputMode.Auto;
        if (VideoOutputMode == mode) return;
        VideoOutputMode = mode;
        Save();
    }

    /// <summary>
    /// 是否允许硬件解码(默认开)。2026-11-22, issue #119。
    ///
    /// ★ 为什么要暴露给用户: 打包的 libvlc 3.0.24 在 NVIDIA 上有一个已知缺陷 ——
    ///   暂停再恢复后 d3d11va 的输出视图池可能耗尽, 画面永久停在最后一帧而音频继续
    ///   (上游 3.0.25 才修, 见 VoutFreezePolicy 的说明)。项目会先自动检测并用软解重建,
    ///   这里给用户一个**永久**规避手段; 软解更吃 CPU, 所以默认仍然开启硬解。
    /// ★ 它按 Media 级 `:avcodec-hw=none` 生效(见 PlayerWindow.PlayMedia), 不需要重启应用,
    ///   但只影响**下一次起播**的 input。
    /// </summary>
    public bool HardwareDecodingEnabled { get; set; } = true;

    /// <summary>设置是否允许硬件解码并落盘</summary>
    public void SetHardwareDecodingEnabled(bool enabled)
    {
        if (HardwareDecodingEnabled == enabled) return;
        HardwareDecodingEnabled = enabled;
        Save();
    }

    /// <summary>
    /// 上次用的搜索类别(见 <see cref="Models.ContentKind"/>: 0=视频 1=直播间 2=番剧 3=UP主)。
    ///
    /// ★ 为什么要记住它(2026-11-12 用户报"番剧依然无法被搜索"):
    ///   从首页搜索框发起搜索时, 搜索页用的是**默认类别(视频)** —— 于是搜"咒术回战"
    ///   出来的是视频, 一条番剧都没有, 用户看到的就是"番剧搜不到"。
    ///   而切到「番剧」tab 后同一关键词立刻能搜到(实测 4 条), 所以真正缺的是
    ///   "记住用户上次停在哪个类别", 让他不必每次手动切。
    /// ★ 与 <see cref="Models.AppSettings.LastSearchKind"/> 是读写契约, 两处必须一致。
    /// </summary>
    public ContentKind SearchKind { get; set; } = ContentKind.Video;

    /// <summary>设置搜索类别并落盘(越界值回落视频)</summary>
    public void SetSearchKind(ContentKind kind)
    {
        if (!Enum.IsDefined(typeof(ContentKind), kind)) kind = ContentKind.Video;
        if (SearchKind == kind) return;
        SearchKind = kind;
        Save();
    }

    /// <summary>
    /// 改"首页推荐用哪套算法"并落盘。
    /// 变了才广播 <see cref="RecommendSourceChanged"/> —— 重复选中同一项不该触发首页重拉。
    /// </summary>
    public void SetRecommendSource(RecommendSource source)
    {
        if (!Enum.IsDefined(typeof(RecommendSource), source)) source = RecommendSource.Web;
        if (RecommendSource == source) return;
        RecommendSource = source;
        Save();
        RecommendSourceChanged?.Invoke();
    }

    /// <summary>
    /// 设置播放器音量并落盘。0~100 之外的值被夹回范围内(老配置可能存着越界值)。
    /// </summary>
    public void SetPlayerVolume(int volume)
    {
        var v = Math.Clamp(volume, 0, 100);
        if (PlayerVolume == v) return;
        PlayerVolume = v;
        Save();
    }

    /// <summary>
    /// 记住长按倍速的档位并落盘(2026-11-28, issue #131)。
    ///
    /// ★ 先过 <see cref="Helpers.FastForwardSpeedPolicy.Normalize"/>: 调用方只应该传三档之一,
    ///   但这里再收一次, 保证落盘的值**永远**是 OSD 能高亮的档位(配置被手改也不会出现
    ///   "三档全暗"或"标着 1.0x 却在 2x 播")。
    /// ★ 长按期间每切一次档就写一次: 写在长按开始/结束那个点都会漏 ——
    ///   结束点可能因为关窗/换片/失焦而走不到(Save 是异步合并写, 频繁调用也只落最后一次)。
    /// </summary>
    public void SetFastForwardRate(float rate)
    {
        var r = Helpers.FastForwardSpeedPolicy.Normalize(rate);
        if (Math.Abs(FastForwardRate - r) < 0.001f) return;
        FastForwardRate = r;
        Save();
    }

    /// <summary>窗口尺寸是否落在可接受的闭区间内(0 表示"尚未记录", 由调用方单独处理)</summary>
    private static bool IsValidPlayerWindowSize(int value, int min, int max)
        => value >= min && value <= max;

    /// <summary>
    /// 窗口坐标是否可用。多屏布局允许负坐标(副屏在主屏左侧/上方), 所以只设绝对值上限,
    /// 不做"必须为正"这类误杀; 两个坐标要么都要, 要么都不要 —— 半新半旧的位置记了等于没记。
    /// </summary>
    private static bool IsValidPlayerWindowPos(int? x, int? y)
        => x.HasValue && y.HasValue
        && Math.Abs(x.Value) <= PlayerWindowPosLimit
        && Math.Abs(y.Value) <= PlayerWindowPosLimit;

    /// <summary>
    /// 改"是否记住播放器窗口大小"并落盘。
    /// 关掉时保留已记录的值(下次再开还能沿用), 只是不再读取/写入 ——
    /// 用户重新打开开关不会突然回到默认尺寸。
    /// </summary>
    public void SetRememberPlayerWindowSize(bool value)
    {
        if (RememberPlayerWindowSize == value) return;
        RememberPlayerWindowSize = value;
        Save();
    }

    /// <summary>
    /// 记录播放器窗口大小**和位置**并落盘(只在"记住窗口大小"开着时生效)。
    /// ★ 调用方传的是 DIP, 这里四舍五入成整数: JSON 里不要出现 1279.999999 这种噪声。
    /// ★ 越界/异常值直接忽略, 不写盘 —— 宁可沿用上一次的好值, 也不要把坏值存进去。
    ///   尺寸有效但坐标异常时仍保存尺寸; 坐标异常**沿用旧坐标**而不是清空:
    ///   典型场景是"窗口按记忆位置打开、用户没拖动就关闭", 此时 WPF 的 Left/Top 可能还是
    ///   NaN 没采到值 —— 那说明位置和上次一模一样, 沿用即可, 清成 null 会让位置记忆丢失。
    /// </summary>
    public void SetPlayerWindowPlacement(double width, double height, double left, double top)
    {
        if (!RememberPlayerWindowSize) return;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;

        var w = (int)Math.Round(width);
        var h = (int)Math.Round(height);
        if (!IsValidPlayerWindowSize(w, PlayerWindowMinWidth, PlayerWindowMaxWidth)) return;

        // 坐标独立校验: 坏坐标不拖累好尺寸; 无效时沿用旧值(见方法注释), 而不是清成 null。
        int? x = double.IsFinite(left) ? (int)Math.Round(left) : null;
        int? y = double.IsFinite(top) ? (int)Math.Round(top) : null;
        if (!IsValidPlayerWindowPos(x, y)) { x = PlayerWindowLeft; y = PlayerWindowTop; }

        if (PlayerWindowWidth == w && PlayerWindowHeight == h
            && PlayerWindowLeft == x && PlayerWindowTop == y) return;

        PlayerWindowWidth = w;
        PlayerWindowHeight = h;
        PlayerWindowLeft = x;
        PlayerWindowTop = y;
        Save();
    }

    /// <summary>
    /// 记录"关闭时窗口是不是常规最大化", 并落盘(只在"记住窗口大小"开着时生效)。
    ///
    /// ★ 与 <see cref="SetPlayerWindowPlacement"/> 分开一个方法: 最大化状态和几何是两次
    ///   独立判断(用户可能只拖了位置、或在最大化与常规之间切换而不改尺寸), 合并进同一
    ///   签名会让"尺寸没变就整段 return"把状态变化一起吞掉。
    /// ★ 只应由播放器在落盘常规几何的同一时刻调用(两处口径一致, 见 PlayerWindow.PersistNormalPlacement)。
    /// </summary>
    public void SetPlayerWindowMaximized(bool value)
    {
        if (!RememberPlayerWindowSize) return;
        if (PlayerWindowMaximized == value) return;
        PlayerWindowMaximized = value;
        Save();
    }

    /// <summary>
    /// 改"是否记住主界面窗口大小与位置"并落盘(2026-11-20, issue #98)。
    /// 关掉时保留已记录的值(下次再开还能沿用), 只是不再读取/写入。
    /// </summary>
    public void SetRememberMainWindowPlacement(bool value)
    {
        if (RememberMainWindowPlacement == value) return;
        RememberMainWindowPlacement = value;
        Save();
    }

    /// <summary>
    /// 记录主界面窗口大小与位置并落盘(2026-11-20, issue #98)。规则与
    /// <see cref="SetPlayerWindowPlacement"/> 完全一致: DIP 取整、坏尺寸丢弃、
    /// 坏坐标沿用旧值, 不做 0/负数的"清空"。
    /// </summary>
    public void SetMainWindowPlacement(double width, double height, double left, double top)
    {
        if (!RememberMainWindowPlacement) return;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;

        var w = (int)Math.Round(width);
        var h = (int)Math.Round(height);
        if (!IsValidPlayerWindowSize(w, MainWindowMinWidth, PlayerWindowMaxWidth)) return;
        if (!IsValidPlayerWindowSize(h, MainWindowMinHeight, PlayerWindowMaxHeight)) return;

        int? x = double.IsFinite(left) ? (int)Math.Round(left) : null;
        int? y = double.IsFinite(top) ? (int)Math.Round(top) : null;
        if (!IsValidPlayerWindowPos(x, y)) { x = MainWindowLeft; y = MainWindowTop; }

        if (MainWindowWidth == w && MainWindowHeight == h
            && MainWindowLeft == x && MainWindowTop == y) return;

        MainWindowWidth = w;
        MainWindowHeight = h;
        MainWindowLeft = x;
        MainWindowTop = y;
        Save();
    }

    /// <summary>
    /// 记录图片查看器窗口大小与位置并落盘(2026-12-13)。规则与
    /// <see cref="SetMainWindowPlacement"/> 完全一致: DIP 取整、坏尺寸丢弃、坏坐标沿用旧值,
    /// 不做 0/负数的"清空"。
    ///
    /// ★ 没有"记住窗口大小"开关: 查看器的诉求就是"别再每次全屏", 加开关只会多一个要解释的概念。
    ///   用户若想回到默认尺寸, 关掉窗口后再打开时手动拖一次即可覆盖记忆值。
    /// </summary>
    public void SetImageViewerWindowPlacement(double width, double height, double left, double top)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;

        var w = (int)Math.Round(width);
        var h = (int)Math.Round(height);
        if (!IsValidPlayerWindowSize(w, ImageViewerWindowMinWidth, PlayerWindowMaxWidth)) return;
        if (!IsValidPlayerWindowSize(h, ImageViewerWindowMinHeight, PlayerWindowMaxHeight)) return;

        int? x = double.IsFinite(left) ? (int)Math.Round(left) : null;
        int? y = double.IsFinite(top) ? (int)Math.Round(top) : null;
        if (!IsValidPlayerWindowPos(x, y)) { x = ImageViewerWindowLeft; y = ImageViewerWindowTop; }

        if (ImageViewerWindowWidth == w && ImageViewerWindowHeight == h
            && ImageViewerWindowLeft == x && ImageViewerWindowTop == y) return;

        ImageViewerWindowWidth = w;
        ImageViewerWindowHeight = h;
        ImageViewerWindowLeft = x;
        ImageViewerWindowTop = y;
        Save();
    }

    /// <summary>
    /// 记录"关闭图片查看器时是不是最大化", 并落盘。
    /// ★ 与 <see cref="SetImageViewerWindowPlacement"/> 分开一个方法, 理由同
    ///   <see cref="SetPlayerWindowMaximized"/>: 最大化状态和几何是两次独立判断。
    /// </summary>
    public void SetImageViewerWindowMaximized(bool value)
    {
        if (ImageViewerWindowMaximized == value) return;
        ImageViewerWindowMaximized = value;
        Save();
    }

    /// <summary>
    /// 改「鼠标侧键翻页」总开关并落盘。
    /// ★ 不需要广播: 主窗口在每次鼠标按下时现读该值, 改完立即生效。
    /// </summary>
    public void SetSideKeyNavigationEnabled(bool value)
    {
        if (SideKeyNavigationEnabled == value) return;
        SideKeyNavigationEnabled = value;
        Save();
    }

    /// <summary>改「返回上一页」的鼠标键并落盘(非法 token 回落默认 XButton1)。</summary>
    public void SetSideKeyBackButton(string token)
    {
        var v = SideKeyNavigationPolicy.ToToken(SideKeyNavigationPolicy.ParseBack(token));
        if (SideKeyBackButton == v) return;
        SideKeyBackButton = v;
        Save();
    }

    /// <summary>改「前进下一页」的鼠标键并落盘(非法 token 回落默认 XButton2)。</summary>
    public void SetSideKeyForwardButton(string token)
    {
        var v = SideKeyNavigationPolicy.ToToken(SideKeyNavigationPolicy.ParseForward(token));
        if (SideKeyForwardButton == v) return;
        SideKeyForwardButton = v;
        Save();
    }

    /// <summary>
    /// 设置网络缓冲并落盘。夹回 300~3000 —— 手改配置可能塞进 0 或十万,
    /// 前者等于关掉缓冲(必卡), 后者白占内存。
    /// </summary>
    public void SetNetworkCaching(int ms)
    {
        var v = ms <= 0
            ? NetworkCachingDefaultMs
            : Math.Clamp(ms, NetworkCachingMinMs, NetworkCachingMaxMs);
        if (NetworkCachingMs == v) return;
        NetworkCachingMs = v;
        Save();
    }

    /// <summary>设置变更通知(播放器等运行中的界面据此同步)</summary>
    public event Action? DanmakuSettingsChanged;

    /// <summary>
    /// 推荐来源变更。首页据此清掉旧列表、重置游标并按新来源重新拉一次 ——
    /// 不通知的话用户切完算法还得自己点刷新才生效, 看起来像"改了没用"。
    /// </summary>
    public event Action? RecommendSourceChanged;

    /// <summary>
    /// SponsorBlock 开关 / 类别变更。播放器据此重算"当前该跳哪些片段" ——
    /// 关掉要立刻停跳, 改类别要立刻生效, 否则用户会以为开关是坏的。
    /// </summary>
    public event Action? SponsorBlockChanged;

    /// <summary>全局亚克力开关变化。所有已打开的窗口据此重设背景(见 FluentWindow.ApplyChrome)</summary>
    public event Action? AcrylicChanged;

    /// <summary>
    /// 「显示相关视频」开关变更。已打开的播放器据此立即隐藏 / 重新加载信息栏里的相关视频 ——
    /// 不广播的话用户改完设置得重开视频才生效, 看起来像开关没作用。
    /// </summary>
    public event Action? RelatedVideosChanged;

    /// <summary>
    /// 「自动连播」开关变更(2026-11-19)。已打开的播放器据此：
    ///   · 关掉 ⇒ 立刻取消正在跑的倒计时并作废播放队列;
    ///   · 打开 ⇒ 若当前是刚播过的视频(队列还没建), 补取一次相关视频当固定队列。
    /// 不广播的话用户改完设置得重开视频才生效, 看起来像开关没作用。
    /// </summary>
    public event Action? AutoPlayNextChanged;

    /// <summary>
    /// 「详情栏展开把手」开关变更(2026-11-28)。已打开的播放器据此立即显示 / 隐藏那条把手 ——
    /// 不广播的话用户改完设置得重开视频才生效, 看起来像开关没作用。
    /// </summary>
    public event Action? InfoExpandGripChanged;

    /// <summary>
    /// 改播放器浮层配色并落盘(2026-12-13)。
    /// ★ 不需要这里广播: 生效走 <see cref="Helpers.ThemeService.SetPlayerChrome"/>,
    ///   由 ThemeService 的 PlayerChromeChanged 通知已打开的播放器。设置页只调它。
    /// </summary>
    public void SetPlayerChromeTheme(PlayerChromeTheme mode)
    {
        if (PlayerChromeTheme == mode) return;
        PlayerChromeTheme = mode;
        Save();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts);
                if (s != null) ApplySanitized(s);
            }
        }
        catch
        {
            ThemeMode = AppTheme.System;
        }

        // ★ 列数要在 Load 的**最后**同步给 CardWall: 它是个全局静态属性, 卡片墙读的是它而不是设置对象。
        //   漏了这一步的表现是"设置里存着 4 列, 重启后却按宽度自动排" —— 改了像没改。
        Helpers.CardWall.SetFixedColumns(CardColumns);
        // 同理: 缩放倍率也是静态的, 启动时要先落到 UiScale 上, 窗口创建时才会按它施加变换。
        Helpers.UiScale.SetPercent(UiScalePercent);
        // 同理(第三处静态值): 滚轮速度落在 WheelScroll 的静态字段上, 滚轮事件里直接读 ——
        // 漏了这一步的表现是"设置里存着 250%, 重启后滚轮又变回引擎默认距离"。
        Helpers.WheelScroll.SetPercent(WheelSpeedPercent);
        // ★ 同理(第四处): 下载目录也是静态的(AppPaths.DownloadDir)。漏了这一步的表现是
        //   "设置里明明存着 D:\视频, 重启后下载还是写回 C:\Users\...\Downloads" ——
        //   与列数/缩放/滚轮是同一类错, 所以都放在 Load 的末尾一起同步。
        //   ★ 下载目录**不做文件迁移**: 已下载的视频是用户成品, 不是可再生缓存。
        AppPaths.SetDownloadDir(DownloadDir);
        // 内部缓存根目录固定回数据目录(2026-10-11 起不再暴露给用户, 见 AppPaths.CacheRoot)。
        AppPaths.ResetCacheRoot();
        // ★ 同理(第五处): 界面字体也是静态的(UiFont.Current), 窗口构造时直接读它 ——
        //   漏了这一步的表现是"设置里存着自定义字体, 重启后界面又变回默认字体"。
        Helpers.UiFont.SetFromSettings(UiFontFamily);
        // ★ 同理(第六处): 字号/行距落在 UiTextScale 的令牌字典上。**必须在这里先建好字典**,
        //   晚于第一个窗口创建的话, 首帧会用 WPF 的属性默认字号(12)渲染, 然后才跳变一次。
        //   顺序无所谓(字典挂进 Application.Resources 之后 DynamicResource 立刻能解析),
        //   但放在 Load 末尾与上面五处保持同一种"配置驱动静态值"的写法。
        Helpers.UiTextScale.SetPercent(UiTextScalePercent);
        Helpers.UiTextScale.SetLineSpacing(UiLineSpacingPercent);
    }

    /// <summary>
    /// 把一份(多半来自磁盘的)配置**规范化**后灌进本实例。
    ///
    /// ★ 这里是"读配置"与"写配置"之间**唯一的契约**: 写出去用 <see cref="Snapshot"/>,
    ///   读进来用本方法, 两者的字段清单必须一一对应。以前 Load 与 BuildJson 各手写一遍
    ///   ~30 个字段, 加一个设置项就得记得改两处 —— 漏一处就是"改了存得下、重启却读不回来"。
    ///
    /// ★ 为什么需要"规范化"而不是直接赋值: 磁盘上的 JSON 是**用户可改**的, 也可能是
    ///   更老/更新版本写下的。越界的数字(0% 透明度、0 倍缩放)、已下线的枚举 Id、
    ///   坏掉的转义都会在下游变成难以定位的现象。这里一次性收口。
    /// </summary>
    private void ApplySanitized(AppSettings s)
    {
        ThemeMode = s.ThemeMode;
        // ★ 枚举也要校验: 手改配置可能写成不存在的值(或旧版本留下的数字),
        //   直接赋给枚举会变成"未定义成员", 下游 switch 全部落进默认分支。
        PlayerChromeTheme = Enum.IsDefined(typeof(PlayerChromeTheme), s.PlayerChromeTheme)
            ? s.PlayerChromeTheme
            : PlayerChromeTheme.FollowApp;

        // ★★★ 材质迁移(2026-10-06: 旧的"亚克力开关 + 材质变体"合并成一个选择器):
        //   · 新配置带 AcrylicMaterial(可空) ⇒ 校验合法性后直接用;
        //   · **老配置没有这个字段**(null) ⇒ 按旧 boolean 推导:
        //       旧 AcrylicBackground=true  → 旧的材质变体(默认 Acrylic)
        //       旧 AcrylicBackground=false → None(保持"关着")
        //   ★ 少了这条迁移, 老用户会出现两种错: 开着的被关掉, 或没开的被打开。
        AcrylicMaterial = s.AcrylicMaterial is { } m && Enum.IsDefined(typeof(BackdropMaterial), m)
            ? m
            : (s.AcrylicBackground ? BackdropMaterial.Acrylic : BackdropMaterial.None);

        // ★ 必须按**当前范围**夹取: 老配置里可能存在范围外的值(用户实测存着 0%),
        //   不夹的话滑杆会显示成贴着左端、而实际透明度比下限还透 —— 观感与数值对不上。
        AcrylicOpacityLight = Math.Clamp(s.AcrylicOpacityLight, AcrylicOpacityLightMin, AcrylicOpacityLightMax);
        AcrylicOpacityDark = Math.Clamp(s.AcrylicOpacityDark, AcrylicOpacityDarkMin, AcrylicOpacityDarkMax);

        // ★ 列数要夹取: 老配置没有(默认 0=自动), 手改过的可能有越界值。
        //   0 要保留(它的语义是"自动"), 所以只在 >0 时夹。
        CardColumns = s.CardColumns <= 0
            ? 0
            : Math.Clamp(s.CardColumns, Helpers.CardWall.FixedColumnsMin, Helpers.CardWall.FixedColumnsMax);

        // ★ 缩放也要夹取: 老配置没这个字段(默认 100), 手改过的可能有 0/负数/超大值。
        //   0 会让整个界面缩成不可见的点, 必须挡住。
        UiScalePercent = Helpers.UiScale.ClampPercent(s.UiScalePercent <= 0 ? 100 : s.UiScalePercent);

        // ★ 字号/行距同理: 0 或负数(字段缺失/手改坏)回落默认档, 其余夹回范围。
        //   ★ 注意这里用的是 NormalizeStored 而不是 ClampPercent —— 后者会把 0 夹到下限 85,
        //     于是"从没设置过"的用户会拿到 85% 的**比默认更小**的字号, 正是最坏的结果。
        UiTextScalePercent = Helpers.UiTextScale.NormalizeStored(s.UiTextScalePercent);
        UiLineSpacingPercent = Helpers.UiTextScale.NormalizeStoredLineSpacing(s.UiLineSpacingPercent);

        // ★ 滚轮速度同理: 老配置没这个字段(反序列化保持 0)要回落到默认, 手改的越界值夹回范围。
        WheelSpeedPercent = Helpers.WheelScroll.ClampPercent(s.WheelSpeedPercent);

        // 动态页排版: 老配置没这个字段 ⇒ 默认 false(动态卡)。bool 没有越界值, 不需要夹取。
        FollowCardWall = s.FollowCardWall;

        // ★ 下载位置: 老配置没这个字段(默认空串 = 用系统下载文件夹)。
        //   非法/不存在的路径**不写进设置**(回落空串), 免得把脏路径带到 Path.Combine 下游 ——
        //   那种错的表现是"下载一直失败", 很难定位到是这行造成的。
        //   ★ 老配置里的旧字段 CacheRoot **故意不迁移**: 它的值指向用户数据目录下的
        //     imgcache/vcache, 与"下载目录"语义完全不同; 拿来当下载目录会让离线缓存页
        //     突然一个文件都没有(用户以为视频被删了)。宁可让用户重新设一次。
        DownloadDir = AppPaths.NormalizeDir(s.DownloadDir) ?? "";

        // 下载附属文件与格式(2026-12-13): 老配置缺字段 ⇒ 保持初始化值(全开 / 合并 MP4)。
        DownloadSaveDanmaku = s.DownloadSaveDanmaku;
        DownloadSaveSubtitles = s.DownloadSaveSubtitles;
        DownloadOutput = s.DownloadOutput is DownloadOutput.Separate
            ? DownloadOutput.Separate
            : DownloadOutput.MuxedMp4;

        // 弹幕各项: 老配置缺字段时靠属性初始化值拿到默认(true / 25), 不需要版本兼容。
        DanmakuEnabled = s.DanmakuEnabled;
        DanmakuAreaPercent = Math.Clamp(s.DanmakuAreaPercent, 25, 100);
        DanmakuSmartFilter = s.DanmakuSmartFilter;
        DanmakuColorful = s.DanmakuColorful;
        DanmakuFilterScroll = s.DanmakuFilterScroll;
        DanmakuFilterFixed = s.DanmakuFilterFixed;
        DanmakuFilterColorful = s.DanmakuFilterColorful;
        DanmakuFilterAdvanced = s.DanmakuFilterAdvanced;

        // ★ 新增的弹幕外观三项(2026-10-12): 老配置没有这些字段, 会拿到属性初始化值
        //   (80 / 100 / 2), 正好就是设计默认值, 不需要版本兼容。
        //   仍要夹取: 手改过的配置可能有越界值(0 / 999), 不夹的话滑杆会贴边而观感与数值对不上。
        DanmakuOpacityPercent = Math.Clamp(s.DanmakuOpacityPercent, 0, 100);
        DanmakuFontScalePercent = Math.Clamp(s.DanmakuFontScalePercent, 50, 300);
        DanmakuSpeedLevel = Math.Clamp(s.DanmakuSpeedLevel,
            Helpers.DanmakuMotion.MinSpeedLevel, Helpers.DanmakuMotion.MaxSpeedLevel);
        // 胶囊底衬(2026-11-05): 纯 bool, 只需防止配置被手改成非布尔 —— 那一律当"开"。
        DanmakuPillBackground = s.DanmakuPillBackground;
        // 文字效果(2026-12-14): 手改配置可能塞进未定义枚举值, 统一回落默认「重墨」。
        DanmakuTextEffect = Helpers.DanmakuTextEffects.Normalize(s.DanmakuTextEffect);

        // 列表屏蔽: 老配置没有这些字段 ⇒ 空串 / 空列表 = 不屏蔽, 正是期望的默认。
        // ★ 仍要清洗: 配置可能被手改坏(空项、重复、超长、负 mid),
        //   脏数据会让面板里出现一条删不掉的空标签。
        // ★ 关键词串按"标签墙"的口径清洗(2026-11-20, issue #98): 去空/去重/限长/限条数,
        //   与 FilterService.AddKeywords 的规则一致, 否则界面重建标签时会和配置对不上。
        FilterTitleKeyword = SanitizeFilterKeywords(s.FilterTitleKeyword);
        FilterUpKeyword = SanitizeFilterKeywords(s.FilterUpKeyword);
        FilterBlockedUps = SanitizeBlockedUps(s.FilterBlockedUps);
        FilterBlockedTitles = SanitizeBlockedTitles(s.FilterBlockedTitles);


        // ★ 默认画质要 Normalize: 手改过的配置可能有 0 / 已下线的档位 / 串到别处
        //   的值, 直接流进取流请求会变成一个谁也不认识的 qn(表现为画质莫名其妙)。
        PreferredQualityQn = QualityPreference.Normalize(s.PreferredQualityQn);

        // 推荐来源: 老配置缺字段 ⇒ 初始化值 Web。只接受合法枚举值 ——
        // 手改配置塞进未定义数字时回落 Web, 不让它流到接口分支里变成"既不 Web 也不 App"。
        RecommendSource = Enum.IsDefined(typeof(RecommendSource), s.RecommendSource)
            ? s.RecommendSource
            : RecommendSource.Web;

        // 类别串要 Sanitize: 配置里可能留着本应用不做的旧类别, 或被手改坏 ——
        // 不清掉就会出现"界面上一个都没勾、后台却还在按旧类别跳"的矛盾。
        SponsorBlockEnabled = s.SponsorBlockEnabled;
        SponsorBlockCategories = SponsorCategories.Sanitize(s.SponsorBlockCategories);

        // 主题色: 老配置没有这个字段(空串) → 保持默认的 B 站粉
        AccentColor = s.AccentColor ?? "";

        // 界面字体: 老配置没有这个字段(空串) → 保持默认字体栈。
        // ★ 要清洗: 字体可能已被卸载、导入文件可能已丢失/损坏 —— 一律回落默认,
        //   与 DownloadDir 非法路径回落同一思路(不让脏值流到下游)。
        UiFontFamily = Helpers.UiFont.SanitizeStored(s.UiFontFamily);

        // 快捷键(2026-11-28): 只认当前目录里的操作 id, 组合键必须是白名单里的键且不与
        // 系统/其它操作冲突 —— 规范化后的字典写回内存, 让设置页显示与运行时匹配共用一份。
        _ = Helpers.ShortcutMap.Build(s.Shortcuts, out var cleanedShortcuts);
        Shortcuts = cleanedShortcuts;

        // 以下几项老配置都缺字段, 靠属性初始化值兜底(true / false / 空串), 不需要版本号兼容。
        CloseToTray = s.CloseToTray;
        // 设置向导(2026-12-13): 老配置没有这个字段 ⇒ 空串 ⇒ 升级后弹一次, 正是需求要的。
        OnboardingSeen = s.OnboardingSeen ?? "";
        OpenLinksInExternalBrowser = s.OpenLinksInExternalBrowser;
        AutoCheckUpdate = s.AutoCheckUpdate;
        var mirrorState = ResolveUpdateMirrorState(s);
        UpdateMirrorEnabled = mirrorState.Enabled;
        UpdateMirrorPreset = mirrorState.Preset;
        UpdateMirrorCustom = mirrorState.Custom;
        UpdateMirror = mirrorState.Mirror;
        SkippedVersion = s.SkippedVersion ?? "";
        // 失败提示的节流时间: 未来时间只可能来自改系统时钟/手改配置 ——
        // 留着会让失败提示永久不再出现, 一律归 null(与 UpdateFailurePolicy 的兜底一致)。
        LastUpdateFailureNoticeUtc = s.LastUpdateFailureNoticeUtc is { } noticed
                                     && noticed <= DateTimeOffset.UtcNow.AddMinutes(1)
            ? noticed
            : null;
        NoLogin1080P = s.NoLogin1080P;

        // 崩溃转储(2026-11-28 新增): 老配置没有这个字段 ⇒ false(默认关)。
        // ★ 只是"用户意图"的记录, 真正落地靠进程内的异常处理器 —— 启动时会按这个值
        //   重新装一次(见 ApplyCrashDumpSetting)。
        CrashDumpEnabled = s.CrashDumpEnabled;

        // ★ CdnManualId 要校验: 老配置里的 Id 可能已从候选表下线,
        //   留着它会让"手动模式"指到一条不存在的线路(见 CdnService.SelectUrlAsync)。
        CdnMode = s.CdnMode;
        CdnManualId = CdnOption.ById(s.CdnManualId)?.Id ?? "";
        // ★★★ 2026-11-21: "自动测速"策略已删除, 旧配置里的 Auto 一律归一成 ServerDefault。
        //   枚举里保留 Auto 成员**只为反序列化不炸**(settings.json 用
        //   JsonStringEnumConverter, 删成员会让整份配置解析失败, 而 Load 是裸 catch
        //   ⇒ 用户所有设置被静默重置)。归一放在这里, 所以不需要额外的迁移标记。
        if (CdnMode == CdnSelectMode.Auto)
            CdnMode = CdnSelectMode.ServerDefault;
        // ★ "手动指定"却没选中任何线路(老配置写坏/用户从未选过)必须归一成默认策略 ——
        //   否则设置页显示"手动指定", 实际 SelectUrlAsync 因为拿不到目标而静默走了别的路,
        //   用户会以为手动设置没生效, 排查时也看不出真相(2026-10-30 实测).
        if (CdnMode == CdnSelectMode.Manual && string.IsNullOrEmpty(CdnManualId))
            CdnMode = CdnSelectMode.ServerDefault;
        BlockPcdn = s.BlockPcdn;

        // 音量继承: 老配置没这个字段 ⇒ 保持默认 80。越界值夹回 0~100。
        PlayerVolume = Math.Clamp(s.PlayerVolume, 0, 100);

        // 长按倍速的记忆档位(2026-11-28, issue #131): 老配置没这个字段 ⇒ AppSettings 的
        // 初始化值 2.0(与改动前"固定 2x 起步"一致)。非法值一律回落默认 —— 见
        // FastForwardSpeedPolicy.Normalize 的说明(否则 OSD 三档一个都不高亮)。
        FastForwardRate = Helpers.FastForwardSpeedPolicy.Normalize(s.FastForwardRate);

        // 高音质音轨 / 自动续播: 老配置缺字段 ⇒ AppSettings 的初始化值 true(与设计默认一致)。
        PreferHighQualityAudio = s.PreferHighQualityAudio;
        AutoResume = s.AutoResume;

        // 显示相关视频(2026-11-14): 老配置缺字段 ⇒ AppSettings 的初始化值 true(保持原有行为)。
        OpenVideoOnComments = s.OpenVideoOnComments;
        ShowRelatedVideos = s.ShowRelatedVideos;

        // 骨架屏动效档位(2026-12-13): 老配置缺字段 ⇒ AppSettings 的初始化值 FollowSystem。
        SkeletonMotionMode = s.SkeletonMotionMode;

        // 详情栏展开把手(2026-11-28): 老配置缺字段 ⇒ AppSettings 的初始化值 true(默认开启)。
        ShowInfoExpandGrip = s.ShowInfoExpandGrip;

        // 点楼中楼直接开卡片(2026-12-04): 老配置缺字段 ⇒ false(保持原行为)。
        ThreadClickOpensCard = s.ThreadClickOpensCard;

        // 自动连播(2026-11-19): 老配置缺字段 ⇒ AppSettings 的初始化值 true(默认开启)。
        AutoPlayNext = s.AutoPlayNext;

        // 字幕(2026-11-15): 老配置缺字段 ⇒ 关闭 + 空语言 + 默认字号, 正是"从未用过"的语义。
        // ★ 语言串要清洗: 手改配置可能塞进超长垃圾 —— 存的值会被拿去和轨道的 lan 做
        //   等值比较, 垃圾串只会匹配不上, 没有崩溃风险, 但限长能防配置文件被无限撑大。
        // ★ 字号要夹取: 越界值直接拿去乘会算出离谱字号(0% = 不可见)。
        SubtitleEnabled = s.SubtitleEnabled;
        SubtitleLan = SanitizeSubtitleLan(s.SubtitleLan);
        SubtitleFontPercent = Math.Clamp(s.SubtitleFontPercent,
            SubtitleFontMinPercent, SubtitleFontMaxPercent);

        // 音质档位: 手改配置可能塞进 30251 之外的数字 ⇒ 一律落回「自动」。
        PreferredAudioTier = AudioPreference.Normalize(s.PreferredAudioTier);

        // 音频重采样(2026-11-22): 合法选择保持不变, 非法值落回「兼容模式」(新安装默认)。
        AudioResamplerMode = AudioResamplerPreference.Normalize(s.AudioResamplerMode);

        // 播放器窗口大小记忆(2026-11-03 新增): 老配置没有这三个字段 ⇒
        // AppSettings 的初始化值就是"开启 + 尚未记过尺寸(0)", 不需要版本兼容。
        // ★ 宽高必须夹取/丢弃: 手改配置可能塞进负数或离谱值, 直接拿去设 Width 会让窗口
        //   开到屏幕外或抛异常。非法值统一归 0(= 用 XAML 默认尺寸)。
        RememberPlayerWindowSize = s.RememberPlayerWindowSize;
        PlayerWindowWidth = IsValidPlayerWindowSize(s.PlayerWindowWidth, PlayerWindowMinWidth, PlayerWindowMaxWidth)
            ? s.PlayerWindowWidth : 0;
        PlayerWindowHeight = IsValidPlayerWindowSize(s.PlayerWindowHeight, PlayerWindowMinHeight, PlayerWindowMaxHeight)
            ? s.PlayerWindowHeight : 0;
        // 位置记忆(2026-11-07 新增): 老配置没有这两个字段 ⇒ null(= 保持 CenterScreen 居中),
        // 可空类型天然承载"没记过"的语义, 不需要版本兼容。两个坐标必须一起有效,
        // 半新半旧(只落盘成功一个)的情况一律当没记过。
        // ★ 2026-11-14 修笔误: 这里原来写的是 `PlayerWindowTop = PlayerWindowLeft` ——
        //   每次启动读配置都会把 Y 覆盖成 X, 用户摆好的窗口重启后被拉到错误高度
        //   ("窗口记忆不准"的确定性来源之一)。两个坐标各自取自己的值。
        var hasPlayerWindowPos = IsValidPlayerWindowPos(s.PlayerWindowLeft, s.PlayerWindowTop);
        PlayerWindowLeft = hasPlayerWindowPos ? s.PlayerWindowLeft : null;
        PlayerWindowTop = hasPlayerWindowPos ? s.PlayerWindowTop : null;
        // 常规最大化记忆(2026-12-01): 老配置没有该字段 ⇒ false(上次不是最大化), 无需兼容。
        PlayerWindowMaximized = s.PlayerWindowMaximized;

        // 主界面窗口几何(2026-11-20, issue #98): 老配置没有这些字段 ⇒ 开启 + 未记过,
        // 与属性初始化值一致, 不需要版本兼容。清洗规则与播放器逐条对齐。
        RememberMainWindowPlacement = s.RememberMainWindowPlacement;
        MainWindowWidth = IsValidPlayerWindowSize(s.MainWindowWidth, MainWindowMinWidth, PlayerWindowMaxWidth)
            ? s.MainWindowWidth : 0;
        MainWindowHeight = IsValidPlayerWindowSize(s.MainWindowHeight, MainWindowMinHeight, PlayerWindowMaxHeight)
            ? s.MainWindowHeight : 0;
        var hasMainWindowPos = IsValidPlayerWindowPos(s.MainWindowLeft, s.MainWindowTop);
        MainWindowLeft = hasMainWindowPos ? s.MainWindowLeft : null;
        MainWindowTop = hasMainWindowPos ? s.MainWindowTop : null;

        // 图片查看器窗口几何(2026-12-13): 老配置没有这五个字段 ⇒ 0/null/false = "还没记过",
        // 首开按 XAML 的 1120×760 居中, 与属性初始化值一致, 不需要版本兼容。
        // ★ 清洗规则与上面两个窗口逐条对齐: 坏尺寸归 0(用默认), 坏坐标归 null(保持居中)。
        ImageViewerWindowWidth =
            IsValidPlayerWindowSize(s.ImageViewerWindowWidth, ImageViewerWindowMinWidth, PlayerWindowMaxWidth)
                ? s.ImageViewerWindowWidth : 0;
        ImageViewerWindowHeight =
            IsValidPlayerWindowSize(s.ImageViewerWindowHeight, ImageViewerWindowMinHeight, PlayerWindowMaxHeight)
                ? s.ImageViewerWindowHeight : 0;
        var hasImageViewerPos = IsValidPlayerWindowPos(s.ImageViewerWindowLeft, s.ImageViewerWindowTop);
        ImageViewerWindowLeft = hasImageViewerPos ? s.ImageViewerWindowLeft : null;
        ImageViewerWindowTop = hasImageViewerPos ? s.ImageViewerWindowTop : null;
        ImageViewerWindowMaximized = s.ImageViewerWindowMaximized;

        // 鼠标侧键翻页(2026-12-15): 老配置缺字段 ⇒ 初始化值 true / XButton1 / XButton2,
        // 与改动前一致。token 一律清洗: 手改配置塞进的未知鼠标键会被回落成默认。
        SideKeyNavigationEnabled = s.SideKeyNavigationEnabled;
        SideKeyBackButton = SideKeyNavigationPolicy.ToToken(SideKeyNavigationPolicy.ParseBack(s.SideKeyBackButton));
        SideKeyForwardButton = SideKeyNavigationPolicy.ToToken(SideKeyNavigationPolicy.ParseForward(s.SideKeyForwardButton));

        // 网络缓冲: 老配置缺字段 ⇒ AppSettings 的初始化值 1000(与旧版一致)。
        // ★ 这里仍要夹取: 手改配置可能塞进 0(等于关掉缓冲)或十万(白占内存)。
        // ★ 0 不能直接 Math.Clamp 成 300 —— 那会把"坏了的值"悄悄推进最容易卡的那一档。
        NetworkCachingMs = s.NetworkCachingMs <= 0
            ? NetworkCachingDefaultMs
            : Math.Clamp(s.NetworkCachingMs, NetworkCachingMinMs, NetworkCachingMaxMs);

        // 缓冲策略: 老配置缺字段 ⇒ bool 默认 false…但这里的语义默认是**自动**,
        // 所以不能靠反序列化的默认值, 必须显式写(老配置没有该字段时 s.* 就是 false)。
        // ★ JSON 反序列化无法区分"没写"与"写了 false" —— 折衷: 用可空类型接,
        //   null = 老配置没这个字段 = 自动(true)。
        AutoBufferPolicy = s.AutoBufferPolicy ?? true;

        // 视频输出模块(2026-11-20, issue #98): 未定义的值(手改配置)一律回落"自动",
        // 不让它流到 VlcCore 里拼成一个 libvlc 不认识的 --vout。
        VideoOutputMode = Enum.IsDefined(typeof(VideoOutputMode), s.VideoOutputMode)
            ? s.VideoOutputMode
            : VideoOutputMode.Auto;

        // 硬件解码(2026-11-22, issue #119): 老配置没有这个字段 ⇒ null ⇒ 默认开启。
        // 用可空接是为了区分“没写过”与“明确关掉”, 与 AutoBufferPolicy 同一套约定。
        HardwareDecodingEnabled = s.HardwareDecodingEnabled ?? true;

        // 上次的搜索类别: 老配置没这个字段 ⇒ 视频(与搜索页初始类别一致)。
        SearchKind = Enum.IsDefined(typeof(ContentKind), s.LastSearchKind)
            ? (ContentKind)s.LastSearchKind
            : ContentKind.Video;
    }

    // ------------------------------------------------------------ 列表屏蔽的清洗

    /// <summary>每类一键屏蔽规则最多存多少条(面板里也不可能有人翻 500 条)</summary>
    private const int MaxFilterRules = 500;

    /// <summary>
    /// 清洗关键词串(2026-11-20, issue #98): 拆词、去空、去重(忽略大小写)、截断超长词、
    /// 限制总条数, 再拼回空格分隔的存储格式。
    /// ★ 规则统一由 <see cref="FilterKeywords"/> 定义, 不在这里另写一份(两处各写必然漂移)。
    /// ★ 存储格式**故意不变**(仍是一个字符串): 老版本读得懂, 降级回去不会丢配置。
    /// </summary>
    private static string SanitizeFilterKeywords(string? raw)
        => FilterKeywords.Join(FilterKeywords.Merge(Array.Empty<string>(), raw));

    /// <summary>
    /// 清洗"一键屏蔽 UP"列表: 去空、去重(UID 优先, 其次同名)、限制长度。
    /// 配置可能被手改坏或来自更早的实验版本, 脏数据会让面板出现删不掉的空标签。
    /// </summary>
    private static List<BlockedUpEntry> SanitizeBlockedUps(List<BlockedUpEntry>? raw)
    {
        var result = new List<BlockedUpEntry>();
        if (raw == null) return result;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mids = new HashSet<long>();
        foreach (var e in raw)
        {
            if (e == null) continue;

            var name = (e.Name ?? "").Trim();
            if (name.Length > 100) name = name[..100];
            var mid = e.Mid > 0 ? e.Mid : 0;
            if (name.Length == 0 && mid == 0) continue;

            // ★ 先判重再登记: 先 Add 后判重会在"名字重复但 UID 不重复"时把 UID
            //   提前写进集合, 于是后面真正该保留的那条反而被丢掉。
            if (mid > 0 && mids.Contains(mid)) continue;
            if (name.Length > 0 && names.Contains(name)) continue;

            if (mid > 0) mids.Add(mid);
            if (name.Length > 0) names.Add(name);
            result.Add(new BlockedUpEntry { Name = name, Mid = mid });
            if (result.Count >= MaxFilterRules) break;
        }
        return result;
    }

    /// <summary>清洗"一键屏蔽标题"列表: 去空、去重(忽略大小写)、限制长度。</summary>
    private static List<string> SanitizeBlockedTitles(List<string>? raw)
    {
        var result = new List<string>();
        if (raw == null) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in raw)
        {
            var v = (t ?? "").Trim();
            if (v.Length == 0) continue;
            if (v.Length > 300) v = v[..300];
            if (!seen.Add(v)) continue;

            result.Add(v);
            if (result.Count >= MaxFilterRules) break;
        }
        return result;
    }

    /// <summary>
    /// 列表屏蔽条件被修改后调用: 持久化并广播。
    /// 参数传 null 表示"不改这一项" —— 输入关键词和右键一键屏蔽走的是同一个入口,
    /// 各自只该动自己那一份状态, 顺手把别的项抄一遍很容易漏掉新加的字段。
    /// </summary>
    public void UpdateFilterSettings(
        string? titleKeyword = null,
        string? upKeyword = null,
        IEnumerable<BlockedUpEntry>? blockedUps = null,
        IEnumerable<string>? blockedTitles = null)
    {
        var nextTitle = SanitizeFilterKeywords(titleKeyword ?? FilterTitleKeyword);
        var nextUp = SanitizeFilterKeywords(upKeyword ?? FilterUpKeyword);
        var nextUps = blockedUps != null
            ? SanitizeBlockedUps(blockedUps.ToList())
            : FilterBlockedUps;
        var nextTitles = blockedTitles != null
            ? SanitizeBlockedTitles(blockedTitles.ToList())
            : FilterBlockedTitles;

        var changed = !string.Equals(nextTitle, FilterTitleKeyword, StringComparison.Ordinal)
            || !string.Equals(nextUp, FilterUpKeyword, StringComparison.Ordinal)
            || !SameUps(nextUps, FilterBlockedUps)
            || !SameTitles(nextTitles, FilterBlockedTitles);

        FilterTitleKeyword = nextTitle;
        FilterUpKeyword = nextUp;
        FilterBlockedUps = nextUps;
        FilterBlockedTitles = nextTitles;

        if (changed) Save();
    }

    private static bool SameUps(List<BlockedUpEntry> a, List<BlockedUpEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Mid != b[i].Mid) return false;
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static bool SameTitles(List<string> a, List<string> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// 把当前设置拍成一份待落盘的 <see cref="AppSettings"/> 快照(纯内存操作, 微秒级)。
    ///
    /// ★ 与 <see cref="ApplySanitized"/> 成对: 那一边定义"怎么读", 这一边定义"怎么写"。
    ///   新增设置项时两处都要加 —— 这是本类唯一需要成对维护的地方, 所以刻意把两个方法
    ///   挨在一起、字段顺序也保持一致, 便于逐行对照。
    ///
    /// ★ AcrylicBackground 是**派生值**(由 AcrylicMaterial 算出来), 落盘时同步写一份,
    ///   只是为了让用户回退到旧版本时状态不丢; 代码里别再按它判断(见 AppSettings 的说明)。
    /// </summary>
    private AppSettings Snapshot() => new()
    {
        ThemeMode = ThemeMode,
        PlayerChromeTheme = PlayerChromeTheme,
        AcrylicMaterial = AcrylicMaterial,
        AcrylicBackground = AcrylicBackground,
        AcrylicOpacityLight = AcrylicOpacityLight,
        AcrylicOpacityDark = AcrylicOpacityDark,
        CardColumns = CardColumns,
        UiScalePercent = UiScalePercent,
        UiTextScalePercent = UiTextScalePercent,
        UiLineSpacingPercent = UiLineSpacingPercent,
        WheelSpeedPercent = WheelSpeedPercent,
        FollowCardWall = FollowCardWall,
        DownloadDir = DownloadDir,
        DownloadSaveDanmaku = DownloadSaveDanmaku,
        DownloadSaveSubtitles = DownloadSaveSubtitles,
        DownloadOutput = DownloadOutput,
        DanmakuEnabled = DanmakuEnabled,
        DanmakuAreaPercent = DanmakuAreaPercent,
        DanmakuSmartFilter = DanmakuSmartFilter,
        DanmakuColorful = DanmakuColorful,
        DanmakuFilterScroll = DanmakuFilterScroll,
        DanmakuFilterFixed = DanmakuFilterFixed,
        DanmakuFilterColorful = DanmakuFilterColorful,
        DanmakuFilterAdvanced = DanmakuFilterAdvanced,
        DanmakuOpacityPercent = DanmakuOpacityPercent,
        DanmakuFontScalePercent = DanmakuFontScalePercent,
        DanmakuSpeedLevel = DanmakuSpeedLevel,
        DanmakuPillBackground = DanmakuPillBackground,
        DanmakuTextEffect = DanmakuTextEffect,
        FilterTitleKeyword = FilterTitleKeyword,
        FilterUpKeyword = FilterUpKeyword,
        FilterBlockedUps = FilterBlockedUps,
        FilterBlockedTitles = FilterBlockedTitles,
        PreferredQualityQn = PreferredQualityQn,
        RecommendSource = RecommendSource,
        SponsorBlockEnabled = SponsorBlockEnabled,
        SponsorBlockCategories = SponsorBlockCategories,
        AccentColor = AccentColor,
        UiFontFamily = UiFontFamily,
        Shortcuts = new Dictionary<string, string>(Shortcuts),
        CloseToTray = CloseToTray,
        OnboardingSeen = OnboardingSeen,
        OpenLinksInExternalBrowser = OpenLinksInExternalBrowser,
        AutoCheckUpdate = AutoCheckUpdate,
        UpdateMirror = UpdateMirror,
        UpdateMirrorEnabled = UpdateMirrorEnabled,
        UpdateMirrorPreset = UpdateMirrorPreset,
        UpdateMirrorCustom = UpdateMirrorCustom,
        SkippedVersion = SkippedVersion,
        LastUpdateFailureNoticeUtc = LastUpdateFailureNoticeUtc,
        NoLogin1080P = NoLogin1080P,
        CrashDumpEnabled = CrashDumpEnabled,
        CdnMode = CdnMode,
        CdnManualId = CdnManualId,
        BlockPcdn = BlockPcdn,
        PlayerVolume = PlayerVolume,
        FastForwardRate = FastForwardRate,
        PreferHighQualityAudio = PreferHighQualityAudio,
        PreferredAudioTier = PreferredAudioTier,
        AudioResamplerMode = AudioResamplerMode,
        AutoResume = AutoResume,
        OpenVideoOnComments = OpenVideoOnComments,
        ShowRelatedVideos = ShowRelatedVideos,
        SkeletonMotionMode = SkeletonMotionMode,
        ShowInfoExpandGrip = ShowInfoExpandGrip,
        ThreadClickOpensCard = ThreadClickOpensCard,
        AutoPlayNext = AutoPlayNext,
        SubtitleEnabled = SubtitleEnabled,
        SubtitleLan = SubtitleLan,
        SubtitleFontPercent = SubtitleFontPercent,
        RememberPlayerWindowSize = RememberPlayerWindowSize,
        PlayerWindowWidth = PlayerWindowWidth,
        PlayerWindowHeight = PlayerWindowHeight,
        PlayerWindowLeft = PlayerWindowLeft,
        PlayerWindowTop = PlayerWindowTop,
        PlayerWindowMaximized = PlayerWindowMaximized,
        RememberMainWindowPlacement = RememberMainWindowPlacement,
        MainWindowWidth = MainWindowWidth,
        MainWindowHeight = MainWindowHeight,
        MainWindowLeft = MainWindowLeft,
        MainWindowTop = MainWindowTop,
        ImageViewerWindowWidth = ImageViewerWindowWidth,
        ImageViewerWindowHeight = ImageViewerWindowHeight,
        ImageViewerWindowLeft = ImageViewerWindowLeft,
        ImageViewerWindowTop = ImageViewerWindowTop,
        ImageViewerWindowMaximized = ImageViewerWindowMaximized,
        SideKeyNavigationEnabled = SideKeyNavigationEnabled,
        SideKeyBackButton = SideKeyBackButton,
        SideKeyForwardButton = SideKeyForwardButton,
        NetworkCachingMs = NetworkCachingMs,
        AutoBufferPolicy = AutoBufferPolicy,
        VideoOutputMode = VideoOutputMode,
        HardwareDecodingEnabled = HardwareDecodingEnabled,
        LastSearchKind = (int)SearchKind
    };

    /// <summary>
    /// 保存设置。**异步落盘, 合并写入**。
    ///
    /// 为什么不能在这里同步写文件:
    ///   这个方法跑在 UI 线程上, 而它的调用点大多在**对帧率敏感**的路径里 ——
    ///   换肤(ThemeService.SetMode)、拖弹幕区域滑块(每个 tick 一次)、改启动页…
    ///   一次几十字节的 File.WriteAllText 在 SSD 上通常不到 1ms, 但杀软实时扫描/机械盘
    ///   偶发能到几十毫秒, 落在换肤动画的首帧上就是"点一下先卡一下"。
    ///
    /// 做法: 在调用线程上把当前设置**快照**成 JSON(纯内存, 微秒级), 再交给后台线程写。
    /// 写的过程中如果又有变更, 只更新"待写内容", 不重复排任务 —— 连点/连拖时最终只会
    /// 落盘最后一次的值, 磁盘 I/O 次数也从 N 降到 1。
    /// 进程退出前由 App.OnExit 调 Flush 兜住最后一次写。
    /// </summary>
    public void Save()
    {
        var json = BuildJson();
        if (json == null) return;

        lock (_saveGate)
        {
            _pendingJson = json;
            _version++;
            if (_writing) return;
            _writing = true;
        }
        Task.Run(WriteLoop);
    }

    /// <summary>
    /// 同步落盘。给"写完就应该立刻生效、且不在意这点耗时"的场景用 ——
    /// 目前是"记录失败提示的节流时间"(弹窗后进程可能随即被关掉, 见 SetLastUpdateFailureNotice)。
    /// </summary>
    public void SaveNow()
    {
        var json = BuildJson();
        if (json == null) return;
        lock (_saveGate)
        {
            // 让"已经取走旧内容、还没落盘"的后台写失效(见 WriteLoop 的版本校验),
            // 否则那次旧写可能落在这份新内容之后, 把新值覆盖回旧的。
            _version++;
            _pendingJson = null;
        }
        try { WriteAtomic(json); } catch { /* 写入失败不影响使用 */ }
    }

    /// <summary>把当前设置序列化成 JSON(纯内存操作, 微秒级)</summary>
    private string? BuildJson()
    {
        try
        {
            return JsonSerializer.Serialize(Snapshot(), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    // --- 异步写盘状态 ---
    private readonly object _saveGate = new();
    private string? _pendingJson;
    private bool _writing;

    /// <summary>写入内容的版本号。用于让"已经取走旧内容的后台写"作废(见 WriteLoop)。</summary>
    private int _version;

    /// <summary>
    /// 后台写循环: 有内容就写, 没有就退出并把"在写"标记还给下一个调用者。
    /// 退出前会把"本次写已完成"的信号发给等待者(见 _drained, Flush 用它等在途写落地)。
    /// </summary>
    private void WriteLoop()
    {
        while (true)
        {
            string json;
            int version;
            lock (_saveGate)
            {
                if (_pendingJson == null)
                {
                    _writing = false;
                    SignalDrained();
                    return;
                }
                json = _pendingJson;
                version = _version;
                _pendingJson = null;
            }
            try
            {
                // 取内容到真正落盘之间可能又有更新的内容进来(新的 Save, 或 SaveNow 的同步写) ——
                // 那这次写就已经过时, 跳过它, 免得用旧值把新值覆盖回去。
                // 跳过是安全的: 新内容要么还在 _pendingJson 里(循环下一轮会写), 要么已被 SaveNow 写完。
                if (Volatile.Read(ref _version) != version)
                {
                    SignalDrained();
                    continue;
                }
                WriteAtomic(json);
            }
            catch
            {
                // 写入失败不影响使用
            }
            SignalDrained();
        }
    }

    /// <summary>
    /// "在途写已落地(或已作废)"信号。★ Flush 退出前必须等它, 否则:
    ///   WriteLoop 刚从队列取走内容、正在 File.WriteAllText 写到一半 → 进程退出 →
    ///   settings.json 留下半个文件 → 下次启动 JSON 解析失败 → 用户所有设置回默认。
    /// 用 TCS 而不是 Sleep/轮询: 写完的那一瞬间立刻放行, 退出不多等一毫秒。
    /// </summary>
    private TaskCompletionSource<bool>? _drained;

    /// <summary>唤醒所有等"写净"的调用方。调用方须持 _saveGate。</summary>
    private void SignalDrained()
    {
        if (_drained == null) return;
        var tcs = _drained;
        _drained = null;
        tcs.TrySetResult(true);
    }

    /// <summary>
    /// 同步把所有未落盘的内容写净(进程退出前调用)。
    ///
    /// 2026-11-07 修: 旧版只写 _pendingJson 就返回 —— 如果 WriteLoop 已经取走了内容、
    /// 正在写文件的半路上, 这次退出会把它拦腰砍断, 留下损坏的 JSON(见 _drained 的说明)。
    /// 现在的顺序: ① 作废在途写(版本号+1, 让 WriteLoop 那次写跳过) ② 等它真正退出写循环
    /// ③ 若队列里还有新内容(作废之后又 Save 过), 同步补写一次。
    /// </summary>
    public void Flush()
    {
        Task drainedWait;
        lock (_saveGate)
        {
            // ① 让"已取走、还没写"的后台写作废: 它落盘的话会盖掉这份 pending(或未来的写)
            _version++;
            _pendingJson = null;
            // ② 等 WriteLoop 走完当前这一轮(写完或作废跳过)并退出
            if (_writing)
            {
                _drained ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                drainedWait = _drained.Task;
            }
            else
            {
                return;   // 没有在途写, 队列也空了
            }
        }
        try { drainedWait.Wait(); } catch { /* 等待被中断也要继续补写 */ }

        // ③ 作废期间又有新 Save 进来的话, 这里补上最后一次
        string? json;
        lock (_saveGate)
        {
            json = _pendingJson;
            _pendingJson = null;
        }
        if (json == null) return;
        try { WriteAtomic(json); } catch { /* 退出阶段忽略 */ }
    }

    /// <summary>
    /// 原子写: 先写临时文件再替换。直接覆写 settings.json 的话, 写入瞬间崩溃/断电
    /// 会留下半个文件 —— 下次启动解析失败 = 全部设置回默认。
    /// ★ 2026-11-07 收敛到 Helpers.AtomicFile: 仓库里同一惯用法已有四份, 只留一份。
    /// </summary>
    private static void WriteAtomic(string json) => AtomicFile.WriteAllText(FilePath, json);

    /// <summary>
    /// 改"跳过赞助片段"的开关与类别并落盘。
    /// 两个值放在同一个方法里: 它们总是被同一个界面动, 分开写迟早出现"改了类别却把开关重置"。
    /// </summary>
    public void SetSponsorBlock(bool enabled, string categories)
    {
        var next = categories ?? "";
        if (SponsorBlockEnabled == enabled &&
            string.Equals(SponsorBlockCategories, next, StringComparison.Ordinal)) return;
        SponsorBlockEnabled = enabled;
        SponsorBlockCategories = next;
        Save();
        SponsorBlockChanged?.Invoke();
    }

    /// <summary>改"关闭时最小化到托盘"并落盘</summary>
    public void SetCloseToTray(bool value)
    {
        if (CloseToTray == value) return;
        CloseToTray = value;
        Save();
    }

    /// <summary>
    /// 改"显示相关视频"并落盘。
    /// ★ 需要广播: 已经打开的播放器要立即隐藏 / 重新加载相关视频, 不能等下一次换片。
    /// </summary>
    public void SetShowRelatedVideos(bool value)
    {
        if (ShowRelatedVideos == value) return;
        ShowRelatedVideos = value;
        Save();
        RelatedVideosChanged?.Invoke();
    }

    /// <summary>
    /// 改骨架屏动效档位并落盘。
    ///
    /// ★ 不广播事件: 每个 <see cref="Views.Controls.SkeletonHost"/> 在"该不该播动效"时
    ///   现读本属性(<c>SkeletonPolicy.ShouldAnimate(Svc.Settings.SkeletonMotionMode, ...)</c>),
    ///   下一次显形/呼吸重启就自动生效 —— 骨架只存在于加载期间(通常一两秒),
    ///   为了"改设置的瞬间连正在跑的那一轮呼吸也换档"去维护一个全局订阅表不值得。
    /// </summary>
    public void SetSkeletonMotionMode(SkeletonMotionMode mode)
    {
        if (SkeletonMotionMode == mode) return;
        SkeletonMotionMode = mode;
        Save();
    }

    /// <summary>
    /// 改「自动连播」并落盘。
    /// ★ 需要广播: 已经打开的播放器要立刻收掉/补上连播队列, 不能等下一次换片。
    /// </summary>
    public void SetAutoPlayNext(bool value)
    {
        if (AutoPlayNext == value) return;
        AutoPlayNext = value;
        Save();
        AutoPlayNextChanged?.Invoke();
    }

    /// <summary>
    /// 改「详情栏展开把手」并落盘。
    /// ★ 需要广播: 已经打开的播放器要立刻显示/隐藏那条把手, 不能等下一次换片。
    /// </summary>
    public void SetShowInfoExpandGrip(bool value)
    {
        if (ShowInfoExpandGrip == value) return;
        ShowInfoExpandGrip = value;
        Save();
        InfoExpandGripChanged?.Invoke();
    }

    /// <summary>
    /// 改「点楼中楼直接开卡片」并落盘。
    /// ★ 不需要广播: 行为在点击那一刻读 <see cref="ThreadClickOpensCard"/>, 改完立即生效。
    /// </summary>
    public void SetThreadClickOpensCard(bool value)
    {
        if (ThreadClickOpensCard == value) return;
        ThreadClickOpensCard = value;
        Save();
    }

    /// <summary>
    /// 字幕设置变更。播放器据此即时同步(开关状态/当前语言/字号)。
    /// ★ 与 DanmakuSettingsChanged 同款语义: 设置页改动要立刻反映到正在播放的窗口。
    /// </summary>
    public event Action? SubtitleSettingsChanged;

    /// <summary>语言串的清洗: 去空白、限长。空/超长一律归空串(= 没选过)。</summary>
    private static string SanitizeSubtitleLan(string? lan)
    {
        var v = (lan ?? "").Trim();
        return v.Length is > 0 and <= 64 ? v : "";
    }

    /// <summary>
    /// 改字幕开关/语言偏好并落盘(播放器的弹层与设置页共用这一个入口)。
    /// ★ 两个参数都允许传 null = "保持不变" —— 调用方只改其中一项时不必把另一项也读出来。
    /// ★ 广播不带具体值: 订阅方(播放器)自己读设置即可, 免得签名跟着字段清单膨胀。
    /// </summary>
    public void UpdateSubtitleSettings(bool? enabled = null, string? lan = null)
    {
        var changed = false;
        if (enabled.HasValue && SubtitleEnabled != enabled.Value)
        {
            SubtitleEnabled = enabled.Value;
            changed = true;
        }
        if (lan != null)
        {
            var next = SanitizeSubtitleLan(lan);
            if (!string.Equals(SubtitleLan, next, StringComparison.Ordinal))
            {
                SubtitleLan = next;
                changed = true;
            }
        }
        if (!changed) return;
        Save();
        SubtitleSettingsChanged?.Invoke();
    }

    /// <summary>改字幕字号并落盘。越界值夹回合法区间(与弹层滑杆/设置页滑杆同一套上下限)。</summary>
    public void SetSubtitleFontPercent(int percent)
    {
        var v = Math.Clamp(percent, SubtitleFontMinPercent, SubtitleFontMaxPercent);
        if (SubtitleFontPercent == v) return;
        SubtitleFontPercent = v;
        Save();
        SubtitleSettingsChanged?.Invoke();
    }

    /// <summary>改"自动检查更新"并落盘</summary>
    public void SetAutoCheckUpdate(bool value)
    {
        if (AutoCheckUpdate == value) return;
        AutoCheckUpdate = value;
        Save();
    }

    private static bool IsHttpUrl(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>镜像预设 → 前缀(自定义取手填地址; 未知预设/空地址/非 http(s) = 直连)</summary>
    public static string ResolveUpdateMirrorPrefix(string? preset, string? custom) => (preset ?? "").Trim() switch
    {
        "gh-proxy" => "https://gh-proxy.com/",
        "自定义" => IsHttpUrl((custom ?? "").Trim()) ? (custom ?? "").Trim() : "",
        _ => ""
    };

    /// <summary>
    /// 把(可能来自旧配置的)镜像字段规范化为 开关/预设/自定义地址/生效前缀。
    /// 抽成纯函数: 迁移规则微妙, 单测要能覆盖旧值命中预设、未知值落自定义、空值直连、非法地址直连。
    /// </summary>
    public static (bool Enabled, string Preset, string Custom, string Mirror)
        ResolveUpdateMirrorState(AppSettings s)
    {
        var preset = s.UpdateMirrorPreset is "gh-proxy" or "自定义"
            ? s.UpdateMirrorPreset
            : "";
        var custom = (s.UpdateMirrorCustom ?? "").Trim();
        var legacy = (s.UpdateMirror ?? "").Trim();
        var enabled = s.UpdateMirrorEnabled;
        if (preset.Length == 0 || (!enabled && legacy.Length > 0))
        {
            // 旧配置只有 UpdateMirror: 迁移成开关+预设/自定义, 原行为不变
            preset = legacy switch
            {
                "" => "gh-proxy",
                "https://gh-proxy.com/" or "https://gh-proxy.com" => "gh-proxy",
                // 已下线的 ghfast / ghproxy: 老配置若还写着它们的地址, 迁移到唯一可用的 gh-proxy, 免得停在死镜像上
                "https://ghfast.top/" or "https://ghfast.top"
                    or "https://ghproxy.net/" or "https://ghproxy.net" => "gh-proxy",
                _ => "自定义"
            };
            custom = preset == "自定义" ? legacy : "";
            enabled = legacy.Length > 0;
        }
        var mirror = enabled ? ResolveUpdateMirrorPrefix(preset, custom) : "";
        return (enabled, preset, custom, mirror);
    }

    /// <summary>改更新镜像配置并落盘(开关 + 预设 + 自定义地址); UpdateMirror 只存解析后的生效值</summary>
    public void SetUpdateMirror(bool enabled, string preset, string custom)
    {
        var nextPreset = preset is "gh-proxy" or "自定义" ? preset : "gh-proxy";
        var nextCustom = (custom ?? "").Trim();
        var nextMirror = enabled ? ResolveUpdateMirrorPrefix(nextPreset, nextCustom) : "";
        if (UpdateMirrorEnabled == enabled && UpdateMirrorPreset == nextPreset
            && UpdateMirrorCustom == nextCustom && UpdateMirror == nextMirror) return;
        UpdateMirrorEnabled = enabled;
        UpdateMirrorPreset = nextPreset;
        UpdateMirrorCustom = nextCustom;
        UpdateMirror = nextMirror;
        Save();
    }

    /// <summary>记下"跳过此版本"并落盘。只对自动检查生效(见 UpdateChecker.AutoCheckAsync)。</summary>
    public void SetSkippedVersion(string version)
    {
        var next = version ?? "";
        if (string.Equals(SkippedVersion, next, StringComparison.Ordinal)) return;
        SkippedVersion = next;
        Save();
    }

    /// <summary>
    /// 记下"失败提示窗已弹出"的时间并落盘(节流用, 见 UpdateChecker.NotifyFailureAsync)。
    /// ★ 用 SaveNow 而不是异步 Save: 弹出提示窗之后进程随时可能被用户关掉/强杀,
    ///   节流时间必须已经躺在磁盘上, 否则下次启动会马上再被同一个失败打扰一次。
    ///   这条路径一天最多走一次, 一次同步写盘(约 1ms)不值得为它做异步。
    /// </summary>
    public void SetLastUpdateFailureNotice(DateTimeOffset whenUtc)
    {
        LastUpdateFailureNoticeUtc = whenUtc.ToUniversalTime();
        SaveNow();
    }

    /// <summary>
    /// 改"免登录 1080P"并落盘。
    /// 不需要广播事件: 该开关只在下一次取流时被读取(ApiClient.ApplyTryLook),
    /// 播放中的视频不会因为改它而中断 —— 用户想立刻生效, 换一集/重进即可。
    /// </summary>
    public void SetNoLogin1080P(bool value)
    {
        if (NoLogin1080P == value) return;
        NoLogin1080P = value;
        Save();
    }

    /// <summary>
    /// 改「崩溃转储」开关并落盘, **同时立刻登记/移除转储配置**。
    ///
    /// ★ 2026-12-06 起转储由 .NET 运行时 createdump 实现(见 <see cref="CrashDumpService"/>),
    ///   它只认**进程启动前**的环境变量 —— 所以打开/关闭本项都是"下次启动生效";
    ///   设置页会明确提示用户重启。设置项只记录"用户想不想要", 启动时由
    ///   <see cref="ApplyCrashDumpSetting"/> 按它重新落地。
    /// ★ 装不上(权限/目录不可写)不能把设置改回去:
    ///   设置项记着用户的意图, 下次启动还会再试一次(见 <see cref="ApplyCrashDumpSetting"/>)。
    /// ★ 返回值是"配置是否真的落地了" —— 调用方(设置页)据此提示用户,
    ///   而不是让界面显示"已开启"却什么都没发生。
    /// </summary>
    public bool SetCrashDumpEnabled(bool value)
    {
        if (CrashDumpEnabled == value) return ApplyCrashDumpSetting();
        CrashDumpEnabled = value;
        Save();
        return ApplyCrashDumpSetting();
    }

    /// <summary>
    /// 按当前设置值把崩溃转储配置落地(启动时调一次)。
    ///
    /// ★ 为什么启动时要再落一次:
    ///   ① 用户可能在别的程序里改过/删过注册表项, 那时"设置显示开着但实际没开";
    ///   ② createdump 的启用状态由**本进程启动时的环境变量**决定, 重启后必须重新判断。
    ///   ⇒ 每次启动都按设置重新落地一次。
    /// </summary>
    public bool ApplyCrashDumpSetting()
    {
        try
        {
            if (CrashDumpEnabled)
                CrashDumpService.Enable(CrashDumpService.DefaultDumpDirectory);
            else
                CrashDumpService.Disable();
            return true;
        }
        catch (Exception ex)
        {
            // 装不上就记一笔: 用户反馈"开了没转储"时, 这里能看出原因
            App.ReportError(ex);
            return false;
        }
    }

    /// <summary>
    /// 改"默认画质"并落盘。
    ///
    /// ★ 不需要广播事件: 它只在**取流那一刻**被读(播放器 ResetForNewMedia 快照给 _currentQn,
    ///   以及 ApiClient.GetPlayUrlAsync 的降级判定), 播放中的视频不会因为改它而中断 ——
    ///   要立刻生效, 换一集/重进即可。这与"免登录 1080P"同款(见 SetNoLogin1080P)。
    ///
    /// 非法档位(Normalize 之后与现值相同)直接 return, 不写盘: 下拉框回写时可能把一个
    /// 表外的值送进来, 落盘一个表外值会让下次启动的 Normalize 白跑一趟。
    /// </summary>
    public void SetPreferredQuality(int qn)
    {
        var next = QualityPreference.Normalize(qn);
        if (PreferredQualityQn == next) return;
        PreferredQualityQn = next;
        Save();
    }

    /// <summary>
    /// 切换**窗口背景材质**并落盘, 广播给所有已打开的窗口。
    ///
    /// ★ 2026-10-06 起这一个方法同时承担"开关 + 变体选择"(四种材质平级):
    ///   传 <see cref="BackdropMaterial.None"/> 就是关闭。
    ///   ⇒ 原来那个 SetAcrylic(bool) 已删除 —— 两个入口并存迟早出现"开关说开、材质说无"的矛盾。
    /// ★ 必须走事件(不能只改资源字典): 材质要动窗口的**原生合成属性**(DWM),
    ///   每个窗口都得自己重下一次。
    /// </summary>
    public void SetAcrylicMaterial(BackdropMaterial material)
    {
        // 非法枚举值挡在这里: 否则会下发一个 DWM 不认识的 DWMSBT, 材质静默不生效
        if (!Enum.IsDefined(typeof(BackdropMaterial), material)) return;
        if (AcrylicMaterial == material) return;
        AcrylicMaterial = material;
        Save();
        AcrylicChanged?.Invoke();
    }

    /// <summary>
    /// 设置卡片页列数(0 = 自动)并落盘, 广播给所有窗口。
    /// ★ 它不是"改个资源"那种轻量变更: 列数写进 Helpers.CardWall 的静态属性后,
    ///   所有已存在的卡片墙都要**立刻重算**, 所以这里调 CardWall.SetFixedColumns(它内部会 RefreshAll)。
    /// </summary>
    public void SetCardColumns(int columns)
    {
        var v = columns <= 0 ? 0 : Math.Clamp(columns, Helpers.CardWall.FixedColumnsMin, Helpers.CardWall.FixedColumnsMax);
        if (CardColumns == v) return;
        CardColumns = v;
        Helpers.CardWall.SetFixedColumns(v);
        Save();
        LayoutChanged?.Invoke();
    }

    /// <summary>
    /// 设置软件缩放百分比并落盘, 广播给所有窗口。
    /// ★ 与列数同理: 倍率落在静态的 <see cref="Helpers.UiScale"/> 上, 各窗口的根元素
    ///   各自持有 LayoutTransform, 所以必须通知每个窗口重新施加一次(见 FluentWindow.OnLayoutChanged)。
    /// </summary>
    public void SetUiScalePercent(int percent)
    {
        var v = Helpers.UiScale.ClampPercent(percent);
        if (UiScalePercent == v) return;
        UiScalePercent = v;
        Helpers.UiScale.SetPercent(v);
        Save();
        LayoutChanged?.Invoke();
    }

    /// <summary>
    /// 设置鼠标滚轮速度百分比并落盘。
    /// ★ 不需要任何广播: 生效值落在 <see cref="Helpers.WheelScroll"/> 的静态字段上,
    ///   下一次滚轮事件直接读到新值, 没有已存在的可视树需要重排。
    /// </summary>
    public void SetWheelSpeedPercent(int percent)
    {
        var v = Helpers.WheelScroll.ClampPercent(percent);
        if (WheelSpeedPercent == v) return;
        WheelSpeedPercent = v;
        Helpers.WheelScroll.SetPercent(v);
        Save();
    }

    /// <summary>
    /// 设置界面**文字**缩放百分比并落盘。
    ///
    /// ★ **不需要** LayoutChanged 广播(与软件缩放不同): 生效值落在 UiTextScale 的令牌字典里,
    ///   而 XAML 用的是 DynamicResource —— 字典一改值, 所有引用它的元素自动重新解析。
    ///   这比"逐窗口重排"既快又完整(未创建的窗口也天然是新字号)。
    /// ★ 但**需要** UiTextScale.Changed: 限行高度(<c>TextClamp</c>)和设置页说明文字
    ///   不是纯 DynamicResource 能覆盖的, 它们要重算。
    /// </summary>
    public void SetUiTextScalePercent(int percent)
    {
        var v = Helpers.UiTextScale.ClampPercent(percent);
        if (UiTextScalePercent == v) return;
        UiTextScalePercent = v;
        Helpers.UiTextScale.SetPercent(v);
        Save();
        TextScaleChanged?.Invoke();
    }

    /// <summary>
    /// 设置多行文本的行距倍率并落盘。与 <see cref="SetUiTextScalePercent"/> 同一套路。
    /// </summary>
    public void SetUiLineSpacingPercent(int percent)
    {
        var v = Helpers.UiTextScale.ClampLineSpacing(percent);
        if (UiLineSpacingPercent == v) return;
        UiLineSpacingPercent = v;
        Helpers.UiTextScale.SetLineSpacing(v);
        Save();
        TextScaleChanged?.Invoke();
    }

    /// <summary>
    /// 字号 / 行距变化。窗口订阅它来重算"按行数限高"的那几处(见 <see cref="Helpers.UiTextScale.ClampHeightKey"/>)。
    /// ★ 与 <see cref="LayoutChanged"/> 分开: 那个是整窗重排(昂贵), 这个只影响文字高度。
    /// </summary>
    public event Action? TextScaleChanged;

    /// <summary>
    /// 设置界面字体并落盘, 广播给所有已打开的窗口(见 Helpers.UiFont.Changed)。
    /// 传空串 = 恢复默认。存储值先过清洗: 已卸载的字体/丢失的导入文件回落默认。
    /// ★ 与列数/缩放同理: 生效值落在静态的 UiFont.Current 上, 各窗口各自持有 FontFamily,
    ///   所以必须通知每个窗口重设一次(见 FluentWindow.OnUiFontChanged)。
    /// </summary>
    public void SetUiFont(string? stored)
    {
        var next = Helpers.UiFont.SanitizeStored(stored);
        if (string.Equals(UiFontFamily, next, StringComparison.Ordinal)) return;
        UiFontFamily = next;
        Helpers.UiFont.SetFromSettings(next);
        Save();
    }

    /// <summary>
    /// 影响**布局**的设置变化(列数/缩放)。界面据此重新排版 ——
    /// 与主题那类"换笔刷"不同, 这些必须让可视树重新测量。
    /// </summary>
    public event Action? LayoutChanged;

    /// <summary>
    /// **下载位置**变化。改位置只影响"以后下载到哪", 订阅方(设置页/离线缓存页)要把
    /// 显示的路径换成新值。
    /// ★ 已下载的视频**不迁移**: 那是用户的成品文件, 静默搬动等于替他做决定
    ///   (可能几十 GB, 也可能他就是想留在原处)。
    /// </summary>
    public event Action? DownloadDirChanged;
    /// <summary>
    /// 设置自定义下载位置(空串 = 恢复默认的系统下载文件夹)并落盘, 广播给界面。
    ///
    /// ★ <paramref name="path"/> 先过 AppPaths 校验, 非法/不存在一律回落默认目录 ——
    ///   返回的是**实际生效**的目录, 调用方拿它回显(用户能看到自己填的到底生效没)。
    /// ★ 与旧的 SetCacheRoot 不同: **没有 migrate 参数** —— 下载目录下的文件是成品,
    ///   不该被程序自动搬走。
    /// </summary>
    public string SetDownloadDir(string? path)
    {
        // 归一化后再存: 用户填的 "D:\视频\" 与存着的 "D:\视频" 应当视为同一个。
        var normalized = AppPaths.NormalizeDir(path) ?? "";
        var effective = AppPaths.SetDownloadDir(normalized);
        // ★ 存"生效值"而不是"用户输入": 存了非法路径的话, 下次启动 Normalize 又会把它
        //   判掉回落默认 —— 那等于用户看到的路径和实际用的不是一个。
        //   (还原默认时 effective == DefaultDownloadDir, 存空串以保持"没自定义过"的语义)
        DownloadDir = string.Equals(effective, AppPaths.DefaultDownloadDir, StringComparison.OrdinalIgnoreCase)
            ? ""
            : effective;

        Save();
        DownloadDirChanged?.Invoke();
        return effective;
    }

    /// <summary>
    /// 调节浅色主题亚克力透明度(可调范围见 <see cref="AcrylicOpacityLightMin"/>)并落盘, 广播给所有窗口重设背景
    /// </summary>
    public void SetAcrylicOpacityLight(int opacity)
    {
        opacity = Math.Clamp(opacity, AcrylicOpacityLightMin, AcrylicOpacityLightMax);
        if (AcrylicOpacityLight == opacity) return;
        AcrylicOpacityLight = opacity;
        Save();
        AcrylicChanged?.Invoke();
    }

    /// <summary>调节深色主题亚克力透明度(可调范围见 <see cref="AcrylicOpacityDarkMin"/>)并落盘, 广播给所有窗口重设背景</summary>
    public void SetAcrylicOpacityDark(int opacity)
    {
        opacity = Math.Clamp(opacity, AcrylicOpacityDarkMin, AcrylicOpacityDarkMax);
        if (AcrylicOpacityDark == opacity) return;
        AcrylicOpacityDark = opacity;
        Save();
        AcrylicChanged?.Invoke();
    }


    /// <summary>
    /// 改 CDN 线路设置并落盘。
    /// 三个值放在同一个方法里: 它们总是被同一张设置卡片一起改,
    /// 分开写迟早出现"改了模式却把手动选的那家重置掉"。
    /// </summary>
    public void SetCdn(CdnSelectMode mode, string manualId, bool blockPcdn)
    {
        var nextId = CdnOption.ById(manualId)?.Id ?? "";
        if (CdnMode == mode &&
            string.Equals(CdnManualId, nextId, StringComparison.Ordinal) &&
            BlockPcdn == blockPcdn) return;

        CdnMode = mode;
        CdnManualId = nextId;
        BlockPcdn = blockPcdn;
        Save();
    }

    /// <summary>
    /// 弹幕相关设置被修改后调用: 持久化并广播。
    /// 后两个参数是"可选覆盖": 传 null 表示不改这一项 —— 调用点(播放器滑块/开关)大多
    /// 只关心其中一两个值, 让它们把不关心的项显式传一遍很容易漏掉新加的字段
    /// (表现就是"改 A 顺手把 B 重置回默认")。
    /// </summary>
    public void UpdateDanmakuSettings(bool enabled, int areaPercent, bool smartFilter,
        bool? colorful = null,
        bool? filterScroll = null, bool? filterFixed = null,
        bool? filterColorful = null, bool? filterAdvanced = null,
        int? opacityPercent = null, int? fontScalePercent = null, int? speedLevel = null,
        bool? pillBackground = null, DanmakuTextEffect? textEffect = null)
    {
        var nextColorful = colorful ?? DanmakuColorful;
        var nextFScroll = filterScroll ?? DanmakuFilterScroll;
        var nextFFixed = filterFixed ?? DanmakuFilterFixed;
        var nextFColorful = filterColorful ?? DanmakuFilterColorful;
        var nextFAdvanced = filterAdvanced ?? DanmakuFilterAdvanced;
        // 三个外观项同样走"传 null 表示不改": 播放器调滑杆时只想改不透明度,
        // 要是顺手把字号/速度重置回默认, 用户会觉得"我刚调好的速度又变了"。
        var nextOpacity = Math.Clamp(opacityPercent ?? DanmakuOpacityPercent, 0, 100);
        var nextFont = Math.Clamp(fontScalePercent ?? DanmakuFontScalePercent, 50, 300);
        var nextSpeed = Math.Clamp(speedLevel ?? DanmakuSpeedLevel,
            Helpers.DanmakuMotion.MinSpeedLevel, Helpers.DanmakuMotion.MaxSpeedLevel);
        // 胶囊底衬(2026-11-05): 同样走"传 null 表示不改"。
        var nextPill = pillBackground ?? DanmakuPillBackground;
        // 文字效果(2026-12-14): 传 null = 不改; 传进来的值先收拢到合法档位。
        var nextTextEffect = Helpers.DanmakuTextEffects.Normalize(textEffect ?? DanmakuTextEffect);
        var changed = enabled != DanmakuEnabled
            || areaPercent != DanmakuAreaPercent
            || smartFilter != DanmakuSmartFilter
            || nextColorful != DanmakuColorful
            || nextFScroll != DanmakuFilterScroll
            || nextFFixed != DanmakuFilterFixed
            || nextFColorful != DanmakuFilterColorful
            || nextFAdvanced != DanmakuFilterAdvanced
            || nextOpacity != DanmakuOpacityPercent
            || nextFont != DanmakuFontScalePercent
            || nextSpeed != DanmakuSpeedLevel
            || nextPill != DanmakuPillBackground
            || nextTextEffect != DanmakuTextEffect;
        DanmakuEnabled = enabled;
        DanmakuAreaPercent = Math.Clamp(areaPercent, 25, 100);
        DanmakuSmartFilter = smartFilter;
        DanmakuColorful = nextColorful;
        DanmakuFilterScroll = nextFScroll;
        DanmakuFilterFixed = nextFFixed;
        DanmakuFilterColorful = nextFColorful;
        DanmakuFilterAdvanced = nextFAdvanced;
        DanmakuOpacityPercent = nextOpacity;
        DanmakuFontScalePercent = nextFont;
        DanmakuSpeedLevel = nextSpeed;
        DanmakuPillBackground = nextPill;
        DanmakuTextEffect = nextTextEffect;
        Save();
        if (changed) DanmakuSettingsChanged?.Invoke();
    }
}
