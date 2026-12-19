using System;

namespace BiliDesk.Models;

/// <summary>
/// 用户自己发表过的一条评论 (含楼中楼回复), 存在本机「评论记录」里。
///
/// 只记录发表成功的评论 (PiliPlus 的 replyAdd 口径), 不记录看过的评论;
/// 评论被删除时 (replyDel 成功) 同步从记录里移除。
/// </summary>
public sealed class CommentRecord
{
    /// <summary>评论 id。回复/删除后用来对账。</summary>
    public long Rpid { get; set; }

    /// <summary>评论区对象 id: 视频为 aid, 动态为动态 id, 专栏为 cv id。</summary>
    public long Oid { get; set; }

    /// <summary>评论区类型: 1=视频, 11/17=动态, 12=专栏。</summary>
    public int Type { get; set; } = 1;

    /// <summary>楼中楼线程根 id; 顶层评论为 0。</summary>
    public long RootRpid { get; set; }

    /// <summary>被回复的那条评论 id; 顶层评论为 0。</summary>
    public long ParentRpid { get; set; }

    /// <summary>评论正文 (含表情短代码)。</summary>
    public string Message { get; set; } = "";

    /// <summary>发表时间 (Unix 秒)。</summary>
    public long Ctime { get; set; }

    /// <summary>来源标题 (视频标题 / 动态摘要 / 专栏标题)。</summary>
    public string Title { get; set; } = "";

    /// <summary>视频 BV 号 (仅视频评论有)。</summary>
    public string Bvid { get; set; } = "";

    /// <summary>来源封面 (仅视频/动态有, 可为空)。</summary>
    public string Cover { get; set; } = "";

    /// <summary>来源作者 (UP 主 / 博主)。</summary>
    public string Author { get; set; } = "";

    /// <summary>发表时的账号 mid。</summary>
    public long SelfMid { get; set; }

    /// <summary>是否是回复 (楼中楼)。</summary>
    public bool IsReply => RootRpid > 0 || ParentRpid > 0;

    public string TypeText => Type switch
    {
        1 => "视频",
        11 or 17 => "动态",
        12 => "专栏",
        _ => "评论"
    };

    public string TargetText => string.IsNullOrWhiteSpace(Title)
        ? (Type == 1 && !string.IsNullOrWhiteSpace(Bvid) ? Bvid : TypeText + "评论")
        : Title;

    public string TimeText => Ctime > 0
        ? DateTimeOffset.FromUnixTimeSeconds(Ctime).LocalDateTime.ToString("yyyy-MM-dd HH:mm")
        : "";

    public string KindLine
    {
        get
        {
            var kind = IsReply ? TypeText + " · 回复" : TypeText;
            return string.IsNullOrEmpty(TimeText) ? kind : kind + " · " + TimeText;
        }
    }

    private CommentItem? _comment;
    private string _commentFor = "";

    /// <summary>
    /// 供 CommentText 渲染的评论条目 (表情与链接按正文解析)。
    /// 记录不可变, 缓存一份避免每次绑定重建文档。
    /// </summary>
    public CommentItem AsCommentItem
    {
        get
        {
            var key = Message + "\u0001" + Rpid;
            if (_comment != null && _commentFor == key) return _comment;
            _commentFor = key;
            _comment = new CommentItem
            {
                Rpid = Rpid,
                Mid = SelfMid,
                Content = Message,
                Ctime = Ctime,
                ParentRpid = ParentRpid
            };
            return _comment;
        }
    }
}
