using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// issue #175「观看特定视频出现闪退」: 组合用记号(U+3099)开头会让 WPF PTS 的断行
/// 与重新格式化后的长度对不上 → TextParaClient.RenderSimpleLines 断言 FailFast。
/// <see cref="RichTextBuilder.GuardCombiningMarks"/> 用 WORD JOINER 把这类 cluster 粘住。
/// </summary>
public class RichTextCombiningMarkTests
{
    [Fact]
    public void 组合用记号前会插WORD_JOINER()
    {
        var text = "回复 @\u3099\u3099哈 :刚开始做的确实不行";
        var guarded = RichTextBuilder.GuardCombiningMarks(text);
        Assert.Contains("\u2060\u3099", guarded);
        // 原文内容一个字不丢(去掉新增的 WJO 必须还原)
        Assert.Equal(text, guarded.Replace("\u2060", ""));
    }

    [Fact]
    public void 普通文本原样返回()
    {
        var text = "这是一段普通评论，没有组合用记号。hello 123";
        Assert.Same(text, RichTextBuilder.GuardCombiningMarks(text));
    }

    [Fact]
    public void emoji集群不再插WORD_JOINER()
    {
        // U+FE0F 也是 Mn —— 被 WJO 切开会让 emoji 字体回退路径失灵
        var text = "🖐️👍❤️";
        Assert.Equal(text, RichTextBuilder.GuardCombiningMarks(text));
    }

    [Fact]
    public void 已加过的不会重复加()
    {
        var once = RichTextBuilder.GuardCombiningMarks("某\u3099哈");
        Assert.Equal("某\u2060\u3099哈", once);
        Assert.Equal(once, RichTextBuilder.GuardCombiningMarks(once));
    }
}