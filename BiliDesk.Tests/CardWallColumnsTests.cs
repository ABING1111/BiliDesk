using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 卡片墙"响应式网格"(2026-12-12 把视频卡片自动排列对齐参考客户端)。
/// 只覆盖纯逻辑 <see cref="CardWall.ColumnsForWidth"/> —— 拖窗口、滚动条出现等真实布局
/// 由真机探针覆盖。
/// </summary>
public class CardWallColumnsTests
{
    private const double Gap = CardWall.Gap;               // 20
    private const double VideoMin = CardWall.MinItemWidth;  // 260
    private const double PosterMin = CardWall.PosterMinItemWidth; // 220

    [Fact]
    public void 关键常量与参考网格对齐()
    {
        Assert.Equal(20, CardWall.Gap);                 // 桌面间距 20
        Assert.Equal(260, CardWall.MinItemWidth);       // 视频卡最小宽 260
        Assert.Equal(220, CardWall.PosterMinItemWidth); // 海报卡最小宽保持 220
        Assert.Equal(12, CardWall.MaxAutoColumns);      // 列数封顶 12
    }

    // ---------------- 视频卡: 无迟滞(冷启动) ----------------

    [Theory]
    [InlineData(1500, 5)]
    [InlineData(1400, 5)]
    [InlineData(1300, 4)]
    [InlineData(1200, 4)]
    [InlineData(1120, 4)]
    [InlineData(1119, 4)]
    [InlineData(1000, 3)]
    [InlineData(900, 3)]
    [InlineData(840, 3)]
    [InlineData(800, 3)]   // 公式给 2, 但保底列数抬到 3
    [InlineData(600, 3)]   // 同上
    [InlineData(519, 2)]   // 掉到保底 2 列
    [InlineData(400, 2)]
    [InlineData(299, 1)]
    [InlineData(200, 1)]
    public void 视频卡列数按宽度铺满(double avail, int expected)
    {
        Assert.Equal(expected, CardWall.ColumnsForWidth(avail, 0, VideoMin, Gap));
    }

    [Fact]
    public void 超宽屏列数封顶()
    {
        Assert.Equal(12, CardWall.ColumnsForWidth(10_000, 0, VideoMin, Gap));
    }

    // ---------------- 海报卡: 密度明显高于视频卡 ----------------

    [Theory]
    [InlineData(1200, 5)]
    [InlineData(2400, 10)]
    [InlineData(720, 3)]
    [InlineData(480, 2)]
    [InlineData(300, 2)]
    [InlineData(200, 1)]
    public void 海报卡列数按宽度铺满(double avail, int expected)
    {
        Assert.Equal(expected, CardWall.ColumnsForWidth(avail, 0, PosterMin, Gap));
    }

    [Fact]
    public void 同一宽度下海报比视频更密()
    {
        Assert.Equal(4, CardWall.ColumnsForWidth(1200, 0, VideoMin, Gap));
        Assert.Equal(5, CardWall.ColumnsForWidth(1200, 0, PosterMin, Gap));
    }

    // ---------------- 迟滞: 滚动条 18px 不该让整墙跳一列 ----------------

    [Fact]
    public void 迟滞_临近阈值时不减列()
    {
        // 冷启动在 1300 下是 4 列; 但当前已是 5 列、宽度只比 5 列阈值小一点 => 保留 5 列。
        Assert.Equal(4, CardWall.ColumnsForWidth(1300, 0, VideoMin, Gap));
        Assert.Equal(5, CardWall.ColumnsForWidth(1300, 5, VideoMin, Gap));
    }

    [Fact]
    public void 迟滞_窄出死区才减列()
    {
        // 1200 下 5 列已经明显挤不下(每张 220 < 260-24) => 减到 4。
        Assert.Equal(4, CardWall.ColumnsForWidth(1200, 5, VideoMin, Gap));
    }

    [Fact]
    public void 迟滞_富余才加列()
    {
        // 当前 4 列, 1600 宽足够放下 5 列(每张 300 >= 260+24) => 加到 5。
        Assert.Equal(5, CardWall.ColumnsForWidth(1600, 4, VideoMin, Gap));
    }

    [Fact]
    public void 迟滞_当前列数过多时逐列收敛()
    {
        Assert.Equal(5, CardWall.ColumnsForWidth(1400, 6, VideoMin, Gap));
    }
}
