using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BiliDesk.Services;

/// <summary>这条媒体属于哪一类播放源(决定缓冲策略走哪条规则)</summary>
public enum BufferMediaKind
{
    /// <summary>DASH 双流(视频 + input-slave 挂音轨)</summary>
    VodDash,

    /// <summary>durl 单流(音视频合一的远端 MP4)</summary>
    VodSingle,

    /// <summary>「听视频」的 DASH 音轨单流(只有声音, 码率比视频低一到两个数量级)</summary>
    ListenAudio,

    /// <summary>直播(持续流, 没有"预读完了就播"的概念)</summary>
    Live,
}

/// <summary>
/// 网络缓冲(:network-caching)的统一决策点(2026-11-01 新增)。
///
/// ★ 为什么要有它: 之前缓冲值散在三处、各写各的 ——
///   · 点播: <c>BuildMedia</c> 加媒体级 <c>:network-caching=用户设置</c>;
///   · 直播: <c>PlayLive</c> 硬编码 2000(与设置页完全脱钩);
///   · 全局: <c>VlcCore</c> 用用户设置兜底(没有媒体选项的路径)。
///   三处迟早漂移, 而且都没有"按网络状况挑值"的能力。现在只留这一个出口。
///
/// 两条规则(与设置页「缓冲策略」对应):
///   · **手动**: 恒用用户设置的 NetworkCachingMs —— 与 2026-10-30 之前的旧行为一致,
///     用户特意调过缓冲的切到手动即可完全回到旧行为。直播仍保底 1000
///     (持续流被过早判定"卡住/结束"的代价远大于多等 0.7 秒缓冲)。
///   · **自动**(默认): 按播放源类型给固定档(直播/听视频各一档, 点播 1000ms),
///     再叠加"同一线路反复卡顿就加深"的动态补偿。
///     ★ 2026-11-21: 自动档**不再按 CDN 实测吞吐挑档** —— 测速策略已整条删除
///       (见 CdnService 顶注), 那个吞吐值不再产生, 依赖它只会让分支永远走 0 兜底。
///
/// 取值范围与设置页的夹取范围一致(300~3000, 见 SettingsStore.NetworkCachingMin/Max),
/// 自动档只是在这个范围内"挑点", 不会越界。
///
/// ★ 为什么默认开自动: 实测(探针 bd-probe-startcfix)缓冲值对**起播**几乎无影响
///   (缓存按网速灌), 真正影响的是**播放中的抗抖动余量** —— 这恰恰是"按带宽挑值"
///   最有价值的地方。风险面: 最坏情况也就是回到手动档的某个固定值。
/// </summary>
public static class BufferPolicy
{
    /// <summary>点播的自动档预读(与 2026-10-30 之前的默认值一致)</summary>
    private const int VodAutoMs = 1000;

    /// <summary>"极短片"的自动档预读封顶。短片预读太深没有意义(还没缓冲满就播完了),
    /// 由调用方按 ≤60s(ApiClient.ShortVideoRemuxThresholdMs)判出 shortVideo 后传进来。</summary>
    private const int ShortVideoCapMs = 1000;

    /// <summary>直播的自动档值。与 PlayLive 旧硬编码一致(2020ms 那套的抗抖动余量)</summary>
    private const int LiveAutoMs = 2000;

    /// <summary>手动模式下直播的保底: 低于它的手动值对持续流太激进</summary>
    private const int LiveManualFloorMs = 1000;

    /// <summary>
    /// 「听视频」音轨单流的自动档预读(2026-11-14, issue #81)。
    ///
    /// ★ 为什么单独给一档: 音轨被当成 VodSingle 时会走"实测吞吐 / 2Mbps"那套比值 ——
    ///   而音频只有 0.1~0.2Mbps, 比值轻松 ≥10, 自动档于是给它 500ms。
    ///   500ms 在"挂着听几个小时"的场景里就是一碰到 CDN 抖动立刻 underrun
    ///   (用户报的正是"听视频模式更容易卡")。音频的 2 秒缓存只有几十 KB,
    ///   拿这点内存换稳定完全不亏, 所以直接给 2000ms, 不参与带宽比值。
    /// </summary>
    private const int ListenAudioAutoMs = 2000;

    /// <summary>手动模式下「听视频」的保底: 与直播同理, 低于 1 秒对连续听太激进</summary>
    private const int ListenAudioManualFloorMs = 1000;

    /// <summary>
    /// 算这条媒体该用的 network-caching(毫秒)。
    /// </summary>
    /// <param name="kind">播放源类型</param>
    /// <param name="mediaUrl">媒体地址(只用来提取 host 做卡顿归因; 本地路径传什么都行)</param>
    /// <param name="shortVideo">是否极短片(≤60s)。判据由调用方给(它有时长上下文, 这里没有)</param>
    /// <param name="userMs">用户设置的手动值(SettingsStore.NetworkCachingMs, 已夹取)</param>
    /// <param name="auto">是否自动档(设置页「缓冲策略」)</param>
    public static int Resolve(BufferMediaKind kind, string? mediaUrl, bool shortVideo,
        int userMs, bool auto)
    {
        if (!auto)
        {
            if (kind == BufferMediaKind.Live)
                return Math.Max(userMs, LiveManualFloorMs);
            if (kind == BufferMediaKind.ListenAudio)
                return Math.Clamp(Math.Max(userMs, ListenAudioManualFloorMs),
                    SettingsStore.NetworkCachingMinMs, SettingsStore.NetworkCachingMaxMs);
            return Math.Clamp(userMs, SettingsStore.NetworkCachingMinMs, SettingsStore.NetworkCachingMaxMs);
        }

        if (kind == BufferMediaKind.Live)
            return Math.Clamp(LiveAutoMs + StallBoostMs(mediaUrl),
                SettingsStore.NetworkCachingMinMs, SettingsStore.NetworkCachingMaxMs);

        if (kind == BufferMediaKind.ListenAudio)
            return Math.Clamp(ListenAudioAutoMs + StallBoostMs(mediaUrl),
                SettingsStore.NetworkCachingMinMs, SettingsStore.NetworkCachingMaxMs);

        // 自动点播档: 固定 1000ms(与旧默认一致), 再叠加"同线路反复卡顿"的加深补偿。
        // ★ 2026-11-21: 这里原来是"实测吞吐 / 假设码率"分四档。CDN 测速策略删除后
        //   那个吞吐值恒为 0, 四档只会永远落到同一个分支 —— 与其留一段假装在自适应的
        //   死代码, 不如把结论写实: 点播就 1000ms, 靠 StallBoostMs 应对真实抖动。
        var baseMs = VodAutoMs;

        // 极短片: 预读超过 1 秒大概率白等(还没缓冲满就播完了)
        if (shortVideo) baseMs = Math.Min(baseMs, ShortVideoCapMs);

        return Math.Clamp(baseMs + StallBoostMs(mediaUrl),
            SettingsStore.NetworkCachingMinMs, SettingsStore.NetworkCachingMaxMs);
    }

    // ------------------------------------------------------------ 卡顿自愈
    //
    // 同一条 CDN 线路短时间内反复卡顿 ⇒ 它此刻的抖动比测速时严重 ⇒ 给**后续**媒体
    // 自动加深 1000ms 预读。只影响下一条视频/下一次重建 Media, **绝不换当前在播的源**
    // —— 换源曾经踩过"跳转花屏 + 音画不同步"的坑(见 ShortVideoCache 顶注), 不再碰。

    private static readonly object StallGate = new();
    private static readonly Dictionary<string, List<long>> StallTimes = new(StringComparer.Ordinal);

    /// <summary>卡顿记录的时间窗: 60 秒内的卡顿才参与计数(再久就是另一次网络状态了)</summary>
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(60);

    /// <summary>窗口内卡顿几次才触发加深(1 次可能是偶发抖动, 2 次才像线路劣化)</summary>
    private const int StallCountToBoost = 2;

    /// <summary>触发后的预读加深量(毫秒)</summary>
    private const int StallBoostValueMs = 1000;

    /// <summary>每个 host 最多记几条(防"每 500ms 卡一次"把列表撑大)</summary>
    private const int StallRecordCap = 8;

    /// <summary>
    /// 上报一次"播放中途卡顿"。由播放器的卡顿检测(UpdateStallDetector)在弹出缓冲遮罩时调,
    /// 按 host 归因 —— 换 host 就换 CDN, 同一家 CDN 的抖动才该累加在一起。
    /// 只对点播生效(直播/本地文件不进卡顿检测), 这里不必再判。
    /// </summary>
    public static void ReportStall(string? mediaUrl)
    {
        var host = HostOf(mediaUrl);
        if (host.Length == 0) return;
        var now = Environment.TickCount64;
        lock (StallGate)
        {
            RecordLocked(StallTimes, host, now, StallWindow.TotalMilliseconds, StallRecordCap);
        }
    }

    /// <summary>这条媒体要不要加深预读(加深多少毫秒)。命中条件见 StallCountToBoost</summary>
    public static int StallBoostMs(string? mediaUrl)
    {
        var host = HostOf(mediaUrl);
        if (host.Length == 0) return 0;
        var now = Environment.TickCount64;
        lock (StallGate)
        {
            if (!StallTimes.TryGetValue(host, out var list)) return 0;
            var recent = list.Count(t => now - t <= StallWindow.TotalMilliseconds);
            return recent >= StallCountToBoost ? StallBoostValueMs : 0;
        }
    }

    // ------------------------------------------------------------ 直播缓冲(2026-12-05)
    //
    // ★ 为什么直播要单独一档: `:live-caching` 原来与 `:network-caching` 同值(自动档 2000ms),
    //   而直播**不进卡顿检测**(见 ReportStall 的说明) ⇒ StallBoostMs 恒为 0,
    //   也就是直播的缓冲永远不会自适应。VLC 自己的 live-caching 默认是 10000ms,
    //   2000ms 对"长连接 + CDN 节点轮换"的直播流偏激进。
    //
    // ★ 记账口径也不同: 点播看"卡顿", 直播看"断流重连"(直播没有"卡一下"这个可观测信号,
    //   真卡住时 libvlc 直接给 EndReached)。所以这里单独记一份, 不复用 StallTimes。

    /// <summary>直播 <c>:live-caching</c> 的自动档(比 network-caching 那一档更深)。</summary>
    private const int LiveCachingAutoMs = 3_000;

    /// <summary>手动档直播 <c>:live-caching</c> 的保底: 低于它对持续流太激进。</summary>
    private const int LiveCachingManualFloorMs = 2_000;

    /// <summary>
    /// <c>:live-caching</c> 自己的夹取范围。
    /// ★ 故意**不**复用设置页那对 300~3000(<c>NetworkCachingMinMs/MaxMs</c>):
    ///   那是给 <c>:network-caching</c> 的用户档位, 而 <c>:live-caching</c> 是另一颗旋钮
    ///   (VLC 自己的默认值是 10000ms)。套用 3000 的上限会让"断流后加深 1000ms"直接被夹掉,
    ///   等于自适应白做。
    /// </summary>
    private const int LiveCachingMinMs = 1_000;

    /// <summary><c>:live-caching</c> 的上限(见 <see cref="LiveCachingMinMs"/>)。</summary>
    private const int LiveCachingMaxMs = 10_000;

    /// <summary>直播断流记录的时间窗: 5 分钟内的断流才参与计数(比点播的 60s 宽, 断流本身更稀有)。</summary>
    private static readonly TimeSpan LiveReconnectWindow = TimeSpan.FromMinutes(5);

    /// <summary>窗口内断流几次才触发加深(1 次可能是切源/节点轮换, 2 次才像线路劣化)。</summary>
    private const int LiveReconnectCountToBoost = 2;

    /// <summary>触发后的 <c>:live-caching</c> 加深量(毫秒)。</summary>
    private const int LiveReconnectBoostValueMs = 1_000;

    /// <summary>每个 host 最多记几条。</summary>
    private const int LiveReconnectRecordCap = 8;

    private static readonly Dictionary<string, List<long>> LiveReconnectTimes = new(StringComparer.Ordinal);

    /// <summary>
    /// 上报一次直播断流重连。由播放器的 <c>ReconnectLiveAsync</c> 在重连起播前调用。
    /// 只影响**之后**新建的直播 input, 不会去动正在播的那条。
    /// </summary>
    public static void ReportLiveReconnect(string? mediaUrl)
    {
        var host = HostOf(mediaUrl);
        if (host.Length == 0) return;
        var now = Environment.TickCount64;
        lock (StallGate)
        {
            RecordLocked(LiveReconnectTimes, host, now, LiveReconnectWindow.TotalMilliseconds,
                LiveReconnectRecordCap);
        }
    }

    /// <summary>
    /// 这条直播线路要不要加深 <c>:live-caching</c>(加深多少毫秒)。
    /// 命中条件见 <see cref="LiveReconnectCountToBoost"/>。
    /// </summary>
    public static int LiveReconnectBoostMs(string? mediaUrl)
    {
        var host = HostOf(mediaUrl);
        if (host.Length == 0) return 0;
        var now = Environment.TickCount64;
        lock (StallGate)
        {
            if (!LiveReconnectTimes.TryGetValue(host, out var list)) return 0;
            var recent = list.Count(t => now - t <= LiveReconnectWindow.TotalMilliseconds);
            return recent >= LiveReconnectCountToBoost ? LiveReconnectBoostValueMs : 0;
        }
    }

    /// <summary>
    /// 直播 <c>:live-caching</c> 该用多少毫秒(与 <see cref="Resolve"/> 的 network-caching 分开决策)。
    /// </summary>
    /// <param name="mediaUrl">直播流地址(只用来按 host 归因断流)</param>
    /// <param name="userMs">用户设置的手动值(已夹取)</param>
    /// <param name="auto">是否自动档</param>
    public static int ResolveLiveCaching(string? mediaUrl, int userMs, bool auto)
    {
        var boost = LiveReconnectBoostMs(mediaUrl);
        var baseMs = auto
            ? LiveCachingAutoMs + boost
            : Math.Max(userMs, LiveCachingManualFloorMs) + boost;

        return Math.Clamp(baseMs, LiveCachingMinMs, LiveCachingMaxMs);
    }

    // ------------------------------------------------------------ mpv 逐文件缓存选项（阶段 D）

    /// <summary>映射到 mpv 时的每秒字节预算：16 MiB/s（4K HEVC 高峰约 1.1 MB/s，留足余量）。</summary>
    public const long MpvBytesPerSecond = 16L * 1024 * 1024;

    /// <summary>mpv 缓存字节预算的下限（预读下限 300ms 也保留 5 MiB）。</summary>
    public const long MpvMinBytes = 5L * 1024 * 1024;

    /// <summary>mpv 缓存字节预算的上限（直播预读上限 10s 对应 160 MiB）。</summary>
    public const long MpvMaxBytes = 160L * 1024 * 1024;

    /// <summary>
    /// 把 <see cref="Resolve"/> / <see cref="ResolveLiveCaching"/> 算出的"预读缓存(毫秒)"翻译成
    /// mpv 的逐文件缓存选项（键为 mpv 选项名，由 <c>MpvPlayerEngine.Load</c> 经
    /// <c>options/&lt;name&gt;</c> 写入；每次 Load 都写全，覆盖粘性值）。
    ///
    /// 映射口径（2026-12-19, 阶段 D）：
    ///   · 点播/聆听：<see cref="Resolve"/> 的毫秒值；直播：<see cref="ResolveLiveCaching"/>（含断流加深）；
    ///   · <c>demuxer-readahead-secs</c> = 预读毫秒 / 1000（秒，最多 3 位小数）；
    ///   · <c>demuxer-max-bytes</c> = 预读毫秒 × 16 MiB/s（夹在 [5 MiB, 160 MiB]），
    ///     避免只调时长不设字节上限导致大码率 4K 被默认 150 MiB 上限以外的因素干扰；
    ///   · <c>cache=yes</c>：这三类都是网络流，显式开启 mpv 缓存（与引擎 EnableCache 默认一致）。
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildMpvCacheOptions(BufferMediaKind kind,
        string? mediaUrl, bool shortVideo, int userMs, bool auto)
    {
        var ms = kind == BufferMediaKind.Live
            ? ResolveLiveCaching(mediaUrl, userMs, auto)
            : Resolve(kind, mediaUrl, shortVideo, userMs, auto);
        var seconds = (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        var bytes = Math.Clamp((long)ms * MpvBytesPerSecond / 1000, MpvMinBytes, MpvMaxBytes);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cache"] = "yes",
            ["demuxer-readahead-secs"] = seconds,
            ["demuxer-max-bytes"] = bytes.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// 当前被记账的 host 数(诊断/单测用)。
    /// ★ 为什么要盯它: 这两张表是**进程级 static**, key 是 CDN host, 原来只写不删 ——
    ///   长时间运行 + 线路频繁轮换时条目会一路涨(每个 host 最多 8 条时间戳, 但 host 种类无上限)。
    /// </summary>
    public static int TrackedHostCount
    {
        get { lock (StallGate) return StallTimes.Count + LiveReconnectTimes.Count; }
    }

    /// <summary>两张记账表加起来超过这么多就顺手清一次过期 host。</summary>
    private const int MaxTrackedHosts = 32;

    /// <summary>记一条时间戳, 并在表变大时清掉"窗口内一条都没有"的 host。</summary>
    private static void RecordLocked(Dictionary<string, List<long>> map, string host, long now,
        double windowMs, int cap)
    {
        if (!map.TryGetValue(host, out var list))
        {
            list = new List<long>();
            map[host] = list;
        }
        list.Add(now);
        list.RemoveAll(t => now - t > windowMs);
        if (list.Count > cap) list.RemoveRange(0, list.Count - cap);

        // 表变大时顺手清一次: 只清"窗口内一条都没有"的 host, 正在计数的那些不受影响。
        if (StallTimes.Count + LiveReconnectTimes.Count <= MaxTrackedHosts) return;
        PruneExpiredHostsLocked(StallTimes, now, StallWindow.TotalMilliseconds);
        PruneExpiredHostsLocked(LiveReconnectTimes, now, LiveReconnectWindow.TotalMilliseconds);
    }

    private static void PruneExpiredHostsLocked(Dictionary<string, List<long>> map, long now, double windowMs)
    {
        List<string>? dead = null;
        foreach (var kv in map)
        {
            var alive = false;
            foreach (var t in kv.Value)
                if (now - t <= windowMs) { alive = true; break; }
            if (!alive) (dead ??= new List<string>()).Add(kv.Key);
        }
        if (dead == null) return;
        foreach (var key in dead) map.Remove(key);
    }

    /// <summary>从媒体地址提取 host(非 http / 解析失败都返回空串, 调用方按"无 host"处理)</summary>
    private static string HostOf(string? url)
    {
        if (string.IsNullOrEmpty(url) ||
            !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return "";
        try { return new Uri(url).Host; }
        catch { return ""; }
    }
}
