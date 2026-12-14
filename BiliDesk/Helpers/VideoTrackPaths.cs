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
        var split = SplitAudioPath(videoPath);
        if (File.Exists(split)) return split;

        var stem = videoPath[..(videoPath.Length - Path.GetExtension(videoPath).Length)];
        var audio = stem + ".audio.m4s";
        if (File.Exists(audio) && !File.Exists(stem + VideoSuffix)) return audio;
        var m4a = stem + ".m4a";
        return File.Exists(m4a) ? m4a : null;
    }
}
