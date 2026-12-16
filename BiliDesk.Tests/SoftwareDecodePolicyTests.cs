using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 软解时的解码线程上限(2026-12-16, issue #185)。
///
/// 锁住的是**行为契约**: 线程数夹在 2~4 之间、硬解路径不加任何解码选项、
/// 软解路径同时带上 `:avcodec-hw=none` 与 `:avcodec-threads=`。
/// 这几条一旦被改回"按核数放满", issue #185 那个 picture_pool_Wait 死锁就会立刻复发。
/// </summary>
public class SoftwareDecodePolicyTests
{
    [Fact]
    public void 十六核只给四条线程()
    {
        // i5-14450HX 的 16 逻辑核: 旧行为会让 FFmpeg 自己开 10 个 worker(转储里的死锁现场)
        Assert.Equal(4, SoftwareDecodePolicy.ThreadCount(16));
    }

    [Fact]
    public void 线程数永远不超过上限()
    {
        for (var cores = 1; cores <= 256; cores++)
            Assert.InRange(SoftwareDecodePolicy.ThreadCount(cores),
                SoftwareDecodePolicy.MinThreads, SoftwareDecodePolicy.MaxThreads);
    }

    [Fact]
    public void 小核数至少留两条线程()
    {
        // 软解跟不上就会掉帧, 所以再少的机器也不能只给 1 条
        Assert.Equal(2, SoftwareDecodePolicy.ThreadCount(1));
        Assert.Equal(2, SoftwareDecodePolicy.ThreadCount(4));
        Assert.Equal(2, SoftwareDecodePolicy.ThreadCount(8));
    }

    [Fact]
    public void 拿不到核数时按最小值兜底()
    {
        Assert.Equal(SoftwareDecodePolicy.MinThreads, SoftwareDecodePolicy.ThreadCount(0));
        Assert.Equal(SoftwareDecodePolicy.MinThreads, SoftwareDecodePolicy.ThreadCount(-1));
    }

    [Fact]
    public void 硬解路径不加解码选项()
    {
        // 硬解没有"帧级多线程占满画面池"的问题, 别乱动它的线程配置
        Assert.Empty(SoftwareDecodePolicy.MediaOptions(disableHardwareDecoding: false, 16));
    }

    [Fact]
    public void 软解路径同时关硬解与封线程()
    {
        var options = SoftwareDecodePolicy.MediaOptions(disableHardwareDecoding: true, 16);
        Assert.Equal(new[] { ":avcodec-hw=none", ":avcodec-threads=4" }, options);
    }
}
