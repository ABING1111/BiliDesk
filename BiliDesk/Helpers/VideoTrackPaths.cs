using System;
using System.IO;

namespace BiliDesk.Helpers;

public static class VideoTrackPaths
{
    private const string VideoSuffix = ".video.m4s";

    public static string? SplitAudioPath(string videoPath) =>
        videoPath.EndsWith(VideoSuffix, StringComparison.OrdinalIgnoreCase)
            ? videoPath[..^VideoSuffix.Length] + ".audio.m4s"
            : null;

    public static string? FindSiblingAudio(string videoPath)
    {
        // 纯音频文件(.m4a)本身就是音轨, 不能再把它当成同名伴随音轨挂到 input-slave 上。
        if (videoPath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)) return null;

        var split = SplitAudioPath(videoPath);
        if (File.Exists(split)) return split;

        var stem = videoPath[..(videoPath.Length - Path.GetExtension(videoPath).Length)];
        var audio = stem + ".audio.m4s";
        if (File.Exists(audio) && !File.Exists(stem + VideoSuffix)) return audio;
        var m4a = stem + ".m4a";
        return File.Exists(m4a) &&
               !string.Equals(m4a, videoPath, StringComparison.OrdinalIgnoreCase)
            ? m4a
            : null;
    }
}
