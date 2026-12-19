using System;
using System.Collections.Generic;

namespace BiliDesk.Models;

// ★ 2026-11-07 由 Models.cs 拆分而来(纯移动、零逻辑改动)。本文件: 杂项: 离线缓存条目 / 赞助片段 / 主题与材质枚举 / UrlUtil

/// <summary>
/// 离线缓存里的一条本地视频文件。
/// 它对应下载目录里的一个真实文件, 不是从接口拿到的数据。
/// </summary>
public class CacheEntry
{
    public string FilePath { get; set; } = "";
    public string Name { get; set; } = "";
    public string SizeText { get; set; } = "";
    public string TimeText { get; set; } = "";

    /// <summary>原始字节数(算总占用用, 不显示)</summary>
    public long Bytes { get; set; }

    /// <summary>
    /// 封面地址(2026-12-04 新增)。来自 <see cref="Services.DownloadedVideoStore"/> ——
    /// 下载完成那一刻记下的接口封面。空串 = 旧文件没记录过, 界面显示占位图。
    /// </summary>
    public string Cover { get; set; } = "";

    /// <summary>清晰度标签(如 "1080P HEVC"), 空串时界面不显示那一枚小标签。</summary>
    public string QualityText { get; set; } = "";

    /// <summary>时长角标(如 "12:34"), 0 时为空串。</summary>
    public string DurationText { get; set; } = "";

    /// <summary>标题(记录里的原始标题; 缺记录时等于 <see cref="Name"/>)</summary>
    public string Title { get; set; } = "";

    /// <summary>音质标签(如 "192K"), 空串时界面不显示。</summary>
    public string AudioText { get; set; } = "";

    /// <summary>是否带随包弹幕/字幕(界面显示一枚"含弹幕/字幕"小标签)。</summary>
    public bool HasExtras { get; set; }

    /// <summary>对应的下载任务 id(空 = 旧文件, 没有队列记录)。</summary>
    public string TaskId { get; set; } = "";

    /// <summary>这条任务是否处于"已暂停/失败", 卡片上给「继续」入口。</summary>
    public bool CanResume { get; set; }
}

/// <summary>
/// SponsorBlock 的一条片段标注(B 站社区众筹的"空降"数据)。
/// 字段名对齐服务端返回, 见 Services/SponsorBlockService。
///
/// ★ 2026-12-12: 上游项目已由社区接手(BiliFlashDrop / BilibiliSponsorBlock/plugin),
///   数据源恢复, 本功能随之回归。服务端接口仍是 SponsorBlock 兼容的
///   <c>GET /api/skipSegments?videoID=…&amp;cid=…</c>, 返回字段与本类一一对应。
/// </summary>
public sealed class SponsorSegment
{
    /// <summary>
    /// 该片段所属**分 P** 的 cid。
    /// ★ 必须和当前正在播的 cid 相同才允许使用 —— 多 P 视频的片段是按分 P 标注的,
    /// 拿错分 P 的片段会把用户跳到完全不相干的位置。
    /// (服务端支持按 cid 过滤, 这里再校验一遍是防御性的。)
    /// </summary>
    public long Cid { get; set; }

    /// <summary>类别 id(服务端原值, 如 "sponsor"; 中文名见 SponsorCategories)</summary>
    public string Category { get; set; } = "";

    /// <summary>
    /// 动作类型: <c>skip</c>=跳过 / <c>full</c>=整条视频都是该类内容 / <c>mute</c>=静音 / <c>poi</c>=精彩时刻。
    /// ★ 只有 skip 能当"区间"处理: full 的 segment 是 [0, 0], 当成区间跳会直接回到开头。
    /// </summary>
    public string ActionType { get; set; } = "";

    public double StartSec { get; set; }
    public double EndSec { get; set; }

    /// <summary>标注 id。用于"这条已经处理过(跳过/撤回)"的去重</summary>
    public string Uuid { get; set; } = "";

    /// <summary>社区净投票。负数 = 被投下去的存疑标注, 不跳</summary>
    public int Votes { get; set; }

    public long StartMs => (long)(StartSec * 1000);
    public long EndMs => (long)(EndSec * 1000);

    /// <summary>给界面看的中文名</summary>
    public string Label => SponsorCategories.LabelOf(Category);
}

/// <summary>
/// SponsorBlock 的类别表。
///
/// id 是**服务端原值, 不能改**(改一个字母就查不到数据); 中文名只用于界面。
/// 这里只列**能按区间跳过(<c>actionType=skip</c>)且 B 站语境下真会出现**的类别:
///   · full 类(exclusive_access / aigc)整条视频都是, 没有区间可跳;
///   · poi_highlight 是"精彩时刻"(actionType=poi), 不是"跳过";
///   · jumpscare 是"静音"(actionType=mute), 本应用不做静音。
/// 把它们放进设置页只会让用户勾了却没反应, 所以不列。
/// </summary>
public static class SponsorCategories
{
    public const string Sponsor = "sponsor";
    public const string SelfPromo = "selfpromo";
    public const string Interaction = "interaction";
    public const string Intro = "intro";
    public const string Outro = "outro";
    public const string Preview = "preview";
    public const string Filler = "filler";
    public const string MusicOffTopic = "music_offtopic";
    public const string Padding = "padding";

    /// <summary>(id, 界面名) —— 数组顺序 = 设置页里的显示顺序</summary>
    public static readonly (string Id, string Label)[] All =
    {
        (Sponsor, "赞助广告"),
        (SelfPromo, "自我推广"),
        (Interaction, "三连提醒"),
        (Intro, "开场动画"),
        (Outro, "结尾动画"),
        (Preview, "预告 / 回顾"),
        (Filler, "离题片段"),
        (MusicOffTopic, "非音乐部分"),
        (Padding, "填充内容")
    };

    /// <summary>id → 中文名; 不认识的 id 原样返回(界面上也不会因此变成空白)</summary>
    public static string LabelOf(string? id)
    {
        foreach (var (i, label) in All)
            if (i == id) return label;
        return id ?? "";
    }

    /// <summary>这个 id 是不是本应用支持的类别</summary>
    public static bool IsKnown(string? id)
    {
        foreach (var (i, _) in All)
            if (i == id) return true;
        return false;
    }

    /// <summary>
    /// 进度条上该类别色块的颜色。
    ///
    /// 和类别表放在一起是有意的: 以后加类别时会被迫在这里选一个颜色,
    /// 不会出现"新类别在进度条上没颜色"的漏网。
    /// 选的都是在深色控制栏上够扎眼的颜色(进度条压在视频上, 底色永远是暗的)。
    /// </summary>
    public static string MarkColorHex(string? id) => id switch
    {
        Sponsor => "#FB7299",        // 恰饭: 直接用 B 站品牌粉, 最醒目
        SelfPromo => "#FFB74D",      // 自我推广: 橙
        Interaction => "#FF8A65",    // 三连提醒: 珊瑚橙
        Intro => "#4FC3F7",          // 开场: 蓝
        Outro => "#9575CD",          // 结尾: 紫
        Preview => "#4DB6AC",        // 预告回顾: 青
        Filler => "#A1887F",         // 离题: 棕
        MusicOffTopic => "#7986CB",  // 非音乐: 靛蓝
        Padding => "#90A4AE",        // 填充(前黑后黑): 蓝灰
        _ => "#BDBDBD"               // 不认识的类别: 中性灰(照旧能看见, 不会消失)
    };

    /// <summary>
    /// 归一化一份"类别串": 只保留本应用认识的 id, 去重、去空白;
    /// 一个都不剩时退回默认的 sponsor(与"清空类别"的处理一致, 不能让功能静默失效)。
    /// 读设置时必须过一遍 —— 用户的配置里可能留着我们已经下掉的旧类别, 也可能被手改坏。
    /// </summary>
    public static string Sanitize(string? csv)
    {
        var kept = new List<string>();
        if (!string.IsNullOrWhiteSpace(csv))
        {
            foreach (var raw in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var id = raw.Trim();
                if (id.Length == 0 || kept.Contains(id)) continue;
                if (!IsKnown(id)) continue;
                kept.Add(id);
            }
        }
        return kept.Count > 0 ? string.Join(",", kept) : Sponsor;
    }
}

/// <summary>外观模式</summary>
public enum AppTheme
{
    System,
    Light,
    Dark
}

/// <summary>
/// 播放器浮层(控制栏 / 弹层 / 气泡 / OSD / 小窗栏)的配色模式(2026-12-13)。
///
/// ★ 为什么单独给播放器一个开关, 而不是直接跟随 <see cref="AppTheme"/>:
///   播放器主题(控制栏/弹层/提示气泡/视频边带/聆听画布那一整套)压在视频画面上, 与"应用界面深浅色"
///   是两个不同的可读性场景 —— 有人喜欢深色界面 + 深色播放器(看片时最不抢眼), 也有人希望
///   亮色界面下播放器也是浅色(与界面统一)。硬绑在一起会让其中一方永远得不到想要的组合。
/// ★ 2026-12-16: 设置里那一项从"控制栏配色"更名为「播放器主题」, 并搬到「通用 → 外观」
///   (它管的不止控制栏); 播放器顶栏右上角另有一颗太阳/月亮按钮可以直接切(写的是
///   显式 Light/Dark, 不走 <see cref="FollowApp"/>)。
/// ★ 默认 <see cref="FollowApp"/>: 老配置缺字段时落到这里, 行为与新增本设置项之前一致
///   (深色主题下就是原来那套深色玻璃)。
/// </summary>
public enum PlayerChromeTheme
{
    /// <summary>跟随应用深浅色主题(默认)</summary>
    FollowApp,

    /// <summary>始终深色(半透明深底 + 白字)</summary>
    Dark,

    /// <summary>始终浅色(白底 + 深字)</summary>
    Light
}

/// <summary>
/// 图片查看器的配色模式(2026-12-19)。
///
/// ★ 与「播放器主题」(<see cref="PlayerChromeTheme"/>) 以及应用主题都是独立的:
///   查看器是一整块画布 + 浮动工具条, 浅色/深色要整体切换(画布底、顶栏、工具条胶囊、
///   文字与图标一起变), 不能拆成"仅组件浅色"。
/// ★ 默认 <see cref="FollowApp"/>: 老配置缺字段时落到这里 —— 浅色应用主题下查看器是浅色,
///   深色应用主题下保持原来的深色。
/// ★ 查看器底部工具条里的太阳/月亮按钮写的是**显式** Light/Dark, 不走 <see cref="FollowApp"/>,
///   否则应用主题一变就把用户的选择冲掉。
/// </summary>
public enum ImageViewerTheme
{
    /// <summary>跟随应用深浅色主题(默认)</summary>
    FollowApp,

    /// <summary>始终深色(近黑画布 + 白字, 与新增浅色模式之前一致)</summary>
    Dark,

    /// <summary>始终浅色(浅灰画布 + 深字)</summary>
    Light
}

/// <summary>
/// 窗口背景材质变体(2026-10-06 新增)。
///
/// ★★★ 为什么做这个而不是"模糊度": 系统**没有**任何 API 能改模糊半径
///   (模糊半径是 DWM 写死的内部常量, 唯一能改的办法是注入 dwm.exe hook 私有符号, 普通应用做不到)。
///   而"用哪种材质"是**官方开放**的 —— <c>DWMWA_SYSTEMBACKDROP_TYPE</c> 就是这个选择器。
///   这是唯一既真实、又观感差异明显的可控项, 所以把这一层开放给用户。
///
/// ★ 枚举值**直接等于** DWMWA_SYSTEMBACKDROP_TYPE 的取值(DWMSBT_*), 下发时不做映射 ——
///   少一层转换就少一处能写错的地方。★ 别改这些数字。
/// </summary>
public enum BackdropMaterial
{
    /// <summary>无材质: 窗口保持全透明(不申请任何 DWM 材质, 桌面直接透出、不模糊)。</summary>
    None = 1,

    /// <summary>
    /// 云母(Mica, 2)。★ 它是**不透明**的: 只采样一次桌面壁纸、且**从不透出后面的窗口**。
    /// 所以选它等于放弃"透出桌面"这个效果, 换来的是更沉稳的壁纸色调。
    /// </summary>
    Mica = 2,

    /// <summary>亚克力(Acrylic, 3) —— 默认。真·半透明磨砂, 实时透出桌面内容。</summary>
    Acrylic = 3,

    /// <summary>云母 Alt / 标签页材质(Tabbed, 4)。同样是壁纸基调的不透明材质, 层次比云母更平。</summary>
    MicaAlt = 4
}

/// <summary>
/// 首页「推荐」tab 的算法来源。
///
/// 两边是**两套不同的服务端模型**, 不是同一个接口换参数:
///   · <see cref="App"/> —— B 站手机客户端首页推荐流(app.bilibili.com/x/v2/feed/index)。
///     每次 10 条, 用 `idx` 游标 + `pull` 往下翻(见 Helpers/AppRecommendCursor)。
///     第三方客户端拿到的是 App 首页流; 按历史实测, 内容可能比网页版更通用。
///   · <see cref="Web"/> —— 浏览器网页版「为你推荐」(wbi/index/top/feed/rcmd)。
///     单次最多 30 条, 通常更贴网页端口味。
///
/// ★ 2026-10-03 曾因 App 端接口对第三方客户端不提供个性化而删除该选择;
///   现在按用户要求恢复, 默认仍为 Web, 并在设置页如实说明差异。
/// </summary>
public enum RecommendSource
{
    App = 0,
    Web = 1
}

/// <summary>URL 工具(纯函数, 不依赖 WPF)</summary>
public static class UrlUtil
{
    /// <summary>把 bilibili 返回的图片地址规范为 https 绝对地址</summary>
    public static string Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (url.StartsWith("//")) return "https:" + url;
        if (url.StartsWith("http://")) return "https://" + url[7..];
        return url;
    }
}
