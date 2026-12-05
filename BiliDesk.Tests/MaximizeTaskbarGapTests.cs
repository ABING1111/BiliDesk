using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 自动隐藏任务栏时的最大化尺寸(issue #65, 2026-12-06)。
///
/// ★ 依据真机实测(chen-zeong/DTV issue #184): 窗口比显示器各边短 1px 时
///   SHQueryUserNotificationState 恢复 QUNS_ACCEPTS_NOTIFICATIONS, 自动隐藏任务栏可贴边弹出;
///   而 WM_GETMINMAXINFO 的 ptMaxSize 就是最终外框尺寸(本仓库 maxgaprobe 探针实测系统不再补边框),
///   所以宽高各减 1 即可。
/// </summary>
public class MaximizeTaskbarGapTests
{
    [Fact]
    public void 一百二十五百分比_宽高各留一像素()
    {
        var t = MaximizeTaskbarGap.Compute(1920, 1080);

        Assert.Equal(1919, t.SizeX);
        Assert.Equal(1079, t.SizeY);
    }

    [Fact]
    public void 其他分辨率同样各留一像素()
    {
        var t = MaximizeTaskbarGap.Compute(2560, 1440);

        Assert.Equal(2559, t.SizeX);
        Assert.Equal(1439, t.SizeY);
    }

    [Fact]
    public void 显示器过小时退化但不返回非正尺寸()
    {
        var t = MaximizeTaskbarGap.Compute(1, 1);

        Assert.True(t.SizeX >= 1);
        Assert.True(t.SizeY >= 1);
    }
}
