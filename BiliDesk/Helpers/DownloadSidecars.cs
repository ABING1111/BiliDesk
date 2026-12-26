using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// 下载完成后的**附属文件**写入(弹幕 XML / 字幕 SRT / 封面图)。
///
/// 设计取舍:
///   · 全部是**增强项** —— 任一失败只记诊断日志与警告, 绝不影响已经落定的音视频;
///   · 与视频同名同目录, 离线播放据此直接找到它们(不需要再读 downloads.json);
///   · 文件名后缀固定: <c>.danmaku.xml</c> / <c>.<语言>.srt</c> / <c>.jpg</c>,
///     这样"删除视频时一并删附属文件"只需要按前缀匹配。
/// </summary>
public static class DownloadSidecars
{
    /// <summary>弹幕文件后缀。</summary>
    public const string DanmakuSuffix = ".danmaku.xml";

    /// <summary>字幕文件后缀(前面还要拼语言代码)。</summary>
    public const string SubtitleSuffix = ".srt";

    /// <summary>单条任务最多保存的字幕轨数(超出只保留前几条, 防止几十条机翻把目录塞满)。</summary>
    public const int MaxSubtitleTracks = 8;

    /// <summary>一条任务写出的附属文件路径集合。</summary>
    public sealed class Output
    {
        public string? DanmakuPath { get; set; }
        public List<string> SubtitlePaths { get; } = new();
        public string? CoverPath { get; set; }
        public List<string> Warnings { get; } = new();
    }

    /// <summary>
    /// 为已落定的视频写附属文件。
    /// </summary>
    /// <param name="stem">与视频同目录同名的基名(不含扩展名)</param>
    /// <param name="directory">视频所在目录</param>
    public static async Task<Output> WriteAsync(
        string directory,
        string stem,
        string bvid,
        long cid,
        long durationMs,
        string coverUrl,
        bool saveDanmaku,
        bool saveSubtitles,
        bool saveCover = true)
    {
        var output = new Output();
        var basePath = Path.Combine(directory, stem);

        if (saveDanmaku && cid > 0)
        {
            try
            {
                var durationSec = durationMs > 0 ? (int)(durationMs / 1000) : 0;
                var max = DanmakuQuota.MaxForDuration(durationSec);
                var list = await Svc.Api.GetDanmakuAsync(cid, durationSec, max);
                if (list.Count > 0)
                {
                    var path = basePath + DanmakuSuffix;
                    AtomicFile.WriteAllText(path, DanmakuXml.Write(list));
                    output.DanmakuPath = path;
                }
            }
            catch (Exception ex)
            {
                output.Warnings.Add("弹幕保存失败: " + ex.Message);
                App.ReportError(new InvalidOperationException(
                    $"下载弹幕保存失败 bvid={bvid} cid={cid}: {ex.Message}"));
            }
        }

        if (saveSubtitles && !string.IsNullOrEmpty(bvid) && cid > 0)
        {
            try
            {
                var (ok, _, tracks, _, _) = await Svc.Api.GetPlayerInfoAsync(bvid, cid);
                if (ok && tracks.Count > 0)
                {
                    if (tracks.Count > MaxSubtitleTracks)
                        output.Warnings.Add($"字幕轨道超过 {MaxSubtitleTracks} 条，仅保存前 {MaxSubtitleTracks} 条");

                    foreach (var track in tracks)
                    {
                        if (output.SubtitlePaths.Count >= MaxSubtitleTracks) break;
                        try
                        {
                            var (cuesOk, _, cues) = await Svc.Api.GetSubtitleCuesAsync(track.Url);
                            if (!cuesOk || cues.Count == 0) continue;
                            var srt = SubtitleExport.ToSrt(cues);
                            if (srt.Length == 0) continue;

                            var lan = SanitizeLan(track.Lan);
                            var path = $"{basePath}.{lan}{SubtitleSuffix}";
                            AtomicFile.WriteAllText(path, srt);
                            output.SubtitlePaths.Add(path);
                        }
                        catch (Exception ex)
                        {
                            output.Warnings.Add($"字幕「{track.DisplayName}」保存失败: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                output.Warnings.Add("字幕保存失败: " + ex.Message);
                App.ReportError(new InvalidOperationException(
                    $"下载字幕保存失败 bvid={bvid} cid={cid}: {ex.Message}"));
            }
        }

        if (saveCover && !string.IsNullOrWhiteSpace(coverUrl))
        {
            try
            {
                var path = await ImageDownloader.SaveToDirectoryAsync(
                    coverUrl, directory, stem, unique: false);
                output.CoverPath = path;
            }
            catch (Exception ex)
            {
                output.Warnings.Add("封面保存失败: " + ex.Message);
            }
        }

        return output;
    }

    /// <summary>
    /// 语言代码转成安全的文件名片段(<c>zh-Hans</c> → <c>zh-Hans</c>, 空 → <c>sub</c>)。
    /// 只保留字母/数字/短横线, 其余换下划线 —— 语言代码来自服务端, 不能直接当路径用。
    /// </summary>
    public static string SanitizeLan(string? lan)
    {
        if (string.IsNullOrWhiteSpace(lan)) return "sub";
        var chars = new char[lan.Length];
        var length = 0;
        foreach (var ch in lan)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-') chars[length++] = ch;
            else if (length > 0 && chars[length - 1] != '_') chars[length++] = '_';
        }
        var result = new string(chars, 0, length).Trim('_');
        return result.Length == 0 ? "sub" : result;
    }

    public static bool IsSubtitleFor(string stem, string file)
    {
        var name = Path.GetFileName(file);
        if (name.Length <= stem.Length + 1 + SubtitleSuffix.Length ||
            !name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(SubtitleSuffix, StringComparison.OrdinalIgnoreCase)) return false;

        var lan = name[(stem.Length + 1)..^SubtitleSuffix.Length];
        return lan == SanitizeLan(lan);
    }

    /// <summary>
    /// 删除与视频同前缀的附属文件(弹幕/字幕/封面)。
    /// 只删本应用写出的固定后缀, 不碰用户的其它文件。
    /// </summary>
    public static void DeleteFor(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return;
        try
        {
            var directory = Path.GetDirectoryName(videoPath);
            var stem = Path.GetFileNameWithoutExtension(videoPath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(stem)) return;

            foreach (var file in Directory.EnumerateFiles(directory, stem + "*"))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(stem + DanmakuSuffix, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(stem + ".jpg", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(stem + ".png", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(stem + ".webp", StringComparison.OrdinalIgnoreCase) ||
                    IsSubtitleFor(stem, name))
                {
                    try { File.Delete(file); } catch { /* 单个删不掉不影响其它 */ }
                }
            }
        }
        catch
        {
            // 清理失败只是留下几个小文件
        }
    }
}
