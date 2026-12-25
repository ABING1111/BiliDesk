using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 直播缓冲欠载决策的时间轴。
///
/// 锁住的核心契约:
///   ① 短暂欠载不打扰, 到 HintAfterMs 才弹一次缓冲提示;
///   ② 一直没恢复, 到 ReconnectAfterMs 返回重连(并复位计时, 避免下一个心跳重复触发);
///   ③ 恢复/不允许处理时计时归零, 下次欠载重新计时。
/// </summary>
public class LiveBufferingPolicyTests
{
    private const long T0 = 1_000_000;

    [Fact]
    public void 短暂欠载不动()
    {
        var p = new LiveBufferingPolicy();
        Assert.Equal(LiveBufferingAction.None, p.Tick(T0, buffering: true, eligible: true));
        Assert.Equal(LiveBufferingAction.None,
            p.Tick(T0 + LiveBufferingPolicy.HintAfterMs - 1, true, true));
        Assert.False(p.HintShown);
    }

    [Fact]
    public void 到阈值先提示缓冲只提示一次()
    {
        var p = new LiveBufferingPolicy();
        p.Tick(T0, true, true);
        Assert.Equal(LiveBufferingAction.ShowBuffering,
            p.Tick(T0 + LiveBufferingPolicy.HintAfterMs, true, true));
        Assert.True(p.HintShown);
        Assert.Equal(LiveBufferingAction.None,
            p.Tick(T0 + LiveBufferingPolicy.HintAfterMs + 500, true, true));
    }

    [Fact]
    public void 持续欠载到阈值触发重连且只触发一次()
    {
        var p = new LiveBufferingPolicy();
        p.Tick(T0, true, true);
        Assert.Equal(LiveBufferingAction.Reconnect,
            p.Tick(T0 + LiveBufferingPolicy.ReconnectAfterMs, true, true));
        // 已经复位: 同一时刻再 Tick 不会连续两次要求重连
        Assert.Equal(LiveBufferingAction.None,
            p.Tick(T0 + LiveBufferingPolicy.ReconnectAfterMs, true, true));
    }

    [Fact]
    public void 恢复后重新计时()
    {
        var p = new LiveBufferingPolicy();
        p.Tick(T0, true, true);
        Assert.Equal(LiveBufferingAction.ShowBuffering,
            p.Tick(T0 + LiveBufferingPolicy.HintAfterMs, true, true));
        // 恢复了
        Assert.Equal(LiveBufferingAction.None,
            p.Tick(T0 + LiveBufferingPolicy.HintAfterMs + 100, false, true));
        Assert.False(p.IsBuffering);
        Assert.False(p.HintShown);

        // 再次欠载: 从头计时, 不会立刻当成已经超时
        var t1 = T0 + 10_000;
        Assert.Equal(LiveBufferingAction.None, p.Tick(t1, true, true));
        Assert.Equal(LiveBufferingAction.ShowBuffering,
            p.Tick(t1 + LiveBufferingPolicy.ReconnectAfterMs - 1, true, true));
    }

    [Fact]
    public void 不允许处理时不计时()
    {
        var p = new LiveBufferingPolicy();
        p.Tick(T0, true, eligible: false);
        Assert.False(p.IsBuffering);
        Assert.Equal(LiveBufferingAction.None,
            p.Tick(T0 + LiveBufferingPolicy.ReconnectAfterMs, true, eligible: true));
    }
}
