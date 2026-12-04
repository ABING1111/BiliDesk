using System.Collections.Generic;
using BiliDesk.Services;

namespace BiliDesk.Models;

/// <summary>
/// 消息页的四个 Tab。
/// ★ 顺序就是界面上的顺序(聊天列表 / 回复我的 / @我的 / 收到的赞), 不要重排 ——
///   页面的 RadioButton 与 VM 里的下标是按下标对应的。
/// </summary>
public enum MsgTab
{
    /// <summary>私信会话(两栏: 会话列表 + 聊天内容)</summary>
    Chat = 0,
    /// <summary>回复我的</summary>
    Reply = 1,
    /// <summary>@我的</summary>
    At = 2,
    /// <summary>收到的赞</summary>
    Like = 3
}

/// <summary>
/// 一个私信表情。
///
/// 私信的表情**不是**评论那套 `content.emote` 字典, 而是接口在 data.e_infos 里
/// 一次性给出「整段会话用到过的表情」: text 是短代码(带中括号, 如 `[tv_doge]`),
/// uri 是图片地址, size 1 = 小 / 2 = 大。
///
/// ★ 评论输入框的表情面板也用这一对模型(同一个 `/x/emote/user/panel/web` 接口):
///   字段与语义完全一致, 另造一套只会让两边解析各自漂移。
/// </summary>
public class MsgEmote
{
    /// <summary>短代码, 形如 "[tv_doge]" —— 正文里原样出现的就是它</summary>
    public string Text { get; set; } = "";

    public string Url { get; set; } = "";

    /// <summary>1 = 小表情(约一行文字高) 2 = 大表情</summary>
    public int Size { get; set; } = 1;
}

/// <summary>表情包(表情面板按包分组显示)</summary>
public class MsgEmotePackage
{
    public long Id { get; set; }
    public string Text { get; set; } = "";
    public List<MsgEmote> Emotes { get; } = new();
}

/// <summary>未读数(消息页四个 Tab 的角标)</summary>
public class MsgUnread
{
    public int Chat { get; set; }
    public int Reply { get; set; }
    public int At { get; set; }
    public int Like { get; set; }
}

/// <summary>
/// 互动消息(回复我的 / @我的 / 收到的赞)的一条。
///
/// 三个接口的返回结构高度相似, 这里统一成一种模型:
///   · reply/at: user + item.source_content 是"别人说了什么";
///   · like:     user(或 users) + counts 是"多少人赞了你"。
/// </summary>
public class MsgFeedItem
{
    /// <summary>通知 id(分页游标的一半)</summary>
    public long Id { get; set; }

    public long UserMid { get; set; }
    public string UserName { get; set; } = "";
    public string UserFace { get; set; } = "";

    /// <summary>别人的原话(回复内容 / @ 到你的评论内容); 点赞通知为空</summary>
    public string Content { get; set; } = "";

    /// <summary>动作描述: "回复了你" / "@了你" / "赞了你"</summary>
    public string ActionText { get; set; } = "";

    /// <summary>多人点赞时的补充说明("等 3 人"), 单人时为空</summary>
    public string ExtraText { get; set; } = "";

    /// <summary>来源标题(视频标题 / 动态摘要), 界面上作为次要行</summary>
    public string ContextTitle { get; set; } = "";

    /// <summary>点击后要打开的地址(web uri; 视频会优先解析出 BV 号走内置播放器)</summary>
    public string ContextUri { get; set; } = "";

    /// <summary>从 ContextUri 解析出的 BV 号, 有值就进内置播放器</summary>
    public string Bvid { get; set; } = "";

    /// <summary>来源业务: 1=视频 11=动态 …(只用于显示类型标签, 取不到就是 0)</summary>
    public int BusinessId { get; set; }

    // ---------------------------------------------------------------- 跳转评论(2026-12-04)
    //
    // ★ 消息页点击「回复我的 / @我的 / 收到的赞」后不再打开视频, 而是用评论卡片
    //   (CommentCardWindow) 展示**对应的那条评论**。下面的字段就是从 msgfeed 的
    //   `item` 里解析出来、用来定位这条评论的:
    //     · subject_id = 评论区对象 id(视频 aid / 动态 id) —— 赞/踩/删要用它当 oid;
    //     · root_id    = 线程根评论 id;
    //     · source_id  = 触发通知的那条评论(回复/@ 的正文就在它身上);
    //     · target_id  = 被回复的那条评论。
    //   ★ 这些字段缺失时 HasComment=false, 页面自动回退到"打开视频/浏览器"的老行为。

    /// <summary>评论区对象 id(视频 aid / 动态 id)</summary>
    public long SubjectId { get; set; }

    /// <summary>线程根评论 id</summary>
    public long RootId { get; set; }

    /// <summary>通知来源评论 id(回复/@ 时是别人发的那条)</summary>
    public long SourceId { get; set; }

    /// <summary>被回复评论 id</summary>
    public long TargetId { get; set; }

    /// <summary>来源类型字符串(item.type: video / dynamic / reply …)</summary>
    public string ReplyType { get; set; } = "";

    /// <summary>来源业务字符串(item.business)</summary>
    public string Business { get; set; } = "";

    /// <summary>最终要展示的评论 rpid(解析器按通知类别推导; 0 = 无法定位)</summary>
    public long CommentId { get; set; }

    /// <summary>B 站评论区类型代码: 1 稿件 / 11 相簿 / 12 专栏 / 17 动态</summary>
    public int CommentType { get; set; } = 1;

    /// <summary>本条属于哪个互动 Tab(解析时写入, 用于区分回复/@/赞)</summary>
    public MsgTab Kind { get; set; }

    /// <summary>点赞通知的对象是不是"评论"(否则可能是视频/动态, 不应弹评论卡片)</summary>
    public bool IsCommentLike { get; set; }

    /// <summary>能否把这条通知定位到一条评论(定位不到就回退老行为)</summary>
    public bool HasComment => CommentId > 0 && (Kind != MsgTab.Like || IsCommentLike);

    public long Time { get; set; }
    public string TimeText { get; set; } = "";

    /// <summary>界面上的主标题行: "昵称 动作 补充"</summary>
    public string HeaderText
        => string.IsNullOrEmpty(ExtraText)
            ? $"{UserName} {ActionText}".Trim()
            : $"{UserName} {ExtraText} {ActionText}".Trim();

    public bool HasContent => Content.Length > 0;
    public bool HasContext => ContextTitle.Length > 0;
    public bool CanOpen => ContextUri.Length > 0 || Bvid.Length > 0;

    /// <summary>
    /// 用消息字段拼出评论卡片(<see cref="BiliDesk.Views.Windows.CommentCardWindow"/>)要的
    /// <see cref="CommentItem"/>。
    ///
    /// ★ 消息接口只给"那条评论的正文 / 作者 / 时间", 没有点赞数、图片、楼中楼 ——
    ///   这里如实留空, 卡片按"无图无回复"渲染即可。
    /// ★ 表情: msgfeed 不直接下发表情图, 但正文里的短代码(`[doge]`)可以拿本地表情面板
    ///   (与评论区同一个 `/x/emote/user/panel/web` 接口, 见 <see cref="CommentEmoteService"/>)
    ///   反查图片地址。不补这一步, 卡片里的表情就只会显示成 `[doge]` 文字。
    /// ★ 「收到的赞」通知里 item 的作者是"点赞的人", 而被赞的是**我自己的评论**:
    ///   所以点赞类把作者显示成"我"(Mid 用当前登录 mid), 否则会张冠李戴。
    /// </summary>
    public CommentItem ToCommentCardComment()
    {
        var selfMid = long.TryParse(SessionManager.Instance.Current.DedeUserID, out var v) ? v : 0;
        var isLike = Kind == MsgTab.Like;
        var item = new CommentItem
        {
            Rpid = CommentId,
            Mid = isLike ? selfMid : UserMid,
            UserName = isLike ? "我" : UserName,
            UserFace = isLike ? "" : UserFace,
            Content = Content,
            Ctime = Time,
            RcTime = TimeText,
            // 删除入口: 自己的评论可删, 别人的不可删(CanDelete 会按 Mid==SelfMid 判定)
            SelfMid = selfMid,
            LikeCount = 0,
            ReplyCount = 0,
            OwnerMid = 0
        };
        AttachEmotes(item);
        return item;
    }

    /// <summary>
    /// 按正文里的 `[短代码]` 从本地表情面板补全 <see cref="CommentItem.Emotes"/>。
    /// ★ 面板还没拉到(首次进入消息页时是异步预热的)时字典为空, 卡片先按文字显示;
    ///   面板到位后由页面重新调用本方法并刷新卡片(见 MessagesPage.EnsureFeedCardEmotes)。
    /// </summary>
    private void AttachEmotes(CommentItem item)
    {
        var text = item.Content;
        if (string.IsNullOrEmpty(text) || text.IndexOf('[') < 0) return;

        var byCode = Svc.CommentEmotes.ByCode;
        if (byCode.Count == 0) return;

        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '[')
            {
                var end = text.IndexOf(']', i + 1);
                // 短代码最长也就几十个字符, 避免为一堆孤立的 '[' 反复 IndexOf
                if (end > i && end - i <= 40)
                {
                    var code = text.Substring(i, end - i + 1);
                    if (!item.Emotes.ContainsKey(code)
                        && byCode.TryGetValue(code, out var emote)
                        && emote.Url.Length > 0)
                    {
                        item.Emotes[code] = new CommentEmote { Url = emote.Url, Size = emote.Size };
                    }
                    i = end + 1;
                    continue;
                }
            }
            i++;
        }
    }
}

/// <summary>一页互动消息</summary>
public class MsgFeedPage
{
    public List<MsgFeedItem> Items { get; } = new();

    /// <summary>还有下一页</summary>
    public bool HasMore { get; set; }

    /// <summary>下一页游标(接口 cursor.id / cursor.time)</summary>
    public long NextId { get; set; }
    public long NextTime { get; set; }
}
