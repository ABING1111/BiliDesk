using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器简介「展开简介 / 收起简介」的纯判定(2026-12-19 参考 BiliSail 重排右栏)。
/// 不变量:
///   · 有内容 + 相关视频在 ⇒ 显示按钮, 展开态由用户意图决定(默认收起);
///   · 关闭相关视频 ⇒ 强制展开且隐藏按钮(不需要给推荐让位);
///   · 没内容(空简介且无标签) ⇒ 不显示按钮, 也不占位。
/// </summary>
public class DescFoldPolicyTests
{
    [Fact]
    public void 有内容且相关视频在_默认收起并显示按钮()
    {
        var r = DescFoldPolicy.Decide(relatedVisible: true, expanded: false, hasContent: true);

        Assert.True(r.ShowButton);
        Assert.False(r.Expanded);
    }

    [Fact]
    public void 有内容且相关视频在_用户展开后显示正文并保留按钮()
    {
        var r = DescFoldPolicy.Decide(relatedVisible: true, expanded: true, hasContent: true);

        Assert.True(r.ShowButton);
        Assert.True(r.Expanded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 关闭相关视频_强制展开且隐藏按钮_不改变用户意图(bool userExpanded)
    {
        var r = DescFoldPolicy.Decide(relatedVisible: false, expanded: userExpanded, hasContent: true);

        Assert.False(r.ShowButton);
        Assert.True(r.Expanded);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void 没有可展示内容_不显示按钮也不占位(bool relatedVisible, bool expanded)
    {
        var r = DescFoldPolicy.Decide(relatedVisible, expanded, hasContent: false);

        Assert.False(r.ShowButton);
        Assert.False(r.Expanded);
    }
}
