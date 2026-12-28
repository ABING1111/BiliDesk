using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 「我的」页: 上方资料卡固定不变(头像/昵称/硬币经验/统计/快捷入口),
/// 下方内容区默认是「我的收藏」卡片墙; 设置页「「我的」默认展示」(issue #206)可把它换成
/// 内嵌的观看记录 / 稍后再看 —— 内嵌时资料卡挂进子页滚动流顶部随内容一起滚走,
/// 页面仍只有一个滚动容器, 不套双层 ScrollViewer。
/// </summary>
public partial class MinePage : UserControl, IRefreshable
{
    private MineViewModel? Vm => DataContext as MineViewModel;

    private HistoryPage? _embeddedHistory;
    private WatchLaterPage? _embeddedWatchLater;

    public MinePage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += async (_, _) =>
        {
            ApplyDefaultSection();
            if (Vm != null) await Vm.LoadAsync();
        };
        // 页面常驻 MainWindow.PageLayer, 切页只切 Visibility(不会再发 Loaded):
        // 从设置页改完「默认展示」切回来时, 靠 IsVisibleChanged 立即换上新的下方内容。
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) ApplyDefaultSection();
        };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MineViewModel oldVm) oldVm.PropertyChanged -= OnVmPropertyChanged;
        if (e.NewValue is MineViewModel newVm) newVm.PropertyChanged += OnVmPropertyChanged;
        ApplyDefaultSection();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MineViewModel.IsLoggedIn)) ApplyDefaultSection();
    }

    /// <summary>安全换父容器(先摘后挂, 避免 WPF "元素已有父级" 异常)。</summary>
    private static void Reparent(FrameworkElement child, Panel newParent, int index = -1)
    {
        if (ReferenceEquals(child.Parent, newParent) && (index < 0 || newParent.Children.IndexOf(child) == index))
            return;
        if (child.Parent is Panel oldParent) oldParent.Children.Remove(child);
        if (index >= 0) newParent.Children.Insert(index, child);
        else newParent.Children.Add(child);
    }

    private void ApplyDefaultSection()
    {
        if (HeaderCard == null || EmbeddedSectionHost == null || CommonToolGroup == null || PageHeaderToolHost == null) return;

        var section = MineSectionPreference.Normalize(Svc.Settings.MineDefaultPage);
        ApplyQuickEntries(section);
        // 未登录时统一走整页的「去登录」引导(它的 Visibility 由 XAML 的 IsLoggedIn 绑定管)
        if (Vm is not { IsLoggedIn: true } || section == MineSectionPreference.DefaultId)
        {
            // 先清空子页里的挂载, 再把资料卡与通用工具组放回原位置
            _embeddedHistory?.SetEmbeddedHeader(null);
            _embeddedWatchLater?.SetEmbeddedHeader(null);
            Reparent(HeaderCard, PageBody, 0);
            Reparent(CommonToolGroup, FolderToolPanel, 0);

            EmbeddedSectionHost.Visibility = Visibility.Collapsed;
            FavSectionScroll.Visibility = Vm is { IsLoggedIn: true }
                ? Visibility.Visible
                : Visibility.Collapsed;
            return;
        }

        EnsureEmbeddedPagesCreated();
        var showHistory = section == MineSectionPreference.HistoryId;
        // 资料卡挂进当前子页滚动流顶部随内容滚走; 通用工具组放到顶部标题行右侧常驻可点
        Reparent(CommonToolGroup, PageHeaderToolHost);
        _embeddedWatchLater?.SetEmbeddedHeader(showHistory ? null : HeaderCard);
        _embeddedHistory?.SetEmbeddedHeader(showHistory ? HeaderCard : null);

        if (_embeddedHistory != null)
            _embeddedHistory.Visibility = showHistory ? Visibility.Visible : Visibility.Collapsed;
        if (_embeddedWatchLater != null)
            _embeddedWatchLater.Visibility = showHistory ? Visibility.Collapsed : Visibility.Visible;

        FavSectionScroll.Visibility = Visibility.Collapsed;
        EmbeddedSectionHost.Visibility = Visibility.Visible;
    }

    private void EnsureEmbeddedPagesCreated()
    {
        if (_embeddedHistory == null)
        {
            _embeddedHistory = new HistoryPage
            {
                DataContext = new HistoryViewModel(),
                EmbeddedInMine = true,
                Visibility = Visibility.Collapsed,
            };
            EmbeddedSectionHost.Children.Add(_embeddedHistory);
        }
        if (_embeddedWatchLater == null)
        {
            _embeddedWatchLater = new WatchLaterPage
            {
                DataContext = new WatchLaterViewModel(),
                EmbeddedInMine = true,
                Visibility = Visibility.Collapsed,
            };
            EmbeddedSectionHost.Children.Add(_embeddedWatchLater);
        }
    }

    /// <summary>
    /// 快捷入口去重让位: 哪一项已经在下方默认展示, 对应那一格就换成「我的收藏」(\uE735 星标, 与收藏页标题图标一致)。
    /// 位置保持不变: 观看记录在第 2 格让位, 稍后再看第 4 格让位, 互不串位。
    /// </summary>
    private void ApplyQuickEntries(string section)
    {
        if (QuickHistoryLabel == null || QuickWatchLaterLabel == null) return;

        var historyBelow = section == MineSectionPreference.HistoryId;
        QuickHistoryIcon.Text = historyBelow ? "\uE735" : "\uE81C";
        QuickHistoryLabel.Text = historyBelow ? "我的收藏" : "观看记录";
        QuickHistoryButton.ToolTip = historyBelow ? "打开我的收藏" : "打开观看记录";

        var laterBelow = section == MineSectionPreference.WatchLaterId;
        QuickWatchLaterIcon.Text = laterBelow ? "\uE735" : "\uE7C1";
        QuickWatchLaterLabel.Text = laterBelow ? "我的收藏" : "稍后再看";
        QuickWatchLaterButton.ToolTip = laterBelow ? "打开我的收藏" : "打开稍后再看";
    }

    // ---- 快捷入口(直接走主导航, 与首页右上浮层同一套) ----

    private void OnOpenCacheClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.Cache);

    private void OnOpenHistoryClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(
            MineSectionPreference.Normalize(Svc.Settings.MineDefaultPage) == MineSectionPreference.HistoryId
                ? PageKey.Favorites
                : PageKey.History);

    /// <summary>快捷入口「我的订阅」: 进订阅页(追番/追剧/订阅的合集)。</summary>
    private void OnOpenSubscriptionClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.Subscription);

    private void OnOpenFavoritesClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.Favorites);

    private void OnOpenWatchLaterClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(
            MineSectionPreference.Normalize(Svc.Settings.MineDefaultPage) == MineSectionPreference.WatchLaterId
                ? PageKey.Favorites
                : PageKey.WatchLater);

    private void OnOpenCommentRecordsClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.CommentRecords);

    private void OnToggleIncognitoClick(object sender, RoutedEventArgs e)
    {
        if (Svc.Incognito.IsActive)
        {
            Svc.Incognito.SetEnabled(false);
            Svc.Toast.Show("已退出无痕模式");
            return;
        }
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("登录后才能使用无痕模式");
            return;
        }
        AlignIncognitoPopupRight();
        IncognitoPopup.IsOpen = true;
    }

    /// <summary>
    /// 弹层默认与按钮「左缘」对齐; 无痕按钮靠右, 整块弹层会探出窗口右边。
    /// 打开前改成右缘对齐(按内容实测宽度算负偏移), 弹层始终落在窗内、贴着工具栏右端。
    /// </summary>
    private void AlignIncognitoPopupRight()
    {
        if (IncognitoPopup.Child is not FrameworkElement child) return;
        child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        IncognitoPopup.HorizontalOffset = IncognitoButton.ActualWidth - child.DesiredSize.Width;
    }

    private void OnIncognitoTempClick(object sender, RoutedEventArgs e)
    {
        IncognitoPopup.IsOpen = false;
        Svc.Incognito.SetEnabled(true, permanent: false);
        Svc.Toast.Show("已进入无痕模式（仅本次）");
    }

    private void OnIncognitoPermanentClick(object sender, RoutedEventArgs e)
    {
        IncognitoPopup.IsOpen = false;
        Svc.Incognito.SetEnabled(true, permanent: true);
        Svc.Toast.Show("已进入无痕模式（已保存为永久）");
    }

    /// <summary>「切换账号」按钮: 打开主窗口级的账号面板(遮罩要盖住左侧侧栏, 所以挂在 MainWindow 上)。</summary>
    private void OnSwitchAccountClick(object sender, RoutedEventArgs e)
        => App.MainVm.OpenAccountSwitcher();

    /// <summary>刷新当前下方展示的内容: 收藏夹模式刷收藏夹, 内嵌子页模式走子页自己的刷新命令。</summary>
    private void RefreshCurrentSection()
    {
        if (EmbeddedSectionHost.Visibility == Visibility.Visible)
        {
            if (_embeddedHistory?.Visibility == Visibility.Visible &&
                _embeddedHistory.DataContext is HistoryViewModel hvm)
            {
                if (hvm.ReloadCommand.CanExecute(null)) hvm.ReloadCommand.Execute(null);
                return;
            }
            if (_embeddedWatchLater?.Visibility == Visibility.Visible &&
                _embeddedWatchLater.DataContext is WatchLaterViewModel wvm)
            {
                if (wvm.ReloadCommand.CanExecute(null)) wvm.ReloadCommand.Execute(null);
            }
            return;
        }
        OnRefreshFoldersClick(this, new RoutedEventArgs());
    }

    /// <summary>刷新收藏夹。必须 force —— 收藏夹默认只在第一次进本页时拉一次
    /// (见 MineViewModel._foldersLoaded 的说明), 不强制刷新的话这个按钮会"点了没反应"。</summary>
    private void OnRefreshFoldersClick(object sender, RoutedEventArgs e)
    {
        if (Vm != null) _ = Vm.LoadFoldersAsync(force: true);
    }

    /// <summary>F5: 刷新当前下方内容区(收藏夹 / 内嵌观看记录 / 内嵌稍后再看)。</summary>
    public void Refresh() => RefreshCurrentSection();

    /// <summary>独立播放器窗口关闭后补刷: 播放期间历史/稍后再看可能被改过。</summary>
    internal async Task RefreshOnReturnAsync()
    {
        if (EmbeddedSectionHost.Visibility != Visibility.Visible || !IsVisible) return;
        if (_embeddedHistory?.Visibility == Visibility.Visible)
            await _embeddedHistory.RefreshOnReturnAsync();
        else if (_embeddedWatchLater?.Visibility == Visibility.Visible)
            await _embeddedWatchLater.RefreshOnReturnAsync();
    }

    /// <summary>点收藏夹卡片 → 收藏页并选中那个夹(经 MainWindow.OpenFavFolder 落地)</summary>
    private void OnFolderClick(object sender, MouseButtonEventArgs e)
    {
        // 点在卡片右上角的「删除收藏夹」上时不要顺带打开收藏页:
        // Button 通常会吞掉鼠标事件, 但这里挂的是 MouseLeftButtonUp 手势, 再兜一层更稳。
        if (VisualTreeUtil.FindAncestor<Button>(e.OriginalSource as DependencyObject) != null) return;

        if (sender is FrameworkElement { DataContext: FavFolder folder })
            SvcWindow.Main?.OpenFavFolder(folder);
    }

    /// <summary>
    /// 卡片右上角的「删除收藏夹」: 交给 VM 命令(确认 → 接口 → 重拉卡片)。
    /// </summary>
    private void OnDeleteFolderClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: FavFolder folder } &&
            Vm?.DeleteFolderCommand is { } cmd && cmd.CanExecute(folder))
        {
            cmd.Execute(folder);
        }
    }
}
