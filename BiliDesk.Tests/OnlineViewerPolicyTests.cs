using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器信息栏「N 人正在看」的展示判定(2026-12-06)。
///
/// 输入是 /x/player/online/total 的原始字段; 这里把几条不变量钉死:
///   · 服务端关闭展示 / 字段为空 / 数值非正 ⇒ 不显示(null);
///   · 纯数字 ⇒ 复用 FormatCount 的 万/亿 格式;
///   · 服务端已带单位 ⇒ 原样保留, 不二次换算;
///   · total 优先于 count, 只有 total 被关/为空时才退回 count。
/// </summary>
public class OnlineViewerPolicyTests
{
    [Fact]
    public void 纯数字_原样显示()
    {
        Assert.Equal("239人正在看",
            OnlineViewerPolicy.BuildText("239", "182", showTotal: true, showCount: true));
    }

    [Fact]
    public void 大数_按万格式化()
    {
        Assert.Equal("1.2万人正在看",
            OnlineViewerPolicy.BuildText("12345", "12345", showTotal: true, showCount: true));
    }

    [Fact]
    public void 服务端已带单位_原样拼接()
    {
        Assert.Equal("1.2万人正在看",
            OnlineViewerPolicy.BuildText("1.2万", "", showTotal: true, showCount: true));
    }

    [Fact]
    public void 数值为零_不显示()
    {
        Assert.Null(OnlineViewerPolicy.BuildText("0", "0", showTotal: true, showCount: true));
    }

    [Fact]
    public void 空字段_不显示()
    {
        Assert.Null(OnlineViewerPolicy.BuildText("", "  ", showTotal: true, showCount: true));
        Assert.Null(OnlineViewerPolicy.BuildText(null, null, showTotal: true, showCount: true));
    }

    [Fact]
    public void total被关闭_退回count()
    {
        Assert.Equal("182人正在看",
            OnlineViewerPolicy.BuildText("239", "182", showTotal: false, showCount: true));
    }

    [Fact]
    public void total为空_退回count()
    {
        Assert.Equal("182人正在看",
            OnlineViewerPolicy.BuildText("", "182", showTotal: true, showCount: true));
    }

    [Fact]
    public void 两项都关闭_不显示()
    {
        Assert.Null(OnlineViewerPolicy.BuildText("239", "182", showTotal: false, showCount: false));
    }

    [Fact]
    public void total优先于count()
    {
        Assert.Equal("239人正在看",
            OnlineViewerPolicy.BuildText("239", "999", showTotal: true, showCount: true));
    }

    [Fact]
    public void count被关闭且total为空_不显示()
    {
        Assert.Null(OnlineViewerPolicy.BuildText("", "182", showTotal: true, showCount: false));
    }
}
