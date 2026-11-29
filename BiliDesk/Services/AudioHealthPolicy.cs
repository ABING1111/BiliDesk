using System;

namespace BiliDesk.Services;

/// <summary>音频健康看门狗此刻该做什么(见 <see cref="AudioHealthPolicy"/>)</summary>
public enum AudioHealthAction
{
    /// <summary>什么都不用做(音频在正常推进 / 还没到阈值 / 正在沉降)</summary>
    None,

    /// <summary>先做一次**廉价**的音频管线重建(重选音轨 = 让 aout 重新协商), 不动 input、不动位置</summary>
    SoftReset,

    /// <summary>廉价手段没救回来: 重建一条全新 input(等价于用户「退出视频重新进入」)</summary>
    Rebuild,

    /// <summary>自动恢复预算用完仍然异常: 收手, 交给用户(并给出可操作的排查建议)</summary>
    GiveUp,
}

/// <summary>这一拍判定的异常类型(诊断日志用)</summary>
public enum AudioHealthProblem
{
    None,
    /// <summary>音频缓冲在稳定地"丢"(LostAudioBuffers 持续增长)—— 听感就是断断续续/卡顿</summary>
    LostBuffers,
    /// <summary>媒体时钟在走, 音频解码/输出计数却停住 —— 听感就是突然没声或一直卡着</summary>
    Stalled,
}

/// <summary>
/// 「视频在正常播、音频却卡顿 / 掉线」的判定(2026-11-29, 用户报"播放视频容易音频卡顿")。
///
/// ★ 为什么需要它(现有两套看门狗都盖不住这个故障):
///   · <see cref="StallRecoveryPolicy"/> 只看 `_mp.Time` 是否冻结。本故障里**视频主时钟照常推进**,
///     所以它永远不会触发; 而且它要等 10 秒才重建, 对"音频一阵阵卡"太迟。
///   · <see cref="VoutFreezePolicy"/> 只看 `DisplayedPictures`(视频出帧)。本故障恰恰是**画面正常、
///     音频异常**, 它也永远不会触发。
///   · <c>HealAudioIfDead</c> 只处理 `AudioTrack == -1`(音轨被丢回"没选"), 对"音轨选着但缓冲一直在丢 /
///     输出卡住"无能为力。
///   ⇒ 这里补上第三块: 用 VLC 的 <c>MediaStats</c> 音频计数判断"音频这条链还活着没有"。
///
/// ★ 数据来源(LibVLCSharp 3.8.0 的 MediaStats 计数, 全是 int):
///   · <c>DecodedAudio</c>         已解码音频块数
///   · <c>PlayedAudioBuffers</c>   已送进输出(真正播放)的音频缓冲数
///   · <c>LostAudioBuffers</c>     因来不及而被**丢弃**的音频缓冲数(&gt;0 就是听感上的"卡/断")
///   B 站点播是 DASH 双流 + <c>:input-slave</c> 音轨: 视频是主时钟、音频是 slave。slave 一旦被主时钟
///   甩下, 缓冲就会被丢掉(Lost 涨)或整条 aout 卡住(Played/Decoded 不涨), 而 Time 照常走 ——
///   这正好解释了"看起来画面没问题, 声音却卡 / 没声", 以及为什么"拖几下 / 退出重进"能恢复
///   (两者都会重建 slave 的解复用器与 aout)。
///
/// ★ 为什么是纯逻辑类: 阈值/沉降/预算都是"看着心跳数字做决定", 与 WPF、LibVLC 无关,
///   抽出来才能进单测(见 BiliDesk.Tests/AudioHealthPolicyTests), 也不会和 seek 看门狗、
///   卡顿自愈、画面冻结自愈在 PlayerWindow 里缠成一团。
///
/// 决策(全部以**合格采样**计, 暂停/拖动/缓冲/换清晰度的拍子不计):
///   · LostAudioBuffers 在 4 秒窗口内累计丢 ≥ 8 个  ⇒ 认定卡顿(LostBuffers)
///   · MediaStats 音频计数连续 5 秒不涨、且同期媒体时钟推进 ≥ 3 秒 ⇒ 认定卡死(Stalled)
///     二者都没有 ⇒ 什么都不做
///   · 首次命中: 先 SoftReset(重选音轨, 廉价且无副作用);
///   · 冷却后仍命中: Rebuild(重建 input, 等价"退出重进"), 同片最多 2 次;
///   · 仍命中: GiveUp(提示用户改「音频重采样 → 兼容模式」再重开视频)。
///
/// ★ 阈值刻意保守: 普通网络抖动偶尔丢一两个缓冲是常态, 绝不能因此去重建 input
///   (那反而是"没病治病")。宁可漏救一次, 也不要在正常播放里反复打断画面。
/// </summary>
public sealed class AudioHealthPolicy
{
    /// <summary>统计"丢缓冲"的滑动窗口(毫秒)。4 秒足够覆盖一次卡顿, 又不至于把偶发抖动算进来。</summary>
    public const long StutterWindowMs = 4_000;

    /// <summary>窗口内累计丢多少个音频缓冲才算"卡顿"。正常播放恒为 0; 取 8 是为了挡掉偶发的一两次。</summary>
    public const int LostBuffersToStutter = 8;

    /// <summary>音频计数连续多久不涨才算"卡死"(毫秒)。</summary>
    public const long StallAfterMs = 5_000;

    /// <summary>判定卡死时, 同期媒体时钟至少要推进多少(排除"整条 input 都停了"——那归卡顿自愈)。</summary>
    public const long MinClockAdvanceMs = 3_000;

    /// <summary>一次自动恢复后的沉降期(毫秒): 新 aout/新 input 需要时间稳定, 期间不判定。</summary>
    public const long SettleAfterActionMs = 3_000;

    /// <summary>开始播放后多久还一次音频计数都没见到, 就记"统计不可用"(只记一次, 不做恢复)。</summary>
    public const long StatsGraceMs = 8_000;

    /// <summary>音频持续正常这么久之后, 才允许对**下一次**新故障再用一次 SoftReset。</summary>
    public const long HealthyResetMs = 20_000;

    /// <summary>同片最多做几次廉价重建(重选音轨)。</summary>
    public const int MaxSoftResets = 4;

    /// <summary>同片最多做几次完整重建。</summary>
    public const int MaxRebuilds = 2;

    // ---- 滑动窗口里的 LostAudioBuffers 采样(每秒一个, 窗口 4 秒, 留 8 格足够) ----
    private const int LostRingSize = 8;
    private readonly long[] _lostAt = new long[LostRingSize];
    private readonly int[] _lostVal = new int[LostRingSize];
    private int _lostCount;

    private long _lastSampleAt = -1;
    private int _lastDecoded = -1;
    private int _lastPlayed = -1;
    private int _lastLost = -1;

    private long _stallSince = -1;
    private long _stallMediaStart = -1;
    private long _settleUntil = -1;
    private long _armedAt = -1;
    private long _healthySince = -1;
    private bool _seenAudio;
    private bool _statsUnavailable;
    private bool _gaveUp;
    private bool _softResetThisEpisode;
    private int _softResets;
    private int _rebuilds;
    private AudioHealthProblem _lastProblem = AudioHealthProblem.None;

    /// <summary>本片已经做过几次廉价重建(诊断用)</summary>
    public int SoftResets => _softResets;

    /// <summary>本片已经做过几次完整重建(诊断用)</summary>
    public int Rebuilds => _rebuilds;

    /// <summary>是否已经放弃自动恢复</summary>
    public bool GaveUp => _gaveUp;

    /// <summary>是否已确认"这份播放拿不到音频统计"(拿不到就不做任何恢复, 只记日志)</summary>
    public bool StatsUnavailable => _statsUnavailable;

    /// <summary>最近一次判定的异常类型(诊断用)</summary>
    public AudioHealthProblem LastProblem => _lastProblem;

    /// <summary>彻底归零(换片 / 重新打开视频)。</summary>
    public void Reset()
    {
        _lastSampleAt = -1;
        _lastDecoded = -1;
        _lastPlayed = -1;
        _lastLost = -1;
        _lostCount = 0;
        _stallSince = -1;
        _stallMediaStart = -1;
        _settleUntil = -1;
        _armedAt = -1;
        _healthySince = -1;
        _seenAudio = false;
        _statsUnavailable = false;
        _gaveUp = false;
        _softResetThisEpisode = false;
        _softResets = 0;
        _rebuilds = 0;
        _lastProblem = AudioHealthProblem.None;
    }

    /// <summary>
    /// 这一拍读不到统计(原生对象失效 / 正在拆解 / 无媒体): 只清"判定窗口", **不能**动恢复预算 ——
    /// 否则重建途中的几拍会把次数还回去, 变成无限重建(与 VoutFreezePolicy 同一条教训)。
    /// </summary>
    public void OnCannotSample()
    {
        ClearWindows();
        _lostCount = 0;
        _lastSampleAt = -1;
        _lastDecoded = -1;
        _lastPlayed = -1;
        _lastLost = -1;
    }

    /// <summary>
    /// 心跳调用一次(建议每秒一次, 与画面冻结采样同频)。
    /// </summary>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    /// <param name="eligible">
    /// 此刻是否**允许**判定: 正在播放、非直播、没在拖动/等待 seek/换清晰度/长按倍速,
    /// 也没有别的自愈在重建 input。false 时此拍不计时。
    /// </param>
    /// <param name="hasAudio">当前是否有一条选中的音轨(没有音轨的纯视频不该被这套判据管)</param>
    /// <param name="decodedAudio">MediaStats.DecodedAudio</param>
    /// <param name="playedBuffers">MediaStats.PlayedAudioBuffers</param>
    /// <param name="lostBuffers">MediaStats.LostAudioBuffers</param>
    /// <param name="mediaMs">当前媒体时钟(毫秒)</param>
    public AudioHealthAction Tick(long nowMs, bool eligible, bool hasAudio,
        int decodedAudio, int playedBuffers, int lostBuffers, long mediaMs)
    {
        if (_gaveUp) return AudioHealthAction.None;

        // 没有音轨(纯视频/占位): 这套判据无意义, 只清窗口, 不动预算。
        if (!hasAudio)
        {
            SuspendForGap();
            _seenAudio = false;
            return AudioHealthAction.None;
        }

        // 不合格的拍子(暂停/拖动/缓冲/换清晰度/重建中): 窗口作废, 但保留已观察到的预算。
        // ★ 暂停时间绝不能算进"音频卡了 5 秒", 否则用户暂停再恢复会被误判。
        // ★ 不更新计数基线: 中间可能换了 input(重建), 基线要等下一次合格采样重新取。
        if (!eligible)
        {
            SuspendForGap();
            return AudioHealthAction.None;
        }

        // 自动恢复后的沉降期: 新 aout / 新 input 还在起播, 音频计数本来就不会立刻涨。
        if (_settleUntil > 0)
        {
            if (nowMs < _settleUntil)
            {
                SuspendForGap();
                return AudioHealthAction.None;
            }
            _settleUntil = -1;
            _armedAt = nowMs;
        }
        if (_armedAt < 0) _armedAt = nowMs;

        // 第一次拿到统计(或刚重置/刚沉降完): 只记基线, 不判定。
        if (_lastSampleAt < 0 || _lastDecoded < 0)
        {
            if (decodedAudio > 0 || playedBuffers > 0) _seenAudio = true;
            Rebaseline(decodedAudio, playedBuffers, lostBuffers, nowMs);
            AddLostPoint(nowMs, lostBuffers);
            if (!_seenAudio && nowMs - _armedAt >= StatsGraceMs) _statsUnavailable = true;
            return AudioHealthAction.None;
        }

        // 计数回退 = 新 input(重建/换片): 重新取基线, **保留**恢复预算。
        if (decodedAudio < _lastDecoded || playedBuffers < _lastPlayed || lostBuffers < _lastLost)
        {
            ClearWindows();
            _lostCount = 0;
            Rebaseline(decodedAudio, playedBuffers, lostBuffers, nowMs);
            AddLostPoint(nowMs, lostBuffers);
            return AudioHealthAction.None;
        }

        // 还没见到音频真正起来(解码/播放计数一直是 0): 不算异常, 继续等; 超过宽限记"统计不可用"。
        if (!_seenAudio)
        {
            if (decodedAudio > 0 || playedBuffers > 0)
            {
                _seenAudio = true;
            }
            else
            {
                Rebaseline(decodedAudio, playedBuffers, lostBuffers, nowMs);
                AddLostPoint(nowMs, lostBuffers);
                if (nowMs - _armedAt >= StatsGraceMs) _statsUnavailable = true;
                return AudioHealthAction.None;
            }
        }

        AddLostPoint(nowMs, lostBuffers);

        // ---- 卡死判定: 音频计数没涨, 而媒体时钟还在走 ----
        var advanced = playedBuffers > _lastPlayed || decodedAudio > _lastDecoded;
        if (advanced)
        {
            _stallSince = -1;
            _stallMediaStart = -1;
        }
        else if (_stallSince < 0)
        {
            _stallSince = nowMs;
            _stallMediaStart = mediaMs;
        }

        var lostDelta = LostDeltaInWindow(nowMs);
        var stutter = lostDelta >= LostBuffersToStutter;
        var stalled = _stallSince >= 0
                      && nowMs - _stallSince >= StallAfterMs
                      && mediaMs - _stallMediaStart >= MinClockAdvanceMs;

        // ---- 健康记账: 音频持续正常一段时间后, 下一次新故障才允许再用廉价重建 ----
        if (!stutter && !stalled && advanced)
        {
            if (_healthySince < 0) _healthySince = nowMs;
            else if (nowMs - _healthySince >= HealthyResetMs) _softResetThisEpisode = false;
        }
        else
        {
            _healthySince = -1;
        }

        Rebaseline(decodedAudio, playedBuffers, lostBuffers, nowMs);

        if (!stutter && !stalled) return AudioHealthAction.None;

        // ---- 命中异常: 先按预算决定动作, 再清窗口/强制重取基线, 防同一段异常每拍都触发 ----
        _lastProblem = stalled ? AudioHealthProblem.Stalled : AudioHealthProblem.LostBuffers;
        ClearWindows();
        _lostCount = 0;
        _lastSampleAt = -1;

        if (!_softResetThisEpisode && _softResets < MaxSoftResets)
        {
            _softResetThisEpisode = true;
            _softResets++;
            _settleUntil = nowMs + SettleAfterActionMs;
            _armedAt = nowMs;
            return AudioHealthAction.SoftReset;
        }

        if (_rebuilds < MaxRebuilds)
        {
            _rebuilds++;
            _settleUntil = nowMs + SettleAfterActionMs;
            _armedAt = nowMs;
            return AudioHealthAction.Rebuild;
        }

        _gaveUp = true;
        return AudioHealthAction.GiveUp;
    }

    private void Rebaseline(int decodedAudio, int playedBuffers, int lostBuffers, long nowMs)
    {
        _lastDecoded = decodedAudio;
        _lastPlayed = playedBuffers;
        _lastLost = lostBuffers;
        _lastSampleAt = nowMs;
    }

    /// <summary>空档(暂停/拖动/沉降/无音轨): 清窗口并让下一次合格采样重新取基线, 不动预算。</summary>
    private void SuspendForGap()
    {
        ClearWindows();
        _lostCount = 0;
        _lastSampleAt = -1;
    }

    private void AddLostPoint(long nowMs, int lost)
    {
        // 丢掉滑出窗口的旧点
        var keepFrom = 0;
        while (keepFrom < _lostCount && nowMs - _lostAt[keepFrom] > StutterWindowMs) keepFrom++;
        if (keepFrom > 0)
        {
            Array.Copy(_lostAt, keepFrom, _lostAt, 0, _lostCount - keepFrom);
            Array.Copy(_lostVal, keepFrom, _lostVal, 0, _lostCount - keepFrom);
            _lostCount -= keepFrom;
        }

        if (_lostCount == LostRingSize)
        {
            Array.Copy(_lostAt, 1, _lostAt, 0, LostRingSize - 1);
            Array.Copy(_lostVal, 1, _lostVal, 0, LostRingSize - 1);
            _lostCount--;
        }
        _lostAt[_lostCount] = nowMs;
        _lostVal[_lostCount] = lost;
        _lostCount++;
    }

    /// <summary>窗口内最早与最新一个 LostAudioBuffers 采样之差(单点时返回 0)。</summary>
    private int LostDeltaInWindow(long nowMs)
    {
        if (_lostCount < 2) return 0;
        var first = -1;
        for (var i = 0; i < _lostCount; i++)
        {
            if (nowMs - _lostAt[i] <= StutterWindowMs) { first = i; break; }
        }
        if (first < 0 || first == _lostCount - 1) return 0;
        return _lostVal[_lostCount - 1] - _lostVal[first];
    }

    private void ClearWindows()
    {
        _stallSince = -1;
        _stallMediaStart = -1;
        _healthySince = -1;
    }
}
