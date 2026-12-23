using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 最大化防越界守卫(见 MaxSizeEdgeGuard)。
///
/// 依据(本机实测, 100% 与 200% 缩放均验证): 请求尺寸 == 工作区时, Windows 会把最大化窗口
/// 四边各撑大一条不可见缩放边框(100% 8px / 200% 13px); 只要请求小 1px 就按字面摆放。
/// 主屏(3840x2160@200%, 工作区 (0,0)-(3840,2064), 边框 13px)左边贴着 3200x2000 的副屏时,
/// 不守卫 → 窗口 (−13,−13)-(3853,2077) 越到副屏 → WPF 整窗切到副屏的适配器;
/// 守卫(宽 −1) → (0,0)-(3839,2064) 留在本屏内。
/// </summary>
public class MaxSizeEdgeGuardTests
{
    private const int WorkL = 0, WorkT = 0, WorkR = 3840, WorkB = 2064;
    private const int Overflow200 = 13; // 200%: SM_CXSIZEFRAME 5 + SM_CXPADDEDBORDER 8

    [Fact]
    public void 单屏没有其它显示器时不触发守卫()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200, []);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 左侧贴边副屏只减宽度_本机主副屏布局()
    {
        // \\.\DISPLAY1 内屏 3200x2000, x ∈ [−3200, 0], 与主屏工作区垂直方向重叠
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3200, 0, 0, 2000)]);

        Assert.True(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 右侧贴边副屏只减宽度()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(3840, 0, 7040, 2000)]);

        Assert.True(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 上方贴边副屏只减高度()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(0, -2000, 3840, 0)]);

        Assert.True(g.Height);
        Assert.False(g.Width);
    }

    [Fact]
    public void 下方贴边副屏只减高度()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(0, 2064, 3840, 4064)]);

        Assert.False(g.Width);
        Assert.True(g.Height);
    }

    [Fact]
    public void 左右上下都有副屏时两个方向都减()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
        [
            new ScreenBounds(-3200, 0, 0, 2000),   // 左
            new ScreenBounds(3840, 0, 7040, 2000), // 右
            new ScreenBounds(0, -2000, 3840, 0),   // 上
            new ScreenBounds(0, 2064, 3840, 4064)  // 下
        ]);

        Assert.True(g.Width);
        Assert.True(g.Height);
    }

    [Fact]
    public void 其它显示器列表为null时不触发守卫()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200, null);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 左右两块同时相邻_只减宽度()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3200, 0, 0, 2000), new ScreenBounds(3840, 0, 7040, 2000)]);

        Assert.True(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 上下邻屏只与工作区横向部分重叠_只减高度()
    {
        // 上方副屏只在 x∈[1000,2000] 与工作区纵向并排 → 只影响高度, 不误判宽度
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(1000, -2000, 2000, 0)]);

        Assert.False(g.Width);
        Assert.True(g.Height);
    }

    [Fact]
    public void 克隆或镜像的同一矩形显示器_不触发守卫()
    {
        // 复制显示器: 两块 HMONITOR 的矩形完全相同(或仅比工作区多出任务栏那一条) → 不应触发任一轴
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(0, 0, 3840, 2064), new ScreenBounds(0, 0, 3840, 2160)]);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 副屏与工作区距离恰好等于边框_相切不触发守卫()
    {
        // 左副屏右缘在 −13px, 正好等于 13px 边框: 撑大后外框恰好贴到 0, 不压上邻屏(严格 > 判定)
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3213, 0, -13, 2000)]);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 副屏与工作区距离等于边框加一像素_不触发守卫()
    {
        // 14 = overflow + 1: 与「离得比边框还远」同一临界语义, 单独钉住
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3214, 0, -14, 2000)]);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 边框溢出量为负时按一像素处理()
    {
        // 紧贴右边界: 夹到 1px 后仍判为碰到
        var adjacent = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, -50,
            [new ScreenBounds(3840, 0, 7040, 2000)]);
        Assert.True(adjacent.Width);
        Assert.False(adjacent.Height);

        // 右侧隔 2px 缝: 夹到 1px 后 1 < 2 → 不触发(若直接拿 −50 判会误触发)
        var gap2 = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, -50,
            [new ScreenBounds(3842, 0, 7042, 2000)]);
        Assert.False(gap2.Width);
        Assert.False(gap2.Height);
    }

    [Fact]
    public void 请求矩形与工作区逐边相等才算相等()
    {
        Assert.True(MaxSizeEdgeGuard.RequestEqualsWork(0, 0, 3840, 2064, 0, 0, 3840, 2064));
        Assert.False(MaxSizeEdgeGuard.RequestEqualsWork(0, 0, 3839, 2064, 0, 0, 3840, 2064));
        Assert.False(MaxSizeEdgeGuard.RequestEqualsWork(0, 0, 3840, 2063, 0, 0, 3840, 2064));
        Assert.False(MaxSizeEdgeGuard.RequestEqualsWork(0, 0, 3840, 2160, 0, 0, 3840, 2064));
        Assert.False(MaxSizeEdgeGuard.RequestEqualsWork(1, 0, 3840, 2064, 0, 0, 3840, 2064));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]   // 请求==工作区但无 WindowChrome(标准标题栏窗口) → 不守卫
    [InlineData(false, true, false)]   // 有 WindowChrome 但请求!=工作区(播放器全屏有任务栏) → 不守卫
    [InlineData(false, false, false)]
    public void 只有请求等于工作区且是WindowChrome窗口才启用守卫(bool requestEqualsWork, bool hasWindowChrome, bool expected)
    {
        Assert.Equal(expected, MaxSizeEdgeGuard.ShouldApplyGuard(requestEqualsWork, hasWindowChrome));
    }

    [Fact]
    public void 副屏只与工作区重叠一部分也算贴边()
    {
        // 副屏上半在屏幕上方, 只有 y∈[2000,2064] 这一小段和工作区并排
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3200, 2000, 0, 4000)]);

        Assert.True(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 副屏离得比边框还远_不触发守卫()
    {
        // 左副屏右边缘在主屏左边界外 14px = overflow + 1 → 撑大也碰不到
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3214, 0, -14, 2000)]);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 副屏离得比边框近_虽然没贴边仍触发守卫()
    {
        // 左副屏右边缘在主屏左边界外 12px < 13px 边框 → 撑大后仍会压上去 1px
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3212, 0, -12, 2000)]);

        Assert.True(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 斜对角只碰角_两个方向都按保守处理()
    {
        // 左上方副屏: 右下角正好在 (0,0)
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(-3200, -2000, 0, 0)]);

        Assert.True(g.Width);
        Assert.True(g.Height);
    }

    [Fact]
    public void 副屏在右侧但垂直方向完全错开_不触发守卫()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(3840, 4000, 7040, 6000)]);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 退化矩形被忽略_不会误开守卫()
    {
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, Overflow200,
            [new ScreenBounds(0, 0, 0, 0), new ScreenBounds(10, 10, 5, 20)]);

        Assert.False(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 边框溢出量非正时按一像素处理()
    {
        // 右邻屏幕紧贴右边界: 哪怕只按 1px 也应当判为碰到
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, 0,
            [new ScreenBounds(3840, 0, 7040, 2000)]);

        Assert.True(g.Width);
        Assert.False(g.Height);
    }

    [Fact]
    public void 一百百分比缩放八像素边框_离得近的副屏仍触发()
    {
        // 100% 缩放: 边框 4+4=8px; 左副屏右边缘在 −7px → 撑大 8px 会压上 1px
        var g = MaxSizeEdgeGuard.Compute(WorkL, WorkT, WorkR, WorkB, 8,
            [new ScreenBounds(-3207, 0, -7, 1000)]);

        Assert.True(g.Width);
        Assert.False(g.Height);
    }
}