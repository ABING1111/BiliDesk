using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 搜索页左上角筛选行与居中搜索卡的横向避让规则(2026-12-10, "搜索栏展开被左侧筛选图案遮挡")。
/// 关键回归: 搜索卡收起→展开, 左缘左移 40px, 原本"收起放得下"的窗口会变成"展开放不下"。
/// </summary>
public class SearchFilterRowPolicyTests
{
    private const double KindWidth = 299.8;   // 实测四枚类别 tab 胶囊宽度(左缘固定 36, 右缘 335.8)
    private const double SortDiameter = 44.5; // 与类别胶囊等高

    [Fact]
    public void 搜索卡展开后左缘按展开宽度计算()
    {
        Assert.Equal(404, SearchFilterRowPolicy.SearchLeft(1248, 440), 3);
        Assert.Equal(364, SearchFilterRowPolicy.SearchLeft(1248, 520), 3);
    }

    /// <summary>
    /// 窗口 1320(页面宽 1248): 收起态搜索左缘 404、筛选行右缘 388.4 放得下;
    /// 展开态左缘 364 —— 若仍按收起态判断, 排序圆会压住搜索框 24.4 DIP(用户截图的真实宽度)。
    /// </summary>
    [Fact]
    public void 收起放得下但展开放不下时_必须收起类别胶囊()
    {
        const double pageWidth = 1248;
        var collapsedLeft = SearchFilterRowPolicy.SearchLeft(pageWidth, 440);
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(pageWidth, 520);

        Assert.True(SearchFilterRowPolicy.KindTabsFit(
            collapsedLeft, KindWidth, SortDiameter, sortVisible: true, compact: false));
        Assert.False(SearchFilterRowPolicy.KindTabsFit(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true, compact: false));
    }

    /// <summary>窗口 1360(页面宽 1288)是另一个真实复现宽度, 展开后差 4.4 DIP。</summary>
    [Fact]
    public void 展开后只差一点点也算压住_排序圆按零容差()
    {
        const double pageWidth = 1288;
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(pageWidth, 520);

        Assert.Equal(384, expandedLeft, 3);
        Assert.False(SearchFilterRowPolicy.KindTabsFit(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true, compact: false));
    }

    /// <summary>窗口 1400(页面宽 1328): 展开后左缘 404, 排序圆右缘 388.4, 放得下就保持可见。</summary>
    [Fact]
    public void 展开放得下时_类别胶囊保持可见()
    {
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(1328, 520);
        Assert.True(SearchFilterRowPolicy.KindTabsFit(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true, compact: false));
    }

    [Fact]
    public void 没有排序圆时保留四像素擦边容差()
    {
        // 类别胶囊右缘 335.8, 搜索左缘 334: 旧设计允许 1.8px 擦边, 不应因此收起。
        Assert.True(SearchFilterRowPolicy.KindTabsFit(
            334, KindWidth, SortDiameter, sortVisible: false, compact: false));
        // 超过 4px 仍然收起。
        Assert.False(SearchFilterRowPolicy.KindTabsFit(
            330, KindWidth, SortDiameter, sortVisible: false, compact: false));
    }

    [Theory]
    [InlineData(0)]       // 布局未跑完
    [InlineData(double.NaN)]
    public void 搜索左缘无效时不显示类别胶囊(double searchLeft)
    {
        Assert.False(SearchFilterRowPolicy.KindTabsFit(
            searchLeft, KindWidth, SortDiameter, sortVisible: true, compact: false));
    }

    [Fact]
    public void 窄档始终收起类别胶囊()
    {
        Assert.False(SearchFilterRowPolicy.KindTabsFit(
            2000, KindWidth, SortDiameter, sortVisible: true, compact: true));
    }

    [Fact]
    public void 没量到类别胶囊宽度时不显示()
    {
        Assert.False(SearchFilterRowPolicy.KindTabsFit(
            2000, 0, SortDiameter, sortVisible: true, compact: false));
    }
}
