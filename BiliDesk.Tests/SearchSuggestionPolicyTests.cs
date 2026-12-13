using System.Linq;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 搜索联想的纯规则(2026-12-13)。
///
/// 这些判断直接决定"会不会多发一次请求"和"卡片里出现哪些词":
///   · 空串/纯空白不该发请求, 否则一聚焦就白打一次接口;
///   · 去重必须保序, 否则服务端给的第一条(通常最相关)会被挪到最后;
///   · 最多 10 条与 200 字符上限要和服务端返回的长度解耦, 防止异常响应把卡片撑坏。
/// </summary>
public class SearchSuggestionPolicyTests
{
    [Fact]
    public void 去空白丢空串并保持原顺序去重()
    {
        var normalized = SearchSuggestionPolicy.Normalize(new[]
        {
            "  原神 ", "", "  ", "原神", "崩坏：星穹铁道", "原神", "明日方舟"
        });

        Assert.Equal(new[] { "原神", "崩坏：星穹铁道", "明日方舟" }, normalized);
    }

    [Fact]
    public void 超过长度上限的词条被丢弃()
    {
        var tooLong = new string('地', SearchSuggestionPolicy.MaxTermLength + 1);
        var atLimit = new string('天', SearchSuggestionPolicy.MaxTermLength);

        var normalized = SearchSuggestionPolicy.Normalize(new[] { tooLong, atLimit, "正常词" });

        Assert.Equal(new[] { atLimit, "正常词" }, normalized);
    }

    [Fact]
    public void 最多保留十条()
    {
        var terms = Enumerable.Range(1, 30).Select(i => "词" + i);

        var normalized = SearchSuggestionPolicy.Normalize(terms);

        Assert.Equal(SearchSuggestionPolicy.MaxItems, normalized.Count);
        Assert.Equal("词1", normalized[0]);
        Assert.Equal("词10", normalized[^1]);
    }

    [Fact]
    public void 空白输入不发起请求()
    {
        Assert.False(SearchSuggestionPolicy.ShouldQuery(null));
        Assert.False(SearchSuggestionPolicy.ShouldQuery(""));
        Assert.False(SearchSuggestionPolicy.ShouldQuery("   "));
    }

    [Fact]
    public void 单字符到上限长度都可以发起请求()
    {
        Assert.True(SearchSuggestionPolicy.ShouldQuery("原"));
        Assert.True(SearchSuggestionPolicy.ShouldQuery(new string('天', SearchSuggestionPolicy.MaxTermLength)));
        Assert.False(SearchSuggestionPolicy.ShouldQuery(
            new string('天', SearchSuggestionPolicy.MaxTermLength + 1)));
    }

    [Fact]
    public void 查询词会去掉首尾空白()
    {
        Assert.Equal("原神", SearchSuggestionPolicy.TrimQuery("  原神 \t"));
        Assert.Equal("", SearchSuggestionPolicy.TrimQuery(null));
    }
}
