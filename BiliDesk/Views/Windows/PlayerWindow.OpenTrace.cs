using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace BiliDesk.Views;

/// <summary>
/// 一次“点击打开播放器 → 真实首帧/过渡层收起”的全链路里程碑计时。
/// 旧 [Timing] 只从 LoadVideoAsync 开头算，把入场动画、视图构造、mpv 初始化全漏掉了；
/// 这里从点击起算，阶段日志进 player-debug.txt（现在由后台线程异步落盘，不拖 UI）。
/// </summary>
public partial class PlayerWindow
{
    private static readonly object OpenTraceGate = new();
    private static readonly Stopwatch OpenTraceWatch = new();
    private static readonly List<string> OpenTraceMarks = new();
    private static long _openTraceStartTick;
    private static string _openTraceTag = "";

    /// <summary>最近 6 秒内有一次正在观察的打开流程（UiLatencyMonitor 用 150ms 阈值抓入场卡顿）。</summary>
    internal static bool IsOpenTraceRecent
        => Environment.TickCount64 - Volatile.Read(ref _openTraceStartTick) <= 6_000;

    internal static void TraceOpenStart(string source, string bvid)
    {
        lock (OpenTraceGate)
        {
            OpenTraceWatch.Restart();
            OpenTraceMarks.Clear();
            _openTraceTag = source + " " + bvid;
            OpenTraceMarks.Add($"click@{OpenTraceWatch.ElapsedMilliseconds}ms {_openTraceTag}");
            Volatile.Write(ref _openTraceStartTick, Environment.TickCount64);
        }
        WritePlayerDebug($"[OpenTrace] begin source={source} bvid={bvid}\n");
    }

    internal static void TraceOpenMark(string stage)
    {
        if (!IsOpenTraceRecent) return;
        long ms;
        lock (OpenTraceGate)
        {
            if (!OpenTraceWatch.IsRunning) return;
            ms = OpenTraceWatch.ElapsedMilliseconds;
            OpenTraceMarks.Add($"{stage}@{ms}ms");
        }
        WritePlayerDebug($"[OpenTrace] {stage} at={ms}ms tag={_openTraceTag}\n");
    }

    internal static string DumpOpenTraceForDiagnostics()
    {
        lock (OpenTraceGate)
        {
            var sb = new StringBuilder();
            foreach (var m in OpenTraceMarks) sb.AppendLine(m);
            return sb.ToString();
        }
    }
}
