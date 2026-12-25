using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// BufferPolicy → mpv 逐文件缓存选项映射。
///
/// 锁住的口径：
///   ① 点播/聆听用 Resolve（1000 / 2000 / 手动值），直播用 ResolveLiveCaching（自动 5000 + 断流加深）；
///   ② demuxer-readahead-secs 是秒（最多 3 位小数，不变文化）—— 300ms 必须写成 0.3 而不是 300；
///   ③ demuxer-max-bytes 按 16 MiB/s 折算，夹在 [5 MiB, 160 MiB]，并显式 cache=yes；
///   ④ 直播额外写 cache-secs / cache-pause / cache-pause-wait / cache-pause-initial，
///      避免 cache=yes 时 readahead 被默认的超大 cache-secs 架空。
/// </summary>
public class BufferPolicyMpvTests
{
    private static string Url(string host) => $"https://{host}.bilivideo.com/v/1.m4s";

    [Fact]
    public void 自动点播_默认一千毫秒()
    {
        var o = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.VodDash, Url("mpv-vod-auto"), false,
            userMs: 1000, auto: true);
        Assert.Equal("yes", o["cache"]);
        Assert.Equal("1", o["demuxer-readahead-secs"]);
        Assert.Equal("16777216", o["demuxer-max-bytes"]);
    }

    [Fact]
    public void 自动聆听_两千毫秒()
    {
        var o = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.ListenAudio, Url("mpv-listen-auto"), false,
            userMs: 1000, auto: true);
        Assert.Equal("2", o["demuxer-readahead-secs"]);
        Assert.Equal("33554432", o["demuxer-max-bytes"]);
    }

    [Fact]
    public void 自动直播_五千毫秒_断流两次后加深到六秒()
    {
        var url = Url("mpv-live-auto");
        var o1 = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal("5", o1["demuxer-readahead-secs"]);
        Assert.Equal("83886080", o1["demuxer-max-bytes"]);
        // 直播专属的缓存行为: cache-secs 把实际预读限制在目标时长, 起播前先攒 1 秒
        Assert.Equal("5", o1["cache-secs"]);
        Assert.Equal("yes", o1["cache-pause"]);
        Assert.Equal("1", o1["cache-pause-wait"]);
        Assert.Equal("yes", o1["cache-pause-initial"]);

        BufferPolicy.ReportLiveReconnect(url);
        BufferPolicy.ReportLiveReconnect(url);
        var o2 = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal("6", o2["demuxer-readahead-secs"]);
        Assert.Equal("100663296", o2["demuxer-max-bytes"]);
        Assert.Equal("6", o2["cache-secs"]);
    }

    [Fact]
    public void 点播不写直播专属缓存键()
    {
        var o = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.VodDash, Url("mpv-vod-no-live-keys"), false,
            userMs: 1000, auto: true);
        Assert.False(o.ContainsKey("cache-secs"));
        Assert.False(o.ContainsKey("cache-pause"));
        Assert.False(o.ContainsKey("cache-pause-wait"));
        Assert.False(o.ContainsKey("cache-pause-initial"));
    }

    [Fact]
    public void 手动档_小数秒与字节下限()
    {
        var o = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.VodSingle, Url("mpv-vod-manual"), false,
            userMs: 300, auto: false);
        Assert.Equal("0.3", o["demuxer-readahead-secs"]);
        Assert.Equal(BufferPolicy.MpvMinBytes.ToString(), o["demuxer-max-bytes"]);
    }

    [Fact]
    public void 手动直播_保底两秒()
    {
        var o = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.Live, Url("mpv-live-manual"), false,
            userMs: 300, auto: false);
        Assert.Equal("2", o["demuxer-readahead-secs"]);
    }
}
