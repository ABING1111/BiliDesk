using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「本片曾有过音频、之后 aout/音轨消失」的兜底判定(2026-12-05, issue #150)。
///
/// 锁住的行为契约: 纯静音视频绝不误伤、短暂的起播/seek 抖动不算、持续掉线才动作、
/// 廉价重建(重选音轨)优先于重建 input、预算用完收手、长期健康后能重新获得预算。
/// 真实数据由播放器每秒一次的 AudioTrackCount / Volume 采样喂进来, 所以这里直接喂秒级时间戳。
/// </summary>
public class AudioOutagePolicyTests
{
    private static AudioOutageAction Tick(AudioOutagePolicy p, long sec, int track, int vol,
        bool eligible = true, int? audioTrack = null)
        => p.Tick(sec * 1_000, eligible, track, audioTrack ?? (track > 0 ? 0 : -1), vol);

    [Fact]
    public void 音轨被丢回负一且重选失败时直接重建_input()
    {
        // 2026-12-05 现场实测的指纹: trackCount 仍=2、Volume 仍可读到值(100),
        // 但 AudioTrack 被丢回 -1, 且 HealAudioIfDead 反复 SetAudioTrack(0) 返回 False。
        // 这种"aout 还在、只是没选中音轨"的掉线, 光看 Volume/轨道数发现不了, 必须靠 AudioTrack==-1 判;
        // 而且既然重选已被证明失败, 就该直接重建 input(唯一实测能恢复的手段)。
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, Tick(p, 0, 2, 100));   // audioTrack 派生为 0(健康)
        Assert.Equal(AudioOutageAction.None, Tick(p, 1, 2, 100));

        Assert.Equal(AudioOutageAction.None, Tick(p, 2, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 3, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 4, 2, 100, audioTrack: -1));
        // 到阈值: 直接重建 input(不做无用的重选)。
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 5, 2, 100, audioTrack: -1));
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(1, p.Rebuilds);

        // 沉降后仍 -1: 第 2 次重建。
        Assert.Equal(AudioOutageAction.None, Tick(p, 6, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 7, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 8, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 9, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 10, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 11, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 12, 2, 100, audioTrack: -1));
        Assert.Equal(2, p.Rebuilds);

        // 预算用完仍 -1: 收手。
        Assert.Equal(AudioOutageAction.None, Tick(p, 13, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 14, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 15, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 16, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 17, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 18, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.GiveUp, Tick(p, 19, 2, 100, audioTrack: -1));
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(2, p.Rebuilds);
        Assert.Equal(AudioOutageAction.None, Tick(p, 20, 2, 100, audioTrack: -1));
    }

    [Fact]
    public void 纯静音视频从不动作()
    {
        var p = new AudioOutagePolicy();
        // 全程没有 aout(trackCount=0, Volume=-1): 这是"纯视频", 不是掉线。
        for (var sec = 0; sec < 30; sec++)
            Assert.Equal(AudioOutageAction.None, Tick(p, sec, 0, -1));

        Assert.False(p.SawAout);
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 起播时_aout_未就绪不误判()
    {
        var p = new AudioOutagePolicy();
        // 起播头几秒 aout 还没建好(Volume=-1), 但随后就绪 —— 不能算掉线。
        for (var sec = 0; sec < 4; sec++)
            Assert.Equal(AudioOutageAction.None, Tick(p, sec, 2, -1));

        for (var sec = 4; sec < 10; sec++)
            Assert.Equal(AudioOutageAction.None, Tick(p, sec, 2, 80));

        Assert.True(p.SawAout);
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 曾有音频后_aout_消失持续三秒则重选音轨()
    {
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, Tick(p, 0, 2, 80));
        Assert.Equal(AudioOutageAction.None, Tick(p, 1, 2, 80));

        // Volume 掉到 -1(aout 没了), 但音轨还在: 先给廉价手段。
        Assert.Equal(AudioOutageAction.None, Tick(p, 2, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 3, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 4, 2, -1));
        Assert.Equal(AudioOutageAction.SoftReset, Tick(p, 5, 2, -1));

        Assert.Equal(1, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 音轨数归零时直接重建_input()
    {
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, Tick(p, 0, 2, 80));
        Assert.Equal(AudioOutageAction.None, Tick(p, 1, 2, 80));

        // 音轨数掉到 0: 没有音轨可选, 重选音轨是空操作 ⇒ 直接重建。
        Assert.Equal(AudioOutageAction.None, Tick(p, 2, 0, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 3, 0, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 4, 0, -1));
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 5, 0, -1));

        Assert.Equal(0, p.SoftResets);
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 短时抖动不误伤()
    {
        var p = new AudioOutagePolicy();
        Tick(p, 0, 2, 80);
        Tick(p, 1, 2, 80);
        // 只丢了 1 秒又回来: 不许打断播放。
        Assert.Equal(AudioOutageAction.None, Tick(p, 2, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 3, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 4, 2, 80));
        Assert.Equal(AudioOutageAction.None, Tick(p, 5, 2, 80));

        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 过渡期的拍子不计时()
    {
        var p = new AudioOutagePolicy();
        Tick(p, 0, 2, 80);
        Tick(p, 1, 2, 80);
        // 拖动/暂停/别的自愈期间(eligible=false)哪怕 Volume 一直是 -1 也不许累计。
        for (var sec = 2; sec <= 10; sec++)
            Assert.Equal(AudioOutageAction.None, Tick(p, sec, 0, -1, eligible: false));

        // 恢复判定后要重新累计满 3 秒才动作。
        Assert.Equal(AudioOutageAction.None, Tick(p, 11, 0, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 12, 0, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 13, 0, -1));
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 14, 0, -1));
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 逐级升级_重选音轨_重建两次_收手()
    {
        var p = new AudioOutagePolicy();
        Tick(p, 0, 2, 80);
        Tick(p, 1, 2, 80);

        // 第 1 次: 廉价手段。
        Assert.Equal(AudioOutageAction.None, Tick(p, 2, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 3, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 4, 2, -1));
        Assert.Equal(AudioOutageAction.SoftReset, Tick(p, 5, 2, -1));
        Assert.Equal(1, p.SoftResets);

        // 沉降期(4s)不判定。
        Assert.Equal(AudioOutageAction.None, Tick(p, 6, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 7, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 8, 2, -1));

        // 沉降结束 + 再满 3 秒: 第 1 次重建。
        Assert.Equal(AudioOutageAction.None, Tick(p, 9, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 10, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 11, 2, -1));
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 12, 2, -1));
        Assert.Equal(1, p.Rebuilds);

        // 沉降后第 2 次重建。
        Assert.Equal(AudioOutageAction.None, Tick(p, 13, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 14, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 15, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 16, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 17, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 18, 2, -1));
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 19, 2, -1));
        Assert.Equal(2, p.Rebuilds);

        // 预算用完仍掉线: 收手(只一次)。
        Assert.Equal(AudioOutageAction.None, Tick(p, 20, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 21, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 22, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 23, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 24, 2, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 25, 2, -1));
        Assert.Equal(AudioOutageAction.GiveUp, Tick(p, 26, 2, -1));
        Assert.Equal(1, p.SoftResets);
        Assert.Equal(2, p.Rebuilds);

        // 放弃之后不再反复要动作。
        Assert.Equal(AudioOutageAction.None, Tick(p, 40, 2, -1));
    }

    [Fact]
    public void 长期健康后重新拥有预算()
    {
        var p = new AudioOutagePolicy();
        Tick(p, 0, 2, 80);
        Tick(p, 1, 2, 80);
        Tick(p, 2, 2, -1);
        Tick(p, 3, 2, -1);
        Tick(p, 4, 2, -1);
        Assert.Equal(AudioOutageAction.SoftReset, Tick(p, 5, 2, -1));
        Assert.Equal(1, p.SoftResets);

        // 沉降期 + 连续健康满 20s ⇒ 预算复位。
        for (var sec = 6; sec <= 9; sec++) Tick(p, sec, 2, 80);   // 覆盖沉降期
        for (var sec = 10; sec <= 30; sec++)
            Assert.Equal(AudioOutageAction.None, Tick(p, sec, 2, 80));
        Assert.Equal(0, p.SoftResets);   // 已复位

        // 之后**新的**独立掉线还能再救一次。
        Tick(p, 31, 2, -1);
        Tick(p, 32, 2, -1);
        Tick(p, 33, 2, -1);
        Assert.Equal(AudioOutageAction.SoftReset, Tick(p, 34, 2, -1));
        Assert.Equal(1, p.SoftResets);
    }

    [Fact]
    public void 明确告知_aout_就绪后可兜住_不到一秒就掉线()
    {
        var p = new AudioOutagePolicy();
        // 音频只响了不足 1 个采样周期就掉了, 一次都没采样到 Volume>=0 —— 靠 NoteAoutReady 兜住。
        p.NoteAoutReady();
        Assert.True(p.SawAout);

        Assert.Equal(AudioOutageAction.None, Tick(p, 0, 0, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 1, 0, -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 2, 0, -1));
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 3, 0, -1));
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 换片复位后回到未确认音频状态()
    {
        var p = new AudioOutagePolicy();
        Tick(p, 0, 2, 80);
        Tick(p, 1, 2, 80);
        Assert.True(p.SawAout);

        p.Reset();
        Assert.False(p.SawAout);
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);

        // 复位后没确认过 aout: 不动作。
        for (var sec = 0; sec < 10; sec++)
            Assert.Equal(AudioOutageAction.None, Tick(p, sec, 0, -1));
    }

    [Fact]
    public void 起播即掉轨_从未采样到选中音轨也能判掉线()
    {
        // 2026-12-16: 旧实现要求先采样到一次 _sawTrack=true 才认 trackDeselected;
        // 若音轨在第一拍每秒采样前就被丢成 -1, 会永久漏报。AudioTrackCount>1(含 Disable)
        // 本身即可证明存在真实音频 ES。
        var p = new AudioOutagePolicy();
        Assert.Equal(AudioOutageAction.None, Tick(p, 0, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 1, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.None, Tick(p, 2, 2, 100, audioTrack: -1));
        Assert.Equal(AudioOutageAction.Rebuild, Tick(p, 3, 2, 100, audioTrack: -1));
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 只有Disable项且没有任何音频证据时不误判()
    {
        // trackCount==1 不足以证明有真实音轨(不能把纯视频/无音轨误判成 trackDeselected)。
        var p = new AudioOutagePolicy();
        for (var sec = 0; sec < 8; sec++)
            Assert.Equal(AudioOutageAction.None, Tick(p, sec, 1, -1, audioTrack: -1));
        Assert.Equal(0, p.SoftResets);
        Assert.Equal(0, p.Rebuilds);
    }
}
