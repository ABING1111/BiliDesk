using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>
/// 哔哩哔哩 API 客户端: 视频**实时在线观看人数**(信息栏「N 人正在看」)。
///
/// 接口: <c>GET https://api.bilibili.com/x/player/online/total?bvid=&amp;cid=&amp;aid=&amp;ts=</c>
///   · 无需登录、无需 WBI 签名(网页端就是这么调的);
///   · <c>data.total</c> = 所有终端合计在看人数(字符串), <c>data.count</c> = web 端实时在线人数;
///   · <c>data.show_switch.total/count</c> = 服务端决定这两个数字要不要给用户看;
///   · <c>ts = ceil(unix秒 / 30)</c>, 是 30 秒统计窗口参数 —— 网页端每 30 秒带当前窗口调一次,
///     返回的其实是"上一个窗口"的值(所以刚打开时会略小, 半分钟后稳定)。
///
/// ★ 每调一次, 本机就会被算进当前 30 秒窗口的一个"在看"样本 —— 与网页行为一致, 属预期。
/// </summary>
public partial class ApiClient
{
    /// <summary>
    /// 获取某个视频当前的在线观看人数(原始字符串 + 服务端展示开关)。
    ///
    /// 返回值只带"原始数据", 具体的展示文案(是否显示 / 万·亿格式 / "人正在看"后缀)交给
    /// <see cref="OnlineViewerPolicy.BuildText"/> 这个纯函数决定 —— 便于单独单测。
    /// <paramref name="ok"/> 为 false 时调用方应**保留上一次的数字**, 不要清空(避免网络抖动导致闪烁)。
    /// </summary>
    /// <param name="bvid">稿件 bvid(必填)</param>
    /// <param name="cid">当前分P 的 cid(必填, 多P 换段要换 cid)</param>
    /// <param name="aid">稿件 aid(可选, 拿不到传 0)</param>
    public async Task<(bool ok, string? err, string? total, string? count, bool showTotal, bool showCount)>
        GetVideoOnlineViewersAsync(string bvid, long cid, long aid)
    {
        if (string.IsNullOrWhiteSpace(bvid) || cid <= 0)
            return (false, "缺少视频标识(bvid/cid)", null, null, false, false);

        try
        {
            // 与 GetVideoAsync 同款: 先确保有设备指纹, 否则冷启动时容易被风控。
            // 实参一定紧跟在 GetVideoAsync 之后调用, 这里通常是零副作用的空操作。
            await EnsureBuvidAsync();

            // ts = ceil(unix秒 / 30): 与网页端一致的 30 秒统计窗口。
            var ts = ((DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 29) / 30)
                .ToString(CultureInfo.InvariantCulture);

            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(CultureInfo.InvariantCulture),
                ["ts"] = ts,
            };
            if (aid > 0) ps["aid"] = aid.ToString(CultureInfo.InvariantCulture);

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/online/total", ps);
            if (code != 0 || data == null)
                return (false, msg ?? $"获取在线人数失败 (code {code})", null, null, false, false);

            var d = data.Value;
            // total / count 实测是字符串("239"), GetStr 兼容字符串或数字两种形态。
            var total = GetStr(d, "total").Trim();
            var count = GetStr(d, "count").Trim();

            // show_switch 缺省视为"允许显示"; 只有明确给了 false 才隐藏。
            var showTotal = true;
            var showCount = true;
            if (d.TryGetProperty("show_switch", out var sw) && sw.ValueKind == JsonValueKind.Object)
            {
                if (sw.TryGetProperty("total", out var st) &&
                    (st.ValueKind == JsonValueKind.True || st.ValueKind == JsonValueKind.False))
                    showTotal = st.GetBoolean();
                if (sw.TryGetProperty("count", out var sc) &&
                    (sc.ValueKind == JsonValueKind.True || sc.ValueKind == JsonValueKind.False))
                    showCount = sc.GetBoolean();
            }

            return (true, null, total, count, showTotal, showCount);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "获取在线人数失败: " + ex.Message, null, null, false, false);
        }
    }
}
