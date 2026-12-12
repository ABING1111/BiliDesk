using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>一张原图: 编码字节(保存/复制用)、限幅解码后的位图、自然像素尺寸。</summary>
public sealed class OriginalImage
{
    public OriginalImage(byte[] bytes, BitmapImage bitmap, int pixelWidth, int pixelHeight, bool downscaled)
    {
        Bytes = bytes;
        Bitmap = bitmap;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Downscaled = downscaled;
    }

    public byte[] Bytes { get; }
    public BitmapImage Bitmap { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }

    /// <summary>是否因为"显示解码上限"被降采样(保存仍用 <see cref="Bytes"/>)。</summary>
    public bool Downscaled { get; }
}

/// <summary>文件体积或像素数超过安全上限。</summary>
public sealed class ImageTooLargeException : Exception
{
    public ImageTooLargeException() : base("image exceeds safety limit") { }
}

/// <summary>格式不认识 / 尺寸非法 / 解码失败。</summary>
public sealed class ImageUnsupportedException : Exception
{
    public ImageUnsupportedException() : base("image cannot be decoded") { }
}

/// <summary>
/// 图片查看器专用的原图加载器: 体积上限 + 尺寸校验 + 限幅解码 + 取消/超时。
///
/// ★ 为什么不直接复用 <see cref="CoverLoader"/>: 它的职责是"给界面喂图", 下载时**没有
///   体积上限**(原图多大都先落盘), 也不保留编码字节。查看器要的是"超限直接拒绝、原图字节
///   可在本次查看里复用"; 两者混在一起会让卡片墙的缓存预算与图片查看器的上限互相牵制。
///
/// ★ 磁盘缓存刻意与 <see cref="CoverLoader"/> / <see cref="ImageDownloader"/> 用**同一个键**
///   (<c>AppPaths.CacheDir/Hashing.Md5Hex(url) + ".jpg"</c>): 已经下载过的图直接复用,
///   "保存"也能命中缓存, 不必再走一次网络。
///
/// ★ 体积检查分两道: 先看响应头 <c>Content-Length</c> 直接拒绝; 头缺失或撒谎时,
///   边读边计数、超过上限立刻中止。尺寸检查在解码前用 WIC 只读元数据完成, 不会为了
///   拒绝一张 1 亿像素的图先把它解出来。
/// </summary>
public static class OriginalImageLoader
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        // 超时由每次调用的 CancellationToken 控制: HttpClient 自身的超时会把
        // "用户切图取消"与"真超时"混成同一种 TaskCanceledException, 不好分类。
        Timeout = Timeout.InfiniteTimeSpan,
    };

    static OriginalImageLoader()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(HttpDefaults.UserAgent);
    }

    /// <summary>
    /// 只探测体积(HEAD), 用于决定是否自动升级原图。
    /// 返回 null 表示"不知道": 服务端不支持 HEAD、超时、网络错误都归到这里, 调用方应保持预览。
    /// </summary>
    public static async Task<long?> ProbeLengthAsync(string? url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        url = UrlUtil.Normalize(url);
        if (url.Length == 0) return null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero) linked.CancelAfter(timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return response.Content.Headers.ContentLength;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// 下载(或复用磁盘缓存)并解码一张原图。
    /// 失败分类: <see cref="ImageTooLargeException"/> / <see cref="ImageUnsupportedException"/> /
    /// <see cref="TimeoutException"/> / <see cref="HttpRequestException"/>。
    /// </summary>
    public static async Task<OriginalImage> LoadAsync(
        string? url, long maxBytes, TimeSpan timeout, CancellationToken cancellationToken)
    {
        url = UrlUtil.Normalize(url);
        if (url.Length == 0) throw new ImageUnsupportedException();
        if (maxBytes <= 0) throw new ImageTooLargeException();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero) linked.CancelAfter(timeout);

        try
        {
            return await LoadCoreAsync(url, maxBytes, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("image deadline exceeded");
        }
    }

    private static async Task<OriginalImage> LoadCoreAsync(string url, long maxBytes, CancellationToken token)
    {
        var cacheFile = CacheFile(url);

        // 1) 磁盘缓存优先: 已经落盘的图不再走网络(断网也能看/保存)
        if (cacheFile != null && File.Exists(cacheFile))
        {
            var cachedLength = new FileInfo(cacheFile).Length;
            if (cachedLength > maxBytes) throw new ImageTooLargeException();
            if (cachedLength > 0)
            {
                byte[] cached = Array.Empty<byte>();
                try
                {
                    cached = await File.ReadAllBytesAsync(cacheFile, token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // 读失败就当作没缓存, 下面重新下载
                }

                if (cached.Length > 0)
                {
                    try
                    {
                        return await DecodeAsync(cached, maxBytes, token).ConfigureAwait(false);
                    }
                    catch (ImageUnsupportedException)
                    {
                        // 缓存文件坏了(半截/格式不认识): 删掉重下一次
                        TryDelete(cacheFile);
                    }
                }
            }
        }

        // 2) 下载: 先看声明的体积, 再边读边计数
        var bytes = await DownloadAsync(url, maxBytes, token).ConfigureAwait(false);

        // 3) 缓存写盘是尽力而为: 目录不可写/磁盘满时仍然把这张图显示出来
        await TryWriteCacheAsync(cacheFile, bytes, token).ConfigureAwait(false);

        return await DecodeAsync(bytes, maxBytes, token).ConfigureAwait(false);
    }

    private static async Task<byte[]> DownloadAsync(string url, long maxBytes, CancellationToken token)
    {
        using var response = await Http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var declared = response.Content.Headers.ContentLength;
        if (declared is long declaredBytes && declaredBytes > maxBytes)
            throw new ImageTooLargeException();

        var capacity = declared is long length && length > 0 && length <= int.MaxValue ? (int)length : 0;
        using var buffer = new MemoryStream(capacity);
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);

        var chunk = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            total += read;
            // 头里没给长度 / 给的比实际小: 这一道是真正的硬闸
            if (total > maxBytes) throw new ImageTooLargeException();
            buffer.Write(chunk, 0, read);
        }

        if (total == 0) throw new ImageUnsupportedException();
        return buffer.ToArray();
    }

    private static async Task<OriginalImage> DecodeAsync(byte[] bytes, long maxBytes, CancellationToken token)
    {
        if (bytes.Length == 0) throw new ImageUnsupportedException();
        if (bytes.Length > maxBytes) throw new ImageTooLargeException();

        token.ThrowIfCancellationRequested();
        var dimensions = await Task.Run(() => ReadDimensions(bytes), token).ConfigureAwait(false);
        if (!ImageViewerPolicy.AcceptsDimensions(dimensions.Width, dimensions.Height))
            throw new ImageUnsupportedException();

        var decodeWidth = ImageViewerPolicy.DisplayDecodeWidth(dimensions.Width, dimensions.Height);
        var bitmap = await Task.Run(() => Decode(bytes, decodeWidth), token).ConfigureAwait(false)
                     ?? throw new ImageUnsupportedException();

        return new OriginalImage(bytes, bitmap, dimensions.Width, dimensions.Height, decodeWidth > 0);
    }

    /// <summary>只读元数据, 不解像素(WIC 的 DecodePixelWidth 会放大比目标小的图, 必须先探)。</summary>
    private static (int Width, int Height) ReadDimensions(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) throw new ImageUnsupportedException();
            var frame = decoder.Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (ImageUnsupportedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException
                                       or ArgumentException or IOException)
        {
            throw new ImageUnsupportedException();
        }
    }

    private static BitmapImage? Decode(byte[] bytes, int decodeWidth)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
            using (var stream = new MemoryStream(bytes, writable: false))
            {
                image.StreamSource = stream;
                image.EndInit();
            }
            // 后台线程建出来的位图必须冻结, UI 线程才能安全使用
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException
                                       or ArgumentException or IOException)
        {
            return null;
        }
    }

    /// <summary>缓存目录不可用/未初始化时返回 null, 调用方按"纯内存"处理。</summary>
    private static string? CacheFile(string url)
    {
        try
        {
            var dir = AppPaths.CacheDir;
            // 启动流程未跑完时 CacheRoot 还是空串, Path.Combine("", "imgcache") 会得到相对路径,
            // 缓存会落到进程当前目录(启动方式不同还会换地方) —— 宁可不落盘。
            if (string.IsNullOrWhiteSpace(AppPaths.CacheRoot) || string.IsNullOrWhiteSpace(dir)) return null;
            return Path.Combine(dir, Hashing.Md5Hex(url) + ".jpg");
        }
        catch
        {
            return null;
        }
    }

    private static async Task TryWriteCacheAsync(string? cacheFile, byte[] bytes, CancellationToken token)
    {
        if (cacheFile == null || token.IsCancellationRequested) return;

        var part = cacheFile + ".part";
        try
        {
            var dir = Path.GetDirectoryName(cacheFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(part, bytes, token).ConfigureAwait(false);
            File.Move(part, cacheFile, overwrite: true);
        }
        catch
        {
            // 写盘失败不影响这次显示(与封面链路同一个兜底思路); 清掉半截文件
            try { if (File.Exists(part)) File.Delete(part); } catch { /* 忽略 */ }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* 忽略 */ }
    }
}
