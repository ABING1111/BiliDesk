using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class DownloadCommitTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();

    public void Dispose() => _dir.Delete(true);

    private string FilePath(string name) => Path.Combine(_dir.FullName, name);

    [Theory]
    [InlineData(".video.m4s")]
    [InlineData(".audio.m4s")]
    public void 任意一轨重名时两轨一起改名(string occupied)
    {
        var existing = FilePath("课程.01" + occupied);
        File.WriteAllText(existing, "old");
        File.WriteAllText(FilePath("v.part"), "video");
        File.WriteAllText(FilePath("a.part"), "audio");

        var (video, audio) = VideoDownloader.CommitDownload(
            FilePath("课程.01.mp4"), FilePath("v.part"), FilePath("a.part"));

        Assert.Equal("old", File.ReadAllText(existing));
        Assert.Equal(FilePath("课程.01 (1).video.m4s"), video);
        Assert.NotNull(audio);
        Assert.Equal(FilePath("课程.01 (1).audio.m4s"), audio);
        Assert.Equal("video", File.ReadAllText(video));
        Assert.Equal("audio", File.ReadAllText(audio));
    }

    [Fact]
    public void 同一目标先后完成的任务各自保留成品()
    {
        var target = FilePath("课程.mp4");
        File.WriteAllText(FilePath("first.part"), "first");
        File.WriteAllText(FilePath("second.part"), "second");

        var first = VideoDownloader.CommitDownload(target, FilePath("first.part"));
        var second = VideoDownloader.CommitDownload(target, FilePath("second.part"));

        Assert.Equal("first", File.ReadAllText(target));
        Assert.Equal(target, first.VideoPath);
        Assert.Equal(FilePath("课程 (1).mp4"), second.VideoPath);
        Assert.Equal("second", File.ReadAllText(second.VideoPath));
        Assert.Null(second.AudioPath);
    }

    [Fact]
    public void 音轨移动失败时视频退回断点位置()
    {
        var part = FilePath("v.part");
        File.WriteAllText(part, "video");

        Assert.ThrowsAny<IOException>(() =>
            VideoDownloader.CommitDownload(FilePath("课程.mp4"), part, FilePath("missing.part")));

        Assert.Equal("video", File.ReadAllText(part));
        Assert.False(File.Exists(FilePath("课程.video.m4s")));
    }
}
