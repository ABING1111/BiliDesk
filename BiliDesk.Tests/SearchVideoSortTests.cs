using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 视频搜索排序(2026-11-29, issue #74)。
///
/// ★ 与 <see cref="SpaceVideoSortTests"/> 同一思路: 这里钉死两类容易"静默出错"的东西 ——
///   ① 枚举 ↔ 接口 order 字符串的映射。B 站对不认识的 order 值**不报错**, 而是忽略后
///      按默认顺序返回, 表现成"点了最新发布但顺序没变", 光看界面查不出来;
///   ② 排序入口的显隐/生效范围。排序只对**视频**类别有意义, 直播间/番剧/UP 主都不该带 order。
/// </summary>
public class SearchVideoSortTests
{
    // ------------------------------------------------ 映射

    [Fact]
    public void 综合排序不带order参数()
        => Assert.Null(SearchVideoSort.ToApiOrder(SearchVideoOrder.Comprehensive));

    [Fact]
    public void 最新发布映射到pubdate()
        => Assert.Equal("pubdate", SearchVideoSort.ToApiOrder(SearchVideoOrder.Latest));

    [Theory]
    [InlineData(SearchVideoOrder.Comprehensive, "综合排序")]
    [InlineData(SearchVideoOrder.Latest, "最新发布")]
    public void 排序枚举有界面文案(SearchVideoOrder order, string expected)
        => Assert.Equal(expected, SearchVideoSort.Label(order));

    [Fact]
    public void 界面上的排序项包含两档且综合在最前()
        => Assert.Equal(new[] { SearchVideoOrder.Comprehensive, SearchVideoOrder.Latest }, SearchVideoSort.All);

    [Theory]
    [InlineData(0, SearchVideoOrder.Comprehensive)]
    [InlineData(1, SearchVideoOrder.Latest)]
    [InlineData(-1, SearchVideoOrder.Comprehensive)]   // 脏值 → 回落综合
    [InlineData(99, SearchVideoOrder.Comprehensive)]
    public void 越界的排序值回落综合排序(int raw, SearchVideoOrder expected)
        => Assert.Equal(expected, SearchVideoSort.Normalize(raw));

    // ------------------------------------------------ 类别隔离

    [Fact]
    public void 只有视频类别会带order()
    {
        Assert.Equal("pubdate", SearchVideoSort.ToApiOrder(ContentKind.Video, SearchVideoOrder.Latest));
        Assert.Null(SearchVideoSort.ToApiOrder(ContentKind.Video, SearchVideoOrder.Comprehensive));
    }

    [Theory]
    [InlineData(ContentKind.Live)]
    [InlineData(ContentKind.Bangumi)]
    [InlineData(ContentKind.User)]
    public void 其他类别一律不带order(ContentKind kind)
        => Assert.Null(SearchVideoSort.ToApiOrder(kind, SearchVideoOrder.Latest));

    [Fact]
    public void 专栏与视频一样支持最新发布排序()
    {
        Assert.Equal("pubdate", SearchVideoSort.ToApiOrder(ContentKind.Article, SearchVideoOrder.Latest));
        Assert.True(SearchVideoSort.ShouldShow(ContentKind.Article, "专栏"));
    }

    // ------------------------------------------------ 排序入口显隐

    [Fact]
    public void 已提交关键词的视频搜索才显示排序()
    {
        Assert.True(SearchVideoSort.ShouldShow(ContentKind.Video, "Windows 11"));
        Assert.False(SearchVideoSort.ShouldShow(ContentKind.Video, null));
        Assert.False(SearchVideoSort.ShouldShow(ContentKind.Video, ""));
        Assert.False(SearchVideoSort.ShouldShow(ContentKind.Live, "Windows 11"));
        Assert.False(SearchVideoSort.ShouldShow(ContentKind.Bangumi, "Windows 11"));
        Assert.False(SearchVideoSort.ShouldShow(ContentKind.User, "极客湾"));
    }
}
