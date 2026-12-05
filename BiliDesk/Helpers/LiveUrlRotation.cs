using System;
using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// 直播流地址的线路轮换(2026-12-05 新增)。
///
/// ★ 为什么需要它: <c>getRoomPlayInfo</c> 的每个 codec 下都有一组 <c>url_info</c>
///   (主线路 + 若干备用 CDN), 而原来只取 <c>infos[0]</c> —— 一条线路劣化时
///   只能整条重连, 重连后**还是取同一条**, 于是"反复断流"变成死循环。
///   现在把全部候选带出来, 断流重连时优先换一条 **host 不同**的线路。
///
/// 纯逻辑: 不碰网络也不碰播放器, 单测直接喂地址列表断言。
/// </summary>
public static class LiveUrlRotation
{
    /// <summary>从地址里取 host(非 http / 解析失败一律返回空串, 调用方按"未知"处理)。</summary>
    public static string HostOf(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return "";
        try { return new Uri(url).Host; }
        catch { return ""; }
    }

    /// <summary>
    /// 两条地址是不是同一条线路(同一个 host)。
    /// ★ 解析不出 host 时按"不同"处理 —— 宁可多换一条, 也不要因为两个都解析失败
    ///   就认定"没有别的线路可换"。
    /// </summary>
    public static bool SameHost(string? a, string? b)
    {
        var ha = HostOf(a);
        var hb = HostOf(b);
        if (ha.Length == 0 || hb.Length == 0) return false;
        return string.Equals(ha, hb, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>轮换到下一条候选的下标(<paramref name="count"/> &lt;= 0 时恒为 0)。</summary>
    public static int NextIndex(int current, int count)
    {
        if (count <= 0) return 0;
        var next = (current + 1) % count;
        return next < 0 ? next + count : next;
    }

    /// <summary>
    /// 从 <paramref name="startIndex"/> 开始轮换, 找第一条 **host 与 <paramref name="currentUrl"/> 不同**
    /// 的候选下标; 全都相同(或候选为空)返回 -1。
    /// </summary>
    public static int FindAlternateIndex(IReadOnlyList<string> candidates, string? currentUrl, int startIndex)
    {
        if (candidates == null || candidates.Count == 0) return -1;
        var count = candidates.Count;
        for (var i = 0; i < count; i++)
        {
            var idx = ((startIndex + i) % count + count) % count;
            if (!SameHost(candidates[idx], currentUrl)) return idx;
        }
        return -1;
    }
}
