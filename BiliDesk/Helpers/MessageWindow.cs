using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 私信页"内容窗口"的纯计算部分(不依赖 WPF, 可单测)。
///
/// ★ 为什么要有它(2026-12-12 渲染压力优化):
///   私信列表是**非虚拟化**的 ItemsControl(Views/Pages/MessagesPage.xaml), 外层还套着 StackPanel,
///   所以**每个消息容器都一直活着**。而每条消息的正文是 MessageText(继承 RichTextBox),
///   自带文本引擎 + FlowDocument + 全文排版 —— 长会话(几百条)时就是几百个富文本引擎同时常驻,
///   内存与布局成本都随会话长度线性上涨。
///
/// ★ 做法与评论区**完全同构**(见 Helpers/CommentWindow.cs 与 PlayerWindow.Comments.cs):
///   · 离视口足够远的消息: 换空模板 => 销毁整棵气泡视觉树(RichTextBox/FlowDocument/头像/图片),
///     只保留容器与**冻结的高度**;
///   · 回到视口附近: 换回原模板重建。
///   ★ 冻结高度是关键: 私信页的前插锚点补偿(OnLoadOlderClick 里用 ExtentHeight 增量补偿
///     VerticalOffset)依赖"元素高度不变", 高度一变补偿量就失真, 用户会看到消息跳位。
///
/// ★ 区间口径与评论区刻意**不同**: 私信气泡比评论高得多(带头像/昵称/时间/图片),
///   同样"几屏"能装下的消息条数少得多 => 私信用**更小的屏数阈值**,
///   让常驻的富文本引擎数量远小于评论区。
/// </summary>
public static class MessageWindow
{
    /// <summary>视口外预取多少屏(上下各一份)。</summary>
    public const double PrefetchScreens = 0.5;

    /// <summary>沿滚动方向的预取屏数(向前多留一点, 免得"进视野才重建"那一帧顿挫)。</summary>
    public const double PrefetchAheadScreens = 0.75;

    /// <summary>逆滚动方向的预取屏数。</summary>
    public const double PrefetchBehindScreens = 0.25;

    /// <summary>离视口多少屏以外才释放。必须明显大于预取区间, 否则会"刚补上又被放掉"。</summary>
    public const double ReleaseScreens = 1.0;

    /// <summary>同步恢复的余量(屏): 视口边缘那条气泡也要提前恢复, 免得半条空白。</summary>
    public const double VisibleMarginScreens = 0.15;

    /// <summary>
    /// 每轮后台预取的**时间预算**(毫秒)。
    /// ★ 一条私信气泡 = 1 个 RichTextBox 的实例化与排版(评论区同类卡片实测 5~15ms),
    ///   一次重建几十条就是几百毫秒 => 必须按耗时切片, 剩余的排到下一帧。
    /// </summary>
    public const double PrefetchBudgetMs = 6.0;

    /// <summary>每轮后台预取最多重建多少条(时间预算之外的硬上限)。</summary>
    public const int PrefetchBurst = 4;

    /// <summary>
    /// 一条气泡的**最小高度**(像素)。
    /// ★ 用途: 气泡的真实高度要等排版完才知道; 排版前用它估一个下界,
    ///   免得"高度还没量出来"的条目被判成"贴视口边缘 => 必须保留"而永久常驻。
    /// </summary>
    public const double MinEstimatedHeight = 48;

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

    /// <summary>同步恢复带的上边界(视口坐标)。</summary>
    public static double RestoreNowTop(double viewport) => -viewport * VisibleMarginScreens;

    /// <summary>同步恢复带的下边界(视口坐标)。</summary>
    public static double RestoreNowBottom(double viewport) => viewport * (1 + VisibleMarginScreens);

    /// <summary>后台预取带的上边界(视口坐标)。</summary>
    public static double PrefetchTop(double viewport) => -viewport * PrefetchScreens;

    /// <summary>后台预取带的下边界(视口坐标)。</summary>
    public static double PrefetchBottom(double viewport) => viewport * (1 + PrefetchScreens);

    /// <summary>
    /// 按滚动方向偏置的预取带上边界(视口坐标)。
    /// direction: +1 = 向下滚, -1 = 向上滚, 0 = 方向未知(对称)。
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

    /// <summary>
    /// 前插消息后的**滚动锚点补偿量**。
    /// </summary>
    /// <param name="beforeOffset">插入前的垂直偏移。</param>
    /// <param name="beforeExtent">插入前的内容总高。</param>
    /// <param name="afterExtent">插入后的内容总高。</param>
    /// <returns>补偿后的垂直偏移; 负增量(内容变矮)时返回原偏移。</returns>
    /// <remarks>
    /// ★ 这条公式就是私信页**现役**的补偿方式(见 MessagesPage.OnLoadOlderClick):
    ///   插入的是**上方**内容, 视口要往下补上新增的高度, 否则用户被"顶上去"。
    /// ★ 抽成纯函数是为了能单测"降级/恢复不改变这个补偿量"这条性质 ——
    ///   离屏降级冻结了元素高度, 所以 ExtentHeight 增量只反映真正插入的内容。
    /// </remarks>
    public static double AnchorCompensation(double beforeOffset, double beforeExtent, double afterExtent)
    {
        var delta = afterExtent - beforeExtent;
        if (delta <= 0) return beforeOffset;
        return beforeOffset + delta;
    }

    /// <summary>
    /// 降级(离屏释放)后元素**必须**保持的高度 —— 冻结高度, 使 ExtentHeight 不因降级而变。
    /// </summary>
    /// <param name="actualHeight">释放前的真实高度(<=0 表示还没排版, 不能冻结)。</param>
    /// <returns>应冻结的高度; 拿不到真实高度时返回 -1 表示"不要冻结"。</returns>
    public static double FrozenHeight(double actualHeight)
        => actualHeight > 0 ? actualHeight : -1;

    /// <summary>
    /// 预估一条气泡的高度(排版前用)。
    /// ★ 气泡高度会随正文行数变化, 这里只给一个**下界**, 用于"贴视口边缘"的保守判定。
    /// </summary>
    public static double EstimateHeight(double actualHeight)
        => actualHeight > 0 ? actualHeight : MinEstimatedHeight;
}