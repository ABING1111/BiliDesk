using System;
using System.Text.Json;
using BiliDesk.Models;
using BiliDesk.Utils;

namespace BiliDesk.Helpers;

/// <summary>
/// 解析私信里的「分享卡片」(issue #148: 转发到私信的视频只剩标题、点不了)。
///
/// ★ 为什么单独抽成纯函数: 分享卡片的 content 结构服务端写得很松(字段可缺、类型可能是
///   数字也可能是字符串、个别客户端还会再包一层 {"content":"{...}"}), 宽容解析最容易写错;
///   抽出来不碰网络、不碰 WPF, 就能拿真实响应喂给单测断言"缺字段也别整页空白"。
///
/// ★ 两类来源:
///   · <c>msg_type=7</c> 分享消息 —— source 标明分享内容类型:
///     5=视频 6=专栏 7/16/17=番剧 8=音乐 9=国产动画 10=图片 11=动态 2=相册 3=纯文字;
///     视频(source=5)通常带 bvid, 结构形如
///     <c>{"author":"…","source":5,"thumb":"…","title":"…","bvid":"BV…"}</c>。
///   · <c>msg_type=11</c> 视频推送 —— 结构形如
///     <c>{"title":"…","cover":"…","rid":740817783,"bvid":"BV…"}</c>,
///     部分版本只给 rid 不给 bvid, 这里用本地 av→bv 换算兜底。
/// </summary>
public static class MsgShareParser
{
    /// <summary>解析一条分享/视频推送消息的 content。认不出分享结构时返回 null(由调用方回落旧行为)。</summary>
    public static MsgShare? Parse(string? contentJson, int msgType)
    {
        if (string.IsNullOrWhiteSpace(contentJson)) return null;

        if (!TryParseObject(contentJson, out var root)) return null;

        // ★ 个别客户端把整个对象再包一层 {"content":"{...}"}: 内层才是真正的分享 JSON。
        //   仅当外层不是分享形状时才解这一层 —— 文字消息也有 content 字段, 不能抢先解。
        if (!LooksLikeShare(root) &&
            root.TryGetProperty("content", out var inner) &&
            inner.ValueKind == JsonValueKind.String &&
            TryParseObject(inner.GetString(), out var unpacked))
        {
            root = unpacked;
        }

        if (!LooksLikeShare(root)) return null;

        var share = new MsgShare { MsgType = msgType };

        if (msgType == 11) FillFromVideoPush(share, root);
        else FillFromShare(share, root);

        // 标题兜底: 主标题取不到时用副标题/描述, 再不行留空(界面会显示占位)
        if (share.Title.Length == 0)
        {
            if (msgType == 11) share.Title = GetStr(root, "desc");
        }

        // 能换算/提取到 bvid 的, 一律按"视频"处理(哪怕 source 标错)
        if (share.Bvid.Length == 0) share.Bvid = ExtractBvidFallback(share.Url);
        share.IsVideo = share.IsVideo || share.Bvid.Length > 0;
        if (share.KindText.Length == 0) share.KindText = share.IsVideo ? "视频" : "分享";
        if (share.IsVideo && share.KindText != "视频" && share.Bvid.Length > 0) share.KindText = "视频";

        return share;
    }

    /// <summary>msg_type=7 分享消息</summary>
    private static void FillFromShare(MsgShare share, JsonElement root)
    {
        share.Source = GetInt(root, "source");
        share.Title = GetStr(root, "title");
        if (share.Title.Length == 0) share.Title = GetStr(root, "headline");
        share.Author = GetStr(root, "author");
        share.CoverUrl = UrlUtil.Normalize(GetStr(root, "thumb"));
        if (share.CoverUrl.Length == 0) share.CoverUrl = UrlUtil.Normalize(GetStr(root, "cover"));
        share.Url = GetStr(root, "url");

        // bvid: 直取; 没有就用 id 换算(source=5 时 id 是 avid)
        share.Bvid = GetStr(root, "bvid");
        if (share.Bvid.Length == 0 && share.Source == 5)
        {
            var aid = GetLong(root, "id");
            if (aid > 0) share.Bvid = UrlParser.AvToBv(aid);
        }

        share.KindText = share.Source switch
        {
            5 => "视频",
            6 => "专栏",
            7 or 16 or 17 => "番剧",
            8 => "音乐",
            9 => "国产动画",
            10 => "图片",
            11 => "动态",
            2 => "相册",
            3 => "文字",
            _ => "分享"
        };
        share.IsVideo = share.Source == 5 || share.Bvid.Length > 0;
    }

    /// <summary>msg_type=11 视频推送</summary>
    private static void FillFromVideoPush(MsgShare share, JsonElement root)
    {
        share.Title = GetStr(root, "title");
        share.CoverUrl = UrlUtil.Normalize(GetStr(root, "cover"));
        share.Desc = GetStr(root, "desc");
        share.Bvid = GetStr(root, "bvid");
        if (share.Bvid.Length == 0)
        {
            var rid = GetLong(root, "rid");
            if (rid > 0) share.Bvid = UrlParser.AvToBv(rid);
        }
        // ★ attach_msg 里是"UP 主签名", 不是作者名 —— 不拿来当 Author, 免得把签名当人名显示。
        if (share.Bvid.Length > 0) share.Url = "https://www.bilibili.com/video/" + share.Bvid;
        share.KindText = "视频";
        share.IsVideo = true;
    }

    /// <summary>从 url 里抠 BV 号(有些分享只给 b23/网页链接, 但路径里带 BV)</summary>
    private static string ExtractBvidFallback(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var bvid = UrlParser.ExtractBvid(url);
        return bvid ?? "";
    }

    /// <summary>外层对象是不是"分享形状"——至少要有个能识别身份/内容的字段。</summary>
    private static bool LooksLikeShare(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        return root.TryGetProperty("bvid", out _) ||
               root.TryGetProperty("title", out _) ||
               root.TryGetProperty("headline", out _) ||
               root.TryGetProperty("thumb", out _) ||
               root.TryGetProperty("cover", out _) ||
               root.TryGetProperty("source", out _) ||
               root.TryGetProperty("rid", out _);
    }

    private static bool TryParseObject(string? json, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone(); // Clone: doc 释放后仍可用
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetStr(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.String || v.ValueKind == JsonValueKind.Number)
            ? v.ToString() : "";

    /// <summary>
    /// 取整数: 服务端偶尔把 source/id/rid 下发成**字符串**(如 "5"), 也会下发 1.0 这种小数。
    /// 两种都认, 认不出才返回 0 —— 别让一个类型漂移把整张卡片打成 null。
    /// </summary>
    private static long GetLong(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt64(out var l)) return l;
            return (long)v.GetDouble();
        }
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (long.TryParse(s, out var sl)) return sl;
            if (double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var sd)) return (long)sd;
        }
        return 0;
    }

    private static int GetInt(JsonElement e, string name) => (int)GetLong(e, name);
}
