using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BiliDesk.Services;

/// <summary>下载任务当前所处的阶段(只用于界面文案, 不参与逻辑)。</summary>
public enum DownloadPhase
{
    /// <summary>还在请求播放地址 / 建目录</summary>
    Preparing = 0,
    /// <summary>正在传输视频或音频数据</summary>
    Downloading = 1,
    /// <summary>两路都下完了, 正在本地合流(纯拷贝)</summary>
    Merging = 2,
    /// <summary>合流完成, 正在改名落盘</summary>
    Finalizing = 3,
    /// <summary>用户点了「暂停」, 断点保留</summary>
    Paused = 4,
}

/// <summary>
/// 下载进度中心(2026-11-04, issue #38: 同时下载多个视频时进度提示每 1% 闪烁、来回交替)。
///
/// 为什么会出问题:
///   以前每个下载任务都直接往**同一块** Toast 写"下载中 X%"。同时下两个视频时,
///   两条进度按各自的 1.5 秒节奏轮流覆盖同一个文本框 —— 百分比自然来回跳;
///   而 MainWindow 每次 Show 又重播一遍"透明度 0 → 1"的淡入, 于是每来一条更新就闪一下。
///
/// 现在的做法:
///   · 任务统一在这里登记, 进度**只存数据、不碰 UI**;
///   · 多个任务按开始顺序合并成一条稳定文案(2 个就是 "下载中 2 个 · 45% / 12%");
///   · 上报走 300ms 全局节流, 不会每个 80KB 数据块都触发一次界面刷新;
///   · UI 侧(DownloadProgressBanner / 离线缓存页)订阅 <see cref="Changed"/>, 自己负责切回 UI 线程。
///
/// ★ 2026-12-04: 任务句柄增加 <see cref="Job.Token"/> / <see cref="Job.Cancel"/>,
///   离线缓存页据此给"正在下载"的条目提供「中断下载」入口。
///
/// 生命周期: <see cref="Begin"/> 返回的 <see cref="Job"/> 必须在 finally/using 里 Dispose,
/// 否则下载失败时进度条会永远停在最后一条(和以前 Toast 卡住是同一类问题)。
/// </summary>
public sealed class DownloadProgressService
{
    public static DownloadProgressService Instance { get; } = new();

    /// <summary>活动任务有变化时触发。可能在后台线程触发, 订阅方要自己切回 UI 线程。</summary>
    public event Action? Changed;

    private readonly object _gate = new();
    private readonly List<Job> _jobs = new();
    private long _lastRaiseTick;

    private DownloadProgressService() { }

    /// <summary>当前活动任务数(0 表示没有下载在跑)。</summary>
    public int Count { get { lock (_gate) return _jobs.Count; } }

    /// <summary>给 UI 直接显示的文案。空串表示没有活动任务, 进度条应该隐藏。</summary>
    public string Summary { get { lock (_gate) return BuildSummaryLocked(); } }

    /// <summary>
    /// 当前活动任务的快照(按开始时间从新到旧)。
    ///
    /// ★ 返回的是**数组副本**: 调用方在遍历时任务可能刚好结束并 Dispose,
    ///   直接暴露内部 List 会在 foreach 里抛"集合已修改"。
    /// </summary>
    public IReadOnlyList<Job> Snapshot()
    {
        lock (_gate) return _jobs.OrderByDescending(j => j.StartedAt).ToArray();
    }

    /// <summary>登记一个下载任务。返回的句柄负责上报进度和结束时注销。</summary>
    /// <param name="title">显示名(通常是视频标题)</param>
    /// <param name="cover">封面地址(可为空; 离线缓存页的"正在下载"卡片用它)</param>
    /// <param name="bvid">视频号(可为空, 仅用于诊断)</param>
    /// <param name="qualityLabel">清晰度标签(如 "1080P HEVC", 可为空)</param>
    public Job Begin(string title, string cover = "", string bvid = "", string qualityLabel = "",
        bool canPause = false)
    {
        var job = new Job(this, title, cover, bvid, qualityLabel, canPause);
        lock (_gate) _jobs.Add(job);
        RaiseChanged();
        return job;
    }

    private void Remove(Job job)
    {
        lock (_gate)
        {
            // Dispose 可重入: 成功路径会先手动收一次, 外面的 using 还会再调一次。
            if (!_jobs.Remove(job)) return;
        }
        RaiseChanged();
    }

    private void Report(Job job, long done, long total)
    {
        bool raise;
        lock (_gate)
        {
            if (!_jobs.Contains(job)) return;
            job.Done = done;
            job.Total = total;

            // 全局节流: 同时下多个视频时, 避免几块数据就刷一次界面。
            // 用 Environment.TickCount64 而不是 DateTime: 不受系统时间调整影响。
            var now = Environment.TickCount64;
            raise = now - _lastRaiseTick >= 300;
            if (raise) _lastRaiseTick = now;
        }
        if (raise) RaiseChanged();
    }

    /// <summary>读取任务的进度快照(持锁读, 避免读到写了一半的 long)。</summary>
    internal (long Done, long Total) ReadProgress(Job job)
    {
        lock (_gate) return (job.Done, job.Total);
    }

    /// <summary>任务状态变化(阶段/取消)后由 Job 调用, 通知界面刷新。</summary>
    internal void NotifyChanged() => RaiseChanged();

    private string BuildSummaryLocked()
    {
        if (_jobs.Count == 0) return "";
        if (_jobs.Count == 1) return _jobs[0].Text;

        // 任务太多时一行放不下: 改成"总进度", 避免文案长到把右上角撑爆。
        if (_jobs.Count > 3)
        {
            long done = 0, total = 0;
            foreach (var job in _jobs)
            {
                done += job.Done;
                total += job.Total;
            }
            return total > 0
                ? $"下载中 {_jobs.Count} 个 · 总进度 {Math.Min(100, done * 100 / total)}%"
                : $"下载中 {_jobs.Count} 个…";
        }

        return $"下载中 {_jobs.Count} 个 · " + string.Join(" / ", _jobs.Select(j => j.ShortText));
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
            // 进度显示只是反馈: 某个窗口正在关闭时抛异常, 不能把下载流程带崩。
        }
    }

    /// <summary>单个下载任务。进度上报、取消与注销都走这里, 外部拿不到内部状态。</summary>
    public sealed class Job : IDisposable
    {
        private readonly DownloadProgressService _owner;
        private readonly CancellationTokenSource _cts = new();
        private int _cancelling;
        private int _paused;
        private int _disposed;

        internal long Done;
        internal long Total;

        internal Job(DownloadProgressService owner, string title, string cover, string bvid,
            string qualityLabel, bool canPause = false)
        {
            _owner = owner;
            Title = title ?? "";
            Cover = cover ?? "";
            Bvid = bvid ?? "";
            QualityLabel = qualityLabel ?? "";
            CanPause = canPause;
            StartedAt = Environment.TickCount64;
        }

        public string Title { get; }

        /// <summary>封面地址(可能为空: 旧入口没带封面时, 界面显示占位图)。</summary>
        public string Cover { get; }

        public string Bvid { get; }

        /// <summary>清晰度标签(如 "1080P HEVC"), 可为空。</summary>
        public string QualityLabel { get; }

        /// <summary>任务开始时刻(Environment.TickCount64), 界面按它排序。</summary>
        public long StartedAt { get; }

        /// <summary>当前阶段。由下载器在关键节点设置, 只影响界面文案。</summary>
        public DownloadPhase Phase { get; private set; }

        /// <summary>传给 HttpRequest / 文件写入的取消令牌。</summary>
        public CancellationToken Token => _cts.Token;

        /// <summary>用户是否已经点过「中断下载」。</summary>
        public bool IsCancelling => Volatile.Read(ref _cancelling) != 0;

        /// <summary>
        /// 用户点的是「暂停」而不是「取消」: 断点保留, 索引记 paused, 可再「继续」。
        /// 只有 <see cref="CanPause"/> 的任务会被置 true。
        /// </summary>
        public bool IsPaused => Volatile.Read(ref _paused) != 0;

        /// <summary>这条任务是否允许「暂停」(离线缓存页据此显示暂停/继续)。</summary>
        public bool CanPause { get; }

        /// <summary>还能不能中断(已中断/已结束都不行, 按钮据此置灰)。</summary>
        public bool CanCancel => !IsCancelling && Volatile.Read(ref _disposed) == 0;

        /// <summary>当前进度(持锁读)。</summary>
        public (long Done, long Total) Progress => _owner.ReadProgress(this);

        /// <summary>0~1 的进度比例(总长未知时为 0)。</summary>
        public double Ratio
        {
            get
            {
                var (done, total) = Progress;
                return total > 0 ? Math.Clamp(done / (double)total, 0.0, 1.0) : 0.0;
            }
        }

        /// <summary>切换阶段并通知界面。</summary>
        public void SetPhase(DownloadPhase phase)
        {
            if (Phase == phase) return;
            Phase = phase;
            _owner.NotifyChanged();
        }

        /// <summary>
        /// 请求中断下载。只是取消令牌 —— 真正的清理(删 .part 等)由下载器在
        /// <see cref="OperationCanceledException"/> 分支里做。
        /// </summary>
        public void Cancel()
        {
            if (!CanCancel) return;
            if (Interlocked.Exchange(ref _cancelling, 1) != 0) return;
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { /* 任务刚好结束, 忽略 */ }
            _owner.NotifyChanged();
        }

        /// <summary>
        /// 暂停下载: 与 <see cref="Cancel"/> 同样取消令牌, 但把 <see cref="IsPaused"/> 置位,
        /// 下载器据此**保留** .part 并在索引里记 paused(见 VideoDownloader)。
        /// </summary>
        public void Pause()
        {
            if (!CanPause || !CanCancel) return;
            if (Interlocked.Exchange(ref _paused, 1) != 0) return;
            if (Interlocked.Exchange(ref _cancelling, 1) == 0)
            {
                try { _cts.Cancel(); }
                catch (ObjectDisposedException) { /* 任务刚好结束, 忽略 */ }
            }
            Phase = DownloadPhase.Paused;
            _owner.NotifyChanged();
        }

        /// <summary>
        /// 上报已下载/总字节数(总长未知时 total 传 0)。内部已按 300ms 节流,
        /// 可以每读一块数据就调, 不会把 UI 打爆。
        /// </summary>
        public void Report(long done, long total) => _owner.Report(this, done, total);

        /// <summary>注销任务; 真正结束后一定要调用(using 最省事)。</summary>
        public void Dispose()
        {
            // 可重入: 下载器成功路径可能先手动 Dispose 一次(为了让进度条先收掉)。
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _owner.Remove(this);
            try { _cts.Dispose(); } catch { /* 取消回调正在退出时忽略 */ }
        }

        internal string Text => Total > 0
            ? $"下载中 {Math.Min(100, Done * 100 / Total)}%"
            : Done > 0 ? $"下载中 {Done / 1024 / 1024} MB" : "准备下载…";

        internal string ShortText => Total > 0
            ? $"{Math.Min(100, Done * 100 / Total)}%"
            : Done > 0 ? $"{Done / 1024 / 1024} MB" : "准备中";
    }
}
