using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// issue #200 问题三: 小窗/矮窗字幕不再因固定 82 底边距和 16 字号下限悬在画面中央。
/// </summary>
public class SubtitleLayoutPolicyTests
{
    [Theory]
    [InlineData(180, true)]
    [InlineData(241, true)]
    [InlineData(315, true)]
    [InlineData(240, false)] // 非小窗模式的矮窗同样算紧凑画面
    public void 小窗与矮窗_控制栏隐藏时底边距贴近底部(double height, bool isMini)
    {
        var bottom = SubtitleLayoutPolicy.ComputeBottomMargin(height, isMini, controlsHidden: true);
        Assert.Equal(14, bottom);
        // 底边距只占画面高度很小一部分(最小 180 高时也不到 8%), 不会像 82 那样占掉 45%
        Assert.True(bottom / height < 0.1);
    }

    [Fact]
    public void 小窗_控制栏展开时仍避让控制栏()
    {
        Assert.Equal(82, SubtitleLayoutPolicy.ComputeBottomMargin(241, isMiniWindow: true, controlsHidden: false));
    }

    [Fact]
    public void 常规高度窗口_保持原有字号下限与固定底边距()
    {
        Assert.Equal(16, SubtitleLayoutPolicy.ComputeBasePx(360, isMiniWindow: false)); // 360*0.042=15.12 被下限抬到 16
        Assert.Equal(82, SubtitleLayoutPolicy.ComputeBottomMargin(500, isMiniWindow: false, controlsHidden: true));
        Assert.Equal(82, SubtitleLayoutPolicy.ComputeBottomMargin(500, isMiniWindow: false, controlsHidden: false));
    }

    [Fact]
    public void 小窗_字号下限降低且双行字幕落在画面下半部而非中央()
    {
        // 最小 320×180 小窗、默认字号 100%: 基准字号取紧凑下限 11, 双行文本(行高 1.35 + 上下 padding 12)约 42 DIP 高
        var basePx = SubtitleLayoutPolicy.ComputeBasePx(180, isMiniWindow: true);
        Assert.Equal(11, basePx);
        var fontSize = basePx; // 100%
        var twoLineHeight = fontSize * 1.35 * 2 + 12;
        var bottom = SubtitleLayoutPolicy.ComputeBottomMargin(180, isMiniWindow: true, controlsHidden: true);
        var subtitleCenterY = 180 - bottom - twoLineHeight / 2;
        // 字幕中心落在画面 70% 高度以下(贴近底部), 旧版 16 下限 + 82 边距时中心在 y≈62(34%, 偏上/中央)
        Assert.True(subtitleCenterY > 180 * 0.7, $"centerY={subtitleCenterY}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    public void 高度尚未布局或异常时_用下限兜底不产出NaN(double height)
    {
        Assert.Equal(SubtitleLayoutPolicy.NormalMinBasePx, SubtitleLayoutPolicy.ComputeBasePx(height, false));
        Assert.Equal(SubtitleLayoutPolicy.CompactMinBasePx, SubtitleLayoutPolicy.ComputeBasePx(height, true));
        Assert.True(double.IsFinite(SubtitleLayoutPolicy.ComputeBottomMargin(height, true, true)));
    }
}
