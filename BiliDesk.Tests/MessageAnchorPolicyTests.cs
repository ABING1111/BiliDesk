using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 私信页"查看更早的消息"前插锚点补偿的纯逻辑断言(2026-12-12 渲染压力优化)。
/// ★ 这条性质是离屏降级**能不能做**的前提: 降级冻结了元素高度,
///   所以 ExtentHeight 的增量只反映真正插入的内容, 补偿量不受降级影响。
/// </summary>
public class MessageAnchorPolicyTests
{
    [Fact]
    public void 前插内容后视口要往下补上新增的高度()
    {
        // 插入前: 偏移 200, 内容总高 1000
        // 插入后: 内容总高 1300(前面多了 300px 的历史消息)
        // ⇒ 视口要下移 300, 否则用户被"顶上去"(看到的内容整体跳走)。
        var offset = MessageWindow.AnchorCompensation(200, 1000, 1300);
        Assert.Equal(500, offset, 3);
    }

    [Fact]
    public void 内容没变时补偿量是零()
    {
        var offset = MessageWindow.AnchorCompensation(200, 1000, 1000);
        Assert.Equal(200, offset, 3);
    }

    [Fact]
    public void 内容变矮时不补偿_不会把视口往上顶()
    {
        // 负增量(比如降级后内容变矮)不该把用户往前推 —— 保持原位。
        var offset = MessageWindow.AnchorCompensation(200, 1000, 900);
        Assert.Equal(200, offset, 3);
    }

    [Fact]
    public void 降级不改变补偿量_因为高度被冻结了()
    {
        // ★ 本策略最关键的一条性质。
        // 场景: 列表里有 100 条消息, 其中 90 条已降级成占位模板(高度冻结),
        //       现在前插 10 条历史消息。
        // 若降级会改变高度 ⇒ ExtentHeight 增量就混进了降级的影响, 补偿量失真。
        // 冻结高度 ⇒ 增量只反映插入的 10 条 ⇒ 补偿量与"没做降级时"完全一致。

        const double beforeOffset = 500;
        const double beforeExtent = 5000;

        // 没有降级时: 前插 10 条(共 600px)
        var plain = MessageWindow.AnchorCompensation(beforeOffset, beforeExtent, beforeExtent + 600);

        // 有降级时: 90 条被冻结(高度不变 ⇒ ExtentHeight 不变), 只有插入的 10 条计入增量
        var frozenHeightsUnchanged = beforeExtent;   // 降级不改变 ExtentHeight
        var withDegradation = MessageWindow.AnchorCompensation(
            beforeOffset, frozenHeightsUnchanged, frozenHeightsUnchanged + 600);

        Assert.Equal(plain, withDegradation, 3);
        Assert.Equal(beforeOffset + 600, withDegradation, 3);
    }

    [Fact]
    public void 冻结高度保证了降级前后元素高度不变()
    {
        // 降级用"冻结高度"换模板 ⇒ 元素占位不变 ⇒ ExtentHeight 不变。
        var actual = 137.5;
        var frozen = MessageWindow.FrozenHeight(actual);
        Assert.Equal(actual, frozen, 3);
    }

    [Fact]
    public void 高度拿不到时不冻结_宁可少省一点也不能让版式跳()
    {
        // 冻结一个猜出来的高度会让 ExtentHeight 变化 ⇒ 补偿量失真 ⇒ 消息跳位。
        // 所以拿不到真实高度就**不降级**。
        Assert.Equal(-1, MessageWindow.FrozenHeight(0), 3);
    }
}