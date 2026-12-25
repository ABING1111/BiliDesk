using System;

namespace BiliDesk.Services;

/// <summary>直播缓冲欠载此刻该做什么(见 <see cref="LiveBufferingPolicy"/>)</summary>
public enum LiveBufferingAction
{
    /// <summary>还不到阈值 / 已经恢复 / 当前不允许处理</summary>
    None,

    /// <summary>欠载持续了一小段时间: 弹出「正在缓冲…」遮罩, 先等网络自己追上</summary>
    ShowBuffering,

    /// <summary>欠载太久: 这条直播线路大概率劣化, 交给上层自动重连并轮换线路</summary>
    Reconnect,
}

/// <summary>
/// 直播缓冲欠载的检测与自愈决策。
///
/// 为什么需要它: 直播没有总时长, 老的 <see cref="StallRecoveryPolicy"/> 靠"进度不再推进 +
/// 剩余时长"判断卡顿, 对直播用不了(直播长度恒为 0, 以前整段检测直接跳过)。
/// 而直播最常见的"卡住"是 mpv 的 <c>paused-for-cache</c>: 网络跟不上码率时播放器自己暂停等数据,
/// 不一定会立刻 EOF; 原来的实现只能干等, 既没有提示也不会换线路。
///
/// 决策时间轴(欠载持续时长):
///   0 ~ 1.2s   什么都不做(普通抖动, 让 mpv 自己缓冲回来)
///   1.2s       显示「正在缓冲…」
///   10s        仍没恢复 → 重连并优先换一条 CDN 线路
///
/// 阈值/重置都是纯逻辑, 单测直接喂时间戳断言。
/// </summary>
public sealed class LiveBufferingPolicy
{
    /// <summary>欠载持续多久才弹缓冲提示(毫秒)。</summary>
    public const long HintAfterMs = 1_200;

    /// <summary>欠载持续多久判定为线路劣化并触发重连(毫秒)。</summary>
    public const long ReconnectAfterMs = 10_000;

    private long _bufferingSince = -1;
    private bool _hintShown;

    /// <summary>这一轮欠载里是否已经弹过缓冲提示。</summary>
    public bool HintShown => _hintShown;

    /// <summary>当前是否正在累计欠载时长。</summary>
    public bool IsBuffering => _bufferingSince >= 0;

    /// <summary>
    /// 心跳调用一次。返回此刻该执行的动作。
    /// </summary>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    /// <param name="buffering">mpv 是否处于缓冲欠载态(paused-for-cache / core-idle)</param>
    /// <param name="eligible">此刻是否允许处理(已起播过、不在换清晰度/重连中、没有别的遮罩)</param>
    public LiveBufferingAction Tick(long nowMs, bool buffering, bool eligible)
    {
        if (!eligible || !buffering)
        {
            Reset();
            return LiveBufferingAction.None;
        }

        if (_bufferingSince < 0) _bufferingSince = nowMs;
        var age = nowMs - _bufferingSince;

        if (age >= ReconnectAfterMs)
        {
            // 先复位再返回: 调用方还没把重连闸门立起来前, 下一个心跳不能重复触发第二次重连。
            Reset();
            return LiveBufferingAction.Reconnect;
        }

        if (!_hintShown && age >= HintAfterMs)
        {
            _hintShown = true;
            return LiveBufferingAction.ShowBuffering;
        }

        return LiveBufferingAction.None;
    }

    /// <summary>恢复正常 / 换片 / 暂停 / 不允许处理时复位这一轮计时。</summary>
    public void Reset()
    {
        _bufferingSince = -1;
        _hintShown = false;
    }
}
