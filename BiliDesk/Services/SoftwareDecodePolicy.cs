using System;
using System.Collections.Generic;

namespace BiliDesk.Services;

/// <summary>
/// 软件解码时给 FFmpeg 的帧级解码线程封顶(2026-12-16, issue #185)。
///
/// ★ 为什么必须有这个上限:
///   `PlayMedia` 关硬解时只传了 `:avcodec-hw=none`, 没限制 `:avcodec-threads`,
///   于是 FFmpeg 按 CPU 核数自动开线程(i5-14450HX 16 逻辑核实测开 10 个帧级 worker)。
///   每个 worker 同时握着一帧待输出画面, 叠加 HEVC 较大的 DPB 参考帧占用, 会瞬间把
///   LibVLC 固定大小的 `picture_pool` 占满 —— 转储(issue #185 的 DMP)里 10 个
///   `libavcodec_plugin` 线程全部堵在 `vout_GetPicture → picture_pool_Wait`,
///   画面永不再推进, 而且这条 input 连退出都退不掉(`input_Close` 的 `vlc_join` 永不返回)。
///   这是 libvlc 3.0.24 的已知缺陷, 上游要到 3.0.25 才有改善, 我们不能等升级 ——
///   把线程数压到 4 以内即可让"同时在飞"的帧数远小于 picture_pool 容量。
///
/// ★ 为什么不是 1: 1080P HEVC 单线程软解在本机只能勉强实时, 高码率会掉帧;
///   2~4 条线程是本机能稳吃的区间, 与真实占满 picture_pool 的 10 条相比仍有余量。
///
/// ★ 为什么抽成纯静态类: 只算两个整数, 与 WPF/LibVLC 无关, 可以直接进单测
///   (见 BiliDesk.Tests/SoftwareDecodePolicyTests), 也避免阈值散落在播放/预览两处。
/// </summary>
public static class SoftwareDecodePolicy
{
    /// <summary>帧级解码线程下限(再少的机器也得留两条, 否则软解跟不上)。</summary>
    public const int MinThreads = 2;

    /// <summary>帧级解码线程上限 —— 超过这个数就离 picture_pool 耗尽太近(见类说明)。</summary>
    public const int MaxThreads = 4;

    /// <summary>
    /// 给定逻辑核数, 算出该给 FFmpeg 几条帧级解码线程。
    /// 取 `核数 / 4` 并夹在 [MinThreads, MaxThreads]: 16 核 → 4, 8 核 → 2, 4 核及以下 → 2。
    /// </summary>
    public static int ThreadCount(int processorCount)
    {
        if (processorCount <= 0) return MinThreads;
        var quarter = processorCount / 4;
        if (quarter < MinThreads) return MinThreads;
        if (quarter > MaxThreads) return MaxThreads;
        return quarter;
    }

    /// <summary>
    /// 新建 Media 时该追加的解码选项。硬解路径返回空(线程上限只对软解有意义)。
    /// ★ 顺序固定: 先关硬解再封线程 —— 与历史日志/探针的阅读习惯保持一致。
    /// </summary>
    public static IReadOnlyList<string> MediaOptions(bool disableHardwareDecoding, int processorCount)
    {
        if (!disableHardwareDecoding) return Array.Empty<string>();
        return new[]
        {
            ":avcodec-hw=none",
            ":avcodec-threads=" + ThreadCount(processorCount),
        };
    }
}
