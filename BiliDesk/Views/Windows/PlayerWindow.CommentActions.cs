using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Services.Playback;
using BiliDesk.Views.Controls;
using BiliDesk.Views.Windows;

namespace BiliDesk.Views;

public partial class PlayerWindow : PlayerSurface, ICommentCardHost
{
    // ------------------------------------------------------------ 头像跳转 / 踩 / 回复 / 详情页发表

    /// <summary>
    /// 点评论头像 → 进 TA 的个人主页。
    /// 走的是和"播放器里点 UP 主头像"完全相同的一条路(NavigationDispatcher):
    /// 在主窗口内容区盖一层带返回按钮的主页, 而不是另开独立窗口。
    /// </summary>
    private void OnCommentAvatarClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_closing || (sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        if (item.Mid <= 0)
        {
            // 极少数情况接口没给 mid(已注销账号等), 给个明确反馈而不是"点了没反应"
            Svc.Toast.Show("没拿到 TA 的 UID, 打不开主页");
            return;
        }
        new NavigationDispatcher(HostWindow).OpenUserSpace(item.Mid.ToString());
    }

    /// <summary>
    /// 点评论缩略图 → 看大图。
    /// DataContext 是 <see cref="CommentPicture"/>(模板直接绑图片项), 原图地址就在 Url 里。
    ///
    /// 把整条评论的图一起交给预览窗, 打开后能左右翻。
    /// 图片 Border 的 DataContext 是图片项, "这条评论"在包住它的 ItemsControl 上
    /// (CommentPicturesTemplate 里是 {Binding Pictures}) —— 沿可视树往上找即可。
    /// </summary>
    private void OnCommentPictureClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_closing || (sender as FrameworkElement)?.DataContext is not CommentPicture pic) return;

        var list = VisualTreeUtil.FindAncestor<ItemsControl>(
            sender as DependencyObject, ic => ic.DataContext is CommentItem);
        if (list?.DataContext is CommentItem c && c.Pictures.Count > 0)
        {
            var urls = new List<string>(c.Pictures.Count);
            foreach (var p in c.Pictures) urls.Add(p.Url);
            MediaActions.ShowImage(urls, c.Pictures.IndexOf(pic), title: "评论图片", owner: HostWindow);
            return;
        }

        MediaActions.ShowImage(pic.Url, title: "评论图片", owner: HostWindow);
    }

    /// <summary>
    /// 点"回复" → 打开详情页并把输入框切到"回复 @某人"模式。
    ///
    /// 线程根要分清两种情况: 在详情页里点某条回复 → 根是详情页的线程根;
    /// 在列表里点顶层评论 → 根就是它自己(发出去的是给楼主的第一层回复)。
    /// </summary>
    private void OnCommentReplyClick(object sender, RoutedEventArgs e)
    {
        if (_closing || (sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再回复");
            return;
        }
        var root = _detailThreadRoot != null && _detailThreadRoot.Replies.Contains(item)
            ? _detailThreadRoot
            : item;
        ShowCommentDetail(threadRoot: root, focus: root);
        // 点"回复"按钮就是要打字 → 弹出输入面板并抢焦点
        SetReplyTarget(item, focus: true, openPanel: true);
    }

    /// <summary>
    /// 把详情页输入框切到"回复 @XXX"模式(顶部冒出提示条, 发布时带 root/parent)。
    /// focus: 是否顺手把光标放进输入框 —— 点"回复"按钮时该给(接着就要打字),
    /// 进详情页时不给(一进门就抢焦点容易误触输入法)。
    /// openPanel: 是否弹出输入面板。
    /// 只有"点回复按钮"才弹 —— 进详情页只是切回复语义, 每次都弹面板是打扰(点进详情页多半只是想看回复)。
    /// </summary>
    private void SetReplyTarget(CommentItem target, bool focus = true, bool openPanel = false)
    {
        _replyTarget = target;
        if (CommentDetailReplyHint != null) CommentDetailReplyHint.Visibility = Visibility.Visible;
        if (CommentDetailReplyTarget != null) CommentDetailReplyTarget.Text = "回复 @" + target.UserName;
        // 面板要开着才能打字; focus=false(进详情页)时展开但不抢键盘焦点
        if (openPanel && !_composerOpen) OpenComposer();
        if (focus) CommentDraft?.Focus();
        // 提示文案("Enter 发表" → "Enter 发送回复")与按钮可用性都跟着回复目标变
        UpdateCommentComposer();
        UpdatePostCommentButton();
    }

    private void ClearReplyTarget()
    {
        _replyTarget = null;
        if (CommentDetailReplyHint != null) CommentDetailReplyHint.Visibility = Visibility.Collapsed;
        if (CommentDetailReplyTarget != null) CommentDetailReplyTarget.Text = "";
        // 退出回复态 → 提示文案要退回"Enter 发表"
        UpdateCommentComposer();
    }

    /// <summary>退出"回复 @某人"模式, 退回发表普通评论</summary>
    private void OnCommentReplyCancel(object sender, RoutedEventArgs e)
    {
        ClearReplyTarget();
        CommentDraft?.Focus();
        UpdatePostCommentButton();
    }


    /// <summary>重新拉一条线程的第一页回复(发表成功后调用)。失败就保持原样, 不清空已有内容。</summary>
    private async Task ReloadThreadRepliesAsync(CommentItem root)
    {
        try
        {
            var (_, _, list) = await Svc.Api.GetReplyRepliesAsync(_aid, root.Rpid, pn: 1, ps: 20, upperMid: _ownerMid);
            if (_closing || list.Count == 0) return;
            // 重拉只覆盖第一页: 页码复位, "展开更多"重新可用(已加载的第 2 页会被第一页取代)
            root.RepliesNextPage = 2;
            var seen = new HashSet<long>();
            var merged = new List<CommentItem>();
            foreach (var r in list)
                if (r.Rpid > 0 && seen.Add(r.Rpid)) merged.Add(r);
            root.Replies.Clear();
            foreach (var r in merged) root.Replies.Add(r);
            if (root.ReplyCount < root.Replies.Count) root.ReplyCount = root.Replies.Count;
            SortRepliesInPlace(root);
            root.SyncPreviewReplies();
            root.NotifyRepliesChanged();
        }
        catch (Exception ex)
        {
            // 重拉失败不影响"已发布成功"这个结论, 记日志即可
            App.ReportError(ex);
        }
    }

    /// <summary>
    /// 点"查看对话" → 定位到被回复的那条(滚进视野 + 闪两下)。
    /// 目标还没加载出来(楼中楼只内联了前几条)时给明确提示, 而不是静默无反应。
    /// </summary>
    private void OnViewConversationClick(object sender, RoutedEventArgs e)
    {
        if (_closing || (sender as FrameworkElement)?.DataContext is not CommentItem reply) return;
        var root = _detailThreadRoot;
        if (root == null || reply.ParentRpid <= 0) return;

        var parent = root.Replies.FirstOrDefault(r => r.Rpid == reply.ParentRpid);
        if (parent == null)
        {
            Svc.Toast.Show("被回复的那条还没加载, 先点下方\u201c展开更多回复\u201d");
            return;
        }
        if (DetailRepliesList?.ItemContainerGenerator.ContainerFromItem(parent) is not FrameworkElement fe) return;
        fe.BringIntoView();
        // 闪一下: 告诉用户"就是这一条", 不然滚过去了也对不上号
        var flash = new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(140))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(2)
        };
        fe.BeginAnimation(UIElement.OpacityProperty, flash);
    }

    private async void OnLoadMoreRepliesClick(object sender, RoutedEventArgs e)
    {
        if (_closing || _aid <= 0) return;
        if ((sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        if (item.Rpid <= 0 || item.IsLoadingReplies) return;

        item.IsLoadingReplies = true;
        try
        {
            var (_, _, more) = await Svc.Api.GetReplyRepliesAsync(_aid, item.Rpid, pn: item.RepliesNextPage, ps: 20, upperMid: _ownerMid);
            item.RepliesNextPage++;
            if (_closing) return;
            // 详情页已经关了(或换了一条线程): 不能再往这条线程里加回复 ——
            // 关闭时 TrimRepliesToPreview 已经把内存收回到预览量了。
            if (!IsCommentDetailOpen || !ReferenceEquals(_detailThreadRoot, item)) return;

            // 内联的那几条也在返回结果里, 用 rpid 去重再追加
            var seen = new HashSet<long>(item.Replies.Select(x => x.Rpid));
            foreach (var r in more)
                if (r.Rpid > 0 && seen.Add(r.Rpid)) item.Replies.Add(r);

            // 服务端也有取不全的情况(风控/已删除), 用实际条数收口,
            // 否则按钮会永远停在"展开 N 条回复"上点不动
            if (more.Count == 0 || item.Replies.Count >= item.ReplyCount)
                item.ReplyCount = item.Replies.Count;
            // 新补进来的一页按"当前排序"归位(接口固定按时间正序返回)
            SortRepliesInPlace(item);
            item.NotifyRepliesChanged();
        }
        finally
        {
            item.IsLoadingReplies = false;
        }
    }

    // ------------------------------------------------------------ 评论点赞

    /// <summary>
    /// 给一条评论点赞 / 取消点赞。
    ///
    /// 先乐观更新界面(数字立刻动), 请求失败再回滚 —— 点赞是高频小动作,
    /// 等一次网络往返再变数字会有明显的"点了没反应"感。
    /// LikeBusy 防连点: 连点会让 赞 / 取消 两个请求交叉, 服务端的最终状态就不确定了。
    /// </summary>
    private async void OnCommentLikeClick(object sender, RoutedEventArgs e)
    {
        if (_closing || _aid <= 0) return;
        if ((sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        await ToggleCommentLikeAsync(item);
    }

    /// <summary>给一条评论点赞 / 取消点赞(右栏评论区与弹出卡片共用同一份实现, 避免分叉)。</summary>
    private async Task ToggleCommentLikeAsync(CommentItem item)
    {
        if (_closing || _aid <= 0) return;
        if (item == null || item.Rpid <= 0 || item.LikeBusy) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再点赞");
            return;
        }

        var target = !item.IsLiked;
        var oldCount = item.LikeCount;
        // 服务端行为: 点赞成功会自动消掉踩 → 本地状态也要跟着互斥
        var wasDisliked = item.IsDisliked;

        item.LikeBusy = true;
        item.IsLiked = target;
        item.LikeCount = Math.Max(0, oldCount + (target ? 1 : -1));
        if (target) item.IsDisliked = false;
        try
        {
            var (ok, err) = await Svc.Api.CommentLikeAsync(_aid, item.Rpid, target);
            if (_closing) return;
            if (!ok)
            {
                // 回滚
                item.IsLiked = !target;
                item.LikeCount = oldCount;
                item.IsDisliked = wasDisliked;
                Svc.Toast.Show(err ?? "点赞失败");
            }
        }
        finally
        {
            item.LikeBusy = false;
        }
    }

    /// <summary>
    /// 点踩 / 取消点踩。与点赞对称(乐观更新 + 失败回滚), 区别是踩没有计数 ——
    /// 接口不下发 dislike 总数, 所以只有图标的状态变化。
    ///
    /// 踩走的是另一个接口(`/x/v2/reply/hate`), 不是点赞接口的 action=2 ——
    /// 发 action=2 给 /reply/action 服务端会回 "12011 不合法的赞或踩"。
    /// 两者在服务端互相覆盖(点踩成功会自动消掉赞), 所以本地状态也必须互斥。
    /// </summary>
    private async void OnCommentDislikeClick(object sender, RoutedEventArgs e)
    {
        if (_closing || _aid <= 0) return;
        if ((sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        await ToggleCommentDislikeAsync(item);
    }

    /// <summary>点踩 / 取消点踩(与 <see cref="ToggleCommentLikeAsync"/> 同一套乐观更新 + 回滚)。</summary>
    private async Task ToggleCommentDislikeAsync(CommentItem item)
    {
        if (_closing || _aid <= 0) return;
        if (item == null || item.Rpid <= 0 || item.LikeBusy) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再点踩");
            return;
        }

        var target = !item.IsDisliked;       // true = 现在要点踩
        var wasLiked = item.IsLiked;
        var oldCount = item.LikeCount;

        item.LikeBusy = true;
        item.IsDisliked = target;
        // 点踩会顶掉赞(服务端行为), 本地那个数字也要跟着减回去
        if (target && wasLiked)
        {
            item.IsLiked = false;
            item.LikeCount = Math.Max(0, oldCount - 1);
        }
        try
        {
            var (ok, err) = await Svc.Api.CommentDislikeAsync(_aid, item.Rpid, target);
            if (_closing) return;
            if (!ok)
            {
                item.IsDisliked = !target;
                if (target && wasLiked)
                {
                    item.IsLiked = true;
                    item.LikeCount = oldCount;
                }
                Svc.Toast.Show(err ?? "点踩失败");
            }
        }
        finally
        {
            item.LikeBusy = false;
        }
    }

    // ------------------------------------------------------------ 删除评论

    /// <summary>
    /// 点评论操作行里「回复」右侧的删除图标。
    ///
    /// 权限有两个来源(与 B 站 web 端一致):
    ///   · 评论是自己发的 —— 任何稿件下都能删;
    ///   · 自己是本视频的 UP 主 —— 能删自己视频下别人的评论(含楼中楼回复)。
    /// 入口显隐由 <see cref="CommentItem.CanDelete"/> 决定; 这里再判一次, 因为
    /// 模板可能被复用到别的数据上下文上, 不能只靠 XAML 的 Visibility。
    ///
    /// 删除是不可恢复的操作, 所以先弹确认框。成功后直接从本地集合里摘掉,
    /// 不整页重拉: 服务端主键已经失效, 本地移除的语义与重拉完全一致,
    /// 还不会打断用户的滚动位置。
    /// </summary>
    private async void OnCommentDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_closing || _aid <= 0) return;
        if ((sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        await DeleteCommentAsync(item);
    }

    /// <summary>删除一条评论(右栏与卡片共用)。dialogOwner: 从卡片发起时传卡片窗, 确认框才盖在卡片之上。</summary>
    private async Task DeleteCommentAsync(CommentItem item, Window? dialogOwner = null)
    {
        if (_closing || _aid <= 0) return;
        if (item == null || item.Rpid <= 0 || !item.CanDelete || item.DeleteBusy) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("请先登录后再删除评论");
            return;
        }

        var mine = item.SelfMid > 0 && item.Mid == item.SelfMid;
        var body = mine
            ? "确定删除这条评论吗？删除后无法恢复。"
            : "你是本视频的 UP 主，确定删除这条评论吗？删除后无法恢复。";
        if (!ConfirmDialog.Show(body, "删除评论", "删除", owner: dialogOwner ?? HostWindow)) return;

        var aidAtStart = _aid;
        item.DeleteBusy = true;
        try
        {
            var (ok, err) = await Svc.Api.DeleteCommentAsync(aidAtStart, item.Rpid);
            if (_closing) return;
            if (!ok)
            {
                Svc.Toast.Show(err ?? "删除评论失败");
                return;
            }
            // 请求期间用户可能已经换片: 旧视频的删除结果不能套到新列表上
            if (_aid != aidAtStart) return;
            RemoveDeletedComment(item);
            // 弹出的卡片正在展示这条 → 一并关掉, 免得残留一条已删除的内容
            if (ReferenceEquals(_commentCardWindow?.Comment, item)) CloseCommentCard();
            Svc.Toast.Show("评论已删除");
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            if (!_closing) Svc.Toast.Show("删除评论失败");
        }
        finally
        {
            item.DeleteBusy = false;
        }
    }

    /// <summary>
    /// 删除成功后把条目从本地界面摘掉(服务端已经删了, 这里只做同步)。
    ///
    /// 分两种情况:
    ///   · 楼中楼回复: 只在详情页里能点删除 —— 从线程根的 Replies 里移除,
    ///     同步预览、回复总数与详情卡片(删的正好是详情焦点时退回线程根);
    ///   · 顶层评论: 从根列表移除; 如果正开着它的详情页, 先退出详情再移除。
    ///
    /// 不调 LoadCommentsAsync(force:true): 那会重建整份集合、滚动位置跳回顶部,
    /// 而删除的语义只是"少一条", 本地摘掉即可。
    /// </summary>
    private void RemoveDeletedComment(CommentItem item)
    {
        if (item == null || item.Rpid <= 0) return;

        // ① 楼中楼回复(详情页): 线程根还在, 且这一条确实在它的回复集合里
        var root = _detailThreadRoot;
        if (root != null && !ReferenceEquals(root, item) && root.Replies.Remove(item))
        {
            if (root.ReplyCount > 0) root.ReplyCount--;
            // 列表页的楼中楼预览方框只放前 3 条: 删掉的若是其中一条, 要从后面补一条上来
            root.SyncPreviewReplies();
            root.NotifyRepliesChanged();
            // 删掉的正好是详情页上方那张焦点卡片 → 退回线程根, 别留一张已删评论的卡片
            if (ReferenceEquals(_detailFocus, item))
            {
                _detailFocus = root;
                CommentDetailCard.Content = root;
            }
            // 回复目标被删了 → 输入框退回"回复这层楼", 否则会继续 @ 一个不存在的人
            if (ReferenceEquals(_replyTarget, item))
                SetReplyTarget(root, focus: false);
            return;
        }

        // ② 顶层评论: 正在看它的详情页时先退回列表(CloseCommentDetail 会正常收尾)
        if (IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, item))
            CloseCommentDetail();

        if (!_commentItems.Remove(item)) return;
        _commentSeenRpids.Remove(item.Rpid);
        // 根评论总数减一。接口没给总数(0)时保持 0, 提示文案回落到当前实际条数。
        if (_commentTotal > 0) _commentTotal--;

        var shownTotal = _commentTotal > 0 ? _commentTotal : _commentItems.Count;
        CommentHint.Text = shownTotal > 0
            ? $"共 {VideoItem.FormatCount(shownTotal)} 条评论"
            : "暂无评论";
        // 排序入口只在"还有内容"时保留; 删到空列表就一起收起来
        UpdateCommentSortUi(visible: _commentItems.Count > 0 || IsCommentDetailOpen);
        UpdateCommentMoreUi();
        // 删掉的若是缓冲里还没展示的评论, 清理一下, 免得下一批又把它放回来
        if (_commentPending.Count > 0)
        {
            var kept = _commentPending.Where(c => c.Rpid != item.Rpid).ToList();
            if (kept.Count != _commentPending.Count)
            {
                _commentPending.Clear();
                foreach (var c in kept) _commentPending.Enqueue(c);
            }
        }
        // 内容不足一屏时补放下一批(删除后可能更矮了)
        ScheduleCommentAutoLoad();
    }

    // ------------------------------------------------------------ 发表评论

    private bool _postingComment;

    /// <summary>
    /// 输入框的可用状态与提示。三个前提缺一个就不能发: 已登录 / 有 aid / 不是本地文件播放。
    /// 直接把它们做进"输入框能不能打字"里, 比让用户敲完一大段再点按钮报错要好得多。
    /// </summary>
    private void UpdateCommentComposer()
    {
        if (_closing || CommentDraft == null) return;

        var canCompose = Svc.Session.HasLogin && _aid > 0 && !_isLocalPlayback && !_isLive;
        CommentDraft.IsEnabled = canCompose;
        // 提示文案要跟着"当前是发表还是回复"走, 否则回复态下还写着"Enter 发表"会让人困惑
        CommentPostHint.Text = _isLive
            ? "直播没有评论区"
            : !Svc.Session.HasLogin
                ? "登录后才能发表评论"
                : _aid <= 0
                    ? "没拿到视频 aid, 暂时不能评论"
                    : _replyTarget != null
                        ? "Enter 发送回复 · Shift+Enter 换行 · 点提示条上的“取消”改发评论"
                        : "Enter 发表 · Shift+Enter 换行";
        UpdatePostCommentButton();
        // FAB 的显隐跟着同一套前提走(评论输入为悬浮按钮)
        UpdateCommentFabVisibility();
    }

    // ------------------------------------------------------------ 评论输入 FAB(悬浮按钮 + 展开面板)

    /// <summary>面板是否已展开。true = 显示输入面板、FAB 变收起图标</summary>
    private bool _composerOpen;

    /// <summary>
    /// 输入框是否处于"展开高度"(写长评用)。
    /// 与 <see cref="_composerOpen"/> 是两回事: 面板收起后再打开, 展开高度保持 ——
    /// 写了长文收起面板看一眼列表再回来, 不该被打回 66px 的"摸黑"模式。
    /// 只有发成功(草稿清空)才回到普通高度。
    /// </summary>
    private bool _composerExpanded;

    /// <summary>输入框固定展开高度(约 9 行, 1000 字长评能整篇通读)。
    /// 静止高度由 XAML 的 MinHeight=66 决定, 跟随内容长高见 <see cref="ApplyComposerSize"/>。</summary>
    private const double ComposerExpandedHeight = 200;

    /// <summary>
    /// 应用输入框高度。
    ///
    /// 输入框跟随内容自动长高(XAML MinHeight=66 / MaxHeight=200): 普通态 Height=Auto,
    /// 写多长就长多高, 到 200 后框内滚动。
    /// 展开按钮是"固定展开"开关: 点开后高度钉在 200(内容很短也能整篇通读), 再点一次回到跟随内容;
    /// 若用旧的 66↔200 定高会把自动长高整个盖掉。
    ///
    /// 固定展开直接赋值 Height, 不做动画: WPF 高度动画依赖渲染节拍, 在面板刚展开/布局未稳时
    /// 可能出现"动画时钟未推进、Height 弹回原值"。这里是功能性切换, 行为确定性优先。
    /// </summary>
    private void ApplyComposerSize()
    {
        if (_closing || CommentDraft == null || ComposerExpandIcon == null) return;
        ComposerExpandIcon.Text = _composerExpanded ? "\uE70D" : "\uE70E";  // 上箭头=展开(内容向上长)
        var btn = BtnComposerExpand;
        if (btn != null) btn.ToolTip = _composerExpanded
            ? "取消固定展开, 改为跟随内容长高"
            : "固定展开输入框, 写长评时能通读全文";

        // 先摘掉可能残留的高度动画, 再落本地值
        CommentDraft.BeginAnimation(HeightProperty, null);
        if (_composerExpanded) CommentDraft.Height = ComposerExpandedHeight;
        else CommentDraft.ClearValue(HeightProperty);   // Auto: 由 XAML 的 Min/MaxHeight 约束
    }

    /// <summary>面板头行的"展开/收回"按钮</summary>
    private void OnComposerExpandClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        _composerExpanded = !_composerExpanded;
        ApplyComposerSize();
        // 展开后把光标挪回输入框(就是要看/写内容)
        if (_composerOpen) CommentDraft?.Focus();
    }

    // ------------------------------------------------------------ 表情

    /// <summary>
    /// 头行的「表情」按钮: 展开/收起输入框下方的表情墙。
    /// 未登录直接 Toast 不展开: 表情是按账号下发的, 未登录拉回来的是空列表,
    /// 展开一个空面板比"点了没反应"更让人困惑。
    /// </summary>
    private void OnComposerEmoteClick(object sender, RoutedEventArgs e)
    {
        if (_closing || CommentEmoteWall == null) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("登录后才能使用表情");
            return;
        }
        CommentEmoteWall.Toggle();
    }

    /// <summary>
    /// 点了一个表情: 把短代码插到输入框的光标处(不是末尾)。
    /// 走 CommentDraft.Text 赋值而不是 Insert: 输入框没绑 VM, 文本就是唯一真源;
    /// 赋值后 TextChanged 会自己刷新"发表"按钮的可用性(见 OnCommentDraftChanged)。
    /// 光标位置要显式复位: 直接赋 Text 会把 CaretIndex 归 0, 接着打字就会打到句首。
    /// </summary>
    private void OnCommentEmotePicked(object? sender, MsgEmote emote)
    {
        if (_closing || CommentDraft == null || emote.Text.Length == 0) return;

        var (text, caret) = EmoteInsert.Insert(
            CommentDraft.Text, CommentDraft.CaretIndex, emote.Text,
            CommentDraft.MaxLength > 0 ? CommentDraft.MaxLength : EmoteInsert.DefaultMaxLength);

        // 没变化 = 撞到字数上限(EmoteInsert 超限时原样返回), 给个明确反馈
        if (text.Length == (CommentDraft.Text?.Length ?? 0))
        {
            Svc.Toast.Show($"评论最多 {CommentDraft.MaxLength} 字");
            return;
        }

        CommentDraft.Text = text;
        CommentDraft.CaretIndex = caret;
        CommentDraft.Focus();
    }

    /// <summary>
    /// FAB 的显隐。只在「评论」tab 且有"能评论的前提"时出现 ——
    /// 直播/本地文件/简介 tab 下整颗收起来, 别让用户点了个寂寞。
    /// tab 状态从 TabComments.IsChecked 读, 换片/切 tab 后由 UpdateCommentComposer 统一刷新。
    /// </summary>
    private void UpdateCommentFabVisibility()
    {
        if (_closing || CommentFab == null) return;
        var usable = !_isLive && !_isLocalPlayback && _aid > 0 &&
                     CommentsPanel != null && CommentsPanel.Visibility == Visibility.Visible;
        if (!usable)
        {
            // 前提没了(切到简介 tab / 直播 / 本地文件)时把展开的面板一起收掉, 工具列整列收起
            if (_composerOpen) CloseComposer();
            CommentFab.Visibility = Visibility.Collapsed;
            if (CommentFabHoverZone != null) CommentFabHoverZone.Visibility = Visibility.Collapsed;
            SlideCommentFabBar(open: false, animate: false);
            return;
        }
        CommentFab.Visibility = Visibility.Visible;
        if (CommentFabHoverZone != null) CommentFabHoverZone.Visibility = Visibility.Visible;
        if (!_composerOpen && CommentFabPeekHandle != null)
            CommentFabPeekHandle.Visibility = Visibility.Visible;
        // 常态贴边只露把手; 鼠标已在命中区上或输入面板展开时保持滑出
        SlideCommentFabBar(
            open: _composerOpen || (CommentFabHoverZone != null && CommentFabHoverZone.IsMouseOver),
            animate: false);
    }

    /// <summary>FAB 点击: 展开 ↔ 收起。未登录等"不能评论"的情形给 Toast 说明, 不展开空面板</summary>
    private void OnCommentFabClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (_composerOpen) { CloseComposer(); return; }

        // 与 UpdateCommentComposer 同一套前提; 不满足时说明原因(不展开空面板)
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("登录后才能发表评论"); return; }
        if (_isLive) { Svc.Toast.Show("直播没有评论区"); return; }
        if (_isLocalPlayback) { Svc.Toast.Show("本地文件没有评论区"); return; }
        if (_aid <= 0) { Svc.Toast.Show("没拿到视频 aid, 暂时不能评论"); return; }

        OpenComposer();
    }

    /// <summary>
    /// 展开输入面板: 面板从底部滑入(位移 + 淡入), FAB 图标换成收起箭头, 焦点进输入框。
    /// 动画用 RenderTransform(TranslateY)而不是改 Margin: 不触发布局重排, 顺滑且零开销。
    /// </summary>
    private void OpenComposer()
    {
        if (_composerOpen || CommentComposerPanel == null || CommentFabIcon == null) return;
        _composerOpen = true;
        // 输入面板展开后贴边把手关闭(Collapsed), 工具列滑出只留「收起输入框」按钮, 不再同时出现两个笔图标
        if (CommentFabPeekHandle != null) CommentFabPeekHandle.Visibility = Visibility.Collapsed;
        SlideCommentFabBar(open: true, animate: true);
        CommentFabIcon.Text = "\uE70D";   // ChevronDown: 收起
        CommentFab.ToolTip = "收起评论框";

        var panel = CommentComposerPanel;
        panel.Visibility = Visibility.Visible;
        // 初始态: 压在底下 24px + 全透明, 再动画回来。
        // Opacity 必须先显式归 0: 收起路径(FinishCloseComposer)会把基准值复位成 1,
        // 不归 0 的话"收起 → 立刻再打开"这次淡入是 1→1, 看不到过渡。
        panel.Opacity = 0;
        var translate = new TranslateTransform(0, 24);
        panel.RenderTransform = translate;
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        translate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(200))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        // 焦点进输入框(等可见性生效之后; 走 Dispatcher 排一轮)
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() => { if (!_closing && _composerOpen) CommentDraft?.Focus(); }));

        // 输入框高度按"展开"状态对齐(上次展开过高、收起面板后再开, 仍保持大框)
        ApplyComposerSize();
    }

    /// <summary>收起输入面板: 淡出后 Visibility=Collapsed。草稿不清(只是收起, 不是放弃)</summary>
    private void CloseComposer()
    {
        if (!_composerOpen || CommentComposerPanel == null || CommentFabIcon == null) return;
        _composerOpen = false;
        // 面板收起后恢复贴边把手; 鼠标不在命中区上就收回贴边态, 还在上面则等 MouseLeave 再收
        if (CommentFabPeekHandle != null) CommentFabPeekHandle.Visibility = Visibility.Visible;
        if (CommentFabHoverZone == null || !CommentFabHoverZone.IsMouseOver)
            SlideCommentFabBar(open: false, animate: true);
        // 表情墙属于输入框: 面板收起时它必须一起收, 否则下次展开会莫名挂着一整片表情
        CommentEmoteWall?.Close();
        CommentFabIcon.Text = "\uE70F";   // Edit: 笔
        CommentFab.ToolTip = "写评论";

        var panel = CommentComposerPanel;
        var anim = new DoubleAnimation(panel.Opacity, 0, TimeSpan.FromMilliseconds(140))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        anim.Completed += (_, _) => FinishCloseComposer(panel);
        panel.BeginAnimation(OpacityProperty, anim);
        // 兜底: Completed 回调依赖渲染节拍, 个别环境(布局刚抖过/窗口后台)会不回调,
        // 面板就"看不见但还占着命中测试"。300ms 后(动画早已该结束)再落一次 ——
        // FinishCloseComposer 幂等, 重复调无副作用; 若期间面板又被打开(_composerOpen=true)则跳过。
        _ = Task.Delay(300).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() =>
            FinishCloseComposer(panel))));
    }

    /// <summary>把面板真正落回 Collapsed(幂等: 淡出动画回调与兜底定时器都会调它)</summary>
    private void FinishCloseComposer(Border panel)
    {
        if (_closing || _composerOpen) return;   // 期间又被打开就不收
        panel.BeginAnimation(OpacityProperty, null);
        panel.Opacity = 1;                        // 复位基准值, 下次 OpenComposer 从 0 淡入
        panel.Visibility = Visibility.Collapsed;
    }

    private void UpdatePostCommentButton()
    {
        if (_closing || PostCommentButton == null || CommentDraft == null) return;
        PostCommentButton.IsEnabled = CommentDraft.IsEnabled && !_postingComment
                                      && !string.IsNullOrWhiteSpace(CommentDraft.Text);
    }

    private void OnCommentDraftChanged(object sender, TextChangedEventArgs e)
        => UpdatePostCommentButton();

    /// <summary>
    /// Enter 发表, Shift+Enter 换行。用 Preview 阶段拦: 输入框开着 AcceptsReturn,
    /// 换行是在 TextBox 自己的 KeyDown 里插进去的, 冒泡到我们的处理器时已经晚了。
    /// </summary>
    private void OnCommentDraftPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;   // 换行, 放它过去
        e.Handled = true;
        _ = PostCommentAsync();
    }

    private void OnPostCommentClick(object sender, RoutedEventArgs e) => _ = PostCommentAsync();

    /// <summary>
    /// 发表。同一个输入框两种语义(在列表页评论 = 自己开新楼层; 在详情页评论 = 回复这层楼):
    /// 有回复目标(_replyTarget) 就带 root/parent 发成楼中楼回复, 否则发普通评论。
    ///
    /// 失败不清空输入框 —— 网络抖一下就把写的字抹掉, 是最让人恼火的那种"智能"。
    ///
    /// 成功后重新拉一次列表, 而不是本地插一条假的: 服务端返回的 rpid / 楼层 / 是否要审核
    /// 都不是本地能猜的, 拼一条出来看着即时, 一旦去点赞就会发现那条根本不存在。
    /// </summary>
    private async Task PostCommentAsync()
    {
        if (_closing || _postingComment) return;
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("发表评论需要先登录"); return; }
        if (_aid <= 0) { Svc.Toast.Show("没拿到视频 aid, 暂时不能评论"); return; }

        var text = CommentDraft.Text?.Trim() ?? "";
        if (text.Length == 0) return;

        var target = _replyTarget;                     // null = 发表新楼层
        var root = _detailThreadRoot;
        // 回复必须同时带 root 与 parent: 少了 root 服务端会把回复挂到根楼层上(回错位置)
        var rootRpid = root != null && target != null ? root.Rpid : 0;
        var parentRpid = target?.Rpid ?? 0;
        var isReply = rootRpid > 0 && parentRpid > 0;

        _postingComment = true;
        PostCommentButton.Content = isReply ? "回复中…" : "发表中…";
        UpdatePostCommentButton();
        try
        {
            var postResult = await Svc.Api.PostCommentAsync(_aid, text, rootRpid, parentRpid);
            if (_closing) return;
            if (!postResult.Ok)
            {
                Svc.Toast.Show(postResult.Err ?? (isReply ? "回复发送失败" : "评论发表失败"));
                return;
            }
            // 发表成功 → 记入本机评论记录 (受设置「记录评论」开关控制)
            CommentRecordRecorder.Record(postResult, _aid, 1, rootRpid, parentRpid, text,
                _videoTitle, _currentBvid, _coverUrl, _ownerName);

            CommentDraft.Clear();
            ClearReplyTarget();     // 发完退回"发表"模式, 免得下一条手滑又回给同一个人
            Svc.Toast.Show(isReply ? "回复已发布" : "评论已发表");
            // 发完把面板收起来: 输入使命完成, 别挡着用户看列表。
            // 展开高度一并归位: 内容已清空, 大框没有存在的意义(下次写长评再点展开)。
            if (_composerExpanded)
            {
                _composerExpanded = false;
                ApplyComposerSize();
            }
            CloseComposer();

            if (isReply && root != null)
                await ReloadThreadRepliesAsync(root);   // 回复: 只重拉这条线程
            else
                await LoadCommentsAsync(force: true);   // 评论: 重拉整页列表

            if (!_closing && CommentHint != null)
            {
                // 列表是"按热度"排的、回复还要过审排队 ——
                // 不说这句, 会以为内容没发出去(或发了但被吞了)。
                CommentHint.Text = isReply
                    ? "回复已发布 · 服务端要过审排队, 可能不会立刻出现在回复列表里"
                    : "评论已发表 · 列表按热度排序, 刚发的可能不在前几条";
            }
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            if (!_closing) Svc.Toast.Show(isReply ? "回复发送失败" : "评论发表失败");
        }
        finally
        {
            _postingComment = false;
            if (!_closing)
            {
                PostCommentButton.Content = "发表";
                UpdatePostCommentButton();
            }
        }
    }

    // ------------------------------------------------------------ 弹出式评论卡片
    //
    // 与右栏评论详情并存: 右栏负责浏览/回复, 卡片只负责把单条评论当"图文动态"精读
    // (放大看图/读长文)。赞/踩/删就地执行并同步右栏(同一 CommentItem + INPC);
    // 楼中楼在卡片里保持展开(自动补全, 与右栏评论详情一致), 回复输入仍交还右栏。

    private CommentCardWindow? _commentCardWindow;

    private void OnOpenCommentCardClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if ((sender as FrameworkElement)?.DataContext is not CommentItem item) return;
        // 点楼中楼里某条回复的入口时, 卡片展示整层楼(线程根 + 全部回复), 而不是单条回复
        OpenCommentCard(ThreadRootFor(item));
    }

    private void OpenCommentCard(CommentItem item)
    {
        if (_closing || item == null) return;

        // 复用同一个 CommentCardWindow, 不每次 new 一个 Window
        // (AllowsTransparency + 阴影窗首次创建/解析 XAML 很慢)。
        // 关掉卡片时 Closed 会把 _commentCardWindow 置空, 下次再新建。
        var win = _commentCardWindow;
        if (win == null)
        {
            win = new CommentCardWindow(item, this, HostWindow);
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_commentCardWindow, win)) _commentCardWindow = null;
            };
            _commentCardWindow = win;
            try
            {
                win.Show();
            }
            catch (Exception ex)
            {
                App.ReportError(ex);
                _commentCardWindow = null;
                Svc.Toast.Show("打开评论卡片失败");
                return;
            }
        }
        else
        {
            // 换一条评论: 先把上一条线程的回复收回预览(内存), 再复用窗口重绑内容
            var old = win.Comment;
            if (old != null && old.HasReplies &&
                !(IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, old)))
                old.TrimRepliesToPreview();
            win.SetComment(item);
        }

        // 卡片里楼中楼保持展开: 进来就把这条线程的回复自动补全(与右栏详情同一套)
        if (item.HasReplies) _ = ExpandCardThreadAsync(item);
    }

    private void CloseCommentCard()
    {
        var win = _commentCardWindow;
        _commentCardWindow = null;
        if (win == null) return;
        var comment = win.Comment;
        // 真正销毁(切 tab / 关播放器), 不要走"隐藏复用"那条路
        win.ReuseOnHide = false;
        try { win.Close(); } catch { /* 关闭失败不影响播放器 */ }
        // 卡片里自动补全的楼中楼收回到预览量(内存优化, 见 CommentItem.TrimRepliesToPreview)。
        // 右栏详情正开着同一条线程时不能收 —— 那是它在用的数据。
        if (comment != null && comment.HasReplies)
        {
            if (!(IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, comment)))
                comment.TrimRepliesToPreview();
        }
    }

    /// <summary>
    /// 换片时只隐藏卡片窗口而不销毁。
    /// 每换一个视频都 Close + 新建的话, 每次首次点开卡片都要重新造一个
    /// AllowsTransparency 顶层窗(明显慢)。藏起来复用, 下次点开几乎是瞬时的。
    /// </summary>
    private void HideCommentCardForReuse()
    {
        var win = _commentCardWindow;
        if (win == null) return;
        var comment = win.Comment;
        try { win.Hide(); } catch { /* 隐藏失败就下次重建 */ }
        if (comment != null && comment.HasReplies)
        {
            if (!(IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, comment)))
                comment.TrimRepliesToPreview();
        }
    }

    /// <summary>一条评论所属的线程根: 打开卡片/回复时用于定位右栏详情。</summary>
    private CommentItem ThreadRootFor(CommentItem item)
    {
        if (_detailThreadRoot != null && _detailThreadRoot.Replies.Contains(item)) return _detailThreadRoot;
        // 卡片自己展开的楼中楼: 回复对象在卡片根的 Replies 里, 根就是卡片展示的那条
        var cardRoot = _commentCardWindow?.Comment;
        if (cardRoot != null && cardRoot.Replies.Contains(item)) return cardRoot;
        return item;
    }

    /// <summary>卡片是否仍显示着这条评论(异步补全/加载中途关闭或换条时据此收手)。</summary>
    private bool IsCardShowing(CommentItem comment)
        => _commentCardWindow is { IsVisible: true } w && ReferenceEquals(w.Comment, comment);

    /// <summary>
    /// 卡片里把一条线程的楼中楼自动补全(与右栏 ShowCommentDetail 后的行为一致):
    /// 最多补 3 页(约 60 条), 剩下的交给卡片里的「展开更多回复」。
    /// 每页之间让出一帧: 一次实例化几十棵回复视觉树会卡 UI。
    /// </summary>
    private async Task ExpandCardThreadAsync(CommentItem root)
    {
        if (_closing || root == null || !root.HasMoreReplies) return;
        if (root.IsLoadingReplies) return;
        root.IsLoadingReplies = true;
        try
        {
            var guard = 0;
            while (!_closing && root.HasMoreReplies && guard++ < 3)
            {
                var added = await LoadOneReplyPageAsync(root);
                if (added <= 0) break;
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            if (!IsCardShowing(root)) return;
            SortRepliesInPlace(root);
            root.NotifyRepliesChanged();
            root.SyncPreviewReplies();
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
        finally
        {
            root.IsLoadingReplies = false;
        }
    }

    /// <summary>
    /// 给一条线程补一页楼中楼, 返回新增条数(0 = 已无更多 / 被打断 / 失败)。
    /// 卡片自动展开与「展开更多回复」共用。失败不抛出(卡片展示属锦上添花)。
    /// </summary>
    private async Task<int> LoadOneReplyPageAsync(CommentItem root)
    {
        if (_closing || root == null || root.Rpid <= 0) return 0;
        if (!IsCardShowing(root)) return 0;

        var aidAtStart = _aid;
        var page = root.RepliesNextPage;
        try
        {
            var (_, _, more) = await Svc.Api.GetReplyRepliesAsync(
                aidAtStart, root.Rpid, pn: page, ps: 20, upperMid: _ownerMid);
            if (_closing || _aid != aidAtStart) return 0;
            if (!IsCardShowing(root)) return 0;

            if (more.Count == 0)
            {
                // 服务端取不全: 用实际条数收口, 否则「展开更多」会一直挂着
                root.ReplyCount = root.Replies.Count;
                return 0;
            }

            root.RepliesNextPage++;
            var seen = new HashSet<long>(root.Replies.Select(x => x.Rpid));
            var added = 0;
            foreach (var r in more)
            {
                if (r.Rpid > 0 && seen.Add(r.Rpid)) { root.Replies.Add(r); added++; }
            }
            return added;
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return 0;
        }
    }

    // ---- ICommentCardHost: 卡片操作回到播放器既有的评论区逻辑 ----

    async Task ICommentCardHost.ToggleLikeAsync(CommentItem item) => await ToggleCommentLikeAsync(item);

    async Task ICommentCardHost.ToggleDislikeAsync(CommentItem item) => await ToggleCommentDislikeAsync(item);

    async Task ICommentCardHost.DeleteAsync(CommentItem item)
        => await DeleteCommentAsync(item, _commentCardWindow);

    async Task ICommentCardHost.ShowMoreRepliesAsync(CommentItem item)
    {
        if (_closing || item == null || item.IsLoadingReplies) return;
        if (!IsCardShowing(item)) return;
        item.IsLoadingReplies = true;
        try
        {
            var added = await LoadOneReplyPageAsync(item);
            if (added > 0)
            {
                SortRepliesInPlace(item);
                item.NotifyRepliesChanged();
                item.SyncPreviewReplies();
            }
        }
        finally
        {
            item.IsLoadingReplies = false;
        }
    }

    void ICommentCardHost.Reply(CommentItem item)
    {
        if (_closing) return;
        var root = ThreadRootFor(item);
        CloseCommentCard();
        if (TabComments != null) TabComments.IsChecked = true;
        ShowCommentDetail(threadRoot: root, focus: item);
        SetReplyTarget(item, focus: true, openPanel: true);
    }

    void ICommentCardHost.CloseCard() => CloseCommentCard();

    // 播放器卡片保持原行为: 「回复」交回右栏评论详情; 不显示「打开出处」、不支持内联回复。
    bool ICommentCardHost.SupportsInlineReply => false;
    bool ICommentCardHost.SupportsOpenSource => false;

    // 卡片盖在播放器上: 点评论里的空降时间点直接seek
    bool ICommentCardHost.SupportsTimestampSeek => true;
    void ICommentCardHost.SeekToTimestamp(long milliseconds) => SeekToTimestamp(milliseconds);

    Task<(bool ok, string? err)> ICommentCardHost.PostReplyAsync(CommentItem target, string text)
        => Task.FromResult<(bool, string?)>((false, "请在右侧评论详情里回复"));

    void ICommentCardHost.OpenSource(CommentItem item) { /* 播放器卡片不需要 */ }

    void ICommentCardHost.OpenUserSpace(long mid)
    {
        if (_closing || mid <= 0) return;
        new NavigationDispatcher(HostWindow).OpenUserSpace(mid.ToString());
    }

}
