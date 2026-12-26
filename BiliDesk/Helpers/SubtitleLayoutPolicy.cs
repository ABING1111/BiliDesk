namespace BiliDesk.Helpers;

/// <summary>
/// 播放器字幕字号基准与底边距的纯计算(issue #200 问题三, 无 WPF 依赖, 可单测)。
///
/// 问题背景: 小窗/矮窗里固定 82 DIP 的底边距(给控制栏预留)占去画面高度的 30%~45%,
/// 加上 16 DIP 的字号下限, 字幕被顶到画面正中央, 即使控制栏已经自动隐藏也不落下。
///
/// 规则:
///   · 小窗或矮窗(视频区高 &lt; 320 DIP)使用紧凑字号下限 11 DIP(常规为 16), 双行字幕不至于占掉半屏;
///   · 紧凑画面下控制栏收起时, 底边距回落到 14 DIP(避开底部 6px 细进度条), 贴近画面下沿;
///   · 紧凑画面下控制栏展开时仍保持 82 DIP 避让控制栏;
///   · 常规高度窗口保持原来的 16 下限与 82 固定底边距(字幕不随控制栏收放跳上跳下)。
/// </summary>
public static class SubtitleLayoutPolicy
{
    public const double NormalMinBasePx = 16;
    public const double CompactMinBasePx = 11;
    public const double MaxBasePx = 40;

    public const double ControlBarBottomMargin = 82;
    public const double CompactHiddenBottomMargin = 14;
    public const double HorizontalMargin = 24;

    /// <summary>低于这个视频区高度(DIP)按矮窗处理(小窗默认约 240、最小 180、上限约 315)。</summary>
    public const double CompactVideoHeightThreshold = 320;

    public static bool IsCompact(double videoHeight, bool isMiniWindow)
        => isMiniWindow || (videoHeight > 0 && videoHeight < CompactVideoHeightThreshold);

    public static double ComputeBasePx(double videoHeight, bool isMiniWindow)
    {
        var minBase = IsCompact(videoHeight, isMiniWindow) ? CompactMinBasePx : NormalMinBasePx;
        var h = double.IsFinite(videoHeight) && videoHeight > 0 ? videoHeight : 0;
        return Math.Clamp(h * 0.042, minBase, MaxBasePx);
    }

    public static double ComputeBottomMargin(double videoHeight, bool isMiniWindow, bool controlsHidden)
        => IsCompact(videoHeight, isMiniWindow) && controlsHidden
            ? CompactHiddenBottomMargin
            : ControlBarBottomMargin;
}
