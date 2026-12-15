using BiliDesk.Helpers;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

public class DownloadDiscardTests
{
    [Fact]
    public void 放弃任务只清理本任务的断点文件()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var target = Path.Combine(dir.FullName, "课程.mp4");
            var record = new DownloadTaskRecord { Id = "abc", TargetPath = target, State = DownloadTaskState.Paused };
            var part = target + ".abc.part";
            var owned = new[] { part, part + ".v.part", part + ".a.part", part + ".tmp" };
            var others = new[]
            {
                target, target + ".def.part", target + ".def.part.v.part",
                Path.Combine(dir.FullName, "课程二.mp4.abc.part"),
                Path.Combine(dir.FullName, "课程.zh.srt")
            };
            foreach (var file in owned.Concat(others)) File.WriteAllText(file, "保留");

            VideoDownloader.CleanupPartials(record);

            Assert.All(others, file => Assert.Equal("保留", File.ReadAllText(file)));
            Assert.All(owned, file => Assert.False(File.Exists(file)));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
