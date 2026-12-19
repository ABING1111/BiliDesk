using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// BufferPolicy → mpv 逐文件缓存选项映射（2026-12-19, 阶段 D）。
///
/// 锁住的口径：
///   ① 点播/聆听用 Resolve（1000 / 2000 / 手动值），直播用 ResolveLiveCaching（自动 3000 + 断流加深）；
///   ② demuxer-readahead-secs 是秒（最多 3 位小数，不变文化）—— 300ms 必须写成 0.3 而不是 300；
///   ③ demuxer-max-bytes 按 16 MiB/s 折算，夹在 [5 MiB, 160 MiB]，并显式 cache=yes。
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
    public void 自动直播_三千毫秒_断流两次后加深到四秒()
    {
        var url = Url("mpv-live-auto");
        var o1 = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal("3", o1["demuxer-readahead-secs"]);
        Assert.Equal("50331648", o1["demuxer-max-bytes"]);

        BufferPolicy.ReportLiveReconnect(url);
        BufferPolicy.ReportLiveReconnect(url);
        var o2 = BufferPolicy.BuildMpvCacheOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal("4", o2["demuxer-readahead-secs"]);
        Assert.Equal("67108864", o2["demuxer-max-bytes"]);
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
