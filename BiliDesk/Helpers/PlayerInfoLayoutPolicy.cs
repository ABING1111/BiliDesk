using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器右侧操作栏的单行 / 两行回退判定(纯逻辑, 不碰 WPF)。
///
/// 参考 BiliSail: 100%~125% 字号下六项单行等宽, 图标在上、计数/短标签在下;
/// 字号到 130% 及以上时, 4 字标签 / 5 字计数在 61 DIP 的格子里放不下,
/// 整条统一切成 3 列 2 行 —— 不按单个视频的计数长度换行, 六颗按钮的位置永远稳定。
/// </summary>
public static class PlayerInfoLayoutPolicy
{
    public const int SingleRowColumns = 6;

    public const int WrappedColumns = 3;

    /// <summary>触发 3×2 回退的字号缩放百分比(含)。</summary>
    public const int WrapTextScalePercent = 130;

    /// <summary>单行时六项一行六列; 大字号时三列两行。</summary>
    public static bool UseSingleRow(int textScalePercent)
        => UiTextScale.ClampPercent(textScalePercent) < WrapTextScalePercent;

    /// <summary>UniformGrid 的 Columns: 单行 6, 回退 3。</summary>
    public static int Columns(int textScalePercent)
        => UseSingleRow(textScalePercent) ? SingleRowColumns : WrappedColumns;

    /// <summary>UniformGrid 的 Rows: 单行固定 1, 回退时写 0 让行数按列数自动算(6 项 / 3 列 = 2 行)。</summary>
    public static int Rows(int textScalePercent)
        => UseSingleRow(textScalePercent) ? 1 : 0;
}
