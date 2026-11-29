using System;
using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// 封面内存窗口的**纯计算**部分(不依赖任何 WPF 类型, 可单测)。
///
/// ★★★ 2026-11-07 第五次重做: 加了"**常驻张数上限**"(<see cref="ResidentScreens"/>)。
///
///   为什么必须加(用户报"首页一直往下滑刷新, 内存不断涨, 不回落"):
///     上一版为了彻底消灭"滚回来封面不加载", 把**滚动时的释放**整个拿掉了 ——
///     只有"离开屏幕"(切页/切 tab)才放。于是**无限滚动的首页**上,
///     滚过多少张就常驻多少张封面(每张 480x270x4 ≈ 0.5MB), 永远不回落。
///     这不是"漏了回收", 而是那一版的**设计后果**: 只要不离开页面, 就没有任何释放时机。
///
///   为什么这次敢在滚动时释放了 —— 判据换了, 不再依赖"哪张在视口内":
///     前三版都是**按坐标**判"离屏"再释放。那个判断会受布局时序影响(坐标缓存过期 /
///     `TransformToAncestor` 滞后于 `VerticalOffset` / 滚到底时 `ScrollableHeight` 被夹住),
///     一旦把"用户马上要看到的那张"判成离屏, 就是**不可逆**的永久灰 ——
///     因为当时没有"一定会把它补回来"的机制。
///     现在改为**按"多久没被看到"释放**(见 CardWallPanel 的 LastSeenTick):
///       · 每轮扫描给"补图区间内"的卡片打一次时间戳;
///       · 常驻张数超过上限时, 只放**时间戳最旧**的那些 —— 它们必然是最早被滚过去的;
///       · 视口内的卡片每轮都被打戳, **永远不可能是最旧的**, 结构上不可能被误放。
///     而且现在"回到屏幕"是**无条件补图**(force), 即使判错也只是多解码一次。
///
///   这也正好对应用户明确表达的优先级:"单页内存不能超过某个值"比"绝不出现灰块"更重要。
/// </summary>
public static class CoverWindow
{
    /// <summary>
    /// 是否启用整套封面内存管理。
    ///
    /// ★ 设环境变量 `BILIDESK_DISABLE_COVER_WINDOW=1` 可一键关闭: 关闭后封面全部常驻
    ///   (与 2026-11-07 之前一致) —— 代价是内存不回落, 但绝对不会出现"封面不加载"。
    ///   留这个开关是为了在观感出问题时能在不改代码的情况下立刻回到最稳的状态。
    /// </summary>
    public static bool Enabled { get; } =
        Environment.GetEnvironmentVariable("BILIDESK_DISABLE_COVER_WINDOW") != "1";

    /// <summary>
    /// 补图余量(屏): 视口**上方**多准备这么多屏的封面。
    ///
    /// ★ 为什么要有余量: 用户往回滚时, 上一行卡片可能在**滚动停止之前**就已经进入视野。
    ///   只补"当前严格可见"的话, 快速回滚会看到一片占位色。留半屏 ≈ 一两行卡片。
    /// </summary>
    public const double PrefetchScreens = 0.5;

    /// <summary>
    /// 补图余量(屏): 视口**下方**多准备这么多屏的封面。
    ///
    /// ★★ 2026-11-14 从与上方共用 0.5 改成独立的 1.5(用户报"往下滑到未加载内容顿 1 秒,
    ///   滑已加载的不顿"; 滑回已缓存区域明显好转 ⇒ 大头是封面**下载**等待):
    ///   下滑是主方向, 而"加载更多"的预取阈值已放大到 ~1.2 屏(见 HomePage.AutoLoadThresholdFor),
    ///   新一页卡片会提前一屏多出现在列表尾部 —— 下方补图带必须罩得住它们,
    ///   让下载与用户继续滚动的时间重叠, 滚到眼前时封面已就位(或至少已在途)。
    ///   上方保持 0.5: 回滚方向的图多半刚被淘汰、还在 MemCache/磁盘缓存里, 恢复很快。
    /// ★ 内存上界不受影响: 预取只决定"发起加载", 常驻仍由 <see cref="ResidentScreens"/> 淘汰兜住。
    /// </summary>
    public const double PrefetchScreensBelow = 1.5;

    /// <summary>
    /// 常驻封面的上限, 以"当前视口能放几张卡"为单位。
    ///
    /// ★ 为什么是"视口张数的倍数"而不是固定数字: 窗口大小/列数不同, 一屏的张数差很多
    ///   (小窗口 12 张、大屏 40 张)。按倍数算, 上限自动跟着视口走, 不用调参。
    ///
    /// ★ 为什么是 3.5(2026-11-14 从 2.5 回调): 下方补图带扩到 1.5 屏后(见
    ///   <see cref="PrefetchScreensBelow"/>), 补图区间 = 1 + 0.5 + 1.5 = 3 屏。
    ///   上限必须**严格大于**补图区间(留半屏余量), 否则"刚预取 → 名额不够 → 立刻被放 →
    ///   下一轮又取"抖动(下方带外还有"1 秒内看到过不释放"的宽限兜着, 见 ReleaseStalestCovers)。
    ///   多出的 0.5 屏 ≈ 每面墙 4~8MB, 换"下滑到眼前即有图", 值得。
    ///   内存上界仍然成立: 常驻 ≈ 3.5 屏 × 每张 0.33~0.5MB, 与"滚过多少张"无关。
    /// </summary>
    public const double ResidentScreens = 3.5;

    /// <summary>
    /// 当前允许常驻的封面张数。视口还没量出来(<paramref name="visibleCount"/> ≤ 0)时返回 0,
    /// 调用方应当**跳过释放**(没有视口就没有"上限"可言, 更不能一次放光)。
    /// </summary>
    public static int ResidentCap(int visibleCount)
        => visibleCount <= 0 ? 0 : (int)Math.Ceiling(visibleCount * ResidentScreens);

    /// <summary>补图区间: 与视口有交集、或落在上方 <see cref="PrefetchScreens"/> /
    /// 下方 <see cref="PrefetchScreensBelow"/> 屏之内(上下不对称, 下滑是主方向)。</summary>
    public readonly record struct Bands(double Top, double Bottom);

    /// <summary>
    /// 按视口高度算出补图区间。
    /// <paramref name="viewport"/> 非法(0/NaN/负)时返回 <c>null</c> —— 调用方应当直接跳过,
    /// 不要拿 0 去算(那会把区间塌成一条线, 什么都补不到)。
    /// </summary>
    public static Bands? For(double viewport)
    {
        if (double.IsNaN(viewport) || double.IsInfinity(viewport) || viewport <= 0) return null;

        return new Bands(
            Top: -viewport * PrefetchScreens,
            Bottom: viewport * (1 + PrefetchScreensBelow));
    }

    /// <summary>
    /// 这张卡是否应当补图: 它的纵向区间与补图区间有交集。
    ///
    /// ★ 边界用 <c>&gt;=</c> / <c>&lt;=</c>(含等号): 正好贴着区间边沿的卡片算"要补",
    ///   宁可多贴一张, 也不要让视口边缘出现半张灰卡。
    /// </summary>
    public static bool ShouldRestore(double cardTop, double cardBottom, in Bands bands)
        => cardBottom >= bands.Top && cardTop <= bands.Bottom;

    /// <summary>这张卡是否在**严格视口内**(0 ~ viewport)—— 用于"还有空封面就再扫一轮"的收尾判断。</summary>
    public static bool InViewport(double cardTop, double cardBottom, double viewport)
        => !double.IsNaN(viewport) && viewport > 0
           && cardBottom > 0 && cardTop < viewport;

    /// <summary>
    /// 在**单调**的卡片纵向坐标里, 二分出"可能与补图带 [<paramref name="bandTop"/>, <paramref name="bandBottom"/>]
    /// 相交"的下标闭区间 <c>[First, Last]</c>（空区间时 <c>Last &lt; First</c>）。
    ///
    /// ★ 返回的是一个**保底候选区间（可能略大）**, 不是精确交集: 调用方(CardWallPanel)会在循环里
    ///   再用 <see cref="ShouldRestore"/> 按每个孩子的真实顶/底边精确过滤。这样只要求
    ///   `tops` 单调, **不要求 `bottoms` 单调** —— 同一行里标题换行会让卡片高度不同,
    ///   `bottoms` 行内可能不是严格递增, 不能拿它做二分。
    ///
    /// ★ 为什么需要（2026-11-29 卡片墙滚动帧率）:
    ///   <see cref="CardWallPanel"/> 的封面扫描原来每拍 `for 0..Count` 遍历**整墙**孩子 ——
    ///   墙长到几百上千张后, 每 150ms 一次的滚动扫描变成 O(N) 的 UI 线程开销, 就是"滚动中
    ///   周期性顿一下"。`_arrangeY`(顶边) 是排列时亲手记下的、行主序单调递增的坐标;
    ///   二分定位后每拍只需 O(logN + 候选张数)。
    ///
    /// ★ 起始下标放宽 <paramref name="cardHeightBound"/>: 顶边在 bandTop 之上的卡片, 只要
    ///   "顶边 + 最大卡高 ≥ bandTop"就可能仍伸进带里, 所以从 `bandTop - cardHeightBound` 起找。
    ///   传 0 表示未知, 这里扫一遍求最大卡高兜底(仅测试/异常路径会用)。
    /// </summary>
    public static (int First, int Last) IndexRange(
        IReadOnlyList<double> tops, IReadOnlyList<double> bottoms,
        double bandTop, double bandBottom, double cardHeightBound = 0)
    {
        var n = Math.Min(tops.Count, bottoms.Count);
        if (n == 0 || double.IsNaN(bandTop) || double.IsNaN(bandBottom) || bandBottom < bandTop)
            return (0, -1);

        if (!(cardHeightBound > 0))
        {
            // 兜底: 自己量一次最大卡高。正常路径由调用方传入(它在 Arrange 里已经知道),
            // 这里只在测试/异常宿主走, 不影响滚动热路径。
            for (var i = 0; i < n; i++)
            {
                var h = bottoms[i] - tops[i];
                if (h > cardHeightBound) cardHeightBound = h;
            }
            if (!(cardHeightBound > 0)) cardHeightBound = 0;
        }

        // start = 第一个"顶边 ≥ bandTop − 最大卡高"的下标(再往前的不可能有交集)。
        var lowerTop = bandTop - cardHeightBound;
        int lo = 0, hi = n;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (tops[mid] >= lowerTop) hi = mid;
            else lo = mid + 1;
        }
        var first = lo;

        // last = 最后一个"顶边 ≤ bandBottom"的下标。
        lo = 0;
        hi = n;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (tops[mid] <= bandBottom) lo = mid + 1;
            else hi = mid;
        }
        var last = lo - 1;

        if (first >= n || last < first) return (first, first - 1);
        return (first, last);
    }
}
