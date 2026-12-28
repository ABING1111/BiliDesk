using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BiliDesk.Helpers;

/// <summary>
/// 主窗口左侧导航栏的动效行为。只动画模板层的 Opacity 与 RenderTransform，
/// 不改布局尺寸，也不改共享主题画刷的 Color。
///
/// 分层约定（见 Styles.xaml 的 NavRadioStyle）：
///   · HoverLayer / SelectedLayer：悬停底与选中胶囊底，交叉淡化互不覆盖；
///   · Indicator：左侧选中指示条，Opacity + ScaleY 展开/收起；
///   · Cp：内容层，点击时做轻微按压回弹。
///
/// 所有动画都支持中途反向（不带显式 From，从当前插值继续走）；系统关闭
/// 「动画效果」(SystemParameters.ClientAreaAnimation) 时直接落到最终状态。
/// </summary>
public static class NavMotion
{
    private static readonly ConditionalWeakTable<FrameworkElement, NavState> States = new();
    private static readonly ConditionalWeakTable<FrameworkElement, LogoState> LogoStates = new();

    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(NavMotion),
            new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

    public static readonly DependencyProperty BrandLogoEnabledProperty =
        DependencyProperty.RegisterAttached(
            "BrandLogoEnabled", typeof(bool), typeof(NavMotion),
            new PropertyMetadata(false, OnLogoEnabledChanged));

    public static bool GetBrandLogoEnabled(DependencyObject d) => (bool)d.GetValue(BrandLogoEnabledProperty);
    public static void SetBrandLogoEnabled(DependencyObject d, bool value) => d.SetValue(BrandLogoEnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RadioButton radio) return;
        if ((bool)e.NewValue)
        {
            if (States.TryGetValue(radio, out _)) return;
            var state = new NavState(radio);
            States.Add(radio, state);
            state.HookLifetime();
        }
        else if (States.TryGetValue(radio, out var existing))
        {
            existing.DetachAll();
            States.Remove(radio);
        }
    }

    private static void OnLogoEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border logo) return;
        if ((bool)e.NewValue)
        {
            if (LogoStates.TryGetValue(logo, out _)) return;
            var state = new LogoState(logo);
            LogoStates.Add(logo, state);
            state.HookLifetime();
        }
        else if (LogoStates.TryGetValue(logo, out var existing))
        {
            existing.DetachAll();
            LogoStates.Remove(logo);
        }
    }

    internal static bool ShouldAnimate => SystemParameters.ClientAreaAnimation;

    private static Duration Ms(int value) => new(TimeSpan.FromMilliseconds(value));

    private static void Fade(FrameworkElement? target, double to, int ms, bool immediate = false)
    {
        if (target == null) return;
        if (immediate || !ShouldAnimate)
        {
            target.BeginAnimation(UIElement.OpacityProperty, null);
            target.Opacity = to;
            return;
        }

        target.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            },
            HandoffBehavior.SnapshotAndReplace);
    }

    private static void ScaleY(ScaleTransform? scale, double to, int ms, bool immediate = false)
    {
        if (scale == null) return;
        if (immediate || !ShouldAnimate)
        {
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleY = to;
            return;
        }

        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            },
            HandoffBehavior.SnapshotAndReplace);
    }

    private static void UniformScale(ScaleTransform? scale, double to, int ms, bool immediate = false)
    {
        if (scale == null) return;
        if (immediate || !ShouldAnimate)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scale.ScaleY = to;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(ms);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(to, duration) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(to, duration) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
    }

    private static void PressBounce(ScaleTransform? scale)
    {
        if (scale == null || !ShouldAnimate) return;
        var down = new DoubleAnimation
        {
            To = 0.92,
            Duration = Ms(55),
            AutoReverse = true,
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, down, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, down, HandoffBehavior.SnapshotAndReplace);
    }

    private sealed class NavState
    {
        private readonly RadioButton _radio;
        private Border? _hover;
        private Border? _selected;
        private Border? _indicator;
        private ScaleTransform? _indicatorScale;
        private ScaleTransform? _contentScale;
        private bool _visualHooked;

        public NavState(RadioButton radio) => _radio = radio;

        public void HookLifetime()
        {
            _radio.Loaded += OnLoaded;
            _radio.Unloaded += OnUnloaded;
            if (_radio.IsLoaded) AttachVisual();
        }

        public void DetachAll()
        {
            _radio.Loaded -= OnLoaded;
            _radio.Unloaded -= OnUnloaded;
            DetachVisual();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => AttachVisual();
        private void OnUnloaded(object sender, RoutedEventArgs e) => DetachVisual();

        private void AttachVisual()
        {
            if (_visualHooked) return;
            _radio.ApplyTemplate();
            _hover = _radio.Template?.FindName("HoverLayer", _radio) as Border;
            _selected = _radio.Template?.FindName("SelectedLayer", _radio) as Border;
            _indicator = _radio.Template?.FindName("Indicator", _radio) as Border;
            _indicatorScale = _indicator?.RenderTransform as ScaleTransform;
            if (_radio.Template?.FindName("Cp", _radio) is FrameworkElement cp)
            {
                if (cp.RenderTransform is not ScaleTransform contentScale)
                {
                    contentScale = new ScaleTransform(1, 1);
                    cp.RenderTransform = contentScale;
                }
                _contentScale = contentScale;
            }

            _radio.MouseEnter += OnMouseEnter;
            _radio.MouseLeave += OnMouseLeave;
            _radio.Checked += OnChecked;
            _radio.Unchecked += OnUnchecked;
            _radio.Click += OnClick;
            _radio.IsVisibleChanged += OnIsVisibleChanged;
            _visualHooked = true;
            SyncVisual(immediate: true);
        }

        private void DetachVisual()
        {
            if (!_visualHooked) return;
            _radio.MouseEnter -= OnMouseEnter;
            _radio.MouseLeave -= OnMouseLeave;
            _radio.Checked -= OnChecked;
            _radio.Unchecked -= OnUnchecked;
            _radio.Click -= OnClick;
            _radio.IsVisibleChanged -= OnIsVisibleChanged;
            _visualHooked = false;

            // 页面隐藏/卸载途中不留下半截位移或透明残留。
            Fade(_hover, 0, 0, immediate: true);
            Fade(_selected, _radio.IsChecked == true ? 1 : 0, 0, immediate: true);
            Fade(_indicator, _radio.IsChecked == true ? 1 : 0, 0, immediate: true);
            ScaleY(_indicatorScale, _radio.IsChecked == true ? 1 : 0.35, 0, immediate: true);
            UniformScale(_contentScale, 1, 0, immediate: true);
        }

        private void OnMouseEnter(object sender, MouseEventArgs e) => SyncVisual(immediate: false);
        private void OnMouseLeave(object sender, MouseEventArgs e) => SyncVisual(immediate: false);
        private void OnChecked(object sender, RoutedEventArgs e) => SyncVisual(immediate: false);
        private void OnUnchecked(object sender, RoutedEventArgs e) => SyncVisual(immediate: false);
        private void OnClick(object sender, RoutedEventArgs e) => PressBounce(_contentScale);

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false) SyncVisual(immediate: true);
        }

        private void SyncVisual(bool immediate)
        {
            var checkedNow = _radio.IsChecked == true;
            var showHover = _radio.IsMouseOver && !checkedNow && _radio.IsEnabled;
            Fade(_hover, showHover ? 1 : 0, showHover ? 120 : 150, immediate);
            Fade(_selected, checkedNow ? 1 : 0, checkedNow ? 160 : 130, immediate);
            Fade(_indicator, checkedNow ? 1 : 0, checkedNow ? 160 : 120, immediate);
            ScaleY(_indicatorScale, checkedNow ? 1 : 0.35, 170, immediate);
        }

    }

    private sealed class LogoState
    {
        private readonly Border _logo;
        private ScaleTransform? _scale;
        private bool _pressed;
        private bool _hooked;

        public LogoState(Border logo) => _logo = logo;

        public void HookLifetime()
        {
            _logo.Loaded += OnLoaded;
            _logo.Unloaded += OnUnloaded;
            if (_logo.IsLoaded) Attach();
        }

        public void DetachAll()
        {
            _logo.Loaded -= OnLoaded;
            _logo.Unloaded -= OnUnloaded;
            Detach();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Attach();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();

        private void Attach()
        {
            if (_hooked) return;
            if (_logo.RenderTransform is not ScaleTransform scale)
            {
                scale = new ScaleTransform(1, 1);
                _logo.RenderTransform = scale;
            }
            _scale = scale;
            _logo.MouseEnter += OnMouseEnter;
            _logo.MouseLeave += OnMouseLeave;
            _logo.PreviewMouseLeftButtonDown += OnMouseDown;
            _logo.PreviewMouseLeftButtonUp += OnMouseUp;
            _hooked = true;
        }

        private void Detach()
        {
            if (!_hooked) return;
            _logo.MouseEnter -= OnMouseEnter;
            _logo.MouseLeave -= OnMouseLeave;
            _logo.PreviewMouseLeftButtonDown -= OnMouseDown;
            _logo.PreviewMouseLeftButtonUp -= OnMouseUp;
            _hooked = false;
            _pressed = false;
            UniformScale(_scale, 1, 0, immediate: true);
        }

        private void OnMouseEnter(object sender, MouseEventArgs e) => Update(immediate: false);
        private void OnMouseLeave(object sender, MouseEventArgs e)
        {
            _pressed = false;
            Update(immediate: false);
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            _pressed = true;
            Update(immediate: false);
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            _pressed = false;
            // 松开后再回弹一小拍，手感比瞬间回 1 柔和。
            if (_logo.Dispatcher != null)
                _logo.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => Update(immediate: false)));
        }

        private void Update(bool immediate)
        {
            var target = _pressed ? 0.94 : _logo.IsMouseOver ? 1.05 : 1.0;
            UniformScale(_scale, target, _pressed ? 90 : 150, immediate);
        }
    }
}
