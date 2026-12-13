using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 骨架屏策略(2026-12-13)的纯逻辑测试。
///
/// 背景: 骨架屏有三件事是**可以调错的策略**, 而它们写进 code-behind 就只能靠真机探针回归 ——
/// 「多快算快」「铺几块」「要不要播动效」各自都有一个很容易搞反的边界:
///   · 显形延迟调成 0 会让每次切 tab 都闪一下灰块;
///   · 占位块下限漏掉会在首帧(ActualHeight=0)铺出 0 块, 比转圈更糟;
///   · 动效档位把"跟随系统"当成"永远开"会无视用户的减少动效设置。
/// 所以这三组判据抽在 <see cref="SkeletonPolicy"/> 里, 由这里钉住。
/// </summary>
public class SkeletonPolicyTests
{
    // ------------------------------------------------------------ 动效档位

    [Theory]
    [InlineData(true, true)]    // 系统开 → 播
    [InlineData(false, false)]  // 系统关 → 不播
    public void 跟随系统时完全看系统开关(bool systemAnimations, bool expected)
        => Assert.Equal(expected, SkeletonPolicy.ShouldAnimate(SkeletonMotionMode.FollowSystem, systemAnimations));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 强制开启时无视系统开关(bool systemAnimations)
        => Assert.True(SkeletonPolicy.ShouldAnimate(SkeletonMotionMode.Always, systemAnimations));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 强制关闭时无视系统开关(bool systemAnimations)
        => Assert.False(SkeletonPolicy.ShouldAnimate(SkeletonMotionMode.Never, systemAnimations));

    [Fact]
    public void 未知档位按跟随系统处理而不是永远关()
    {
        // ★ 配置文件被手改坏(写成 99)时, 宁可多播一个动效, 也不要让整个骨架屏变成一块死灰。
        var unknown = (SkeletonMotionMode)99;
        Assert.Equal(SkeletonPolicy.ShouldAnimate(SkeletonMotionMode.FollowSystem, true),
                     SkeletonPolicy.ShouldAnimate(unknown, true));
        Assert.Equal(SkeletonPolicy.ShouldAnimate(SkeletonMotionMode.FollowSystem, false),
                     SkeletonPolicy.ShouldAnimate(unknown, false));
    }

    // ------------------------------------------------------------ 显隐判据

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 5, false)]
    [InlineData(true, 0, true)]    // 唯一的 true
    [InlineData(true, 5, false)]   // 刷新时旧内容还在 → 不遮
    public void 只有加载中且一条内容都没有时才显示(bool loading, int count, bool expected)
        => Assert.Equal(expected, SkeletonPolicy.ShouldShow(loading, count));

    [Fact]
    public void 负数条数也按空处理()
    {
        // ★ 判据是 <= 0 而不是 == 0: 集合长度理论上不会为负, 但"已加载条数"这种计数器
        //   在并发/回滚路径上是有可能被减过头的; 那时显示骨架远好过显示一片白。
        Assert.True(SkeletonPolicy.ShouldShow(true, -1));
    }

    // ------------------------------------------------------------ 整页遮罩的"首屏"判据

    [Theory]
    [InlineData(true, false, 0, true)]     // 首屏: 加载中 + 空 ⇒ 整页遮住(原来的行为)
    [InlineData(true, false, 7, false)]    // 首屏但已有内容 ⇒ 不遮
    [InlineData(false, false, 0, false)]   // 没在加载 ⇒ 不遮
    [InlineData(true, true, 0, false)]     // ★ 已加载过 + 加载中 + 空 ⇒ **不遮**(本 bug 的钉子)
    [InlineData(true, true, 7, false)]     // 已加载过 + 有内容 ⇒ 不遮
    [InlineData(false, true, 0, false)]    // 已加载过 + 没在加载 ⇒ 不遮
    public void 只有首屏的空列表才允许盖住整页(bool loading, bool loadedOnce, int count, bool expected)
        => Assert.Equal(expected, SkeletonPolicy.ShouldCoverPage(loading, loadedOnce, count));

    [Fact]
    public void 切选择时的空列表不会被当成整页空白()
    {
        // ★★★ 2026-12-14 用户报"动态页选 UP 主时画面突然空白一下再刷新":
        //   reset 分支会先清空集合再发请求, 于是每次点 UP 主都满足"Loading 且内容为 0"。
        //   旧判据(ShouldShow)在这里返回 true ⇒ 主体整块 Collapsed + 整页骨架铺满。
        //   加上"首屏"这一项之后, 同样的输入必须返回 false —— 改回旧写法这条会立刻红。
        Assert.True(SkeletonPolicy.ShouldShow(true, 0));                  // 只看条数确实"像首屏"
        Assert.False(SkeletonPolicy.ShouldCoverPage(true, true, 0));      // 但已经加载过 ⇒ 不整页遮
        Assert.True(SkeletonPolicy.ShouldCoverPage(true, false, 0));      // 真首屏 ⇒ 仍然遮
    }

    // ------------------------------------------------------------ 占位块数量

    [Theory]
    [InlineData(1, 300, 200)]
    [InlineData(3, 1080, 200)]
    [InlineData(5, 1080, 200)]
    [InlineData(12, 2000, 200)]
    [InlineData(1, 0, 200)]      // 首帧拿不到视口高
    [InlineData(5, 0, 200)]
    public void 占位块数量恒落在上下限之间(int columns, double viewport, double itemHeight)
    {
        var n = SkeletonPolicy.PlaceholderCount(columns, viewport, itemHeight);
        Assert.InRange(n, SkeletonPolicy.MinPlaceholders, SkeletonPolicy.MaxPlaceholders);
    }

    [Fact]
    public void 铺满一屏就够不会无限增长()
    {
        // 5 列 × 200 高 × 1080 视口 = 30 块, 必须被 MaxPlaceholders 截到 24
        Assert.Equal(SkeletonPolicy.MaxPlaceholders,
                     SkeletonPolicy.PlaceholderCount(5, 1080, 200));
    }

    [Fact]
    public void 视口高度为零时仍给下限而不是零块()
    {
        // ★ 这是最要紧的一条: 首帧 ActualHeight 还是 0, 按 0 算会得到 0 块,
        //   骨架层是空的 —— 用户看到"什么都没有", 比原来的转圈更糟。
        Assert.Equal(SkeletonPolicy.MinPlaceholders, SkeletonPolicy.PlaceholderCount(1, 0, 200));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void 坏的高度值不抛异常且退回兜底值(double itemHeight)
    {
        var n = SkeletonPolicy.PlaceholderCount(3, 600, itemHeight);
        Assert.InRange(n, SkeletonPolicy.MinPlaceholders, SkeletonPolicy.MaxPlaceholders);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void 坏的高度值按兜底高度算出的结果与显式传入兜底值一致(double itemHeight)
    {
        // 证明"坏值 → FallbackItemHeight"这条路真的走了, 而不是悄悄按 1 行算
        Assert.Equal(
            SkeletonPolicy.PlaceholderCount(2, 600, SkeletonPolicy.FallbackItemHeight),
            SkeletonPolicy.PlaceholderCount(2, 600, itemHeight));
    }

    [Fact]
    public void 列数为零或负数时按一列算()
    {
        Assert.Equal(SkeletonPolicy.PlaceholderCount(1, 600, 200),
                     SkeletonPolicy.PlaceholderCount(0, 600, 200));
        Assert.Equal(SkeletonPolicy.PlaceholderCount(1, 600, 200),
                     SkeletonPolicy.PlaceholderCount(-5, 600, 200));
    }

    [Fact]
    public void 上限小于下限时仍返回下限()
    {
        // 测试可以传更小的 max; 但传得比下限还小时不能让 clamp 算出比下限更小的值
        Assert.Equal(SkeletonPolicy.MinPlaceholders, SkeletonPolicy.PlaceholderCount(1, 100, 200, max: 1));
    }

    // ------------------------------------------------------------ 正文行宽度

    [Fact]
    public void 行宽系数是确定的()
    {
        // ★ 必须确定: 用随机数的话每次重建骨架宽度都会跳, 看着像在抖。
        Assert.Equal(SkeletonPolicy.LineWidthFactor(3), SkeletonPolicy.LineWidthFactor(3));
        Assert.Equal(SkeletonPolicy.LineWidthFactor(0), SkeletonPolicy.LineWidthFactor(7));
    }

    [Fact]
    public void 行宽系数落在合理区间()
    {
        for (var i = 0; i < 20; i++)
            Assert.InRange(SkeletonPolicy.LineWidthFactor(i), 0.5, 1.0);
    }

    [Fact]
    public void 相邻两行不会等宽()
    {
        // ★ 等宽会连成一条长横线, 看起来像表格而不是段落。
        for (var i = 0; i < 20; i++)
            Assert.NotEqual(SkeletonPolicy.LineWidthFactor(i), SkeletonPolicy.LineWidthFactor(i + 1));
    }

    [Fact]
    public void 负索引归零()
        => Assert.Equal(SkeletonPolicy.LineWidthFactor(0), SkeletonPolicy.LineWidthFactor(-1));

    // ------------------------------------------------------------ 常量自身的约束

    [Fact]
    public void 关键常量落在可用的范围里()
    {
        // 延迟必须够长才遮得住"本地缓存秒开"那种闪烁, 又不能长到让人以为没反应
        Assert.InRange(SkeletonPolicy.RevealDelayMs, 60, 400);
        // 淡出要短于延迟, 否则收起比显形还慢
        Assert.InRange(SkeletonPolicy.FadeOutMs, 60, SkeletonPolicy.RevealDelayMs);
        // 呼吸的两个端点必须一低一高, 且都留有余量(到 0 会像"消失", 到 1 就没有呼吸感)
        Assert.True(SkeletonPolicy.PulseMinOpacity < SkeletonPolicy.PulseMaxOpacity);
        Assert.InRange(SkeletonPolicy.PulseMinOpacity, 0.2, 0.9);
        Assert.InRange(SkeletonPolicy.PulseMaxOpacity, 0.5, 1.0);
        Assert.True(SkeletonPolicy.MinPlaceholders <= SkeletonPolicy.MaxPlaceholders);
        Assert.True(SkeletonPolicy.FallbackItemHeight > 0);
    }
}
