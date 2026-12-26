using System;
using System.Windows;
using System.Windows.Media;
using BiliDesk.Helpers;

namespace BiliDesk.Views;

public partial class PlayerWindow
{
    // ------------------------------------------------------------ 主进度条平滑移动
    //
    // 背景: 播放心跳每 500ms 才回写一次 ProgressSlider.Value, 短视频上滑块与已播段
    // 会"半秒跳一格"; 心跳偶发迟到/引擎时钟块量化还会造成一顿一顿的步进。
    //
    // 做法: 在两次心跳之间用 CompositionTarget.Rendering 按显示刷新率驱动 SmoothProgressClock,
    // 把连续媒体位置换算成 0~1000 写回 ProgressSlider.Value。为什么不碰 Slider 的动画/渲染偏移:
    //   1. 写 Value 时同时套上现有的 _updatingSlider 闸门 —— OnProgressValueChanged 同步触发,
    //      看到闸门直接 return, 绝不会把平滑帧误当成跳转去 SeekTo;
    //   2. WPF 原生 Track 随 Value 一起移动 Thumb 和已播段 Bar, 滑块与轨道永远严丝合缝,
    //      拖动/气泡/TrackMetrics 读到的 ProgressSlider.Value 也始终是"屏幕上看到的位置";
    //   3. MiniProgress 在平滑帧期间(见 _smoothProgressFrameActive)直接跟值不叠加二次 500ms 补间,
    //      否则每帧重启 500ms 补间会让底部细进度线永远滞后半个心跳;
    //   4. 控制栏隐藏/暂停/拖动/跳转等待期/直播/聆听态一律停掉渲染回调, 不空跑:
    //      停下时保留最后一帧已写入的 Value(不弹回旧的逻辑心跳值), 心跳照常按原逻辑回写,
    //      等条件恢复后再由心跳或 ShowControls 重新启动, 启停均无视觉跳变。

    private readonly SmoothProgressClock _smoothProgressClock = new();
    private bool _smoothProgressHooked;
    private bool _smoothProgressFrameActive;

    /// <summary>
    /// 播放心跳里调用: 给平滑时钟喂确认位置; 返回 true 表示平滑循环接管了这一拍的 Value
    /// (调用方跳过原逻辑心跳值写入, 避免把逻辑心跳值写回导致边界处轻微跳一下)。
    /// </summary>
    private bool TryRunSmoothProgressHeartbeat(long confirmedMediaMs, long lengthMs)
    {
        if (_closing || ProgressSlider == null || lengthMs <= 0 || _isLive)
        {
            StopSmoothProgressLoop();
            return false;
        }

        var now = Environment.TickCount64;
        // 跳转等待/宽限期由 SeekTo 钉值负责, 心跳不喂平滑时钟, 避免把等待期的冻结读数当成稳态播放。
        if (_pendingSeekMs >= 0 || now < _seekGraceUntil || _isSeeking || _ended)
        {
            StopSmoothProgressLoop();
            return false;
        }

        var interval = _progressTimer?.Interval.TotalMilliseconds ?? ProgressTickIdle.TotalMilliseconds;
        if (double.IsNaN(interval) || interval < 50) interval = ProgressTickIdle.TotalMilliseconds;

        var rate = 1.0;
        try { rate = EngineRate; } catch { /* 原生对象暂时读不到就按 1x 喂, 下拍修正 */ }
        var isPlaying = false;
        try { isPlaying = EngineIsPlaying; } catch { /* 读不到按未播放处理 */ }
        var thresholdMs = Math.Max(1500.0, interval * Math.Clamp(rate, 0.25, 8.0) * 4.0);

        // 先喂时钟(即使控制栏隐藏也照常喂: 保持锚点新鲜, 唤出控制栏后立刻平滑且无跳变)。
        _smoothProgressClock.OnHeartbeat(confirmedMediaMs, now, interval, rate, isPlaying, thresholdMs);

        if (!isPlaying || _controlsHidden)
        {
            StopSmoothProgressLoop();
            return false;
        }

        StartSmoothProgressLoop();
        // 把连续时钟位置(而非原始心跳值)写进 Slider, 段与段之间位置完全连续。
        var value = Math.Clamp(_smoothProgressClock.ValueMs * 1000.0 / lengthMs,
            ProgressSlider.Minimum, ProgressSlider.Maximum);
        WriteSmoothSliderValue(value);
        return true;
    }

    private void WriteSmoothSliderValue(double value)
    {
        _updatingSlider = true;
        _smoothProgressFrameActive = true;
        try { ProgressSlider.Value = value; }
        finally
        {
            _smoothProgressFrameActive = false;
            _updatingSlider = false;
        }
    }

    private void StartSmoothProgressLoop()
    {
        if (_smoothProgressHooked || _closing) return;
        _smoothProgressHooked = true;
        CompositionTarget.Rendering += OnSmoothProgressRendering;
    }

    /// <summary>停止平滑帧循环; 不改写当前 ProgressSlider.Value(保留屏幕当前位置, 零回跳)。</summary>
    private void StopSmoothProgressLoop()
    {
        if (!_smoothProgressHooked) return;
        _smoothProgressHooked = false;
        CompositionTarget.Rendering -= OnSmoothProgressRendering;
        // 时钟基准对齐到屏幕上停住的显示位置, 下次启动从这里接着走。
        var length = SafeEngineLengthMs();
        if (length > 0 && ProgressSlider != null)
            _smoothProgressClock.Snap(ProgressSlider.Value * (double)length / 1000.0, Environment.TickCount64);
    }

    private bool CanRunSmoothProgressFrame()
    {
        if (_closing || _mpv == null || ProgressSlider == null) return false;
        if (!ProgressSlider.IsEnabled || _isLive || _isListenMode) return false;
        if (_controlsHidden || _ended || _isSeeking || _pendingSeekMs >= 0) return false;
        if (Environment.TickCount64 < _seekGraceUntil) return false;
        if (ControlBar == null || ControlBar.Visibility != Visibility.Visible) return false;
        if (SurfaceHost != null && !SurfaceHost.IsSurfaceVisibleToUser) return false;
        try { return EngineIsPlaying; } catch { return false; }
    }

    private void OnSmoothProgressRendering(object? sender, EventArgs e)
    {
        if (!CanRunSmoothProgressFrame())
        {
            StopSmoothProgressLoop();
            return;
        }

        var lengthMs = SafeEngineLengthMs();
        if (lengthMs <= 0)
        {
            StopSmoothProgressLoop();
            return;
        }

        var mediaMs = Math.Clamp(_smoothProgressClock.Evaluate(Environment.TickCount64), 0, lengthMs);
        var value = Math.Clamp(mediaMs * 1000.0 / lengthMs, ProgressSlider.Minimum, ProgressSlider.Maximum);

        // 微小平移(<1e-4 量程)不值得重排一帧 Track(长视频静止抖动吸收期会走到这里)。
        if (Math.Abs(value - ProgressSlider.Value) < 0.0001) return;

        WriteSmoothSliderValue(value);
    }

    private long SafeEngineLengthMs()
    {
        try { return EngineLengthMs; } catch { return 0; }
    }
}
