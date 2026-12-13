using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 离线缓存页: 管理下载目录里的视频文件(在应用内播放 / 打开所在位置 / 删除)。
/// </summary>
public partial class CachePage : UserControl
{
    private CacheViewModel? Vm => DataContext as CacheViewModel;

    public CachePage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        // 页面常驻 PageLayer、切回来时不一定再发 ScrollChanged —— 按当前偏移补一次工具列状态
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) BtnTopRefresh.UpdateForOffset(PageScroll);
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        // 每次进入都重扫一遍: 用户很可能刚在别处下载完/删掉了文件, 缓存列表必须反映磁盘现状。
        // 防重入交给 VM 自己的 Loading 哨兵。
        await Vm.LoadAsync();
    }

    /// <summary>工具列二合一按钮: 顶部 = 重新扫描缓存目录, 下滑 = 回到顶部。</summary>
    private void OnTopRefreshClick(object sender, RoutedEventArgs e)
    {
        if (BtnTopRefresh.ShowsBackToTop)
        {
            PageScroll.ScrollToTop();
            return;
        }

        if (Vm?.RefreshCommand.CanExecute(null) == true) Vm.RefreshCommand.Execute(null);
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer sv) BtnTopRefresh.UpdateForOffset(sv);
    }

    /// <summary>
    /// 右下角工具列的返回按钮: 回"上一级"。
    /// 目标与鼠标侧键 / Esc 一致(见 MainViewModel.ResolveBackTarget): 有来源页就回来源页,
    /// 没有才回到入口页「我的」。
    /// ★ 走 GoBackFromChild 而不是 Navigate: 这样刚离开的本页会进前进栈, 侧键前进能回来。
    /// </summary>
    private void OnBackToMineClick(object sender, RoutedEventArgs e)
        => App.MainVm.GoBackFromChild(PageKey.Cache);

    /// <summary>点空白处也能播(整行可点), 但按到按钮上时不重复触发</summary>
    private void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.OriginalSource is DependencyObject d && VisualTreeUtil.FindAncestor<Button>(d) != null) return;
        if ((sender as FrameworkElement)?.DataContext is CacheEntry entry)
            Vm?.PlayCommand.Execute(entry);
    }

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CacheEntry entry)
            Vm?.PlayCommand.Execute(entry);
    }

    private void OnRevealClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CacheEntry entry)
            Vm?.RevealCommand.Execute(entry);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CacheEntry entry)
            Vm?.DeleteCommand.Execute(entry);
    }

    /// <summary>
    /// 「中断下载」(2026-12-04): 取这一行的 ActiveDownloadItem 交给 VM。
    /// ★ 确认对话框在 VM 里弹 —— 这里只做转发, 与播放/删除的写法保持一致。
    /// </summary>
    private void OnCancelDownloadClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ActiveDownloadItem item)
            Vm?.CancelDownloadCommand.Execute(item);
    }

    /// <summary>「暂停」(2026-12-13): 保留断点, 可在离线页继续。</summary>
    private void OnPauseDownloadClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ActiveDownloadItem item)
            Vm?.PauseDownloadCommand.Execute(item);
    }

    /// <summary>「继续下载」: 已暂停/失败的任务从断点续传。</summary>
    private void OnResumeDownloadClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CacheEntry entry)
            Vm?.ResumeDownloadCommand.Execute(entry);
    }

    /// <summary>「放弃」: 删断点文件与队列记录。</summary>
    private void OnDiscardDownloadClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CacheEntry entry)
            Vm?.DiscardDownloadCommand.Execute(entry);
    }
}
