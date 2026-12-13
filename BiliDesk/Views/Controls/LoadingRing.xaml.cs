using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 转圈指示器。
///
/// ★★★ 动画为什么从 XAML 搬到代码里(2026-12-13):
///   原来用 <c>&lt;EventTrigger RoutedEvent="Loaded"&gt;</c> 起一个 Forever 的 Storyboard。
///   这个控件有 44 个调用点, 而主窗口把页面实例**常驻**在 PageLayer 里(MainWindow.ShowPage),
///   页面切走只是 Visibility 变掉, 元素并没有卸载 —— 于是那个 Storyboard 会一直转下去。
///   几十个时钟同时空转, 合成器每帧都要为它们算一次变换, 是本项目里最容易捡到的一笔开销。
///
/// ★ 现在的起停规则:
///   Loaded          → 若可见则起;
///   IsVisibleChanged→ 可见则起, 不可见则停;
///   Unloaded        → 停并解绑。
///   停止时不仅 Stop, 还要 <c>BeginAnimation(..., null)</c> 把属性上的动画值清掉 ——
///   否则会**停在一个随机角度**上(半截的弧线比不转更难看)。
///
/// ★ 为什么不用 CompositionTarget.Rendering 自己算角度: 那会让本控件失去"WPF 原生动画"的
///   线程亲和与优先级处理, 而且要自己处理每帧的 delta。Storyboard 在这里足够, 关键是别让它空转。
/// </summary>
public partial class LoadingRing : UserControl
{
    /// <summary>一次性构造的 Storyboard(每个实例一份, 起停都复用它)。</summary>
    private Storyboard? _spin;

    /// <summary>是否正在转(StopSpin 要幂等: IsVisibleChanged 会重复触发)。</summary>
    private bool _spinning;

    public LoadingRing()
    {
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => StartSpin();

    private void OnUnloaded(object sender, RoutedEventArgs e) => StopSpin();

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue) StartSpin();
        else StopSpin();
    }

    /// <summary>
    /// 起转(幂等: 已在转就什么都不做, IsVisibleChanged 与 Loaded 会重复触发)。
    /// ★ 每次都是从 0 起转, 不接续停之前的角度 —— 停的时候已经把动画值清掉了,
    ///   硬要接续就得先记住角度、再写回属性, 那点"跳格"在 1 秒一圈的转圈上根本看不出来。
    /// </summary>
    private void StartSpin()
    {
        if (_spinning || !IsVisible) return;

        _spin ??= BuildSpin();
        _spinning = true;
        _spin.Begin();
    }

    /// <summary>停转并清掉属性上的动画值(否则会停在半截角度上)。</summary>
    private void StopSpin()
    {
        if (_spinning)
        {
            _spinning = false;
            _spin?.Stop();
        }

        // 无论刚才在不在转, 都确保没有残留动画(Stop 之后属性值仍是最后一帧)。
        if (Rot.HasAnimatedProperties) Rot.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private Storyboard BuildSpin()
    {
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Storyboard.SetTarget(anim, Rot);
        Storyboard.SetTargetProperty(anim, new PropertyPath(RotateTransform.AngleProperty));

        var sb = new Storyboard();
        sb.Children.Add(anim);
        return sb;
    }
}