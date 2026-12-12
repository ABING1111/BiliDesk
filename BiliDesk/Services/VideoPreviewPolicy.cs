using System;
using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 卡片"悬停自动视频预览"的纯策略(无副作用, 便于单测)。
///
/// ★ 为什么单独抽一个类: 这个功能横跨 UI(VideoCard 的鼠标事件)、网络(取 cid / playurl)、
///   原生解码(LibVLC 软渲染)三层, 一旦把阈值和判据散落在各处, 想调"悬停多久才起播""预览循环到第几秒"
///   就得翻好几个文件。这里只留常量与判断, 服务层照它执行, 测试直接钉住数值语义。
/// </summary>
public static class VideoPreviewPolicy
{
    /// <summary>
    /// 鼠标在卡片上停留多久才真正起播预览。
    ///
    /// ★ 不能一见 MouseEnter 就拉流: 用户把鼠标从屏幕一侧扫到另一侧时会横穿十几张卡片,
    ///   每一张都起一次"取详情 + 取 playurl + 起解码"会同时打出大量请求、白白占带宽和 CPU。
    /// ★ 2026-12-01 按用户反馈从 550ms 降到 350ms: 之前"要停一会儿才出来"的等待感偏长。
    ///   350ms 仍能滤掉快速划过, 又明显更跟手。真正让预览迟迟不出来的往往是后面的取流,
    ///   那一段无法靠缩短防抖消除(见 VideoPreviewService.ResolveUrlAsync 的缓存说明)。
    /// </summary>
    public const int HoverDelayMs = 350;

    /// <summary>
    /// 预览循环回起点的时间点(毫秒)。预览是"看个意思", 不是完整播放:
    /// 一直往后拉会持续耗流量, 播到 15s 回到开头循环, 既一直有画面又不会越拉越远。
    /// </summary>
    public const int LoopAfterMs = 15_000;

    /// <summary>
    /// playurl 地址的复用时长。B 站取流地址带 deadline(通常数小时), 但这里只缓存 4 分钟:
    /// 用户在首页反复扫同一批卡片时不必每次都打 view + playurl 两个接口, 又不会拿一条
    /// 早已过期的地址去起播。
    /// </summary>
    public const int UrlCacheMs = 4 * 60_000;

    /// <summary>
    /// 一次预览的最长存活时间。正常情况下鼠标一移开 <see cref="VideoPreviewService.Leave"/> 就停;
    /// 但窗口失焦/切到别的程序时 WPF 不一定补发 MouseLeave, 没有这道保险预览会一直循环耗流量。
    /// 60 秒对"看个意思"足够长, 到点自动收起。
    /// </summary>
    public const int MaxPlayMs = 60_000;

    /// <summary>
    /// 起播后多久还没来第一帧, 就判定这次预览失败并收掉。
    /// 正常情况下 DASH 分片在 2 秒左右出帧(实测长视频 360P HEVC 首帧约 2.1s); 留 8 秒是给慢线路的余量。
    /// ★ 没有这道兜底, 长视频偶发取流异常时卡片会一直停在"已挂位图但全透明"的状态,
    ///   用户看到的就是"预览一直转不出来", 而且后台还在傻等、耗流量。
    /// </summary>
    public const int FirstFrameTimeoutMs = 8_000;

    /// <summary>
    /// 软件渲染的预览帧最长边(像素)。
    ///
    /// ★ 为什么不是固定的 480×270(2026-12-12 修"竖屏视频预览被拉成横屏"):
    ///   libvlc 的 vmem 输出会把解码画面**拉伸**到我们指定的缓冲尺寸, 不认源宽高比。
    ///   以前固定给 16:9, 竖屏源(如 9:16)就被横向拉宽了一倍。现在缓冲尺寸按源宽高比
    ///   放进 <see cref="FrameMaxWidth"/>×<see cref="FrameMaxHeight"/> 的框里算, 画面不变形;
    ///   卡片再用 Stretch=Uniform 等比显示, 竖屏就是竖屏。
    /// ★ 480 对最宽的卡片仍清晰, 最坏一帧 480×480×4 ≈ 0.9MB, 与原来的 0.5MB 同量级。
    /// </summary>
    public const int FrameMaxWidth = 480;
    public const int FrameMaxHeight = 480;

    /// <summary>
    /// 把源画面按宽高比缩放进预览框, 返回 vmem 缓冲的尺寸。
    /// 边长取偶数(RV32 每像素 4 字节, 偶数宽让行宽自然对齐); 源尺寸非法时返回 (0,0)。
    /// 纯函数, 直接单测。
    /// </summary>
    public static (int Width, int Height) FitFrame(int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return (0, 0);

        var scale = Math.Min(
            (double)FrameMaxWidth / sourceWidth,
            (double)FrameMaxHeight / sourceHeight);
        var width = Math.Max(2, (int)Math.Round(sourceWidth * scale)) & ~1;
        var height = Math.Max(2, (int)Math.Round(sourceHeight * scale)) & ~1;
        return (width, height);
    }

    /// <summary>
    /// 这条卡片值不值得做预览。
    ///
    /// 排除三类:
    ///   · 直播卡片 —— 直播流是长连接, 预览会额外拉一路直播, 语义也不同;
    ///   · 列表编辑模式(Selectable) —— 此时点卡片是"勾选", 预览只会干扰;
    ///   · 没有 bvid 的条目(动态里部分残缺项) —— 取不到流。
    /// </summary>
    public static bool IsPreviewable(VideoItem? item, bool selectable)
        => item != null
           && !selectable
           && !item.IsLive
           && !string.IsNullOrWhiteSpace(item.Bvid);

    /// <summary>播放位置到了循环点没有(服务层据此把 Time 拨回 0)。</summary>
    public static bool ShouldLoop(long positionMs) => positionMs >= LoopAfterMs;

    /// <summary>这次预览是不是已经超过最长存活时间, 该自动收起了。</summary>
    public static bool ShouldAutoStop(long elapsedMs) => elapsedMs >= MaxPlayMs;

    /// <summary>起播后一直没出第一帧, 是否已经超时(服务层据此放弃这一条预览)。</summary>
    public static bool FirstFrameTimedOut(bool hasFrame, long elapsedMs)
        => !hasFrame && elapsedMs >= FirstFrameTimeoutMs;

    /// <summary>
    /// 缓存的 playurl 还新不新鲜。cachedAtTick = 0 一律视为没有缓存(与 Environment.TickCount64
    /// 的初值区分开), now 反而小于写入时刻(时钟回拨)也当失效。
    /// </summary>
    public static bool IsCacheFresh(long nowTick, long cachedAtTick, int ttlMs)
        => cachedAtTick > 0 && nowTick >= cachedAtTick && nowTick - cachedAtTick < ttlMs;

    /// <summary>
    /// playurl 缓存最多留多少条。
    ///
    /// ★★★ 为什么必须有上限(2026-12-05): <see cref="VideoPreviewService"/> 的那张表
    ///   原来**只写不删** —— 条目虽然会因为 <see cref="UrlCacheMs"/> 过期而**不再被命中**,
    ///   但过期条目本身一直留在字典里。用户"首页滑一整天/反复搜不同关键词"时,
    ///   每条见过的视频都会留下一条(含一个完整的带签名 URL 字符串)。
    ///   这是典型的"看起来有 TTL, 其实没有回收"。
    /// ★ 取 64: 一屏卡片最多几十张, 64 条足够覆盖"来回扫同一批卡片"的真实用法,
    ///   超出说明用户已经在看别的内容了, 旧地址复用价值接近 0。
    /// </summary>
    public const int UrlCacheMaxEntries = 64;

    /// <summary>缓存条目数超过这个值就该扫一次了(留一点余量, 避免每条都扫)。</summary>
    public const int UrlCacheSweepAt = UrlCacheMaxEntries + 8;

    /// <summary>条目数到没到该清理的水位。</summary>
    public static bool ShouldSweep(int count) => count > UrlCacheSweepAt;

    /// <summary>
    /// 从一批 (键, 写入时刻) 里挑出**该淘汰**的键: 先清过期的, 还不够就按最旧优先。
    ///
    /// ★ 纯函数(便于单测): 真正的字典在服务里, 但"淘汰谁"这条规则才是会写错的地方。
    /// </summary>
    /// <param name="entries">当前缓存条目(键 + 写入时刻)</param>
    /// <param name="nowTick">当前时刻</param>
    /// <param name="keep">要保留多少条</param>
    /// <returns>该删掉的键(按"先过期、再最旧"排序)</returns>
    public static List<string> PickEvictions(
        IEnumerable<(string Key, long CachedAt)> entries, long nowTick, int keep)
    {
        var all = new List<(string Key, long CachedAt)>(entries ?? Array.Empty<(string, long)>());
        var evict = new List<string>();
        if (all.Count == 0) return evict;

        // ① 过期的(不再命中, 留着纯占内存)
        var alive = new List<(string Key, long CachedAt)>(all.Count);
        foreach (var e in all)
        {
            if (IsCacheFresh(nowTick, e.CachedAt, UrlCacheMs)) alive.Add(e);
            else evict.Add(e.Key);
        }

        // ② 还超上限 ⇒ 最旧的先走
        if (keep < 0) keep = 0;
        if (alive.Count > keep)
        {
            alive.Sort((a, b) => a.CachedAt.CompareTo(b.CachedAt));
            for (var i = 0; i < alive.Count - keep; i++) evict.Add(alive[i].Key);
        }
        return evict;
    }
}
