using System.Collections.Generic;
using System.Linq;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 评论 @提及解析(2026-12-06)。
///
/// · <see cref="MentionParser.Split"/> 是**没有** content.members 时的降级染色路径(通用扫描);
/// · <see cref="MentionParser.SplitByMembers"/> 是**有** members 时的准确路径(昵称→mid, 供点击跳主页)。
/// </summary>
public class MentionParserTests
{
    private static Dictionary<string, long> Members(params (string Name, long Mid)[] items)
    {
        var d = new Dictionary<string, long>(System.StringComparer.Ordinal);
        foreach (var (name, mid) in items) d[name] = mid;
        return d;
    }

    [Fact]
    public void Split_识别简单提及()
    {
        var segs = MentionParser.Split("你好 @Alice 再见");
        Assert.Contains(segs, s => s.IsMention && s.Text == "@Alice");
    }

    [Fact]
    public void Split_邮箱不算提及()
    {
        var segs = MentionParser.Split("联系 someone@example.com 谢谢");
        Assert.DoesNotContain(segs, s => s.IsMention);
    }

    [Fact]
    public void SplitByMembers_单个提及带出mid()
    {
        var members = Members(("铭-逝忆", 45845312));

        var segs = MentionParser.SplitByMembers("回复 @铭-逝忆：你好", members);

        Assert.Equal(3, segs.Count);
        Assert.Equal("回复 ", segs[0].Text);
        Assert.Equal(0, segs[0].Mid);
        Assert.Equal("@铭-逝忆", segs[1].Text);
        Assert.Equal(45845312, segs[1].Mid);
        Assert.Equal("：你好", segs[2].Text);
        Assert.Equal(0, segs[2].Mid);
    }

    [Fact]
    public void SplitByMembers_多个提及各自带mid()
    {
        var members = Members(("Alice", 1), ("Bob", 2));

        var segs = MentionParser.SplitByMembers("@Alice 和 @Bob 都在", members);

        Assert.Equal(1, segs.Single(s => s.Text == "@Alice").Mid);
        Assert.Equal(2, segs.Single(s => s.Text == "@Bob").Mid);
        Assert.Equal("@Alice 和 @Bob 都在", string.Concat(segs.Select(s => s.Text)));
    }

    [Fact]
    public void SplitByMembers_长昵称优先于短昵称()
    {
        var members = Members(("张三", 1), ("张三丰", 2));

        var segs = MentionParser.SplitByMembers("@张三丰好", members);

        Assert.Equal("@张三丰", segs[0].Text);
        Assert.Equal(2, segs[0].Mid);
        Assert.Equal("好", segs[1].Text);
    }

    [Fact]
    public void SplitByMembers_邮箱不算提及()
    {
        var members = Members(("example", 9));

        var segs = MentionParser.SplitByMembers("someone@example.com", members);

        Assert.All(segs, s => Assert.Equal(0, s.Mid));
        Assert.Equal("someone@example.com", string.Concat(segs.Select(s => s.Text)));
    }

    [Fact]
    public void SplitByMembers_未匹配的at保留为普通文字而不吞字()
    {
        var members = Members(("Alice", 1));

        var segs = MentionParser.SplitByMembers("@Bob 你好", members);

        Assert.All(segs, s => Assert.Equal(0, s.Mid));
        Assert.Equal("@Bob 你好", string.Concat(segs.Select(s => s.Text)));
    }

    [Fact]
    public void SplitByMembers_空输入或空成员返回空()
    {
        Assert.Empty(MentionParser.SplitByMembers("hi @a", new Dictionary<string, long>()));
        Assert.Empty(MentionParser.SplitByMembers(null, Members(("a", 1))));
        Assert.Empty(MentionParser.SplitByMembers("hi @a", null));
    }
}
