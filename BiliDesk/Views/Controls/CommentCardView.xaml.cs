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
/// 弹出式评论卡片的宿主回调。由播放器 / 消息页实现 —— 卡片本身不碰网络/登录,
/// 所有操作都回到宿主既有的评论逻辑里执行(单一事实来源)。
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

    /// <summary>
    /// 是否支持"卡片内联回复"(2026-12-04)。
    /// · 消息页卡片 = true: 点「回复」在卡片里展开输入框直接发；
    /// · 播放器卡片 = false: 保持原行为(交回右栏评论详情输入)。
    /// </summary>
    bool SupportsInlineReply { get; }

    /// <summary>是否显示「打开出处」按钮(消息页卡片 = true; 播放器卡片不显示)。</summary>
    bool SupportsOpenSource { get; }

    /// <summary>
    /// 是否支持"点击评论正文里的空降时间点跳转"(2026-12-12)。
    /// · 播放器卡片 = true: 卡片盖在播放器上, 点了直接 seek;
    /// · 消息页卡片 = false: 那里没有正在播放的视频, 时间点保持普通文字。
    /// </summary>
    bool SupportsTimestampSeek { get; }

    /// <summary>跳到视频的指定位置(卡片里点空降时间点时用)。</summary>
    void SeekToTimestamp(long milliseconds);

    /// <summary>在卡片里直接发表一条回复。返回成功/失败原因。</summary>
    Task<(bool ok, string? err)> PostReplyAsync(CommentItem target, string text);

    /// <summary>打开这条评论的出处(视频/动态), 并定位/高亮到该条评论。</summary>
    void OpenSource(CommentItem item);
}

/// <summary>
/// 单条评论的「图文动态式」弹出卡片内容(见 XAML 头部说明)。
/// 楼中楼与右栏"评论详情"一致: 卡片里保持展开(自动补全若干页), 而不是只露预览条。
/// 这里只负责绑数据、转发操作给宿主。
/// </summary>
public partial class CommentCardView : UserControl
{
    private ICommentCardHost? _host;

    /// <summary>宿主(播放器 / 消息页)。由窗口在创建时注入。</summary>
    public ICommentCardHost? Host
    {
        get => _host;
        set
        {
            _host = value;
            ApplyHostCapabilities();
        }
    }

    /// <summary>当前展示的评论(供宿主判断卡片是否还显示着某条)。</summary>
    public CommentItem? Comment { get; private set; }

    /// <summary>内联回复当前指向的那条(点「回复」时记下)。</summary>
    private CommentItem? _inlineReplyTarget;

    public CommentCardView()
    {
        InitializeComponent();
    }

    /// <summary>按宿主能力决定「打开出处」按钮与内联回复框是否可用。</summary>
    private void ApplyHostCapabilities()
    {
        if (BtnOpenSource != null)
            BtnOpenSource.Visibility = _host?.SupportsOpenSource == true
                ? Visibility.Visible : Visibility.Collapsed;
        if (ReplyComposer != null && _host?.SupportsInlineReply != true)
            ReplyComposer.Visibility = Visibility.Collapsed;

        // ★ 空降时间点(2026-12-12): 只有宿主能跳转时才画成链接。这里是**可继承**属性,
        //   设一次就覆盖卡片正文与楼中楼里由模板生成的全部 CommentText。
        CommentText.SetShowTimestamps(this, _host?.SupportsTimestampSeek == true);
    }

    /// <summary>绑定一条评论并把图片网格填好。</summary>
    public void SetComment(CommentItem? comment)
    {
        Comment = comment;
        DataContext = comment;

        // 换一条评论: 收起内联回复框, 清空草稿与回复目标, 免得上一条的内容带过来
        _inlineReplyTarget = null;
        if (ReplyComposer != null) ReplyComposer.Visibility = Visibility.Collapsed;
        if (ReplyToLabel != null) ReplyToLabel.Visibility = Visibility.Collapsed;
        ReplyInput?.Clear();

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

    /// <summary>
    /// 点「回复」:
    /// · 宿主支持内联回复(消息页) → 在卡片里展开输入框并聚焦;
    /// · 否则(播放器) → 交回宿主(右栏评论详情)。
    /// </summary>
    private void OnReplyClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { } c) return;

        if (!Host.SupportsInlineReply)
        {
            Host.Reply(c);
            return;
        }

        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再回复");
            return;
        }

        _inlineReplyTarget = c;
        ReplyToLabel.Text = "回复 @" + c.UserName;
        ReplyToLabel.Visibility = Visibility.Visible;
        ReplyComposer.Visibility = Visibility.Visible;
        ReplyInput.Focus();
        ReplyInput.CaretIndex = ReplyInput.Text?.Length ?? 0;
    }

    /// <summary>点「打开出处」→ 宿主负责打开来源并定位高亮到这条评论。</summary>
    private void OnOpenSourceClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { } c) return;
        Host.OpenSource(c);
    }

    /// <summary>卡片内联回复: 发表到宿主给的评论区。</summary>
    private async void OnInlineReplySend(object sender, RoutedEventArgs e)
    {
        if (Host == null) return;
        var target = _inlineReplyTarget ?? Current;
        if (target == null) return;

        var text = (ReplyInput.Text ?? "").Trim();
        if (text.Length == 0) return;

        ReplySendButton.IsEnabled = false;
        try
        {
            var (ok, err) = await Host.PostReplyAsync(target, text);
            if (ok)
            {
                ReplyInput.Clear();
                ReplyComposer.Visibility = Visibility.Collapsed;
                ReplyToLabel.Visibility = Visibility.Collapsed;
                _inlineReplyTarget = null;
                Svc.Toast.Show("回复已发布");
            }
            else
            {
                Svc.Toast.Show(err ?? "回复失败");
            }
        }
        finally
        {
            ReplySendButton.IsEnabled = true;
        }
    }

    private async void OnShowMoreRepliesClick(object sender, RoutedEventArgs e)
    {
        if (Host == null || Current is not { } c) return;
        await Host.ShowMoreRepliesAsync(c);
    }

    private void OnAvatarClick(object sender, MouseButtonEventArgs e)
    {
        if (Host == null || TargetOf(sender) is not { Mid: > 0 } c) return;
        // 跳主页后卡片必须自己关掉: 卡片是独立顶层窗, 不关会一直盖在刚打开的主页上
        var host = Host;
        host.OpenUserSpace(c.Mid);
        host.CloseCard();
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
