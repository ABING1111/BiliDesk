using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class DownloadSidecarsTests
{
    [Theory]
    [InlineData("课程.01.zh-Hans.srt", true)]
    [InlineData("课程.01.AI_zh.SRT", true)]
    [InlineData("课程.01.srt", false)]
    [InlineData("课程.01..srt", false)]
    [InlineData("课程.01.02.zh.srt", false)]
    public void 字幕名必须由完整标题和一段语言代码组成(string name, bool expected)
    {
        Assert.Equal(expected, DownloadSidecars.IsSubtitleFor("课程.01", Path.Combine("downloads", name)));
    }

    [Fact]
    public void 删除视频不会删除同前缀视频的字幕或用户字幕()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var stem = Path.Combine(dir.FullName, "课程.01");
            var owned = new[] { ".zh-Hans.srt", ".ai_zh.srt", ".danmaku.xml", ".jpg" };
            var others = new[] { ".srt", ".part2.zh.srt", ".video.en.srt", ".02.mp4" };
            foreach (var suffix in owned.Concat(others)) File.WriteAllText(stem + suffix, "data");

            DownloadSidecars.DeleteFor(stem + ".mp4");

            Assert.All(owned, suffix => Assert.False(File.Exists(stem + suffix)));
            Assert.All(others, suffix => Assert.True(File.Exists(stem + suffix)));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
