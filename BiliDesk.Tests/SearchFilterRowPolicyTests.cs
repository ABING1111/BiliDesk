using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 搜索页左上角筛选行与居中搜索卡的横向避让规则。
///   · 2026-12-10 "搜索栏展开被左侧筛选图案遮挡"(搜索卡收起→展开, 左缘左移 40px);
///   · 2026-12-13 用户要求"位置不够时把搜索分类做成一个按钮而不是直接隐藏, 点击后展开;
///     展开位置不够就隐藏搜索框" —— 判据从"显不显示"改成"摊开还是收成圆钮"。
/// </summary>
public class SearchFilterRowPolicyTests
{
    private const double KindWidth = 299.8;   // 实测五枚类别 tab 胶囊宽度(左缘固定 36, 右缘 335.8)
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
    public void 收起放得下但展开放不下时_必须收成圆钮()
    {
        const double pageWidth = 1248;
        var collapsedLeft = SearchFilterRowPolicy.SearchLeft(pageWidth, 440);
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(pageWidth, 520);

        Assert.True(SearchFilterRowPolicy.FullCapsuleFits(
            collapsedLeft, KindWidth, SortDiameter, sortVisible: true));
        Assert.False(SearchFilterRowPolicy.FullCapsuleFits(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true));
        Assert.Equal(SearchFilterRowPolicy.RowMode.Compact, SearchFilterRowPolicy.ModeFor(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true));
    }

    /// <summary>窗口 1360(页面宽 1288)是另一个真实复现宽度, 展开后差 4.4 DIP。</summary>
    [Fact]
    public void 展开后只差一点点也算压住_排序圆按零容差()
    {
        const double pageWidth = 1288;
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(pageWidth, 520);

        Assert.Equal(384, expandedLeft, 3);
        Assert.False(SearchFilterRowPolicy.FullCapsuleFits(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true));
    }

    /// <summary>窗口 1400(页面宽 1328): 展开后左缘 404, 排序圆右缘 388.4, 放得下就摊开。</summary>
    [Fact]
    public void 展开放得下时_分类胶囊保持摊开()
    {
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(1328, 520);
        Assert.True(SearchFilterRowPolicy.FullCapsuleFits(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true));
        Assert.Equal(SearchFilterRowPolicy.RowMode.Full, SearchFilterRowPolicy.ModeFor(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true));
    }

    [Fact]
    public void 没有排序圆时保留四像素擦边容差()
    {
        // 类别胶囊右缘 335.8, 搜索左缘 334: 旧设计允许 1.8px 擦边, 不应因此收成圆钮。
        Assert.True(SearchFilterRowPolicy.FullCapsuleFits(
            334, KindWidth, SortDiameter, sortVisible: false));
        // 超过 4px 仍然收成圆钮。
        Assert.False(SearchFilterRowPolicy.FullCapsuleFits(
            330, KindWidth, SortDiameter, sortVisible: false));
    }

    [Theory]
    [InlineData(0)]       // 布局未跑完
    [InlineData(double.NaN)]
    public void 搜索左缘无效时不摊开分类胶囊(double searchLeft)
    {
        Assert.False(SearchFilterRowPolicy.FullCapsuleFits(
            searchLeft, KindWidth, SortDiameter, sortVisible: true));
        Assert.Equal(SearchFilterRowPolicy.RowMode.Compact, SearchFilterRowPolicy.ModeFor(
            searchLeft, KindWidth, SortDiameter, sortVisible: true));
    }

    [Fact]
    public void 没量到类别胶囊宽度时只能收成圆钮()
    {
        Assert.False(SearchFilterRowPolicy.FullCapsuleFits(
            2000, 0, SortDiameter, sortVisible: true));
    }

    // ---------------------------------------------------------------- 2026-12-13: 收成圆钮

    /// <summary>
    /// 最窄的 840 窗口(导航轨 60 ⇒ 页面宽 780): 分类收成圆钮(36+44.5=80.5)后,
    /// 排序圆(再 +8+46.15)到 136.3, 搜索卡展开态左缘 130 —— 排不下, 这时**让掉排序圆**。
    /// ★ 分类圆钮本身仍然常驻(用户 2026-12-13 要求分类不能消失); 让位的是排序。
    ///   改造前这里排序圆是可用的, 所以这条用例是**取舍的显式记录**, 不是回归。
    /// </summary>
    [Fact]
    public void 最窄窗口里只留分类圆钮_排序让位()
    {
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(780, 520);   // 840 - 导航 60
        Assert.Equal(130, expandedLeft, 3);
        Assert.False(SearchFilterRowPolicy.FullCapsuleFits(
            expandedLeft, KindWidth, SortDiameter, sortVisible: true));
        Assert.False(SearchFilterRowPolicy.SortFits(expandedLeft, SortDiameter, SortDiameter));
    }

    /// <summary>窗口 960(页面宽 900): 搜索卡展开态左缘 190, 两颗圆(136.3)放得下, 排序保留。</summary>
    [Fact]
    public void 稍宽一档排序圆就回来了()
    {
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(900, 520);
        Assert.Equal(190, expandedLeft, 3);
        Assert.True(SearchFilterRowPolicy.SortFits(expandedLeft, SortDiameter, SortDiameter));
    }

    /// <summary>页面宽 500(搜索卡展开态左缘 -10): 两颗圆也挤不下, 这时让掉排序圆。</summary>
    [Fact]
    public void 圆钮与排序圆都挤不下时只让排序()
    {
        var expandedLeft = SearchFilterRowPolicy.SearchLeft(500, 520);
        Assert.False(SearchFilterRowPolicy.SortFits(expandedLeft, SortDiameter, SortDiameter));
    }

    /// <summary>分类圆钮永远不因空间不足而消失 —— 这是 2026-12-13 用户要求的核心。</summary>
    [Fact]
    public void 分类圆钮在任何宽度都保留_只是形态不同()
    {
        foreach (var pageWidth in new double[] { 400, 600, 768, 1000, 1248, 1328, 1800 })
        {
            var expandedLeft = SearchFilterRowPolicy.SearchLeft(pageWidth, 520);
            var mode = SearchFilterRowPolicy.ModeFor(expandedLeft, KindWidth, SortDiameter, true);
            // 只有两种形态, 没有"不显示"这一档
            Assert.True(mode is SearchFilterRowPolicy.RowMode.Full
                             or SearchFilterRowPolicy.RowMode.Compact);
        }
    }

    /// <summary>这一行的右缘 = 左距 + 胶囊宽 (+ 间隙 + 排序圆)。宿主用它预判"展开后压不压搜索框"。</summary>
    [Fact]
    public void 行右缘把左距与间隙都算进去()
    {
        Assert.Equal(36 + KindWidth, SearchFilterRowPolicy.RowRight(KindWidth, SortDiameter, false), 3);
        Assert.Equal(36 + KindWidth + 8 + SortDiameter,
            SearchFilterRowPolicy.RowRight(KindWidth, SortDiameter, true), 3);
    }
}
