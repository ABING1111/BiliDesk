using System;
using System.Collections.Generic;

namespace BiliDesk.Services.Playback;

/// <summary>媒体源形态（不拿裸 URL 表示一切）。</summary>
public enum MpvMediaKind
{
    /// <summary>点播 DASH：分离的视频流 + 音轨（B 站 dash.video / dash.audio 或 flac / dolby）。</summary>
    VodDash,

    /// <summary>单流（已合流的单个 MP4/FLV，或只有视频轨的流）。</summary>
    Progressive,

    /// <summary>直播流（FLV/HLS，EOF 不等于播完）。</summary>
    Live,

    /// <summary>本地文件（短视频合流缓存、离线缓存等）。</summary>
    LocalFile,
}

/// <summary>
/// 交给 <see cref="MpvPlayerEngine.Load(MpvMediaSource, double)"/> 的媒体源描述。
///
/// DASH 双流必须用 <see cref="VodDash"/>：引擎会把它翻译成 mpv 的 per-file 选项
/// <c>audio-files</c>（独立音轨文件）；裸给一个视频 URL 不带音轨是静音的。
/// 直播单独一类（<see cref="Live"/>），上层据此决定 EOF 时走重连而不是"播完"。
/// </summary>
public sealed class MpvMediaSource
{
    private MpvMediaSource(MpvMediaKind kind, string videoUrl, string? audioUrl, long roomId)
    {
        Kind = kind;
        VideoUrl = videoUrl;
        AudioUrl = audioUrl;
        RoomId = roomId;
    }

    public MpvMediaKind Kind { get; }

    /// <summary>主媒体地址（视频流 / 单流 URL / 本地文件路径）。</summary>
    public string VideoUrl { get; }

    /// <summary>只有 DASH 双流才有：独立音轨地址。</summary>
    public string? AudioUrl { get; }

    /// <summary>仅直播：房间号（0 = 未知）。</summary>
    public long RoomId { get; }

    public bool IsLive => Kind == MpvMediaKind.Live;

    public bool HasSeparateAudio => !string.IsNullOrWhiteSpace(AudioUrl);

    public static MpvMediaSource VodDash(string videoUrl, string? audioUrl)
    {
        RequireNonEmpty(videoUrl, nameof(videoUrl));
        if (string.IsNullOrWhiteSpace(audioUrl))
            throw new ArgumentException("VodDash 需要独立的音轨地址；没有音轨请用 Progressive。", nameof(audioUrl));
        return new MpvMediaSource(MpvMediaKind.VodDash, videoUrl, audioUrl, 0);
    }

    public static MpvMediaSource Progressive(string url)
    {
        RequireNonEmpty(url, nameof(url));
        return new MpvMediaSource(MpvMediaKind.Progressive, url, null, 0);
    }

    public static MpvMediaSource Live(string flvUrl, long roomId = 0)
    {
        RequireNonEmpty(flvUrl, nameof(flvUrl));
        return new MpvMediaSource(MpvMediaKind.Live, flvUrl, null, roomId);
    }

    /// <summary>本地文件；<paramref name="audioPath"/> 非空时表示视频/音频分轨（离线缓存的分轨文件）。</summary>
    public static MpvMediaSource LocalFile(string path, string? audioPath = null)
    {
        RequireNonEmpty(path, nameof(path));
        return new MpvMediaSource(MpvMediaKind.LocalFile, path,
            string.IsNullOrWhiteSpace(audioPath) ? null : audioPath, 0);
    }

    private static void RequireNonEmpty(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("媒体地址不能为空。", paramName);
    }
}

/// <summary>mpv 的 end-file reason（client.h: mpv_end_file_reason）。</summary>
public static class MpvEndReason
{
    public const int Eof = 0;
    public const int Stop = 2;
    public const int Quit = 3;
    public const int Error = 4;
    public const int Redirect = 5;

    public static string Describe(int reason) => reason switch
    {
        Eof => "eof",
        Stop => "stop",
        Quit => "quit",
        Error => "error",
        Redirect => "redirect",
        _ => "unknown",
    };
}

/// <summary>mpv track-list 里的一条轨道（<see cref="MpvPlayerEngine.GetTracks"/>）。</summary>
public sealed record MpvTrackInfo(int Id, string Type, string? Title, string? Lang, bool Selected);

/// <summary>一次文件结束（含错误码）的事件载荷。</summary>
public sealed record MpvEndFileInfo(int Reason, int Error, string ReasonText, string? ErrorText)
{
    public bool IsEof => Reason == MpvEndReason.Eof;
    public bool IsError => Reason == MpvEndReason.Error;
    public bool IsStop => Reason == MpvEndReason.Stop;
}

/// <summary>mpv 播放状态的只读快照（由观察到的属性拼出，供 UI 与诊断读取）。</summary>
public sealed record MpvPlaybackSnapshot
{
    public double TimePos { get; init; } = double.NaN;
    public double Duration { get; init; } = double.NaN;
    public bool Paused { get; init; }
    public bool PausedForCache { get; init; }
    public bool EofReached { get; init; }
    public bool CoreIdle { get; init; } = true;
    public double Speed { get; init; } = 1;
    public double Volume { get; init; } = 100;
    public bool Mute { get; init; }
    public long EstimatedFrameNumber { get; init; } = -1;
    public long TrackCount { get; init; } = -1;
    /// <summary>真实音轨 ID 列表（不含 Disable 哨兵；由事件线程缓存，UI 读取零原生开销）。</summary>
    public IReadOnlyList<int> AudioTrackIds { get; init; } = Array.Empty<int>();
    public double ContainerFps { get; init; } = double.NaN;
    public double EstimatedVfFps { get; init; } = double.NaN;
    public double DisplayFps { get; init; } = double.NaN;
    public string? CurrentAo { get; init; }
    public string? AudioTrackId { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public string? HwdecCurrent { get; init; }
    public string? CurrentVo { get; init; }
    public bool FileLoaded { get; init; }
    public bool FileEnded { get; init; }
    /// <summary>仅当 FileEnded：mpv_end_file_reason；-1 = 尚未结束。</summary>
    public int EndReason { get; init; } = -1;
    public int EndError { get; init; }
    public string? EndReasonText { get; init; }
    public string? ErrorText { get; init; }
}
