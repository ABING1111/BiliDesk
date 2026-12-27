using System;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 单窗口打开视频的入场运动参数与封面等比铺满规则(纯计算, 不依赖 WPF)。
/// </summary>
public class PlayerOpenMotionTests
{
    [Fact]
    public void 展开曲线零速度起步且以长减速收尾()
    {
        Assert.True(PlayerOpenMotion.AccelerationRatio > 0, "起步要有加速段，不能第一帧就全速冲出");
        Assert.True(PlayerOpenMotion.DecelerationRatio > PlayerOpenMotion.AccelerationRatio,
            "减速段应明显长于加速段，让展开柔和落位");
        Assert.InRange(PlayerOpenMotion.CruiseRatio, 0.01, 0.5);
        Assert.InRange(PlayerOpenMotion.AccelerationRatio + PlayerOpenMotion.DecelerationRatio, 0.5, 1.0);
    }

    [Fact]
    public void 时序参数从容但不拖沓()
    {
        // 原 170ms 三次方缓出前段过冲; 放到 200~280ms 才走得出加减速, 又不至于让打开显得慢。
        Assert.InRange(PlayerOpenMotion.ExpandDurationMs, 200, 280);
        Assert.InRange(PlayerOpenMotion.RevealDurationMs, 120, 180);
        Assert.InRange(PlayerOpenMotion.FloorFadeInMs, 80, 200);
        Assert.True(PlayerOpenMotion.ExistingViewRevealDelayMs < PlayerOpenMotion.ExpandDurationMs);
        Assert.True(PlayerOpenMotion.ExistingViewRevealDelayMs + PlayerOpenMotion.ExistingViewRevealDurationMs
                    <= PlayerOpenMotion.ExpandDurationMs + 60);
    }

    [Fact]
    public void 封面等比铺满目标矩形并居中裁切()
    {
        // 卡片 16:9、视频区(1280x660 窗口去掉右栏)约 1.49:1、源图 16:10
        var start = PlayerOpenMotion.CoverPlacement(100, 200, 236, 132, 1280, 800);
        var end = PlayerOpenMotion.CoverPlacement(0, 44, 920, 616, 1280, 800);

        Assert.Equal(Math.Max(236 / 1280.0, 132 / 800.0), start.Scale, 6);
        Assert.Equal(Math.Max(920 / 1280.0, 616 / 800.0), end.Scale, 6);

        // 缩放是单一等比因子: 图宽高同比例放大, 源图不会被拉扁。
        Assert.True(1280 * start.Scale >= 236 - 1e-6 && 800 * start.Scale >= 132 - 1e-6);
        Assert.True(1280 * end.Scale >= 920 - 1e-6 && 800 * end.Scale >= 616 - 1e-6);

        // 图片中心与目标矩形中心重合(居中裁切, 溢出量两侧对称)。
        Assert.Equal(100 + 236 / 2.0, 1280 / 2.0 + start.OffsetX, 6);
        Assert.Equal(200 + 132 / 2.0, 800 / 2.0 + start.OffsetY, 6);
        Assert.Equal(920 / 2.0, 1280 / 2.0 + end.OffsetX, 6);
        Assert.Equal(44 + 616 / 2.0, 800 / 2.0 + end.OffsetY, 6);
    }

    [Fact]
    public void 展开全程等比缩放的封面始终盖满线性变化的裁剪窗口()
    {
        const double sx = 100, sy = 200, sw = 236, sh = 132;
        const double ex = 0, ey = 44, ew = 920, eh = 616;
        const double srcW = 1280, srcH = 800;
        var a = PlayerOpenMotion.CoverPlacement(sx, sy, sw, sh, srcW, srcH);
        var b = PlayerOpenMotion.CoverPlacement(ex, ey, ew, eh, srcW, srcH);

        for (var i = 0; i <= 20; i++)
        {
            var p = i / 20.0;
            var wx = sx + (ex - sx) * p;
            var wy = sy + (ey - sy) * p;
            var ww = sw + (ew - sw) * p;
            var wh = sh + (eh - sh) * p;
            var scale = a.Scale + (b.Scale - a.Scale) * p;
            var offsetX = a.OffsetX + (b.OffsetX - a.OffsetX) * p;
            var offsetY = a.OffsetY + (b.OffsetY - a.OffsetY) * p;

            var imgW = srcW * scale;
            var imgH = srcH * scale;
            var imgLeft = srcW / 2 + offsetX - imgW / 2;
            var imgTop = srcH / 2 + offsetY - imgH / 2;
            var imgRight = imgLeft + imgW;
            var imgBottom = imgTop + imgH;

            Assert.True(imgLeft <= wx + 1e-6 && imgTop <= wy + 1e-6, $"p={p}: 左上露底");
            Assert.True(imgRight >= wx + ww - 1e-6 && imgBottom >= wy + wh - 1e-6, $"p={p}: 右下露底");
            // 裁剪窗口与封面中心同步移动(不会出现内容漂移)。
            Assert.Equal(wx + ww / 2, srcW / 2 + offsetX, 6);
            Assert.Equal(wy + wh / 2, srcH / 2 + offsetY, 6);
        }
    }

    [Fact]
    public void 源图尺寸无效时给出安全兜底()
    {
        Assert.Equal((1, 0, 0), PlayerOpenMotion.CoverPlacement(10, 20, 0, 100, 1280, 800));
        Assert.Equal((1, 0, 0), PlayerOpenMotion.CoverPlacement(10, 20, 100, 100, 0, 800));
    }
}
