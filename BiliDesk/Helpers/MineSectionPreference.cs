namespace BiliDesk.Helpers;

/// <summary>
/// 「我的」页下方默认展示的内容(issue #206 第 2 条)。
///
/// 「我的」上方的标题与资料卡(头像/硬币经验/统计/快捷入口)保持不变,
/// 本设置只决定下方原「我的收藏」内容区默认换成哪一块:
///   · folders   = 我的收藏夹卡片墙(默认, 与加设置项之前完全一致)
///   · history   = 观看记录(内嵌 HistoryPage 模式)
///   · watchlater= 稍后再看(内嵌 WatchLaterPage 模式)
///
/// 配置里存字符串 id: 老配置缺字段 / 手改成未知值时由 <see cref="Normalize"/> 落回 <see cref="DefaultId"/>。
/// </summary>
public static class MineSectionPreference
{
    public const string FoldersId = "folders";
    public const string HistoryId = "history";
    public const string WatchLaterId = "watchlater";
    public const string DefaultId = FoldersId;

    public sealed record Choice(string Id, string Label);

    /// <summary>全部可选项, 顺序即设置页下拉框顺序。</summary>
    public static readonly Choice[] All =
    {
        new(FoldersId, "我的收藏（默认）"),
        new(HistoryId, "观看记录"),
        new(WatchLaterId, "稍后再看"),
    };

    public static string Normalize(string? id)
    {
        // 兼容短暂使用过的 "overview" id: 同样指默认的收藏夹内容区
        if (string.Equals(id, "overview", StringComparison.OrdinalIgnoreCase)) return FoldersId;
        return All.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))?.Id
               ?? DefaultId;
    }

    public static string LabelOf(string? id)
        => All.First(c => c.Id == Normalize(id)).Label;

    public static string IdOfLabel(string? label)
        => All.FirstOrDefault(c => c.Label == label)?.Id ?? DefaultId;
}
