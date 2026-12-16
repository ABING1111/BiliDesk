using System;

namespace BiliDesk.Services;

/// <summary>音频掉线看门狗此刻该做什么(见 <see cref="AudioOutagePolicy"/>)</summary>
public enum AudioOutageAction
{
    /// <summary>什么都不用做(还没确认过 aout / 还没到阈值 / 正在沉降 / 过渡期)</summary>
    None,

    /// <summary>先做一次廉价重建(重选音轨), 不动 input、不动位置</summary>
    SoftReset,

    /// <summary>廉价手段没救回来: 重建一条全新 input(等价于用户「退出视频重新进入」)</summary>
    Rebuild,

    /// <summary>自动恢复预算用完仍然掉线: 收手, 交给用户</summary>
    GiveUp,
}

/// <summary>
/// 「本片确实有过音频, 之后整条音频输出(aout)突然消失」的**与 MediaStats 无关**的兜底判定
/// (2026-12-05, issue #150)。
///
/// ★ 为什么还要再加一层(现有 <see cref="AudioHealthPolicy"/> 已经用 MediaStats 判"卡顿/掉线"):
///   issue #150 报"视频正常、声音却卡一下然后彻底没有, 调音量也没用, 多发生在快速快进几次后"。
///   而 <see cref="AudioHealthPolicy"/> 依赖 <c>Media.Statistics</c> 的
///   DecodedAudio / PlayedAudioBuffers / LostAudioBuffers —— 但 B 站点播是 DASH 双流 +
///   <c>:input-slave</c> 音轨, **slave 音轨不保证把计数汇进主 Media 的统计**
///   (代码里早有这条注释, 见 PlayerWindow.UpdateAudioHealthDetector)。一旦统计拿不到,
///   那套看门狗只会记一次"统计不可用"然后**永不动作** —— 恰好在本故障最需要它的时候失明。
///
/// ★ 本类改用三个**不依赖 MediaStats、且经本仓库验证可靠**的原生读数:
///   · <c>MediaPlayer.AudioTrackCount</c>  —— 已选的音轨数; 掉到 0 = 音频 ES 没了。
///   · <c>MediaPlayer.AudioTrack</c>       —— 当前选中音轨; 掉回 <c>-1</c> = 音轨被丢回"没选"。
///     2026-12-05 现场实测: 此时 `Volume` 仍能读到值、`AudioTrackCount` 仍为 2, 且当时的
///     `HealAudioIfDead` 用硬编码 <c>SetAudioTrack(0)</c> 反复返回 **False**(0 是视频 ES 的 ID,
///     音频 ES 实为 1, 2026-12-16 已改用真实音轨 ID); 持续 3 秒仍选不回来时只有重建 input 可靠。
///   · <c>MediaPlayer.Volume</c>           —— **没有 aout 时纯原生 getter 返回 -1**
///     (见 PlayerWindow.Controls.cs 里 _volumeCache 的长注释)。这是"音频输出还在不在"的指纹。
///   ★ 特意**不用** <c>MediaPlayer.Mute</c>: 本机 LibVLCSharp 3.8 上它读数不可靠
///     (全新进程里第一个播放器读回就是 True, 置 false 也改不动, 见 PlayerWindow.Lifetime.cs), 不能当判据。
///
/// ★ 误伤防护(宁可漏救, 也不要在正常播放里反复打断画面):
///   · **先要求本片"确实出现过 aout"**(<c>Volume &gt;= 0</c> 至少被采样到一次, 或起播 Playing 时
///     由 <see cref="NoteAoutReady"/> 明确告知) —— 纯视频/未起播的 aout 未就绪阶段一律不判;
///     "曾经有过、后来没了"才是"掉线", 纯静音视频因此天然免疫。
///   · 掉线要**持续</c> <see cref="OutageAfterMs"/> 才动作(起播瞬间 Volume 短暂为 -1 是正常的)。
///   · 每次动作后进入 <see cref="SettleAfterActionMs"/> 沉降期, 新 aout 建立期间不判。
///   · 连续健康 <see cref="HealthyResetMs"/> 后复位预算, 让后续**新的**独立故障还能再救。
///
/// 纯逻辑: 不碰 WPF / 不碰 LibVLC, 单测直接喂 (nowMs, eligible, trackCount, nativeVolume) 断言。
/// </summary>
public sealed class AudioOutagePolicy
{
    /// <summary>"曾有过音频、之后掉线"要持续这么久(毫秒)才算数, 过滤起播/seek 的 aout 重建抖动。</summary>
    public const long OutageAfterMs = 3_000;

    /// <summary>一次自动恢复后的沉降期(毫秒): 新 aout 建立期间 Volume 本来就是 -1, 不能算掉线。</summary>
    public const long SettleAfterActionMs = 4_000;

    /// <summary>连续健康这么久(毫秒)后复位软重试/重建预算(与 SoftwareDecodeFallbackPolicy 同思路)。</summary>
    public const long HealthyResetMs = 20_000;

    /// <summary>同片最多做几次廉价重建(重选音轨)。</summary>
    public const int MaxSoftResets = 3;

    /// <summary>同片最多做几次完整重建(input)。</summary>
    public const int MaxRebuilds = 2;

    private bool _sawAout;      // 本片是否确认出现过 aout(Volume>=0)
    private bool _sawTrack;     // 本片是否确认出现过"有音轨且已选中"(AudioTrackCount>0 && AudioTrack>=0)
    private long _outageSince = -1;
    private long _settleUntil = -1;
    private long _healthySince = -1;
    private bool _softResetThisEpisode;
    private int _softResets;
    private int _rebuilds;
    private bool _gaveUp;

    /// <summary>本片已经做过几次廉价重建(诊断用)</summary>
    public int SoftResets => _softResets;

    /// <summary>本片已经做过几次完整重建(诊断用)</summary>
    public int Rebuilds => _rebuilds;

    /// <summary>本片是否确认出现过 aout(诊断用)</summary>
    public bool SawAout => _sawAout;

    /// <summary>彻底归零(换片 / 重新打开视频)。</summary>
    public void Reset()
    {
        _sawAout = false;
        _sawTrack = false;
        _outageSince = -1;
        _settleUntil = -1;
        _healthySince = -1;
        _softResetThisEpisode = false;
        _softResets = 0;
        _rebuilds = 0;
        _gaveUp = false;
    }

    /// <summary>
    /// 明确告知"此刻 aout 已就绪"(起播/重建时在 <c>_mp.Volume = ...</c> 写成功之后调用)。
    /// 用来兜住"音频只响了不到一个采样周期(1s)就掉了"的极端时序 —— 否则可能一次都没采样到 aout。
    /// </summary>
    public void NoteAoutReady() => _sawAout = true;

    /// <summary>
    /// 过渡期(直播 / 换片 / 暂停 / 拖动 / 其它自愈在重建)调用: 只作废判定窗口, **不动预算**。
    /// </summary>
    public void Suspend()
    {
        _outageSince = -1;
    }

    /// <summary>
    /// 心跳调用一次(与音频健康采样同频, 约每秒一次)。
    /// </summary>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    /// <param name="eligible">
    /// 此刻是否允许判定: 正在播放且非直播、不在拖动/等待 seek/换清晰度/长按倍速/别的自愈里。
    /// false 时此拍不计时, 但"是否出现过 aout"依然照记。
    /// </param>
    /// <param name="trackCount">MediaPlayer.AudioTrackCount</param>
    /// <param name="audioTrack">MediaPlayer.AudioTrack(当前选中的音轨下标; -1 = 没选/被丢回无轨道)</param>
    /// <param name="nativeVolume">MediaPlayer.Volume(无 aout 时为 -1)</param>
    public AudioOutageAction Tick(long nowMs, bool eligible, int trackCount, int audioTrack, int nativeVolume)
    {
        // 采样到 aout(Volume>=0) 或 "有音轨且已选中" 都说明本片确实有音频链(与是否为合格拍无关)。
        if (nativeVolume >= 0) _sawAout = true;
        if (trackCount > 0 && audioTrack >= 0) _sawTrack = true;

        if (_gaveUp) return AudioOutageAction.None;

        // 过渡期: 清判定窗口, 保留预算与"曾有过音频"。
        if (!eligible)
        {
            _outageSince = -1;
            return AudioOutageAction.None;
        }

        // 沉降期: 动作后新 aout 建立需要时间, 期间不判。
        if (_settleUntil > 0)
        {
            if (nowMs < _settleUntil)
            {
                _outageSince = -1;
                return AudioOutageAction.None;
            }
            _settleUntil = -1;
        }

        // 掉线判据(各自用"曾出现过"做闸, 避免起播阶段 aout/音轨尚未就绪被误判):
        //   · 曾有 aout、现在 Volume<0                      → aout 没了;
        //   · 曾有音频证据、现在 AudioTrackCount==0         → 音频 ES 没了;
        //   · 现在 AudioTrackCount>1(含 Disable)且 AudioTrack<-1 → ★ issue #150 现场指纹。
        //     ★ 2026-12-16: 第三种不再要求 _sawTrack —— 如果音轨在第一次每秒采样之前就掉了,
        //       _sawTrack 永远为 false, 原来会永久漏报。AudioTrackCount 含 Disable 项, >1
        //       本身就能证明存在真实音频 ES(纯视频 count==0 天然免疫)。
        var trackDeselected = trackCount > 1 && audioTrack == -1;

        // 从没见过任何音频链证据、也不在"有真实音轨却未选中"的指纹里: 纯视频 / 还没起播 —— 不判。
        if (!_sawAout && !_sawTrack && !trackDeselected)
        {
            _outageSince = -1;
            return AudioOutageAction.None;
        }

        var volumeLost = _sawAout && nativeVolume < 0;
        var tracksLost = (_sawTrack || _sawAout) && trackCount == 0;
        var outage = volumeLost || tracksLost || trackDeselected;
        if (!outage)
        {
            // 健康: 连续够久就复位预算(允许后续新故障再救)。
            _outageSince = -1;
            if (_healthySince < 0) _healthySince = nowMs;
            else if (nowMs - _healthySince >= HealthyResetMs)
            {
                _softResetThisEpisode = false;
                _softResets = 0;
                _rebuilds = 0;
            }
            return AudioOutageAction.None;
        }

        // 掉线中: 计时, 不足阈值先不动。
        _healthySince = -1;
        if (_outageSince < 0)
        {
            _outageSince = nowMs;
            return AudioOutageAction.None;
        }
        if (nowMs - _outageSince < OutageAfterMs) return AudioOutageAction.None;

        // 到阈值: 按预算决定动作。
        // ★ trackDeselected: 音轨被丢回 -1 已持续 3 秒 —— 心跳里的 HealAudioIfDead 已用真实
        //   音轨 ID 尝试过重选仍没回来, 再"廉价重选"没有意义 —— 直接重建 input(唯一被实测能恢复的手段)。
        // ★ 其余(trackCount==0 / aout 没了): 先试一次廉价重选, 不灵再升级重建。
        var maySoftReset = trackCount > 0 && !trackDeselected;
        if (maySoftReset && !_softResetThisEpisode && _softResets < MaxSoftResets)
        {
            _softResetThisEpisode = true;
            _softResets++;
            ArmSettle(nowMs);
            return AudioOutageAction.SoftReset;
        }

        if (_rebuilds < MaxRebuilds)
        {
            _rebuilds++;
            ArmSettle(nowMs);
            return AudioOutageAction.Rebuild;
        }

        _gaveUp = true;
        return AudioOutageAction.GiveUp;
    }

    private void ArmSettle(long nowMs)
    {
        _settleUntil = nowMs + SettleAfterActionMs;
        _outageSince = -1;
    }
}
