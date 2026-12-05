namespace BiliDesk.Helpers;

/// <summary>
/// 直播弹幕 WebSocket 的重连预算策略(2026-12-05 新增)。
///
/// ★ 为什么需要它: 原来 <c>LiveDanmakuService.RunAsync</c> 里的 <c>attempt</c> 计数器
///   **只增不减** —— 一场几小时的直播里累计断线超过 <see cref="MaxReconnect"/> 次,
///   弹幕就永久停了, 而且状态事件 <c>Disconnected</c> 在播放器侧被忽略, 用户完全无感。
///   "长时观看直播"恰恰是断线次数最容易攒够的场景(CDN 轮换 / 切源 / 网络抖动)。
///
/// ★ 修法: 一次连接只要**稳定存活够久**(<see cref="StableResetMs"/>), 就把预算回满 ——
///   既不会让"连上 2 秒又断"的抖动无限重连, 又让稳定看了几分钟后偶发断线还能继续救。
///   与播放器侧直播断流重连的 <c>NoteLivePlaying</c> 是同一套思路。
///
/// 抽成纯逻辑是为了能单测: 状态机(预算/退避/清零)不碰网络, 喂几组时长就能断言。
/// </summary>
public static class LiveDanmakuReconnectPolicy
{
    /// <summary>一个预算窗口内最多重连几次(超过就报 <c>Disconnected</c>, 交给用户手动重连)。</summary>
    public const int MaxReconnect = 3;

    /// <summary>重连退避(毫秒)。每次重连都要重新取 token —— token 会过期。</summary>
    public static readonly int[] BackoffMs = { 2_000, 5_000, 10_000 };

    /// <summary>
    /// 一次连接稳定存活这么久(毫秒)就把重连预算回满。
    /// ★ 取 60s: 比"连上就断"的抖动窗口长得多, 又比一场直播短得多 ——
    ///   一场几小时的直播里它会被反复清零, 预算实际上只约束"短时间内连续失败"。
    /// </summary>
    public const long StableResetMs = 60_000;

    /// <summary>
    /// 预算是否已用尽(<paramref name="attempt"/> = 当前窗口内已经重连过几次)。
    /// 初始连接时 attempt = 0, 所以它同时也是"还能再连一次"的判据。
    /// </summary>
    public static bool ShouldGiveUp(int attempt) => attempt >= MaxReconnect;

    /// <summary>这次连接存活够久吗? 够久就说明刚才那段是"稳定可用的", 预算可以回满。</summary>
    public static bool ShouldResetBudget(long connectedMs) => connectedMs >= StableResetMs;

    /// <summary>
    /// 第 <paramref name="attempt"/> 次重连前该等多久(下标越界时钉在最后一档,
    /// 免得"预算被改大"时直接抛异常)。
    /// </summary>
    public static int BackoffFor(int attempt)
    {
        if (BackoffMs.Length == 0) return 0;
        if (attempt <= 0) return BackoffMs[0];
        return attempt >= BackoffMs.Length ? BackoffMs[^1] : BackoffMs[attempt];
    }
}
