using System;
using System.Collections.Generic;
using System.Windows.Media;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// 卡片墙滚动帧率探针(2026-11-29)。
///
/// ★ **默认关闭、零开销**: 仅当环境变量 <c>BILIDESK_SCROLL_PROBE=1</c> 时挂载;
///   未开启时所有入口(NotifyScroll/EnsureInstalled)立即返回, 不订阅任何事件、不分配内存。
/// ★ 用途: 在**真实滚动**期间用 <see cref="CompositionTarget.Rendering"/> 记录帧间隔,
///   滚动停手后把 p50 / p95 / max / 长帧数(&gt;33ms)写进诊断日志,
///   作为"改前 / 改后"的客观对比数据(见 CardWallPanel 的可见带二分与重活节流)。
/// ★ 为什么挂在 CardWallPanel.OnCoverScrollChanged: 那里是卡片墙唯一稳定收到滚动信号的入口,
///   由它调 <see cref="NotifyScroll"/> —— 探针本身不参与任何布局/渲染逻辑。
/// </summary>
public static class ScrollFrameProbe
{
    /// <summary>是否启用(环境变量开关)。默认 false。</summary>
    public static bool Enabled { get; } =
        Environment.GetEnvironmentVariable("BILIDESK_SCROLL_PROBE") == "1";

    /// <summary>本次滚动会话内各渲染帧的间隔(ms)。</summary>
    private static readonly List<double> _frames = new();

    /// <summary>滚动停手多久算一次会话结束(ms)。</summary>
    private const int SessionIdleMs = 300;

    /// <summary>超过这么长的帧间隔视为"页面切走/休眠", 不计入统计(ms)。</summary>
    private const int MaxPlausibleFrameMs = 500;

    private static bool _installed;
    private static bool _sessionActive;
    private static long _lastScrollTick;
    private static long _lastFrameTick;

    /// <summary>卡片墙每收到一次 ScrollChanged 调一次。默认关闭时立即返回。</summary>
    public static void NotifyScroll()
    {
        if (!Enabled) return;
        EnsureInstalled();
        if (!_sessionActive)
        {
            _sessionActive = true;
            _frames.Clear();
        }
        _lastScrollTick = Environment.TickCount64;
    }

    private static void EnsureInstalled()
    {
        if (_installed) return;
        _installed = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        var now = Environment.TickCount64;
        if (_lastFrameTick != 0 && _sessionActive)
        {
            var dt = now - _lastFrameTick;
            if (dt > 0 && dt < MaxPlausibleFrameMs) _frames.Add(dt);
        }
        _lastFrameTick = now;

        // 滚动停手超过 SessionIdleMs ⇒ 结束本次会话并汇报一次。
        if (_sessionActive && now - _lastScrollTick > SessionIdleMs)
        {
            _sessionActive = false;
            Report();
        }
    }

    private static void Report()
    {
        if (_frames.Count == 0) return;

        var sorted = new List<double>(_frames);
        sorted.Sort();
        double Percentile(double q)
        {
            var idx = (int)Math.Ceiling(sorted.Count * q) - 1;
            if (idx < 0) idx = 0;
            if (idx >= sorted.Count) idx = sorted.Count - 1;
            return sorted[idx];
        }

        var longFrames = 0;
        foreach (var f in sorted) if (f > 33) longFrames++;

        DiagnosticsState.Note(
            $"[ScrollProbe] frames={sorted.Count} p50={Percentile(0.50):F1}ms p95={Percentile(0.95):F1}ms " +
            $"max={Percentile(1.0):F1}ms longFrames(>33ms)={longFrames}");

        _frames.Clear();
    }
}
