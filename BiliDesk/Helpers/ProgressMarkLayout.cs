using System;
using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 章节刻度在进度条上的**横向落点**(2026-12-19, 不依赖 WPF, 可直接单测)。
///
/// ★ 为什么单独抽出来: 现在有两处要画章节刻度 ——
///   控制栏进度条(带 11px 滑块行程, 用 TrackMetrics 的 offset/usable)和
///   控制栏收起时的底部进度线(整宽, offset=0, usable=宽度)。
///   两处必须守住同一条规则: 不画 0 点的第一章、挤在一起的刻度跳过,
///   否则同一个视频在两处会显示成不同的节点数量。
/// </summary>
public static class ProgressMarkLayout
{
    /// <summary>
    /// 算出每条应画出的刻度中心 X(按章节先后顺序)。
    /// </summary>
    /// <param name="chapters">已按 FromMs 升序的章节; 空/单章不画(与 HasChapters 一致)。</param>
    /// <param name="totalMs">总时长; &lt;= 0 时无法换算, 不画。</param>
    /// <param name="offset">轨道行程起点(控制栏 = 滑块半宽; 底部进度线 = 0)。</param>
    /// <param name="usable">轨道行程长度。</param>
    /// <param name="minGap">相邻刻度中心的最小间距(双色刻度外沿 5px, 留 1px 缝)。</param>
    public static IReadOnlyList<double> Compute(
        IReadOnlyList<VideoChapter>? chapters,
        long totalMs,
        double offset,
        double usable,
        double minGap)
    {
        var result = new List<double>();
        if (chapters == null || chapters.Count < 2) return result;
        if (totalMs <= 0 || !(usable > 1) || double.IsNaN(usable) || double.IsInfinity(usable))
            return result;

        var lastX = double.NegativeInfinity;
        foreach (var c in chapters)
        {
            if (c == null || c.FromMs <= 0) continue;          // 第 1 章的起点(0)不画
            var ratio = Math.Clamp(c.FromMs / (double)totalMs, 0, 1);
            var x = offset + usable * ratio;
            if (x - lastX < minGap) continue;                  // 挤在一起就跳过, 免得糊成一片
            lastX = x;
            result.Add(x);
        }
        return result;
    }
}
