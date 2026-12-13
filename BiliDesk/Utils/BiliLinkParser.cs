using System;
using System.Text.RegularExpressions;

namespace BiliDesk.Utils;

/// <summary>正文里的 B 站链接属于哪一类媒体。</summary>
public enum BiliMediaKind
{
    None = 0,
    Video,
    BangumiEpisode,
    BangumiSeason,
    Live,
}

/// <summary>
/// 一条 B 站媒体链接解析出来的播放目标。
/// <para>各字段只在该 Kind 下有值: Video 用 <see cref="Bvid"/>/<see cref="Page"/>,
/// BangumiEpisode 用 <see cref="EpId"/>, BangumiSeason 用 <see cref="SeasonId"/>,
/// Live 用 <see cref="RoomId"/>。</para>
/// </summary>
public readonly record struct BiliMediaTarget(
    BiliMediaKind Kind,
    string Bvid = "",
    int Page = 0,
    long EpId = 0,
    long SeasonId = 0,
    long RoomId = 0);

/// <summary>
/// 判断正文里的一条链接是不是"能在应用内播放"的 B 站媒体链接。
///
/// ★ 与 <see cref="LinkParser"/> 的分工: 那个只负责把纯文本切成可点的链接(认形状、补协议);
///   这里在链接已经归一化成 http/https 之后, 判断它指向哪个视频/番剧/直播间。
/// ★ 纯函数、不碰网络: 短链(b23.tv)只报"这是短链", 跟随重定向由
///   <see cref="Services.BiliMediaRouter"/> 在后台做 —— 解析规则要能被单测钉住。
/// ★ 只认 B 站自己的域名: 别的站点哪怕路径长得一样也不碰, 避免把普通网页吞进播放器。
/// </summary>
public static class BiliLinkParser
{
    /// <summary>视频页的 av 号(<c>/video/av170001</c>), BV 号交给 <see cref="UrlParser.ExtractBvid"/>。</summary>
    private static readonly Regex AvRegex =
        new(@"/video/av(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EpRegex =
        new(@"/bangumi/play/ep(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SsRegex =
        new(@"/bangumi/play/ss(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>短链域名(网页分享复制出来的那种)。</summary>
    private static readonly string[] ShortHosts = { "b23.tv", "bili2233.cn" };

    /// <summary>
    /// 这个地址是不是 B 站短链 —— 需要先跟随一次 302 才能知道它指向什么。
    /// </summary>
    public static bool IsShortLink(string? url)
    {
        if (!TryGetHost(url, out var host)) return false;
        foreach (var shortHost in ShortHosts)
            if (HostEquals(host, shortHost)) return true;
        return false;
    }

    /// <summary>
    /// 解析一条链接。命中返回 true 并给出播放目标; 不是 B 站媒体链接返回 false。
    /// </summary>
    public static bool TryParse(string? url, out BiliMediaTarget target)
    {
        target = default;
        if (!TryGetHost(url, out var host)) return false;
        if (!IsBiliHost(host)) return false;

        // 直播间: live.bilibili.com/{roomId}, 也有 /blanc/{roomId}、/h5/{roomId} 这类路径
        if (HostEquals(host, "live.bilibili.com"))
        {
            var roomId = FirstNumericSegment(PathOf(url));
            if (roomId <= 0) return false;
            target = new BiliMediaTarget(BiliMediaKind.Live, RoomId: roomId);
            return true;
        }

        var path = PathOf(url);

        var ep = EpRegex.Match(path);
        if (ep.Success && long.TryParse(ep.Groups[1].Value, out var epId) && epId > 0)
        {
            target = new BiliMediaTarget(BiliMediaKind.BangumiEpisode, EpId: epId);
            return true;
        }

        var ss = SsRegex.Match(path);
        if (ss.Success && long.TryParse(ss.Groups[1].Value, out var seasonId) && seasonId > 0)
        {
            target = new BiliMediaTarget(BiliMediaKind.BangumiSeason, SeasonId: seasonId);
            return true;
        }

        // 普通视频: 优先 BV 号(正则与播放器全链路共用一份), 老地址退回 av → bv 本地换算
        var bvid = UrlParser.ExtractBvid(url);
        if (string.IsNullOrEmpty(bvid))
        {
            var av = AvRegex.Match(path);
            if (av.Success && long.TryParse(av.Groups[1].Value, out var aid) && aid > 0)
                bvid = UrlParser.AvToBv(aid);
        }
        if (string.IsNullOrEmpty(bvid)) return false;

        // ?p=N 是分P 序号(1 起)。解析不出/越界时按 0 处理 = 第一个 P。
        var page = (int)Math.Min(int.MaxValue, UrlParser.ExtractQueryLong(url, "p"));
        if (page < 1) page = 0;

        target = new BiliMediaTarget(BiliMediaKind.Video, Bvid: bvid, Page: page);
        return true;
    }

    // ------------------------------------------------------------ 域名 / 路径

    private static bool TryGetHost([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? url, out string host)
    {
        host = "";
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        host = uri.Host;
        return host.Length > 0;
    }

    /// <summary>只放行 bilibili.com 及其子域 —— 别把 <c>notbilibili.com</c> 也认成 B 站。</summary>
    private static bool IsBiliHost(string host)
        => HostEquals(host, "bilibili.com") || host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase);

    private static bool HostEquals(string host, string expected)
        => host.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static string PathOf(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";

    /// <summary>路径里第一个纯数字段(直播间的房号在哪个子路径下都能拿到)。</summary>
    private static long FirstNumericSegment(string path)
    {
        foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(seg, out var value) && value > 0) return value;
        }
        return 0;
    }
}
