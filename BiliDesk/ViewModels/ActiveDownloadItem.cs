using System;
using BiliDesk.Helpers;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// 离线缓存页「正在下载」区的一行(2026-12-04)。
///
/// 它是 <see cref="DownloadProgressService.Job"/> 的**只读投影**:
///   · Job 只在服务里存数据, 不认识 UI;
///   · 这一层把字节数折算成百分比/文案, 并实现 INotifyPropertyChanged, 供绑定刷新。
///
/// ★ 为什么不直接把 Job 绑到界面: Job 的 Done/Total 是内部字段(后台线程在写),
///   绑定读不到变更通知, 百分比会停在第一次绑定时的值。这里由 VM 在
///   DownloadProgressService.Changed 里统一调 <see cref="Refresh"/>, 时机与节流都由服务控制。
/// </summary>
public sealed class ActiveDownloadItem : ObservableObject
{
    public DownloadProgressService.Job Job { get; }

    public ActiveDownloadItem(DownloadProgressService.Job job)
    {
        Job = job;
        Refresh();
    }

    public string Title => Job.Title;

    /// <summary>封面地址; 空串时界面显示占位图标。</summary>
    public string Cover => Job.Cover;

    /// <summary>清晰度标签(可空)。</summary>
    public string QualityText => Job.QualityLabel;

    public bool HasQuality => !string.IsNullOrWhiteSpace(QualityText);

    /// <summary>0~1 的进度比例(用于进度条 ScaleX)。</summary>
    public double ProgressRatio { get; private set; }

    /// <summary>百分比文案(如 "45%"); 总长未知时显示 "—"。</summary>
    public string PercentText { get; private set; } = "";

    /// <summary>阶段文案: 下载中 / 正在合成 / 正在收尾 / 正在中断…</summary>
    public string StatusText { get; private set; } = "";

    /// <summary>字节文案(如 "128 MB / 320 MB"); 总长未知时只显示已下载量。</summary>
    public string BytesText { get; private set; } = "";

    /// <summary>能不能点「中断下载」。</summary>
    public bool CanCancel => Job.CanCancel;

    /// <summary>这条任务能不能「暂停」(批量下载任务允许, 旧入口的单条任务也允许)。</summary>
    public bool CanPause => Job.CanPause && Job.CanCancel;

    /// <summary>正在中断中(按钮文字换成"正在中断…", 并禁用)。</summary>
    public bool IsCancelling => Job.IsCancelling;

    /// <summary>用户点的是暂停(断点保留, 可在离线页继续)。</summary>
    public bool IsPaused => Job.IsPaused;

    /// <summary>进度条是否可见: 总长已知时才有意义, 否则只有一段流动的提示。</summary>
    public bool HasKnownTotal { get; private set; }

    /// <summary>从 Job 重新读一次进度并抛变更通知。</summary>
    public void Refresh()
    {
        var (done, total) = Job.Progress;
        var ratio = total > 0 ? Math.Clamp(done / (double)total, 0.0, 1.0) : 0.0;

        ProgressRatio = ratio;
        HasKnownTotal = total > 0;
        PercentText = total > 0 ? $"{Math.Min(100, (int)(ratio * 100))}%" : "—";
        StatusText = StatusOf(Job);
        BytesText = total > 0
            ? $"{ByteSize.Format(done)} / {ByteSize.Format(total)}"
            : done > 0 ? $"已下载 {ByteSize.Format(done)}" : "准备中…";

        OnPropertyChanged(nameof(ProgressRatio));
        OnPropertyChanged(nameof(HasKnownTotal));
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(BytesText));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(IsCancelling));
        OnPropertyChanged(nameof(IsPaused));
    }

    /// <summary>阶段 → 中文文案。中断优先于阶段: 用户点了之后最想知道的是"正在停"。</summary>
    private static string StatusOf(DownloadProgressService.Job job)
    {
        if (job.IsPaused) return "正在暂停…";
        if (job.IsCancelling) return "正在中断…";
        return job.Phase switch
        {
            DownloadPhase.Preparing => "准备中…",
            DownloadPhase.Merging => "正在合成音视频…",
            DownloadPhase.Finalizing => "正在写入文件…",
            DownloadPhase.Paused => "已暂停",
            _ => "下载中",
        };
    }
}
