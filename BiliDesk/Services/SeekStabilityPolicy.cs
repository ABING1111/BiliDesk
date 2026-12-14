using System.Collections.Generic;

namespace BiliDesk.Services;

/// <summary>
/// 频繁跳转的"重建止血"策略(2026-12-15, issue #171 第 3 条)。
///
/// 现象: 连续快进/快退 5 次以上后, 画面开始跳帧、声音像抽筋一样一顿一顿。
/// B 站 1080P 是 DASH 双流(视频流 + input-slave 音轨)。libvlc 对这类 fMP4 的**原地**
/// seek 是在同一条 input 上让两个 demuxer/decoder 各自重定位; 偶发对不齐时,
/// 视频按旧时钟丢帧追赶、音频被主时钟拉着丢缓冲/加速, 正是用户听到的"抽搐"。
/// 这时同一条 input 已经"脏"了, 再原地 seek 也救不回来 —— 只有重建 Media 才能让
/// 主/从两条流一起从新时钟起步(等价于用户关掉重开)。
///
/// 所以: 短时间(12 秒)内已经在原地 seek 过 4 次, 下一次跳转就不再原地 seek, 改成
/// RebuildMediaAndSeek(target) 做一次全新 input; 记录随滑动窗口自然过期, 不长期惩罚。
/// 只对 `_isReliableSeekSource == false`(挂了 input-slave 的 DASH / 听视频单流)启用:
/// 单文件合流源原地 seek 实测稳定, 不必付重建的代价。
///
/// ★ 与"合并连发 seek"的分工: PlayerWindow 在 pending 期间把新的目标压到 200ms 静默
///   后再发一次, 挡的是"键盘连按 5 下"这种同一串输入的抖动; 本策略挡的是"隔几百毫秒
///   点一下进度条, 五次都各自落地"的情形。两者都做才不会漏。
/// </summary>
public sealed class SeekStabilityPolicy
{
    /// <summary>统计窗口(毫秒): 12 秒内的连续原地跳转才视为"频繁"。</summary>
    public const long BurstWindowMs = 12_000;

    /// <summary>窗口内已原地跳转这么多次后, 下一次跳转改用重建 input。</summary>
    public const int InPlaceSeeksBeforeRebuild = 4;

    private readonly List<long> _inPlaceAt = new();

    /// <summary>窗口内已经原地 seek 过几次(诊断/单测用)。</summary>
    public int InPlaceCount(long nowMs)
    {
        Prune(nowMs);
        return _inPlaceAt.Count;
    }

    /// <summary>下一次跳转是否应当重建一条全新 input, 而不是继续原地 seek。</summary>
    public bool ShouldRebuildFresh(long nowMs)
    {
        Prune(nowMs);
        return _inPlaceAt.Count >= InPlaceSeeksBeforeRebuild;
    }

    /// <summary>记一次"已经在当前 input 上原地 seek 过"。</summary>
    public void NoteInPlaceSeek(long nowMs)
    {
        Prune(nowMs);
        _inPlaceAt.Add(nowMs);
    }

    /// <summary>换片/重建后清空记录。</summary>
    public void Reset() => _inPlaceAt.Clear();

    private void Prune(long nowMs)
    {
        // TickCount64 单调递增, 不会回绕。只保留窗口内的记录。
        for (var i = _inPlaceAt.Count - 1; i >= 0; i--)
        {
            if (nowMs - _inPlaceAt[i] > BurstWindowMs) _inPlaceAt.RemoveAt(i);
        }
    }
}
