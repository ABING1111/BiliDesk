using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using BiliDesk.Services;
using BiliDesk.Views.Windows;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 右上角的下载进度条(2026-11-04, issue #38)。
///
/// 状态全部来自 <see cref="Svc.DownloadProgress"/>; 本控件只做三件事:
///   1. 订阅进度变化, 把合并后的文案贴到 TextBlock;
///   2. 管理"出现/消失"的透明度 —— **只在从无到有时淡入**;
///   3. 提供「终止」入口(2026-12-05), 把取消请求转给 DownloadProgressService.Job。
///
/// ★ 关键: 后续每一条进度更新都只换文字, 绝不重播淡入。
///   以前 Toast 每次 Show 都从透明度 0 淡到 1, 进度一刷新就黑一下,
///   用户看到的就是"每 1% 闪烁"。这里的更新必须是完全静态的。
///
/// ★ 订阅挂在 Loaded/Unloaded 上: 播放器窗口会反复开关, 不摘事件会一直把旧窗口
///   留在 DownloadProgressService.Changed 的调用列表里(窗口关不掉 / 内存泄漏)。
///
/// ★★ 命中测试(2026-12-05 加终止按钮时重做):
///   以前整个控件 IsHitTestVisible=False(纯展示)。现在只有**按钮**可点,
///   底板与文字仍然穿透 —— 这块提示浮在播放器视频上, 若整块可点,
///   用户在它底下拖进度条/点暂停就会被吞掉。
/// </summary>
public partial class DownloadProgressBanner : UserControl
{
    private bool _subscribed;
    private bool _hiding;

    public DownloadProgressBanner()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed) return;
        _subscribed = true;
        Svc.DownloadProgress.Changed += OnChanged;
        // 窗口是在下载途中打开的(比如播放器): 立刻把当前进度补上。
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed) return;
        _subscribed = false;
        Svc.DownloadProgress.Changed -= OnChanged;
    }

    private void OnChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            // 下载可能在后台线程上报; 所有 UI 更新统一回 Dispatcher。
            Dispatcher.BeginInvoke(new Action(Refresh));
            return;
        }
        Refresh();
    }

    private void Refresh()
    {
        if (!_subscribed) return;   // 已卸载(窗口关闭)后才到达的排队回调, 直接丢掉

        var summary = Svc.DownloadProgress.Summary;
        if (summary.Length == 0)
        {
            // 没有任务了: 淡出后折叠。已经是隐藏/正在淡出时什么都不用做。
            if (Visibility != Visibility.Visible || _hiding) return;
            _hiding = true;
            Fade(0, 160, () =>
            {
                if (!_hiding) return;   // 淡出期间又开了新下载 → 别把它折叠掉
                Visibility = Visibility.Collapsed;
                _hiding = false;
            });
            return;
        }

        var wasHiding = _hiding;
        _hiding = false;
        Text.Text = summary;
        RefreshCancelButton();

        if (Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
            Fade(1, 180);   // 只有"从无到有"这一次淡入
        }
        else if (wasHiding)
        {
            // 淡出中途又来了新下载: 撤掉淡出, 直接把透明度拉回 1。
            // ★ 只有 wasHiding 才动透明度 —— 普通进度更新(包括正在淡入时)一律不碰,
            //   否则刚淡入 50ms 就被第二条进度打断, 等于没有淡入。
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
        }
    }

    /// <summary>
    /// 「终止」按钮的可用性。
    /// 所有任务都已在中断中(或刚结束)时置灰 —— 否则用户会对着一个点了没反应的按钮猛戳。
    /// </summary>
    private void RefreshCancelButton()
    {
        var jobs = Svc.DownloadProgress.Snapshot();
        var canCancel = jobs.Any(j => j.CanCancel);
        if (CancelButton.IsEnabled != canCancel) CancelButton.IsEnabled = canCancel;

        // 多个任务时 ToolTip 说明"会列出全部任务", 单个时直接说终止哪一个
        var tip = jobs.Count > 1
            ? $"终止下载({jobs.Count} 个任务)"
            : jobs.Count == 1
                ? $"终止下载: {jobs[0].Title}"
                : "终止下载";
        if (!Equals(CancelButton.ToolTip, tip)) CancelButton.ToolTip = tip;
    }

    /// <summary>
    /// 点「终止」。
    ///
    /// · 只有一个任务: 直接确认 → 取消;
    /// · 多个任务: 弹一个小菜单让用户挑(或"全部终止")。
    ///   ★ 不能默认"全杀": 用户可能只想停掉刚才误点的那一个。
    /// </summary>
    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        var jobs = Svc.DownloadProgress.Snapshot().Where(j => j.CanCancel).ToList();
        if (jobs.Count == 0) return;

        if (jobs.Count == 1)
        {
            RequestCancel(jobs[0]);
            return;
        }

        ShowCancelMenu(jobs);
    }

    /// <summary>多任务时的选择菜单: 一条任务一项 + 分隔线 + 「全部终止」。</summary>
    private void ShowCancelMenu(IReadOnlyList<DownloadProgressService.Job> jobs)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = CancelButton,
            Placement = PlacementMode.Bottom,
        };

        foreach (var job in jobs)
        {
            var item = new MenuItem
            {
                // 标题可能很长, 截断交给 ToolTip 兜底(菜单项本身不折行)
                Header = string.IsNullOrWhiteSpace(job.Title) ? "未命名任务" : job.Title,
                ToolTip = job.Title,
            };
            var captured = job;
            item.Click += (_, _) => RequestCancel(captured);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var all = new MenuItem { Header = $"全部终止({jobs.Count} 个)" };
        all.Click += (_, _) => RequestCancelAll(jobs);
        menu.Items.Add(all);

        menu.IsOpen = true;
    }

    /// <summary>确认后取消单个任务。确认框的 owner 用**本控件所在窗口** —— 播放器里点终止时,
    /// 对话框要盖在播放器上, 而不是跑到主窗口去。</summary>
    private void RequestCancel(DownloadProgressService.Job job)
    {
        if (!job.CanCancel) return;

        var title = string.IsNullOrWhiteSpace(job.Title) ? "这个任务" : job.Title;
        if (!ConfirmDialog.Show(
                $"确定要终止下载吗?\n\n{title}\n已下载的部分会被删除。",
                "终止下载", "终止", owner: Window.GetWindow(this)))
            return;

        try
        {
            job.Cancel();
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>「全部终止」: 只确认一次, 然后逐个取消。</summary>
    private void RequestCancelAll(IReadOnlyList<DownloadProgressService.Job> jobs)
    {
        if (!ConfirmDialog.Show(
                $"确定要终止全部 {jobs.Count} 个下载吗?\n\n已下载的部分都会被删除。",
                "终止全部下载", "全部终止", owner: Window.GetWindow(this)))
            return;

        foreach (var job in jobs)
        {
            try { job.Cancel(); }
            catch (Exception ex) { App.ReportError(ex); }
        }
    }

    /// <summary>
    /// 透明度动画。基值先设成终值 + FillBehavior.Stop: 动画结束后落回终值,
    /// 不会出现"淡出结束时闪回不透明"的一帧。
    /// </summary>
    private void Fade(double to, int milliseconds, Action? completed = null)
    {
        var from = Opacity;   // 读当前动画值: 淡出中途被新任务打断也能接着往上走
        BeginAnimation(OpacityProperty, null);
        Opacity = to;
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            FillBehavior = FillBehavior.Stop
        };
        if (completed != null) animation.Completed += (_, _) => completed();
        BeginAnimation(OpacityProperty, animation);
    }
}
