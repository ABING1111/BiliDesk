using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>官方通知(msg_type=10)解析与链接归一化。</summary>
public class MsgNotifyParserTests
{
    [Fact]
    public void 解析创作助手通知的标题正文信息行封面与按钮()
    {
        const string json = """
        {
          "title": "稿件审核结果通知",
          "text": "您的稿件已通过审核\n点击查看详情",
          "modules": [
            { "title": "稿件标题", "detail": "测试视频" },
            { "title": "审核结果", "detail": "通过" }
          ],
          "jump_text": "查看稿件",
          "jump_uri": "https://www.bilibili.com/video/BV1xx411c7mD",
          "jump_uri_config": {
            "web_uri": "https://www.bilibili.com/video/BV1xx411c7mD?web=1",
            "all_uri": "https://www.bilibili.com/video/BV1xx411c7mD?all=1",
            "text": "去查看"
          },
          "jump_text_2": "",
          "jump_uri_2": "",
          "jump_uri_2_config": { "text": "" },
          "notifier": {
            "avatar_url": "//i0.hdslb.com/bfs/face/a.jpg",
            "nickname": "创作助手",
            "jump_url": "https://space.bilibili.com/123"
          },
          "biz_content": {
            "cover": "http://i0.hdslb.com/bfs/archive/cover.jpg",
            "backup_cover": "http://i0.hdslb.com/bfs/archive/backup.jpg"
          }
        }
        """;

        var n = MsgNotifyParser.Parse(json);
        Assert.NotNull(n);
        Assert.Equal("稿件审核结果通知", n!.Title);
        Assert.Contains("已通过审核", n.Text);
        Assert.Equal(2, n.Modules.Count);
        Assert.Equal("稿件标题", n.Modules[0].Title);
        Assert.Equal("测试视频", n.Modules[0].Detail);
        Assert.Equal("https://i0.hdslb.com/bfs/face/a.jpg", n.NotifierAvatarUrl);
        Assert.Equal("创作助手", n.NotifierName);
        Assert.Equal("https://space.bilibili.com/123", n.NotifierUrl);
        Assert.Equal("https://i0.hdslb.com/bfs/archive/cover.jpg", n.CoverUrl);
        Assert.True(n.HasCover);
        Assert.True(n.HasBody);
        Assert.Single(n.Buttons);
        Assert.Equal("去查看", n.Buttons[0].Text);
        Assert.Equal("https://www.bilibili.com/video/BV1xx411c7mD?web=1", n.Buttons[0].Url);
        Assert.Equal("https://www.bilibili.com/video/BV1xx411c7mD", n.CoverLinkUrl);
    }

    [Fact]
    public void 按钮回退顺序_配置缺省用根字段_文案缺省为查看详情()
    {
        const string json = """
        {
          "title": "社区中心通知",
          "text": "您的举报已处理",
          "biz_content": { "cover": "", "backup_cover": "https://i0.hdslb.com/b.jpg" },
          "jump_uri": "https://www.bilibili.com/opus/1",
          "jump_text": "",
          "jump_text_3": "申诉",
          "jump_uri_3": "/opus/2"
        }
        """;

        var n = MsgNotifyParser.Parse(json);
        Assert.NotNull(n);
        Assert.Equal("https://i0.hdslb.com/b.jpg", n!.CoverUrl);
        Assert.Equal(2, n.Buttons.Count);
        Assert.Equal("查看详情", n.Buttons[0].Text);
        Assert.Equal("https://www.bilibili.com/opus/1", n.Buttons[0].Url);
        Assert.Equal("申诉", n.Buttons[1].Text);
        Assert.Equal("/opus/2", n.Buttons[1].Url);
    }

    [Fact]
    public void 配置里只有all_uri时也能生成按钮()
    {
        const string json = """
        {
          "title": "公告",
          "text": "内容",
          "jump_uri_config": { "all_uri": "https://www.bilibili.com/read/cv1", "text": "阅读" }
        }
        """;
        var n = MsgNotifyParser.Parse(json);
        Assert.NotNull(n);
        Assert.Single(n!.Buttons);
        Assert.Equal("https://www.bilibili.com/read/cv1", n.Buttons[0].Url);
        Assert.Equal("阅读", n.Buttons[0].Text);
    }

    [Fact]
    public void 支持再包一层content字符串()
    {
        const string inner = "{\"title\":\"外层包装\",\"text\":\"正文\"}";
        var json = System.Text.Json.JsonSerializer.Serialize(new { content = inner });
        var n = MsgNotifyParser.Parse(json);
        Assert.NotNull(n);
        Assert.Equal("外层包装", n!.Title);
        Assert.Equal("正文", n.Text);
    }

    [Fact]
    public void 普通文字消息不会被误认成通知()
    {
        Assert.Null(MsgNotifyParser.Parse("{\"content\":\"你好\"}"));
        Assert.Null(MsgNotifyParser.Parse(""));
        Assert.Null(MsgNotifyParser.Parse("not json"));
    }

    [Theory]
    [InlineData("//i0.hdslb.com/a.jpg", "https://i0.hdslb.com/a.jpg")]
    [InlineData("/opus/123", "https://www.bilibili.com/opus/123")]
    [InlineData("bilibili://video/BV1xx411c7mD?p=2", "https://www.bilibili.com/video/BV1xx411c7mD?p=2")]
    [InlineData("bilibili://space/123", "https://space.bilibili.com/123")]
    [InlineData("bilibili://live/456", "https://live.bilibili.com/456")]
    [InlineData("bilibili://article/12345", "https://www.bilibili.com/read/cv12345")]
    [InlineData("bilibili://bangumi/play/ep123", "https://www.bilibili.com/bangumi/play/ep123")]
    [InlineData("bilibili://bangumi/season/456", "https://www.bilibili.com/bangumi/play/ss456")]
    public void 通知链接归一化(string raw, string expected)
    {
        Assert.Equal(expected, MsgNotifyParser.ResolveUrl(raw));
    }
}
