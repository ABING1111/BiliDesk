using System.Text.Json;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 专栏解析器: opus 段落(文字/标题/引用/代码/分割线/图片/链接卡)与旧版 HTML 兜底。
/// 样本按 /x/article/view 的真实字段形状精简。
/// </summary>
public class ArticleParserTests
{
    private static ArticleDocument Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var parsed = ArticleParser.ParseDocument(doc.RootElement.Clone());
        Assert.NotNull(parsed);
        return parsed!;
    }

    [Fact]
    public void 解析标题作者时间与评论目标()
    {
        var doc = Parse("""
        {
          "id": 123,
          "title": "标题 &amp; 副标题",
          "publish_time": 1723959548,
          "dyn_id_str": "987654321",
          "author": { "mid": 42, "name": "作者", "face": "//i0.hdslb.com/bfs/face/a.jpg" },
          "opus": { "content": { "paragraphs": [
            { "para_type": 1, "text": { "nodes": [ { "word": { "words": "正文" } } ] } }
          ] } }
        }
        """);

        Assert.Equal("123", doc.Id);
        Assert.Equal("标题 & 副标题", doc.Title);
        Assert.Equal("作者", doc.Author);
        Assert.Equal(42, doc.AuthorMid);
        Assert.Equal("https://i0.hdslb.com/bfs/face/a.jpg", doc.AuthorFace);
        Assert.Equal("987654321", doc.DynamicId);
        Assert.Equal(123, doc.CommentOid);
        Assert.Equal(12, doc.CommentType);
        Assert.Equal("https://www.bilibili.com/read/cv123/", doc.WebUrl);
        Assert.Single(doc.Blocks);
    }

    [Fact]
    public void 段落保留图文顺序与行内样式()
    {
        var doc = Parse("""
        {
          "id": 1,
          "opus": { "content": { "paragraphs": [
            { "para_type": 8, "heading": { "nodes": [ { "word": { "words": "小标题" } } ] } },
            { "para_type": 1, "text": { "nodes": [
              { "word": { "words": "普通" } },
              { "word": { "words": "加粗", "style": { "bold": true } } },
              { "rich": { "text": "链接", "jump_url": "//www.bilibili.com/video/BV1xx" } }
            ] } },
            { "para_type": 3 },
            { "para_type": 2, "pic": { "pics": [
              { "url": "//i0.hdslb.com/bfs/a.jpg", "width": 800, "height": 600 }
            ] } },
            { "para_type": 7, "code": { "content": "print(1)" } }
          ] } }
        }
        """);

        Assert.Equal(5, doc.Blocks.Count);
        Assert.Equal(ArticleBlockKind.Heading, doc.Blocks[0].Kind);
        Assert.Equal(ArticleBlockKind.Paragraph, doc.Blocks[1].Kind);
        Assert.True(doc.Blocks[1].Text[1].Bold);
        Assert.Equal("https://www.bilibili.com/video/BV1xx", doc.Blocks[1].Text[2].Link);
        Assert.Equal(ArticleBlockKind.Divider, doc.Blocks[2].Kind);
        Assert.Equal(ArticleBlockKind.Image, doc.Blocks[3].Kind);
        Assert.Equal(800, doc.Blocks[3].Image!.Width);
        Assert.Equal(ArticleBlockKind.Code, doc.Blocks[4].Kind);
        Assert.Equal("print(1)", doc.Blocks[4].PlainText);
    }

    [Fact]
    public void 列表与引用会展开成块()
    {
        var doc = Parse("""
        {
          "id": 2,
          "opus": { "content": { "paragraphs": [
            { "para_type": 5, "list": { "items": [
              { "order": 1, "nodes": [ { "word": { "words": "第一项" } } ] },
              { "order": 2, "nodes": [ { "word": { "words": "第二项" } } ] }
            ] } },
            { "para_type": 4, "text": { "nodes": [ { "word": { "words": "引用内容" } } ] } }
          ] } }
        }
        """);

        Assert.Equal(3, doc.Blocks.Count);
        Assert.StartsWith("1. ", doc.Blocks[0].PlainText);
        Assert.StartsWith("2. ", doc.Blocks[1].PlainText);
        Assert.Equal(ArticleBlockKind.Quote, doc.Blocks[2].Kind);
    }

    [Fact]
    public void 旧版HTML正文去标签并抽出图片()
    {
        var doc = Parse("""
        {
          "id": 3,
          "title": "旧版",
          "content": "<p>hello &amp; bye</p><img src=\"//i0.hdslb.com/bfs/b.jpg\">"
        }
        """);

        Assert.Equal("hello & bye", doc.Blocks[0].PlainText.Trim());
        Assert.Equal(ArticleBlockKind.Image, doc.Blocks[1].Kind);
        Assert.Equal("https://i0.hdslb.com/bfs/b.jpg", doc.Blocks[1].Image!.Url);
    }

    [Fact]
    public void 空文档返回null()
    {
        using var doc = JsonDocument.Parse("{ }");
        Assert.Null(ArticleParser.ParseDocument(doc.RootElement.Clone()));
    }

    [Fact]
    public void 投影成动态文章时文字与图片都保留()
    {
        var doc = Parse("""
        {
          "id": 4,
          "opus": { "content": { "paragraphs": [
            { "para_type": 1, "text": { "nodes": [ { "word": { "words": "第一段" } } ] } },
            { "para_type": 2, "pic": { "pics": [ { "url": "https://i0.hdslb.com/bfs/c.jpg" } ] } },
            { "para_type": 1, "text": { "nodes": [ { "word": { "words": "第二段" } } ] } }
          ] } }
        }
        """);

        var article = ArticleParser.ToDynamicArticle(doc);
        Assert.Equal("第一段\n第二段", article.Text);
        Assert.Single(article.Images);
    }

    [Fact]
    public void 解析统计与文集()
    {
        using var statsDoc = JsonDocument.Parse("""
        {
          "like": 1, "favorite": 0,
          "stats": { "like": 12, "favorite": 3, "share": 4, "reply": 5 }
        }
        """);
        var stats = ArticleParser.ParseStats(statsDoc.RootElement.Clone());
        Assert.True(stats.Liked);
        Assert.False(stats.Favorited);
        Assert.Equal(12, stats.Likes);
        Assert.Equal(3, stats.Favorites);
        Assert.Equal(4, stats.Forwards);
        Assert.Equal(5, stats.Comments);

        using var collectionDoc = JsonDocument.Parse("""
        {
          "list": { "id": 77, "name": "文集名", "read": 100, "words": 2000 },
          "author": { "mid": 9, "name": "作者" },
          "articles": [
            { "id": 11, "title": "第一篇", "summary": "摘要", "image_urls": ["//i0.hdslb.com/a.jpg"], "stats": { "view": 8 } }
          ]
        }
        """);
        var collection = ArticleParser.ParseCollection(collectionDoc.RootElement.Clone(), 77);
        Assert.NotNull(collection);
        Assert.Equal("文集名", collection!.Name);
        Assert.Equal(9, collection.AuthorMid);
        Assert.Single(collection.Entries);
        Assert.Equal("11", collection.Entries[0].ArticleId);
        Assert.Equal(8, collection.Entries[0].Views);
    }
}
