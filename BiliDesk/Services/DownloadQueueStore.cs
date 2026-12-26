using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>下载任务状态(落盘值, 与界面文案分离)。</summary>
public enum DownloadTaskState
{
    Queued = 0,
    Downloading = 1,
    Paused = 2,
    Failed = 3,
    Completed = 4,
}

/// <summary>
/// 一条下载任务的可恢复记录。
///
/// 只记内容身份与断点, 不记签名 URL / Cookie: CDN 直链带时效签名,
/// 重启后必须重新请求播放地址; 断点只靠字节数 + ETag + 目标路径。
/// </summary>
public sealed class DownloadTaskRecord
{
    public string Id { get; set; } = "";
    public string Bvid { get; set; } = "";
    public long Cid { get; set; }
    public string Title { get; set; } = "";
    public string PartTitle { get; set; } = "";
    public int EpisodeIndex { get; set; } = 1;

    public int Qn { get; set; }
    public string CodecLabel { get; set; } = "";
    public string QualityLabel { get; set; } = "";
    public AudioTier AudioTier { get; set; } = AudioTier.Auto;
    public DownloadOutput Output { get; set; } = DownloadOutput.MuxedMp4;
    public bool SaveDanmaku { get; set; } = true;
    public bool SaveSubtitles { get; set; } = true;
    public bool SaveCover { get; set; } = true;
    public string Cover { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public long Pubdate { get; set; }
    public long DurationMs { get; set; }

    public DownloadTaskState State { get; set; } = DownloadTaskState.Queued;

    /// <summary>已完成传输的字节数(两路合计, 用于断点续传与界面展示)。</summary>
    public long Bytes { get; set; }

    /// <summary>音频轨已完成的字节数(视频轨的断点是 <see cref="Bytes"/> 减去它)。</summary>
    public long AudioBytes { get; set; }

    /// <summary>视频流的强 ETag(没有就不续传, 从头重下)。</summary>
    public string VideoETag { get; set; } = "";

    /// <summary>音频流的强 ETag。</summary>
    public string AudioETag { get; set; } = "";

    /// <summary>最终目标文件路径(分轨时为视频轨路径, 音频为同名 .audio.m4s)。</summary>
    public string TargetPath { get; set; } = "";

    public long CreatedAt { get; set; }
    public string Error { get; set; } = "";

    public DownloadTaskRecord Clone() => (DownloadTaskRecord)MemberwiseClone();
}

/// <summary>
/// 下载队列索引(<c>%LocalAppData%\BiliDesk\download-queue.json</c>)。
///
/// 为什么需要它: 下载是长任务, 应用退出/断电后必须能告诉用户"这几条下到一半"。
/// 只在内存里的 <see cref="DownloadProgressService"/> 重启即丢, 断点文件也会因为
/// 随机命名而无法对上。
///
/// 几条约定:
///   · 纯数据, 不碰 UI; 写盘走 <see cref="AtomicFile"/>;
///   · 任何读写失败都静默降级(下载本身不能因为索引写不进去而失败);
///   · 进程启动时把"下载中"降级为"暂停"(见 <see cref="ResetInterrupted"/>) ——
///     不让应用一启动就自己占网络。
/// </summary>
public sealed class DownloadQueueStore
{
    public static DownloadQueueStore Instance { get; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "download-queue.json");

    private readonly object _gate = new();
    private Dictionary<string, DownloadTaskRecord>? _map;

    private Dictionary<string, DownloadTaskRecord> Map => _map ??= Load();

    /// <summary>全部任务(按创建时间从新到旧)。</summary>
    public IReadOnlyList<DownloadTaskRecord> Snapshot()
    {
        try
        {
            lock (_gate)
                return Map.Values.OrderByDescending(r => r.CreatedAt).Select(r => r.Clone()).ToList();
        }
        catch
        {
            return Array.Empty<DownloadTaskRecord>();
        }
    }

    public DownloadTaskRecord? TryGet(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        try
        {
            lock (_gate) return Map.TryGetValue(id, out var record) ? record.Clone() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>新增或覆盖一条记录并落盘(落盘在后台, 不阻塞下载线程)。</summary>
    public void Upsert(DownloadTaskRecord record)
    {
        if (record == null || string.IsNullOrEmpty(record.Id)) return;
        try
        {
            lock (_gate)
            {
                if (record.CreatedAt <= 0) record.CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Map[record.Id] = record.Clone();
            }
            _ = System.Threading.Tasks.Task.Run(FlushSafe);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>局部更新(在锁内改副本, 避免调用方持有内部引用)。</summary>
    public void Update(string id, Action<DownloadTaskRecord> mutate)
    {
        if (string.IsNullOrEmpty(id) || mutate == null) return;
        try
        {
            lock (_gate)
            {
                if (!Map.TryGetValue(id, out var record)) return;
                mutate(record);
            }
            _ = System.Threading.Tasks.Task.Run(FlushSafe);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    public void Remove(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        try
        {
            bool changed;
            lock (_gate) changed = Map.Remove(id);
            if (changed) _ = System.Threading.Tasks.Task.Run(FlushSafe);
        }
        catch
        {
            // 删不掉只是 JSON 多一条, 不影响文件本身
        }
    }

    /// <summary>
    /// 进程启动时调用: 把上次残留的"下载中"改成"暂停", 等用户显式继续。
    /// 同时清掉指向已不存在文件的完成项。
    /// </summary>
    public void ResetInterrupted()
    {
        try
        {
            var changed = false;
            lock (_gate)
            {
                var stale = new List<string>();
                foreach (var record in Map.Values)
                {
                    if (record.State == DownloadTaskState.Downloading)
                    {
                        record.State = DownloadTaskState.Paused;
                        changed = true;
                    }
                    if (record.State == DownloadTaskState.Completed &&
                        !string.IsNullOrEmpty(record.TargetPath) &&
                        !File.Exists(record.TargetPath))
                    {
                        stale.Add(record.Id);
                    }
                }
                foreach (var id in stale)
                {
                    Map.Remove(id);
                    changed = true;
                }
            }
            if (changed) FlushSafe();
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>生成稳定的任务 id: 同一内容 + 同一轨道 + 同一格式 = 同一条任务。</summary>
    public static string BuildId(VideoDownloadRequest request)
    {
        if (!string.IsNullOrEmpty(request.TaskId)) return request.TaskId;
        var raw = string.Join("|",
            request.Bvid, request.Cid, request.Qn, request.CodecLabel,
            (int)request.AudioTier, (int)request.Output);
        return Hashing.ShortHash(raw);
    }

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
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Map));
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    private static Dictionary<string, DownloadTaskRecord> Load()
    {
        try
        {
            if (string.IsNullOrEmpty(AppPaths.DataDir) || !File.Exists(FilePath))
                return new Dictionary<string, DownloadTaskRecord>();

            var map = JsonSerializer.Deserialize<Dictionary<string, DownloadTaskRecord>>(
                File.ReadAllText(FilePath));
            if (map == null) return new Dictionary<string, DownloadTaskRecord>();
            return map
                .Where(kv => kv.Value != null && !string.IsNullOrEmpty(kv.Value.Id))
                .ToDictionary(kv => kv.Key, kv => kv.Value!);
        }
        catch
        {
            // 文件损坏 = 当没有记录; 下载文件本身仍然可用
            return new Dictionary<string, DownloadTaskRecord>();
        }
    }
}
