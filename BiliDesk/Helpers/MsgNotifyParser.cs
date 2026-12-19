using System;
using System.Collections.Generic;
using System.Text.Json;
using BiliDesk.Models;
using BiliDesk.Utils;

namespace BiliDesk.Helpers;

/// <summary>
/// 解析官方通知消息（msg_type=10）的 content：创作助手 / 社区中心 / 系统通知等。
///
/// 字段与网页版 message.bilibili.com 的 MsgNotify 卡片一致：
///   · title / text：标题与正文（text 保留换行）；
///   · modules：信息行数组（title / detail 两列）；
///   · biz_content.cover / backup_cover：右侧封面图（132×74）；
///   · jump_uri / jump_text（以及 _2 / _3、*_config）：底部跳转按钮；
///   · notifier：发送者头像 / 昵称 / 主页链接。
/// 抽成纯函数便于单测：字段缺失 / null / 数字当字符串等边界都能直接喂断言。
/// </summary>
public static class MsgNotifyParser
{
    /// <summary>解析一条通知消息的 content；认不出通知结构时返回 null（由调用方回落旧行为）。</summary>
    public static MsgNotify? Parse(string? contentJson)
    {
        if (string.IsNullOrWhiteSpace(contentJson)) return null;
        if (!TryParseObject(contentJson, out var root)) return null;

        // 个别客户端把内容再包一层 {"content":"{...}"}；外层不像通知形状时才拆。
        if (!LooksLikeNotify(root) &&
            root.TryGetProperty("content", out var inner) &&
            inner.ValueKind == JsonValueKind.String &&
            TryParseObject(inner.GetString(), out var unpacked))
        {
            root = unpacked;
        }
        if (!LooksLikeNotify(root)) return null;

        var notify = new MsgNotify
        {
            Title = GetStr(root, "title"),
            Text = GetStr(root, "text"),
        };

        // modules：每一项 {title, detail}
        if (root.TryGetProperty("modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in mods.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var title = GetStr(m, "title");
                var detail = GetStr(m, "detail");
                if (title.Length == 0 && detail.Length == 0) continue;
                notify.Modules.Add(new MsgNotifyModule { Title = title, Detail = detail });
            }
        }

        // 封面：biz_content.cover / backup_cover（个别通知直接给 root.cover）
        var cover = "";
        if (root.TryGetProperty("biz_content", out var biz) && biz.ValueKind == JsonValueKind.Object)
        {
            cover = GetStr(biz, "cover");
            if (cover.Length == 0) cover = GetStr(biz, "backup_cover");
        }
        if (cover.Length == 0) cover = GetStr(root, "cover");
        notify.CoverUrl = UrlUtil.Normalize(cover);

        // notifier：发送者头像 / 昵称 / 主页
        if (root.TryGetProperty("notifier", out var notifier) && notifier.ValueKind == JsonValueKind.Object)
        {
            notify.NotifierName = GetStr(notifier, "nickname");
            notify.NotifierAvatarUrl = UrlUtil.Normalize(GetStr(notifier, "avatar_url"));
            notify.NotifierUrl = GetStr(notifier, "jump_url");
        }

        // 封面点击跳转地址：网页版用根对象的 jump_uri
        notify.CoverLinkUrl = GetStr(root, "jump_uri");

        // 底部按钮：按网页版/文档规则从 config 取 web_uri → all_uri → 根 jump_uri，
        // 文案 config.text → 根 jump_text → "查看详情"。
        AddButton(notify, root, 1);
        AddButton(notify, root, 2);
        AddButton(notify, root, 3);

        // 封面没给根 jump_uri 时退回第一个按钮的地址，避免封面点了没反应。
        if (notify.CoverLinkUrl.Length == 0 && notify.Buttons.Count > 0)
            notify.CoverLinkUrl = notify.Buttons[0].Url;

        return notify;
    }

    private static void AddButton(MsgNotify notify, JsonElement root, int index)
    {
        var cfgName = index == 1 ? "jump_uri_config" : $"jump_uri_{index}_config";
        var uriKey = index == 1 ? "jump_uri" : $"jump_uri_{index}";
        var textKey = index == 1 ? "jump_text" : $"jump_text_{index}";

        var uri = "";
        var text = "";
        if (root.TryGetProperty(cfgName, out var cfg) && cfg.ValueKind == JsonValueKind.Object)
        {
            uri = GetStr(cfg, "web_uri");
            if (uri.Length == 0) uri = GetStr(cfg, "all_uri");
            text = GetStr(cfg, "text");
        }
        if (uri.Length == 0) uri = GetStr(root, uriKey);
        if (text.Length == 0) text = GetStr(root, textKey);

        uri = uri.Trim();
        if (uri.Length == 0) return;
        text = text.Trim();
        if (text.Length == 0) text = "查看详情";
        notify.Buttons.Add(new MsgNotifyButton { Text = text, Url = uri });
    }

    /// <summary>外层对象是不是"通知形状"：至少要认出一个通知字段。</summary>
    private static bool LooksLikeNotify(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        return root.TryGetProperty("title", out _) ||
               root.TryGetProperty("text", out _) ||
               root.TryGetProperty("modules", out _) ||
               root.TryGetProperty("biz_content", out _) ||
               root.TryGetProperty("notifier", out _) ||
               root.TryGetProperty("jump_uri", out _) ||
               root.TryGetProperty("jump_uri_config", out _) ||
               root.TryGetProperty("jump_text", out _);
    }

    /// <summary>
    /// 把通知里的跳转地址归一成可在应用里打开的地址：
    ///   · //host/path、/path → https；
    ///   · bilibili:// 常见路径（video / space / live / article / bangumi / search）→ 对应 https 页面；
    ///   · 其余原样返回（由调用方决定能否处理）。
    /// </summary>
    public static string ResolveUrl(string? raw)
    {
        var url = (raw ?? "").Trim();
        if (url.Length == 0) return "";
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith("/", StringComparison.Ordinal)) return "https://www.bilibili.com" + url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return url;

        if (!url.StartsWith("bilibili://", StringComparison.OrdinalIgnoreCase)) return url;

        var rest = url.Substring("bilibili://".Length).TrimStart('/');
        var q = rest.IndexOf('?');
        var path = q >= 0 ? rest[..q] : rest;
        var query = q >= 0 ? rest[q..] : "";
        var trimmed = path.TrimEnd('/');

        if (trimmed.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            return "https://www.bilibili.com/" + trimmed + query;
        if (trimmed.StartsWith("space/", StringComparison.OrdinalIgnoreCase))
            return "https://space.bilibili.com/" + trimmed.Substring("space/".Length) + query;
        if (trimmed.StartsWith("live/", StringComparison.OrdinalIgnoreCase))
            return "https://live.bilibili.com/" + trimmed.Substring("live/".Length) + query;
        if (trimmed.StartsWith("article/", StringComparison.OrdinalIgnoreCase))
        {
            var id = trimmed.Substring("article/".Length);
            if (!id.StartsWith("cv", StringComparison.OrdinalIgnoreCase)) id = "cv" + id;
            return "https://www.bilibili.com/read/" + id + query;
        }
        if (trimmed.StartsWith("bangumi/play/", StringComparison.OrdinalIgnoreCase))
            return "https://www.bilibili.com/" + trimmed + query;
        if (trimmed.StartsWith("bangumi/season/", StringComparison.OrdinalIgnoreCase))
            return "https://www.bilibili.com/bangumi/play/ss" +
                   trimmed.Substring("bangumi/season/".Length) + query;
        if (trimmed.StartsWith("search", StringComparison.OrdinalIgnoreCase))
            return "https://search.bilibili.com/all" + (query.Length > 0 ? query : "");

        // 未识别的 bilibili:// 路径：兜底到主站，至少不是死链。
        return "https://www.bilibili.com/" + trimmed + query;
    }

    private static string GetStr(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.String || v.ValueKind == JsonValueKind.Number)
            ? v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : v.ToString()
            : "";

    private static bool TryParseObject(string? json, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
