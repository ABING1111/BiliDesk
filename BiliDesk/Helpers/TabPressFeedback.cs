using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>
/// 切换类 tab 点击时的按压回弹(1 → 0.9 → 1, 55ms 按下 + 55ms 回弹, EaseOut)。
/// 首页分段标签与播放器「简介 / 评论」共用, 保证两处手感一致。
///
/// 只缩传入的内容元素(模板里的 ContentPresenter), 不缩按钮本体:
/// 底部横条按按钮的布局坐标与实际宽度定位, 缩按钮会让测量到的位置在动画期间偏移。
/// RenderTransform 不在共享模板里写死: 模板共享的 Freezable 会被冻结, BeginAnimation 会抛异常。
/// </summary>
public static class TabPressFeedback
{
    public static void Play(FrameworkElement? target)
    {
        if (target == null) return;
        if (target.RenderTransform is not ScaleTransform scale || scale.IsFrozen)
        {
            scale = new ScaleTransform(1, 1);
            target.RenderTransformOrigin = new Point(0.5, 0.5);
            target.RenderTransform = scale;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var press = TimeSpan.FromMilliseconds(55);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, 0.9, press)
            {
                AutoReverse = true,
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, 0.9, press)
            {
                AutoReverse = true,
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
    }
}
