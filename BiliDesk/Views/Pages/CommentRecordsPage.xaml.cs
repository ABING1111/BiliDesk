using System.Windows;
using System.Windows.Controls;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>「评论记录」页: 标题与记录列表由 CommentRecordsPage.xaml 定义, 这里只接返回与刷新。</summary>
public partial class CommentRecordsPage : UserControl
{
    public CommentRecordsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as CommentRecordsViewModel)?.Refresh();
    }

    private void OnBackToMineClick(object sender, RoutedEventArgs e)
        => App.MainVm.GoBackFromChild(PageKey.CommentRecords);
}
