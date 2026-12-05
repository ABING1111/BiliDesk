using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// 长视频弹幕的**配额采样**(2026-12-05 新增)。
///
/// ★ 为什么需要它: 原来拉完所有分段后按时间排序, **从前往后填满 6000 条就 break** ——
///   几小时的长视频弹幕量轻松上万, 于是后半段**一条弹幕都没有**(用户看到的是
///   "播到一半弹幕突然绝迹")。这正是"长时间播放"才会暴露的问题。
///
/// ★ 修法两条:
///   ① 上限随视频时长放宽(<see cref="MaxForDuration"/>, 最多 <see cref="HardMax"/>);
///   ② 超过上限时**按段均分配额**(<see cref="PerSegmentQuota"/>) + 段内等间隔抽样
///      (<see cref="SampleInto"/>), 保证整条时间轴上都有弹幕, 而不是只有开头。
///
/// 纯逻辑: 不碰网络, 单测直接喂构造好的分段断言覆盖度。
/// </summary>
public static class DanmakuQuota
{
    /// <summary>短片/普通视频的条数上限(与历史行为一致)。</summary>
    public const int DefaultMax = 6_000;

    /// <summary>长视频放宽后的绝对上限(内存/排序保护: 2 万条约几 MB)。</summary>
    public const int HardMax = 20_000;

    /// <summary>时长达到这个值(秒)开始按比例放宽上限。</summary>
    public const int LongVideoSeconds = 30 * 60;

    /// <summary>
    /// 按视频时长决定条数上限: ≤30 分钟维持 6000; 之后每多 6 分钟(一个弹幕段)加 500,
    /// 封顶 <see cref="HardMax"/>。
    /// </summary>
    public static int MaxForDuration(int durationSec)
    {
        if (durationSec <= LongVideoSeconds) return DefaultMax;
        var extraSegments = (durationSec - LongVideoSeconds) / 360;
        // ★ 用 long 算: 时长取到 int.MaxValue 这种边界值时, extraSegments * 500 会溢出成负数,
        //   负数再被"大于 HardMax 就封顶"的判断放过去, 上限就变成负的了。
        var max = DefaultMax + (long)extraSegments * 500;
        return max > HardMax ? HardMax : (int)max;
    }

    /// <summary>
    /// 每个分段最多保留几条: 总上限按段数均分(至少 1 条), 尾部不饿死。
    /// ★ 段数 &lt;= 0(拿不到时长)时按 1 段处理, 即"不抽样"。
    /// </summary>
    public static int PerSegmentQuota(int max, int segmentCount)
    {
        if (max <= 0) return 0;
        if (segmentCount <= 1) return max;
        var quota = max / segmentCount;
        return quota < 1 ? 1 : quota;
    }

    /// <summary>
    /// 从一个分段里等间隔抽 <paramref name="keep"/> 条追加到 <paramref name="output"/>。
    /// ★ 调用前 <paramref name="segment"/> 必须已按时间排序(抽样才会在时间轴上均匀);
    ///   条数不超过 <paramref name="keep"/> 时原样全收。
    /// ★ 跳过空白文本, 与旧的合并逻辑一致。
    /// </summary>
    public static void SampleInto(List<RawDanmaku> segment, int keep, List<RawDanmaku> output)
    {
        if (segment == null || output == null || keep <= 0) return;

        if (segment.Count <= keep)
        {
            foreach (var d in segment)
                if (!string.IsNullOrWhiteSpace(d.Text)) output.Add(d);
            return;
        }

        // 等间隔取下标, 并且**首尾都覆盖**: i * (Count-1) / (keep-1)。
        //   · keep >= 2 时严格递增(keep <= Count ⇒ 步长 >= 1), 不会重复;
        //   · 相比"i * Count / keep"能保证最后一条也被抽到, 段尾不会成为盲区;
        //   · keep == 1 时取中点, 避免永远只抽到开头那一条。
        for (var i = 0; i < keep; i++)
        {
            var idx = keep == 1
                ? segment.Count / 2
                : (int)((long)i * (segment.Count - 1) / (keep - 1));
            if (idx >= segment.Count) idx = segment.Count - 1;
            var d = segment[idx];
            if (!string.IsNullOrWhiteSpace(d.Text)) output.Add(d);
        }
    }
}
