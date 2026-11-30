using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Tests;

public class SubtitleExportTests
{
    [Fact]
    public void Srt保留时间轴中文和字幕内换行()
    {
        var cues = new[]
        {
            Cue(5, 1_234, "第一行\n\n第二行"),
            Cue(90_061_007, 90_062_080, "超过 24 小时")
        };

        Assert.Equal("1\r\n00:00:00,005 --> 00:00:01,234\r\n第一行\r\n第二行\r\n\r\n" +
                     "2\r\n25:01:01,007 --> 25:01:02,080\r\n超过 24 小时\r\n\r\n",
            SubtitleExport.ToSrt(cues));
    }

    [Fact]
    public void Srt跳过无效条目并保持连续编号()
    {
        var cues = new[]
        {
            Cue(-50, 10, "片头"),
            Cue(50, 50, "无有效时长"),
            Cue(51, 99, " \r\n "),
            Cue(60_000, 60_001, "下一句")
        };

        Assert.Equal("1\r\n00:00:00,000 --> 00:00:00,010\r\n片头\r\n\r\n" +
                     "2\r\n00:01:00,000 --> 00:01:00,001\r\n下一句\r\n\r\n",
            SubtitleExport.ToSrt(cues));
    }

    [Fact]
    public void Txt只保留原文与换行()
    {
        var cues = new[]
        {
            Cue(500, 2_000, "中文\r\nEnglish\n\n日本語"),
            Cue(2_500, 3_200, "下一句")
        };

        Assert.Equal("中文\r\nEnglish\r\n\r\n日本語\r\n下一句\r\n", SubtitleExport.ToText(cues));
    }

    [Fact]
    public void 无字幕时不生成内容()
    {
        Assert.Empty(SubtitleExport.ToSrt([]));
        Assert.Empty(SubtitleExport.ToText([]));
    }

    private static SubtitleCue Cue(long from, long to, string content) =>
        new() { FromMs = from, ToMs = to, Content = content };
}
