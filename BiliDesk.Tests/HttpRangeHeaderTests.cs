using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class HttpRangeHeaderTests
{
    [Theory]
    [InlineData("bytes=0-", 1000, 0, 999, null)]
    [InlineData("bytes=100-199", 1000, 100, 199, null)]
    [InlineData("bytes=900-", 1000, 900, 999, null)]
    [InlineData("bytes=900-2000", 1000, 900, 999, null)]   // 结束位越界 → 夹到 total-1
    [InlineData("BYTES=0-0", 1000, 0, 0, null)]            // 单位大小写不敏感
    public void TryParse_Valid(string header, long total, long expStart, long expEnd, long? expSuffix)
    {
        Assert.True(HttpRangeHeader.TryParse(header, total, out var start, out var end, out var suffix));
        Assert.Equal(expStart, start);
        Assert.Equal(expEnd, end);
        Assert.Equal(expSuffix, suffix);
    }

    [Fact]
    public void TryParse_Suffix()
    {
        Assert.True(HttpRangeHeader.TryParse("bytes=-500", 1000, out var start, out var end, out var suffix));
        Assert.Equal(500, start);
        Assert.Equal(999, end);
        Assert.Equal(500, suffix);
    }

    [Fact]
    public void TryParse_SuffixLargerThanTotal_StartsAtZero()
    {
        Assert.True(HttpRangeHeader.TryParse("bytes=-5000", 1000, out var start, out var end, out _));
        Assert.Equal(0, start);
        Assert.Equal(999, end);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bytes=")]
    [InlineData("bytes=abc")]
    [InlineData("bytes=5")]          // 没有 '-'
    [InlineData("bytes=9-5")]        // 结束早于开始
    [InlineData("bytes=0-1,3-4")]    // 多区间不支持
    [InlineData("-500")]             // 缺单位
    public void TryParse_Invalid(string? header)
    {
        Assert.False(HttpRangeHeader.TryParse(header, 1000, out _, out _, out _));
    }

    [Fact]
    public void TryParse_OpenRange_UnknownTotal()
    {
        Assert.True(HttpRangeHeader.TryParse("bytes=0-", 0, out var start, out var end, out _));
        Assert.Equal(0, start);
        Assert.Equal(-1, end);         // -1 = 到 EOF
    }

    [Fact]
    public void TryParse_ClosedRange_UnknownTotal()
    {
        Assert.True(HttpRangeHeader.TryParse("bytes=100-199", 0, out var start, out var end, out _));
        Assert.Equal(100, start);
        Assert.Equal(199, end);
    }

    [Fact]
    public void TryParse_Suffix_UnknownTotal_Fails()
    {
        Assert.False(HttpRangeHeader.TryParse("bytes=-500", 0, out _, out _, out _));
    }

    [Theory]
    [InlineData(0, 999, 1000, "bytes 0-999/1000")]
    [InlineData(100, 199, 1000, "bytes 100-199/1000")]
    [InlineData(0, 0, 0, "bytes 0-0/*")]
    public void FormatContentRange(long start, long end, long total, string expected)
    {
        Assert.Equal(expected, HttpRangeHeader.FormatContentRange(start, end, total));
    }
}
