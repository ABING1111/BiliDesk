using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>下载文件的元数据(离线缓存页的封面/清晰度/时长都来自它)。</summary>
public sealed class DownloadedVideoEntry
{
    /// <summary>下载目录里的完整路径(主键; 同名文件重新下载会被新记录覆盖)。</summary>
    public string Path { get; set; } = "";

    public string Bvid { get; set; } = "";
    public string Title { get; set; } = "";

    /// <summary>封面地址(可能为空: 旧入口没带封面)。</summary>
    public string Cover { get; set; } = "";

    /// <summary>清晰度标签(如 "1080P HEVC")。</summary>
    public string QualityLabel { get; set; } = "";

    /// <summary>视频时长(毫秒; 0 = 不知道)。</summary>
    public long DurationMs { get; set; }

    /// <summary>落盘时间(Unix 秒), 供界面排序兜底。</summary>
    public long SavedAt { get; set; }

    // ---------------------------------------------------------------- 2026-12-13 增强字段
    // ★ 老记录缺这些字段 ⇒ 反序列化保持默认(空串/0), 离线页按"没有附属文件"处理。

    /// <summary>分 P/剧集序号(1 起; 0 = 旧记录没记)。</summary>
    public int EpisodeIndex { get; set; }

    /// <summary>分 P/剧集标题(可能为空)。</summary>
    public string PartTitle { get; set; } = "";

    /// <summary>视频 cid(离线播放重新取弹幕/字幕时用; 0 = 不知道)。</summary>
    public long Cid { get; set; }

    /// <summary>清晰度 qn。</summary>
    public int Qn { get; set; }

    /// <summary>视频编码短名(HEVC / AVC / AV1 / 单流)。</summary>
    public string CodecLabel { get; set; } = "";

    /// <summary>音质档位名(如 "192K" / "无损")。</summary>
    public string AudioLabel { get; set; } = "";

    /// <summary>随包弹幕 XML 的完整路径(空 = 没有)。</summary>
    public string DanmakuPath { get; set; } = "";

    /// <summary>随包字幕 SRT 的完整路径(可能多条)。</summary>
    public List<string> SubtitlePaths { get; set; } = new();

    /// <summary>随包封面图的完整路径(空 = 没有)。</summary>
    public string CoverPath { get; set; } = "";

    /// <summary>分轨任务的音轨文件路径(空 = 单文件/已合流)。</summary>
    public string AudioPath { get; set; } = "";
}

/// <summary>
/// 下载产物 → 元数据的本地索引(<c>%LocalAppData%\BiliDesk\downloads.json</c>)。
///
/// 为什么需要它: 下载目录里只有 mp4 文件本身, 没有任何"这是哪个视频"的信息。
/// 离线缓存页要显示封面 / 清晰度 / 时长, 只能在下完那一刻把接口里的这几项记下来。
///
/// 几条约定:
///   · **纯数据、不碰 UI**: 读写都在这里, 页面自己决定怎么显示;
///   · 写盘走 <see cref="AtomicFile"/>, 崩溃时最多丢最后一条, 不会留下半个 JSON;
///   · 任何读写失败都静默降级 —— 元数据只是"锦上添花", 绝不能影响下载或删除文件;
///   · 键用**完整路径**(大小写不敏感), 同一标题下不同清晰度是两个文件, 各记各的。
/// </summary>
public sealed class DownloadedVideoStore
{
    public static DownloadedVideoStore Instance { get; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "downloads.json");

    private readonly object _gate = new();
    private Dictionary<string, DownloadedVideoEntry>? _map;

    private static string Key(string path)
    {
        try { return System.IO.Path.GetFullPath(path).ToLowerInvariant(); }
        catch { return (path ?? "").ToLowerInvariant(); }
    }

    private Dictionary<string, DownloadedVideoEntry> Map
    {
        get
        {
            if (_map != null) return _map;
            _map = Load();
            return _map;
        }
    }

    /// <summary>下载成功后登记一条(覆盖同路径的旧记录)。失败只写诊断日志。</summary>
    /// <param name="audioPath">分轨任务的音轨文件路径(单文件/已合流传 null)</param>
    public void Record(string path, VideoDownloadRequest req, string? audioPath = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            lock (_gate)
            {
                var directory = Path.GetDirectoryName(path) ?? AppPaths.DownloadDir;
                var stem = Path.GetFileNameWithoutExtension(path);
                var subtitles = new List<string>();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory, stem + ".*.srt"))
                        if (DownloadSidecars.IsSubtitleFor(stem, file)) subtitles.Add(file);
                }
                catch
                {
                    // 附属文件扫描失败只是少几个路径, 不影响主记录
                }

                Map[Key(path)] = new DownloadedVideoEntry
                {
                    Path = path,
                    Bvid = req.Bvid ?? "",
                    Title = req.Title ?? "",
                    Cover = req.Cover ?? "",
                    QualityLabel = req.QualityLabel ?? "",
                    DurationMs = req.DurationMs,
                    SavedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    EpisodeIndex = req.EpisodeIndex,
                    PartTitle = req.PartTitle ?? "",
                    Cid = req.Cid,
                    Qn = req.Qn,
                    CodecLabel = req.CodecLabel ?? "",
                    AudioLabel = AudioPreference.ShortLabelOf(req.AudioTier),
                    DanmakuPath = File.Exists(Path.Combine(directory, stem + DownloadSidecars.DanmakuSuffix))
                        ? Path.Combine(directory, stem + DownloadSidecars.DanmakuSuffix)
                        : "",
                    SubtitlePaths = subtitles,
                    CoverPath = FindCoverPath(directory, stem),
                    AudioPath = !string.IsNullOrEmpty(audioPath) && File.Exists(audioPath)
                        ? audioPath
                        : req.Output == DownloadOutput.Separate
                            ? Path.Combine(directory, stem + ".audio.m4s")
                            : ""
                };
            }
            // ★ 落盘放后台: 这个方法在下载完成的 UI 续体上调用, 而 PruneLocked 要对每条记录
            //   做一次 File.Exists —— 下载多了就是几百次系统调用, 卡在 UI 线程上会顿一下。
            _ = Task.Run(FlushSafe);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>找随包封面(下载器写的是 &lt;stem&gt;.jpg/png/webp)。</summary>
    private static string FindCoverPath(string directory, string stem)
    {
        foreach (var ext in new[] { ".jpg", ".png", ".webp" })
        {
            var candidate = Path.Combine(directory, stem + ext);
            try { if (File.Exists(candidate)) return candidate; } catch { /* 查询失败按没有处理 */ }
        }
        return "";
    }

    /// <summary>
    /// 按路径取元数据; 没有返回 null。
    ///
    /// ★ 先按完整路径查, 再按**文件名**兜底: 用户可能把下载目录整体搬走
    ///   (设置里改下载位置不会搬文件, 但用户自己会), 这时路径变了、文件名没变,
    ///   仍然能把封面接上。
    /// </summary>
    public DownloadedVideoEntry? TryGet(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            lock (_gate)
            {
                if (Map.TryGetValue(Key(path), out var hit)) return hit;

                var name = System.IO.Path.GetFileName(path);
                if (name.Length == 0) return null;
                foreach (var e in Map.Values)
                {
                    if (string.Equals(System.IO.Path.GetFileName(e.Path), name,
                            StringComparison.OrdinalIgnoreCase))
                        return e;
                }
            }
        }
        catch
        {
            // 读失败 = 没有元数据, 界面显示占位图即可
        }
        return null;
    }

    /// <summary>删除下载文件时同步清掉记录(按完整路径 + 文件名兜底, 与 <see cref="TryGet"/> 同口径)。</summary>
    public void Remove(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            bool changed;
            lock (_gate)
            {
                changed = Map.Remove(Key(path));
                var name = System.IO.Path.GetFileName(path);
                if (name.Length > 0)
                {
                    var stale = Map.Values
                        .Where(e => string.Equals(System.IO.Path.GetFileName(e.Path), name,
                            StringComparison.OrdinalIgnoreCase))
                        .Select(e => Key(e.Path))
                        .ToList();
                    foreach (var k in stale) changed |= Map.Remove(k);
                }
            }
            // 与 Record 一样: 清理/写盘放到后台, 不占删除操作的那一帧
            if (changed) _ = Task.Run(FlushSafe);
        }
        catch
        {
            // 清不掉记录只是让 downloads.json 多一条, 不影响文件本身
        }
    }

    /// <summary>
    /// 删除视频时一并清理随包附属文件(弹幕/字幕/封面)与分轨音轨。
    /// 只删本应用写出的固定后缀, 不碰用户的其它文件。
    /// </summary>
    public void DeleteSidecars(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var entry = TryGet(path);
            DownloadSidecars.DeleteFor(path);

            // 分轨任务的音轨文件与视频同名但后缀不同, 上面按 stem 扫描不会命中
            var audio = !string.IsNullOrEmpty(entry?.AudioPath)
                ? entry!.AudioPath
                : Path.Combine(
                    Path.GetDirectoryName(path) ?? AppPaths.DownloadDir,
                    Path.GetFileNameWithoutExtension(path) + ".audio.m4s");
            try { if (File.Exists(audio)) File.Delete(audio); } catch { /* 单个删不掉不影响其它 */ }
        }
        catch
        {
            // 清理失败只是留下几个附属文件
        }
    }

    /// <summary>后台写盘入口: 自己持锁, 异常只记日志。</summary>
    private void FlushSafe()
    {
        try
        {
            lock (_gate) FlushLocked();
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    private void FlushLocked()
    {
        if (string.IsNullOrEmpty(AppPaths.DataDir)) return;
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            PruneLocked();
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Map));
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>清掉"文件已经不在"的记录, 避免 JSON 无限增长。</summary>
    private void PruneLocked()
    {
        var gone = new List<string>();
        foreach (var kv in Map)
        {
            try
            {
                if (!File.Exists(kv.Value.Path)) gone.Add(kv.Key);
            }
            catch
            {
                gone.Add(kv.Key);
            }
        }
        foreach (var k in gone) Map.Remove(k);
    }

    private Dictionary<string, DownloadedVideoEntry> Load()
    {
        try
        {
            if (string.IsNullOrEmpty(AppPaths.DataDir) || !File.Exists(FilePath))
                return new Dictionary<string, DownloadedVideoEntry>();

            var map = JsonSerializer.Deserialize<Dictionary<string, DownloadedVideoEntry>>(
                File.ReadAllText(FilePath));
            if (map == null) return new Dictionary<string, DownloadedVideoEntry>();

            // 反序列化可能带进 null 值/空路径(手改过文件), 统一过滤掉
            return map
                .Where(kv => kv.Value != null && !string.IsNullOrWhiteSpace(kv.Value.Path))
                .ToDictionary(kv => kv.Key, kv => kv.Value!);
        }
        catch
        {
            // 文件损坏 = 当没有记录, 不打扰用户
            return new Dictionary<string, DownloadedVideoEntry>();
        }
    }
}
