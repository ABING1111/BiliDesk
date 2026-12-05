using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 直播缓冲档位与断流记账(2026-12-05)。
///
/// 锁住的核心契约:
///   ① <c>:live-caching</c> 有**自己**的档位与夹取范围 —— 不复用设置页那对 300~3000,
///      否则"断流后加深 1000ms"会被上限夹掉, 自适应等于白做;
///   ② 断流记账按 host 归因, 窗口内 2 次才加深(1 次可能只是切源/节点轮换);
///   ③ 记账表会顺手清掉过期 host(长时间运行不该让 host 种类无限增长)。
/// </summary>
public class BufferPolicyLiveTests
{
    private static string Host(string name) => $"https://{name}.bilivideo.com/live/1.flv?expires=1";

    [Fact]
    public void 自动档比network_caching那一档更深()
    {
        var url = Host("auto-basic");
        // 没有断流记录: 自动档 3000(直播的 network-caching 自动档是 2000)
        Assert.Equal(3_000, BufferPolicy.ResolveLiveCaching(url, userMs: 1000, auto: true));
    }

    [Fact]
    public void 手动档有保底()
    {
        var url = Host("manual-floor");
        Assert.Equal(2_000, BufferPolicy.ResolveLiveCaching(url, userMs: 300, auto: false));
        Assert.Equal(2_500, BufferPolicy.ResolveLiveCaching(url, userMs: 2_500, auto: false));
    }

    [Fact]
    public void 窗口内断流两次才加深()
    {
        var url = Host("boost-twice");
        Assert.Equal(3_000, BufferPolicy.ResolveLiveCaching(url, 1000, auto: true));

        BufferPolicy.ReportLiveReconnect(url);
        // 只断一次: 可能是切源, 不加深
        Assert.Equal(3_000, BufferPolicy.ResolveLiveCaching(url, 1000, auto: true));

        BufferPolicy.ReportLiveReconnect(url);
        // 两次: 像线路劣化 ⇒ 加深 1000, 且**不能**被设置页的 3000 上限夹掉
        Assert.Equal(4_000, BufferPolicy.ResolveLiveCaching(url, 1000, auto: true));
    }

    [Fact]
    public void 断流记账按host归因()
    {
        var bad = Host("attr-bad");
        var good = Host("attr-good");
        BufferPolicy.ReportLiveReconnect(bad);
        BufferPolicy.ReportLiveReconnect(bad);

        Assert.Equal(4_000, BufferPolicy.ResolveLiveCaching(bad, 1000, auto: true));
        // 另一条线路没断过, 不该被牵连
        Assert.Equal(3_000, BufferPolicy.ResolveLiveCaching(good, 1000, auto: true));
    }

    [Fact]
    public void 非http地址不记账()
    {
        BufferPolicy.ReportLiveReconnect("不是地址");
        BufferPolicy.ReportLiveReconnect(null);
        Assert.Equal(3_000, BufferPolicy.ResolveLiveCaching("不是地址", 1000, auto: true));
    }

    [Fact]
    public void 记账表统计的是不同host的个数()
    {
        var before = BufferPolicy.TrackedHostCount;
        BufferPolicy.ReportLiveReconnect(Host("count-1"));
        BufferPolicy.ReportLiveReconnect(Host("count-1"));   // 同一个 host 不新增条目
        BufferPolicy.ReportLiveReconnect(Host("count-2"));
        Assert.Equal(before + 2, BufferPolicy.TrackedHostCount);
    }
}
