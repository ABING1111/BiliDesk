using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「视频正常、音频卡顿/掉线」的判定规则(2026-11-29)。
///
/// 这里锁住的是行为契约: 正常推进绝不动作、暂停/拖动的时间不算、媒体时钟也停住时让给
/// 卡顿自愈、偶发丢几个缓冲不误伤、连续故障按「重选音轨 → 重建 input → 收手」逐级升级。
/// 真实数据由播放器每秒一次的 MediaStats 采样喂进来, 所以测试直接喂秒级时间戳与计数。
/// </summary>
public class AudioHealthPolicyTests
{
    /// <summary>喂一拍"正常播放"的采样(计数都随秒数线性增长)。</summary>
    private static AudioHealthAction Step(AudioHealthPolicy p, long sec, bool eligible = true,
        int decoded = -1, int played = -1, int lost = 0)
    {
        var now = sec * 1_000;
        return p.Tick(now, eligible, hasAudio: true,
            decodedAudio: decoded >= 0 ? decoded : (int)(sec * 50),
            playedBuffers: played >= 0 ? played : (int)(sec * 50),
            lostBuffers: lost,
            mediaMs: now);
    }

    [Fact]
    public void 音频正常推进时不动作()
    {
        var p = new AudioHealthPolicy();
        for (var i = 0; i < 30; i++)
            Assert.Equal(AudioHealthAction.None, Step(p, i));

        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
        Assert.False(p.GaveUp);
        Assert.False(p.StatsUnavailable);
    }

    [Fact]
    public void 拿不到音频统计时只记录不恢复()
    {
        var p = new AudioHealthPolicy();
        for (var i = 0; i < 12; i++)
            Assert.Equal(AudioHealthAction.None, Step(p, i, decoded: 0, played: 0));

        Assert.True(p.StatsUnavailable);
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 偶发丢几个缓冲不误伤()
    {
        var p = new AudioHealthPolicy();
        Step(p, 0);
        Step(p, 1);
        // 4 秒窗口内只丢了 3 个 (< 阈值 8): 不许打断播放。
        Assert.Equal(AudioHealthAction.None, Step(p, 2, lost: 3));
        Assert.Equal(AudioHealthAction.None, Step(p, 3, lost: 3));
        Assert.Equal(AudioHealthAction.None, Step(p, 4, lost: 3));
        Assert.Equal(0, p.SoftResets);
    }

    [Fact]
    public void 持续丢缓冲按_重选音轨_重建_收手_逐级升级()
    {
        var p = new AudioHealthPolicy();
        Step(p, 0);
        Step(p, 1);
        // 丢缓冲突然放大到 20: 第 1 次用廉价手段。
        Assert.Equal(AudioHealthAction.SoftReset, Step(p, 2, lost: 20));
        Assert.Equal(1, p.SoftResets);
        Assert.Equal(AudioHealthProblem.LostBuffers, p.LastProblem);

        // 沉降期不判定。
        Assert.Equal(AudioHealthAction.None, Step(p, 3, lost: 20));
        Assert.Equal(AudioHealthAction.None, Step(p, 4, lost: 20));

        // 沉降结束后还继续丢: 该重建 input(第 1 次)。
        Assert.Equal(AudioHealthAction.None, Step(p, 5, lost: 20));
        Assert.Equal(AudioHealthAction.Rebuild, Step(p, 6, lost: 40));
        Assert.Equal(1, p.Rebuilds);

        Assert.Equal(AudioHealthAction.None, Step(p, 7, lost: 40));
        Assert.Equal(AudioHealthAction.None, Step(p, 8, lost: 40));
        // 第 2 次重建。
        Assert.Equal(AudioHealthAction.None, Step(p, 9, lost: 40));
        Assert.Equal(AudioHealthAction.Rebuild, Step(p, 10, lost: 60));
        Assert.Equal(2, p.Rebuilds);

        Assert.Equal(AudioHealthAction.None, Step(p, 11, lost: 60));
        Assert.Equal(AudioHealthAction.None, Step(p, 12, lost: 60));
        // 预算用完仍丢: 收手。
        Assert.Equal(AudioHealthAction.None, Step(p, 13, lost: 60));
        Assert.Equal(AudioHealthAction.GiveUp, Step(p, 14, lost: 80));
        Assert.True(p.GaveUp);

        // 放弃之后不再反复要动作。
        Assert.Equal(AudioHealthAction.None, Step(p, 20, lost: 200));
    }

    [Fact]
    public void 音频计数停住而时钟在走时恢复()
    {
        var p = new AudioHealthPolicy();
        Step(p, 0);
        Step(p, 1);
        // 计数冻在 (50,50), 媒体时钟继续走。
        for (var sec = 2; sec <= 7; sec++)
        {
            var action = Step(p, sec, decoded: 50, played: 50);
            if (sec < 7) Assert.Equal(AudioHealthAction.None, action);
            else Assert.Equal(AudioHealthAction.SoftReset, action);
        }
        Assert.Equal(AudioHealthProblem.Stalled, p.LastProblem);
        Assert.Equal(1, p.SoftResets);
    }

    [Fact]
    public void 媒体时钟也停住时让给卡顿自愈()
    {
        var p = new AudioHealthPolicy();
        // 音频计数与媒体时钟同时冻住: 这是"整条 input 卡了", 不归本策略管。
        for (var i = 0; i < 15; i++)
        {
            var action = p.Tick(i * 1_000L, eligible: true, hasAudio: true,
                decodedAudio: 50, playedBuffers: 50, lostBuffers: 0, mediaMs: 1_000);
            Assert.Equal(AudioHealthAction.None, action);
        }
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 暂停与拖动的时间不计入卡死()
    {
        var p = new AudioHealthPolicy();
        Step(p, 0);
        Step(p, 1);
        // 暂停 10 秒: 计数本来就不涨, 绝不能从这里开始算"卡了 5 秒"。
        for (var sec = 2; sec <= 11; sec++)
            Assert.Equal(AudioHealthAction.None, Step(p, sec, eligible: false,
                decoded: 50, played: 50));

        // 恢复后重新计时: 又过 5 秒才该动作(sec 12 重新取基线, sec 13 开始计时, sec 18 满 5 秒)。
        Assert.Equal(AudioHealthAction.None, Step(p, 12, decoded: 50, played: 50));
        for (var sec = 13; sec <= 17; sec++)
            Assert.Equal(AudioHealthAction.None, Step(p, sec, decoded: 50, played: 50));
        Assert.Equal(AudioHealthAction.SoftReset, Step(p, 18, decoded: 50, played: 50));
    }

    [Fact]
    public void 计数回退视为新input且不误报()
    {
        var p = new AudioHealthPolicy();
        Step(p, 0);
        Step(p, 1);
        // 重建/换片后计数从小数重新开始: 不能当成异常, 也不能算成卡死。
        Assert.Equal(AudioHealthAction.None, Step(p, 2, decoded: 5, played: 5));
        Assert.Equal(AudioHealthAction.None, Step(p, 3, decoded: 60, played: 60));
        Assert.Equal(AudioHealthAction.None, Step(p, 4, decoded: 110, played: 110));
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 换片复位后重新拥有预算()
    {
        var p = new AudioHealthPolicy();
        Step(p, 0);
        Step(p, 1);
        Assert.Equal(AudioHealthAction.SoftReset, Step(p, 2, lost: 20));
        Assert.Equal(1, p.SoftResets);

        p.Reset();
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
        Assert.False(p.GaveUp);

        Step(p, 10);
        Step(p, 11);
        Assert.Equal(AudioHealthAction.SoftReset, Step(p, 12, lost: 20));
        Assert.Equal(1, p.SoftResets);
    }

    [Fact]
    public void 读不到统计的拍子不会清掉恢复预算()
    {
        var p = new AudioHealthPolicy();
        Step(p, 0);
        Step(p, 1);
        Assert.Equal(AudioHealthAction.SoftReset, Step(p, 2, lost: 20));
        Assert.Equal(1, p.SoftResets);

        // 重建途中读不到统计: 只清判定窗口, 次数不能还回去。
        for (var i = 0; i < 10; i++) p.OnCannotSample();

        Assert.Equal(1, p.SoftResets);
    }

    [Fact]
    public void 没有音轨时不判定()
    {
        var p = new AudioHealthPolicy();
        for (var i = 0; i < 20; i++)
        {
            var action = p.Tick(i * 1_000L, eligible: true, hasAudio: false,
                decodedAudio: 0, playedBuffers: 0, lostBuffers: 0, mediaMs: i * 1_000L);
            Assert.Equal(AudioHealthAction.None, action);
        }
        Assert.Equal(0, p.SoftResets);
        Assert.False(p.StatsUnavailable);
    }
}
