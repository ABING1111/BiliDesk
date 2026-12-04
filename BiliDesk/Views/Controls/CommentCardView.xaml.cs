using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 弹出式评论卡片的宿主回调。由播放器实现 —— 卡片本身不碰网络/登录,
/// 所有操作都回到播放器既有的评论区逻辑里执行(单一事实来源)。
/// </summary>
public interface ICommentCardHost
{
    Task ToggleLikeAsync(CommentItem item);
    Task ToggleDislikeAsync(CommentItem item);
    Task DeleteAsync(CommentItem item);

    /// <summary>卡片里点「展开更多回复」: 补下一页楼中楼(与右栏详情同一套加载)。</summary>
    Task ShowMoreRepliesAsync(CommentItem item);

    void Reply(CommentItem item);
    void CloseCard();
    void OpenUserSpace(long mid);
}

/// <summary>
/// 单条评论的「图文动态式」弹出卡片内容(见 XAML 头部说明)。
/// 楼中楼与右栏"评论详情"一致: 卡片里保持展开(自动补全若干页), 而不是只露预览条。
/// 这里只负责绑数据、转发操作给宿主。
/// </summary>
public partial class CommentCardView : UserControl
{
    /// <summary>宿主(播放器)。由窗口在创建时注入。</summary>
    public ICommentCardHost? Host { get; set; }

    /// <summary>当前展示的评论(供宿主判断卡片是否还显示着某条)。</summary>
    public CommentItem? Comment { get; private set; }

    public CommentCardView()
    {
        InitializeComponent();
    }

    /// <summary>绑定一条评论并把图片网格填好。</summary>
    public void SetComment(CommentItem? comment)
    {
        Comment = comment;
        DataContext = comment;

        if (comment == null)
        {
            ImageGrid.ItemsSource = null;
            ImageGrid.Visibility = Visibility.Collapsed;
            return;
        }

        comment.IsLoadingReplies = false;
        var images = CommentCardImages.ToDynamicImages(comment.Pictures);
        ImageGrid.ItemsSource = images;
        ImageGrid.Visibility = images.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private CommentItem? Current => Comment ?? DataContext as CommentItem;

    /// <summary>按钮/头像的操作对象: 顶层按钮取卡片评论, 楼中楼里的按钮取那条回复。</summary>
    private CommentItem? TargetOf(object sender)
        => (sender as FrameworkElement)?.DataContext as CommentItem ?? Current;

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { } c) return;
        await Host.ToggleLikeAsync(c);
    }

    private async void OnDislikeClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { } c) return;
        await Host.ToggleDislikeAsync(c);
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { } c) return;
        await Host.DeleteAsync(c);
    }

    private void OnReplyClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { } c) return;
        Host.Reply(c);
    }

    private async void OnShowMoreRepliesClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || Current is not { } c) return;
        await Host.ShowMoreRepliesAsync(c);
    }

    private void OnAvatarClick(object sender, MouseButtonEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { Mid: > 0 } c) return;
        Host.OpenUserSpace(c.Mid);
    }

    /// <summary>点回复里的图片 → 打开大图预览(传整条回复的图, 可左右翻)。</summary>
    private void OnReplyPictureClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CommentPicture pic) return;

        var list = VisualTreeUtil.FindAncestor<ItemsControl>(
            sender as DependencyObject, ic => ic.DataContext is CommentItem);
        if (list?.DataContext is CommentItem c && c.Pictures.Count > 0)
        {
            var urls = new List<string>(c.Pictures.Count);
            foreach (var p in c.Pictures) urls.Add(p.Url);
            MediaActions.ShowImage(urls, c.Pictures.IndexOf(pic), "评论图片", Window.GetWindow(this));
            return;
        }

        MediaActions.ShowImage(pic.Url, "评论图片", Window.GetWindow(this));
    }
}
