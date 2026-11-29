using System;
using System.Collections.Generic;

namespace BiliDesk.Models;

/// <summary>
/// B 站 <c>x/player/videoshot</c> 快照(雪碧图)的解析结果 —— 进度条悬停/拖动时的画面预览用。
///
/// ★ 结构说明(实测 aid=80433022):
///   · <see cref="ImageUrls"/>: 雪碧图地址数组, 每张是一张 <c>XLen × YLen</c> 的网格拼版;
///   · <see cref="IndexSeconds"/>: **与帧一一对应**的起始秒数组(第 i 项 = 第 i 帧的时间);
///   · 帧 i 落在第 <c>i / (XLen*YLen)</c> 张图, 网格坐标由 <c>(i % (XLen*YLen))</c> 再拆 col/row。
///
/// ★ 长视频会返回**多张**雪碧图(最多 11 张 = 1100 帧), 所以换帧必须跨图寻址 ——
///   只取 <c>ImageUrls[0]</c> 会让长视频的预览只覆盖开头(见 <see cref="Helpers.VideoThumbnailMap"/> )。
/// ★ 单帧尺寸不固定(实测 160×90 与 480×270 并存), 所以裁剪必须用接口返回的
///   <see cref="XSize"/>/<see cref="YSize"/>, 不能硬编码。
/// </summary>
public sealed class VideoShotInfo
{
    /// <summary>雪碧图地址(已统一补成 https, 可直接喂 CoverLoader)。</summary>
    public IReadOnlyList<string> ImageUrls { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 每帧的起始时间(秒)。**已剔除接口原始 <c>index</c> 的首项哨兵**:
    /// 第 k 项 = 第 k 格(0 基)的时间, 长度 = 有效帧数 = 可用格数。
    /// (原始 <c>index[0]</c> 恒为 0、不对应任何帧, 见 <see cref="Helpers.VideoThumbnailMap.FrameTimestamps"/>。)
    /// 长度就是**有效帧数**(雪碧图里有空格子不算)。
    /// </summary>
    public IReadOnlyList<int> IndexSeconds { get; init; } = Array.Empty<int>();

    /// <summary>每行帧数(一般为 10)。</summary>
    public int XLen { get; init; }

    /// <summary>每列帧数(一般为 10)。</summary>
    public int YLen { get; init; }

    /// <summary>单帧宽(像素)。</summary>
    public int XSize { get; init; }

    /// <summary>单帧高(像素)。</summary>
    public int YSize { get; init; }

    /// <summary>有效帧数 = 时间戳数组长度。</summary>
    public int FrameCount => IndexSeconds.Count;

    /// <summary>一张雪碧图的理论像素宽(<c>XLen × XSize</c>), 用作 CoverLoader 的解码宽。</summary>
    public int SheetPixelWidth => Math.Max(1, XLen) * Math.Max(1, XSize);

    /// <summary>结构完整、可以拿来画预览(缺图/缺索引/网格非法都视为不可用)。</summary>
    public bool IsUsable =>
        ImageUrls.Count > 0 && FrameCount > 0 &&
        XLen > 0 && YLen > 0 && XSize > 0 && YSize > 0;
}
