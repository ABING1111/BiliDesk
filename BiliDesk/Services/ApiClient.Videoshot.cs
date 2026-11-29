using System;
using System.Collections.Concurrent;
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
    /// 已成功取到的快照信息缓存, 键 = (aid, cid)。
    ///
    /// ★ 为什么要缓存: <c>x/player/videoshot</c> 会随机命中 B 站 IP 限流(-412, 见
    ///   <see cref="GetJsonAsync"/> 的说明)。若某次没取到, 用户"退出重进/换视频再进"时
    ///   重新请求——重新请求本身就是在赌下一次不再是 -412。缓存下来后, 一条视频只要成功
    ///   取到过一次, 之后在同一进程里换回/重进都是秒开, 不再受 -412 抖动影响。
    /// ★ <see cref="VideoShotInfo"/> 是 init-only 不可变对象, 可安全跨窗口/跨调用复用。
    /// </summary>
    private static readonly ConcurrentDictionary<(long aid, long cid), VideoShotInfo> _videoShotCache = new();

    /// <summary>
    /// 取某条视频/某个分P 的进度条预览快照(雪碧图)。
    ///
    /// ★ 接口: <c>GET https://api.bilibili.com/x/player/videoshot?aid=&amp;cid=&amp;index=1</c>
    ///   · <c>index=1</c> 才会返回时间戳数组 <c>data.index</c>(没有它就算不出每帧时间);
    ///   · 实测**无需 cookie / WBI 签名**, 但沿用统一的 UA/Referer 更稳。
    /// ★ 这是**可选增强**: 失败一律静默返回 (false, ...), 调用方绝不弹提示、不挡起播。
    /// ★ 命中缓存直接返回(见 <see cref="_videoShotCache"/>)。
    /// ★ **退回默认的 -412 退避重试**(不再用 riskRetries:0): 这条请求是"后台拉、不 await、
    ///   不挡起播"的(见 PlayerWindow.LoadVideoAsync 的调用点), 退避 1.5s→3s 只在后台等,
    ///   不会让视频晚一秒起播; 而 -412 是随机抖动, 一次就放弃正是"有时打开新视频没有预览、
    ///   重进又好了"的根因。等它重试两次远好过整条视频都没预览。
    /// ★ 返回的地址已用 <see cref="VideoThumbnailMap.NormalizeSpriteUrl"/> 补成 https。
    /// </summary>
    public async Task<(bool ok, string? err, VideoShotInfo? info)> GetVideoShotAsync(long aid, long cid)
    {
        if (aid <= 0) return (false, "缺少视频 aid", null);

        var key = (aid, cid);
        if (_videoShotCache.TryGetValue(key, out var cached)) return (true, null, cached);

        try
        {
            var ps = new Dictionary<string, string>
            {
                ["aid"] = aid.ToString(),
                ["cid"] = cid.ToString(),
                ["index"] = "1"
            };
            // 用默认 riskRetries(=RiskRetryMax): 命中 -412 时退避重试, 不要一发定生死。
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/videoshot", ps);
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
                // ★ index[0] 是哨兵(恒为0, 不对应帧); 去哨兵后第 k 项才对应第 k 格。
                //   不去掉会导致帧号整体错位、末尾越界到黑空格(见 VideoThumbnailMap.FrameTimestamps)。
                IndexSeconds = VideoThumbnailMap.FrameTimestamps(index),
                XLen = xLen,
                YLen = yLen,
                XSize = xSize,
                YSize = ySize
            };
            if (!info.IsUsable) return (false, "无视频快照", null);

            _videoShotCache[key] = info;   // 只缓存成功结果(失败多半是 -412 抖动, 不能记住)
            return (true, null, info);
        }
        catch
        {
            // 快照是锦上添花: 任何异常都只是"这次没有预览", 不影响播放。
            return (false, "获取视频快照失败", null);
        }
    }
}
