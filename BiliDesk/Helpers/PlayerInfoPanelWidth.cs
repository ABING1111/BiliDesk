using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器右侧信息栏的**列宽**换算(纯逻辑, 不碰 WPF, 可单测)。
///
/// ## 为什么需要它: 列宽是"物理像素", 但面板排版用的是"逻辑宽度"
///   播放器的软件缩放只作用于 <see cref="Views.PlayerWindow"/> 的 InfoPanel(见
///   PlayerWindow.Fields.cs 的 ScaleRoot 说明), 实现方式是给 InfoPanel 套一层
///   LayoutTransform。LayoutTransform 参与测量: WPF 会先按 **1/倍率** 的可用宽度
///   排版内部, 再把结果放大回原尺寸 ⇒
///       面板逻辑宽度 = 列宽 / 缩放倍率
///   ★ 也就是说: 列宽写死 400 时, 125% 缩放下面板只有 320 逻辑宽, 150% 只剩 266.7。
///     而字号缩放(UiTextScale)放大的是**逻辑字号**, 与软件缩放无关 ⇒ 缩放越大,
///     文字相对面板越宽, 最终把最宽的那一项挤出面板、被 ScrollViewer 横向裁掉
///     (issue #161: 「稍后再看」的末字与「N人正在看」被切)。
///
/// ## 解法: 列宽跟着倍率一起长
///   列宽 = 400 × 倍率 ⇒ 面板逻辑宽度**恒为 400**, 内部排版与 100% 时逐像素一致,
///   只是整体放大。代价是视频区相应变窄(这部分由"右侧信息栏参与缩放"的既有设计决定,
///   视频画面本身不缩放, 见 PlayerWindow.Fields.cs)。
///
/// ## 实测(110% 字号, InfoContent 左右各 20 边距)
///   | 软件缩放 | 面板逻辑宽 | 内容可用宽 | 三等分列宽 | 元信息行需求 | 「稍后再看」需求 |
///   |   100%   |    400     |    360     |    120     |    289.3     |      91.2        |
///   |   125%   |    320     |    280     |    93.3     | 289.3(溢出) | 91.2(溢出 5.9)   |
///   |   150%   |   266.7    |   226.7    |    75.6    | 289.3(溢出) | 91.2(溢出 31.6)  |
///   (元信息行 = 「1.5万 播放 · 20 弹幕 · 2026-12-07 · 20人正在看」, 含分隔点间距;
///    「稍后再看」= 图标 20 + 间距 6 + 文字 57.2 + 内边距 8。)
///   ⇒ 400 逻辑宽下, 90%~140% 字号 × 80%~150% 软件缩放的全矩阵都不再溢出。
/// </summary>
public static class PlayerInfoPanelWidth
{
    /// <summary>
    /// 信息栏的**设计逻辑宽度**(DIP)。标题 / UP 主卡 / 两条操作行 / tab 行 / 评论列表
    /// 全部按这个宽度调过版式(见 PlayerWindow.xaml 里各段注释的实测数字), 不要改。
    /// </summary>
    public const double Logical = 400;

    /// <summary>
    /// 视频列在常规布局下的最小宽度(DIP)。与 <c>PlayerWindow.VideoColumn</c> 的
    /// MinWidth 是同一个值 —— 两边都改才算改了下限。
    /// </summary>
    public const double VideoColumnMinWidth = 320;

    /// <summary>
    /// 常规布局(信息栏可见)的窗口最小宽度基线(DIP)。历史上就有这 840 的富余
    /// (视频 320 + 信息栏 400 只占 720), 不要为了"算式好看"把它压到 720 ——
    /// 那会让所有老用户下次打开的窗口都被夹窄。
    /// </summary>
    public const double NormalMinWindowWidthBase = 840;

    /// <summary>
    /// 按软件缩放百分比算信息栏列宽(DIP)。
    /// ★ 取整到 0.1: 倍率是两位小数(80~150), 400×1.25=500 精确, 但 400×1.15=460、
    ///   400×0.9=360 之类也都能精确命中; 保留一位小数只是防止未来引入非整百分比时
    ///   列宽出现 466.666… 这种无意义的长小数。
    /// </summary>
    public static double ForScale(int percent)
        => Math.Round(Logical * UiScale.ClampPercent(percent) / 100.0, 1, MidpointRounding.AwayFromZero);

    /// <summary>
    /// 按软件缩放百分比算"常规布局"的窗口最小宽度(DIP) =
    ///   max(840, 视频列下限 320 + 信息栏列宽)
    /// ★ 缩放 ≤125% 时 320+500=820 仍小于 840 ⇒ 下限不变(不打扰既有的窗口记忆与
    ///   自动收栏阈值); 只有 150% 这类"面板本身就比 400 宽出 200"的档位才把下限抬到 920。
    /// </summary>
    public static double NormalMinWindowWidth(int percent)
        => Math.Max(NormalMinWindowWidthBase, VideoColumnMinWidth + ForScale(percent));
}
