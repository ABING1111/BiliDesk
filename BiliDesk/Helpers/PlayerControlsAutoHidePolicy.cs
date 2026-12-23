namespace BiliDesk.Helpers;

/// <summary>控制栏自动隐藏判据用到的播放活动分类(由引擎状态映射)。</summary>
public enum PlayerControlActivity
{
    Playing,
    Buffering,
    Paused,
    NotPlaying,
}

/// <summary>
/// 播放器底部控制栏自动收起判据（纯逻辑，可单测，issue #198）。
///
/// 规则：
///   · 播放中 / 缓冲中：鼠标静止后可收起（原有行为）；
///   · 全屏暂停：同样允许在鼠标静止后收起 —— 全屏画面不该被常驻底栏挡住；
///     非全屏窗口暂停仍保持常显，方便用户直接点暂停/拖动进度条；
///   · 播完页：保持"鼠标唤出后静止自动收起"，与是否全屏无关；
///   · 弹层开着 / 正在发弹幕 / 正在拖进度条 / 聆听态：一律不收。
/// 注意：指针"悬停在控制栏上"本身不阻止收起 —— 鼠标静止 1.8s 后应照常隐藏，
/// 否则用户点完暂停把指针停在按钮上，控制栏就永远收不回去（issue #198 的恢复播放也不收起同源）。
/// </summary>
public static class PlayerControlsAutoHidePolicy
{
    public static bool ShouldAutoHide(
        PlayerControlActivity activity,
        bool isFullscreen,
        bool isEndPage,
        bool loadingOverlayVisible,
        bool interactionBlockingHide,
        bool isListenMode)
    {
        if (isListenMode || interactionBlockingHide) return false;

        if (!isEndPage)
        {
            var active = activity is PlayerControlActivity.Playing or PlayerControlActivity.Buffering;
            var fullscreenPaused = isFullscreen && activity == PlayerControlActivity.Paused;
            if (!active && !fullscreenPaused && !loadingOverlayVisible) return false;
        }

        return true;
    }
}
