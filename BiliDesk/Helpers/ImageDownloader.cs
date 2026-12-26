using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// 图片下载器: 把封面/头像等图片另存到用户「下载」文件夹。
///
/// 为什么不复用 CoverLoader:
/// CoverLoader 的职责是"给界面喂图", 它会把文件塞进 imgcache 并按键名(MD5)存储,
/// 文件名对用户毫无意义。而"下载"是面向用户的: 需要可读的文件名、要避开重名、
/// 要落在用户找得到的地方。两件事的产物不同, 强行复用只会互相拖累。
/// </summary>
public static class ImageDownloader
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static ImageDownloader()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(HttpDefaults.UserAgent);
    }

    /// <summary>
    /// 下载图片到下载目录。成功返回最终文件路径, 失败返回 null。
    /// 采用"先查本地缓存"策略: 列表里已经显示过这张图, 缓存里就有原图,
    /// 省掉一次网络往返, 断网时也能保存。
    /// </summary>
    public static async Task<string?> SaveAsync(string url, string baseName)
    {
        var path = await SaveToDirectoryAsync(url, AppPaths.DownloadDir, baseName, unique: true);
        return path;
    }

    /// <summary>
    /// 把图片存到**指定目录**(下载附属封面用)。<paramref name="unique"/> 为 false 时
    /// 直接覆盖同名文件 —— 附属文件跟随视频名, 重下同一个视频不应该堆出 (1)(2)。
    /// </summary>
    public static async Task<string?> SaveToDirectoryAsync(
        string url, string dir, string baseName, bool unique = true)
    {
        url = UrlUtil.Normalize(url);
        if (url.Length == 0) return null;

        var ext = GuessExtension(url);
        var temp = Path.Combine(dir, $".{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(dir);
            var cacheFile = Path.Combine(AppPaths.CacheDir, Hashing.Md5Hex(url) + ".jpg");
            var copied = false;
            if (File.Exists(cacheFile))
            {
                try
                {
                    File.Copy(cacheFile, temp);
                    copied = true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            if (!copied)
            {
                var bytes = await Http.GetByteArrayAsync(url);
                if (bytes.Length == 0) return null;
                await File.WriteAllBytesAsync(temp, bytes);
            }

            for (var attempt = 0; ; attempt++)
            {
                var path = unique
                    ? FileNameUtil.UniquePath(dir, baseName, ext, "image")
                    : Path.Combine(dir, FileNameUtil.Sanitize(baseName, "cover") + ext);
                try
                {
                    File.Move(temp, path, overwrite: !unique);
                    return path;
                }
                catch (IOException) when (unique && attempt < 3 && File.Exists(path)) { }
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    /// <summary>
    /// 按 URL 取图片字节(优先本地 imgcache, 没有再联网下载)。供音频封面标签使用,
    /// 不往用户下载目录写中间文件; 失败返回 null。
    /// </summary>
    public static async System.Threading.Tasks.Task<byte[]?> FetchBytesAsync(
        string url, System.Threading.CancellationToken ct = default)
    {
        url = UrlUtil.Normalize(url);
        if (url.Length == 0) return null;
        try
        {
            var cacheFile = Path.Combine(AppPaths.CacheDir, Hashing.Md5Hex(url) + ".jpg");
            if (File.Exists(cacheFile))
            {
                try { return await File.ReadAllBytesAsync(cacheFile, ct); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return await Http.GetByteArrayAsync(url, ct);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从 URL 猜扩展名。B 站的图多为 .jpg/.png/.webp, 猜不到就用 .jpg</summary>
    private static string GuessExtension(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            var dot = path.LastIndexOf('.');
            if (dot >= 0)
            {
                var e = path.Substring(dot).ToLowerInvariant();
                if (e.Length is >= 4 and <= 6 &&
                    (e is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp"))
                    return e;
            }
        }
        catch { /* URL 不规范时走默认值 */ }
        return ".jpg";
    }
}
