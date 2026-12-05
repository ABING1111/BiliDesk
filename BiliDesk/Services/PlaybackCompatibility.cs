using System.Threading;

namespace BiliDesk.Services;

/// <summary>
/// 播放兼容性开关(2026-11-22, issue #119)。
///
/// ★ 为什么需要“本次运行强制软解”这个进程级标记:
///   libvlc 3.0.24 在 NVIDIA 上会把 d3d11va 退回一个“刚好够解码器用”的内部输出池,
///   暂停再恢复后可能再也创建不出 DecoderOutputView —— 画面永久停在最后一帧、音频继续。
///   上游 3.0.25 才修, 而 NuGet 只有 3.0.24。检测到这种情况后, 我们把**接下来新建的
///   Media** 都加上 `:avcodec-hw=none`(软件解码), 这样重建能立刻恢复, 同一进程后续
///   也不会再踩同一个池缺陷。
///
/// ★ 为什么不在检测到后直接改用户设置:
///   自动切换只是应急, 软解更吃 CPU(4K/HEVC 尤其明显)。是否永久关闭硬解留给用户在
///   「设置 → 兼容性」决定; 这里只影响当前进程, 退出应用即恢复默认。
///
/// ★ 2026-12-05: 不再"一旦软解就永不复位" —— 稳定播放够久之后允许再试硬解,
///   次数有上限, 免得一次偶发冻结让整个进程的所有视频永久软解。
///   判据见 <see cref="SoftwareDecodeFallbackPolicy"/>。
/// </summary>
public static class PlaybackCompatibility
{
    private static int _forceSoftwareDecode;

    /// <summary>已经"恢复硬解后又冻住"几次(见 <see cref="SoftwareDecodeFallbackPolicy"/>)。</summary>
    private static int _retriesUsed;

    /// <summary>当前这次软解之前, 是否刚恢复过硬解(用来区分"第一次冻结"与"重试失败")。</summary>
    private static int _restoredSinceFallback;

    /// <summary>本次运行是否已经因为“画面冻结”切到软件解码</summary>
    public static bool ForceSoftwareDecode => Volatile.Read(ref _forceSoftwareDecode) != 0;

    /// <summary>已经用掉几次"恢复硬解"的重试额度(诊断/日志用)。</summary>
    public static int RetriesUsed => Volatile.Read(ref _retriesUsed);

    /// <summary>新建 Media 时是否要加 `:avcodec-hw=none`(用户设置关硬解, 或本次运行已回退)</summary>
    public static bool ShouldDisableHardwareDecoding =>
        !SettingsStore.Instance.HardwareDecodingEnabled || ForceSoftwareDecode;

    /// <summary>本次运行改用软件解码(幂等; 只在检测到画面冻结时调用)</summary>
    public static void UseSoftwareDecode()
    {
        // ★ 恢复硬解之后又冻住 ⇒ 这次回退是"重试失败", 占用一次额度;
        //   第一次冻结不算(那是缺陷本身), 否则永远等不到"再试一次"的机会。
        if (SoftwareDecodeFallbackPolicy.ShouldCountRetryFailure(
                Volatile.Read(ref _restoredSinceFallback) != 0))
        {
            Interlocked.Increment(ref _retriesUsed);
        }
        Interlocked.Exchange(ref _restoredSinceFallback, 0);
        Interlocked.Exchange(ref _forceSoftwareDecode, 1);
    }

    /// <summary>
    /// 稳定播放够久之后, 把"强制软解"撤掉、回到硬解(只影响**之后新建的 Media**)。
    /// 返回是否真的恢复了 —— 调用方据此写诊断日志。
    /// </summary>
    /// <param name="stablePlayMs">当前片源已经稳定播放了多久(毫秒)</param>
    public static bool TryRestoreHardwareDecoding(long stablePlayMs)
    {
        if (!SoftwareDecodeFallbackPolicy.ShouldRestore(
                ForceSoftwareDecode, stablePlayMs, RetriesUsed))
            return false;

        Interlocked.Exchange(ref _restoredSinceFallback, 1);
        Interlocked.Exchange(ref _forceSoftwareDecode, 0);
        return true;
    }
}
