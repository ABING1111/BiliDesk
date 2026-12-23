namespace BiliDesk.Helpers;

/// <summary>
/// <c>ShadowBorder</c> 里可以脱离 WPF 的纯计算: 命中区判定与"有效投影不透明度"。
/// 单独抽出来是为了能在不引用 WPF 的测试工程里直接单测(见 <c>ShadowRenderMathTests</c>)。
/// </summary>
public static class ShadowRenderMath
{
    /// <summary>
    /// 命中点是否落在元素自身的布局范围内(与 WPF 的命中坐标一致: 左上角 (0,0), 右/下边界为开区间)。
    /// 投影画在 RenderSize 之外, 不参与命中 —— 与 DropShadowEffect 不扩大命中区的行为对齐。
    /// 宽或高 &lt;= 0 时一律不命中。
    /// </summary>
    public static bool IsHitPointInside(double x, double y, double width, double height)
    {
        if (!(width > 0) || !(height > 0)) return false;
        return x >= 0 && y >= 0 && x < width && y < height;
    }

    /// <summary>纯色底色的 alpha(0..255) → 0..1 的衰减系数。</summary>
    public static double BackgroundAlpha(byte alpha) => alpha / 255.0;

    /// <summary>投影颜色 alpha(0..255) → 0..1 的衰减系数。</summary>
    public static double ShadowColorAlphaFactor(byte alpha) => alpha / 255.0;

    /// <summary>
    /// 实际画进瓦片的投影不透明度 = ShadowOpacity × 底色 alpha。
    /// 与 DropShadowEffect 对齐: 被投影内容的底色越透明, 影越淡(原 Effect 的阴影来自离屏内容的 alpha)。
    /// ShadowOpacity &lt;= 0 或 NaN → 0(不画); 底色 alpha 为 NaN 时按 1(不衰减)处理; 结果夹在 0..1。
    /// </summary>
    public static double EffectiveShadowOpacity(double shadowOpacity, double backgroundAlpha)
    {
        if (!(shadowOpacity > 0) || double.IsNaN(shadowOpacity)) return 0;
        if (double.IsNaN(backgroundAlpha)) backgroundAlpha = 1;
        if (backgroundAlpha < 0) backgroundAlpha = 0;
        if (backgroundAlpha > 1) backgroundAlpha = 1;
        var opacity = shadowOpacity > 1 ? 1 : shadowOpacity;
        var result = opacity * backgroundAlpha;
        return result > 1 ? 1 : result;
    }
}