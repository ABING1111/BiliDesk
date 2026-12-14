using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

public class SubtitleSrtTests
{
    [Theory]
    [InlineData("\r\n", " ")]
    [InlineData("\n", "\t")]
    [InlineData("\r", "  \t  ")]
    [InlineData("\n", "")]
    public void 空白分隔行不会把下一条时间轴并入正文(string newline, string separator)
    {
        var text = string.Join(newline, "1", "00:00:01,000 --> 00:00:02,000",
            "第一行", "  第二行", separator, "2", "00:00:03,500 --> 00:00:04,000", "下一条");

        var cues = SubtitleParser.ParseSrt(text);

        Assert.Equal(2, cues.Count);
        Assert.Equal("第一行\n  第二行", cues[0].Content);
        Assert.Equal(3500, cues[1].FromMs);
        Assert.Equal("下一条", cues[1].Content);
    }

    [Fact]
    public void 错误时间轴不影响空白分隔行后的有效字幕()
    {
        var cues = SubtitleParser.ParseSrt(
            "bad --> time\n损坏\n \t\n  \n00:00:01,000 --> 00:00:02,500\n正常");

        Assert.Equal("正常", Assert.Single(cues).Content);
    }
}
