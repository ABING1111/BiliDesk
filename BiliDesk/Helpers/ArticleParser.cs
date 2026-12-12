using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// 专栏解析器: 把 <c>/x/article/view</c> 的 data 解析成可排版的 <see cref="ArticleDocument"/>。
///
/// ★ 与动态详情的分工: 动态详情只需要"文字 + 全部图片", 用
///   <see cref="ToDynamicArticle"/> 投影即可; 独立阅读页要保留段落顺序、标题/引用/代码/图片
///   的行内样式, 所以这里解析成 block 列表。
/// </summary>
public static class ArticleParser
{
    private static readonly Regex ImgSrcRegex = new(
        "(?is)<img[^>]+(?:data-src|src)\\s*=\\s*[\"']([^\"']+)",
        RegexOptions.Compiled);

    public static ArticleDocument? ParseDocument(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;

        var id = GetIdStr(data, "id");
        if (id.Length == 0) id = GetIdStr(data, "cv_id");

        var doc = new ArticleDocument
        {
            Id = id,
            Title = WebUtility.HtmlDecode(GetStr(data, "title")).Trim(),
            Pubdate = GetLong(data, "publish_time"),
            DynamicId = GetIdStr(data, "dyn_id_str"),
            WebUrl = id.Length > 0 ? "https://www.bilibili.com/read/cv" + id + "/" : "",
            CommentOid = long.TryParse(id, out var cv) ? cv : 0,
            CommentType = 12,
        };

        if (data.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object)
        {
            doc.Author = WebUtility.HtmlDecode(GetStr(author, "name")).Trim();
            doc.AuthorMid = GetLong(author, "mid");
            doc.AuthorFace = UrlUtil.Normalize(GetStr(author, "face"));
        }

        if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Object)
            doc.Collection = new ArticleCollectionRef
            {
                Id = GetLong(list, "id"),
                Name = GetStr(list, "name").Trim(),
                Count = GetStr(list, "count").Trim(),
            };

        if (doc.Collection == null && GetLong(data, "list_id") is var listId && listId > 0)
            doc.Collection = new ArticleCollectionRef { Id = listId };

        // 新版: opus.content.paragraphs
        if (data.TryGetProperty("opus", out var opus) && opus.ValueKind == JsonValueKind.Object &&
            opus.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("paragraphs", out var paragraphs) &&
            paragraphs.ValueKind == JsonValueKind.Array)
        {
            AppendParagraphs(paragraphs, doc.Blocks, 0);
        }

        // 旧版: content 是 HTML。新版也可能只给 content 文字, 按缺什么补什么。
        if (doc.Blocks.Count == 0 &&
            data.TryGetProperty("content", out var html) && html.ValueKind == JsonValueKind.String)
        {
            var raw = html.GetString() ?? "";
            if (raw.Length > 0)
            {
                var text = StripHtml(raw).Trim();
                if (text.Length > 0) AddTextBlock(doc.Blocks, text);
                foreach (Match m in ImgSrcRegex.Matches(raw))
                {
                    var url = UrlUtil.Normalize(m.Groups[1].Value);
                    if (url.Length > 0) AddImageBlock(doc.Blocks, url, 0, 0);
                }
            }
        }

        // 兜底: 至少把 image_urls 收进来
        if (doc.Blocks.Count == 0 &&
            data.TryGetProperty("image_urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in urls.EnumerateArray())
            {
                if (u.ValueKind != JsonValueKind.String) continue;
                var url = UrlUtil.Normalize(u.GetString());
                if (url.Length > 0) AddImageBlock(doc.Blocks, url, 0, 0);
            }
        }

        if (doc.Title.Length == 0 && doc.Blocks.Count == 0) return null;
        return doc;
    }

    public static DynamicArticle ToDynamicArticle(ArticleDocument doc)
    {
        var article = new DynamicArticle();
        var sb = new StringBuilder();
        foreach (var block in doc.Blocks)
        {
            if (block.Kind == ArticleBlockKind.Image)
            {
                if (block.Image != null) article.Images.Add(block.Image);
                continue;
            }
            if (block.Kind == ArticleBlockKind.Divider) continue;
            var text = block.PlainText.Trim();
            if (text.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(text);
        }
        article.Text = sb.ToString().Trim();
        return article;
    }

    public static ArticleStats ParseStats(JsonElement data)
    {
        var stats = new ArticleStats();
        if (data.ValueKind != JsonValueKind.Object) return stats;

        if (data.TryGetProperty("stats", out var s) && s.ValueKind == JsonValueKind.Object)
        {
            stats.Likes = GetLong(s, "like");
            stats.Favorites = GetLong(s, "favorite");
            stats.Forwards = GetLong(s, "share");
            stats.Comments = GetLong(s, "reply");
        }

        stats.Liked = ReadBoolStatus(data, "like");
        stats.Favorited = ReadBoolStatus(data, "favorite");
        stats.ForwardForbidden = GetBool(data, "disable_share");

        if (data.TryGetProperty("like", out var like) && like.ValueKind == JsonValueKind.Object)
            stats.LikeForbidden = GetBool(like, "forbidden") || GetBool(like, "disabled");
        if (data.TryGetProperty("favorite", out var fav) && fav.ValueKind == JsonValueKind.Object &&
            (GetBool(fav, "forbidden") || GetBool(fav, "disabled")))
            stats.Favorited = null;

        return stats;
    }

    public static ArticleCollection? ParseCollection(JsonElement data, long fallbackId)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        if (!data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Object)
            return null;

        var listId = GetLong(list, "id");
        var collection = new ArticleCollection
        {
            Id = listId > 0 ? listId : fallbackId,
            Name = GetStr(list, "name").Trim(),
            Cover = UrlUtil.Normalize(GetStr(list, "image_url")),
            Views = GetLong(list, "read"),
            Words = GetLong(list, "words"),
        };

        if (data.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object)
        {
            collection.Author = GetStr(author, "name").Trim();
            collection.AuthorMid = GetLong(author, "mid");
        }
        if (collection.AuthorMid <= 0) collection.AuthorMid = GetLong(list, "mid");

        if (data.TryGetProperty("articles", out var articles) && articles.ValueKind == JsonValueKind.Array)
        {
            foreach (var raw in articles.EnumerateArray())
            {
                if (raw.ValueKind != JsonValueKind.Object) continue;
                var articleId = GetIdStr(raw, "id");
                if (articleId.Length == 0) articleId = GetIdStr(raw, "dyn_id_str");
                if (articleId.Length == 0) continue;
                var cover = "";
                if (raw.TryGetProperty("image_urls", out var images) &&
                    images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
                    cover = UrlUtil.Normalize(images[0].GetString());
                collection.Entries.Add(new ArticleCollectionEntry
                {
                    ArticleId = articleId,
                    Title = WebUtility.HtmlDecode(GetStr(raw, "title")).Trim(),
                    Summary = WebUtility.HtmlDecode(GetStr(raw, "summary")).Trim(),
                    Cover = cover,
                    Views = GetNestedLong(raw, "stats", "view"),
                });
            }
        }

        return collection;
    }

    private static void AppendParagraphs(JsonElement paragraphs, List<ArticleBlock> blocks, int depth)
    {
        if (depth > 16 || paragraphs.ValueKind != JsonValueKind.Array) return;
        foreach (var p in paragraphs.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object) continue;
            switch (GetInt(p, "para_type"))
            {
                case 2:
                {
                    if (!p.TryGetProperty("pic", out var pic) || pic.ValueKind != JsonValueKind.Object)
                        break;
                    if (!pic.TryGetProperty("pics", out var pics) || pics.ValueKind != JsonValueKind.Array)
                        break;
                    foreach (var image in pics.EnumerateArray())
                    {
                        if (image.ValueKind != JsonValueKind.Object) continue;
                        var url = UrlUtil.Normalize(GetStr(image, "url"));
                        if (url.Length == 0) url = UrlUtil.Normalize(GetStr(image, "src"));
                        if (url.Length > 0)
                            AddImageBlock(blocks, url, GetInt(image, "width"), GetInt(image, "height"));
                    }
                    break;
                }
                case 3:
                    blocks.Add(new ArticleBlock { Kind = ArticleBlockKind.Divider });
                    break;
                case 4:
                {
                    var text = ReadTextRuns(p, "text");
                    if (text.Count > 0)
                    {
                        var block = new ArticleBlock { Kind = ArticleBlockKind.Quote };
                        block.Text.AddRange(text);
                        blocks.Add(block);
                    }
                    if (p.TryGetProperty("blockquote", out var quote) && quote.ValueKind == JsonValueKind.Object &&
                        quote.TryGetProperty("children", out var children))
                        AppendParagraphs(children, blocks, depth + 1);
                    break;
                }
                case 5:
                {
                    if (!p.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Object)
                        break;
                    if (list.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in items.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            var runs = ReadTextRuns(item, "nodes");
                            if (runs.Count == 0) continue;
                            var order = GetInt(item, "order");
                            var prefix = order > 0 ? order + ". " : "• ";
                            var block = new ArticleBlock { Kind = ArticleBlockKind.Paragraph };
                            block.Text.Add(new ArticleTextRun { Text = prefix });
                            block.Text.AddRange(runs);
                            blocks.Add(block);
                        }
                    }
                    if (list.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                        foreach (var child in children.EnumerateArray())
                            if (child.ValueKind == JsonValueKind.Object &&
                                child.TryGetProperty("children", out var nested))
                                AppendParagraphs(nested, blocks, depth + 1);
                    break;
                }
                case 6:
                {
                    var title = ReadLinkCardTitle(p);
                    if (title.Text.Length > 0) AddRuns(blocks, new List<ArticleTextRun> { title });
                    break;
                }
                case 7:
                {
                    var code = "";
                    if (p.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Object)
                        code = GetStr(codeEl, "content");
                    if (code.Length > 0)
                    {
                        var block = new ArticleBlock { Kind = ArticleBlockKind.Code };
                        block.Text.Add(new ArticleTextRun { Text = code });
                        blocks.Add(block);
                        break;
                    }

                    // 兼容旧样本: 早期解析器把链接卡读在 para_type=7 上。
                    var linkTitle = ReadLinkCardTitle(p);
                    if (linkTitle.Text.Length > 0) AddRuns(blocks, new List<ArticleTextRun> { linkTitle });
                    break;
                }
                case 8:
                {
                    var runs = ReadTextRuns(p, "heading");
                    if (runs.Count == 0) runs = ReadTextRuns(p, "text");
                    if (runs.Count > 0)
                    {
                        var block = new ArticleBlock { Kind = ArticleBlockKind.Heading, Level = 2 };
                        block.Text.AddRange(runs);
                        blocks.Add(block);
                    }
                    break;
                }
                default:
                {
                    var runs = ReadTextRuns(p, "text");
                    if (runs.Count > 0)
                    {
                        var block = new ArticleBlock { Kind = ArticleBlockKind.Paragraph };
                        block.Text.AddRange(runs);
                        blocks.Add(block);
                    }
                    break;
                }
            }
        }
    }

    private static List<ArticleTextRun> ReadTextRuns(JsonElement p, string property)
    {
        var runs = new List<ArticleTextRun>();
        if (!p.TryGetProperty(property, out var text)) return runs;

        // 列表项直接给 nodes 数组; 普通段落则是 text/heading 对象里的 nodes。
        if (text.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in text.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                var run = ReadNode(node);
                if (run != null && run.Text.Length > 0) runs.Add(run);
            }
            return runs;
        }

        if (text.ValueKind != JsonValueKind.Object) return runs;
        if (text.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                var run = ReadNode(node);
                if (run != null && run.Text.Length > 0) runs.Add(run);
            }
            return runs;
        }

        var plain = GetStr(text, "text");
        if (plain.Length > 0) runs.Add(new ArticleTextRun { Text = plain });
        return runs;
    }

    private static ArticleTextRun? ReadNode(JsonElement node)
    {
        JsonElement raw = node;
        if (node.TryGetProperty("rich", out var rich) && rich.ValueKind == JsonValueKind.Object)
            raw = rich;
        else if (node.TryGetProperty("word", out var word) && word.ValueKind == JsonValueKind.Object)
            raw = word;

        var text = GetStr(raw, "text");
        if (text.Length == 0) text = GetStr(raw, "orig_text");
        if (text.Length == 0) text = GetStr(raw, "words");
        if (text.Length == 0) text = GetStr(raw, "latex_content");
        if (text.Length == 0) return null;

        var run = new ArticleTextRun { Text = text };
        if (raw.TryGetProperty("style", out var style) && style.ValueKind == JsonValueKind.Object)
        {
            run.Bold = GetBool(style, "bold");
            run.Italic = GetBool(style, "italic");
            run.Strike = GetBool(style, "strikethrough");
        }

        var jump = GetStr(raw, "jump_url");
        if (jump.Length == 0) jump = GetStr(raw, "uri");
        if (jump.Length > 0) run.Link = UrlUtil.Normalize(jump);

        // @ 提及: rich.type=RICH_TEXT_NODE_TYPE_AT + rid
        if (GetStr(raw, "type") == "RICH_TEXT_NODE_TYPE_AT")
        {
            var mid = GetLong(raw, "rid");
            if (mid > 0) run.Link = "https://space.bilibili.com/" + mid;
        }
        return run;
    }

    private static ArticleTextRun ReadLinkCardTitle(JsonElement p)
    {
        if (!p.TryGetProperty("link_card", out var linkCard) || linkCard.ValueKind != JsonValueKind.Object)
            return new ArticleTextRun();
        if (!linkCard.TryGetProperty("card", out var card) || card.ValueKind != JsonValueKind.Object)
            return new ArticleTextRun();

        // 旧形态(动态详情一直在用的那一份): card.show_text / link_card.default_text
        var direct = GetStr(card, "show_text");
        if (direct.Length == 0) direct = GetStr(linkCard, "default_text");
        if (direct.Length > 0)
            return new ArticleTextRun { Text = WebUtility.HtmlDecode(direct) };

        foreach (var key in new[]
                 {
                     "ugc", "live", "opus", "common", "music", "item_null",
                     "eva3_video", "eva3_opus", "eva3_user", "eva3_comment", "eva3_vote"
                 })
        {
            if (!card.TryGetProperty(key, out var raw) || raw.ValueKind != JsonValueKind.Object) continue;
            var info = raw;
            if (raw.TryGetProperty("info", out var nested) && nested.ValueKind == JsonValueKind.Object)
                info = nested;
            var title = GetStr(info, "title");
            if (title.Length == 0) title = GetStr(info, "text");
            if (title.Length == 0) title = GetStr(info, "name");
            if (title.Length == 0) continue;
            var run = new ArticleTextRun { Text = WebUtility.HtmlDecode(title) };
            var link = GetStr(info, "jump_url");
            if (link.Length == 0) link = GetStr(info, "uri");
            if (link.Length > 0) run.Link = UrlUtil.Normalize(link);
            return run;
        }
        return new ArticleTextRun();
    }

    private static void AddRuns(List<ArticleBlock> blocks, List<ArticleTextRun> runs)
    {
        var block = new ArticleBlock { Kind = ArticleBlockKind.Paragraph };
        block.Text.AddRange(runs);
        blocks.Add(block);
    }

    private static void AddRuns(ArticleBlock block, List<ArticleTextRun> runs) => block.Text.AddRange(runs);

    private static void AddTextBlock(List<ArticleBlock> blocks, string text)
    {
        var block = new ArticleBlock { Kind = ArticleBlockKind.Paragraph };
        block.Text.Add(new ArticleTextRun { Text = text });
        blocks.Add(block);
    }

    private static void AddImageBlock(List<ArticleBlock> blocks, string url, int width, int height)
    {
        blocks.Add(new ArticleBlock
        {
            Kind = ArticleBlockKind.Image,
            Image = new DynamicImage
            {
                Url = url,
                ThumbUrl = DynamicParser.MakeThumb(url, 480),
                DetailUrl = DynamicParser.MakeThumb(url, 720),
                Width = width,
                Height = height,
            },
        });
    }

    private static bool? ReadBoolStatus(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.GetInt32() != 0,
            JsonValueKind.String => el.GetString() is "1" or "STATE_LIKE" or "STATE_FAVORITE"
                ? true
                : el.GetString() is "0" or "STATE_NONE" or "STATE_UNLIKE" or "STATE_UNFAVORITE"
                    ? false : null,
            _ => null,
        };
    }

    private static string StripHtml(string html)
    {
        var s = Regex.Replace(html, "(?i)<br\\s*/?>", "\n");
        s = Regex.Replace(s, "(?i)</p\\s*>", "\n");
        s = Regex.Replace(s, "<[^>]+>", "");
        s = WebUtility.HtmlDecode(s);
        return Regex.Replace(s, "[ \\t\\r]+", " ").Trim();
    }

    private static string GetStr(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    /// <summary>
    /// 读 id 类字段: 接口有时给数字、有时给字符串(专栏 id / 动态 id 都这样)。
    /// 只认字符串会把 <c>"id": 123</c> 读成空串, 阅读页就拿不到评论目标与网页地址。
    /// </summary>
    private static string GetIdStr(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.TryGetInt64(out var n) ? n.ToString(CultureInfo.InvariantCulture) : "",
            _ => "",
        };
    }

    private static int GetInt(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32() : 0;

    private static long GetLong(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static long GetNestedLong(JsonElement e, string parent, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(parent, out var p) ? GetLong(p, name) : 0;

    private static bool GetBool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.True ||
            (v.ValueKind == JsonValueKind.Number && v.GetInt32() != 0));
}
