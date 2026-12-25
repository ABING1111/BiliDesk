using System;
using System.Collections.Generic;
using System.Linq;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// CDN(线路)选择。只剩两件事: 跟随服务端(默认, 不换 host)与手动指定 CDN, 两者都能屏蔽 PCDN。
/// <see cref="CdnSelectMode.Auto"/> 成员仍保留, 但只是 settings.json 的反序列化兼容。
///
/// 自动测速策略已移除: 换 host 后部分线路的持续吞吐/抖动反而更差(卡顿变多),
/// 且它引入的缓存/预热/测速报告与"能否正常播放、能否拖进度条"无关。
/// 仅保留一层不做网络探测的候选排序: 普通 CDN &gt; PCDN 托管边缘 &gt; `mcdn./pcdn.` 对等节点
/// (见 <see cref="BuildPool"/>; 对等节点连的是别人的机器, 本机连不上就会一直缓冲)。
///
/// 换 host 的边界: 同一份视频的 baseUrl/backupUrl 只有 host 不同, path 与 query(含签名)一致,
/// 所以换 host 通常有效; 但模板 host 为 `*.mcdn.bilivideo.cn` 时签名与该 host 绑死,
/// 换成任何标准 CDN 一律 403, 因此本类永远不会拿 mcdn 主机当模板(见 IsSwappableTemplate)。
/// 其它 host(`upos-sz-mirror*` / `estgoss` / `bcache` / `*.edge.mountaintoys.cn`)均可替换。
///
/// PCDN 有两种写法(也见 CdnOption): 域名带 `mcdn.` / `pcdn.`, 或伪装域名
/// `*.edge.mountaintoys.cn` —— 域名看不出特征, 靠 query 里的 `os=mcdn` 认, 只看域名会漏掉。
///
/// 不要按 host 名给线路打"不能 seek"的黑名单: 同一份签名换到任何 host, 条件 Range 全部 206,
/// 复现不出 412。真正的缺陷在重建定位上(见 PlayerWindow 的 :start-time 兜底), 与线路无关,
/// 所以本类不参与"能不能 seek"的判断。
/// </summary>
public sealed class CdnService
{
    public static CdnService Instance { get; } = new();

    private CdnService() { }

    /// <summary>
    /// 给一条媒体 URL 选线路。
    ///
    /// 返回的 URL 只换了 host(scheme/path/query 原样保留)。
    /// 保留 Task 返回值以免改动调用点签名(它从来不会真的异步等待)。
    /// </summary>
    /// <param name="url">服务端给的一条 baseUrl(作为原样回退用)</param>
    /// <param name="allCandidates">该流的全部候选(含 baseUrl 与所有 backupUrl)</param>
    public Task<string> SelectUrlAsync(string url, IReadOnlyList<string> allCandidates)
    {
        var pool = BuildPool(url, allCandidates);

        var settings = SettingsStore.Instance;
        if (settings.CdnMode == CdnSelectMode.Manual &&
            CdnOption.ById(settings.CdnManualId) is { } target &&
            TryBuildSwapped(pool, target.Host) is { } manualUrl)
        {
            return Task.FromResult(manualUrl);
        }

        // 跟随服务端(默认), 以及"手动指定但拿不到目标"时的回落。
        return Task.FromResult(pool[0]);
    }

    /// <summary>
    /// 音轨等**次要流**用的线路选择: 与视频同一条路, 不单独测速。
    ///
    /// 为什么音轨不单独挑: 它只有 0.1~0.2Mbps, 单独挑一条纯属浪费; 而且它与视频
    /// 属于同一个 input(DASH 靠 input-slave 挂进来), 用同一家 CDN 反而更稳。
    /// 音轨不需要绕开任何线路: 拖垮定位的是视频那条流的 host 替换, 不是音轨。
    /// </summary>
    public string SelectSecondaryUrl(string url, IReadOnlyList<string> allCandidates)
    {
        var pool = BuildPool(url, allCandidates);

        var settings = SettingsStore.Instance;
        if (settings.CdnMode == CdnSelectMode.Manual &&
            CdnOption.ById(settings.CdnManualId) is { } target &&
            TryBuildSwapped(pool, target.Host) is { } manualUrl)
        {
            return manualUrl;
        }

        return pool[0];
    }

    /// <summary>
    /// 组出可用的候选池: 先按「屏蔽 PCDN」过滤, 再兜底到不过滤。
    ///
    /// 过滤后一条不剩时宁可不过滤 —— 换 CDN/PCDN 偏好是锦上添花,
    /// 绝不能因为它让本来能播的视频播不了。
    /// </summary>
    private static List<string> BuildPool(string url, IReadOnlyList<string> allCandidates)
    {
        var all = new List<string>(allCandidates);
        if (all.Count == 0) all.Add(url);

        var pool = SettingsStore.Instance.BlockPcdn
            ? all.Where(u => !IsPcdn(u)).ToList()
            : new List<string>(all);
        if (pool.Count == 0) pool = new List<string>(all);

        // 同类线路保持服务端给的先后顺序(OrderBy 是稳定排序), 但把 PCDN 对等节点
        // (host 带 mcdn./pcdn., 连的是别人的机器)垫到最后。
        // 背景: B 站给部分视频(如 BV1Rd1tzqERe)的候选会全是 PCDN, 第一条
        // `xy….mcdn.bilivideo.cn:8082` 在本机直连超时, 而排在后面的
        // `*.edge.mountaintoys.cn:4483`(PCDN 托管边缘节点)能正常回 206。
        // 不过滤时它也是首选, 因为 mpv 起播卡在首条线路上不会自动换 backup。
        return pool.OrderBy(CandidateRank).ToList();
    }

    /// <summary>
    /// 候选线路的优先级(数字越小越优先):
    ///   0 = 普通 CDN(非 PCDN);
    ///   1 = PCDN 托管的边缘 HTTP 节点(如 *.edge.mountaintoys.cn, 域名看不出特征, 靠 os=mcdn 认);
    ///   2 = PCDN 对等节点(host 带 mcdn./pcdn., 如 xy….mcdn.bilivideo.cn:8082) —— 对端下线/跨网就不通。
    /// </summary>
    private static int CandidateRank(string url)
    {
        if (!IsPcdn(url)) return 0;
        return IsPeerPcdnHost(url) ? 2 : 1;
    }

    /// <summary>host 本身带 mcdn./pcdn. 的 PCDN 对等节点地址。</summary>
    private static bool IsPeerPcdnHost(string url)
    {
        var host = SafeHost(url);
        return host.Contains("mcdn.", StringComparison.OrdinalIgnoreCase) ||
               host.Contains("pcdn.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从池子里挑一个**可换模板**, 换成指定 host。
    /// 找不到可换模板(全是 mcdn)时返回 null —— 那种情况换 host 必 403(见类注释)。
    /// </summary>
    private static string? TryBuildSwapped(List<string> pool, string targetHost)
    {
        var template = pool.FirstOrDefault(IsSwappableTemplate);
        return template == null ? null : ReplaceHost(template, targetHost);
    }

    /// <summary>
    /// 这条线路能不能当"换 host 的模板"。
    ///
    /// `*.mcdn.bilivideo.cn` 的签名与该 host 绑死, 换成任何标准 CDN 都 403,
    /// 所以它不能当模板。其它 host(含伪装成 edge.* 但 os=mcdn 的那些)都可以。
    /// </summary>
    private static bool IsSwappableTemplate(string url)
    {
        var host = SafeHost(url);
        return host.Length > 0 &&
               !host.Contains("mcdn.", StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeHost(string url)
    {
        try { return new Uri(url).Host; } catch { return ""; }
    }

    /// <summary>把 URL 的 host 换成目标 CDN(路径/查询串全部保留; 统一走 https)</summary>
    public static string ReplaceHost(string url, string host)
    {
        try
        {
            return new UriBuilder(url) { Host = host, Port = -1, Scheme = "https" }.Uri.ToString();
        }
        catch
        {
            // URL 结构异常(理论上不会): 原样返回, 至少不破坏播放
            return url;
        }
    }

    /// <summary>
    /// 这条线路是不是 PCDN(点对点分发)。
    ///
    /// 两个来源都要认:
    ///   1. 域名带 `mcdn.` / `pcdn.`;
    ///   2. 伪装域名: 实测 B 站给过 `mv0bz14m.edge.mountaintoys.cn` /
    ///      `b-baacc8r65...edge.mountaintoys.cn`, 域名完全看不出 PCDN 特征,
    ///      但 query 里带 `os=mcdn`。只看域名会漏掉它们。
    /// </summary>
    public static bool IsPcdn(string url)
    {
        try
        {
            var uri = new Uri(url);
            var host = uri.Host;

            if (host.Contains("mcdn.", StringComparison.OrdinalIgnoreCase) ||
                host.Contains("pcdn.", StringComparison.OrdinalIgnoreCase))
                return true;

            var query = uri.Query;
            if (query.Length == 0) return false;

            foreach (var kv in query.TrimStart('?').Split('&'))
            {
                var eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                if (!kv[..eq].Equals("os", StringComparison.OrdinalIgnoreCase)) continue;
                if (kv[(eq + 1)..].StartsWith("mcdn", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch { return false; }
    }
}
