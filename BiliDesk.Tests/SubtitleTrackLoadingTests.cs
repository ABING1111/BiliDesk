using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

public class SubtitleTrackLoadingTests
{
    [Fact]
    public async Task 本地字幕切轨和重新开启不发起网络请求()
    {
        var zh = new SubtitleTrack
        {
            Lan = "zh", Url = "视频.zh.srt",
            LocalCues = SubtitleParser.ParseSrt("1\n00:00:00,000 --> 00:00:02,000\n你好")
        };
        var en = new SubtitleTrack
        {
            Lan = "en", Url = "视频.en.srt",
            LocalCues = SubtitleParser.ParseSrt("1\n00:00:00,000 --> 00:00:02,000\nHello")
        };
        foreach (var track in new[] { zh, en, zh })
        {
            var result = await track.LoadCuesAsync(
                (_, _) => throw new InvalidOperationException("本地轨道不应请求 API"), CancellationToken.None);
            Assert.True(result.ok);
            Assert.Equal(track == zh ? "你好" : "Hello", Assert.Single(result.cues).Content);
        }
    }

    [Fact]
    public async Task 在线轨道仍传递地址和取消令牌()
    {
        var track = new SubtitleTrack { Url = "https://example.org/cc.json" };
        using var cts = new CancellationTokenSource();
        var result = await track.LoadCuesAsync((url, token) =>
        {
            Assert.Equal(track.Url, url);
            Assert.Equal(cts.Token, token);
            return Task.FromResult((true, (string?)null, new List<SubtitleCue>()));
        }, cts.Token);
        Assert.True(result.ok);
    }
}
