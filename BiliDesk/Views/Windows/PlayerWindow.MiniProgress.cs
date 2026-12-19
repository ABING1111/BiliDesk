using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow
{
    // ------------------------------------------------------------ 控制栏收起时的底部进度(2026-12-19)
    //
    // 需求: 控制栏自动收起后, 在视频区下沿常驻一条细进度线, 让用户仍然看得见"播到哪了"。
    // 约定(改这里时别丢):
    //   · **只展示, 不接管鼠标**: 图层 IsHitTestVisible=False, 不拖进度、不挡手势;
    //     鼠标一动仍然走原来的"立即唤出控制栏", 底部进度随即淡出;
    //   · **不另起时间源**: 已播段仍跟 ProgressSlider.Value(0~1000) 走,
    //     与正常播放/键盘跳转/重播/片尾满格同一份数据, 不会和控制栏进度条各走各的;
    //   · **整宽换算**: 底部进度线没有 11px 滑块让位, 比例直接 × 轨道宽度(不走 TrackMetrics);
    //   · **不跟面板主题**: 底部有渐变压暗 + 半透明白轨, 已播段取 AccentBrush —— 它压在任意视频画面上,
    //     浅色主题下若跟着换成深色填充, 暗画面里就看不见了;
    //   · **平滑不逐帧布局**(2026-12-19 二次调整): 心跳 500ms 才改一次 ProgressSlider.Value,
    //     若直接把宽度赋成新值就是"一格一格跳"。这里把填充条固定为整宽, 每来一个新值用
    //     ScaleX 做 500ms 线性补间(只走渲染, 不触发布局); 拖进度/键盘跳转/重播等突跳一律瞬切;
    //   · 底部进度线在 XAML 里声明在聆听/加载/失败/播完遮罩之前, 那些遮罩会自然盖住它;
    //     这里只负责"控制栏收起了 + 当前不是聆听/播完 + 有可用的进度条"这一层状态。

    /// <summary>当前是否应该显示底部进度(目标态, 不等动画; 动画收尾的 Completed 也认它)。</summary>
    private bool _miniProgressShown;

    /// <summary>
    /// 当前状态下是否该显示底部进度线。
    /// ★ 直播(ProgressSlider 被禁用)、聆听见、播完页都要退场: 它们各自有更合适的进度表达,
    ///   底部再挂一条视频进度只会重复或误导(播完页上还会透过遮罩露出来)。
    /// </summary>
    private bool ShouldShowMiniProgress()
    {
        if (_closing || !_controlsHidden) return false;
        if (_isListenMode || _endPageVisible) return false;
        if (_mpv == null || ProgressSlider == null || !ProgressSlider.IsEnabled) return false;
        return true;
    }

    /// <summary>按当前状态切换底部进度的显隐(状态变化后调用; 重复调用幂等)。</summary>
    private void RefreshMiniProgressVisibility(bool animate)
    {
        if (ShouldShowMiniProgress()) ShowMiniProgress(animate);
        else HideMiniProgress(animate);
    }

    /// <summary>
    /// 底部进度线的有效宽度。图层 Collapsed 时 ActualWidth 可能还是 0(或旧值),
    /// 所以统一优先取图层实测宽, 拿不到就退回视频区根 Grid 的宽度 —— 两者等宽。
    /// </summary>
    private double MiniProgressWidth()
    {
        if (MiniProgressLayer != null && MiniProgressLayer.ActualWidth > 0) return MiniProgressLayer.ActualWidth;
        return VideoAreaRoot?.ActualWidth ?? 0;
    }

    /// <summary>
    /// 按进度值同步底部已播段。由三处驱动:
    ///   · ProgressSlider.Value 的每一次变化(见 OnProgressValueChanged 开头, 在 _updatingSlider 闸门之前);
    ///   · 底部图层尺寸变化(窗口缩放/全屏/铺满窗口);
    ///   · 底部进度线刚显示时(先对齐当前值, 不做补间)。
    /// </summary>
    /// <param name="sliderValue">进度值(0~1000); null = 取当前 ProgressSlider.Value。</param>
    /// <param name="animate">
    /// 是否允许把"正常播放的一个心跳步进"做成补间。只有用户正在看底部进度线、
    /// 正在播放、且新值相对当前显示值只前进了约一个心跳的量时才补间;
    /// 拖进度/键盘跳转/重播/暂停/片尾一律瞬切(见 TryGetMiniProgressAnimation)。
    /// </param>
    private void UpdateMiniProgressFill(double? sliderValue = null, bool animate = false)
    {
        if (MiniProgressFill == null || MiniProgressFillScale == null) return;

        var value = sliderValue ?? ProgressSlider?.Value ?? 0;
        var min = ProgressSlider?.Minimum ?? 0;
        var max = ProgressSlider?.Maximum ?? 1000;
        var range = max - min;
        var ratio = range > 0 ? (value - min) / range : 0;
        if (double.IsNaN(ratio) || double.IsInfinity(ratio)) ratio = 0;
        ratio = Math.Clamp(ratio, 0, 1);

        // 填充条本体始终是整条轨道宽 —— 比例由 ScaleX 表达, 补间时不必每帧改 Width/触发布局。
        var width = MiniProgressWidth();
        MiniProgressFill.Width = width;

        // 读"当前显示到哪": 若上一次补间还在跑, ScaleX 返回的是动画当前值, 不是终点,
        // 这样新补间从当前位置接上, 不会回跳。
        var from = MiniProgressFillScale.ScaleX;
        if (double.IsNaN(from) || double.IsInfinity(from)) from = 0;
        from = Math.Clamp(from, 0, 1);

        var duration = TimeSpan.Zero;
        var smooth = width > 0 && animate && TryGetMiniProgressAnimation(from, ratio, out duration);

        // 先清旧动画并把基准值设成新目标(FillBehavior.Stop: 动画结束后自然落在这个基准值上)。
        MiniProgressFillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MiniProgressFillScale.ScaleX = width > 0 ? ratio : 0;
        if (!smooth) return;

        // 线性补间: 播放进度本身就是匀速的, 不能加缓动; 时长取一个心跳间隔, 正好接上下一次回写。
        var tween = new DoubleAnimation(from, ratio, duration)
        {
            FillBehavior = FillBehavior.Stop
        };
        MiniProgressFillScale.BeginAnimation(ScaleTransform.ScaleXProperty, tween);
    }

    /// <summary>
    /// 判断这次进度变化是否适合做平滑补间; 适合则给出补间时长(= 当前心跳间隔)。
    ///
    /// 判据不是固定阈值, 而是"相对总时长的一个心跳步进":
    ///   正常播放 500ms 心跳前进 duration500ms / total(再乘当前倍速), 允许 3 倍抖动余量;
    ///   拖进度条、键盘 ±5s、重播、换片后的突跳都远大于这个量 ⇒ 直接瞬切到真实位置,
    ///   不能演成一段 500ms 的"快进扫过"(那会让用户以为跳转没生效)。
    /// </summary>
    private bool TryGetMiniProgressAnimation(double from, double to, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (!_miniProgressShown || _closing || _ended || _isSeeking || _mpv == null) return false;
        try { if (!EngineIsPlaying) return false; } catch { return false; }

        // 只补"向前走"; 往回跳(重播/回拖)或原地不动都瞬切。
        if (!(to > from)) return false;

        long total;
        try { total = _totalMs > 0 ? _totalMs : EngineLengthMs; }
        catch { return false; }
        if (total <= 0) return false;

        var interval = _progressTimer?.Interval ?? ProgressTickIdle;
        if (interval <= TimeSpan.Zero) interval = ProgressTickIdle;

        var rate = 1.0;
        try { rate = EngineRate; } catch { /* 原生对象暂时读不到就按 1 倍算 */ }
        if (double.IsNaN(rate) || rate <= 0) rate = 1;
        // 倍速上限按播放器支持的档位夹一下, 免得脏值把"突跳"误判成正常步进。
        var expectedStep = interval.TotalMilliseconds * Math.Clamp(rate, 0.25, 8.0) / total;
        if (!(expectedStep > 0)) return false;

        // 3 倍余量: 心跳偶尔晚一拍/位速略飘仍算正常步进; 5 秒键盘跳转即使在 3 小时视频里
        // 也是一个心跳步进的 10 倍, 不会被误补间。
        if (to - from > expectedStep * 3.0 + 0.0005) return false;

        duration = interval;
        return true;
    }

    /// <summary>
    /// 换片时把底部进度线的瞬时状态收干净(由 ResetForNewMedia 调用, 2026-12-19)。
    /// 只复位字段与图层; 复位后要不要重新显示由随后的 RefreshMiniProgressVisibility 决定。
    /// </summary>
    private void ResetMiniProgressForNewMedia()
    {
        _miniProgressShown = false;
        if (MiniProgressFillScale != null)
        {
            MiniProgressFillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            MiniProgressFillScale.ScaleX = 0;
        }
        if (MiniProgressLayer == null) return;
        MiniProgressLayer.BeginAnimation(OpacityProperty, null);
        MiniProgressLayer.Opacity = 0;
        MiniProgressLayer.Visibility = Visibility.Collapsed;
    }

    /// <summary>底部图层尺寸变化: 填充宽度与章节刻度都要按新宽度重排(不做补间, 立刻对齐)。</summary>
    private void OnMiniProgressGeometryChanged()
    {
        UpdateMiniProgressFill(animate: false);
        RenderMiniChapterMarks();
    }

    private void ShowMiniProgress(bool animate)
    {
        if (MiniProgressLayer == null) return;
        _miniProgressShown = true;

        // 从当前透明度接续(快速来回移动鼠标时, 可能正处在淡出中途), 避免从 0 重新跳一下。
        var from = MiniProgressLayer.Opacity;
        MiniProgressLayer.BeginAnimation(OpacityProperty, null);
        MiniProgressLayer.Visibility = Visibility.Visible;
        MiniProgressLayer.IsHitTestVisible = false;
        MiniProgressLayer.Opacity = 1;

        // 图层刚从 Collapsed 变 Visible 时还没走布局, 这里用视频区宽度兜底先画一帧;
        // 布局完成后 SizeChanged 会再按实测宽校正一次。刚显示时直接对齐当前进度, 不从 0 扫过来。
        UpdateMiniProgressFill(animate: false);
        RenderMiniChapterMarks();

        if (!animate || from >= 0.999) return;
        var fadeIn = new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(220))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        MiniProgressLayer.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void HideMiniProgress(bool animate)
    {
        if (MiniProgressLayer == null) return;
        var wasShown = _miniProgressShown;
        _miniProgressShown = false;
        if (MiniProgressLayer.Visibility != Visibility.Visible) return;
        if (!wasShown) return;   // 已经在淡出的路上, 别被重复调用重启动画

        var from = MiniProgressLayer.Opacity;
        MiniProgressLayer.BeginAnimation(OpacityProperty, null);
        MiniProgressLayer.Opacity = 0;

        if (!animate || from <= 0.001)
        {
            MiniProgressLayer.Visibility = Visibility.Collapsed;
            return;
        }

        var fadeOut = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(140))
        {
            FillBehavior = FillBehavior.Stop
        };
        fadeOut.Completed += (_, _) =>
        {
            // 淡出期间又被唤出(ShowMiniProgress 把目标态改回 true)时绝不能收: 否则会黑一下再出现。
            if (!_miniProgressShown && MiniProgressLayer != null)
                MiniProgressLayer.Visibility = Visibility.Collapsed;
        };
        MiniProgressLayer.BeginAnimation(OpacityProperty, fadeOut);
    }
}
