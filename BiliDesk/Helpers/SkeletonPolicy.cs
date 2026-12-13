using System;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 骨架屏的**纯逻辑**策略(无任何 WPF 类型, 因此可被单测工程直接覆盖)。
///
/// ★ 为什么把这些常量与判据抽出来:
///   "什么时候该显示骨架 / 该建几个占位块 / 要不要播动效"这三件事全都是**可以调错的策略**,
///   而它们一旦写在 code-behind 里就只能靠真机探针回归。抽成纯函数后:
///     · 时序判据(短于 120ms 不显形)有单测钉着;
///     · 占位数量上下限有单测钉着;
///     · 动效三档的组合有单测钉着。
///   剩下的(真实布局、帧间隔)才交给真机探针。
/// </summary>
public static class SkeletonPolicy
{
    /// <summary>
    /// 占位块数量的**上限**。
    /// ★ 为什么必须封顶: 卡片墙是零虚拟化的(见 CardWallPanel 的说明), 每个占位卡都是一个
    ///   真实的可视元素。屏幕再大也只可能看到这么多; 建多了纯属浪费布局时间,
    ///   而且会让"骨架 → 内容"那一下要销毁的容器更多。
    /// </summary>
    public const int MaxPlaceholders = 24;

    /// <summary>
    /// 占位块数量的**下限**。
    /// ★ 首帧 ActualHeight 还是 0(布局没跑完)时, 按 0 算会得到 0 个占位块 ——
    ///   骨架层是空的, 用户看到的就是"什么都没有", 比转圈更糟。至少铺这几块。
    /// </summary>
    public const int MinPlaceholders = 3;

    /// <summary>
    /// 显形延迟(毫秒)。加载快于它时骨架**根本不出现**。
    /// ★ 这是"不闪"的唯一保证: 本地缓存命中/局域网快的场景加载常在 60~100ms 内完成,
    ///   不延迟的话每次切 tab 都会闪一下灰块, 比没有骨架还难看。
    /// </summary>
    public const int RevealDelayMs = 120;

    /// <summary>淡出时长(毫秒)。与真实卡片的 160ms 入场淡入错开, 避免两层动画叠在同一拍。</summary>
    public const int FadeOutMs = 120;

    /// <summary>Pulse 动画的最低不透明度。</summary>
    public const double PulseMinOpacity = 0.45;

    /// <summary>Pulse 动画的最高不透明度。</summary>
    public const double PulseMaxOpacity = 0.95;

    /// <summary>Pulse 一个来回的时长(毫秒)。</summary>
    public const int PulsePeriodMs = 900;

    /// <summary>占位卡高度推算不出来时的兜底值(DIP)。取视频卡在默认槽宽下的整卡高。</summary>
    public const double FallbackItemHeight = 200;

    /// <summary>
    /// 该不该播占位动效。
    /// </summary>
    /// <param name="mode">设置页选定的档位。</param>
    /// <param name="systemAnimations">系统「动画效果」是否开启(<c>SystemParameters.ClientAreaAnimation</c>)。</param>
    public static bool ShouldAnimate(SkeletonMotionMode mode, bool systemAnimations) => mode switch
    {
        SkeletonMotionMode.Never => false,
        SkeletonMotionMode.Always => true,
        // FollowSystem(以及任何未知值): 交给系统。未知值按"跟随系统"处理而不是按 Never ——
        // 配置文件被手改坏时, 宁可多播一个动效, 也不要让整个骨架屏变成一块死灰。
        _ => systemAnimations,
    };

    /// <summary>
    /// 该不该显示骨架。
    ///
    /// ★ 判据是「正在加载 **且** 一条内容都没有」。第二项不能省:
    ///   刷新/切收藏夹/换分区时列表里往往还留着上一批内容, 那时该看的是旧内容 + 底部加载提示,
    ///   而不是把旧内容整块遮成灰 —— 遮了还会让滚动位置失锚。
    /// </summary>
    public static bool ShouldShow(bool isLoading, int itemCount) => isLoading && itemCount <= 0;

    /// <summary>
    /// 该不该用骨架/遮罩**盖住整页**(而不是只盖住内容区)。
    ///
    /// ★★★ 2026-12-14 用户报"动态页选 UP 主时画面突然空白一下再刷新":
    ///   `ShouldShow` 只说"在加载且列表空", 但**切选择**时列表是被我们自己清空的
    ///   (见 FollowViewModel.LoadSelectionAsync 的 reset 分支: 不清就会留着上一个 UP 的内容)。
    ///   两者叠在一起, 每次点 UP 主都等于"整页判定为空" ⇒ 左栏 + 右栏整块 Collapsed,
    ///   接口回来再整块重画 —— 用户看到的就是空白闪一下。
    /// ★ 所以要再区分一次"这是不是首屏": 只有**一次都还没加载完**时, 空列表才代表
    ///   "页面还没初始化, 没有旧内容可留", 整页遮住才是对的; 之后所有的空列表都只是
    ///   "正在换内容", 该由内容区的局部骨架表达, 页面框架不许消失。
    /// </summary>
    /// <param name="isLoading">是否正在加载。</param>
    /// <param name="hasLoadedOnce">本次会话里是否已经成功加载过一轮内容(首屏是否已跑完)。</param>
    /// <param name="itemCount">当前排版实际使用的数据源条数。</param>
    public static bool ShouldCoverPage(bool isLoading, bool hasLoadedOnce, int itemCount)
        => ShouldShow(isLoading, itemCount) && !hasLoadedOnce;

    /// <summary>
    /// 算出该建几个占位块: 铺满一屏即可(多出来的看不见, 只是白花布局时间)。
    /// </summary>
    /// <param name="columns">卡片墙当前列数(<see cref="CardWall.ColumnsForWidth"/> 的结果)。</param>
    /// <param name="viewportHeight">可见区高度(滚动区视口高, 不是内容高)。</param>
    /// <param name="itemHeight">单个占位卡的高度(含外边距)。&lt;= 0 时用 <see cref="FallbackItemHeight"/>。</param>
    /// <param name="max">上限(默认 <see cref="MaxPlaceholders"/>, 测试可传更小的值)。</param>
    public static int PlaceholderCount(int columns, double viewportHeight, double itemHeight, int max = MaxPlaceholders)
    {
        // 上限至少不能低于下限, 否则下面的 clamp 会算出比下限还小的值
        var cap = Math.Max(MinPlaceholders, max);
        var cols = Math.Max(1, columns);
        var h = itemHeight > 0 && !double.IsNaN(itemHeight) && !double.IsInfinity(itemHeight)
            ? itemHeight
            : FallbackItemHeight;

        // 视口高度拿不到(首帧/离屏探针)时按 1 行算, 再由 MinPlaceholders 兜底
        var rows = viewportHeight > 0 && !double.IsNaN(viewportHeight) && !double.IsInfinity(viewportHeight)
            ? Math.Max(1, (int)Math.Ceiling(viewportHeight / h))
            : 1;

        var total = cols * rows;
        return Math.Clamp(total, MinPlaceholders, cap);
    }

    /// <summary>
    /// 第 <paramref name="index"/> 条"正文行"占位块的宽度系数(0.55~0.95)。
    ///
    /// ★ 为什么不等宽: 一排等长的灰条看起来像表格而不是段落。真实正文每行长短不一,
    ///   用一组固定循环的系数就足以骗过眼睛, 又不需要随机数(随机数会让同一份内容
    ///   每次重建时跳宽度, 看着像在抖)。
    /// ★ 系数表是**手挑**的循环(7 个一循环): 相邻两值一定不同, 否则会连成一条长横线。
    /// </summary>
    private static readonly double[] LineWidthSteps = { 0.95, 0.80, 0.90, 0.85, 0.75, 0.90, 0.80 };

    /// <inheritdoc cref="LineWidthSteps"/>
    public static double LineWidthFactor(int index)
    {
        if (index < 0) index = 0;
        return LineWidthSteps[index % LineWidthSteps.Length];
    }
}
