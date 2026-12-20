using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// ShadowBorder 的纯计算部分(见 ShadowRenderMath): 命中区判定与有效投影不透明度。
/// 真正的 WPF 渲染(OnRender / HitTestCore / OnDpiChanged)仍只能靠真机验证, 这里钉住其数值口径。
/// </summary>
public class ShadowRenderMathTests
{
    [Theory]
    [InlineData(0, 0, true)]          // 左上角(闭)
    [InlineData(43.999, 20, true)]
    [InlineData(44, 20, false)]       // 右边界(开) —— 44×44 按钮右外侧不命中
    [InlineData(20, 44, false)]       // 下边界(开) —— 按钮下方不命中
    [InlineData(-0.01, 10, false)]    // 左侧投影区不命中
    [InlineData(10, -0.01, false)]    // 上方投影区不命中
    [InlineData(44, 44, false)]
    [InlineData(-30, 10, false)]      // 投影外扩 30 DIP 的远端也不命中
    [InlineData(20, 74, false)]
    public void 命中点只在元素自身范围内(double x, double y, bool expected)
    {
        Assert.Equal(expected, ShadowRenderMath.IsHitPointInside(x, y, 44, 44));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 0)]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    public void 宽或高非正时一律不命中(double w, double h)
    {
        Assert.False(ShadowRenderMath.IsHitPointInside(0, 0, w, h));
    }

    [Fact]
    public void 底色与投影颜色alpha按0到1换算()
    {
        Assert.Equal(1.0, ShadowRenderMath.BackgroundAlpha(255));
        Assert.Equal(0.0, ShadowRenderMath.BackgroundAlpha(0));
        Assert.Equal(128 / 255.0, ShadowRenderMath.BackgroundAlpha(128), 12);
        Assert.Equal(1.0, ShadowRenderMath.ShadowColorAlphaFactor(255));
        Assert.Equal(0.0, ShadowRenderMath.ShadowColorAlphaFactor(0));
        Assert.Equal(128 / 255.0, ShadowRenderMath.ShadowColorAlphaFactor(128), 12);
    }

    [Fact]
    public void 有效投影不透明度等于阴影不透明度乘底色alpha()
    {
        // 不透明底: 与原 ShadowOpacity 一致
        Assert.Equal(0.32, ShadowRenderMath.EffectiveShadowOpacity(0.32, 1.0), 12);
        // 亚克力半透明底: 影强按底色 alpha 衰减(0.32 × 0.69)
        Assert.Equal(0.32 * 0.69, ShadowRenderMath.EffectiveShadowOpacity(0.32, 0.69), 12);
        Assert.Equal(0.22 * 0.92, ShadowRenderMath.EffectiveShadowOpacity(0.22, 0.92), 12);
        // 全透明底: 不出影(与 DropShadowEffect 对透明内容的效果一致)
        Assert.Equal(0.0, ShadowRenderMath.EffectiveShadowOpacity(0.32, 0.0));
    }

    [Fact]
    public void 有效投影不透明度做边界兜底()
    {
        Assert.Equal(0.0, ShadowRenderMath.EffectiveShadowOpacity(0.0, 1.0));
        Assert.Equal(0.0, ShadowRenderMath.EffectiveShadowOpacity(-1.0, 1.0));
        Assert.Equal(0.0, ShadowRenderMath.EffectiveShadowOpacity(double.NaN, 1.0));
        // ShadowOpacity > 1 夹到 1
        Assert.Equal(0.7, ShadowRenderMath.EffectiveShadowOpacity(1.5, 0.7), 12);
        // 底色 alpha NaN 按 1(不衰减); 越界夹到 0..1
        Assert.Equal(0.32, ShadowRenderMath.EffectiveShadowOpacity(0.32, double.NaN), 12);
        Assert.Equal(0.32, ShadowRenderMath.EffectiveShadowOpacity(0.32, 1.5), 12);
        Assert.Equal(0.0, ShadowRenderMath.EffectiveShadowOpacity(0.32, -0.2));
    }
}