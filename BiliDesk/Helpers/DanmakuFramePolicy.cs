using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 弹幕逐帧推进的纯计算部分(不依赖 WPF, 可单测)。
///
/// ★ 背景(2026-12-12 渲染压力优化):
///   播放时 <c>OnDanmakuRendering</c> 每渲染帧都遍历在飞的弹幕, 逐条写
///   <c>TranslateTransform.X</c>(滚动弹幕)或 <c>UIElement.Opacity</c>(固定弹幕)。
///   一次依赖属性写入会让渲染线程重画那个元素 ⇒ 写"没变的值"就是白付一次重绘。
///
/// ★ 本类只回答一个问题: **这次要不要写**。
///   · 滚动弹幕: X 每帧都在变 ⇒ 通常要写;
///   · 固定弹幕: 淡出前 <c>FixedOpacity</c> 恒为 1.0 ⇒ 乘上用户基线后是常数 ⇒ **不用写**。
///     这是本项优化唯一的实质收益点(固定弹幕占屏时长比滚动弹幕长得多)。
///
/// ★ 判据用"差值小于阈值就不写", 而不是"完全相等才不写":
///   亚像素级��微小抖动不值得为它触发一次重绘, 但也不能大到影响观感(位置会被写进去)。
/// </summary>
public static class DanmakuFramePolicy
{
    /// <summary>
    /// 位移写入的阈值(像素)。小于它就不写。
    /// ★ 取 0.01px: 比"完全相等"宽松一点点(能吃掉浮点噪声),
    ///   又远小于一个物理像素, 肉眼不可能察觉 ⇒ 不会因为跳过写入而让弹幕"卡住"。
    /// </summary>
    public const double PositionEpsilon = 0.01;

    /// <summary>
    /// 不透明度写入的阈值(0~1)。小于它就不写。
    /// ★ 取 0.002: 相当于 0.2% 的透明度差, 肉眼不可见, 但足以吃掉"恒为 1.0"的重复写。
    /// </summary>
    public const double OpacityEpsilon = 0.002;

    /// <summary>这次要不要写新的位移。</summary>
    public static bool ShouldWritePosition(double current, double next)
        => Math.Abs(next - current) > PositionEpsilon;

    /// <summary>这次要不要写新的不透明度。</summary>
    public static bool ShouldWriteOpacity(double current, double next)
        => Math.Abs(next - current) > OpacityEpsilon;

    /// <summary>
    /// 一条在飞弹幕这一帧要做什么(纯函数: 不碰实例状态)。
    /// </summary>
    public enum FrameAction
    {
        /// <summary>已到寿命终点: 从画布上摘掉。</summary>
        Finished,

        /// <summary>要写位移(滚动弹幕)。</summary>
        WritePosition,

        /// <summary>要写不透明度(固定弹幕)。</summary>
        WriteOpacity,

        /// <summary>值没变: 什么都不写。</summary>
        NoChange,
    }

    /// <summary>
    /// 决定一条在飞弹幕这一帧的动作。
    /// </summary>
    /// <param name="elapsed">已经过去的时间(秒)。</param>
    /// <param name="totalSeconds">总时长(秒)。</param>
    /// <param name="isFixed">true = 固定弹幕(只改不透明度), false = 滚动弹幕(只改位移)。</param>
    /// <param name="current">当前已写入的值(位移或不透明度)。</param>
    /// <param name="next">这一帧算出来的新值。</param>
    public static FrameAction Decide(double elapsed, double totalSeconds, bool isFixed,
        double current, double next)
    {
        if (Helpers.DanmakuMotion.IsFinished(elapsed, totalSeconds)) return FrameAction.Finished;
        if (isFixed)
            return ShouldWriteOpacity(current, next) ? FrameAction.WriteOpacity : FrameAction.NoChange;
        return ShouldWritePosition(current, next) ? FrameAction.WritePosition : FrameAction.NoChange;
    }

    /// <summary>
    /// 固定弹幕这一帧的不透明度(用户基线 × 淡出系数)。
    /// ★ 与 <see cref="DanmakuMotion.FixedOpacity"/> 语义一致, 只是多乘了用户基线。
    /// </summary>
    public static double FixedOpacity(double elapsed, double totalSeconds, double userBaseline)
        => userBaseline * DanmakuMotion.FixedOpacity(elapsed, totalSeconds);
}