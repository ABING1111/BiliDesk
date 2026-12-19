using System.Linq;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 章节刻度落点(2026-12-19): 控制栏进度条与"收起时的底部进度线"共用这一份规则。
/// 这里锁定三件事: 不画 0 点章节、按同一 total 换算、靠得太近的刻度跳过。
/// </summary>
public class ProgressMarkLayoutTests
{
    private static VideoChapter Ch(long fromMs, long toMs) => new()
    {
        FromMs = fromMs,
        ToMs = toMs,
        Content = "ch"
    };

    [Fact]
    public void 空章节或单章不出刻度()
    {
        Assert.Empty(ProgressMarkLayout.Compute(null, 100_000, 0, 500, 6));
        Assert.Empty(ProgressMarkLayout.Compute(new[] { Ch(0, 100_000) }, 100_000, 0, 500, 6));
    }

    [Fact]
    public void 总时长无效或行程不可用时不画()
    {
        var chapters = new[] { Ch(0, 25_000), Ch(25_000, 50_000), Ch(50_000, 100_000) };
        Assert.Empty(ProgressMarkLayout.Compute(chapters, 0, 0, 500, 6));
        Assert.Empty(ProgressMarkLayout.Compute(chapters, -1, 0, 500, 6));
        Assert.Empty(ProgressMarkLayout.Compute(chapters, 100_000, 0, 0, 6));
        Assert.Empty(ProgressMarkLayout.Compute(chapters, 100_000, 0, 1, 6));
        Assert.Empty(ProgressMarkLayout.Compute(chapters, 100_000, 0, double.NaN, 6));
    }

    [Fact]
    public void 不画零点的第一章_其余按比例落在行程上()
    {
        var chapters = new[]
        {
            Ch(0, 25_000), Ch(25_000, 50_000), Ch(50_000, 100_000)
        };

        var xs = ProgressMarkLayout.Compute(chapters, 100_000, 5.5, 989, 6);

        Assert.Equal(new[] { 5.5 + 989 * 0.25, 5.5 + 989 * 0.5 }, xs.ToArray());
    }

    [Fact]
    public void 紧挨着的刻度跳过_后面够远的仍保留()
    {
        // 0.5 与 0.505 只差约 2.5px(< 6), 第二条跳过; 0.8 距 0.5 很远, 保留
        var chapters = new[]
        {
            Ch(0, 5_000), Ch(50_000, 50_500), Ch(50_500, 80_000), Ch(80_000, 100_000)
        };

        var xs = ProgressMarkLayout.Compute(chapters, 100_000, 0, 500, 6);

        Assert.Equal(new[] { 250.0, 400.0 }, xs.ToArray());
    }

    [Fact]
    public void 间距刚好等于阈值时保留()
    {
        // 500 宽上 1.2% = 6px, 不小于 minGap
        var chapters = new[] { Ch(0, 1_200), Ch(1_200, 100_000) };
        var xs = ProgressMarkLayout.Compute(chapters, 100_000, 0, 500, 6);
        Assert.Equal(new[] { 6.0 }, xs.ToArray());
    }

    [Fact]
    public void 超出一章的脏时间夹到轨道末端()
    {
        var chapters = new[] { Ch(0, 100_000), Ch(150_000, 200_000) };
        var xs = ProgressMarkLayout.Compute(chapters, 100_000, 10, 480, 6);
        Assert.Equal(new[] { 490.0 }, xs.ToArray());
    }
}
