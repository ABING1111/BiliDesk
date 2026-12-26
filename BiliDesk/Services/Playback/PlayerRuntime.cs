using System.Threading;

namespace BiliDesk.Services.Playback;

/// <summary>
/// 播放器运行期计数（替代旧 <c>VlcCore.HasLivePlayers/Register/Unregister/PrewarmOnDemand</c> 的对外职责）。
/// 只回答"此刻有没有活着的播放器窗口"：内存回收/工作集释放据此避让；不触碰任何原生库。
/// </summary>
public static class PlayerRuntime
{
    private static int _livePlayers;

    public static bool HasLivePlayers => Volatile.Read(ref _livePlayers) > 0;

    public static void RegisterPlayer()
    {
        Interlocked.Increment(ref _livePlayers);
        // 关窗排下的重载 GC 若还没跑，立刻取消；正在跑的 Collect 也会再检查 HasLivePlayers 并降级。
        Helpers.MemoryTrim.CancelPendingRelease();
    }

    public static void UnregisterPlayer() => Interlocked.Decrement(ref _livePlayers);

    /// <summary>libmpv 引擎按窗口惰性创建，无需预热；保留空方法让卡片悬停调用点语义不变。</summary>
    public static void PrewarmOnDemand()
    {
    }
}
