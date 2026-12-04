using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Utils;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 私信分享卡片解析(issue #148: 转发到私信的视频只剩标题、无法跳转)。
///
/// ★ 为什么值得单测: 分享/视频推送的 content 是服务端下发的一段松 JSON,
///   字段可缺、类型可能是数字也可能是字符串、个别客户端还再包一层。
///   解析写错的表现不是崩溃, 而是"卡片又变回一行标题"或"点进去是空白页" ——
///   只能靠拿真实响应喂进去断言钉住。
///   样例均摘自 bilibili-API-collect 的 private_msg_content.md。
/// </summary>
public class MsgShareParserTests
{
    // ---------------------------------------------------------------- msg_type=7 分享消息

    [Fact]
    public void Parse_分享视频_取出bvid标题作者封面()
    {
        const string json = """
        {
          "author": "森绫明希QwQ",
          "headline": "",
          "id": 246551172,
          "source": 5,
          "thumb": "http://i2.hdslb.com/bfs/archive/14ba78056f946ece8c954a10677ef6b07edb178.jpg",
          "title": "叫 我 大 东 瓜",
          "bvid": "BV16v411e7CW"
        }
        """;

        var s = MsgShareParser.Parse(json, 7);

        Assert.NotNull(s);
        Assert.Equal(7, s!.MsgType);
        Assert.Equal(5, s.Source);
        Assert.Equal("BV16v411e7CW", s.Bvid);
        Assert.Equal("叫 我 大 东 瓜", s.Title);
        Assert.Equal("森绫明希QwQ", s.Author);
        // UrlUtil.Normalize 会把 http:// 升成 https://
        Assert.Equal("https://i2.hdslb.com/bfs/archive/14ba78056f946ece8c954a10677ef6b07edb178.jpg", s.CoverUrl);
        Assert.True(s.IsVideo);
        Assert.Equal("视频", s.KindText);
    }

    [Fact]
    public void Parse_分享番剧_无bvid_保留url且不算视频()
    {
        const string json = """
        {
          "author": "某人",
          "id": 12345,
          "source": 7,
          "thumb": "//i0.hdslb.com/bfs/bangumi/a.jpg",
          "title": "某番剧",
          "url": "https://www.bilibili.com/bangumi/play/ss12345"
        }
        """;

        var s = MsgShareParser.Parse(json, 7);

        Assert.NotNull(s);
        Assert.Equal("番剧", s!.KindText);
        Assert.False(s.IsVideo);
        Assert.Equal("", s.Bvid);
        Assert.Equal("https://www.bilibili.com/bangumi/play/ss12345", s.Url);
        Assert.Equal("https://i0.hdslb.com/bfs/bangumi/a.jpg", s.CoverUrl);
    }

    [Fact]
    public void Parse_分享视频_缺bvid_用aid本地换算()
    {
        const string json = """{ "source": 5, "id": 246551172, "title": "只有aid" }""";

        var s = MsgShareParser.Parse(json, 7);

        Assert.NotNull(s);
        Assert.Equal(UrlParser.AvToBv(246551172), s!.Bvid);
        Assert.True(s.IsVideo);
        Assert.Equal("视频", s.KindText);
    }

    [Fact]
    public void Parse_分享视频_只给网页url_path里带BV也能识别()
    {
        const string json = """
        { "source": 5, "title": "链接型分享", "url": "https://www.bilibili.com/video/BV1xx411c7mD?share=1" }
        """;

        var s = MsgShareParser.Parse(json, 7);

        Assert.NotNull(s);
        Assert.Equal("BV1xx411c7mD", s!.Bvid);
        Assert.True(s.IsVideo);
    }

    // ---------------------------------------------------------------- msg_type=11 视频推送

    [Fact]
    public void Parse_视频推送_取出bvid与封面()
    {
        const string json = """
        {
          "title": "【2023拜年祭】测试开发板",
          "times": 308,
          "cover": "http://i2.hdslb.com/bfs/archive/880c937de9af758451aa94ee29771e0264c1903a.jpg",
          "rid": 740817783,
          "type_": 8,
          "desc": "一段简介",
          "bvid": "BV1Dk4y1E7MZ",
          "view": 13492,
          "danmaku": 5,
          "pub_date": 1683381582,
          "attach_msg": null
        }
        """;

        var s = MsgShareParser.Parse(json, 11);

        Assert.NotNull(s);
        Assert.Equal(11, s!.MsgType);
        Assert.Equal("BV1Dk4y1E7MZ", s.Bvid);
        Assert.Equal("【2023拜年祭】测试开发板", s.Title);
        Assert.Equal("https://i2.hdslb.com/bfs/archive/880c937de9af758451aa94ee29771e0264c1903a.jpg", s.CoverUrl);
        Assert.Equal("https://www.bilibili.com/video/BV1Dk4y1E7MZ", s.Url);
        Assert.Equal("视频", s.KindText);
        Assert.True(s.IsVideo);
    }

    [Fact]
    public void Parse_视频推送_缺bvid_用rid本地换算()
    {
        const string json = """{ "title": "只有rid", "rid": 740817783 }""";

        var s = MsgShareParser.Parse(json, 11);

        Assert.NotNull(s);
        Assert.Equal(UrlParser.AvToBv(740817783), s!.Bvid);
        Assert.True(s.IsVideo);
    }

    // ---------------------------------------------------------------- 兼容 / 容错

    [Fact]
    public void Parse_外层再包一层content也能解()
    {
        const string json = """
        { "content": "{\"source\":5,\"bvid\":\"BV16v411e7CW\",\"title\":\"包了一层\"}" }
        """;

        var s = MsgShareParser.Parse(json, 7);

        Assert.NotNull(s);
        Assert.Equal("BV16v411e7CW", s!.Bvid);
        Assert.Equal("包了一层", s.Title);
    }

    [Fact]
    public void Parse_数字字段是字符串也认()
    {
        // 个别版本把 source/id 下发成字符串
        const string json = """{ "source": "5", "id": "246551172", "title": "字符串数字" }""";

        var s = MsgShareParser.Parse(json, 7);

        Assert.NotNull(s);
        Assert.Equal(5, s!.Source);
        Assert.Equal(UrlParser.AvToBv(246551172), s.Bvid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"foo\":1}")]
    [InlineData("[1,2,3]")]
    public void Parse_无效或无关内容_返回null(string? json)
    {
        Assert.Null(MsgShareParser.Parse(json, 7));
        Assert.Null(MsgShareParser.Parse(json, 11));
    }

    [Fact]
    public void PreviewText_带类型前缀()
    {
        var s = MsgShareParser.Parse("""{ "source": 5, "bvid": "BV16v411e7CW", "title": "标题" }""", 7);
        Assert.NotNull(s);
        Assert.Equal("[视频] 标题", s!.PreviewText);

        var empty = MsgShareParser.Parse("""{ "source": 5 }""", 7);
        Assert.NotNull(empty);
        Assert.Equal("[视频] 分享", empty!.PreviewText);
    }

    // ---------------------------------------------------------------- 模型联动

    [Fact]
    public void MsgItem_分享消息_不算文字气泡()
    {
        var share = MsgShareParser.Parse("""{ "source": 5, "bvid": "BV16v411e7CW", "title": "标题" }""", 7);
        var item = new MsgItem { MsgType = 7, Share = share };

        Assert.True(item.IsShare);
        Assert.Equal("", item.Text);
        Assert.False(item.IsBubbleText); // Text 为空 ⇒ 不画文字气泡, 只画分享卡片
        Assert.False(item.IsImage);
    }
}
