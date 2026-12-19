using System.Text.Json;
using BiliDesk.Helpers;

namespace BiliDesk.Tests;

/// <summary>
/// 视频简介 desc_v2 解析(2026-12-19)。
///
/// 样例取自真实 view 接口响应:
///   · BV1DAmDzFEtQ: desc="模板参考：@晓晨Momore" → 两段(普通 "模板参考：" + 提及 "晓晨Momore", type=2, biz_id=396961753)
///   · BV1K6Utz8ECj: "感谢@伊赫也是老贝  伊赫老师..." → 提及段 raw_text 同样**不带 @**
///   · BV1XAmRz1EQy: "本作品使用@LibTV制作" 整段 type=1 —— 不是真提及, 不能按 @ 扫描
/// 这几条钉死: 渲染侧要补 @、mid 要取 biz_id、普通段里的 @ 不能被当成提及。
/// </summary>
public class VideoDescParserTests
{
    private static List<BiliDesk.Models.VideoDescSegment> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return VideoDescParser.ParseSegments(doc.RootElement);
    }

    [Fact]
    public void 真实响应_普通段加提及段_提及不带at且mid来自biz_id()
    {
        var segs = Parse("""
            [
              {"raw_text":"模板参考：","type":1,"biz_id":0},
              {"raw_text":"晓晨Momore","type":2,"biz_id":396961753}
            ]
            """);
        Assert.Equal(2, segs.Count);
        Assert.False(segs[0].IsMention);
        Assert.Equal("模板参考：", segs[0].Text);
        Assert.Equal(0, segs[0].Mid);

        Assert.True(segs[1].IsMention);
        Assert.Equal("晓晨Momore", segs[1].Text);
        Assert.Equal(396961753, segs[1].Mid);
        Assert.Equal("@晓晨Momore", VideoDescParser.MentionDisplayText(segs[1].Text));
    }

    [Fact]
    public void 普通段里的at不是提及_接口标注为准()
    {
        var segs = Parse("""
            [
              {"raw_text":"本作品使用@LibTV制作","type":1,"biz_id":0}
            ]
            """);
        var only = Assert.Single(segs);
        Assert.False(only.IsMention);
        Assert.Equal("本作品使用@LibTV制作", only.Text);
    }

    [Fact]
    public void 提及段biz_id为0_仍算提及但mid为0()
    {
        var segs = Parse("""
            [
              {"raw_text":"某人","type":2,"biz_id":0}
            ]
            """);
        var only = Assert.Single(segs);
        Assert.True(only.IsMention);
        Assert.Equal("某人", only.Text);
        Assert.Equal(0, only.Mid);
    }

    [Fact]
    public void 空文本段跳过_非数组返回空()
    {
        var segs = Parse("""
            [
              {"raw_text":"","type":1,"biz_id":0},
              {"raw_text":"正文","type":1,"biz_id":0}
            ]
            """);
        var only = Assert.Single(segs);
        Assert.Equal("正文", only.Text);

        Assert.Empty(Parse("null"));
        Assert.Empty(Parse("\"oops\""));
        Assert.Empty(Parse("[]"));
    }

    [Theory]
    [InlineData("晓晨Momore", "@晓晨Momore")]
    [InlineData("@晓晨Momore", "@晓晨Momore")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void MentionDisplayText_统一补at且不重复(string? raw, string expected)
    {
        Assert.Equal(expected, VideoDescParser.MentionDisplayText(raw));
    }
}
