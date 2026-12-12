using System;
using System.Collections.Generic;
using System.Globalization;

namespace BiliDesk.Helpers;

/// <summary>
/// 从评论 / 弹幕正文里找出「空降时间点」(<c>03:45</c> / <c>1:02:03</c>), 供点击跳转使用
/// (2026-12-12)。
///
/// ★ 为什么单独做成纯逻辑: 判定全是"这个字符序列算不算时间点"的边界问题, 而真机上
///   要一条条找带时间点的弹幕/评论来试非常低效。放进单测才能把 16:9、03:60、
///   123:45、URL 里的冒号这些**看起来像但不是**的情况穷举掉。
///
/// 识别的形式(分隔符半角 <c>:</c> 与全角 <c>：</c> 都认):
///   · <c>mm:ss</c> / <c>m:ss</c>   —— 分:秒
///   · <c>h:mm:ss</c>              —— 时:分:秒
/// ★ **不**识别 "3分45秒": 那种写法没有统一约定(有人写 "3分45"、有人写 "3分45秒整"),
///   硬猜容易把普通文字当成时间点。当前只做 B 站评论区最通用的冒号写法。
/// </summary>
public static class TimestampParser
{
    /// <summary>正文里命中的一段时间点: 在原字符串里的起点/长度, 以及折算出的毫秒。</summary>
    public readonly record struct TimestampSpan(int Start, int Length, long Milliseconds);

    /// <summary>切分结果的一段: 时间点段带毫秒, 普通文字段为 null。</summary>
    public readonly record struct Segment(string Text, long? Milliseconds);

    /// <summary>
    /// 便宜的预判: 正文里连冒号都没有就不可能含时间点。
    /// ★ 评论区是无限加载的, 每条正文都跑一遍完整扫描是白付开销 —— 快路径先过这一关。
    /// </summary>
    public static bool MightContainTimestamp(string? text)
        => !string.IsNullOrEmpty(text) && (text.Contains(':') || text.Contains('：'));

    /// <summary>找正文里**第一个**时间点(弹幕点击跳转只需要一个目标)。</summary>
    public static bool TryFindFirst(string? text, out TimestampSpan span)
    {
        if (!MightContainTimestamp(text))
        {
            span = default;
            return false;
        }

        var s = text!;
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i])) continue;
            if (!IsStartBoundary(s, i)) continue;
            if (TryParseAt(s, i, out span)) return true;
        }

        span = default;
        return false;
    }

    /// <summary>找出正文里全部时间点(评论可能列了好几个"空降"位置)。</summary>
    public static IReadOnlyList<TimestampSpan> FindAll(string? text)
    {
        if (!MightContainTimestamp(text)) return Array.Empty<TimestampSpan>();

        var s = text!;
        var list = new List<TimestampSpan>();
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i])) continue;
            if (!IsStartBoundary(s, i)) continue;
            if (!TryParseAt(s, i, out var span)) continue;
            list.Add(span);
            i = span.Start + span.Length - 1;   // 跳过已消费的字符, 避免把 "03:45" 的 "45" 再扫一遍
        }
        return list;
    }

    /// <summary>
    /// 把正文切成"普通文字 / 时间点"两种段(表情短代码等仍留在普通段里, 由调用方继续切)。
    /// </summary>
    public static IReadOnlyList<Segment> Split(string? text)
    {
        var spans = FindAll(text);
        if (spans.Count == 0)
            return new[] { new Segment(text ?? "", null) };

        var s = text!;
        var list = new List<Segment>(spans.Count * 2 + 1);
        var cursor = 0;
        foreach (var span in spans)
        {
            if (span.Start > cursor)
                list.Add(new Segment(s[cursor..span.Start], null));
            list.Add(new Segment(s.Substring(span.Start, span.Length), span.Milliseconds));
            cursor = span.Start + span.Length;
        }
        if (cursor < s.Length) list.Add(new Segment(s[cursor..], null));
        return list;
    }

    /// <summary>毫秒 → <c>03:45</c> / <c>1:02:03</c>(给链接的 ToolTip 用)。</summary>
    public static string Format(long milliseconds)
    {
        var total = Math.Max(0, milliseconds) / 1000;
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        return h > 0
            ? $"{h}:{m.ToString("00", CultureInfo.InvariantCulture)}:{s.ToString("00", CultureInfo.InvariantCulture)}"
            : $"{m.ToString("00", CultureInfo.InvariantCulture)}:{s.ToString("00", CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// 起点左边必须是"词边界": 数字/小数点/斜杠后面接上来的不是独立时间点。
    /// 挡掉 <c>123:45</c>(是"123 分 45 秒"吗? 没人这么写)、<c>1.5:30</c>、
    /// <c>http://a/12:34</c> 这类误命中。
    ///
    /// ★ 冒号**不算**边界排除项(2026-12-12 实机发现): "空降:03:45" / "空降：03:45"
    ///   是最常见的写法之一, 排除冒号会让它们整条失效。而"从中间半截开始匹配"
    ///   由 <see cref="FindAll"/> 的"命中后跳过整段"保证 —— 走到 <c>1:02:03</c> 时
    ///   第一个数字就能整段解析, 不会再从 <c>02:03</c> 起一次。
    /// </summary>
    private static bool IsStartBoundary(string s, int index)
    {
        if (index == 0) return true;
        var prev = s[index - 1];
        if (char.IsAsciiDigit(prev) || prev == '.' || prev == '/') return false;
        // "数字:" 后面接上来的时间点, 是 **h:mm:ss 被从中间截断** 的半截
        // (如 "01:2:03" 里的 "2:03"), 不当独立时间点。
        // ★ 只为"冒号前是数字"这一种情况, "空降:03:45" 这类正常写法不受影响。
        if ((prev == ':' || prev == '：') && index >= 2 && char.IsAsciiDigit(s[index - 2]))
            return false;
        return true;
    }

    /// <summary>从 <paramref name="start"/>(一个数字)试着解析出时间点。</summary>
    private static bool TryParseAt(string s, int start, out TimestampSpan span)
    {
        span = default;

        // 第一段: 1~2 位数字
        var i = start;
        var firstDigits = ReadNumber(s, ref i, 2, out var first);
        if (firstDigits == 0) return false;
        if (i >= s.Length || !IsSeparator(s[i])) return false;
        i++;

        // 第二段: 必须恰好 2 位(秒; 或者三段时间里的分钟)
        var secondDigits = ReadNumber(s, ref i, 2, out var second);
        if (secondDigits != 2) return false;

        // 再跟一段就是 h:mm:ss; 否则是 m:ss
        if (i < s.Length && IsSeparator(s[i]))
        {
            var j = i + 1;
            var thirdDigits = ReadNumber(s, ref j, 2, out var third);
            if (thirdDigits != 2) return false;
            // 时:分:秒 —— 分与秒都必须 < 60, 时 0~99
            if (second >= 60 || third >= 60) return false;
            // 后面还是数字 ⇒ 这一串不是时间点(比如 1:02:034)
            if (j < s.Length && char.IsAsciiDigit(s[j])) return false;
            span = new TimestampSpan(start, j - start,
                (first * 3600L + second * 60L + third) * 1000);
            return true;
        }

        // 分:秒 —— 分 0~99, 秒必须 < 60。
        // ★ "03:60" 这种必须挡掉: 它不是合法时间, 多半是 "3.60" / 比分之类的笔误。
        if (second >= 60) return false;
        if (i < s.Length && char.IsAsciiDigit(s[i])) return false;
        span = new TimestampSpan(start, i - start, (first * 60L + second) * 1000);
        return true;
    }

    /// <summary>读最多 <paramref name="maxDigits"/> 位数字, 返回读到的位数。</summary>
    private static int ReadNumber(string s, ref int index, int maxDigits, out int value)
    {
        value = 0;
        var digits = 0;
        while (index < s.Length && digits < maxDigits && char.IsAsciiDigit(s[index]))
        {
            value = value * 10 + (s[index] - '0');
            digits++;
            index++;
        }
        return digits;
    }

    private static bool IsSeparator(char c) => c == ':' || c == '：';
}
