using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 视频快照(进度条悬停预览)接口。2026-11-29 新增。
/// </summary>
public partial class ApiClient
{
    /// <summary>
    /// 取某条视频/某个分P 的进度条预览快照(雪碧图)。
    ///
    /// ★ 接口: <c>GET https://api.bilibili.com/x/player/videoshot?aid=&amp;cid=&amp;index=1</c>
    ///   · <c>index=1</c> 才会返回时间戳数组 <c>data.index</c>(没有它就算不出每帧时间);
    ///   · 实测**无需 cookie / WBI 签名**, 但沿用统一的 UA/Referer 更稳。
    /// ★ 这是**可选增强**: 失败一律静默返回 (false, ...), 调用方绝不弹提示、不挡起播。
    /// ★ riskRetries: 0 —— 命中 IP 限流(-412)时不退避重试(1.5s→3s 会拖慢), 直接当没有预览。
    /// ★ 返回的地址已用 <see cref="VideoThumbnailMap.NormalizeSpriteUrl"/> 补成 https。
    /// </summary>
    public async Task<(bool ok, string? err, VideoShotInfo? info)> GetVideoShotAsync(long aid, long cid)
    {
        if (aid <= 0) return (false, "缺少视频 aid", null);
        try
        {
            var ps = new Dictionary<string, string>
            {
                ["aid"] = aid.ToString(),
                ["cid"] = cid.ToString(),
                ["index"] = "1"
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/videoshot", ps, riskRetries: 0);
            if (code != 0 || data == null) return (false, msg ?? "无视频快照", null);

            var d = data.Value;
            var xLen = GetInt(d, "img_x_len");
            var yLen = GetInt(d, "img_y_len");
            var xSize = GetInt(d, "img_x_size");
            var ySize = GetInt(d, "img_y_size");

            var urls = new List<string>();
            if (d.TryGetProperty("image", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in imgs.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.String) continue;
                    var u = VideoThumbnailMap.NormalizeSpriteUrl(it.GetString());
                    if (u.Length > 0) urls.Add(u);
                }
            }

            var index = new List<int>();
            if (d.TryGetProperty("index", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                    index.Add(it.ValueKind == JsonValueKind.Number && it.TryGetInt32(out var v) ? v : 0);
            }

            var info = new VideoShotInfo
            {
                ImageUrls = urls,
                IndexSeconds = index,
                XLen = xLen,
                YLen = yLen,
                XSize = xSize,
                YSize = ySize
            };
            return info.IsUsable ? (true, null, info) : (false, "无视频快照", null);
        }
        catch
        {
            // 快照是锦上添花: 任何异常都只是"这次没有预览", 不影响播放。
            return (false, "获取视频快照失败", null);
        }
    }
}
