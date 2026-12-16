namespace BiliDesk.Services;

/// <summary>
/// 长时间暂停后恢复播放的策略(2026-12-15, issue #171 第 2 条)。
///
/// 现象: 暂停十几分钟再点播放, 声音继续走、画面定住; 之后再拖进度条也只有声音在动。
/// 根因与 issue #119 相同 —— libvlc 3.0.24 在 NVIDIA 上的 d3d11va 输出池会被"暂停帧 +
/// 显示缓冲帧"占满, 恢复时创建不出新的 DecoderOutputView, vout 永久停住。
/// 现有 VoutFreezePolicy 能在 4 秒后检出并软解重建, 但那是"坏了再救"; 对已经停了十几分钟
/// 的 input 而言, 更稳的是**恢复时直接新建一条 input**: 新的解复用器/解码器/vout 池,
/// 位置用 :start-time 定位, 与切清晰度同一条可靠路径。
///
/// 为什么只对"长暂停"做: 重建要重新拉流(约 0.3~2s), 短暂停(暂停喝口水)立即恢复才顺滑;
/// 而池耗尽本身是随机的, 不能等它发生。暂停超过阈值时用户已经离开了足够久,
/// 一次可见的"正在恢复播放…"远比恢复后画面冻死可接受。直播/听视频没有画面或不能定位,
/// 不适用本策略。
///
/// 纯函数, 便于单测。
/// </summary>
public static class PauseResumeReloadPolicy
{
    /// <summary>暂停超过多久后, 恢复时改为重建 input(毫秒)。</summary>
    public const long ReloadAfterPauseMs = 60_000;

    /// <param name="pausedMs">本次暂停已持续的毫秒数</param>
    /// <param name="isLive">是否直播(直播没有可定位的时间轴)</param>
    /// <param name="isListenMode">是否听视频(没有视频输出, 不重建免得重新缓冲)</param>
    /// <param name="ended">是否已经播完(播完走重播路径, 见 RestartFromBeginningAsync)</param>
    public static bool ShouldRebuild(long pausedMs, bool isLive, bool isListenMode, bool ended)
        => !ended && !isLive && !isListenMode && pausedMs >= ReloadAfterPauseMs;
}
