using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 评论区"内容窗口"的纯计算部分(不依赖 WPF, 可单测)。
///
/// 策略:
///   · 视口内(±一小截余量)同步恢复 —— 拖到哪一帧, 那一屏就得有内容;
///   · 视口外只预取 ±<see cref="PrefetchScreens"/> 屏, 且每轮限量;
///   · 超过 ±<see cref="ReleaseScreens"/> 屏才释放, 常驻窗口约 5 屏。
/// 这样避免一次重建几十条离屏评论、向上滚动时可见卡片仍是空模板、常驻内容过多导致内存偏高。
/// </summary>
public static class CommentWindow
{
    /// <summary>视口外预取多少屏(上下各一份; 有滚动方向时按方向偏置, 见下方 Directional*)。</summary>
    public const double PrefetchScreens = 0.75;

    /// <summary>
    /// 沿滚动方向的预取屏数。
    /// 要偏置: 对称预取时, 前进方向只有 0.75 屏缓冲, 快速滚动经常"跑赢预取",
    /// 卡片进视野才被同步重建, 那一帧就是可感知的顿挫。把缓冲加到前进方向,
    /// 后方只留少量(回滚一点不至于立刻重建), 总量不变、内存窗口不变。
    /// </summary>
    public const double PrefetchAheadScreens = 1.25;

    /// <summary>逆滚动方向的预取屏数(与 PrefetchAheadScreens 配对, 总和 = 2×PrefetchScreens)。</summary>
    public const double PrefetchBehindScreens = 0.25;

    /// <summary>离视口多少屏以外才释放。必须明显大于预取区间, 否则会"刚补上又被放掉"。</summary>
    public const double ReleaseScreens = 2.0;

    /// <summary>同步恢复的余量(屏): 滚动时视口边缘的那半条评论也要提前恢复。</summary>
    public const double VisibleMarginScreens = 0.15;

    /// <summary>
    /// 每轮后台预取的时间预算(毫秒)。
    /// 不能只按张数限量: 一张热门评论卡 = 1 条正文 + 最多 3 条楼中楼预览,
    /// 全是 RichTextBox/FlowDocument 的实例化与排版, 单张 5~15ms —— 4 张叠在一个
    /// Dispatcher 回调里就是 20~60ms 的掉帧, 滚动中有节奏地一顿一顿。
    /// 所以按耗时切片: 每重建一张检查 Stopwatch, 超预算就停、剩余的排到下一帧继续。
    /// 6ms ≈ 60Hz 一帧(16.7ms)里留给预取的份额, 不挤占布局/渲染/输入。
    /// </summary>
    public const double PrefetchBudgetMs = 6.0;

    /// <summary>每轮后台扫描最多补多少张离屏卡片(时间预算之外的硬上限, 防单张异常便宜时连建太多)。</summary>
    public const int PrefetchBurst = 4;

    /// <summary>
    /// 翻页时每次往列表里放几条(不是接口页大小), 让新评论分批出现。
    /// 取 3 而不是 6: 6 条卡片的同帧实例化在触底翻页时仍是一次可感知的尖峰,
    /// 3 条 + 分帧调度(ScheduleCommentAutoLoad)在观感上更连续。
    /// </summary>
    public const int RevealBatch = 3;

    /// <summary>
    /// 热门评论"异常少"的回退阈值: 非置顶根评论少于一页的一半(15 条)且总条数更多时,
    /// 认为 mode=3 返回不全, 改按时间重拉一页。
    ///
    /// 依据: mode=3 可能返回"置顶 + 1 条回复"而 all_count=3668(只剩两条评论可见),
    /// 所以判据必须覆盖"置顶 + 少量回复", 不能只看"只剩置顶"。
    /// </summary>
    public const int HotFallbackBelow = 15;

    /// <summary>
    /// 热门页是否明显不完整、应当按时间再拉一页做对比。
    /// <paramref name="hotRootCount"/> 只算非置顶根评论(data.replies 的条数);
    /// 用总条数兜住"这个视频本来就只有几条评论"的情况, 避免无意义地多打一次接口。
    /// </summary>
    public static bool ShouldFallbackHot(int hotRootCount, long total)
        => total > 0 && hotRootCount < Math.Min(HotFallbackBelow, (int)Math.Min(total, int.MaxValue));

    // ------------------------------------------------------------ 评论限流冷却

    /// <summary>首次命中的限流冷却时长(秒)。</summary>
    public const int RateLimitFirstSeconds = 30;

    /// <summary>冷却时长上限(秒)。B 站实测恢复窗口约 45~180 秒。</summary>
    public const int RateLimitMaxSeconds = 180;

    /// <summary>
    /// 下一次限流冷却时长: 30 → 60 → 120 → 180 秒封顶。
    /// 固定时长会在恢复窗口内连续撞墙, 每撞一次都多打一轮请求, 反而拖长限流。
    /// </summary>
    public static int NextRateLimitCooldown(int currentSeconds)
        => currentSeconds <= 0
            ? RateLimitFirstSeconds
            : Math.Min(RateLimitMaxSeconds, currentSeconds * 2);

    /// <summary>
    /// 接口错误文案是不是 B 站 -412(IP 限流)。
    /// 只认 ApiClient 归一化后的中文文案: 界面层不应该依赖裸英文 "request was banned"。
    /// </summary>
    public static bool IsRateLimitMessage(string? err)
        => !string.IsNullOrEmpty(err) &&
           (err.Contains("频繁", StringComparison.Ordinal) ||
            err.Contains("限流", StringComparison.Ordinal));

    /// <summary>这个纵向区间是否落在同步恢复带内(视口 + 一小截余量)。</summary>
    public static bool ShouldRestoreNow(double top, double bottom, double viewport)
        => viewport > 0 &&
           bottom >= -viewport * VisibleMarginScreens &&
           top <= viewport * (1 + VisibleMarginScreens);

    /// <summary>这个纵向区间是否落在后台预取带内(视口 + 预取余量)。</summary>
    public static bool ShouldPrefetch(double top, double bottom, double viewport)
        => viewport > 0 &&
           bottom >= -viewport * PrefetchScreens &&
           top <= viewport * (1 + PrefetchScreens);

    /// <summary>这个纵向区间是否已经离视口足够远, 可以释放内容。</summary>
    public static bool ShouldRelease(double top, double bottom, double viewport)
        => viewport > 0 &&
           (bottom < -viewport * ReleaseScreens ||
            top > viewport * (1 + ReleaseScreens));

    /// <summary>后台预取带的上边界(视口坐标)。</summary>
    public static double PrefetchTop(double viewport) => -viewport * PrefetchScreens;

    /// <summary>后台预取带的下边界(视口坐标)。</summary>
    public static double PrefetchBottom(double viewport) => viewport * (1 + PrefetchScreens);

    /// <summary>
    /// 按滚动方向偏置的预取带上边界(视口坐标)。
    /// <paramref name="direction"/>: +1 = 向下滚, -1 = 向上滚, 0 = 方向未知(对称)。
    /// 向下滚时上方只留 PrefetchBehindScreens, 向上滚时上方留 PrefetchAheadScreens。
    /// </summary>
    public static double DirectionalPrefetchTop(double viewport, int direction)
        => -viewport * (direction > 0 ? PrefetchBehindScreens
            : direction < 0 ? PrefetchAheadScreens
            : PrefetchScreens);

    /// <summary>按滚动方向偏置的预取带下边界(视口坐标)。语义与 DirectionalPrefetchTop 对称。</summary>
    public static double DirectionalPrefetchBottom(double viewport, int direction)
        => viewport * (1 + (direction < 0 ? PrefetchBehindScreens
            : direction > 0 ? PrefetchAheadScreens
            : PrefetchScreens));

    /// <summary>释放带的上边界(视口坐标)。</summary>
    public static double ReleaseTop(double viewport) => -viewport * ReleaseScreens;

    /// <summary>释放带的下边界(视口坐标)。</summary>
    public static double ReleaseBottom(double viewport) => viewport * (1 + ReleaseScreens);

    /// <summary>同步恢复带的上边界(视口坐标)。</summary>
    public static double RestoreNowTop(double viewport) => -viewport * VisibleMarginScreens;

    /// <summary>同步恢复带的下边界(视口坐标)。</summary>
    public static double RestoreNowBottom(double viewport) => viewport * (1 + VisibleMarginScreens);
}
