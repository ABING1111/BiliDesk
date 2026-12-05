namespace BiliDesk.Helpers;

/// <summary>
/// 播放期间的内存回收闸门(2026-12-05 新增)。
///
/// ★ 为什么需要它: <c>MainWindow</c> 的两条空闲回收路径原本都有
///   <c>if (VlcCore.HasLivePlayers) return;</c> —— 只要有播放器窗口活着就**完全不回收**,
///   于是连续看几小时视频/直播时内存只涨不落(封面位图、弹幕列表、评论树、解码缓冲
///   全靠终结器, 不主动收就一直躺着)。
///
/// ★ 为什么播放期只能走"温和"路径: 阻塞式 GC + 压缩 LOH + 交还工作集会停住 UI 上百毫秒,
///   播放中就是一次可见卡顿; 而 <see cref="MemoryTrim.RequestTrim"/> 那条是后台并发回收,
///   UI 线程不参与, 代价只是 LOH 碎片留到下次关窗再收拾。
///
/// ★ 闸门比切页那条(96MB)更保守: 256MB + 5 分钟冷却 —— 长时间播放里"回收太勤"比
///   "晚一点收"伤害更大(每次 gen2 都要跟解码/渲染抢 CPU)。
///
/// 纯逻辑: 单测喂(当前 tick, 上次回收 tick, 私有内存, 基线)四元组断言。
/// </summary>
public static class MemoryTrimPolicy
{
    /// <summary>距上次回收之后私有内存又涨了这么多, 播放期才值得再收一次。</summary>
    public const long PlaybackThresholdBytes = 256L * 1024 * 1024;

    /// <summary>两次播放期回收之间至少隔这么久(毫秒)。</summary>
    public const int PlaybackCooldownMs = 5 * 60_000;

    /// <summary>
    /// 现在该不该做一次播放期温和回收。
    /// </summary>
    /// <param name="nowTick">当前 <c>Environment.TickCount64</c></param>
    /// <param name="lastTrimTick">上一次播放期回收的时刻(0 = 从没回收过)</param>
    /// <param name="privateBytes">当前进程私有内存(0 = 拿不到, 按放行处理)</param>
    /// <param name="baselineBytes">上一次真正回收完成时的私有内存(0 = 没有基线, 按放行处理)</param>
    public static bool ShouldPlaybackTrim(long nowTick, long lastTrimTick, long privateBytes, long baselineBytes)
    {
        // 冷却: 防止长时播放里反复触发 gen2。
        if (lastTrimTick != 0 && nowTick - lastTrimTick < PlaybackCooldownMs) return false;

        // 内存闸门: 涨得不够多就不值得收(拿不到数字时放行, 与温和路径的约定一致)。
        if (privateBytes > 0 && baselineBytes > 0 &&
            privateBytes - baselineBytes < PlaybackThresholdBytes) return false;

        return true;
    }
}
