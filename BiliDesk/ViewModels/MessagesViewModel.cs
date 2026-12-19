using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// B 站消息页。
///
/// 顶部四个 Tab: 聊天列表 / 回复我的 / @我的 / 收到的赞。
/// 前三个互动 Tab 各自持有一个 <see cref="MsgFeedViewModel"/>, 聊天 Tab 仍是
/// "左会话列表 + 右聊天内容"的两栏结构。
///
/// 私信气泡是微信式(左边对方 / 右边自己), 支持表情与图片。
/// </summary>
public class MessagesViewModel : ObservableObject
{
    // ---------------------------------------------------------------- 会话(聊天 Tab)

    public ObservableCollection<MsgSession> Sessions { get; } = new();
    public ObservableCollection<MsgItem> Messages { get; } = new();

    // ---------------------------------------------------------------- 互动 Tab

    public MsgFeedViewModel ReplyFeed { get; } = new(MsgTab.Reply);
    public MsgFeedViewModel AtFeed { get; } = new(MsgTab.At);
    public MsgFeedViewModel LikeFeed { get; } = new(MsgTab.Like);

    // ---------------------------------------------------------------- 状态字段

    private bool _loading;
    private string _error = "";
    private MsgSession? _current;
    private bool _threadLoading;
    private string _threadError = "";
    private string _draft = "";
    private bool _sending;
    private bool _uploadingImage;

    private MsgTab _tab = MsgTab.Chat;
    private MsgUnread _unread = new();
    private bool _emojiPanelOpen;

    private string _myName = "";
    private string _myFace = "";
    private bool _myProfileLoaded;

    public MessagesViewModel()
    {
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        SendCommand = new RelayCommand(() => _ = SendAsync());
        LoadMoreCommand = new RelayCommand(() => _ = LoadOlderAsync());
        ToggleEmojiPanelCommand = new RelayCommand(() => EmojiPanelOpen = !EmojiPanelOpen);

        // 表情面板共用 Svc.CommentEmotes 单例: 面板三态(加载中/错误/有没有)
        // 都由它驱动。Changed 在任意线程触发(网络回调), 这里统一切回 UI 线程再推属性 ——
        // 否则"从线程池改绑在界面上的属性"会抛跨线程异常。
        // 用显式 Detach 收尾: 服务是单例, 若 VM 被重建而订阅不退,
        // 服务会一直握着旧 VM(它又握着整份 Messages), 等于把整段会话钉在内存里。
        Svc.CommentEmotes.Changed += OnEmoteServiceChanged;

        // 集合本身的变化也要推一次派生属性:
        // HasMessages / HasMoreHistory 是算出来的(看 Messages.Count), 而消息集合在
        // "加载会话 / 往上翻页插入 / 乐观追加"三条路径上都会变 —— 只靠各调用点手动
        // OnPropertyChanged 迟早漏一处(漏了的表现是"有消息了但'加载失败'的提示还压在上面")。
        // 骨架屏: 左右两栏各一套(见 ShowListSkeleton / ShowThreadSkeleton)
        Sessions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowListSkeleton));

        Messages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowThreadSkeleton));
            OnPropertyChanged(nameof(HasMessages));
            OnPropertyChanged(nameof(HasMoreHistory));
        };
    }

    // ---------------------------------------------------------------- 基础状态

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            OnPropertyChanged(nameof(ShowListSkeleton));
        }
    }

    public string Error { get => _error; private set => SetProperty(ref _error, value); }

    /// <summary>
    /// 左栏会话列表骨架: 正在拉会话、而且一条都没有。
    /// 只判会话数: 消息页左栏是"会话列表", 拉会话时才该铺行;
    /// 右栏另有一套(ShowThreadSkeleton), 两者互不影响。
    /// </summary>
    public bool ShowListSkeleton => SkeletonPolicy.ShouldShow(Loading, Sessions.Count);

    /// <summary>当前选中的 Tab</summary>
    public MsgTab Tab
    {
        get => _tab;
        set
        {
            if (!SetProperty(ref _tab, value)) return;
            OnPropertyChanged(nameof(IsChatTab));
            OnPropertyChanged(nameof(IsReplyTab));
            OnPropertyChanged(nameof(IsAtTab));
            OnPropertyChanged(nameof(IsLikeTab));
            OnPropertyChanged(nameof(IsFeedTab));
            OnPropertyChanged(nameof(TabIsChat));
            OnPropertyChanged(nameof(TabIsReply));
            OnPropertyChanged(nameof(TabIsAt));
            OnPropertyChanged(nameof(TabIsLike));
            // CurrentFeed 是算出来的属性, 不通知的话界面上 {Binding CurrentFeed.Items}
            // 永远停在旧那个 Tab 的列表上 —— 表现为"切了 Tab 内容不变"。
            OnPropertyChanged(nameof(CurrentFeed));
            // 切 Tab 时把表情面板收起来: 它属于输入框, 不该跟着跑到互动列表上
            EmojiPanelOpen = false;
            _ = OnTabChangedAsync();
        }
    }

    public bool IsChatTab => _tab == MsgTab.Chat;
    public bool IsReplyTab => _tab == MsgTab.Reply;
    public bool IsAtTab => _tab == MsgTab.At;
    public bool IsLikeTab => _tab == MsgTab.Like;

    /// <summary>
    /// 四个 RadioButton 的 IsChecked 都绑到这里(双向)。
    ///
    /// 为什么不让界面自己管选中态: RadioButton 的 IsChecked 一旦只由"用户点击"驱动,
    /// 代码里改 <see cref="Tab"/>(比如"点未读角标跳到回复页")就不会反映到界面上 ——
    /// 表现为"内容已经是回复列表, 高亮的还是聊天列表"。
    /// 绑成 TwoWay 之后 VM 是唯一数据源, 两边不会再各说各话。
    /// setter 只认 true: 分组切换时 WPF 会把另一颗置 false, 那一下不该触发任何动作。
    /// </summary>
    public bool TabIsChat
    {
        get => _tab == MsgTab.Chat;
        set { if (value) Tab = MsgTab.Chat; }
    }

    public bool TabIsReply
    {
        get => _tab == MsgTab.Reply;
        set { if (value) Tab = MsgTab.Reply; }
    }

    public bool TabIsAt
    {
        get => _tab == MsgTab.At;
        set { if (value) Tab = MsgTab.At; }
    }

    public bool TabIsLike
    {
        get => _tab == MsgTab.Like;
        set { if (value) Tab = MsgTab.Like; }
    }

    /// <summary>三个互动 Tab 中的任意一个(它们共用同一个列表容器)</summary>
    public bool IsFeedTab => _tab != MsgTab.Chat;

    /// <summary>当前 Tab 对应的互动列表(聊天 Tab 下为 null)</summary>
    public MsgFeedViewModel? CurrentFeed => _tab switch
    {
        MsgTab.Reply => ReplyFeed,
        MsgTab.At => AtFeed,
        MsgTab.Like => LikeFeed,
        _ => null
    };

    // ---------------------------------------------------------------- 未读角标

    public int UnreadChat => _unread.Chat;
    public int UnreadReply => _unread.Reply;
    public int UnreadAt => _unread.At;
    public int UnreadLike => _unread.Like;

    public bool HasUnreadChat => _unread.Chat > 0;
    public bool HasUnreadReply => _unread.Reply > 0;
    public bool HasUnreadAt => _unread.At > 0;
    public bool HasUnreadLike => _unread.Like > 0;

    private void RaiseUnread()
    {
        OnPropertyChanged(nameof(UnreadChat));
        OnPropertyChanged(nameof(UnreadReply));
        OnPropertyChanged(nameof(UnreadAt));
        OnPropertyChanged(nameof(UnreadLike));
        OnPropertyChanged(nameof(HasUnreadChat));
        OnPropertyChanged(nameof(HasUnreadReply));
        OnPropertyChanged(nameof(HasUnreadAt));
        OnPropertyChanged(nameof(HasUnreadLike));
    }

    // ---------------------------------------------------------------- 我的资料(微信式右侧头像)

    /// <summary>我的昵称(拿不到时界面显示"我")</summary>
    public string MyName
    {
        get => string.IsNullOrEmpty(_myName) ? "我" : _myName;
        private set { _myName = value; OnPropertyChanged(nameof(MyName)); }
    }

    public string MyFace { get => _myFace; private set => SetProperty(ref _myFace, value); }

    /// <summary>对方昵称/头像(微信式左侧)</summary>
    public string PeerName => _current?.DisplayName ?? "";
    public string PeerFace => _current?.Face ?? "";

    // ---------------------------------------------------------------- 会话状态

    /// <summary>当前选中的会话(ListBox 的 SelectedItem 双向绑过来)</summary>
    public MsgSession? Current
    {
        get => _current;
        set
        {
            if (!SetProperty(ref _current, value)) return;
            OnPropertyChanged(nameof(HasCurrent));
            OnPropertyChanged(nameof(CurrentTitle));
            // CanType 也要跟着通知: 输入框与图片按钮的 IsEnabled 绑的是它 ——
            // 漏掉的话选中会话之后输入框仍然禁用(输入框无法点击)。
            // 表情按钮绑 HasCurrent 同理, 那条已经通知了。
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanType));
            OnPropertyChanged(nameof(PeerName));
            OnPropertyChanged(nameof(PeerFace));
            OnPropertyChanged(nameof(ThreadSkeletonKind));
        }
    }

    public bool HasCurrent => _current != null;
    public string CurrentTitle => _current?.DisplayName ?? "";

    /// <summary>当前会话里是否有消息(决定"加载失败"提示要不要占位)</summary>
    public bool HasMessages => Messages.Count > 0;

    public bool ThreadLoading
    {
        get => _threadLoading;
        private set
        {
            if (!SetProperty(ref _threadLoading, value)) return;
            OnPropertyChanged(nameof(ShowThreadSkeleton));
        }
    }

    /// <summary>
    /// 右栏消息流骨架: 正在拉这个会话的消息(整段拉取期间都盖着, 含分批入列阶段)。
    /// 只判 ThreadLoading 而不是"消息数为 0": 分批入列时第一条进集合就会让
    /// Messages.Count &gt; 0, 骨架提前收起、界面露出从顶部开始排的消息 —— 正是
    /// "点进长消息后从最上方不断瞬移下来"的观感来源。拉取完成前骨架一直盖着,
    /// 页面侧同时把消息列表压透明, 完成后一次滚到底再显示。
    /// </summary>
    public bool ShowThreadSkeleton => ThreadLoading;

    /// <summary>
    /// 右栏消息骨架的版式: 官方通知会话(创作助手/社区中心等)是居中 480 宽的通知卡片,
    /// 普通会话是"头像 + 元信息 + 气泡"的行式版式。两种一屏能铺的数量和位置完全不同,
    /// 用错版式会在骨架消失的瞬间整块高度骤变(与动态页 ListRow/DynamicCard 同一个坑)。
    /// Current 变化时必须通知本属性, 否则切进官方会话骨架还是上一条会话的版式。
    /// </summary>
    public SkeletonKind ThreadSkeletonKind => _current?.IsOfficialNotifySession == true
        ? SkeletonKind.NotifyCard
        : SkeletonKind.MessageThread;

    public string ThreadError { get => _threadError; private set => SetProperty(ref _threadError, value); }

    /// <summary>输入框内容(空/全空白时发送按钮会自己变灰)</summary>
    public string Draft
    {
        get => _draft;
        set { if (SetProperty(ref _draft, value)) OnPropertyChanged(nameof(CanSend)); }
    }

    public bool Sending { get => _sending; private set => SetProperty(ref _sending, value); }

    /// <summary>正在上传图片(界面上显示"正在发送图片…", 同时禁用输入)</summary>
    public bool UploadingImage
    {
        get => _uploadingImage;
        private set
        {
            if (!SetProperty(ref _uploadingImage, value)) return;
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanType));
        }
    }

    /// <summary>输入框有内容且不是正在发送 → 发送按钮可用</summary>
    public bool CanSend => !_sending && !_uploadingImage && !string.IsNullOrWhiteSpace(_draft) && _current != null;

    /// <summary>输入框可用(发送中/上传中也允许继续打字, 只是发不出去)</summary>
    public bool CanType => _current != null && !_uploadingImage;

    // ---------------------------------------------------------------- 表情面板

    /// <summary>表情面板是否展开(内嵌在输入区上方, 不用 Popup)</summary>
    public bool EmojiPanelOpen
    {
        get => _emojiPanelOpen;
        set
        {
            if (!SetProperty(ref _emojiPanelOpen, value)) return;
            // 面板数据用 Svc.CommentEmotes 单例缓存(与评论区共用一份):
            // 同一个接口(business=reply)、同一份解析, 私信不必再单独拉一遍。
            if (value) _ = Svc.CommentEmotes.EnsureLoadedAsync();
        }
    }

    public bool EmojiLoading => Svc.CommentEmotes.IsLoading;
    public string EmojiError => Svc.CommentEmotes.Error;

    /// <summary>
    /// 表情包分组(面板按包横向分组显示)。
    /// 直接暴露单例服务里的那个集合实例: 绑一次 ItemsSource 就够, 之后增删由集合通知驱动。
    /// </summary>
    public ObservableCollection<MsgEmotePackage> EmotePackages => Svc.CommentEmotes.Packages;

    /// <summary>面板里是否真的有表情可点(决定错误提示要不要占位)</summary>
    public bool HasEmotes => Svc.CommentEmotes.HasEmotes;

    // ---------------------------------------------------------------- 命令

    public ICommand RefreshCommand { get; }
    public ICommand SendCommand { get; }
    public ICommand LoadMoreCommand { get; }
    public ICommand ToggleEmojiPanelCommand { get; }

    // ---------------------------------------------------------------- 加载

    /// <summary>页面进入时调一次: 会话列表 + 未读数 + 我的资料</summary>
    public async Task LoadAsync()
    {
        if (Loading) return;
        if (!Svc.Session.HasLogin)
        {
            Error = "查看消息需要先登录 B 站账号";
            return;
        }

        Loading = true;
        Error = "";
        MsgSession? reload = null;
        // 三件事互不依赖, 一起发出去 —— 串行的话首屏要多等两三个往返
        var sessionsTask = Svc.Api.GetMsgSessionsAsync();
        var unreadTask = Svc.Api.GetMsgUnreadAsync();
        var profileTask = LoadMyProfileAsync();
        // 表情面板不要在首屏同一拍去拉:
        // 它会在返回后触发一轮"缺表情消息补全 + 气泡重建", 和首屏渲染撞在一起就是明显卡顿。
        // 这里延到 ApplicationIdle(首屏画完)再拉; 补全本身也分帧进行(见 FillMissingEmotes)。
        var warmupDispatcher = System.Windows.Application.Current?.Dispatcher;
        if (warmupDispatcher != null)
            _ = warmupDispatcher.BeginInvoke(
                new Action(() => _ = Svc.CommentEmotes.EnsureLoadedAsync()),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        else
            _ = Svc.CommentEmotes.EnsureLoadedAsync();
        try
        {
            var (ok, err, sessions) = await sessionsTask;
            if (!ok || sessions == null)
            {
                Error = err ?? "会话列表加载失败";
                return;
            }

            // 重建列表时尽量保持"原来打开的那个会话"还开着, 而不是粗暴跳回第一个
            var keepId = _current?.TalkerId ?? 0;
            // 外部入口(UP 主页「私信」): 指定的会话优先。先把 pending 存成快照,
            // 下面 Sessions.Clear / 重建期间不会被改动。
            var pendingId = _pendingTalkerId;
            var pendingName = _pendingTalkerName;
            var pendingFace = _pendingTalkerFace;

            Sessions.Clear();
            foreach (var s in sessions.OrderByDescending(x => x.TimeText)) Sessions.Add(s);

            // 指定的会话可能还没在列表里(从未聊过): 造一条占位插到最前,
            // 不能被下面的"默认选第一个会话"覆盖掉。
            MsgSession? pending = null;
            if (pendingId > 0)
                pending = Sessions.FirstOrDefault(s => s.TalkerId == pendingId)
                          ?? EnsureSession(pendingId, pendingName, pendingFace);
            ClearPendingTalker();

            if (Sessions.Count == 0)
            {
                Error = "没有会话记录";
                return;
            }

            reload = pending ?? Sessions.FirstOrDefault(s => s.TalkerId == keepId) ?? Sessions[0];
            Current = reload;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            Loading = false;

            // 两个附属请求放在 finally 里等: 上面几条 return 分支会让它们变成
            // "没人观察的任务"(异常被吞掉、角标也永远不更新)。它们自己内部已经
            // try/catch 过, 失败只是没有角标, 不影响主列表。
            try
            {
                _unread = await unreadTask;
                RaiseUnread();
            }
            catch { /* 角标拿不到不影响页面 */ }
            try { await profileTask; } catch { /* 资料拿不到就显示"我" */ }
        }

        if (reload != null) await LoadThreadAsync(reload);
    }

    /// <summary>刷新当前 Tab(顶部的刷新按钮)</summary>
    public async Task RefreshAsync()
    {
        if (!Svc.Session.HasLogin)
        {
            Error = "查看消息需要先登录 B 站账号";
            return;
        }

        if (_tab == MsgTab.Chat)
        {
            await LoadAsync();
            return;
        }

        // 互动 Tab: 重拉当前列表 + 顺手把角标刷新一次
        var feed = CurrentFeed;
        if (feed != null) await feed.RefreshAsync();
        await RefreshUnreadAsync();
    }

    /// <summary>只刷新未读角标</summary>
    public async Task RefreshUnreadAsync()
    {
        try
        {
            _unread = await Svc.Api.GetMsgUnreadAsync();
            RaiseUnread();
        }
        catch { /* 角标失败不影响列表 */ }
    }

    /// <summary>
    /// 外部入口(UP 主页「私信」): 打开与指定 UP 的私信会话。
    ///
    /// 会话可能还不在列表里(从未聊过) —— 那就先造一条占位会话插到最前面,
    /// 打开后照常拉历史; 没有历史会显示"还没有聊过, 发条消息打个招呼吧"。
    /// 会话列表还没加载过时不要凭空塞(稍后的 LoadAsync 会 Sessions.Clear 覆盖),
    /// 改记到 _pendingTalkerId, 交给 LoadAsync 填充完会话后选中目标。
    /// </summary>
    public async Task OpenConversationAsync(long mid, string name = "", string face = "")
    {
        if (mid <= 0) return;
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("私信需要先登录"); return; }

        // 确保停在「聊天」Tab: 用户上次可能停在「回复我的」等互动 Tab, 那上面看不到会话栏。
        Tab = MsgTab.Chat;

        // 正在拉会话列表: 记下目标, 等这次加载收尾时选中(若它已过了选择阶段, 再自己补一次)
        if (Loading)
        {
            SetPendingTalker(mid, name, face);
            while (Loading) await Task.Delay(50);
            if (_pendingTalkerId == mid)
            {
                ClearPendingTalker();
                var s = EnsureSession(mid, name, face);
                Current = s;
                await LoadThreadAsync(s);
            }
            return;
        }

        // 还没加载过会话列表: 走正常首屏加载, 由它消费 pending
        if (Sessions.Count == 0)
        {
            SetPendingTalker(mid, name, face);
            await LoadAsync();
            return;
        }

        var session = EnsureSession(mid, name, face);
        Current = session;
        await LoadThreadAsync(session);
    }

    private void SetPendingTalker(long mid, string name, string face)
    {
        _pendingTalkerId = mid;
        _pendingTalkerName = name ?? "";
        _pendingTalkerFace = face ?? "";
    }

    private void ClearPendingTalker()
    {
        _pendingTalkerId = 0;
        _pendingTalkerName = "";
        _pendingTalkerFace = "";
    }

    /// <summary>取(没有就新建一条插到最前)某 UP 的会话项。</summary>
    private MsgSession EnsureSession(long mid, string name, string face)
    {
        var existing = Sessions.FirstOrDefault(s => s.TalkerId == mid);
        if (existing != null)
        {
            // 服务端会话偶尔缺昵称/头像: 用调用方知道的信息补上(不覆盖已有值)
            if (!string.IsNullOrEmpty(name) && string.IsNullOrEmpty(existing.Name)) existing.Name = name;
            if (!string.IsNullOrEmpty(face) && string.IsNullOrEmpty(existing.Face)) existing.Face = face;
            return existing;
        }

        var created = new MsgSession
        {
            TalkerId = mid,
            Name = name ?? "",
            Face = face ?? "",
            Preview = "还没有聊过, 发条消息打个招呼吧",
        };
        Sessions.Insert(0, created);
        return created;
    }

    private async Task OnTabChangedAsync()
    {
        var feed = CurrentFeed;
        if (feed == null) return;

        await feed.EnsureLoadedAsync();

        // 进入某个 Tab 即视为"看过了": 本地把对应角标清零。
        // 不清服务端 —— 官方消息中心也是打开即本地清零, 下次刷新时以服务端为准。
        switch (_tab)
        {
            case MsgTab.Reply: _unread.Reply = 0; break;
            case MsgTab.At: _unread.At = 0; break;
            case MsgTab.Like: _unread.Like = 0; break;
        }
        RaiseUnread();
    }

    /// <summary>我的昵称与头像(nav 接口)。失败就退回"我" + 无头像。</summary>
    private async Task LoadMyProfileAsync()
    {
        if (_myProfileLoaded) return;
        try
        {
            var (ok, _, user) = await Svc.Api.GetUserStateAsync();
            if (!ok || user == null || !user.IsLogin) return;
            MyName = user.Name;
            MyFace = user.Face;
            _myProfileLoaded = true;
        }
        catch { /* 拿不到就显示"我" */ }
    }

    // ---------------------------------------------------------------- 会话内容

    /// <summary>最近一次被请求打开的会话(上一个还没加载完时先记下来)</summary>
    private MsgSession? _pendingThread;

    /// <summary>当前正在加载的那个会话</summary>
    private MsgSession? _loadingThread;

    // 外部入口(UP 主页「私信」)指定要打开的会话: 会话列表还没加载好时先记下来,
    // 等 LoadAsync 拉完会话再选中它 —— 否则会被"默认选第一个会话"覆盖掉。
    private long _pendingTalkerId;
    private string _pendingTalkerName = "";
    private string _pendingTalkerFace = "";

    /// <summary>
    /// 加载某个会话的私信内容。
    ///
    /// 这里用"最新一次请求说了算"的写法, 而不是"正在加载就直接 return" ——
    /// 后者会把加载期间的点击静默丢掉: 首次进入时那条请求往往最慢, 用户这时点别的会话,
    /// 看到的就是"点了没反应"。现在改成记下最后点的那个, 等当前这次跑完立刻补上。
    /// </summary>
    public async Task LoadThreadAsync(MsgSession? session)
    {
        if (session == null) return;

        // 先把标题切过去, 让点击有即时反馈(不必等接口回来)
        Current = session;

        if (ThreadLoading)
        {
            // 被重复请求的是同一个会话(例如"选中变化"和"加载完成"两条路径撞在一起)就不用排队重来
            if (!ReferenceEquals(_loadingThread, session)) _pendingThread = session;
            return;
        }

        ThreadLoading = true;
        try
        {
            var target = session;
            while (target != null)
            {
                _pendingThread = null;
                _loadingThread = target;
                await LoadThreadCoreAsync(target);
                target = _pendingThread; // 期间用户又点了别的会话 → 接着加载它
            }
        }
        finally
        {
            _loadingThread = null;
            _pendingThread = null;
            ThreadLoading = false;
        }
    }

    private async Task LoadThreadCoreAsync(MsgSession session)
    {
        ThreadError = "";
        Messages.Clear();
        // 换会话就把"已到头"的标记清掉: 上一个会话翻完了, 不代表这个会话也没有更早的消息
        _noMoreHistory = false;
        OnPropertyChanged(nameof(HasMoreHistory));
        try
        {
            var (ok, err, items, hasMore) = await Svc.Api.GetMsgHistoryAsync(session.TalkerId);
            if (!ok || items == null)
            {
                ThreadError = err ?? "私信内容加载失败";
                return;
            }
            // 消息气泡是 RichTextBox, 一次性 Add 三十条
            // 会让同一帧里建三十棵富文本树。先算好分组, 再分批入列、每批让一帧, 把建树摊开。
            MarkGroups(items);
            var added = 0;
            foreach (var m in items)
            {
                Messages.Add(m);
                if (++added % 8 == 0) await YieldBackgroundAsync();
            }
            // 服务端 e_infos 会漏掉"我自己发的"表情 —— 用本地面板补上(见 AttachEmotes)
            FillMissingEmotes();
            if (Messages.Count == 0) ThreadError = "还没有聊过, 发条消息打个招呼吧";

            // 首屏一次就拿全了(没有更早的) ⇒ 不必显示"查看更早的消息"
            if (!hasMore) _noMoreHistory = true;
            OnPropertyChanged(nameof(HasMoreHistory));

            // 顺带把会话标成已读: 未读角标清掉, 服务端也同步一下
            var lastSeq = Messages.Count > 0 ? Messages[^1].Seqno : 0;
            if (lastSeq > 0)
            {
                session.UnreadCount = 0;
                _ = Svc.Api.MarkMsgReadAsync(session.TalkerId, lastSeq);
                // 会话 Tab 的角标也跟着减一次
                if (_unread.Chat > 0) _unread.Chat--;
                RaiseUnread();
            }
        }
        catch (Exception ex)
        {
            ThreadError = ex.Message;
        }
    }

    /// <summary>
    /// 计算"哪些消息要显示头像"(微信式分组)。
    ///
    /// 规则: 同一个人连续发的消息, 只在第一条显示头像 + 昵称;
    /// 换人(或中间夹了系统提示)就重新开一组。系统提示永远不显示头像。
    /// 单独抽出来是因为"发完消息追加一条"之后也要重算末尾这一组 ——
    /// 否则刚发的第二条还会带着头像, 和上面那几条不一样。
    /// </summary>
    private void MarkGroups() => MarkGroups(Messages);

    /// <summary>在入列前按顺序算好 ShowHeader(批量加消息时不至于先渲染错分组)。</summary>
    private static void MarkGroups(IEnumerable<MsgItem> items)
    {
        // 分组键用"IsMine ? 0 : SenderUid"而不是裸 SenderUid:
        // 自己发的消息里, 服务端回来的带真实 mid, 乐观追加的那条填的是 MyMid
        // (取不到时是 -1) —— 直接用 SenderUid 会让"刚发的这条"另起一组,
        // 界面上表现为自己连着发的两句之间突然又冒出一次头像。
        long prevKey = long.MinValue;
        foreach (var m in items)
        {
            if (m.IsSystem)
            {
                m.ShowHeader = true;
                prevKey = long.MinValue;
                continue;
            }

            // 官方通知卡片(创作助手/社区中心等)不显示外层头像与昵称/时间(与网页版 MsgNotify 一致),
            // 并且要断开分组: 卡片之后即使还是同一个发送者, 下一条普通消息也应重新显示头像。
            if (m.IsNotify)
            {
                m.ShowHeader = false;
                prevKey = long.MinValue;
                continue;
            }

            var key = m.IsMine ? 0 : m.SenderUid;
            m.ShowHeader = key != prevKey;
            prevKey = key;
        }
    }

    /// <summary>把 UI 线程让到 Background 一帧(让布局/渲染先跑, 避免一次建太多气泡卡住)。</summary>
    private static async Task YieldBackgroundAsync()
    {
        if (System.Windows.Application.Current?.Dispatcher == null) return;
        await System.Windows.Threading.Dispatcher.Yield(
            System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>加载更早的消息(向上翻页)</summary>
    public async Task LoadOlderAsync()
    {
        var session = _current;
        if (session == null || ThreadLoading || Messages.Count == 0) return;

        var firstSeq = Messages[0].Seqno;
        if (firstSeq <= 0) return;

        try
        {
            var (ok, _, items, hasMore) = await Svc.Api.GetMsgHistoryAsync(session.TalkerId, 30, firstSeq);
            if (!ok || items == null || items.Count == 0)
            {
                // 翻不出东西 = 到头了: 把入口收起来, 免得用户反复点
                _noMoreHistory = true;
                OnPropertyChanged(nameof(HasMoreHistory));
                return;
            }
            if (!hasMore)
            {
                _noMoreHistory = true;
            }

            // 往前插: 倒序插到 0 之前, 保持"旧 → 新"
            for (var i = items.Count - 1; i >= 0; i--) Messages.Insert(0, items[i]);
            MarkGroups();
        }
        catch { /* 翻页失败保持现状 */ }
    }

    private bool _noMoreHistory;

    /// <summary>
    /// 是否显示"查看更早的消息"入口。
    /// 必须同时满足"有会话 + 有消息 + 还没翻到头" —— 空会话上挂一个"查看更早"是没意义的,
    /// 点了也只会静默返回, 用户会以为按钮坏了。
    /// </summary>
    public bool HasMoreHistory
        => _current != null && Messages.Count > 0 && !_noMoreHistory;

    // ---------------------------------------------------------------- 发送

    /// <summary>发送当前输入框里的文字(含表情短代码)</summary>
    public async Task SendAsync()
    {
        var session = _current;
        if (session == null || _sending) return;
        var text = (_draft ?? "").Trim();
        if (text.Length == 0) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("发送私信需要先登录");
            return;
        }

        Sending = true;
        OnPropertyChanged(nameof(CanSend));
        try
        {
            var (ok, err) = await Svc.Api.SendMsgAsync(session.TalkerId, text);
            if (!ok)
            {
                Svc.Toast.Show("发送失败: " + (err ?? "未知错误"));
                return;
            }

            // 乐观追加一条, 不等服务端回包: 体验上"发出去就出现"比等一秒重要得多
            var item = new MsgItem
            {
                SenderUid = MyMid,
                IsMine = true,
                Text = text,
                MsgType = 1,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Seqno = Messages.Count > 0 ? Messages[^1].Seqno + 1 : 1,
                TimeText = DateTime.Now.ToString("MM-dd HH:mm")
            };
            // 用本地表情表把这条消息的表情挂上, 否则刚发的表情会显示成短代码
            AttachEmotes(item);
            AppendMessage(item);

            session.Preview = MsgContentParser.ToPreview(text);
            session.TimeText = DateTime.Now.ToString("MM-dd HH:mm");
            Draft = "";
            // 表情面板保持展开: 用户常常要连发几个表情, 每发一条就收起来会让人反复点开。
        }
        finally
        {
            Sending = false;
            OnPropertyChanged(nameof(CanSend));
        }
    }

    /// <summary>
    /// 上传并发送一张图片。
    /// 选完就发, 不做二次确认 —— 微信也是这个流程; 多一步确认只会让发图变慢。
    /// </summary>
    public async Task SendImageAsync(string filePath)
    {
        var session = _current;
        if (session == null) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("发送图片需要先登录");
            return;
        }

        UploadingImage = true;
        try
        {
            var (ok, err, url, w, h) = await Svc.Api.UploadMsgImageAsync(filePath);
            if (!ok || url.Length == 0)
            {
                Svc.Toast.Show("图片上传失败: " + (err ?? "未知错误"));
                return;
            }

            // 上传期间用户可能已经切到别的会话 —— 那就别把图发错人
            if (!ReferenceEquals(_current, session)) return;

            var (sent, sendErr) = await Svc.Api.SendMsgImageAsync(session.TalkerId, url, w, h);
            if (!sent)
            {
                Svc.Toast.Show("发送失败: " + (sendErr ?? "未知错误"));
                return;
            }

            AppendMessage(new MsgItem
            {
                SenderUid = MyMid,
                IsMine = true,
                ImageUrl = url,
                MsgType = 2,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Seqno = Messages.Count > 0 ? Messages[^1].Seqno + 1 : 1,
                TimeText = DateTime.Now.ToString("MM-dd HH:mm")
            });

            session.Preview = "[图片]";
            session.TimeText = DateTime.Now.ToString("MM-dd HH:mm");
        }
        finally
        {
            UploadingImage = false;
        }
    }

    /// <summary>追加一条自己发的消息并重算分组(末尾这一组要合并进去)</summary>
    private void AppendMessage(MsgItem item)
    {
        Messages.Add(item);
        MarkGroups();
    }

    /// <summary>我的 UID(乐观追加的消息要填 sender_uid, 否则分组会把它当成对方)</summary>
    private long MyMid
        => long.TryParse(Svc.Session.Current.DedeUserID, out var v) ? v : -1;

    // ---------------------------------------------------------------- 表情

    /// <summary>把表情短代码插到草稿末尾(输入框没有光标位置概念时最稳的插入方式)</summary>
    public void InsertEmote(MsgEmote emote)
    {
        if (emote == null || emote.Text.Length == 0) return;
        Draft = (_draft ?? "") + emote.Text;
    }

    /// <summary>
    /// 给一条消息挂上它用到的表情(乐观追加时用; 加载完历史后也用它补全)。
    ///
    /// 服务端 `data.e_infos` 经常漏掉"我自己发的"表情(对方发的表情基本都在, 我发的经常整条 e_infos
    /// 都是 null), 切页面回来表情就变成文字。漏掉的那些这里用本地表情面板补 ——
    /// 面板覆盖 362 个常用短代码, 与私信是同一个接口, 图地址完全一致。
    /// 只从真实表里查(面板), 不凭"正文里有方括号"造表情: 用户可能真在写 `[0]`、`[待办]`。
    /// </summary>
    private bool AttachEmotes(MsgItem item)
    {
        if (item.Text.Length == 0) return false;

        var added = false;
        foreach (var code in MsgContentParser.Shortcodes(item.Text))
        {
            if (item.Emotes.ContainsKey(code)) continue;          // 服务端 e_infos 已给, 优先
            var emote = Svc.CommentEmotes.FindByCode(code);
            if (emote == null) continue;                          // 两张表都没有 ⇒ 按文字显示
            item.Emotes[code] = emote;
            added = true;
        }

        if (added) item.RaiseEmotesChanged();
        return added;
    }

    /// <summary>
    /// 面板到位后, 把当前会话里"缺表情"的消息补一遍。
    ///
    /// 面板是懒加载的: 私信历史往往先回来、面板后到。没这一步的话,
    /// "先打开私信页、再点表情按钮"这条路上, 已经显示成短代码的那些消息永远不会变成图。
    /// 分帧补: 每条消息补完表情都会让它的气泡重建(FlowDocument),
    /// 一次性补几十条会在 UI 线程上排一大摞, 表现就是"刚进私信页卡一下"。
    /// 这里每补一条就 Background 让一帧, 把重建摊到多帧里。
    /// </summary>
    private async void FillMissingEmotes()
    {
        if (Svc.CommentEmotes.Packages.Count == 0) return;
        // 快照: 补的过程中用户可能发消息/切会话改了集合
        var snapshot = Messages.ToList();
        foreach (var item in snapshot)
        {
            if (item.IsSystem || item.Text.Length == 0) continue;
            if (!AttachEmotes(item)) continue;
            if (System.Windows.Application.Current?.Dispatcher != null)
                await System.Windows.Threading.Dispatcher.Yield(
                    System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    /// <summary>表情面板数据变化(加载完成 / 退出登录清空)时刷新面板三态, 并补全缺失的表情。</summary>
    private void OnEmoteServiceChanged()
    {
        // Changed 可能来自网络回调(线程池): 碰界面绑定必须回 UI 线程
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(OnEmoteServiceChanged));
            return;
        }

        OnPropertyChanged(nameof(EmojiLoading));
        OnPropertyChanged(nameof(EmojiError));
        OnPropertyChanged(nameof(HasEmotes));
        FillMissingEmotes();
    }

    /// <summary>
    /// 解除对单例服务的订阅(页面/VM 被真正丢弃时调)。
    /// 主窗口的页面实例是长期缓存的, 正常不会走到这里; 但将来"重建 VM"的改动
    /// 一旦忘了退订, 单例就会把旧 VM(连同整份消息列表)永久钉在内存里。
    /// </summary>
    public void Detach()
        => Svc.CommentEmotes.Changed -= OnEmoteServiceChanged;
}
