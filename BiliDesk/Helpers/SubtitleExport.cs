using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>把播放器已加载的字幕轨序列化为 SRT 或纯文本。</summary>
public static class SubtitleExport
{
    private const string NewLine = "\r\n";

    public static string ToSrt(IEnumerable<SubtitleCue> cues)
    {
        var output = new StringBuilder();
        var number = 0;
        foreach (var cue in cues)
        {
            var from = Math.Max(0, cue.FromMs);
            if (cue.ToMs <= from || string.IsNullOrWhiteSpace(cue.Content)) continue;

            output.Append((++number).ToString(CultureInfo.InvariantCulture)).Append(NewLine);
            output.Append(Timestamp(from)).Append(" --> ").Append(Timestamp(cue.ToMs)).Append(NewLine);
            // ★ 空行是 SRT 的块分隔符; 保留字幕内的换行, 但不让空行提前截断这一条。
            foreach (var line in cue.Content.ReplaceLineEndings("\n").Split('\n'))
                if (!string.IsNullOrWhiteSpace(line)) output.Append(line).Append(NewLine);
            output.Append(NewLine);
        }
        return output.ToString();
    }

    public static string ToText(IEnumerable<SubtitleCue> cues)
    {
        var output = new StringBuilder();
        foreach (var cue in cues)
            if (!string.IsNullOrWhiteSpace(cue.Content))
                output.Append(cue.Content.ReplaceLineEndings(NewLine)).Append(NewLine);
        return output.ToString();
    }

    private static string Timestamp(long ms)
    {
        // 用总小时数: 长视频跨过 24 小时后也不能回到 00。
        return FormattableString.Invariant(
            $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1_000 % 60:00},{ms % 1_000:000}");
    }
}
