using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 「我的」页: 资料卡(头像/昵称/硬币经验/统计/快捷入口) + 我的收藏(收藏夹卡片墙)。
/// 页面实例被 MainWindow 缓存, 每次切进来 Loaded 都会重拉一次数据 ——
/// 硬币/经验/粉丝这类数字过期了看着难受, 而且本页请求量小, 重拉没有成本压力。
/// 卡片墙的列宽/封面尺寸交给 CardWall(与首页卡片墙同一套), 本页不再自己算快捷入口落位。
/// </summary>
public partial class MinePage : UserControl, IRefreshable
{
    private MineViewModel? Vm => DataContext as MineViewModel;

    public MinePage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (Vm != null) await Vm.LoadAsync();
        };
    }

    // ---- 快捷入口(直接走主导航, 与首页右上浮层同一套) ----

    private void OnOpenCacheClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.Cache);

    private void OnOpenHistoryClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.History);

    /// <summary>快捷入口「我的订阅」: 进订阅页(追番/追剧/订阅的合集)。</summary>
    private void OnOpenSubscriptionClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.Subscription);

    private void OnOpenFavoritesClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.Favorites);

    private void OnOpenWatchLaterClick(object sender, RoutedEventArgs e)
        => App.MainVm.Navigate(PageKey.WatchLater);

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

    /// <summary>「切换账号」按钮: 打开主窗口级的账号面板(遮罩要盖住左侧导航, 所以挂在 MainWindow 上)。</summary>
    private void OnSwitchAccountClick(object sender, RoutedEventArgs e)
        => App.MainVm.OpenAccountSwitcher();

    /// <summary>刷新收藏夹。必须 force —— 收藏夹默认只在第一次进本页时拉一次
    /// (见 MineViewModel._foldersLoaded 的说明), 不强制刷新的话这个按钮会"点了没反应"。</summary>
    private void OnRefreshFoldersClick(object sender, RoutedEventArgs e)
    {
        if (Vm != null) _ = Vm.LoadFoldersAsync(force: true);
    }

    /// <summary>F5: 刷新收藏夹(与右上角刷新按钮同一条路径, 强制拉取)。</summary>
    public void Refresh() => OnRefreshFoldersClick(this, new RoutedEventArgs());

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
