using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播完页「相关推荐」网格的纯换算(2026-12-05)。
///
/// 背景: 网格按视频区宽度分 2/3/4 列, 条数 = 列数 × 2 行且最多 8 条。
/// 这里钉死三条不变量:
///   · 宽度分档的边界(780 / 1100)不抖: 差 1px 也不会跳档跳反;
///   · 窄窗/未布局(0 宽)永远退回 2 列 —— 4 列在 600 宽的窗口里会把标题压成三行;
///   · 条数既不超过列数×2, 也不超过推荐总数, 更不超过 8。
/// </summary>
public class EndPagePolicyTests
{
    // ---------------------------------------------------------------- 列数

    [Theory]
    [InlineData(0, 2)]          // 还没布局: 2 列(任何宽度都不溢出)
    [InlineData(-10, 2)]        // 脏值
    [InlineData(double.NaN, 2)] // 脏值
    [InlineData(320, 2)]        // 最小窗口
    [InlineData(779, 2)]
    [InlineData(780, 3)]        // 三列下界
    [InlineData(1099, 3)]
    [InlineData(1100, 4)]       // 四列下界
    [InlineData(2560, 4)]       // 4K 全屏
    public void 列数按宽度分档(double width, int expected)
        => Assert.Equal(expected, EndPagePolicy.ColumnsFor(width));

    [Fact]
    public void 列数不超过四列()
    {
        // 超宽屏也封顶 4 列: 再多的列数会让每张卡窄到标题只剩两个字。
        Assert.Equal(4, EndPagePolicy.ColumnsFor(10_000));
    }

    // ---------------------------------------------------------------- 条数

    [Fact]
    public void 条数等于列数乘二()
    {
        Assert.Equal(4, EndPagePolicy.ItemCount(2, 40));
        Assert.Equal(6, EndPagePolicy.ItemCount(3, 40));
        Assert.Equal(8, EndPagePolicy.ItemCount(4, 40));
    }

    [Fact]
    public void 推荐不足时按实际条数()
    {
        // 只有 3 条时, 4 列也只能排 3 条 —— 不能给空位补占位卡。
        Assert.Equal(3, EndPagePolicy.ItemCount(4, 3));
    }

    [Fact]
    public void 条数封顶八()
    {
        // 列数被外部传大(脏值)时也不超过 8: 播完页只放两行。
        Assert.Equal(8, EndPagePolicy.ItemCount(10, 40));
    }

    [Fact]
    public void 没有推荐时为零()
    {
        // 加载中/加载失败: 调用方据此把整块收起, 而不是留一个空标题。
        Assert.Equal(0, EndPagePolicy.ItemCount(4, 0));
        Assert.Equal(0, EndPagePolicy.ItemCount(4, -1));
        Assert.Equal(0, EndPagePolicy.ItemCount(0, 40));
    }

    // ---------------------------------------------------------------- 高度不足时减少行数

    [Theory]
    [InlineData(492, 904, 3, 2)]   // 常规高度: 两行
    [InlineData(500, 1100, 4, 2)]
    [InlineData(350, 904, 3, 1)]   // 矮窗口: 只放一行，控件不缩放
    [InlineData(300, 288, 2, 2)]   // 窄窗卡片矮，两行仍放得下
    [InlineData(250, 288, 2, 1)]
    [InlineData(400, 1100, 4, 1)]
    public void 高度不足时推荐降为一行(double viewportHeight, double contentWidth, int columns, int expected)
        => Assert.Equal(expected, EndPagePolicy.RowsFor(viewportHeight, contentWidth, columns));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void 高度未布局时先只放一行(double viewportHeight)
        => Assert.Equal(1, EndPagePolicy.RowsFor(viewportHeight, 900, 3));

    [Fact]
    public void 条数按实际行数计算()
    {
        Assert.Equal(3, EndPagePolicy.ItemCount(3, 40, 1));
        Assert.Equal(6, EndPagePolicy.ItemCount(3, 40, 2));
        Assert.Equal(2, EndPagePolicy.ItemCount(3, 2, 1));
    }

    // ---------------------------------------------------------------- 头部优先级

    [Theory]
    [InlineData(900, 250, 400, 180, true)]   // 完整右组放得下
    [InlineData(830, 250, 400, 180, true)]   // 刚好相等也保留
    [InlineData(829, 250, 400, 180, false)]  // 差 1 DIP 就让互动按钮让位
    [InlineData(744, 250, 400, 180, false)]  // 截图对应的窄内容区
    [InlineData(1000, 0, 400, 180, true)]    // 没有 UP 信息时更多空间留给右组
    public void 续播卡片可见时互动按钮按剩余空间决定(
        double contentWidth, double leftMinWidth, double rightWithoutInteractions,
        double interactionWidth, bool expected)
        => Assert.Equal(expected, EndPagePolicy.CanShowInteractionActions(
            contentWidth, leftMinWidth, rightWithoutInteractions, interactionWidth));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void 内容宽度无效时互动按钮让位(double contentWidth)
        => Assert.False(EndPagePolicy.CanShowInteractionActions(contentWidth, 250, 400, 180));

    // ---------------------------------------------------------------- 窄窗留白(右侧被截断的根因)

    [Theory]
    [InlineData(320, 16)]   // 最小窗口: 留白收到 16, 内容多出 64 DIP
    [InlineData(599, 16)]
    [InlineData(600, 48)]   // 宽窗恢复原留白
    [InlineData(1920, 48)]
    public void 窄窗收窄左右留白(double width, double expected)
        => Assert.Equal(expected, EndPagePolicy.HorizontalPaddingFor(width));

    [Fact]
    public void 未布局时按窄留白算()
    {
        // ★ 脏值必须走窄档: 宽留白会把内容挤出去(而 ScrollViewer 关了横向滚动 ⇒ 直接被裁)。
        Assert.Equal(EndPagePolicy.NarrowHorizontalPadding, EndPagePolicy.HorizontalPaddingFor(double.NaN));
        Assert.Equal(EndPagePolicy.NarrowHorizontalPadding, EndPagePolicy.HorizontalPaddingFor(0));
    }

    [Theory]
    [InlineData(320, 288)]  // 320 − 16×2: 最小窗口下内容宽度
    [InlineData(600, 504)]  // 600 − 48×2
    [InlineData(1100, 1004)]
    public void 内容宽度扣除左右留白(double width, double expected)
        => Assert.Equal(expected, EndPagePolicy.ContentWidthFor(width));

    [Fact]
    public void 内容宽度封顶且脏值归零()
    {
        // 超宽屏: 内容列居中, 两侧各留一半空白 —— 不跟着屏幕无限变宽。
        Assert.Equal(EndPagePolicy.MaxContentWidth, EndPagePolicy.ContentWidthFor(10_000));
        Assert.Equal(0, EndPagePolicy.ContentWidthFor(0));
        Assert.Equal(0, EndPagePolicy.ContentWidthFor(-5));
        Assert.Equal(0, EndPagePolicy.ContentWidthFor(double.NaN));
        Assert.Equal(0, EndPagePolicy.ContentWidthFor(double.PositiveInfinity));
    }

    [Fact]
    public void 最小窗口下内容宽度比旧版宽()
    {
        // ★ 这是"右侧被截断"的回归护栏: 旧版恒定 48+48, 320 宽只剩 224。
        var old = 320 - EndPagePolicy.WideHorizontalPadding * 2;
        var now = EndPagePolicy.ContentWidthFor(320);
        Assert.True(now > old, $"窄窗内容宽度必须比旧版宽: 旧 {old} / 现 {now}");
    }
}
