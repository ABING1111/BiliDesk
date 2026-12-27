using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 单窗口模式打开视频时的入场运动参数与封面排布规则(纯计算, 可单测)。
///
/// 曲线: 展开通道统一用 Timeline 自带的加速/减速比例 —— 从零速度平滑起步, 中段匀速, 后半段长减速缓停;
/// 不用自定义 EasingFunctionBase: 它每帧回调托管代码, 会把动画从渲染线程拖回 UI 线程, 反而更容易掉帧。
/// </summary>
public static class PlayerOpenMotion
{
    /// <summary>封面裁剪窗口展开时长(ms)。原先 170ms + 三次方缓出前段过冲太急, 放到 240ms 才走得出完整的加减速。</summary>
    public const int ExpandDurationMs = 240;

    /// <summary>展开起步加速段占比(零速度起步, 避免第一帧就全速冲出)。</summary>
    public const double AccelerationRatio = 0.18;

    /// <summary>展开收尾减速段占比(长缓停, 避免硬着陆)。</summary>
    public const double DecelerationRatio = 0.62;

    /// <summary>展开中段匀速占比。</summary>
    public const double CruiseRatio = 1 - AccelerationRatio - DecelerationRatio;

    /// <summary>视频区近黑底淡入时长(ms)。</summary>
    public const int FloorFadeInMs = 140;

    /// <summary>冷启动路径: 真实视图挂载后覆盖层淡出时长(ms)。</summary>
    public const int RevealDurationMs = 150;

    /// <summary>已有视图(直接复用)路径: 展开后段开始交叠淡出的延迟(ms)。</summary>
    public const int ExistingViewRevealDelayMs = 130;

    /// <summary>已有视图路径: 交叠淡出时长(ms)。</summary>
    public const int ExistingViewRevealDurationMs = 150;

    /// <summary>
    /// 源图以「等比铺满 + 居中裁切」(UniformToFill, 与卡片封面同一套做法)放进目标矩形时的缩放,
    /// 以及以图片中心为原点时的位移(OffsetX/OffsetY = 目标矩形中心 - 源图半宽/半高)。
    ///
    /// 窗口矩形与这里的结果按同一进度线性插值时, 缩放后的图在任意进度都盖满窗口:
    /// 两端各自盖满, 且图宽高与窗口宽高都是进度的线性函数, 所以中途不会露底, 也不会被非等比拉伸。
    /// </summary>
    public static (double Scale, double OffsetX, double OffsetY) CoverPlacement(
        double rectX, double rectY, double rectWidth, double rectHeight,
        double sourceWidth, double sourceHeight)
    {
        if (!(rectWidth > 0) || !(rectHeight > 0)) return (1, 0, 0);
        if (!(sourceWidth > 0) || !(sourceHeight > 0)) return (1, 0, 0);
        var scale = Math.Max(rectWidth / sourceWidth, rectHeight / sourceHeight);
        return (scale,
            rectX + (rectWidth - sourceWidth) / 2,
            rectY + (rectHeight - sourceHeight) / 2);
    }
}
