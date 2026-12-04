using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;

namespace BiliDesk.Models;

// ★ 2026-11-07 由 Models.cs 拆分而来(纯移动、零逻辑改动)。本文件: 云端收藏夹与私信(会话 / 消息)

/// <summary>云端收藏夹(账号下的一个收藏夹分组)</summary>
public class FavFolder : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public long Id { get; set; }
    public string Title { get; set; } = "";

    private int _mediaCount;

    /// <summary>
    /// 夹内条目数。
    /// 带变更通知是因为"批量移出"之后这个数要跟着减 —— 而**不能**靠"从集合里移除再插回来"
    /// 来触发刷新: 那会重建收藏夹 chip 的容器, 而 RadioButton 的分组选中态是挂在容器上的,
    /// 容器一重建, 高亮就没了(用户看到的是"删了几个之后选中的收藏夹标签突然不亮了")。
    /// </summary>
    public int MediaCount
    {
        get => _mediaCount;
        set
        {
            if (_mediaCount == value) return;
            _mediaCount = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(MediaCount)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayText)));
        }
    }

    /// <summary>
    /// 某个**具体视频**是否在这个收藏夹里。
    /// 只有"按 rid 查收藏夹"接口(/x/v3/fav/folder/created/list-all?rid=)才会带上这个语义
    /// (响应里的 fav_state 字段); 普通的收藏夹列表接口不返回它, 此时保持 false。
    /// </summary>
    public bool HasVideo { get; set; }

    private bool _isCurrent;

    /// <summary>
    /// 是否是当前选中的收藏夹(收藏页 chip 的高亮)。
    /// 必须带通知: "从「我的」页点卡片进来"这类**程序切换**不经过用户点击,
    /// RadioButton 的选中态只能靠这里推过去 —— 否则数据换了、高亮还停在旧夹上,
    /// 看起来就像"点了 A 打开了 B"。
    /// </summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsCurrent)));
        }
    }

    /// <summary>下拉里显示的 "标题 (数量)"</summary>
    public string DisplayText => MediaCount > 0 ? $"{Title} ({MediaCount})" : Title;

    /// <summary>
    /// 收藏夹封面(「我的」页的文件夹卡片用)。
    /// created/list 接口才下发; 个别夹(比如刚建的空夹)可能为空串, 界面自己放兜底底色。
    /// </summary>
    public string Cover { get; set; } = "";

    /// <summary>隐私状态: 0=公开 1=私密(接口不下发时按 0 处理)</summary>
    public int Privacy { get; set; }

    public string PrivacyText => Privacy == 1 ? "私密" : "公开";

    /// <summary>
    /// 是否是账号的「默认收藏夹」。
    /// 默认夹**不允许删除**(B 站服务端也会拒绝), 界面据此隐藏/禁用删除入口。
    /// 解析口径: 按固定标题「默认收藏夹」识别 —— 该夹不允许改名/删除,
    /// 比位掩码 attr 稳(attr bit0 的语义在文档里有 0=默认 / 1=默认 两种说法)。
    /// </summary>
    public bool IsDefault { get; set; }
}

/// <summary>
/// 私信会话(消息页左侧列表的一项)。
/// 需要 INotifyPropertyChanged 是因为: 打开会话要清未读角标、发完消息要更新摘要,
/// 这两件事都发生在对象已经绑到界面上之后。
/// </summary>
public class MsgSession : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name)
        => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    /// <summary>对话对象的 UID(群聊时是群 id)</summary>
    public long TalkerId { get; set; }

    private string _name = "";
    public string Name
    {
        get => _name;
        set { if (_name == value) return; _name = value; Raise(nameof(Name)); Raise(nameof(DisplayName)); }
    }

    private string _face = "";
    public string Face
    {
        get => _face;
        set { if (_face == value) return; _face = value; Raise(nameof(Face)); }
    }

    private string _preview = "";
    /// <summary>最后一条消息的摘要</summary>
    public string Preview
    {
        get => _preview;
        set { if (_preview == value) return; _preview = value; Raise(nameof(Preview)); }
    }

    private string _timeText = "";
    /// <summary>最后活跃时间</summary>
    public string TimeText
    {
        get => _timeText;
        set { if (_timeText == value) return; _timeText = value; Raise(nameof(TimeText)); }
    }

    private int _unreadCount;
    public int UnreadCount
    {
        get => _unreadCount;
        set { if (_unreadCount == value) return; _unreadCount = value; Raise(nameof(UnreadCount)); Raise(nameof(HasUnread)); }
    }

    /// <summary>已读到的序号 / 服务端最新序号(标记已读用)</summary>
    public long AckSeqno { get; set; }
    public long MaxSeqno { get; set; }

    public bool HasUnread => UnreadCount > 0;

    /// <summary>服务端名字拿不到时兜底显示</summary>
    public string DisplayName => string.IsNullOrEmpty(Name) ? $"UID {TalkerId}" : Name;
}

/// <summary>
/// 私信里的「分享卡片」数据(issue #148)。
///
/// ★ 转发到私信的视频/番剧/专栏/动态等, 服务端下发的不是普通文字, 而是一条
///   **msg_type=7(分享消息)** 或 **msg_type=11(视频推送)** 的消息, content 是一段
///   说明"分享的是什么"的 JSON(bvid/title/thumb/author/url/source…)。
///   旧版把它当普通文字解, 只取出了 title ⇒ 界面上只剩一行标题、点了也不能跳转。
///   这里把它解析成一个可点击的卡片(见 <see cref="Helpers.MsgShareParser"/>)。
///
/// ★ 解析后只读: 界面只绑定、不再改。字段刻意做成纯数据, 方便单测。
/// </summary>
public sealed class MsgShare
{
    /// <summary>原始消息类型: 7 = 分享消息 / 11 = 视频推送</summary>
    public int MsgType { get; set; }

    /// <summary>msg_type=7 的 source 枚举(5=视频 6=专栏 7/16/17=番剧 8=音乐 …); 11 推送为 0</summary>
    public int Source { get; set; }

    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    /// <summary>视频 BV 号(能直接进内置播放器的那一类才有)</summary>
    public string Bvid { get; set; } = "";
    /// <summary>分享内容的跳转地址(视频常为空, 靠 bvid; 番剧/专栏等靠它)</summary>
    public string Url { get; set; } = "";
    public string Desc { get; set; } = "";

    /// <summary>是不是可以进内置播放器的视频分享</summary>
    public bool IsVideo { get; set; }

    /// <summary>类型文字: "视频" / "番剧" / "专栏" / "动态" / "直播" / "音乐" / "图文" / "分享"</summary>
    public string KindText { get; set; } = "";

    public bool HasCover => CoverUrl.Length > 0;

    /// <summary>会话列表里的一行摘要: "[视频] 标题"(标题空时退回 "[分享]")</summary>
    public string PreviewText
    {
        get
        {
            var title = Title.Length > 0 ? Title : "分享";
            return KindText.Length > 0 ? $"[{KindText}] {title}" : title;
        }
    }
}

/// <summary>一条私信</summary>
public class MsgItem : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public long SenderUid { get; set; }
    /// <summary>消息序号: 用它排序而不是靠接口返回顺序 —— 接口在新旧方向上没有稳定保证</summary>
    public long Seqno { get; set; }
    /// <summary>是不是自己发的(决定气泡靠左还是靠右)</summary>
    public bool IsMine { get; set; }
    public string Text { get; set; } = "";
    public string ImageUrl { get; set; } = "";
    public string TimeText { get; set; } = "";

    /// <summary>消息类型(msg_type)。1=文字 2=图片 6=自定义表情 7=分享 11=视频推送 18=系统提示 …</summary>
    public int MsgType { get; set; } = 1;

    /// <summary>
    /// 分享卡片数据(msg_type=7 分享 / 11 视频推送)。普通消息为 null。
    /// ★ 非 null 时界面渲染成可点击的视频/内容卡片; <see cref="Text"/> 保持空串,
    ///   所以既有的文字气泡判断(IsBubbleText 要求 Text.Length&gt;0)会自动不画气泡。
    /// </summary>
    public MsgShare? Share { get; set; }

    /// <summary>是否为分享卡片消息</summary>
    public bool IsShare => Share != null;

    /// <summary>秒级时间戳(排序/分组用; 0 = 接口没给)</summary>
    public long Timestamp { get; set; }

    /// <summary>
    /// 这条消息是不是"自定义表情"(msg_type=6)。
    /// ★ 它和图片消息结构一样(url + 宽高), 但界面上不该按 260px 的大图显示 ——
    ///   表情就是个 100px 左右的小图, 且**不要**套气泡底色。
    /// </summary>
    public bool IsEmote { get; set; }

    /// <summary>
    /// 正文里出现的表情: 短代码 → 表情。
    /// 私信的表情表来自 fetch_session_msgs 的 data.e_infos(整段会话一次性给出),
    /// 解析时把**这条消息真的用到**的那些挑出来挂在消息上, 渲染时就不用再查全局表。
    ///
    /// ★★ 这是个**可变字典**, 而且是 get-only 属性 —— 往里加东西**不会**让 WPF 重新求值绑定
    ///   (绑定读到的一直是同一个实例, 依赖属性也不会因为"内容变了"而触发变更回调)。
    ///   所以补表情之后必须显式调 <see cref="RaiseEmotesChanged"/>, 否则界面不会重建
    ///   (表现是"数据里明明有图, 气泡里还是短代码")。见 MessageText 里对 DataContext 的监听。
    /// </summary>
    public Dictionary<string, MsgEmote> Emotes { get; } = new();

    /// <summary>
    /// 通知界面"表情表内容变了, 请重建排版"。
    ///
    /// ★★★ 为什么需要它(2026-11-28 修"切页面回来表情变文字"的最后一公里):
    ///   本地表情面板是**懒加载**的 —— 私信历史先回来、面板后到。面板到位后
    ///   <see cref="ViewModels.MessagesViewModel"/> 会把缺的表情补进这个字典,
    ///   但字典是同一个实例, 绑定层看不出任何变化 ⇒ 气泡不会重排。
    ///   这里补一次 PropertyChanged, MessageText 收到后自己 Rebuild。
    /// </summary>
    public void RaiseEmotesChanged()
        => PropertyChanged?.Invoke(this,
            new System.ComponentModel.PropertyChangedEventArgs(nameof(Emotes)));

    private bool _showHeader = true;

    /// <summary>
    /// 微信式布局: 这一条要不要显示"头像 + 昵称"。
    ///
    /// ★ 连续同一个人发的消息只在**第一条**显示头像, 后面几条只留气泡 —— 这是微信的规矩,
    ///   也是长对话里能一眼看出"谁连着说了三句"的关键。分组由 VM 在加载完消息后统一算
    ///   (见 MessagesViewModel.MarkGroups), 不放在解析里: 解析时还看不到前后关系。
    /// ★ 必须带变更通知: 分组是在消息**已经绑到界面之后**才补算的, 不通知的话
    ///   ItemsControl 里那一条仍然显示着上一次的 ShowHeader(表现为"发完第二条还是带头像")。
    /// </summary>
    public bool ShowHeader
    {
        get => _showHeader;
        set
        {
            if (_showHeader == value) return;
            _showHeader = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ShowHeader)));
        }
    }

    /// <summary>同一个人连续消息之间的紧凑间距(不显示头像的那些)</summary>
    public bool Compact => !ShowHeader;

    public bool IsImage => ImageUrl.Length > 0 && !IsEmote;
    public bool IsText => ImageUrl.Length == 0;
    public bool IsSystem => MsgType == 18;

    /// <summary>纯文字气泡(不含图片/表情), 决定要不要画气泡底</summary>
    public bool IsBubbleText => IsText && Text.Length > 0 && !IsSystem;
}

