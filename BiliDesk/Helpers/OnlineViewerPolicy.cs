using System.Globalization;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器信息栏「N 人正在看」的**纯展示判定**(不依赖 WPF, 可直接单测)。
///
/// 输入是 <c>/x/player/online/total</c> 的原始字段:
///   · <c>total</c> = 所有终端合计在看人数(优先展示);
///   · <c>count</c> = web 端实时在线人数(次选);
///   · <c>show_switch.total/count</c> = 服务端是否允许展示这两项。
///
/// 三条不变量:
///   1. 服务端没给 / 明确关闭 / 数值非正 ⇒ 返回 null(界面整块隐藏, 连分隔点都不留);
///   2. 纯数字用 <see cref="VideoItem.FormatCount"/> 格式化成 万/亿, 避免长数字撑宽信息栏;
///   3. 服务端已经带单位(如 "1.2万")时原样保留, 不再二次换算。
///
/// ★ 与 DescFoldPolicy / PopupToggle 同款拆法: 判定是纯函数, 控件赋值留在
///   PlayerWindow.OnlineViewers.cs 的 ApplyOnlineWatchers 里。
/// </summary>
public static class OnlineViewerPolicy
{
    /// <summary>文案后缀, 统一在这里, 别在 XAML 里再拼一份。</summary>
    public const string Suffix = "人正在看";

    /// <summary>
    /// 由接口原始字段构造信息栏里的展示串; 返回 <c>null</c> 表示不显示。
    /// </summary>
    /// <param name="totalRaw">data.total(可能是 "239" 或 "1.2万")</param>
    /// <param name="countRaw">data.count(web 端实时在线人数)</param>
    /// <param name="showTotal">data.show_switch.total</param>
    /// <param name="showCount">data.show_switch.count</param>
    public static string? BuildText(string? totalRaw, string? countRaw, bool showTotal, bool showCount)
    {
        // 优先 total(所有终端), 关闭或为空时退回 count(web 端实时)。
        string? raw = null;
        if (showTotal && !string.IsNullOrWhiteSpace(totalRaw)) raw = totalRaw.Trim();
        else if (showCount && !string.IsNullOrWhiteSpace(countRaw)) raw = countRaw.Trim();

        if (string.IsNullOrEmpty(raw)) return null;

        // 纯整数(接口最常见形态): 0 及以下视为"没有数据", 整块隐藏。
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return n > 0 ? VideoItem.FormatCount(n) + Suffix : null;

        // 服务端已经排好版("1.2万" / "602.3万") —— 原样拼接即可。
        return raw + Suffix;
    }
}
