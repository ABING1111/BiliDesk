using System;
using System.Text.RegularExpressions;

namespace BiliDesk.Helpers;

/// <summary>
/// 图片查看器的纯规则: 预览地址、体积/像素上限、限幅解码与缩放百分比(可单测, 不依赖 WPF)。
///
/// ★ 为什么预览要**先缩小再传输**: 解码宽度只管解码后的内存, 拦不住一张 30MB 的原图先被
///   完整下到本地。公共 CDN 支持在路径后加 <c>@宽w_高h_缩放方式.格式</c>, 先取 1280 档就能
///   让"点开即出图", 原图再按体积决定是否升级(见 <see cref="AutomaticOriginalBytes"/>)。
///
/// ★ 为什么预览用 <c>.jpg</c> 而不是 <c>.webp</c>: WPF 的 WIC 不保证装 WebP 解码器
///   (项目里 <c>DynamicParser.MakeThumb</c> 早就按这个取舍走了 jpg)。公共 CDN 对
///   <c>@1280w_1280h_0e.jpg</c> 实测返回 <c>200 image/jpeg</c>。
/// </summary>
public static class ImageViewerPolicy
{
    /// <summary>原图硬上限。超过它不落盘、不解码, 提示去官方页面看。</summary>
    public const long MaxOriginalBytes = 32L * 1024 * 1024;

    /// <summary>
    /// 自动升级原图的体积上限。
    /// ★ 超过它就只留"查看原图"按钮由用户决定: 打开一张图顺手拉 20MB 不是所有网络都受得了。
    /// </summary>
    public const long AutomaticOriginalBytes = 8L * 1024 * 1024;

    /// <summary>单边上限(与 WIC 的尺寸上限取齐, 防止构造出畸形的解码请求)。</summary>
    public const int MaxDimension = 262144;

    /// <summary>像素总数上限(约 6711 万), 超过一律视为不安全原图。</summary>
    public const long MaxPixels = 64L * 1024 * 1024;

    /// <summary>显示解码的最大边长: 再大的图解码出来也只看得到一小块, 白占内存。</summary>
    public const int PreviewMaxSide = 8192;

    /// <summary>显示解码的最大像素数(约 1677 万), 与 8192 边长一起限制单张位图的内存。</summary>
    public const long PreviewMaxPixels = 16L * 1024 * 1024;

    /// <summary>预览档的宽/高(两者同时约束, 长图不会被拉成 1280 宽的超长图)。</summary>
    public const int PreviewWidth = 1280;
    public const int PreviewHeight = 1280;

    private static readonly Regex PreviewExtension = new(
        @"\.(?:jpe?g|png|webp)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 把公共 CDN 的静态图换成 1280 档预览地址; 条件不满足时**原样返回**。
    ///
    /// 保持原样的情形(都有明确原因):
    ///   · 带签名/查询/片段 —— 追加路径会破坏签名;
    ///   · 已经带 <c>@</c> —— 调用方已选好档位, 再追加会出现两个 <c>@</c>;
    ///   · 非公共图床 / 带端口 / 带 userinfo —— 不是 CDN 的图片处理路径, 拼了会 404;
    ///   · GIF —— 缩图会丢动画(WPF 本来也只画首帧, 但没必要把原地址改掉);
    ///   · 非 http(s)。
    /// </summary>
    public static string PreviewUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return url;
        if (uri.UserInfo.Length > 0 || !uri.IsDefaultPort) return url;
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0) return url;

        var host = uri.Host.ToLowerInvariant();
        if (!(host == "album.biliimg.com" ||
              host == "hdslb.com" ||
              host.EndsWith(".hdslb.com", StringComparison.Ordinal)))
            return url;

        var path = uri.AbsolutePath;
        if (path.Length == 0 || path.Contains('@')) return url;
        if (!PreviewExtension.IsMatch(path)) return url;

        return "https://" + host + path +
               "@" + PreviewWidth + "w_" + PreviewHeight + "h_0e.jpg";
    }

    /// <summary>这个地址是否存在比它更小的独立预览档。</summary>
    public static bool HasPreview(string? url)
        => !string.IsNullOrEmpty(url) && !string.Equals(PreviewUrl(url), url, StringComparison.Ordinal);

    /// <summary>解码前的安全尺寸检查(0/负数一律拒绝)。</summary>
    public static bool AcceptsDimensions(int width, int height)
        => width > 0 &&
           height > 0 &&
           width <= MaxDimension &&
           height <= MaxDimension &&
           (long)width * height <= MaxPixels;

    /// <summary>
    /// 显示用的解码宽度上限。返回 0 表示"原尺寸解码"(图本来就不大)。
    /// 两条约束同时生效: 单边 ≤ <see cref="PreviewMaxSide"/>, 总像素 ≤ <see cref="PreviewMaxPixels"/>。
    /// </summary>
    public static int DisplayDecodeWidth(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return 0;

        var maxSide = Math.Max(pixelWidth, pixelHeight);
        var pixels = (double)pixelWidth * pixelHeight;
        var scale = Math.Min(
            1.0,
            Math.Min(PreviewMaxSide / (double)maxSide,
                     Math.Sqrt(PreviewMaxPixels / pixels)));

        if (scale >= 1.0) return 0;
        return Math.Max(1, (int)Math.Floor(pixelWidth * scale));
    }

    /// <summary>
    /// 缩放百分比。100% = 图片按自然尺寸显示, 与"适应窗口"是两件事。
    /// <paramref name="renderedWidth"/> 是布局后的显示宽(Uniform 已经缩过一次),
    /// <paramref name="naturalWidth"/> 是位图的自然 DIP 宽; 两者缺失时退回变换系数。
    /// </summary>
    public static double ZoomPercent(double transformScale, double renderedWidth, double naturalWidth)
    {
        if (transformScale <= 0 || double.IsNaN(transformScale)) return 0;
        if (renderedWidth <= 0 || naturalWidth <= 0) return transformScale * 100;
        return transformScale * renderedWidth / naturalWidth * 100;
    }
}
