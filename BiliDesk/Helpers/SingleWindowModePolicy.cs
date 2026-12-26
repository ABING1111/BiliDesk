namespace BiliDesk.Helpers;

/// <summary>
/// 单窗口模式的纯判定规则(无 WPF 依赖, 可单测):
///   · 是否把播放器内嵌到主窗口;
///   · 主界面「播放页」入口什么时候显示(内嵌播放器在前台/小窗时不显示)。
/// </summary>
public static class SingleWindowModePolicy
{
    /// <summary>设置开着且主窗口可用时才走内嵌; 主窗口尚未实体化/不可用时退回独立窗口, 不能播不出来。</summary>
    public static bool ShouldUseEmbeddedSurface(bool settingEnabled, bool mainWindowReady)
        => settingEnabled && mainWindowReady;

    /// <summary>
    /// 「播放页」入口显隐: 有播放会话, 且要么是独立窗口模式(保持原行为), 要么内嵌播放器不在前台。
    /// 内嵌模式后台播放时显示, 点一下回到完整播放页; 小窗期间主界面整体收起, FAB 随主界面一起隐藏。
    /// </summary>
    public static bool ShouldShowPlayerFab(bool hasPlayer, bool embeddedMode, bool embeddedForeground)
        => hasPlayer && (!embeddedMode || !embeddedForeground);
}
