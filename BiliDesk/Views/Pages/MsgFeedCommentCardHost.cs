using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views.Controls;
using BiliDesk.Views.Windows;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 消息页互动卡片(回复我的 / @我的 / 收到的赞)弹出的评论卡片宿主。
///
/// ★ 卡片本身(<see cref="CommentCardView"/>)只做展示与事件转发, 所有操作都回到这里:
///   赞/踩/删/展开回复走 ApiClient, 回复打开来源页, 头像打开 UP 主主页。
/// ★ 与播放器里那份 ICommentCardHost 的差别: 这里没有右栏评论列表可同步, 也没有
///   播放器的 _aid, 所以 oid/type 全部来自这条消息(<see cref="MsgFeedItem.SubjectId"/>
///   与 <see cref="MsgFeedItem.CommentType"/>)。
/// </summary>
internal sealed class MsgFeedCommentCardHost : ICommentCardHost
{
    private readonly MsgFeedItem _item;
    private readonly Window? _owner;

    /// <summary>由打开卡片的页面回填, 供关闭/删除后收窗。</summary>
    public CommentCardWindow? Window { get; set; }

    public MsgFeedCommentCardHost(MsgFeedItem item, Window? owner)
    {
        _item = item;
        _owner = owner;
    }

    /// <summary>这条评论是否具备操作所需的最小信息(评论区对象 id + 评论 id)。</summary>
    private bool CanOperate(CommentItem? c)
        => c != null && c.Rpid > 0 && _item.SubjectId > 0;

    public async Task ToggleLikeAsync(CommentItem item)
    {
        if (!CanOperate(item)) { Svc.Toast.Show("这条评论暂不支持点赞"); return; }
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("请先登录后再点赞"); return; }
        if (item!.LikeBusy) return;

        var target = !item.IsLiked;
        var oldCount = item.LikeCount;
        var wasDisliked = item.IsDisliked;

        item.LikeBusy = true;
        item.IsLiked = target;
        item.LikeCount = Math.Max(0, oldCount + (target ? 1 : -1));
        if (target) item.IsDisliked = false;
        try
        {
            var (ok, err) = await Svc.Api.CommentLikeAsync(
                _item.SubjectId, item.Rpid, target, _item.CommentType);
            if (!ok)
            {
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

    public async Task ToggleDislikeAsync(CommentItem item)
    {
        if (!CanOperate(item)) { Svc.Toast.Show("这条评论暂不支持点踩"); return; }
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("请先登录后再点踩"); return; }
        if (item!.LikeBusy) return;

        var target = !item.IsDisliked;
        var wasLiked = item.IsLiked;
        var oldCount = item.LikeCount;

        item.LikeBusy = true;
        item.IsDisliked = target;
        if (target && wasLiked)
        {
            item.IsLiked = false;
            item.LikeCount = Math.Max(0, oldCount - 1);
        }
        try
        {
            var (ok, err) = await Svc.Api.CommentDislikeAsync(
                _item.SubjectId, item.Rpid, target, _item.CommentType);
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

    public async Task DeleteAsync(CommentItem item)
    {
        if (!CanOperate(item) || !item!.CanDelete || item.DeleteBusy) return;
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("请先登录后再删除评论"); return; }

        if (!ConfirmDialog.Show("确定删除这条评论吗？删除后无法恢复。", "删除评论", "删除",
                owner: Window ?? _owner))
            return;

        item.DeleteBusy = true;
        try
        {
            var (ok, err) = await Svc.Api.DeleteCommentAsync(
                _item.SubjectId, item.Rpid, _item.CommentType);
            if (!ok) { Svc.Toast.Show(err ?? "删除评论失败"); return; }
            Svc.Toast.Show("评论已删除");
            Window?.Close();
        }
        finally
        {
            item.DeleteBusy = false;
        }
    }

    public async Task ShowMoreRepliesAsync(CommentItem item)
    {
        if (!CanOperate(item) || item!.IsLoadingReplies) return;

        item.IsLoadingReplies = true;
        try
        {
            var (ok, _, more) = await Svc.Api.GetReplyRepliesAsync(
                _item.SubjectId, item.Rpid, pn: item.RepliesNextPage, ps: 20,
                type: _item.CommentType);
            if (!ok) return;
            if (more.Count == 0)
            {
                item.ReplyCount = item.Replies.Count;
                return;
            }

            item.RepliesNextPage++;
            var seen = new HashSet<long>(item.Replies.Select(x => x.Rpid));
            foreach (var r in more)
                if (r.Rpid > 0 && seen.Add(r.Rpid)) item.Replies.Add(r);
            item.NotifyRepliesChanged();
        }
        finally
        {
            item.IsLoadingReplies = false;
        }
    }

    /// <summary>
    /// 卡片里的"回复"按钮:
    ///  · 视频评论 → 打开**内置播放器**并定位到这条评论, 直接弹出回复输入框(2026-12-04 用户要求);
    ///  · 其它类型(动态/专栏等播放器不支持) → 打开来源页的 <c>#reply&lt;rpid&gt;</c> 网页定位。
    /// </summary>
    public void Reply(CommentItem item)
    {
        var commentRpid = item?.Rpid > 0 ? item!.Rpid : _item.CommentId;
        if (commentRpid <= 0)
        {
            Svc.Toast.Show("没拿到这条评论的 ID, 无法定位");
            return;
        }

        if (_item.CommentType == 1 && _item.Bvid.Length > 0)
        {
            var rootRpid = _item.RootId > 0 ? _item.RootId : commentRpid;
            Svc.Player.PlayVideoAndFocusComment(
                _item.Bvid, commentRpid, rootRpid, _item.ContextTitle);
            Window?.Close();
            return;
        }

        var url = ResolveReplyUrl();
        if (url.Length == 0)
        {
            Svc.Toast.Show("没有可打开的来源地址");
            return;
        }
        LinkLauncher.OpenInBrowser(url, Window ?? _owner);
        Window?.Close();
    }

    private string ResolveReplyUrl()
    {
        var uri = _item.ContextUri;
        if (string.IsNullOrEmpty(uri)) return "";
        if (_item.CommentId <= 0 || _item.CommentType != 1) return uri;
        // 视频页: 去掉可能存在的旧锚点, 再拼 #reply<rpid>
        var hashAt = uri.IndexOf('#');
        return (hashAt >= 0 ? uri[..hashAt] : uri) + "#reply" + _item.CommentId;
    }

    // ---- 消息页卡片: 卡片内联回复 + 打开出处(2026-12-04) ----

    bool ICommentCardHost.SupportsInlineReply => true;

    bool ICommentCardHost.SupportsOpenSource => true;

    /// <summary>
    /// 卡片内直接发表回复: root = 线程根(没有就用被回复的这条), parent = 被回复的这条。
    /// ★ 与右栏发回复用的是同一个接口 /x/v2/reply/add(root+parent 缺一不可)。
    /// </summary>
    public async Task<(bool ok, string? err)> PostReplyAsync(CommentItem target, string text)
    {
        if (target == null || target.Rpid <= 0) return (false, "没拿到这条评论的 ID");
        if (_item.SubjectId <= 0) return (false, "没拿到评论区 ID, 暂时不能回复");
        if (!Svc.Session.HasLogin) return (false, "请先登录后再回复");
        if (string.IsNullOrWhiteSpace(text)) return (false, "回复内容不能为空");

        var rootRpid = _item.RootId > 0 ? _item.RootId : target.Rpid;
        var referer = _item.CommentType is 11 or 17 ? "https://t.bilibili.com/" : null;
        return await Svc.Api.PostCommentAsync(
            _item.SubjectId, text.Trim(),
            rootRpid: rootRpid, parentRpid: target.Rpid,
            type: _item.CommentType, referer: referer);
    }

    /// <summary>
    /// 打开这条评论的出处:
    ///  · 视频 → 内置播放器并定位/高亮到这条评论(修复"没有高亮、位置要自己翻");
    ///  · 其它(动态/专栏等) → 内置浏览器打开 <c>#reply&lt;rpid&gt;</c>(网页会定位并高亮)。
    /// </summary>
    public void OpenSource(CommentItem item)
    {
        var commentRpid = item?.Rpid > 0 ? item!.Rpid : _item.CommentId;
        if (commentRpid <= 0)
        {
            Svc.Toast.Show("没拿到这条评论的 ID, 无法定位");
            return;
        }

        if (_item.CommentType == 1 && _item.Bvid.Length > 0)
        {
            var rootRpid = _item.RootId > 0 ? _item.RootId : commentRpid;
            Svc.Player.PlayVideoAndFocusComment(
                _item.Bvid, commentRpid, rootRpid, _item.ContextTitle);
            Window?.Close();
            return;
        }

        var url = ResolveSourceUrl(commentRpid);
        if (url.Length == 0)
        {
            Svc.Toast.Show("没有可打开的来源地址");
            return;
        }
        LinkLauncher.OpenInBrowser(url, Window ?? _owner);
        Window?.Close();
    }

    private string ResolveSourceUrl(long rpid)
    {
        var uri = _item.ContextUri;
        if (string.IsNullOrEmpty(uri)) return "";
        if (rpid <= 0) return uri;
        var hashAt = uri.IndexOf('#');
        return (hashAt >= 0 ? uri[..hashAt] : uri) + "#reply" + rpid;
    }

    public void CloseCard() => Window?.Close();

    public void OpenUserSpace(long mid)
    {
        if (mid <= 0) return;
        var owner = Window ?? _owner;
        if (owner == null) return;
        new NavigationDispatcher(owner).OpenUserSpace(mid.ToString());
    }
}
