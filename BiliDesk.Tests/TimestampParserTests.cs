using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 评论 / 弹幕里的「空降时间点」识别(2026-12-12)。
///
/// 锁住的核心契约:
///   · 只认 <c>mm:ss</c> / <c>h:mm:ss</c>(半角与全角冒号都行), 秒与分钟必须 &lt; 60;
///   · 16:9、03:60、123:45、URL 里的冒号这些"看起来像"的都不能命中 —— 它们会在评论区
///     变成一堆点了乱跳的链接;
///   · 切分要保留原文一字不差(链接文字不能变形)。
/// </summary>
public class TimestampParserTests
{
    [Theory]
    [InlineData("03:45", 0, 5, 225_000L)]
    [InlineData("空降03:45", 2, 5, 225_000L)]          // 常见写法: 前缀直接贴着时间
    [InlineData("空降 03:45", 3, 5, 225_000L)]          // 带空格
    [InlineData("空降:03:45", 3, 5, 225_000L)]          // 冒号紧贴时间点也必须认(实机弹幕如此)
    [InlineData("空降：03:45", 3, 5, 225_000L)]         // 全角冒号紧贴
    [InlineData("03：45", 0, 5, 225_000L)]              // 全角冒号
    [InlineData("1:02:03", 0, 7, 3_723_000L)]           // 时:分:秒
    [InlineData("10:20:30", 0, 8, 37_230_000L)]
    [InlineData("看这里(00:00)", 4, 5, 0L)]             // 跳到片头也是合法时间点
    public void 识别常见时间点(string text, int start, int length, long milliseconds)
    {
        Assert.True(TimestampParser.TryFindFirst(text, out var span));
        Assert.Equal(start, span.Start);
        Assert.Equal(length, span.Length);
        Assert.Equal(milliseconds, span.Milliseconds);
    }

    [Theory]
    [InlineData("16:9")]                 // 秒只有一位: 画面比例, 不是时间
    [InlineData("03:60")]                // 秒不能是 60
    [InlineData("12:345")]               // 秒超两位
    [InlineData("123:45")]               // 分钟超两位(且左边是数字, 不是词边界)
    [InlineData("01:2:03")]              // 分钟必须两位
    [InlineData("1.5:30")]               // 小数点后面接上来的不算
    [InlineData("http://a.com/12:34")]   // URL 里的不算
    [InlineData("没有冒号的文字")]
    public void 不把形似的东西当时间点(string text)
    {
        Assert.False(TimestampParser.TryFindFirst(text, out _));
        Assert.Empty(TimestampParser.FindAll(text));
    }

    [Fact]
    public void 一条正文里的多个时间点都能找到()
    {
        var spans = TimestampParser.FindAll("空降 01:20，二段 03:40，三段 1:02:03");
        Assert.Equal(3, spans.Count);
        Assert.Equal(80_000L, spans[0].Milliseconds);
        Assert.Equal(220_000L, spans[1].Milliseconds);
        Assert.Equal(3_723_000L, spans[2].Milliseconds);
    }

    [Fact]
    public void 三个数字段不会被拆成两条()
    {
        // "1:02:03" 若先命中 "02:03" 就会多出一条; 这里必须只有一条且整段命中
        var spans = TimestampParser.FindAll("1:02:03");
        Assert.Single(spans);
        Assert.Equal(0, spans[0].Start);
        Assert.Equal(7, spans[0].Length);
    }

    [Fact]
    public void 切分保留原文且时间点段带毫秒()
    {
        var segments = TimestampParser.Split("空降01:20二段[笑]03:40");
        Assert.Equal(4, segments.Count);
        Assert.Equal("空降", segments[0].Text);
        Assert.Null(segments[0].Milliseconds);
        Assert.Equal("01:20", segments[1].Text);
        Assert.Equal(80_000L, segments[1].Milliseconds);
        Assert.Equal("二段[笑]", segments[2].Text);
        Assert.Null(segments[2].Milliseconds);
        Assert.Equal("03:40", segments[3].Text);
        Assert.Equal(220_000L, segments[3].Milliseconds);

        // 拼回去必须与原文逐字相同
        Assert.Equal("空降01:20二段[笑]03:40",
            string.Concat(segments.Select(s => s.Text)));
    }

    [Fact]
    public void 没有时间点时只有一个普通段()
    {
        var segments = TimestampParser.Split("正常评论");
        Assert.Single(segments);
        Assert.Equal("正常评论", segments[0].Text);
        Assert.Null(segments[0].Milliseconds);
    }

    [Theory]
    [InlineData(0L, "00:00")]
    [InlineData(225_000L, "03:45")]
    [InlineData(3_723_000L, "1:02:03")]
    [InlineData(37_230_000L, "10:20:30")]
    public void 格式化回可读时间(long milliseconds, string expected)
        => Assert.Equal(expected, TimestampParser.Format(milliseconds));

    [Theory]
    [InlineData("03:45", true)]
    [InlineData("03：45", true)]
    [InlineData("普通评论", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void 便宜的预判只看有没有冒号(string? text, bool expected)
        => Assert.Equal(expected, TimestampParser.MightContainTimestamp(text));
}
