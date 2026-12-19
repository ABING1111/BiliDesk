using System;
using System.Collections.Generic;

namespace BiliDesk.Services.Playback;

/// <summary>
/// <see cref="MpvPlayerEngine"/> 的构造参数（全部是显式输入，方便探针/单测按需覆盖）。
/// 默认值 = 真实应用在 Windows 桌面上的常规形态：真实窗口 + 硬件解码 + 缓存 + 无日志。
/// </summary>
public sealed class MpvEngineConfig
{
    /// <summary>
    /// 视频输出宿主窗口句柄（传给 mpv 的 <c>wid</c>）。
    /// <see cref="IntPtr.Zero"/> = 无窗口（探针的无窗基准，此时默认 vo=null）。
    /// </summary>
    public IntPtr WindowHandle { get; init; }

    /// <summary>是否允许硬件解码（true → hwdec=auto-safe；false → hwdec=no 软解）。</summary>
    public bool HardwareDecoding { get; init; } = true;

    /// <summary>硬件解码模式（mpv --hwdec 值）；空白回退到 auto-safe。</summary>
    public string HardwareDecodingMode { get; init; } = MpvOptionsBuilder.DefaultHwdec;

    /// <summary>显式指定渲染后端（如 gpu-next / gpu / null）；null = 按 WindowHandle 自动选。</summary>
    public string? Vo { get; init; }

    /// <summary>显式指定音频输出（如 wasapi / null）；null = 交给 mpv 默认。</summary>
    public string? Ao { get; init; }

    /// <summary>是否启用 mpv 流缓存（false → cache=no，用于缓存代理等特殊场景排查）。</summary>
    public bool EnableCache { get; init; } = true;

    /// <summary>
    /// HDR 色彩空间提示（mpv target-colorspace-hint=yes + gpu-api=d3d11）。
    /// 默认关闭；只有确认真机 HDR 链路可用后才在上层打开（见 QualityPreference 逐档解锁）。
    /// </summary>
    public bool HdrColorspaceHint { get; init; }

    /// <summary>诊断日志级别：no（默认关闭）| warn | info | v（verbose）。</summary>
    public string LogLevel { get; init; } = "no";

    /// <summary>附加/覆盖选项（例如 BufferPolicy 映射出来的 demuxer-max-bytes 等），最后写入、优先级最高。</summary>
    public IReadOnlyDictionary<string, string>? ExtraOptions { get; init; }
}
