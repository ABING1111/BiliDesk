using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class VideoTrackPathsTests
{
    [Theory]
    [InlineData("课程.01.video.m4s", "课程.01.audio.m4s")]
    [InlineData("课程.VIDEO.M4S", "课程.audio.m4s")]
    [InlineData("课程.video.m4s", "课程.video.m4a")]
    [InlineData("课程.mp4", "课程.m4a")]
    public void 离线播放按视频文件名找同目录音轨(string video, string audio)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var videoPath = Path.Combine(dir.FullName, video);
            var audioPath = Path.Combine(dir.FullName, audio);
            Assert.Null(VideoTrackPaths.FindSiblingAudio(videoPath));
            File.WriteAllText(audioPath, "audio");
            Assert.Equal(audioPath, VideoTrackPaths.FindSiblingAudio(videoPath));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void 纯音频m4a不会把自身当作伴随音轨()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var m4a = Path.Combine(dir.FullName, "课程 (192K).m4a");
            File.WriteAllText(m4a, "audio");
            Assert.Null(VideoTrackPaths.FindSiblingAudio(m4a));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void 同名合流文件不借用也不清理分轨音频()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var stem = Path.Combine(dir.FullName, "课程");
            File.WriteAllText(stem + ".video.m4s", "video");
            File.WriteAllText(stem + ".audio.m4s", "audio");
            Assert.Null(VideoTrackPaths.SplitAudioPath(stem + ".mp4"));
            Assert.Null(VideoTrackPaths.FindSiblingAudio(stem + ".mp4"));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
