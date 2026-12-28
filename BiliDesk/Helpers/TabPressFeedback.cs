using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>
/// 切换类 tab 点击时的按压回弹(1 → 0.9 → 1, 55ms 按下 + 55ms 回弹, EaseOut)。
/// 首页分段标签、播放器「简介 / 评论」、设置页胶囊标签与订阅页标签共用, 保证手感一致。
///
/// 只缩模板里的内容元素(名为 Cp 的 ContentPresenter), 不缩按钮本体:
/// 底部横条按按钮的布局坐标与实际宽度定位, 缩按钮会让测量到的位置在动画期间偏移。
/// RenderTransform 不在共享模板里写死: 模板共享的 Freezable 会被冻结, BeginAnimation 会抛异常。
///
/// 用法: 在控件样式里设置 <c>helpers:TabPressFeedback.Enabled="True"</c>,
/// 并在模板里给承载文字的 ContentPresenter 起名 <c>Cp</c>。
/// </summary>
public static class TabPressFeedback
{
    /// <summary>是否启用点击按压回弹。挂在 ButtonBase(含 RadioButton / ToggleButton)上。</summary>
    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(TabPressFeedback),
            new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject d) => (bool)d.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject d, bool value) => d.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button) return;
        button.Click -= OnTabClick;
        if ((bool)e.NewValue) button.Click += OnTabClick;
    }

    private static void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ButtonBase button || !button.IsLoaded) return;
        Play(button.Template?.FindName("Cp", button) as FrameworkElement);
    }

    public static void Play(FrameworkElement? target)
    {
        if (target == null || !SystemParameters.ClientAreaAnimation) return;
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
