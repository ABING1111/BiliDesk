using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace BiliDesk.Helpers;

/// <summary>
/// 给音频 <c>covr</c> 标签准备封面字节:
/// JPEG / PNG 原样使用; B 站常见的 WebP 封面用 WPF 自带的 WIC 解码并转成 JPEG(最长边缩到 600 左右,
/// 避免一张 2MB 原图把 m4a 头部撑大)。任何一步失败都返回 null —— 封面标签是增强项, 不该拖垮音频下载。
///
/// 注意: 与 <see cref="Mp4AudioTagWriter"/> 分开是因为后者要保持纯字节逻辑以便单测不碰 WPF;
/// 本类的非 JPEG/PNG 分支才会调用 WIC(Windows 自带, 无需第三方库)。
/// </summary>
public static class AudioTagCoverLoader
{
    public static async Task<byte[]?> LoadForTagAsync(string? coverUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return null;
        try
        {
            var raw = await ImageDownloader.FetchBytesAsync(coverUrl!, ct);
            if (raw == null || raw.Length == 0) return null;
            if (IsJpegOrPng(raw)) return raw;

            // 放到线程池里做解码: 调用方即使在 UI 线程 await 也不会卡住界面。
            return await Task.Run(() => ConvertToJpeg(raw), CancellationToken.None);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsJpegOrPng(byte[] b) =>
        b.Length >= 8 &&
        ((b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) ||
         (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
          b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A));

    private static byte[]? ConvertToJpeg(byte[] raw)
    {
        try
        {
            using var input = new MemoryStream(raw, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = input;
            bmp.DecodePixelWidth = 600;
            bmp.EndInit();
            bmp.Freeze();

            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
