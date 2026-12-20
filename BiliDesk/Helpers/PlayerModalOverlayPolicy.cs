namespace BiliDesk.Helpers;

/// <summary>
/// 播放器窗口「按住标题栏移动 / 拖边缘缩放」模态循环期间的浮层窗口显隐策略（纯逻辑，可单测）。
///
/// 背景：模态移动/缩放期间系统会发 WM_ENTERSIZEMOVE。视频态过去会把整个浮层窗口
///   （弹幕层 + 控制栏 + LoadingOverlay 等遮罩都住在里面）藏掉，等 WM_EXITSIZEMOVE 再恢复。
///   但刚进入视频的第一次缓冲期间 mpv 还没有帧可画，遮罩一藏，露出来的原生视频区就是浅色/白底，
///   直到缓冲结束首帧到达才恢复 —— 拖标题栏移动和拖边缘缩放都会触发。
/// 结论：只要“画面本来就可能没有帧可露”（有遮罩 / 非播放态 / 正在 seek），模态期间就必须保留浮层；
///   只有正常播放且没有遮罩时才沿用隐藏浮层的老策略。
/// </summary>
public static class PlayerModalOverlayPolicy
{
    /// <summary>
    /// 进入模态移动/缩放（WM_ENTERSIZEMOVE）时，是否应保留视频区浮层窗口而不隐藏。
    /// </summary>
    /// <param name="listenMode">是否处于「听视频」聆听态（面板本身就是不透明底，一直保留浮层）</param>
    /// <param name="maskVisible">视频区是否正显示任一全区域遮罩（Loading / Fail / End / Listen）</param>
    /// <param name="playing">引擎当前是否处于真正出帧的 Playing 态</param>
    /// <param name="seeking">是否正在跳转或有挂起/排队中的跳转</param>
    public static bool ShouldKeepOverlay(bool listenMode, bool maskVisible, bool playing, bool seeking)
        => listenMode || maskVisible || !playing || seeking;

    /// <summary>
    /// 已在模态移动/缩放进行中（进入时按老策略把浮层藏掉了），之后才发现“必须盖住视频区”
    /// （遮罩出现，或引擎已经不在 Playing），是否需要立刻把浮层重新显示出来 —— 不能等松手。
    /// 详情栏展开态（_isInfoExpand）本来就要求隐藏浮层，不参与。
    /// </summary>
    /// <param name="modalMoving">是否正处于模态移动/缩放循环</param>
    /// <param name="overlayHidden">浮层窗口当前是否处于隐藏状态</param>
    /// <param name="needsCover">视频区是否已没有帧可安全裸露（遮罩可见或引擎不在 Playing）</param>
    /// <param name="infoExpanded">详情栏展开态（视频列收起，浮层本就该隐藏）</param>
    public static bool NeedsOverlayReshow(bool modalMoving, bool overlayHidden, bool needsCover, bool infoExpanded)
        => modalMoving && overlayHidden && needsCover && !infoExpanded;
}
