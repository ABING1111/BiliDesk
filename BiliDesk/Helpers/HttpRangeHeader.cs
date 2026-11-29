using System;
using System.Globalization;

namespace BiliDesk.Helpers;

/// <summary>
/// HTTP Range 头的解析 / Content-Range 的格式化(纯函数, 便于单测)。
///
/// ★ 只覆盖 libVLC 实际会用到的**单区间**写法(它从不发多区间):
///   · <c>bytes=0-</c>      从头到结尾(开区间)
///   · <c>bytes=100-199</c> 闭区间
///   · <c>bytes=-500</c>    末尾 500 字节(后缀区间)
/// 多区间(FIXME 逗号)/语法不认识 → 返回 false, 调用方按"无 Range"整段处理。
///
/// ★ total 传 0 表示"总长未知": 闭区间仍能解析; 开区间返回 endInclusive = -1
///   (表示"到 EOF 为止"), 后缀区间因无法定位而返回 false。
/// </summary>
public static class HttpRangeHeader
{
    /// <summary>
    /// 解析单区间 Range 头。
    /// </summary>
    /// <param name="header">原始头值, 可空。</param>
    /// <param name="total">资源总字节数; 0 = 未知。</param>
    /// <param name="start">解析出的起始偏移(闭)。</param>
    /// <param name="endInclusive">解析出的结束偏移(闭); -1 表示"到结尾"。</param>
    /// <param name="suffixLength">后缀区间长度(bytes=-N 的 N); 非后缀为 null。</param>
    public static bool TryParse(string? header, long total,
        out long start, out long endInclusive, out long? suffixLength)
    {
        start = 0;
        endInclusive = -1;
        suffixLength = null;

        if (string.IsNullOrWhiteSpace(header)) return false;
        var h = header.Trim();
        const string unit = "bytes=";
        if (!h.StartsWith(unit, StringComparison.OrdinalIgnoreCase)) return false;
        var spec = h.Substring(unit.Length).Trim();
        if (spec.Length == 0) return false;
        if (spec.IndexOf(',') >= 0) return false;   // 多区间不支持

        var dash = spec.IndexOf('-');
        if (dash < 0) return false;
        var left = spec.Substring(0, dash).Trim();
        var right = spec.Substring(dash + 1).Trim();

        if (left.Length == 0)
        {
            // 后缀区间: bytes=-N(最后 N 字节)。不知道总长就无法定位。
            if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
                return false;
            suffixLength = n;
            if (total <= 0) return false;
            start = Math.Max(0, total - n);
            endInclusive = total - 1;
            return start <= endInclusive;
        }

        if (!long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var s) || s < 0)
            return false;
        start = s;

        if (right.Length == 0)
        {
            // 开区间: bytes=S-。总长未知时结束位记为 -1(到 EOF)。
            endInclusive = total > 0 ? total - 1 : -1;
            return total <= 0 || start <= endInclusive;
        }

        if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var e) || e < s)
            return false;
        endInclusive = e;
        if (total > 0 && endInclusive > total - 1) endInclusive = total - 1;
        return start <= endInclusive;
    }

    /// <summary>拼 Content-Range 头值。<paramref name="total"/> &lt;= 0 时用 <c>/*</c>。</summary>
    public static string FormatContentRange(long start, long endInclusive, long total)
        => total > 0
            ? string.Format(CultureInfo.InvariantCulture, "bytes {0}-{1}/{2}", start, endInclusive, total)
            : string.Format(CultureInfo.InvariantCulture, "bytes {0}-{1}/*", start, endInclusive);
}
