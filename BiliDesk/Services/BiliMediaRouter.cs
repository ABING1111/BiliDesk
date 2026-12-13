using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Utils;

namespace BiliDesk.Services;

/// <summary>
/// 正文里的 B 站媒体链接 → 应用内播放/页面。
///
/// ★ 为什么单独一层: 评论区、简介、图文正文、私信分享的链接都汇到
///   <see cref="LinkLauncher.OpenInBrowser"/>, 那里只该决定"这个链接交给谁" ——
///   具体的播放器调用(还要取番剧集表、跟随短链重定向)放在这里, 入口才读得懂。
/// ★ 认不出来的一律返回 false, 由调用方回落原来的内置浏览器:
///   解析失败、接口失败、短链断网时用户至少还能看到网页, 不会"点了没反应"。
/// </summary>
public static class BiliMediaRouter
{
    /// <summary>
    /// 尝试在应用内打开一条链接。返回 true 表示已接管(播放器/内嵌页/后台解析中),
    /// 调用方不要再开浏览器。
    /// </summary>
    public static bool TryOpen(string? url, Window? owner = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        // 短链要跟一次 302 才知道指向哪里 —— 放到后台做, 不让点击卡住 UI。
        if (BiliLinkParser.IsShortLink(url))
        {
            _ = ResolveShortLinkAndOpenAsync(url, owner);
            return true;
        }

        if (!BiliLinkParser.TryParse(url, out var target)) return false;
        return Open(target, owner);
    }

    /// <summary>按解析结果选入口。返回 false = 这一条暂时打不开(调用方回落浏览器)。</summary>
    private static bool Open(BiliMediaTarget target, Window? owner)
    {
        switch (target.Kind)
        {
            case BiliMediaKind.Video:
                if (string.IsNullOrEmpty(target.Bvid)) return false;
                UiThread.Run(() => Svc.Player.PlayVideo(target.Bvid, page: target.Page));
                return true;

            case BiliMediaKind.Live:
                if (target.RoomId <= 0) return false;
                UiThread.Run(() => Svc.Player.PlayLive(target.RoomId));
                return true;

            case BiliMediaKind.BangumiSeason:
                if (target.SeasonId <= 0) return false;
                UiThread.Run(() => OpenSeasonPage(target.SeasonId, owner));
                return true;

            case BiliMediaKind.BangumiEpisode:
                if (target.EpId <= 0) return false;
                _ = OpenEpisodeAsync(target.EpId, owner);
                return true;

            default:
                return false;
        }
    }

    // ------------------------------------------------------------ 番剧

    /// <summary>
    /// ss 链接: 打开应用内的选集页(与 B 站网页一致 —— 用户点的是"这一季", 不是某一集)。
    /// </summary>
    private static void OpenSeasonPage(long seasonId, Window? owner)
    {
        var item = new BangumiItem { SeasonId = seasonId };
        if (Svc.Navigate != null)
        {
            Svc.Navigate.OpenBangumi(item);
            return;
        }

        // 导航器还没登记(启动早期/探针宿主): 退回内置浏览器, 至少能看到页面
        LinkLauncher.OpenWebBrowser("https://www.bilibili.com/bangumi/play/ss" + seasonId, owner);
    }

    /// <summary>
    /// ep 链接: 单集播放。分集表只存在于 pgc/view/web/season, 所以先按 ep_id 拉一次,
    /// 找到这一集再连同整季表一起交给播放器 —— 这样选集面板与播完连播都能用。
    /// </summary>
    private static async Task OpenEpisodeAsync(long epId, Window? owner)
    {
        try
        {
            var (ok, _, detail) = await Svc.Api.GetBangumiDetailAsync(0, epId);
            if (ok && detail != null)
            {
                BangumiEpisode? hit = null;
                foreach (var ep in detail.Episodes)
                    if (ep.EpId == epId) { hit = ep; break; }

                if (hit != null && !string.IsNullOrEmpty(hit.Bvid))
                {
                    var playlist = new BangumiPlaylist
                    {
                        SeasonId = detail.SeasonId,
                        Title = detail.Title,
                        Episodes = detail.Episodes
                    };
                    var title = string.IsNullOrEmpty(detail.Title)
                        ? hit.DisplayTitle
                        : detail.Title + " - " + hit.DisplayTitle;
                    UiThread.Run(() => Svc.Player.PlayVideo(hit.Bvid, title, playlist));
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }

        // 接口失败 / 这一集没有 bvid(未播的预告): 回落浏览器, 不让点击落空
        LinkLauncher.OpenWebBrowser("https://www.bilibili.com/bangumi/play/ep" + epId, owner);
    }

    // ------------------------------------------------------------ 短链

    /// <summary>
    /// 短链(b23.tv / bili2233.cn)专用客户端。
    ///
    /// ★ 不复用 ApiClient 的 HttpClient: 那个带 15s 超时与 B 站接口的 Cookie/指纹,
    ///   跟一次短链跳转只需要 5 秒、只认最终地址。
    /// </summary>
    private static readonly HttpClient ShortLinkHttp = CreateShortLinkHttp();

    private static HttpClient CreateShortLinkHttp()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
        return client;
    }

    /// <summary>正在解析的短链: 同一条被连点两次时只发一次请求。</summary>
    private static readonly HashSet<string> InFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>解析结果缓存(短链不会变): 同一会话里重复点击不再走网络。</summary>
    private static readonly Dictionary<string, BiliMediaTarget> Resolved = new(StringComparer.OrdinalIgnoreCase);

    private static async Task ResolveShortLinkAndOpenAsync(string url, Window? owner)
    {
        lock (InFlight)
        {
            if (!InFlight.Add(url)) return;
        }

        try
        {
            BiliMediaTarget target;
            lock (Resolved)
            {
                if (!Resolved.TryGetValue(url, out target)) target = default;
            }

            if (target.Kind == BiliMediaKind.None)
            {
                var finalUrl = await FollowRedirectAsync(url);
                if (string.IsNullOrEmpty(finalUrl)
                    || !BiliLinkParser.TryParse(finalUrl, out target)
                    || target.Kind == BiliMediaKind.None)
                {
                    // 断网 / 短链失效 / 指向的不是视频: 交回浏览器
                    LinkLauncher.OpenWebBrowser(url, owner);
                    return;
                }

                lock (Resolved)
                {
                    if (Resolved.Count > 64) Resolved.Clear();
                    Resolved[url] = target;
                }
            }

            if (!Open(target, owner))
                LinkLauncher.OpenWebBrowser(url, owner);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            LinkLauncher.OpenWebBrowser(url, owner);
        }
        finally
        {
            lock (InFlight) InFlight.Remove(url);
        }
    }

    /// <summary>跟完 302, 返回最终地址(失败返回空串)。</summary>
    private static async Task<string> FollowRedirectAsync(string url)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            // 只要最终地址, 不要正文
            using var resp = await ShortLinkHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString();
            return finalUrl ?? "";
        }
        catch
        {
            return "";
        }
    }
}
