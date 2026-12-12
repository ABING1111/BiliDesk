using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 睡眠定时的纯逻辑(不碰 UI/播放器): 1–1440 分钟、剩余时间、到点判定。
/// 播放器窗口只负责在 Tick 里调用 <see cref="IsDue"/> 并在到期时暂停。
/// </summary>
public sealed class SleepTimerPolicy
{
    public const int MinMinutes = 1;
    public const int MaxMinutes = 1440;

    private DateTime? _deadline;

    /// <summary>是否已经到点(到点后保留, 供界面显示“定时已结束”; 重新 Start 会清掉)。</summary>
    public bool Elapsed { get; private set; }

    public bool Active => _deadline != null;
    public DateTime? Deadline => _deadline;

    public static bool IsValidMinutes(int minutes)
        => minutes is >= MinMinutes and <= MaxMinutes;

    /// <summary>从 now 开始计时。非法分钟数返回 false, 不改动已有定时。</summary>
    public bool Start(DateTime now, int minutes)
    {
        if (!IsValidMinutes(minutes)) return false;
        _deadline = now.AddMinutes(minutes);
        Elapsed = false;
        return true;
    }

    public void Cancel()
    {
        _deadline = null;
        Elapsed = false;
    }

    /// <summary>剩余时间; 没有活动定时返回 null, 已过期返回 0。</summary>
    public TimeSpan? Remaining(DateTime now)
    {
        if (_deadline is not { } deadline) return null;
        var left = deadline - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>到点则清掉截止时间并置 <see cref="Elapsed"/>; 调用方据此暂停播放。</summary>
    public bool IsDue(DateTime now)
    {
        if (_deadline is not { } deadline || now < deadline) return false;
        _deadline = null;
        Elapsed = true;
        return true;
    }

    /// <summary>用户看到“定时已结束”后可以再次设置; 清掉提示态。</summary>
    public void AcknowledgeElapsed() => Elapsed = false;
}
