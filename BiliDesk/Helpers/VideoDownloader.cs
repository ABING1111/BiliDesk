using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// 视频下载器: 把用户选中的轨道存成用户「下载」文件夹里的成品文件。
///
/// 关键取舍:
///   1. **两条下载路径**:
///      · DASH 双流(默认) —— 视频/音频各下一路, 再按用户选择合流成 MP4 或保留分轨;
///      · durl 单流(回退) —— 音视频已封装在一起, 下载完即可播放, 但上限 720P。
///   2. **必须先请求播放地址再下**: B 站的 CDN 直链带时效签名, 不能提前存起来复用。
///   3. **下载到 .part 再改名**: 中途失败时不会留下一个"看起来正常但其实是半截"的文件。
///   4. 直链同样有 Referer 校验, 必须带上, 否则会拿到 403。
///   5. **候选地址逐个重试**: 单条 CDN 偶发 403/超时不该让整个任务失败。
///   6. **断点续传**: .part 与任务索引里的字节数/ETag 对上时才续写(见 <see cref="ResumableTransfer"/>)。
/// </summary>
public static class VideoDownloader
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true
    })
    {
        // 整段视频可能几百兆, 不能用短超时; 这里只约束"连接建立"阶段
        Timeout = Timeout.InfiniteTimeSpan
    };

    static VideoDownloader()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(HttpDefaults.UserAgent);
    }

    /// <summary>
    /// 按用户在下载选择窗里的选择下载视频。返回最终文件路径, 失败返回 null。
    /// 下载进度交给 <see cref="DownloadProgressService"/> 合并显示(见 issue #38),
    /// 完成/失败仍用 Toast 提示。
    /// </summary>
    public static async Task<string?> DownloadAsync(VideoDownloadRequest req)
    {
        if (req == null || string.IsNullOrEmpty(req.Bvid))
        {
            Svc.Toast.Show("缺少视频信息, 无法下载");
            return null;
        }

        var isAudioOnly = req.Output == DownloadOutput.AudioOnly;
        // 多选时只有"当前这一集"带地址, 其它集在下载前按同一 qn/编码/音质重新解析。
        // CDN 直链有时效, 下载前现取也能避免排队久了地址过期。
        // 仅音频模式只需要音轨地址; UseMuxed 单流不含独立音轨地址, 也交给 Resolve 再确认一次。
        var urlsMissing = isAudioOnly
            ? req.AudioUrls.Count == 0
            : req.VideoUrls.Count == 0 || req.AudioUrls.Count == 0;
        if (req.NeedsResolve || (!req.UseMuxed && urlsMissing) || (isAudioOnly && req.UseMuxed))
        {
            var resolved = await ResolveRequestAsync(req);
            if (resolved == null) return null;
            req = resolved;
        }

        var name = BuildDisplayName(req);
        var taskId = DownloadQueueStore.BuildId(req);
        var existingRecord = DownloadQueueStore.Instance.TryGet(taskId);

        // 文件名带清晰度与分 P: 同一视频下多个清晰度/多个分 P 必须落到不同文件, 否则互相覆盖
        // 续传时复用记录里的目标路径: 否则重试/重启后 UniquePath 会多出一个 (1),
        // 断点文件与正式文件对不上, 等于每次重下。
        var path = !string.IsNullOrEmpty(existingRecord?.TargetPath) &&
                   !File.Exists(existingRecord!.TargetPath)
            ? existingRecord.TargetPath
            : BuildTargetPath(name, req.QualityLabel, isAudioOnly ? ".m4a" : ".mp4");
        // 临时名带唯一后缀: 同一个视频同时下多档时, .part 也会撞名。
        // 断点续传要求临时名稳定, 所以用任务 id 而不是每次随机 ——
        // 同一条任务重试/重启后仍能找到上次的 .part。
        var part = PartialPath(path, taskId);

        var record = existingRecord ?? new DownloadTaskRecord
        {
            Id = taskId,
            Bvid = req.Bvid,
            Cid = req.Cid,
            Title = req.Title,
            PartTitle = req.PartTitle,
            EpisodeIndex = req.EpisodeIndex,
            Qn = req.Qn,
            CodecLabel = req.CodecLabel,
            QualityLabel = isAudioOnly ? "" : req.QualityLabel,
            AudioTier = req.AudioTier,
            Output = req.Output,
            SaveDanmaku = req.SaveDanmaku,
            SaveSubtitles = req.SaveSubtitles,
            SaveCover = req.SaveCover,
            Cover = req.Cover,
            OwnerName = req.OwnerName,
            Pubdate = req.Pubdate,
            DurationMs = req.DurationMs,
            TargetPath = path,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        record.State = DownloadTaskState.Downloading;
        record.TargetPath = path;
        DownloadQueueStore.Instance.Upsert(record);

        // 进度不再走全局 Toast —— 多个任务同时下载时同一块 Toast 会被互相覆盖,
        // 而且每次 Show 都重播淡入(每 1% 闪一下)。这里登记到 DownloadProgressService,
        // 由右上角独立进度条合并显示。using 保证成功/失败/取消都会注销任务。
        using var job = Svc.DownloadProgress.Begin(
            name, req.Cover, req.Bvid, req.QualityLabel, canPause: true);
        var ct = job.Token;

        // 走了 durl 兜底就是"其实没拿到所选清晰度", 文件名要如实反映
        var usedFallback = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            job.SetPhase(DownloadPhase.Downloading);

            if (isAudioOnly)
            {
                return await DownloadAudioOnlyCoreAsync(req, path, part, record, job, ct);
            }

            if (req.UseMuxed || req.Output == DownloadOutput.Separate && req.VideoUrls.Count == 0)
            {
                // ---- 路径 A: durl 单流(音视频已合并, 上限 720P) ----
                var urls = req.MuxedUrls.Count > 0 ? req.MuxedUrls : req.VideoUrls;
                var result = await ResumableTransfer.DownloadAsync(
                    Http, urls, part, RefererOf(req.Bvid),
                    new ResumableTransfer.Checkpoint
                    {
                        Bytes = record.Bytes,
                        ETag = string.IsNullOrEmpty(record.VideoETag) ? null : record.VideoETag
                    },
                    (done, total) => job.Report(done, total),
                    0, req.EstimatedBytes, ct);
                if (result.Cancelled) throw new OperationCanceledException(ct);
                if (!result.Ok)
                {
                    Svc.Toast.Show("下载失败: " + (result.Error ?? "所有线路都不可用"));
                    MarkFailed(record, result.Error);
                    return null;
                }
                record.Bytes = result.Bytes;
                record.VideoETag = result.ETag ?? "";
            }
            else
            {
                // ---- 路径 B: DASH 双流 → 本地合流 / 分轨 ----
                if (req.VideoUrls.Count == 0 || req.AudioUrls.Count == 0)
                {
                    Svc.Toast.Show("缺少可用的音视频地址, 无法下载");
                    MarkFailed(record, "缺少可用的音视频地址");
                    return null;
                }

                var dir = Path.GetDirectoryName(part) ?? AppPaths.DownloadDir;
                // stem 取自带唯一后缀的 part 名 ⇒ vPart/aPart 也不会和别的任务撞名
                var stem = Path.GetFileName(part);
                var vPart = Path.Combine(dir, stem + ".v.part");
                var aPart = Path.Combine(dir, stem + ".a.part");

                // 暂停/失败时不能删这两条断点, 否则「继续」等于重下。
                // 只有成功合流/分轨落定后才清理; 取消与失败都保留(索引记 paused/failed)。
                var merged = false;
                try
                {
                    // 串行下载两路(不并行): 进度条只有一个百分比, 并行时两个任务各报各的
                    // 会让数字来回跳 —— 那正是 issue #38 里被修掉的现象。
                    var vCheckpoint = new ResumableTransfer.Checkpoint
                    {
                        // 视频是第一路: 记录里的字节数减去音频已下部分, 才是视频的断点
                        Bytes = Math.Max(0, record.Bytes - record.AudioBytes),
                        ETag = string.IsNullOrEmpty(record.VideoETag) ? null : record.VideoETag
                    };
                    var vResult = await ResumableTransfer.DownloadAsync(
                        Http, req.VideoUrls, vPart, RefererOf(req.Bvid), vCheckpoint,
                        (done, total) => job.Report(done, total),
                        0, req.EstimatedBytes, ct,
                        etag => PersistCheckpoint(record, video: true, etag));
                    if (vResult.Cancelled)
                    {
                        // 暂停/取消: 把已写字节与 ETag 落盘, 下次从这里续
                        record.Bytes = record.AudioBytes + vResult.Bytes;
                        PersistCheckpoint(record, video: true, vResult.ETag);
                        throw new OperationCanceledException(ct);
                    }
                    if (!vResult.Ok)
                    {
                        Svc.Toast.Show("下载失败: " + (vResult.Error ?? "视频流不可用"));
                        MarkFailed(record, vResult.Error);
                        return null;
                    }
                    record.Bytes = record.AudioBytes + vResult.Bytes;
                    record.VideoETag = vResult.ETag ?? record.VideoETag;
                    DownloadQueueStore.Instance.Upsert(record);

                    ct.ThrowIfCancellationRequested();

                    // 音频接在视频后面报进度, 总长仍是估算的总字节。
                    var aTotal = req.EstimatedBytes;
                    var aOffset = req.EstimatedVideoBytes > 0
                        ? req.EstimatedVideoBytes
                        : new FileInfo(vPart).Length;
                    // 音频断点单独记(record.AudioBytes): 视频下完后 record.Bytes 已经含视频,
                    // 拿它当音频起点会把已完成的音频字节算两遍。
                    var aCheckpoint = new ResumableTransfer.Checkpoint
                    {
                        Bytes = record.AudioBytes,
                        ETag = string.IsNullOrEmpty(record.AudioETag) ? null : record.AudioETag
                    };
                    var aResult = await ResumableTransfer.DownloadAsync(
                        Http, req.AudioUrls, aPart, RefererOf(req.Bvid), aCheckpoint,
                        (done, total) => job.Report(aOffset + done, total > 0 ? total : aOffset + done),
                        aOffset, aTotal, ct,
                        etag => PersistCheckpoint(record, video: false, etag));
                    if (aResult.Cancelled)
                    {
                        // 先算视频段(总字节 - 音频断点), 再写新的音频断点, 顺序不能反
                        record.Bytes = Math.Max(0, record.Bytes - aCheckpoint.Bytes) + aResult.Bytes;
                        record.AudioBytes = aResult.Bytes;
                        PersistCheckpoint(record, video: false, aResult.ETag);
                        throw new OperationCanceledException(ct);
                    }
                    if (!aResult.Ok)
                    {
                        Svc.Toast.Show("下载失败: " + (aResult.Error ?? "音频流不可用"));
                        MarkFailed(record, aResult.Error);
                        return null;
                    }
                    record.Bytes = Math.Max(0, record.Bytes - aCheckpoint.Bytes) + aResult.Bytes;
                    record.AudioBytes = aResult.Bytes;
                    record.AudioETag = aResult.ETag ?? record.AudioETag;
                    DownloadQueueStore.Instance.Upsert(record);

                    // 分轨: 直接把 .part 改成正式名, 不封装
                    if (req.Output == DownloadOutput.Separate)
                    {
                        ct.ThrowIfCancellationRequested();
                        job.SetPhase(DownloadPhase.Finalizing);
                        var (videoPath, audioPath) = CommitDownload(path, vPart, aPart);
                        merged = true;
                        FinishSuccess(record, videoPath, req, job, name, usedFallback: false,
                            audioPath: audioPath);
                        await WriteSidecarsAsync(videoPath, req, audioPath);
                        return videoPath;
                    }

                    // 合流是纯拷贝, 很快; 进度停在 100% 之前由进度条自己收尾
                    ct.ThrowIfCancellationRequested();
                    job.SetPhase(DownloadPhase.Merging);
                    if (!DashRemuxer.TryMerge(vPart, aPart, part, out var err))
                    {
                        App.ReportError(new InvalidOperationException(
                            $"下载合流失败 bvid={req.Bvid} qn={req.Qn}: {err}"));

                        // 兜底: 片源结构不认识时不要直接失败, 改下 durl 单流(音视频已合并, 上限 720P)
                        job.SetPhase(DownloadPhase.Downloading);
                        if (!await TryMuxedFallbackAsync(req, part, job, ct))
                        {
                            Svc.Toast.Show("音视频合成失败: " + (err ?? "未知原因"));
                            MarkFailed(record, "合流失败: " + err);
                            return null;
                        }
                        usedFallback = true;
                    }
                    merged = true;
                }
                finally
                {
                    // 只有成功落定才删断点; 暂停/失败保留, 供「继续」续传
                    if (merged)
                    {
                        ResumableTransfer.TryDelete(vPart);
                        ResumableTransfer.TryDelete(aPart);
                        ResumableTransfer.TryDelete(part + ".tmp");
                    }
                }
            }

            // 合流/下载都完成后再确认一次: 用户可能正好在最后一刻点了中断。
            ct.ThrowIfCancellationRequested();
            job.SetPhase(DownloadPhase.Finalizing);

            // 兜底拿到的其实是单流(≤720P): 文件名如实反映, 别让"标题 (1080P).mp4"里装着 360P 的内容。
            if (usedFallback) path = BuildTargetPath(name, "单流兜底");

            // 全部写完才改成正式名字(保证"看得见的文件一定是完整的")
            path = CommitDownload(path, part).VideoPath;
            FinishSuccess(record, path, req, job, name, usedFallback);
            await WriteSidecarsAsync(path, req);
            return path;
        }
        catch (OperationCanceledException)
        {
            if (job.IsPaused)
            {
                // 暂停: 保留 .part, 索引记 paused, 稍后可「继续」从断点续传
                record.State = DownloadTaskState.Paused;
                DownloadQueueStore.Instance.Upsert(record);
                Svc.Toast.Show("已暂停下载 " + name);
            }
            else
            {
                // 中断: 删半截产物并撤掉队列记录(中断即删除, 不保留断点)
                CleanupPartials(part);
                DownloadQueueStore.Instance.Remove(taskId);
                Svc.Toast.Show("已取消下载 " + name);
            }
            return null;
        }
        catch (Exception ex)
        {
            // 真失败: 保留断点(索引里记 failed, 用户可「继续」), 不删 .part
            MarkFailed(record, ex.Message);
            Svc.Toast.Show("下载失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 按同一条选择(qn / 编码 / 音质)重新解析播放地址。
    /// 多选下载时只有当前集带地址, 其它集走这里; 失败返回 null 并提示。
    /// </summary>
    private static async Task<VideoDownloadRequest?> ResolveRequestAsync(VideoDownloadRequest req)
    {
        var isAudioOnly = req.Output == DownloadOutput.AudioOnly;
        var (ok, err, options) = await Svc.Api.GetDownloadOptionsAsync(
            req.Bvid, req.Cid, req.Title, req.DurationMs);
        if (!ok || options == null)
        {
            Svc.Toast.Show(err ?? "无法获取这一集的下载地址");
            return null;
        }

        var audioOption = DownloadSelection.PickAudio(options.Audios, req.AudioTier);
        if (isAudioOnly)
        {
            if (audioOption == null || audioOption.Urls.Count == 0)
            {
                Svc.Toast.Show("这个视频没有可单独下载的 DASH 音轨, 无法下载音频");
                return null;
            }
            return new VideoDownloadRequest
            {
                TaskId = req.TaskId,
                Bvid = req.Bvid,
                Cid = req.Cid,
                Title = req.Title,
                PartTitle = req.PartTitle,
                EpisodeIndex = req.EpisodeIndex,
                Qn = req.Qn,
                CodecLabel = req.CodecLabel,
                QualityLabel = DownloadSelection.BuildAudioLabel(audioOption.Tier, audioOption.DisplayText),
                AudioTier = audioOption.Tier,
                Output = req.Output,
                SaveDanmaku = false,
                SaveSubtitles = false,
                SaveCover = req.SaveCover,
                UseMuxed = false,
                VideoUrls = new List<string>(),
                AudioUrls = new List<string>(audioOption.Urls),
                DurationMs = options.DurationMs,
                EstimatedBytes = audioOption.EstimatedBytes,
                EstimatedAudioBytes = audioOption.EstimatedBytes,
                Cover = req.Cover,
                OwnerName = req.OwnerName,
                Pubdate = req.Pubdate,
                OpenFolderWhenDone = req.OpenFolderWhenDone
            };
        }

        var videoTrack = options.VideoTracks
            .Where(t => t.Qn == req.Qn && string.Equals(t.CodecLabel, req.CodecLabel, StringComparison.Ordinal))
            .FirstOrDefault()
            ?? options.VideoTracks.FirstOrDefault(t => t.Qn == req.Qn)
            ?? DownloadSelection.PickDefaultTrack(options.VideoTracks, req.Qn);

        return new VideoDownloadRequest
        {
            TaskId = req.TaskId,
            Bvid = req.Bvid,
            Cid = req.Cid,
            Title = req.Title,
            PartTitle = req.PartTitle,
            EpisodeIndex = req.EpisodeIndex,
            Qn = videoTrack?.Qn ?? req.Qn,
            CodecLabel = videoTrack?.CodecLabel ?? req.CodecLabel,
            QualityLabel = req.QualityLabel,
            AudioTier = audioOption?.Tier ?? req.AudioTier,
            Output = req.Output,
            SaveDanmaku = req.SaveDanmaku,
            SaveSubtitles = req.SaveSubtitles,
            SaveCover = req.SaveCover,
            UseMuxed = options.UseMuxed,
            VideoUrls = options.UseMuxed
                ? new List<string>()
                : new List<string>(videoTrack?.Urls ?? new List<string>()),
            MuxedUrls = options.UseMuxed
                ? new List<string>(options.MuxedUrls)
                : new List<string>(),
            AudioUrls = new List<string>(audioOption?.Urls ?? new List<string>()),
            DurationMs = options.DurationMs,
            EstimatedBytes = videoTrack?.EstimatedBytes ?? 0,
            EstimatedVideoBytes = videoTrack?.EstimatedVideoBytes ?? 0,
            EstimatedAudioBytes = videoTrack?.EstimatedAudioBytes ?? 0,
            Cover = req.Cover,
            OwnerName = req.OwnerName,
            Pubdate = req.Pubdate,
            OpenFolderWhenDone = req.OpenFolderWhenDone
        };
    }

    /// <summary>
    /// 仅音频下载主体: 只拉 DASH 音轨到 .a.part(复用断点/暂停/取消语义), 再纯拷贝转成标准 .m4a
    /// 并把标题、UP 主、封面等标签一次写进 moov。失败保留 .a.part 供「继续」续传。
    /// 在 DownloadAsync 的 try/catch 内调用, 取消与意外异常由外层统一收尾。
    /// </summary>
    private static async Task<string?> DownloadAudioOnlyCoreAsync(
        VideoDownloadRequest req, string path, string part,
        DownloadTaskRecord record, DownloadProgressService.Job job, CancellationToken ct)
    {
        if (req.AudioUrls.Count == 0)
        {
            Svc.Toast.Show("缺少可用的音轨地址, 无法下载音频");
            MarkFailed(record, "缺少可用的音轨地址");
            return null;
        }

        var aPart = part + ".a.part";
        var coverTask = AudioTagCoverLoader.LoadForTagAsync(req.Cover, ct);
        var tagMetaTask = LoadTagMetadataAsync(req, ct);

        var aResult = await ResumableTransfer.DownloadAsync(
            Http, req.AudioUrls, aPart, RefererOf(req.Bvid),
            new ResumableTransfer.Checkpoint
            {
                Bytes = record.AudioBytes,
                ETag = string.IsNullOrEmpty(record.AudioETag) ? null : record.AudioETag
            },
            (done, total) => job.Report(done, total),
            0, req.EstimatedBytes, ct,
            etag => PersistCheckpoint(record, video: false, etag));

        if (aResult.Cancelled) throw new OperationCanceledException(ct);
        if (!aResult.Ok)
        {
            Svc.Toast.Show("音频下载失败: " + (aResult.Error ?? "所有音轨线路都不可用"));
            MarkFailed(record, aResult.Error);
            return null;
        }

        record.AudioBytes = aResult.Bytes;
        record.Bytes = aResult.Bytes;
        record.AudioETag = aResult.ETag ?? record.AudioETag;
        DownloadQueueStore.Instance.Upsert(record);

        job.SetPhase(DownloadPhase.Merging);
        ct.ThrowIfCancellationRequested();

        var (owner, coverUrl, pubdate) = await tagMetaTask;
        var coverBytes = coverTask.Status == TaskStatus.RanToCompletion ? coverTask.Result : null;
        if (coverBytes == null && !string.IsNullOrEmpty(coverUrl) &&
            !string.Equals(coverUrl, req.Cover, StringComparison.Ordinal))
        {
            coverBytes = await AudioTagCoverLoader.LoadForTagAsync(coverUrl, CancellationToken.None);
        }

        record.OwnerName = string.IsNullOrWhiteSpace(record.OwnerName) ? owner : record.OwnerName;
        record.Pubdate = record.Pubdate > 0 ? record.Pubdate : pubdate;

        var tagTitle = string.IsNullOrWhiteSpace(req.PartTitle)
            ? req.Title
            : $"{req.Title} - {req.PartTitle}";
        string? year = null;
        var effectivePubdate = req.Pubdate > 0 ? req.Pubdate : pubdate;
        if (effectivePubdate > 0)
        {
            try { year = DateTimeOffset.FromUnixTimeSeconds(effectivePubdate).LocalDateTime.ToString("yyyy"); }
            catch { /* 时间戳异常则不写年份 */ }
        }
        var comment = $"https://www.bilibili.com/video/{req.Bvid}" +
                      (req.EpisodeIndex > 1 ? $"?p={req.EpisodeIndex}" : "");
        var tagsUdta = Mp4AudioTagWriter.BuildMetadataUdta(new Mp4AudioTags
        {
            Title = tagTitle,
            Artist = string.IsNullOrWhiteSpace(req.OwnerName) ? owner : req.OwnerName,
            Album = req.Title,
            Year = year ?? "",
            Comment = comment,
            TrackNumber = req.EpisodeIndex,
            CoverBytes = coverBytes
        });

        if (!DashRemuxer.TryRemuxAudio(aPart, part, out var remuxErr, tagsUdta) &&
            !DashRemuxer.TryRemuxAudio(aPart, part, out remuxErr))
        {
            // 保留 aPart 供重试/继续(Remux 未成功前绝不删断点)
            Svc.Toast.Show("音频封装失败: " + (remuxErr ?? "未知原因"));
            MarkFailed(record, "音频封装失败: " + remuxErr);
            return null;
        }
        ResumableTransfer.TryDelete(aPart);

        job.SetPhase(DownloadPhase.Finalizing);
        ct.ThrowIfCancellationRequested();
        path = CommitDownload(path, part).VideoPath;
        FinishSuccess(record, path, req, job, Path.GetFileNameWithoutExtension(path), usedFallback: false);
        await WriteSidecarsAsync(path, req);
        return path;
    }

    /// <summary>补查音频标签需要的 UP 主 / 封面 / 发布时间; 失败只返回已有字段, 绝不抛异常。</summary>
    private static async Task<(string Owner, string CoverUrl, long Pubdate)> LoadTagMetadataAsync(
        VideoDownloadRequest req, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(req.OwnerName) && req.Pubdate > 0 &&
            !string.IsNullOrWhiteSpace(req.Cover))
            return (req.OwnerName, req.Cover, req.Pubdate);
        try
        {
            var (ok, _, detail) = await Svc.Api.GetVideoAsync(req.Bvid);
            if (ok && detail != null)
            {
                return (
                    string.IsNullOrWhiteSpace(req.OwnerName) ? detail.Owner : req.OwnerName,
                    string.IsNullOrWhiteSpace(req.Cover) ? detail.Pic : req.Cover,
                    req.Pubdate > 0 ? req.Pubdate : detail.Pubdate);
            }
        }
        catch
        {
            // 标签元数据补查失败不影响音频本体下载
        }
        ct.ThrowIfCancellationRequested();
        return (req.OwnerName, req.Cover, req.Pubdate);
    }

    /// <summary>
    /// 批量顺序下载(下载窗多选分 P/剧集时用)。单条失败不中断后续, 最后汇总提示。
    /// 返回成功落盘的文件路径。
    /// </summary>
    public static async Task<List<string>> DownloadBatchAsync(IReadOnlyList<VideoDownloadRequest> requests)
    {
        var saved = new List<string>();
        if (requests == null || requests.Count == 0) return saved;

        var failures = 0;
        foreach (var request in requests)
        {
            try
            {
                var path = await DownloadAsync(request);
                if (path != null) saved.Add(path);
                else failures++;
            }
            catch (Exception ex)
            {
                failures++;
                App.ReportError(ex);
            }
        }

        if (requests.Count > 1)
        {
            Svc.Toast.Show(failures == 0
                ? $"已完成 {saved.Count} 项下载"
                : $"完成 {saved.Count} 项, 失败 {failures} 项");
        }
        return saved;
    }

    /// <summary>
    /// 继续一条暂停/失败的任务: 重新解析播放地址(URL 有时效), 再从断点续传。
    /// 返回成功落盘的文件路径; 任务不存在或已完成后返回 null。
    /// </summary>
    public static async Task<string?> ResumeAsync(string taskId)
    {
        var record = DownloadQueueStore.Instance.TryGet(taskId);
        if (record == null || record.State == DownloadTaskState.Completed) return null;

        var (ok, err, options) = await Svc.Api.GetDownloadOptionsAsync(
            record.Bvid, record.Cid, record.Title, record.DurationMs);
        if (!ok || options == null)
        {
            Svc.Toast.Show(err ?? "无法继续下载: 取播放地址失败");
            return null;
        }

        var isAudioOnly = record.Output == DownloadOutput.AudioOnly;
        var videoTrack = options.VideoTracks
            .Where(t => t.Qn == record.Qn && string.Equals(t.CodecLabel, record.CodecLabel, StringComparison.Ordinal))
            .FirstOrDefault()
            ?? options.VideoTracks.FirstOrDefault(t => t.Qn == record.Qn);
        var audioOption = DownloadSelection.PickAudio(options.Audios, record.AudioTier);

        var request = new VideoDownloadRequest
        {
            TaskId = record.Id,
            Bvid = record.Bvid,
            Cid = record.Cid,
            Title = record.Title,
            PartTitle = record.PartTitle,
            EpisodeIndex = record.EpisodeIndex,
            Qn = videoTrack?.Qn ?? record.Qn,
            CodecLabel = videoTrack?.CodecLabel ?? record.CodecLabel,
            QualityLabel = record.QualityLabel,
            AudioTier = audioOption?.Tier ?? record.AudioTier,
            Output = record.Output,
            SaveDanmaku = record.SaveDanmaku,
            SaveSubtitles = record.SaveSubtitles,
            SaveCover = record.SaveCover,
            UseMuxed = isAudioOnly ? false : options.UseMuxed,
            VideoUrls = isAudioOnly || options.UseMuxed
                ? new List<string>()
                : new List<string>(videoTrack?.Urls ?? new List<string>()),
            MuxedUrls = !isAudioOnly && options.UseMuxed
                ? new List<string>(options.MuxedUrls)
                : new List<string>(),
            AudioUrls = new List<string>(audioOption?.Urls ?? new List<string>()),
            DurationMs = options.DurationMs,
            EstimatedBytes = isAudioOnly
                ? audioOption?.EstimatedBytes ?? 0
                : videoTrack?.EstimatedBytes ?? 0,
            EstimatedVideoBytes = isAudioOnly ? 0 : videoTrack?.EstimatedVideoBytes ?? 0,
            EstimatedAudioBytes = audioOption?.EstimatedBytes ?? videoTrack?.EstimatedAudioBytes ?? 0,
            Cover = record.Cover,
            OwnerName = record.OwnerName,
            Pubdate = record.Pubdate
        };
        return await DownloadAsync(request);
    }

    /// <summary>取消(丢弃)一条任务: 删半截文件与索引。</summary>
    public static void Discard(string taskId)
    {
        var record = DownloadQueueStore.Instance.TryGet(taskId);
        if (record == null) return;
        CleanupPartials(record);
        DownloadQueueStore.Instance.Remove(taskId);
    }

    // ---------------------------------------------------------------- 内部

    private static string RefererOf(string bvid) =>
        string.IsNullOrEmpty(bvid)
            ? "https://www.bilibili.com/"
            : $"https://www.bilibili.com/video/{bvid}";

    /// <summary>标题 + 分 P/集号, 用于显示名与文件名。</summary>
    private static string BuildDisplayName(VideoDownloadRequest req)
    {
        var title = string.IsNullOrWhiteSpace(req.Title) ? req.Bvid : req.Title;
        if (string.IsNullOrWhiteSpace(req.PartTitle)) return title;
        return $"{title} - P{req.EpisodeIndex} {req.PartTitle}";
    }

    private static void FinishSuccess(
        DownloadTaskRecord record, string path, VideoDownloadRequest req,
        DownloadProgressService.Job job, string name, bool usedFallback, string? audioPath = null)
    {
        // 先注销任务再写记录: 文件已经落定, 此刻再点「中断下载」已经没有意义,
        // 留着按钮只会让用户以为"点了能撤", 实际却会拿到一个已完成的任务。
        job.Dispose();

        record.State = DownloadTaskState.Completed;
        record.TargetPath = path;
        record.Bytes = new FileInfo(path).Length;
        record.Error = "";
        DownloadQueueStore.Instance.Upsert(record);

        // 记录必须带分轨音轨路径, 否则离线播放找不到音轨(只能播画面)。
        Svc.DownloadedVideos.Record(path, req, audioPath);

        var isAudioOnly = req.Output == DownloadOutput.AudioOnly;
        Svc.Toast.Show("已保存 " + Path.GetFileName(path));
        var folder = Path.GetDirectoryName(path) ?? AppPaths.DownloadDir;
        TrayService.Instance.Notify(isAudioOnly ? "音频下载完成" : "视频下载完成", "已保存到 " + folder);

        if (req.OpenFolderWhenDone) RevealInExplorer(path);

        // 章节是增强项: 放在改名与"已保存"之后 —— 接口慢或失败都不该拖住用户拿到文件。
        // 纯音频 m4a 不写视频章节(避免与已内嵌的标签同时改 moov, 也无意义)。
        if (!isAudioOnly) _ = TryAttachChaptersAsync(req, path);
    }

    /// <summary>
    /// 写附属文件(弹幕/字幕/封面); 失败只提示警告。仅音频不写弹幕/字幕, 封面受 SaveCover 开关控制。
    /// 写完要再记一次下载记录: <see cref="DownloadedVideoStore.Record"/> 会扫描同名
    /// sidecar 并写进记录, 而它已经在 FinishSuccess 里跑过一次(那时附属文件还不存在)。
    /// </summary>
    private static async Task WriteSidecarsAsync(
        string videoPath, VideoDownloadRequest req, string? audioPath = null)
    {
        var isAudioOnly = req.Output == DownloadOutput.AudioOnly;
        var saveDanmaku = !isAudioOnly && req.SaveDanmaku;
        var saveSubtitles = !isAudioOnly && req.SaveSubtitles;
        if (!saveDanmaku && !saveSubtitles &&
            (!req.SaveCover || string.IsNullOrWhiteSpace(req.Cover))) return;
        try
        {
            var directory = Path.GetDirectoryName(videoPath) ?? AppPaths.DownloadDir;
            var stem = Path.GetFileNameWithoutExtension(videoPath);
            var result = await DownloadSidecars.WriteAsync(
                directory, stem, req.Bvid, req.Cid, req.DurationMs,
                req.Cover, saveDanmaku, saveSubtitles, req.SaveCover);

            if (result.Warnings.Count > 0)
            {
                // 附属文件是增强项: 用一条轻提示说明"音视频已下好, 只是附属没存全"
                Svc.Toast.Show(string.Join("；", result.Warnings.Take(2)));
            }

            if (result.DanmakuPath != null || result.SubtitlePaths.Count > 0 ||
                result.CoverPath != null)
            {
                // 重新登记一次, 让记录里的 DanmakuPath/SubtitlePaths/CoverPath 与磁盘一致
                // (必须带上 audioPath: 否则分轨任务的音轨路径会被第二次空值覆盖掉)
                Svc.DownloadedVideos.Record(videoPath, req, audioPath);
            }
        }
        catch (Exception ex)
        {
            App.ReportError(new InvalidOperationException(
                $"下载附属文件写入失败 bvid={req.Bvid} cid={req.Cid}: {ex.Message}"));
        }
    }

    private static void MarkFailed(DownloadTaskRecord record, string? error)
    {
        record.State = DownloadTaskState.Failed;
        record.Error = error ?? "";
        DownloadQueueStore.Instance.Upsert(record);
    }

    /// <summary>
    /// 把某一轨的 ETag 落盘(响应头一到就调用), 这样中途暂停/断电也有可用的 If-Range。
    /// </summary>
    private static void PersistCheckpoint(DownloadTaskRecord record, bool video, string? etag)
    {
        if (string.IsNullOrEmpty(etag)) return;
        if (video) record.VideoETag = etag!;
        else record.AudioETag = etag!;
        DownloadQueueStore.Instance.Upsert(record);
    }

    public static (string VideoPath, string? AudioPath) CommitDownload(
        string target, string videoPart, string? audioPart = null)
    {
        var stem = Path.ChangeExtension(target, null);
        var extension = Path.GetExtension(target);
        for (var i = 0; i <= 999; i++)
        {
            var candidate = i == 0 ? target : $"{stem} ({i}){extension}";
            var video = audioPart == null ? candidate : BuildTrackPath(candidate, ".video.m4s");
            var audio = audioPart == null ? null : BuildTrackPath(candidate, ".audio.m4s");
            if (File.Exists(video) || File.Exists(audio)) continue;

            try
            {
                File.Move(videoPart, video);
            }
            catch (IOException) when (File.Exists(video))
            {
                continue;
            }

            if (audioPart != null && audio != null)
            {
                try
                {
                    File.Move(audioPart, audio);
                }
                catch
                {
                    File.Move(video, videoPart);
                    if (File.Exists(audio)) continue;
                    throw;
                }
            }
            return (video, audio);
        }
        throw new IOException("同名文件过多，无法保存下载");
    }

    /// <summary>分轨文件的正式名: <c>标题 (1080P HEVC).video.m4s</c>。</summary>
    private static string BuildTrackPath(string mergedPath, string suffix)
    {
        var dir = Path.GetDirectoryName(mergedPath) ?? AppPaths.DownloadDir;
        var stem = Path.GetFileNameWithoutExtension(mergedPath);
        return Path.Combine(dir, stem + suffix);
    }

    private static string PartialPath(string target, string taskId) => $"{target}.{taskId}.part";

    public static void CleanupPartials(DownloadTaskRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.TargetPath) || string.IsNullOrWhiteSpace(record.Id)) return;
        CleanupPartials(PartialPath(record.TargetPath, record.Id));
    }

    private static void CleanupPartials(string part)
    {
        ResumableTransfer.TryDelete(part);
        ResumableTransfer.TryDelete(part + ".v.part");
        ResumableTransfer.TryDelete(part + ".a.part");
        ResumableTransfer.TryDelete(part + ".tmp");
    }

    /// <summary>
    /// 下载完成后把 B 站章节写进 MP4 的 `moov/udta/chpl`。
    ///
    /// 章节只是增强: 接口失败/视频本来没有章节/写入失败都不影响下载结果,
    /// 所以这里不抛异常, 只把失败原因写进 errors.txt(App.ReportError)。
    /// </summary>
    private static async Task TryAttachChaptersAsync(VideoDownloadRequest req, string path)
    {
        if (req.Cid <= 0 || string.IsNullOrEmpty(req.Bvid) || !File.Exists(path)) return;
        try
        {
            var (ok, _, _, _, chapters) = await Svc.Api.GetPlayerInfoAsync(req.Bvid, req.Cid);
            if (!ok || chapters == null || chapters.Count < 2) return;

            if (Mp4ChapterWriter.TryAdd(path, chapters, out var err))
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Download] 章节已写入 {chapters.Count} 条 bvid={req.Bvid} cid={req.Cid}\n");
            }
            else if (!string.IsNullOrEmpty(err))
            {
                App.ReportError(new InvalidOperationException(
                    $"章节写入失败 bvid={req.Bvid} cid={req.Cid}: {err}"));
            }
        }
        catch (Exception ex)
        {
            App.ReportError(new InvalidOperationException(
                $"章节获取/写入异常 bvid={req.Bvid} cid={req.Cid}: {ex.Message}"));
        }
    }

    /// <summary>
    /// DASH 合流失败后的兜底: 改下 durl 单流。
    ///
    /// 为什么要有这一步: <see cref="DashRemuxer"/> 只认"一个 moof 一个 traf"这种结构,
    /// 片源换了封装就会失败。这时用户已经等了半天, 直接报"合成失败"等于白等 ——
    /// 换一条一定能播的单流(上限 720P)更符合预期。
    /// 单流地址要重新请求: CDN 直链带时效签名, 不能拿下载选项里那份(可能已过期)。
    /// </summary>
    private static async Task<bool> TryMuxedFallbackAsync(
        VideoDownloadRequest req, string part, DownloadProgressService.Job job,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            var (ok, _, muxedUrl, _) = await Svc.Api.GetDownloadUrlAsync(req.Bvid, req.Cid, req.Qn);
            if (!ok || string.IsNullOrEmpty(muxedUrl)) return false;

            ct.ThrowIfCancellationRequested();

            // 合流已经失败, 先把半截输出清掉, 免得下面的下载写进同一个文件
            ResumableTransfer.TryDelete(part);
            var result = await ResumableTransfer.DownloadAsync(
                Http, new[] { muxedUrl }, part, RefererOf(req.Bvid),
                new ResumableTransfer.Checkpoint(),
                (done, total) => job.Report(done, total), 0, 0, ct);
            if (result.Cancelled) throw new OperationCanceledException(ct);
            return result.Ok;
        }
        catch (OperationCanceledException)
        {
            // 取消必须往上抛: 吞掉会变成"兜底失败", 用户看到的是"合成失败"而不是"已取消"
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 生成不重名的目标路径(标题里的非法字符由 FileNameUtil 清理)。
    ///
    /// 文件名带清晰度标签("标题 (1080P 高码率 HEVC).mp4"): 同一视频下多个清晰度要能并存,
    /// 否则后一次下载会覆盖前一次。
    /// </summary>
    private static string BuildTargetPath(string title, string qualityLabel = "", string ext = ".mp4")
    {
        var dir = AppPaths.DownloadDir;
        try { Directory.CreateDirectory(dir); } catch { /* 后面写入会报错 */ }
        var stem = string.IsNullOrWhiteSpace(qualityLabel)
            ? title
            : $"{title} ({qualityLabel})";
        return FileNameUtil.UniquePath(dir, stem, ext, "video");
    }

    /// <summary>在资源管理器里定位到刚下好的文件(用户勾了"完成后打开文件夹"时)</summary>
    private static void RevealInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // 定位失败不影响下载结果, 静默忽略
        }
    }
}
