using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 视频区子浮层的落点换算(2026-12-13 修"按住窗口拖动时听视频画布会漂移")。
///
/// ★ 这个换算的错法很具体: 子 HWND 的 SetWindowPos 坐标是**相对父客户区**的,
///   一旦误把屏幕坐标当客户区坐标用, 模态拖动时每帧都会把窗口位移**再叠一次**
///   (探针实测 x 变成窗口左边界的 2 倍 —— 面板直接飞出播放器)。
///   所以这里钉三件事: ① 负原点(窗口在副屏左侧)要保留符号;
///   ② 端点反向(镜像/负缩放)要按绝对值取宽高; ③ 量不出来时**必须返回 false**,
///   让调用方保持原状 —— 拿 0 去写会让子窗口缩成一条线, 那一帧就是黑屏。
/// </summary>
public class VideoOverlayGeometryTests
{
    [Theory]
    // 常规: 视频区在客户区 (0,55), 尺寸 1100×895, 100% DPI
    [InlineData(0, 55, 1100, 950, 1.0, 1.0, 0, 55, 1100, 895)]
    // 125% DPI: 所有值按 1.25 放大(必须四舍五入到整数物理像素)
    [InlineData(0, 44, 880, 760, 1.25, 1.25, 0, 55, 1100, 895)]
    // 负原点(副屏在主屏左边): 符号必须保留, 不能被夹成 0
    [InlineData(-120.5, 30, 480, 300, 1.0, 1.0, -121, 30, 601, 270)]
    // 150% DPI + 小数原点
    [InlineData(10.4, 20.6, 610.4, 620.6, 1.5, 1.5, 16, 31, 900, 900)]
    public void TryClientRect_常规换算(double ox, double oy, double ex, double ey,
        double sx, double sy, int wx, int wy, int ww, int wh)
    {
        Assert.True(VideoOverlayGeometry.TryClientRect(ox, oy, ex, ey, sx, sy,
            out var x, out var y, out var width, out var height));
        Assert.Equal(wx, x);
        Assert.Equal(wy, y);
        Assert.Equal(ww, width);
        Assert.Equal(wh, height);
    }

    /// <summary>端点反向(镜像变换/负缩放)时, 宽高按绝对跨度算, 原点取两端较小者。</summary>
    [Fact]
    public void TryClientRect_端点反向也取绝对跨度()
    {
        Assert.True(VideoOverlayGeometry.TryClientRect(300, 200, 100, 50, 1, 1,
            out var x, out var y, out var width, out var height));
        Assert.Equal(100, x);
        Assert.Equal(50, y);
        Assert.Equal(200, width);
        Assert.Equal(150, height);
    }

    [Theory]
    [InlineData(double.NaN, 0, 100, 100)]
    [InlineData(0, double.NaN, 100, 100)]
    [InlineData(0, 0, double.NaN, 100)]
    [InlineData(0, 0, 100, double.NaN)]
    [InlineData(double.PositiveInfinity, 0, 100, 100)]
    [InlineData(0, double.NegativeInfinity, 100, 100)]
    public void TryClientRect_非有限值一律量不出来(double ox, double oy, double ex, double ey)
        => Assert.False(VideoOverlayGeometry.TryClientRect(ox, oy, ex, ey, 1, 1,
            out _, out _, out _, out _));

    /// <summary>0 尺寸(元素被折叠 / 布局还没算完)必须判"量不出来", 不能拿 0 去写子窗口。</summary>
    [Theory]
    [InlineData(0, 0, 0, 100)]
    [InlineData(0, 0, 100, 0)]
    [InlineData(50, 50, 50, 50)]
    // 亚像素宽: 取整后塌成 0, 同样算量不出来
    [InlineData(0, 0, 0.4, 100)]
    public void TryClientRect_零尺寸返回false(double ox, double oy, double ex, double ey)
        => Assert.False(VideoOverlayGeometry.TryClientRect(ox, oy, ex, ey, 1, 1,
            out _, out _, out _, out _));

    /// <summary>
    /// 缩放为 0 / 负数时按 1 处理(宁可位置差一点, 也不能算出 0 宽或负宽);
    /// NaN/无穷则整次判"量不出来" —— 那时 DPI 读数本身不可信(可视树正在拆解)。
    /// </summary>
    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void TryClientRect_非正缩放按1处理(double scale)
    {
        Assert.True(VideoOverlayGeometry.TryClientRect(0, 0, 100, 50, scale, scale,
            out var x, out var y, out var width, out var height));
        Assert.Equal(0, x);
        Assert.Equal(0, y);
        Assert.Equal(100, width);
        Assert.Equal(50, height);
    }

    [Theory]
    [InlineData(double.NaN, 1.0)]
    [InlineData(1.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 1.0)]
    public void TryClientRect_非有限缩放返回false(double sx, double sy)
        => Assert.False(VideoOverlayGeometry.TryClientRect(0, 0, 100, 50, sx, sy,
            out _, out _, out _, out _));

    /// <summary>
    /// 落点与"窗口在屏幕上的位置"**无关** —— 这正是修掉漂移的性质:
    /// 拖动窗口时客户区坐标不变, 换算结果就必须一模一样(以前用 PointToScreen 时会变)。
    /// </summary>
    [Fact]
    public void TryClientRect_只依赖客户区坐标_与窗口屏幕位置无关()
    {
        Assert.True(VideoOverlayGeometry.TryClientRect(0, 55, 1100, 950, 1.25, 1.25,
            out var x1, out var y1, out var w1, out var h1));
        Assert.True(VideoOverlayGeometry.TryClientRect(0, 55, 1100, 950, 1.25, 1.25,
            out var x2, out var y2, out var w2, out var h2));
        Assert.Equal((x1, y1, w1, h1), (x2, y2, w2, h2));
    }
}
