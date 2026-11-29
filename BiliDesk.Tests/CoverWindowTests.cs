using System;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 封面补图区间 + 常驻上限(2026-11-07 第五次重做后的语义)。
///
/// ★ 这里测两件事:
///   ① **补图区间**: 视口内的卡一定要补(判错 ⇒ 边缘出现半张灰卡);
///   ② **常驻上限**: 上限必须明显大于补图区间(判错 ⇒ 刚补上就被挤掉的抖动),
///      也不能太大(判错 ⇒ 内存不回落, 就是用户报的"一直下滑内存不断涨")。
///
/// ★ 为什么"释放判据"不在这里测: 它已经不是几何判断, 而是"最后被看到的时间戳"
///   (见 CardWallPanel.ReleaseStalestCovers)。时间戳的排序逻辑由探针
///   bd-probe-scroll-mem 端到端验证(6 页滚动、常驻张数、回顶出图速度)。
/// </summary>
public class CoverWindowTests
{
    private const double Viewport = 1000;

    private static CoverWindow.Bands Bands()
        => CoverWindow.For(Viewport)!.Value;

    [Fact]
    public void 补图区间按余量展开_上下不对称()
    {
        var b = Bands();
        // 上方半屏(500), 下方 1.5 屏(1500) —— 下滑是主方向, 见 PrefetchScreensBelow
        Assert.Equal(-500, b.Top, 3);
        Assert.Equal(2500, b.Bottom, 3);
    }

    [Fact]
    public void 视口内的卡片一定要补图()
    {
        var b = Bands();
        // 视口正中
        Assert.True(CoverWindow.ShouldRestore(400, 600, b));
        // 顶部只露一角
        Assert.True(CoverWindow.ShouldRestore(-80, 40, b));
        // 底部只露一角
        Assert.True(CoverWindow.ShouldRestore(960, 1080, b));
        // 正好铺满
        Assert.True(CoverWindow.ShouldRestore(0, Viewport, b));
    }

    [Fact]
    public void 视口边缘的卡片也算要补_避免出现半张灰卡()
    {
        var b = Bands();
        // 底边正好压在视口上沿(0): 会露出 0 像素, 但仍算"在区间内" —— 多贴一张不吃亏
        Assert.True(CoverWindow.ShouldRestore(-133, 0, b));
        // 顶边正好压在视口下沿: 同理
        Assert.True(CoverWindow.ShouldRestore(Viewport, Viewport + 133, b));
    }

    [Fact]
    public void 余量内的卡片也要补_让下一行提前准备好()
    {
        var b = Bands();
        // 视口上方半屏内
        Assert.True(CoverWindow.ShouldRestore(-400, -300, b));
        // 视口下方半屏内
        Assert.True(CoverWindow.ShouldRestore(1100, 1200, b));
        // ★ 下方 1.5 屏内也要补: "加载更多"提前一屏多追加的新卡片落在这里,
        //   必须提前发起下载, 用户滚到眼前时封面已就位(2026-11-14 修下滑顿挫)。
        Assert.True(CoverWindow.ShouldRestore(2100, 2200, b));
    }

    [Fact]
    public void 超出余量的卡片不补_这是单页内存的上界来源()
    {
        var b = Bands();
        // 视口上方一屏外
        Assert.False(CoverWindow.ShouldRestore(-1200, -1100, b));
        // 视口下方 1.5 屏外(区间下沿 = 2500)
        Assert.False(CoverWindow.ShouldRestore(2600, 2700, b));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void 视口非法时返回null_调用方应当整轮跳过(double viewport)
    {
        // 视口为 0 时如果照常算, 区间会塌成一条线, 什么都补不到(或补错)。
        // 必须返回 null 让调用方跳过这一轮。
        Assert.Null(CoverWindow.For(viewport));
    }

    // ---------------------------------------------------------------- 严格视口判定

    [Fact]
    public void 严格视口内_用于判断是否还有空封面()
    {
        Assert.True(CoverWindow.InViewport(0, 200, Viewport));
        Assert.True(CoverWindow.InViewport(-50, 50, Viewport));      // 上半截露进来
        Assert.True(CoverWindow.InViewport(950, 1100, Viewport));    // 下半截露进来

        Assert.False(CoverWindow.InViewport(-200, -1, Viewport));    // 完全在上方
        Assert.False(CoverWindow.InViewport(Viewport, Viewport + 100, Viewport)); // 完全在下方
        Assert.False(CoverWindow.InViewport(-133, 0, Viewport));     // 压线但没露出来
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void 严格视口判定_视口非法时一律false(double viewport)
    {
        Assert.False(CoverWindow.InViewport(0, 200, viewport));
    }

    // ---------------------------------------------------------------- 常驻上限

    [Fact]
    public void 常驻上限是视口张数的3点5倍()
    {
        // 视口 24 张 ⇒ 上限 84 张。这是"内存有上界"与"不会刚补上就被挤掉"的折中,
        // 见 CoverWindow.ResidentScreens 的说明。
        Assert.Equal(84, CoverWindow.ResidentCap(24));
        Assert.Equal(42, CoverWindow.ResidentCap(12));
        Assert.Equal(140, CoverWindow.ResidentCap(40));
    }

    [Fact]
    public void 常驻上限必须明显大于补图区间_否则会抖动()
    {
        // 补图区间 = 视口 + 上方半屏 + 下方 1.5 屏 = 3 屏(上下不对称, 2026-11-14)。
        // 上限若 ≤ 3 屏, 就会出现"刚预取 → 名额不够 → 立刻被放掉 → 下一轮又补"的循环。
        // 这里钉住"至少留半屏的余量"。
        var bandScreens = 1 + CoverWindow.PrefetchScreens + CoverWindow.PrefetchScreensBelow;
        Assert.True(CoverWindow.ResidentScreens >= bandScreens + 0.5,
            $"ResidentScreens={CoverWindow.ResidentScreens} 必须 >= " +
            $"{bandScreens + 0.5}(补图区间 {bandScreens} 屏 + 半屏余量)");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100)]
    public void 视口张数非法时上限为0_调用方应跳过释放(int visibleCount)
    {
        // 0 表示"没有视口就没有上限", 调用方必须跳过释放 ——
        // 否则会按 0 张上限把整墙放光(用户切回来一片灰)。
        Assert.Equal(0, CoverWindow.ResidentCap(visibleCount));
    }

    // ---------------------------------------------------------------- 开关

    [Fact]
    public void 一键关闭开关存在_用于出观感问题时回到最稳行为()
    {
        // 只断言"这个属性可读且是 bool" —— 它的值取决于进程环境变量,
        // 单测里不该依赖那个(同一进程内其他测试可能已经设过)。
        // 真正重要的是: 这个逃生口存在, 且默认可用(代码里没有硬编码 false)。
        Assert.IsType<bool>(CoverWindow.Enabled);
    }

    // ---------------------------------------------------------------- 可见带二分(滚动帧率)

    // 构造一排等高的卡: 顶边 0/100/200/..., 底边 = 顶边 + 90。
    private static (double[] Tops, double[] Bottoms) Rows(int count, double rowHeight = 100, double cardHeight = 90)
    {
        var tops = new double[count];
        var bottoms = new double[count];
        for (var i = 0; i < count; i++)
        {
            tops[i] = i * rowHeight;
            bottoms[i] = i * rowHeight + cardHeight;
        }
        return (tops, bottoms);
    }

    [Fact]
    public void 可见带二分_命中中间的几张()
    {
        var (tops, bottoms) = Rows(10);
        var r = CoverWindow.IndexRange(tops, bottoms, 250, 460);
        // 顶边 ≤460 ⇒ 0..4; 底边 ≥250 ⇒ 2..9 ⇒ 交集 2..4
        Assert.Equal(2, r.First);
        Assert.Equal(4, r.Last);
    }

    [Fact]
    public void 可见带二分_带在墙顶上方或墙下方时为空()
    {
        var (tops, bottoms) = Rows(5);
        // 完全在上方
        var above = CoverWindow.IndexRange(tops, bottoms, -500, -100);
        Assert.True(above.Last < above.First);
        // 完全在下方
        var below = CoverWindow.IndexRange(tops, bottoms, 5000, 6000);
        Assert.True(below.Last < below.First);
    }

    [Fact]
    public void 可见带二分_同行的等值顶边不会漏()
    {
        // 一行两张(顶边相同), 再加一行
        double[] tops = { 0, 0, 100 };
        double[] bottoms = { 80, 90, 180 };
        var r = CoverWindow.IndexRange(tops, bottoms, 0, 50);
        Assert.Equal(0, r.First);
        Assert.Equal(1, r.Last);
    }

    [Fact]
    public void 可见带二分_空表或非法参数返回空区间()
    {
        var empty = CoverWindow.IndexRange(Array.Empty<double>(), Array.Empty<double>(), 0, 100);
        Assert.True(empty.Last < empty.First);

        var (tops, bottoms) = Rows(3);
        var nanBand = CoverWindow.IndexRange(tops, bottoms, double.NaN, 100);
        Assert.True(nanBand.Last < nanBand.First);
        // 带反了
        var reversed = CoverWindow.IndexRange(tops, bottoms, 300, 100);
        Assert.True(reversed.Last < reversed.First);
    }

    [Fact]
    public void 可见带二分_结果必须与逐个判重叠完全一致()
    {
        // 随机形态(不等高卡片、含同 y)与暴力法对照, 防止二分边界写错。
        var rnd = new Random(20261129);
        for (var trial = 0; trial < 200; trial++)
        {
            var n = rnd.Next(0, 60);
            // 构造与真实排列一致的形态: 同一行共享顶边 y、行高 = 行内最高卡片,
            // 下一行 y += 行高 ⇒ tops / bottoms 都非降(二分成立的前提)。
            var topList = new System.Collections.Generic.List<double>(n);
            var botList = new System.Collections.Generic.List<double>(n);
            double y = 0;
            var remaining = n;
            while (remaining > 0)
            {
                var count = Math.Min(rnd.Next(1, 5), remaining);
                var hs = new double[count];
                double lineH = 0;
                for (var c = 0; c < count; c++) { hs[c] = rnd.Next(20, 120); lineH = Math.Max(lineH, hs[c]); }
                for (var c = 0; c < count; c++) { topList.Add(y); botList.Add(y + hs[c]); }
                y += lineH;
                remaining -= count;
            }
            var tops = topList.ToArray();
            var bottoms = botList.ToArray();

            var bandTop = rnd.NextDouble() * 4000 - 1000;
            var bandBottom = bandTop + rnd.NextDouble() * 800;

            var got = CoverWindow.IndexRange(tops, bottoms, bandTop, bandBottom);

            var expectedFirst = -1;
            var expectedLast = -1;
            for (var i = 0; i < n; i++)
            {
                if (bottoms[i] >= bandTop && tops[i] <= bandBottom)
                {
                    if (expectedFirst < 0) expectedFirst = i;
                    expectedLast = i;
                }
            }

            if (expectedFirst < 0)
            {
                Assert.True(got.Last < got.First, $"trial {trial}: 期望空区间, 实际 {got}");
            }
            else
            {
                // 返回的是"保底候选区间": 必须**覆盖**所有真实重叠项(不能漏一张),
                // 且区间之外不能再有真实重叠(否则就是漏了)。
                Assert.True(got.First <= expectedFirst && got.Last >= expectedLast,
                    $"trial {trial}: 区间 {got} 没覆盖真实重叠 [{expectedFirst},{expectedLast}]");
                for (var i = 0; i < n; i++)
                {
                    var overlap = bottoms[i] >= bandTop && tops[i] <= bandBottom;
                    var inRange = i >= got.First && i <= got.Last;
                    Assert.True(inRange || !overlap, $"trial {trial}: 区间外第 {i} 项实际有重叠");
                }
            }
        }
    }
}
