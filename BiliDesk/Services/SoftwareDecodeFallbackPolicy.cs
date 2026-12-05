namespace BiliDesk.Services;

/// <summary>
/// 「本次运行强制软解」之后, 什么时候允许**再试一次硬解**(2026-12-05 新增)。
///
/// ★ 为什么需要它: <see cref="PlaybackCompatibility"/> 原来一旦因为画面冻结切到软解
///   就**永不复位** —— 一次偶发冻结之后, 这个进程里所有视频(尤其 4K/HEVC)全程软解,
///   CPU 长期高占用, 长时间播放时风扇/掉帧都跟着来。
///
/// ★ 修法与边界:
///   · 只有**稳定播放够久**(<see cref="StablePlayMs"/>)才允许恢复 —— 刚冻完就换回去
///     只会立刻再冻一次;
///   · 恢复次数有上限(<see cref="MaxRetries"/>): 每次"恢复后又冻住"记一次失败,
///     用完就永久软解, 避免"软解↔硬解"来回抖;
///   · 恢复只影响**之后新建的 Media**(重建 / 切清晰度 / 下一条视频), 不会去动正在播的 input。
///
/// 纯逻辑: 状态机不碰播放器, 单测喂(是否软解, 稳定时长, 已用重试)三元组即可断言。
/// </summary>
public static class SoftwareDecodeFallbackPolicy
{
    /// <summary>最多允许恢复几次硬解(用完就永久软解)。</summary>
    public const int MaxRetries = 2;

    /// <summary>稳定播放这么久(毫秒)才允许再试硬解。10 分钟: 足够把"偶发冻结"和"必现缺陷"分开。</summary>
    public const long StablePlayMs = 10 * 60_000;

    /// <summary>现在能不能把"强制软解"撤掉、回到硬解。</summary>
    public static bool ShouldRestore(bool forceSoftwareDecode, long stablePlayMs, int retriesUsed)
        => forceSoftwareDecode
           && stablePlayMs >= StablePlayMs
           && retriesUsed < MaxRetries;

    /// <summary>
    /// 这次又冻住了, 要不要记一次"重试失败"。
    /// ★ 只有**恢复过之后**再冻住才算 —— 第一次冻结是缺陷本身, 不该占用重试额度。
    /// </summary>
    public static bool ShouldCountRetryFailure(bool restoredSinceFallback) => restoredSinceFallback;
}
