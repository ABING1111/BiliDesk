using System.Windows.Media;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 封面缩放采样档位的纯逻辑断言(2026-12-12 渲染压力优化)。
/// ★ 这一组测试的作用是**钉住"不改"的结论**: 调查发现封面用 Fant 是
///   2026-10-01 用户反馈"封面有些模糊"后经 A/B 探针裁决的刻意选择,
///   不是疏漏 —— 降档等于把用户修好的清晰度问题改回去。
/// </summary>
public class CoverScalingPolicyTests
{
    [Fact]
    public void 封面贴图必须用Fant()
    {
        Assert.Equal(BitmapScalingMode.Fant, CoverScalingPolicy.CoverImageMode);
    }

    [Fact]
    public void 模糊铺底用Linear()
    {
        // 铺底反正要被糊掉, 用最低成本档即可。
        Assert.Equal(BitmapScalingMode.Linear, CoverScalingPolicy.BackdropMode);
    }

    [Fact]
    public void 悬停预览帧用LowQuality()
    {
        Assert.Equal(BitmapScalingMode.LowQuality, CoverScalingPolicy.PreviewFrameMode);
    }

    [Fact]
    public void 三处档位不同是有意的_不允许顺手统一()
    {
        // 封面要清晰(Fant)、铺底要快(Linear)、预览帧不存在缩放(LowQuality)。
        // "统一口径"会牺牲其中一项 ⇒ 明确禁止。
        Assert.False(CoverScalingPolicy.AllowsUnifiedScaling);
        Assert.NotEqual(CoverScalingPolicy.CoverImageMode, CoverScalingPolicy.BackdropMode);
    }

    [Fact]
    public void 动态图片网格的模糊铺底不值得改成预模糊静态图()
    {
        // P4 调查结论(先测后定): 该 BlurEffect 只在"动态页有单图内容"时存在, 整页一处;
        // 换成预模糊静态图要动解码管线 + 加缓存, 收益远小于成本, 且观感有细微差别。
        Assert.False(CoverScalingPolicy.WorthPreblurringDynamicGrid);
    }

    [Fact]
    public void 封面档位不能被降成Linear或更低()
    {
        // Linear 缩小会偏软并出摩尔纹(2026-10-01 A/B 结论)。
        Assert.NotEqual(BitmapScalingMode.Linear, CoverScalingPolicy.CoverImageMode);
        Assert.NotEqual(BitmapScalingMode.LowQuality, CoverScalingPolicy.CoverImageMode);
    }
}