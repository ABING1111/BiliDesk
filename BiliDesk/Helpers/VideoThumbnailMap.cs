using System;
using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// 进度条画面预览的**纯换算逻辑**(不依赖 WPF, 可直接单测)。
///
/// ★ 为什么单独抽出来(与 <see cref="ProgressScrub"/> 同款拆法):
///   "指针时间 → 帧下标 → 雪碧图第几张/第几列第几行 → 裁剪像素矩形" 这条链一旦算错,
///   表现是"指针在 12:34, 预览却是 3 分钟前那帧"或"长视频只显示开头", 真机上很难复现。
///   把公式放进纯函数, 边界(空表/重复时间戳/越界/跨图/缩放)就能被穷举验证。
/// </summary>
public static class VideoThumbnailMap
{
    /// <summary>
    /// 找到「时间 &lt;= <paramref name="seconds"/>」的**最后一帧**下标。
    ///
    /// ★ floor 而不是最近的: 预览要表示"这一段正在放的画面", 指针落在 12:34 时应显示
    ///   12:34 之前最近的一帧(≥ 该时间的下一帧还没到)。
    /// ★ 空表返回 -1(调用方按"没有可用帧"处理)。
    /// ★ 重复时间戳会让二分落在**最后一个**相等项; 这些帧内容通常相同, 无碍。
    ///   (注意: 接口原始 <c>index</c> 的 <c>[0,0,5,…]</c> 里第一个 0 是**哨兵**, 已被
    ///   <see cref="FrameTimestamps"/> 去掉 —— 见该方法的说明。)
    ///   超过最后一帧则夹到最后一帧。
    /// </summary>
    public static int FrameIndexAt(double seconds, IReadOnlyList<int>? indexSeconds)
    {
        if (indexSeconds == null || indexSeconds.Count == 0) return -1;

        // 负时间/NaN 一律当片头; 时间戳是整秒, 向下取整后再比较。
        var target = double.IsNaN(seconds) || seconds <= 0
            ? 0
            : (int)Math.Floor(seconds);

        var lo = 0;
        var hi = indexSeconds.Count - 1;
        var result = 0;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (indexSeconds[mid] <= target)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return result;
    }

    /// <summary>
    /// 把接口返回的原始 <c>index</c> 数组**去掉首项哨兵**, 得到逐帧起始秒。
    ///
    /// ★ 接口语义(官方文档 + 实测 8 个视频): <c>index[0]</c> **恒为 0, 是哨兵, 不对应任何帧**;
    ///   真正的帧时间从 <c>index[1]</c> 开始, **第 k 格(0 基)对应 <c>index[k+1]</c>**,
    ///   因此可用格数 = <c>index.Length - 1</c>。雪碧图里第 <c>index.Length-1</c> 格起是纯黑空格。
    /// ★ 若把哨兵也算成一帧, 帧号会整体错位一格: 中间段显示"下一段"的画面, 而末尾
    ///   (指针超过最后一个时间戳)会落到**第一个黑空格**上 —— 就是用户报的"最后几秒缩略图是黑色"。
    /// ★ 空数组 / 只有哨兵 → 返回空(调用方按"没有可用帧"处理)。
    /// </summary>
    public static IReadOnlyList<int> FrameTimestamps(IReadOnlyList<int>? rawIndex)
    {
        if (rawIndex == null || rawIndex.Count <= 1) return Array.Empty<int>();

        var frames = new int[rawIndex.Count - 1];
        for (var i = 1; i < rawIndex.Count; i++) frames[i - 1] = rawIndex[i];
        return frames;
    }

    /// <summary>
    /// 把帧下标换算成(第几张雪碧图, 列, 行)。
    /// ★ 跨多张图: <c>per = XLen*YLen</c>, 第 <c>frame/per</c> 张图的第 <c>frame%per</c> 格。
    /// ★ 参数非法 / 帧下标为负 / 超出实际图数时返回 false(调用方隐藏缩略图)。
    /// </summary>
    public static bool TryLocate(int frameIndex, int xLen, int yLen, int sheetCount,
        out int sheet, out int col, out int row)
    {
        sheet = 0;
        col = 0;
        row = 0;
        if (frameIndex < 0 || xLen <= 0 || yLen <= 0 || sheetCount <= 0) return false;

        var per = xLen * yLen;
        var s = frameIndex / per;
        if (s >= sheetCount) return false;

        var pos = frameIndex % per;
        sheet = s;
        col = pos % xLen;
        row = pos / xLen;
        return true;
    }

    /// <summary>
    /// 算出一帧在**已解码位图**上的裁剪矩形。
    ///
    /// ★ 关键: 不能直接用 <c>XSize/YSize</c> 当像素尺寸 —— <see cref="CoverLoader"/> 会按档位
    ///   把雪碧图**降采样解码**(实测 480×270 帧的 4800 宽雪碧图会被降到 4096 档),
    ///   此时位图宽度不等于 <c>XLen*XSize</c>。这里按
    ///   <c>sx = bitmapW / (XLen*XSize)</c>, <c>sy = bitmapH / (YLen*YSize)</c> 等比换算,
    ///   再把结果夹进位图范围。原尺寸解码(sx=1)时等价于直接乘。
    /// </summary>
    public static bool TryCropRect(int col, int row, int xLen, int yLen, int xSize, int ySize,
        int bitmapW, int bitmapH, out int x, out int y, out int w, out int h)
    {
        x = 0;
        y = 0;
        w = 0;
        h = 0;
        if (col < 0 || row < 0 || xLen <= 0 || yLen <= 0 || xSize <= 0 || ySize <= 0 ||
            bitmapW <= 0 || bitmapH <= 0)
            return false;

        var sx = bitmapW / (double)(xLen * xSize);
        var sy = bitmapH / (double)(yLen * ySize);

        // 四舍五入到像素; 至少 1px(极小缩放时避免 0 宽裁剪)。
        var px = (int)Math.Round(col * xSize * sx);
        var py = (int)Math.Round(row * ySize * sy);
        var pw = Math.Max(1, (int)Math.Round(xSize * sx));
        var ph = Math.Max(1, (int)Math.Round(ySize * sy));

        if (px < 0) px = 0;
        if (py < 0) py = 0;
        if (px + pw > bitmapW) pw = bitmapW - px;
        if (py + ph > bitmapH) ph = bitmapH - py;
        if (pw <= 0 || ph <= 0) return false;

        x = px;
        y = py;
        w = pw;
        h = ph;
        return true;
    }

    /// <summary>
    /// 把接口里的协议相对地址(<c>//i0.hdslb.com/...</c>)补成 https。
    /// ★ 桌面端虽无混合内容限制, 但 CoverLoader 的磁盘缓存与请求都按规范 URL 走,
    ///   统一成 https 才能和封面/头像共用同一套缓存与统计。
    /// </summary>
    public static string NormalizeSpriteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var u = url.Trim();
        if (u.StartsWith("//", StringComparison.Ordinal)) return "https:" + u;
        return u;
    }
}
