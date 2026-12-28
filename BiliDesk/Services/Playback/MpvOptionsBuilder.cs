using System;
using System.Collections.Generic;
using System.Globalization;
using BiliDesk.Helpers;

namespace BiliDesk.Services.Playback;

/// <summary>
/// libmpv 选项/属性的纯逻辑构造（不碰原生库、不依赖 WPF，可单测）。
///
/// 固定前提（全部来自接入 libmpv 时的实测）：
///   · config=no / load-scripts=no / osc=no：禁止读用户 mpv 配置与内置 OSD，行为完全由本应用决定；
///   · input-default-bindings=no / input-vo-keyboard=no：键盘鼠标全部由 WPF 层接管；
///   · ytdl=no：否则 mpv 会对 B 站 URL 起 youtube-dl 子进程并报错；
///   · user-agent / referrer：B 站 CDN 校验（与 LibVLC 时代的 :http-referrer 等价）；
///   · 逐文件的音频用 audio-files（不是 --audio-file，那只是 CLI 别名，API 里设不进去）。
/// </summary>
public static class MpvOptionsBuilder
{
    public const string DefaultUserAgent = HttpDefaults.UserAgent;
    public const string DefaultReferrer = "https://www.bilibili.com/";
    public const string DefaultHwdec = "auto-safe";
    public const string VoGpuNext = "gpu-next";
    public const string VoNull = "null";

    /// <summary>
    /// 「音量均衡」使用的 mpv 音频滤镜(EBU R128 单遍动态响度归一化):
    /// 目标响度 -16 LUFS、真峰值上限 -1.5 dBTP(防削波)、响度范围 11 LU。
    /// 已用随包 libmpv 实测支持、可播放中实时挂上/卸下, 且跨 loadfile 保持。
    /// </summary>
    public const string VolumeNormalizationFilter = "loudnorm=I=-16:TP=-1.5:LRA=11";

    /// <summary>start 小于该秒数（含 NaN）视为不续播。</summary>
    public const double MinStartSeconds = 0.05;

    /// <summary>引擎初始化后要 mpv_observe_property 的属性清单（名称 + 需要的数据格式）。</summary>
    public static IReadOnlyList<(string Name, MpvFormat Format)> ObservedProperties { get; } = new[]
    {
        ("time-pos", MpvFormat.Double),
        ("duration", MpvFormat.Double),
        ("pause", MpvFormat.Flag),
        ("core-idle", MpvFormat.Flag),
        ("paused-for-cache", MpvFormat.Flag),
        ("eof-reached", MpvFormat.Flag),
        ("speed", MpvFormat.Double),
        ("volume", MpvFormat.Double),
        ("mute", MpvFormat.Flag),
        ("estimated-frame-number", MpvFormat.Int64),
        ("track-list/count", MpvFormat.Int64),
        ("container-fps", MpvFormat.Double),
        ("estimated-vf-fps", MpvFormat.Double),
        ("display-fps", MpvFormat.Double),
        ("current-ao", MpvFormat.String),
        ("aid", MpvFormat.String),
        ("video-codec", MpvFormat.String),
        ("audio-codec-name", MpvFormat.String),
        ("hwdec-current", MpvFormat.String),
        ("current-vo", MpvFormat.String),
    };

    /// <summary>把日志级别归一成 mpv 认识的级别串（no / warn / info / v）。未知值一律 no，避免误开日志。</summary>
    public static string NormalizeLogLevel(string? level)
    {
        var v = (level ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            "warn" or "warning" => "warn",
            "info" => "info",
            "v" or "verbose" or "all" => "v",
            _ => "no",
        };
    }

    /// <summary>生成 mpv_initialize 之前要 set 的全部选项（顺序不乱、名字固定）。</summary>
    public static Dictionary<string, string> BuildOptions(MpvEngineConfig config)
    {
        if (config is null) throw new ArgumentNullException(nameof(config));

        var o = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["config"] = "no",
            ["load-scripts"] = "no",
            ["osc"] = "no",
            ["input-default-bindings"] = "no",
            ["input-vo-keyboard"] = "no",
            ["terminal"] = "no",
            ["idle"] = "yes",
            ["force-window"] = "no",
            ["ytdl"] = "no",
            ["user-agent"] = DefaultUserAgent,
            ["referrer"] = DefaultReferrer,
        };

        var vo = string.IsNullOrWhiteSpace(config.Vo)
            ? (config.WindowHandle != IntPtr.Zero ? VoGpuNext : VoNull)
            : config.Vo!.Trim();
        o["vo"] = vo;

        if (!string.IsNullOrWhiteSpace(config.Ao)) o["ao"] = config.Ao!.Trim();

        var hwdec = config.HardwareDecoding
            ? (string.IsNullOrWhiteSpace(config.HardwareDecodingMode) ? DefaultHwdec : config.HardwareDecodingMode.Trim())
            : "no";
        o["hwdec"] = hwdec;

        if (!config.EnableCache) o["cache"] = "no";

        if (config.WindowHandle != IntPtr.Zero)
            o["wid"] = config.WindowHandle.ToInt64().ToString(CultureInfo.InvariantCulture);

        if (config.HdrColorspaceHint)
        {
            o["target-colorspace-hint"] = "yes";
            o["gpu-api"] = "d3d11";
        }

        o["msg-level"] = "all=" + NormalizeLogLevel(config.LogLevel);

        if (config.ExtraOptions != null)
        {
            foreach (var kv in config.ExtraOptions)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key)) o[kv.Key] = kv.Value;
            }
        }
        return o;
    }

    /// <summary>
    /// 每次 Load 前由引擎写入 options/audio-files（没有独立音轨时写空串清掉）；
    /// 续播位置 &gt; 0 时带 <c>start</c>（mpv 文件级起始秒，写进 options/start）。
    /// </summary>
    public static Dictionary<string, string> BuildPerFileOptions(MpvMediaSource source, double startSeconds = 0)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source.HasSeparateAudio) o["audio-files"] = source.AudioUrl!;
        if (!double.IsNaN(startSeconds) && !double.IsInfinity(startSeconds) && startSeconds >= MinStartSeconds)
            o["start"] = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        return o;
    }

    /// <summary>
    /// <c>loadfile</c> 之前必须按序确认生效的属性列表（之后立即发 <c>loadfile</c>）。
    ///
    /// mpv 的 <c>pause</c> 属性跨 <c>stop</c> / <c>loadfile</c> 保留：长暂停重建、暂停中切清晰度或切视频时，
    /// 内核仍是 pause=yes，新文件会继承暂停态。因此最后一项固定写属性 <c>pause=no</c>，
    /// 并靠 <see cref="MpvPlayerEngine"/> 的异步回复链保证它先于 <c>loadfile</c> 生效。
    /// </summary>
    public static List<(string Name, string Value)> BuildLoadProperties(
        MpvMediaSource source, double startSeconds = 0, string? referrer = null,
        IReadOnlyDictionary<string, string>? extraOptions = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        var perFile = BuildPerFileOptions(source, startSeconds);
        var audioFiles = perFile.TryGetValue("audio-files", out var af) ? af : "";
        var startArg = perFile.TryGetValue("start", out var st) ? st : "none";
        var referrerArg = string.IsNullOrWhiteSpace(referrer) ? DefaultReferrer : referrer!;

        var list = new List<(string Name, string Value)>(8 + (extraOptions?.Count ?? 0))
        {
            ("options/audio-files", audioFiles),
            ("options/start", startArg),
            ("referrer", referrerArg),
        };
        if (extraOptions != null)
        {
            foreach (var kv in extraOptions)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                list.Add(("options/" + kv.Key, kv.Value ?? ""));
            }
        }
        // 注意这是直接写 mpv 属性(不是 options/pause)，确保当前实例立即解除暂停后再 loadfile。
        list.Add(("pause", "no"));
        return list;
    }
}
