using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 视频搜索结果页的排序方式(2026-11-29, issue #74)。
///
/// 用户要求"搜索的视频能按最新发布看"。B 站搜索接口
/// (<c>/x/web-interface/wbi/search/type</c>, <c>search_type=video</c>) 原生支持
/// <c>order</c> 参数, 而且**必须走服务端**:
///   · 不传              = 综合排序(接口默认 totalrank)
///   · <c>pubdate</c>    = 最新发布
/// 只对当前这一页本地重排是不行的 —— 翻到第 2 页顺序就崩了(卡片墙零虚拟化,
/// 也没法"全量拉下来再排")。所以"最新发布"在发起搜索和后续每一页分页时都要带上 order。
///
/// ★ 为什么抽成纯函数: 与 <see cref="SpaceVideoSort"/> 同一个理由 —— order 字符串
///   写错一个字母时 B 站**不报错**, 而是静默忽略、按默认顺序返回, 表现成
///   "点了最新发布但顺序没变", 光看界面根本查不出来。映射与显隐规则都用单测钉死。
/// ★ 排序入口只给**视频**类别(<see cref="ContentKind.Video"/>): 直播间虽然也复用视频卡,
///   但走的是 live_room 接口, 没有这个 order 语义; 番剧/UP 主同理。
/// </summary>
public enum SearchVideoOrder
{
    /// <summary>综合排序(接口默认值, 不传 order)</summary>
    Comprehensive = 0,

    /// <summary>最新发布(接口 order=pubdate)</summary>
    Latest = 1,
}

/// <summary>视频搜索排序的纯逻辑(枚举映射 / 显隐规则)。见 <see cref="SearchVideoOrder"/>。</summary>
public static class SearchVideoSort
{
    /// <summary>界面上从左到右的排序项(顺序即按钮顺序)。</summary>
    public static readonly SearchVideoOrder[] All =
    {
        SearchVideoOrder.Comprehensive,
        SearchVideoOrder.Latest,
    };

    /// <summary>
    /// 发给 B 站接口的 <c>order</c> 字符串; <c>null</c> 表示不带该参数(综合排序走接口默认)。
    /// </summary>
    /// <remarks>
    /// ★ 只有 <see cref="SearchVideoOrder.Latest"/> 需要显式传 <c>pubdate</c>。综合排序**不要**
    ///   传 <c>totalrank</c>: 不传时接口用的就是默认综合序, 多传一个值反而可能被风控策略区别对待。
    /// </remarks>
    public static string? ToApiOrder(SearchVideoOrder order)
        => order == SearchVideoOrder.Latest ? "pubdate" : null;

    /// <summary>
    /// 按**搜索类别**决定要不要带 order: 只有视频类别有这个语义, 其余类别一律不带
    /// (直播间走 live_room 接口, 番剧/UP 主各有自己的接口, 乱传 order 可能被忽略或触发风控)。
    /// </summary>
    public static string? ToApiOrder(ContentKind kind, SearchVideoOrder order)
        => kind is ContentKind.Video or ContentKind.Article ? ToApiOrder(order) : null;

    /// <summary>界面上的按钮文字。</summary>
    public static string Label(SearchVideoOrder order)
        => order == SearchVideoOrder.Latest ? "最新发布" : "综合排序";

    /// <summary>把任意 int 收敛成合法排序(配置/脏值)。认不出就回落综合排序。</summary>
    public static SearchVideoOrder Normalize(int value)
        => value == (int)SearchVideoOrder.Latest ? SearchVideoOrder.Latest : SearchVideoOrder.Comprehensive;

    /// <summary>
    /// 排序入口是否显示: 只有"视频类别 + 已提交过关键词"才显示。
    /// 还没搜过时没有可排序的结果; 直播间/番剧/UP 主类别没有这个 order 语义。
    /// </summary>
    public static bool ShouldShow(ContentKind kind, string? lastKeyword)
        => kind is ContentKind.Video or ContentKind.Article && !string.IsNullOrEmpty(lastKeyword);
}
