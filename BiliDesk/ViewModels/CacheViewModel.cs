using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views.Windows;

namespace BiliDesk.ViewModels;

/// <summary>
/// 离线缓存页: 管理下载目录(`AppPaths.DownloadDir`)里的视频文件, 并显示正在下载的任务。
///
/// 为什么不再单开一套缓存存储: 应用的「下载视频到本地」本来就是把完整的 MP4 落到下载目录,
/// 下完即可离线播放。再做一份私有缓存等于同一份文件存两遍, 既费磁盘又容易两边不同步。
/// 所以这一页的职责就是"看见 + 播 + 删": 列目录、在应用内播放、打开所在位置、删除、看总占用。
///
/// ★ 2026-12-04 改版:
///   · 每一条已下载文件显示**封面**(来自 <see cref="DownloadedVideoStore"/> 的下载记录);
///   · 顶部新增「正在下载」区, 数据来自 <see cref="DownloadProgressService"/>;
///   · 正在下载的任务可以「中断下载」。
/// </summary>
public class CacheViewModel : ObservableObject
{
    public ObservableCollection<CacheEntry> Items { get; } = new();

    /// <summary>正在下载的任务(新的在前)。</summary>
    public ObservableCollection<ActiveDownloadItem> ActiveDownloads { get; } = new();

    /// <summary>已暂停/失败的下载任务(2026-12-13): 只有断点, 文件还没落定。</summary>
    public ObservableCollection<CacheEntry> PausedDownloads { get; } = new();

    private bool _loading;
    private string _error = "";
    private string _summary = "";
    private bool _subscribed;
    private bool _reloadQueued;

    public bool Loading
    {
        get => _loading;
        private set { if (SetProperty(ref _loading, value)) RaiseEmpty(); }
    }

    public string Error
    {
        get => _error;
        private set { if (SetProperty(ref _error, value)) RaiseEmpty(); }
    }

    /// <summary>"N 个文件 · 共 XXX MB"</summary>
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    /// <summary>正在下载的摘要(如 "2 个任务"); 没有任务时为空串。</summary>
    public string ActiveSummary { get; private set; } = "";

    public bool HasActiveDownloads => ActiveDownloads.Count > 0;

    /// <summary>是否有已暂停/失败、可继续的任务。</summary>
    public bool HasPausedDownloads => PausedDownloads.Count > 0;

    public bool HasItems => Items.Count > 0;

    /// <summary>"已下载"分组标题: 只有在同时存在正在下载的任务和已完成文件时才显示(起分隔作用)。</summary>
    public bool ShowCompletedHeader => (HasActiveDownloads || HasPausedDownloads) && Items.Count > 0;

    /// <summary>是否显示"还没有离线缓存"空状态(加载中 / 出错 / 有正在下载或暂停的任务时不显示)</summary>
    public bool ShowEmpty => !Loading && Items.Count == 0 && Error.Length == 0 &&
                             ActiveDownloads.Count == 0 && PausedDownloads.Count == 0;

    /// <summary>
    /// 首屏骨架(2026-12-13): 正在扫描目录、而且一个已完成文件都没有。
    /// ★ 判据直接用 <see cref="SkeletonPolicy.ShouldShow"/> —— 与其它页面同一份逻辑,
    ///   "刷新时旧列表还在就别遮"这条在这里同样成立(重扫目录时旧条目会先留着)。
    /// </summary>
    public bool ShowSkeleton => SkeletonPolicy.ShouldShow(Loading, Items.Count);

    private void RaiseEmpty()
    {
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasActiveDownloads));
        OnPropertyChanged(nameof(HasPausedDownloads));
        OnPropertyChanged(nameof(ShowCompletedHeader));
        // 骨架显隐跟着 Loading 与条目数走, 两者变化都要重算(见 ShowSkeleton 的说明)
        OnPropertyChanged(nameof(ShowSkeleton));
    }

    /// <summary>缓存目录的实际路径(直接显示出来, 用户点"打开文件夹"之前就知道文件在哪)。
    /// 名字不能叫 Directory —— 会和 System.IO.Directory 撞名, 同文件里调用静态方法就会报 CS0120。
    /// ★ 只读计算属性不会自己通知: 页面实例是长期缓存的, 绑定求值一次就把旧路径记死了,
    ///   所以设置里改下载位置后必须由 <see cref="OnDownloadDirChanged"/> 显式抛 PropertyChanged。</summary>
    public string CacheDirectory => AppPaths.DownloadDir;

    public ICommand RefreshCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand RevealCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand PauseDownloadCommand { get; }
    public ICommand ResumeDownloadCommand { get; }
    public ICommand DiscardDownloadCommand { get; }

    /// <summary>认作"可离线播放的视频"的扩展名</summary>
    private static readonly string[] MediaExts =
        { ".mp4", ".mkv", ".flv", ".avi", ".mov", ".webm", ".ts", ".m4v", ".wmv", ".m4s" };

    public CacheViewModel()
    {
        // 骨架(2026-12-13): 扫描完把条目填进来时, Loading 可能已经先置回 false,
        // 只靠 Loading 的通知会漏掉"数据刚到位"这一拍 ⇒ 集合变化也要重算一次。
        Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowSkeleton));

        RefreshCommand = new RelayCommand(() => _ = LoadAsync());
        PlayCommand = new RelayCommand(p => { if (p is CacheEntry e) Play(e); });
        RevealCommand = new RelayCommand(p => { if (p is CacheEntry e) RevealInExplorer(e.FilePath); });
        DeleteCommand = new RelayCommand(p => { if (p is CacheEntry e) Delete(e); });
        OpenFolderCommand = new RelayCommand(OpenFolder);
        CancelDownloadCommand = new RelayCommand(p => { if (p is ActiveDownloadItem i) CancelDownload(i); });
        PauseDownloadCommand = new RelayCommand(p => { if (p is ActiveDownloadItem i) PauseDownload(i); });
        ResumeDownloadCommand = new RelayCommand(p => { if (p is CacheEntry e) ResumeDownload(e); });
        DiscardDownloadCommand = new RelayCommand(p => { if (p is CacheEntry e) DiscardDownload(e); });

        // 下载位置在设置页改掉时, 这一页也要跟着换路径 + 重扫目录。
        // 本 VM 随主窗口一直活着(页面实例被 MainWindow 缓存), 订阅不用退订。
        Svc.Settings.DownloadDirChanged += OnDownloadDirChanged;

        // 下载任务变化: 只在"有任务"或"刚有任务结束"时刷新。
        // ★ 订阅本身不摘: VM 与主窗口同生命周期, 摘了反而会在切页后漏掉任务。
        SubscribeProgress();
    }

    private void OnDownloadDirChanged()
    {
        OnPropertyChanged(nameof(CacheDirectory));
        _ = LoadAsync();
    }

    // ------------------------------------------------------------ 正在下载

    private void SubscribeProgress()
    {
        if (_subscribed) return;
        _subscribed = true;
        Svc.DownloadProgress.Changed += OnDownloadProgressChanged;
        SyncActiveDownloads();
    }

    /// <summary>
    /// 下载服务在**任意线程**发通知: 统一切回 UI 线程再改集合。
    /// 用 BeginInvoke(而不是 Invoke)是因为这里可能在下载的 IO 回调里被调用,
    /// 同步等待 UI 线程会拖慢下载。
    /// </summary>
    private void OnDownloadProgressChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        if (dispatcher.CheckAccess()) SyncActiveDownloads();
        else dispatcher.BeginInvoke(new Action(SyncActiveDownloads));
    }

    /// <summary>
    /// 把 <see cref="ActiveDownloads"/> 与服务里的任务对齐。
    ///
    /// 用"按 Job 引用对齐"而不是整体 Clear+Add: 整体重建会让进度条每 300ms 闪一次
    /// (容器被销毁重建), 与 DownloadProgressBanner 当初修的是同一类问题。
    /// </summary>
    private void SyncActiveDownloads()
    {
        IReadOnlyList<DownloadProgressService.Job> jobs;
        try { jobs = Svc.DownloadProgress.Snapshot(); }
        catch { return; }

        var removedAny = false;

        // 1) 去掉已经结束的任务
        for (var i = ActiveDownloads.Count - 1; i >= 0; i--)
        {
            var item = ActiveDownloads[i];
            if (jobs.Any(j => ReferenceEquals(j, item.Job))) continue;
            ActiveDownloads.RemoveAt(i);
            removedAny = true;
        }

        // 2) 新增任务(按服务给的顺序插到对应位置: 新的在前)
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var existing = ActiveDownloads.FirstOrDefault(a => ReferenceEquals(a.Job, job));
            if (existing != null)
            {
                existing.Refresh();
                continue;
            }
            ActiveDownloads.Insert(Math.Min(i, ActiveDownloads.Count), new ActiveDownloadItem(job));
        }

        ActiveSummary = ActiveDownloads.Count == 0
            ? ""
            : $"{ActiveDownloads.Count} 个任务";
        OnPropertyChanged(nameof(ActiveSummary));
        RaiseEmpty();

        // 3) 有任务结束 = 磁盘上可能多了一个成品文件: 稍等一下再重扫目录。
        //    ★ 不能立刻扫: 下载器是先 Dispose 任务、再 File.Move/写记录,
        //      这里如果抢在前面, 会扫到一个"还不存在"的目录状态。
        if (removedAny) QueueReloadAfterDownload();
    }

    /// <summary>任务结束后延迟重扫(合并多次结束, 只扫一次)。</summary>
    private void QueueReloadAfterDownload()
    {
        if (_reloadQueued) return;
        _reloadQueued = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600).ConfigureAwait(false);
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null) return;
                await dispatcher.InvokeAsync(() =>
                {
                    _reloadQueued = false;
                    _ = LoadAsync();
                });
            }
            catch
            {
                _reloadQueued = false;
            }
        });
    }

    /// <summary>中断一个下载任务(确认后调 Job.Cancel, 真正的清理在下载器里)。</summary>
    private void CancelDownload(ActiveDownloadItem item)
    {
        if (item == null || !item.Job.CanCancel) return;

        if (!ConfirmDialog.Show(
                $"确定要中断这个下载吗?\n\n{item.Title}\n已下载的部分会被删除。",
                "中断下载", "中断"))
            return;

        try
        {
            item.Job.Cancel();
            Svc.Toast.Show("正在中断下载…");
            item.Refresh();
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("中断失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 暂停(2026-12-13): 与中断不同, **保留断点**, 稍后可在离线页「继续」。
    /// </summary>
    private void PauseDownload(ActiveDownloadItem item)
    {
        if (item == null || !item.CanPause) return;
        try
        {
            item.Job.Pause();
            Svc.Toast.Show("正在暂停, 断点已保留");
            item.Refresh();
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("暂停失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 继续一条已暂停/失败的下载: 重新解析播放地址后从断点续传。
    /// </summary>
    private async void ResumeDownload(CacheEntry entry)
    {
        if (entry == null || string.IsNullOrEmpty(entry.TaskId)) return;
        try
        {
            Svc.Toast.Show("正在继续下载…");
            var path = await VideoDownloader.ResumeAsync(entry.TaskId);
            if (!string.IsNullOrEmpty(path))
            {
                Svc.Toast.Show("已保存 " + Path.GetFileName(path));
            }
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("继续下载失败: " + ex.Message);
        }
    }

    /// <summary>放弃一条未完成任务: 删断点文件、附属文件与索引。</summary>
    private void DiscardDownload(CacheEntry entry)
    {
        if (entry == null || string.IsNullOrEmpty(entry.TaskId)) return;
        if (!ConfirmDialog.Show(
                $"确定要放弃这条下载吗?\n\n{entry.Title}\n已下载的断点文件会被删除。",
                "放弃下载", "放弃"))
            return;

        try
        {
            VideoDownloader.Discard(entry.TaskId);
            Svc.Toast.Show("已放弃下载");
            PausedDownloads.Remove(entry);
            RaiseEmpty();
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("放弃失败: " + ex.Message);
        }
    }

    // ------------------------------------------------------------ 已下载列表

    public async Task LoadAsync()
    {
        // 防重入: 刷新按钮和页面首次显示可能几乎同时触发, 用"正在加载"当哨兵比"列表为空"可靠
        if (Loading) return;
        Loading = true;
        Error = "";
        // 顺手同步一次路径文本: 刷新(F5)/重新进入页面都会走到这里,
        // 万一事件漏了(将来多了别的写路径的入口), 这里也能把旧路径纠回来。
        OnPropertyChanged(nameof(CacheDirectory));
        try
        {
            // 扫目录是同步 IO, 目录里可能躺着几百个文件 —— 放后台线程, 否则切页时会卡一下
            var (list, total) = await Task.Run(ScanDir);

            Items.Clear();
            // 按修改时间倒序(最近下载的在最上面); TimeText 是同格式字符串, 直接倒序排即可
            foreach (var e in list.OrderByDescending(x => x.TimeText)) Items.Add(e);

            SyncPausedDownloads();

            Summary = list.Count == 0
                ? "还没有离线缓存"
                : $"{list.Count} 个文件 · 共 {FormatSize(total)}";
            OnPropertyChanged(nameof(HasItems));
        }
        catch (Exception ex)
        {
            Error = "读取缓存目录失败: " + ex.Message;
        }
        finally
        {
            Loading = false;
            RaiseEmpty();
        }
    }

    /// <summary>
    /// 把队列里"已暂停/失败"的任务列出来(2026-12-13)。
    /// 它们只有 .part 断点, 不会出现在已完成文件列表里, 所以单独一块, 带「继续」入口。
    /// </summary>
    private void SyncPausedDownloads()
    {
        PausedDownloads.Clear();
        try
        {
            foreach (var task in DownloadQueueStore.Instance.Snapshot())
            {
                if (task.State is not (DownloadTaskState.Paused or DownloadTaskState.Failed)) continue;
                var title = string.IsNullOrWhiteSpace(task.Title) ? task.Bvid : task.Title;
                if (!string.IsNullOrWhiteSpace(task.PartTitle))
                    title += $" - P{task.EpisodeIndex} {task.PartTitle}";
                PausedDownloads.Add(new CacheEntry
                {
                    FilePath = task.TargetPath,
                    Name = title,
                    Title = title,
                    SizeText = task.Bytes > 0 ? $"已下 {FormatSize(task.Bytes)}" : "尚未开始",
                    TimeText = "",
                    Bytes = task.Bytes,
                    Cover = task.Cover,
                    QualityText = task.QualityLabel,
                    AudioText = AudioPreference.ShortLabelOf(task.AudioTier),
                    TaskId = task.Id,
                    CanResume = true
                });
            }
        }
        catch
        {
            // 队列读不出来只是少显示一块, 不影响已完成列表
        }
        RaiseEmpty();
    }

    private static (List<CacheEntry> items, long total) ScanDir()
    {
        var result = new List<CacheEntry>();
        long total = 0;
        try
        {
            var dir = AppPaths.DownloadDir;
            if (!Directory.Exists(dir)) return (result, 0);

            // 队列快照只取一次: 每条文件都调 Snapshot() 会随文件数平方增长
            var tasks = DownloadQueueStore.Instance.Snapshot();

            foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
            {
                if (Array.IndexOf(MediaExts, f.Extension.ToLowerInvariant()) < 0) continue;
                // 下载中途的 .part 文件不该出现在列表里
                if (f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                // 分轨任务的音轨(.audio.m4s)只是视频的伴随轨, 不单独成条
                if (f.Name.EndsWith(".audio.m4s", StringComparison.OrdinalIgnoreCase)) continue;

                // 下载时记下的元数据: 封面 / 清晰度 / 时长。旧文件没有记录 → 空串, 界面显示占位图。
                var meta = Svc.DownloadedVideos.TryGet(f.FullName);
                // 分轨任务的视频文件是 .video.m4s, 展示名要去掉这个后缀
                var displayName = Path.GetFileNameWithoutExtension(f.Name);
                if (displayName.EndsWith(".video", StringComparison.OrdinalIgnoreCase))
                    displayName = displayName[..^6];

                // 有暂停/失败的记录时, 卡片上给「继续」入口(已完成项不再显示该入口)
                var task = tasks.FirstOrDefault(t =>
                    t.Cid > 0 &&
                    t.State is DownloadTaskState.Paused or DownloadTaskState.Failed &&
                    string.Equals(t.TargetPath, f.FullName, StringComparison.OrdinalIgnoreCase));
                var resumable = task is
                {
                    State: DownloadTaskState.Paused or DownloadTaskState.Failed
                };

                result.Add(new CacheEntry
                {
                    FilePath = f.FullName,
                    Name = displayName,
                    Title = string.IsNullOrWhiteSpace(meta?.Title)
                        ? displayName
                        : meta!.Title,
                    Bytes = f.Length,
                    SizeText = FormatSize(f.Length),
                    TimeText = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                    // ★ 封面用下载记录里的**远端地址**: CoverLoader 只认 http(s),
                    //   本地 sidecar 路径贴上去会走网络下载而失败。
                    Cover = meta?.Cover ?? "",
                    QualityText = meta?.QualityLabel ?? "",
                    AudioText = meta?.AudioLabel ?? "",
                    HasExtras = !string.IsNullOrEmpty(meta?.DanmakuPath) ||
                                (meta?.SubtitlePaths?.Count ?? 0) > 0,
                    TaskId = task?.Id ?? "",
                    CanResume = resumable,
                    DurationText = meta is { DurationMs: > 0 }
                        ? VideoItem.FormatSeconds((int)Math.Round(meta.DurationMs / 1000.0))
                        : ""
                });
                total += f.Length;
            }
        }
        catch
        {
            // 目录不可读时返回已经扫到的部分, 不把整页打成错误
        }
        return (result, total);
    }

    private void Play(CacheEntry entry)
    {
        if (entry == null) return;
        if (!File.Exists(entry.FilePath))
        {
            Svc.Toast.Show("文件已不存在, 可能被移动或删除了");
            _ = LoadAsync();
            return;
        }
        // 走播放器窗口的本地播放分支(不查接口), 并带上随包弹幕/字幕/分轨音轨(2026-12-13)
        Svc.Player.PlayDownloadedFile(entry.FilePath, entry.Name);
    }

    private void Delete(CacheEntry entry)
    {
        if (entry == null) return;
        if (!ConfirmDialog.Show(
                $"确定要删除这个离线文件吗?\n\n{entry.Name}\n{entry.SizeText}",
                "删除离线文件", "删除"))
            return;

        try
        {
            File.Delete(entry.FilePath);
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("删除失败: " + ex.Message);
            return;
        }

        // 文件没了, 对应的封面记录也一并清掉(否则 downloads.json 会越积越多),
        // 并顺手清理随包弹幕/字幕/封面与分轨音轨(2026-12-13)
        Svc.DownloadedVideos.DeleteSidecars(entry.FilePath);
        Svc.DownloadedVideos.Remove(entry.FilePath);
        if (!string.IsNullOrEmpty(entry.TaskId)) DownloadQueueStore.Instance.Remove(entry.TaskId);

        Items.Remove(entry);
        UpdateSummary();
        Svc.Toast.Show("已删除");
    }

    private void UpdateSummary()
    {
        var total = Items.Sum(x => x.Bytes);
        Summary = Items.Count == 0
            ? "还没有离线缓存"
            : $"{Items.Count} 个文件 · 共 {FormatSize(total)}";
        RaiseEmpty();
    }

    private static void RevealInExplorer(string path)
    {
        try
        {
            // /select 让资源管理器直接定位到这个文件, 比只打开目录更好找
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开文件夹失败: " + ex.Message);
        }
    }

    private void OpenFolder()
    {
        try
        {
            var dir = AppPaths.DownloadDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开文件夹失败: " + ex.Message);
        }
    }

    private static string FormatSize(long bytes) => ByteSize.Format(bytes);
}
