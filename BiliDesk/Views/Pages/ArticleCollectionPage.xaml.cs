using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>文集页: 文集信息 + 专栏列表。</summary>
public partial class ArticleCollectionPage : UserControl, IRefreshable
{
    private readonly ArticleCollectionViewModel _vm;

    public ArticleCollectionPage(long collectionId)
    {
        InitializeComponent();
        _vm = new ArticleCollectionViewModel(collectionId);
        DataContext = _vm;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _ = _vm.LoadAsync();
    }

    public void Refresh() => _ = _vm.LoadAsync();

    private void OnEntryClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ArticleCollectionEntry entry) return;
        if (string.IsNullOrEmpty(entry.ArticleId)) return;
        e.Handled = true;
        new NavigationDispatcher(Window.GetWindow(this)).OpenArticle(entry.ArticleId, entry.Title);
    }

    private void OnAuthorClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.AuthorMid <= 0) return;
        e.Handled = true;
        new NavigationDispatcher(Window.GetWindow(this)).OpenUserSpace(_vm.AuthorMid.ToString());
    }
}
