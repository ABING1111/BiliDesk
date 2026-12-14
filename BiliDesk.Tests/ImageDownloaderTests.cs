using BiliDesk.Helpers;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

public class ImageDownloaderTests
{
    [Fact]
    public async Task 下载失败时已有封面保持不变()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var original = Path.Combine(dir.FullName, "封面.jpg");
            File.WriteAllText(original, "original");

            var saved = await ImageDownloader.SaveToDirectoryAsync(
                $"missing-{Guid.NewGuid():N}.jpg", dir.FullName, "封面", unique: false);

            Assert.Null(saved);
            Assert.Equal(original, Assert.Single(Directory.GetFiles(dir.FullName)));
            Assert.Equal("original", File.ReadAllText(original));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData(true, "封面 (1).jpg")]
    [InlineData(false, "封面.jpg")]
    public async Task 缓存命中后按保存模式处理同名文件(bool unique, string expected)
    {
        var dir = Directory.CreateTempSubdirectory();
        var url = $"https://example.invalid/{Guid.NewGuid():N}.jpg";
        var cache = Path.Combine(AppPaths.CacheDir, Hashing.Md5Hex(url) + ".jpg");
        try
        {
            Directory.CreateDirectory(AppPaths.CacheDir);
            File.WriteAllText(cache, "new");
            var original = Path.Combine(dir.FullName, "封面.jpg");
            File.WriteAllText(original, "original");

            var saved = await ImageDownloader.SaveToDirectoryAsync(url, dir.FullName, "封面", unique);

            Assert.NotNull(saved);
            Assert.Equal(Path.Combine(dir.FullName, expected), saved);
            Assert.Equal("new", File.ReadAllText(saved));
            Assert.Equal(unique ? "original" : "new", File.ReadAllText(original));
            Assert.Equal(unique ? 2 : 1, Directory.GetFiles(dir.FullName).Length);
        }
        finally
        {
            File.Delete(cache);
            dir.Delete(true);
        }
    }
}
