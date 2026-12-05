using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// UI 延迟直方图的契约(2026-12-05 新增)。
///
/// ★ 为什么要有这个指标: 项目里既有的"性能探针"全是环境变量开关 + 一次性输出,
///   用户报"卡"的时候手里没有任何"平时到底多顺"的基线, 也无法验证一次优化有没有用。
///   这个直方图是常驻的、可对比的度量。
///
/// ★ 这里锁住的是**分桶语义**(容易被"顺手改改"改坏):
///   分桶按"人眼可感知的程度"划分(16/33/50/100/250/500), 不是等距 ——
///   16~33ms 这段(60fps → 30fps)信息量最大, 等距分桶会把它糊掉。
/// </summary>
public class UiLatencyStatsTests
{
    [Fact]
    public void 空集的分位数都是零()
    {
        var s = new UiLatencyStats();
        Assert.Equal(0, s.Count);
        Assert.Equal(0, s.MaxMs);
        Assert.Equal(0, s.Percentile(0.5));
        Assert.Equal(0, s.Percentile(0.95));
        Assert.Equal("无样本", s.Describe());
    }

    [Fact]
    public void 单样本时分位数等于它自己()
    {
        var s = new UiLatencyStats();
        s.Add(20);
        Assert.Equal(1, s.Count);
        Assert.Equal(20, s.MaxMs);
        // 落在 ≤33ms 桶 ⇒ p50/p95 都报该桶上界
        Assert.Equal(33, s.Percentile(0.50));
        Assert.Equal(33, s.Percentile(0.95));
    }

    [Fact]
    public void 分位数报桶上界而不是精确值()
    {
        var s = new UiLatencyStats();
        s.Add(10);                              // 落在 ≤16ms 桶
        Assert.Equal(16, s.Percentile(0.5));

        var s2 = new UiLatencyStats();
        s2.Add(40);                             // 落在 ≤50ms 桶
        Assert.Equal(50, s2.Percentile(0.5));

        // ★ 这是刻意的取舍(见类注释): 报桶上界, 不保存全部样本。
        //   我们要回答的是"p95 是 20ms 还是 200ms", 不需要精确到毫秒。
        Assert.True(s2.Percentile(0.5) >= 40);
    }

    [Fact]
    public void 桶边界按可感知程度划分()
    {
        // 每个边界值都应落进"自己那一档"(闭区间), 而不是被推到下一档
        var s = new UiLatencyStats();
        for (var i = 0; i < 7; i++) s.Add(1);   // 全是 ≤16 档

        Assert.Equal(0, s.LongFrameCount);      // 1ms 不是长帧

        var s2 = new UiLatencyStats();
        s2.Add(33);                             // 正好 33: 不算"超过 33"
        Assert.Equal(0, s2.LongFrameCount);

        var s3 = new UiLatencyStats();
        s3.Add(34);                             // 超过 33 ⇒ 长帧
        Assert.Equal(1, s3.LongFrameCount);
    }

    [Fact]
    public void 长帧统计只算超过阈值的样本()
    {
        var s = new UiLatencyStats();
        s.Add(10);    // 不长
        s.Add(16);    // 不长
        s.Add(34);    // 长
        s.Add(120);   // 长
        s.Add(900);   // 长(溢出桶)

        Assert.Equal(5, s.Count);
        Assert.Equal(3, s.LongFrameCount);
        Assert.Equal(900, s.MaxMs);
    }

    [Fact]
    public void 极大值落进溢出桶且分位数不小于最大档()
    {
        // ★ 样本配比要保证 p95 真的落进溢出桶:
        //   10 个快样本 + 1 个极慢样本 = 11 个, p95 的名次 = ceil(11 × 0.95) = 11,
        //   正好是那个极慢样本 ⇒ 落溢出桶。
        //   (反例: 19 快 + 1 慢 = 20 个, 名次 = 19, 仍落在快桶里 —— p95 报 16ms 是对的,
        //    不是 bug。分位数的定义就是"95% 的样本不超过它"。)
        var s = new UiLatencyStats();
        for (var i = 0; i < 10; i++) s.Add(10);
        s.Add(4_000);

        Assert.Equal(11, s.Count);
        // p50 仍在低档
        Assert.Equal(16, s.Percentile(0.50));
        // p95 落到溢出桶 ⇒ 至少是最大档(500)且不超过实测最大值
        var p95 = s.Percentile(0.95);
        Assert.True(p95 >= 500, $"p95 应当落到溢出档, 实际 {p95}");
        Assert.True(p95 <= 4_000, $"p95 不该超过实测最大值, 实际 {p95}");
    }

    [Fact]
    public void 非正样本被忽略()
    {
        var s = new UiLatencyStats();
        s.Add(0);
        s.Add(-5);
        Assert.Equal(0, s.Count);
        Assert.Equal(0, s.MaxMs);
    }

    [Fact]
    public void 复位之后从头统计()
    {
        var s = new UiLatencyStats();
        s.Add(10);
        s.Add(600);
        Assert.Equal(2, s.Count);

        s.Reset();

        Assert.Equal(0, s.Count);
        Assert.Equal(0, s.MaxMs);
        Assert.Equal(0, s.Percentile(0.95));
        Assert.Equal("无样本", s.Describe());
    }

    [Fact]
    public void 分桶描述能反映分布形状()
    {
        var s = new UiLatencyStats();
        for (var i = 0; i < 3; i++) s.Add(10);    // ≤16ms
        s.Add(200);                                // ≤250ms

        var buckets = s.DescribeBuckets();
        Assert.Contains("≤16ms=3", buckets);
        Assert.Contains("≤250ms=1", buckets);
    }

    [Fact]
    public void 摘要包含关键指标()
    {
        var s = new UiLatencyStats();
        s.Add(10);
        s.Add(300);

        var text = s.Describe();
        Assert.Contains("样本=2", text);
        Assert.Contains("p50=", text);
        Assert.Contains("p95=", text);
        Assert.Contains("max=300ms", text);
        Assert.Contains("长帧", text);
    }
}
