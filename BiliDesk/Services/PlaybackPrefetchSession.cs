using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>一次播放地址预取的结果（与 ApiClient.GetPlayUrlAsync 的返回一致，便于跨线程消费）。</summary>
public sealed class PlayUrlPrefetchResult
{
    public bool Ok { get; init; }
    public string? Err { get; init; }
    public string? Main { get; init; }
    public List<string> Backups { get; init; } = new();
    public long DurMs { get; init; }
    public List<(int qn, string label)> Qualities { get; init; } = new();
    public int ActualQn { get; init; }
    public string? AudioUrl { get; init; }
    public DashStreams? Remux { get; init; }
    public long LastPlayMs { get; init; }
    public long LastPlayCid { get; init; }
    public List<int> AudioIds { get; init; } = new();
    public int ActualAudioId { get; init; }
    public long Cid { get; init; }
}

/// <summary>
/// 一次点击的起播预取上下文（只属于这一条 bvid 的这一次打开，带取消开关）。
///
/// 为什么存在: 单窗口入场先播封面展开动画，过去这段时间网络完全空闲，动画结束、视图构造+mpv 初始化
/// 完成后才发 view→playurl。现在在 PlayerService.PlayVideo 的点击入口立刻创建本会话:
///   · T=0 立即在后台取 view 详情；
///   · 已知 cid（番剧集 / 含 cid 的调用）时 playurl 与 view 并行；未知 cid 时详情一到立刻续发 playurl（后台线程）；
///   · PlayerWindow.LoadVideoAsync 复用这里已在飞/已完成的 Task，不重复请求。
/// 只缓存“本次打开”的结果，不做跨时间 TTL（playurl 带云端续播进度，跨时间缓存会把旧进度带回来）。
/// </summary>
public sealed class PlaybackPrefetchSession
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Task<PlayUrlPrefetchResult>? _playUrlTask;
    private long _playUrlCid;
    private int _canceled;

    public string Bvid { get; }
    public int TargetPage { get; }
    public int Qn { get; }
    public VideoItem? Seed { get; }
    public CancellationToken Token => _cts.Token;
    public bool IsCanceled => Volatile.Read(ref _canceled) != 0 || _cts.IsCancellationRequested;

    public Task<(bool ok, string? err, VideoDetail? data)> DetailTask { get; }

    private PlaybackPrefetchSession(string bvid, int page, VideoItem? seed, int qn)
    {
        Bvid = bvid;
        TargetPage = page > 0 ? page : 0;
        Seed = seed;
        Qn = qn;
        DetailTask = Task.Run(() => Svc.Api.GetVideoAsync(bvid, _cts.Token));
    }

    public static PlaybackPrefetchSession Start(string bvid, int page, BangumiPlaylist? bangumi, VideoItem? seed)
    {
        var qn = QualityPreference.RequestQn(Svc.Settings.PreferredQualityQn);
        var session = new PlaybackPrefetchSession(bvid, page, seed, qn);

        // 番剧合集把本集 cid 带在播放列表里：无需等 view 就能并行取流。
        long knownCid = 0;
        if (bangumi?.Episodes != null)
        {
            foreach (var ep in bangumi.Episodes)
            {
                if (ep.Cid > 0 && string.Equals(ep.Bvid, bvid, StringComparison.Ordinal))
                {
                    knownCid = ep.Cid;
                    break;
                }
            }
        }
        if (knownCid > 0) session.EnsurePlayUrl(knownCid);

        // 未知 cid：详情完成后立即在后台线程续发 playurl，不等 UI 回到 PlayerWindow。
        _ = session.DetailTask.ContinueWith(t =>
        {
            if (session.IsCanceled) return;
            if (!t.IsCompletedSuccessfully) return;
            var (ok, _, detail) = t.Result;
            if (!ok || detail == null) return;
            var cid = session.ResolveCid(detail);
            if (cid > 0) session.EnsurePlayUrl(cid);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return session;
    }

    private long ResolveCid(VideoDetail detail)
    {
        if (TargetPage > 0 && detail.Pages != null)
        {
            foreach (var p in detail.Pages)
                if (p.Page == TargetPage && p.Cid > 0) return p.Cid;
        }
        return detail.Cid > 0 ? detail.Cid : (detail.Pages is { Count: > 0 } ? detail.Pages[0].Cid : 0);
    }

    /// <summary>取得目标 cid 的取流 Task；同一次打开内重复调用复用同一个 Task。</summary>
    public Task<PlayUrlPrefetchResult> GetOrStartPlayUrl(long cid)
    {
        lock (_gate)
        {
            if (_playUrlTask != null && _playUrlCid == cid) return _playUrlTask;
            return StartPlayUrlLocked(cid);
        }
    }

    private void EnsurePlayUrl(long cid)
    {
        lock (_gate)
        {
            if (_playUrlTask != null) return;
            StartPlayUrlLocked(cid);
        }
    }

    private Task<PlayUrlPrefetchResult> StartPlayUrlLocked(long cid)
    {
        // 调用方可能持锁/在 UI 线程：FetchPlayUrlAsync 内部 Task.Run，续体与解析绝不回 UI。
        var task = FetchPlayUrlAsync(Bvid, cid, Qn, _cts.Token);
        _playUrlTask = task;
        _playUrlCid = cid;
        return task;
    }

    /// <summary>抓一次取流并在后台上下文映射成结果对象；显式 cid 并行路径也复用这一份。</summary>
    public static Task<PlayUrlPrefetchResult> FetchPlayUrlAsync(
        string bvid, long cid, int qn, CancellationToken ct = default) => Task.Run(async () =>
    {
        var audioTier = Svc.Settings.PreferredAudioTier;
        var r = await Svc.Api.GetPlayUrlAsync(bvid, cid, qn, audioTier, needFullQualityMenu: true, ct: ct)
            .ConfigureAwait(false);
        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
        return new PlayUrlPrefetchResult
        {
            Ok = r.ok,
            Err = r.err,
            Main = r.url,
            Backups = r.backups ?? new List<string>(),
            DurMs = r.durationMs,
            Qualities = r.qualities ?? new List<(int qn, string label)>(),
            ActualQn = r.actualQn,
            AudioUrl = r.audioUrl,
            Remux = r.remux,
            LastPlayMs = r.lastPlayMs,
            LastPlayCid = r.lastPlayCid,
            AudioIds = r.audioIds ?? new List<int>(),
            ActualAudioId = r.actualAudioId,
            Cid = cid,
        };
    });

    /// <summary>当前点击被新点击取代/取消入场时调用；不回滚已发出的网络请求，只是不再消费其结果。</summary>
    public void Cancel()
    {
        if (Interlocked.Exchange(ref _canceled, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
    }
}
