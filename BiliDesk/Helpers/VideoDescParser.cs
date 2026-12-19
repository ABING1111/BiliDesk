using System;
using System.Collections.Generic;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 视频简介富文本解析: view 接口的 <c>desc_v2</c> → <see cref="VideoDescSegment"/> 列表(2026-12-19)。
///
/// ★ 为什么不能只拿 <c>desc</c> 纯文本自己扫 @:
///   真实接口里 <c>desc_v2</c> 已经把简介切好段并标了类型, 例如
///   BV1DAmDzFEtQ: <c>desc="模板参考：@晓晨Momore"</c>,
///   <c>desc_v2=[{raw_text:"模板参考：",type:1,biz_id:0},{raw_text:"晓晨Momore",type:2,biz_id:396961753}]</c>;
///   type=2 的那段是**真 @ 提及**, biz_id 就是对方 mid(可点进主页)。
///   而 "本作品使用@LibTV制作" 这类接口标成 type=1 的普通文字, 自己扫 @ 会把
///   "LibTV制作" 整串误染成提及 —— 所以有结构化段时以接口为准, 不再二次扫描。
/// ★ type=2 的 <c>raw_text</c> **不带 @**(真实响应实测), 渲染时由
///   <see cref="MentionDisplayText"/> 补回; 若哪天接口带了 @ 也不会重复加。
/// </summary>
public static class VideoDescParser
{
    /// <summary>desc_v2 里 type=2 表示 @ 提及。</summary>
    private const int TypeMention = 2;

    /// <summary>
    /// 解析 <c>desc_v2</c> 数组。不是数组 / 元素不合法时返回空列表(调用方退回纯文本 <c>desc</c>)。
    /// 空文本段直接跳过; type=2 即使 biz_id 缺失也保留为提及段(只染色不可点, 见 Mid==0 的分支)。
    /// </summary>
    public static List<VideoDescSegment> ParseSegments(JsonElement descV2)
    {
        var result = new List<VideoDescSegment>();
        if (descV2.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in descV2.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var text = ReadString(item, "raw_text");
            if (text.Length == 0) continue;

            var type = ReadInt(item, "type");
            var isMention = type == TypeMention;
            var mid = isMention ? ReadLong(item, "biz_id") : 0;
            result.Add(new VideoDescSegment
            {
                Text = text,
                IsMention = isMention,
                Mid = mid > 0 ? mid : 0,
            });
        }
        return result;
    }

    /// <summary>提及段实际显示的文字: 接口给的是昵称本身, 统一补上 @(已带则不重复)。</summary>
    public static string MentionDisplayText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        return raw[0] == '@' ? raw : "@" + raw;
    }

    private static string ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static int ReadInt(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : 0;

    private static long ReadLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return 0;
        if (v.TryGetInt64(out var n)) return n;
        if (v.TryGetDouble(out var d) && double.IsFinite(d)) return (long)d;
        return 0;
    }
}
