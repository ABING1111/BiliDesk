using System;
using System.Collections.Generic;

namespace BiliDesk.Models;

/// <summary>专栏正文的块类型(与 opus.content.paragraphs 的 para_type 对应)。</summary>
public enum ArticleBlockKind
{
    Paragraph = 0,
    Heading,
    Quote,
    Code,
    Divider,
    Image,
}

/// <summary>专栏正文里的一段带样式文字。</summary>
public sealed class ArticleTextRun
{
    public string Text { get; set; } = "";
    public string Link { get; set; } = "";
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Strike { get; set; }
}

/// <summary>专栏正文的一个块: 文字段落 / 标题 / 引用 / 代码 / 分割线 / 图片。</summary>
public sealed class ArticleBlock
{
    public ArticleBlockKind Kind { get; set; }
    public List<ArticleTextRun> Text { get; } = new();
    public DynamicImage? Image { get; set; }

    /// <summary>标题级别(1~3); 非标题块为 0。</summary>
    public int Level { get; set; }

    public string PlainText
    {
        get
        {
            var parts = new List<string>(Text.Count);
            foreach (var run in Text) parts.Add(run.Text);
            return string.Concat(parts);
        }
    }
}

/// <summary>专栏统计(viewinfo)。</summary>
public sealed class ArticleStats
{
    public bool? Liked { get; set; }
    public bool? Favorited { get; set; }
    public long Likes { get; set; }
    public long Favorites { get; set; }
    public long Forwards { get; set; }
    public long Comments { get; set; }
    public bool LikeForbidden { get; set; }
    public bool ForwardForbidden { get; set; }
}

/// <summary>文章所属文集(轻量引用)。</summary>
public sealed class ArticleCollectionRef
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Count { get; set; } = "";
}

/// <summary>
/// 一篇专栏的完整阅读数据。
/// 与 <see cref="DynamicArticle"/> 的关系: 那个只是动态详情用的"文字 + 图片"投影,
/// 这里保留段落/标题/引用/图片的顺序与行内样式, 供独立阅读页使用。
/// </summary>
public sealed class ArticleDocument
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public long AuthorMid { get; set; }
    public string AuthorFace { get; set; } = "";
    public long Pubdate { get; set; }
    public string DynamicId { get; set; } = "";
    public string WebUrl { get; set; } = "";
    public string AccessMessage { get; set; } = "";
    public ArticleCollectionRef? Collection { get; set; }
    public ArticleStats? Stats { get; set; }
    public int CommentCount { get; set; }
    public long CommentOid { get; set; }
    public int CommentType { get; set; } = 12;
    public List<ArticleBlock> Blocks { get; } = new();

    public bool HasBlocks => Blocks.Count > 0;
    public bool HasAccessMessage => !string.IsNullOrWhiteSpace(AccessMessage);

    public string PubText => Pubdate > 0
        ? DateTimeOffset.FromUnixTimeSeconds(Pubdate).LocalDateTime.ToString("yyyy-MM-dd HH:mm")
        : "";
}

/// <summary>文集里的一条专栏。</summary>
public sealed class ArticleCollectionEntry
{
    public string ArticleId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Cover { get; set; } = "";
    public long Views { get; set; }

    public string ViewsText => Views > 0 ? VideoItem.FormatCount(Views) + " 阅读" : "";
}

/// <summary>文集页数据。</summary>
public sealed class ArticleCollection
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public long AuthorMid { get; set; }
    public string Cover { get; set; } = "";
    public long Views { get; set; }
    public long Words { get; set; }
    public List<ArticleCollectionEntry> Entries { get; } = new();

    public string MetaText
    {
        get
        {
            var parts = new List<string>(3) { Entries.Count + " 篇专栏" };
            if (Words > 0) parts.Add(VideoItem.FormatCount(Words) + " 字");
            if (Views > 0) parts.Add(VideoItem.FormatCount(Views) + " 阅读");
            return string.Join(" · ", parts);
        }
    }
}
