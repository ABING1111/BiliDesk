using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 底部控制栏自动收起判据(issue #198):
/// 全屏暂停与恢复播放后, 鼠标静止都应能收起; 普通窗口暂停仍保持常显; 弹层/拖动中不藏。
/// </summary>
public class PlayerControlsAutoHidePolicyTests
{
    [Fact]
    public void 播放中与缓冲中_允许自动收起()
    {
        Assert.True(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.Playing, false, false, false, false, false));
        Assert.True(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.Buffering, false, false, false, false, false));
    }

    [Fact]
    public void 全屏暂停_允许自动收起_普通窗口暂停仍常显()
    {
        Assert.True(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.Paused, isFullscreen: true, false, false, false, false));
        Assert.False(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.Paused, isFullscreen: false, false, false, false, false));
    }

    [Fact]
    public void 恢复播放后_即使指针留在控制栏位置也照政策收起()
    {
        // 政策不接受"IsMouseOver"输入: 控制栏可见性只由播放活动与交互阻断项决定,
        // 恢复播放后不应因为指针停在暂停/播放键上而永远不收起。
        Assert.True(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.Playing, isFullscreen: true, false, false, false, false));
    }

    [Fact]
    public void 播完页与遮罩_沿用原收起规则()
    {
        // 播完页即使不在全屏/非播放也收起
        Assert.True(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.NotPlaying, false, true, false, false, false));
        // 非全屏未起播 + 加载遮罩可见时也允许收起
        Assert.True(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.NotPlaying, false, false, true, false, false));
    }

    [Fact]
    public void 弹层_发弹幕_拖进度条与聆听态_不隐藏()
    {
        Assert.False(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.Playing, true, false, false, interactionBlockingHide: true, false));
        Assert.False(PlayerControlsAutoHidePolicy.ShouldAutoHide(
            PlayerControlActivity.Playing, true, false, false, interactionBlockingHide: false, isListenMode: true));
    }
}
