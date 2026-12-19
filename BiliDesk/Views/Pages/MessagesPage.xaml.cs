using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Utils;
using BiliDesk.ViewModels;
using BiliDesk.Views.Controls;
using BiliDesk.Views.Windows;

namespace BiliDesk.Views.Pages;

/// <summary>
/// B 站消息页: 四个分类 Tab(聊天列表 / 回复我的 / @我的 / 收到的赞)。
/// 聊天 Tab 是"左会话列表 + 右聊天内容", 另外三个是互动消息卡片流。
/// </summary>
public partial class MessagesPage : UserControl, IRefreshable
{
    private MessagesViewModel? Vm => DataContext as MessagesViewModel;

    /// <summary>互动列表是否已经请求过下一页(防止滚到底时连发几次)</summary>
    private bool _feedMorePending;

    /// <summary>当前弹出的评论卡片(互动消息点击后展示; 单实例, 换一条先关旧的)</summary>
    private CommentCardWindow? _feedCardWindow;

    /// <summary>
    /// 有一次右键引起的选中变化还没处理。WPF 的 ListBoxItem.OnMouseRightButtonDown 默认
    /// 也会把行选中(它内部调 NotifyListItemClicked), 而选中变化会走 SelectionChanged →
    /// 打开会话。这个标记让**紧接着的那一次**选中变化只回滚、不加载私信,
    /// 处理完立刻清掉 —— 否则我们自己的回滚会再进一次 SelectionChanged, 又被当成右键。
    /// 见 <see cref="OnSessionRightButtonDown"/>。
    /// </summary>
    private bool _pendingRightClickRestore;

    /// <summary>右键按下前右栏正在显示的会话(回滚选中用)</summary>
    private MsgSession? _selectionBeforeRightClick;

    /// <summary>正在把选中回滚到右键前的会话(回滚自身触发的 SelectionChanged 要忽略)</summary>
    private bool _restoringSelection;

    /// <summary>F5 / 顶部刷新按钮: 刷当前 Tab</summary>
    public void Refresh() => _ = Vm?.RefreshAsync();

    public MessagesPage()
    {
        InitializeComponent();
        // 注意: DataContext 是外面用对象初始化器赋的, 构造函数里拿到的是 null ——
        // 订阅集合变化必须放在 DataContextChanged 里, 否则永远挂不上。
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MessagesViewModel old)
        {
            old.Messages.CollectionChanged -= OnMessagesChanged;
            old.PropertyChanged -= OnVmPropertyChanged;
            // 退订单例服务 Svc.CommentEmotes, 否则它会一直握着旧 VM(连同整份消息列表)。
            old.Detach();
        }
        if (e.NewValue is MessagesViewModel vm)
        {
            vm.Messages.CollectionChanged += OnMessagesChanged;
            vm.PropertyChanged += OnVmPropertyChanged;
            // Tab 默认停在"聊天列表", 但 RadioButton 的初始 IsChecked 要在载入后才生效,
            // 这里显式同步一次, 免得 VM 与界面对不上。
            SyncTabFromVm(vm);
            _messageRevealPending = vm.ThreadLoading;
            SetMessageListOpacity(vm.ThreadLoading ? 0 : 1);
        }
    }

    /// <summary>线程加载期间消息列表被压透明, 加载完成后由一次"滚到底 + 恢复显示"揭开。</summary>
    private bool _messageRevealPending;

    /// <summary>VM 上 Tab 变了 → 跑一次切换副作用(翻页闸门 / 滚动)</summary>
    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MessagesViewModel.ThreadLoading))
        {
            OnThreadLoadingChanged(Vm?.ThreadLoading == true);
            return;
        }
        if (e.PropertyName != nameof(MessagesViewModel.Tab)) return;
        if (Vm != null) OnTabSwitched(Vm.Tab);
        // 切走聊天 Tab ⇒ 整个消息列表不可见, 但它的 RichTextBox 仍然常驻。
        // 放掉离屏内容(容器与高度保留, 回来时按视口重建) —— 与评论区同一套做法。
        // 切回来时排一次扫描补回来。
        if (Vm is { IsChatTab: false }) ReleaseAllMessageContent();
        else QueueMessageWindowUpdate();
    }

    /// <summary>
    /// 会话线程开始加载 =&gt; 先把列表压透明并保持到整批消息入列完成;
    /// 加载结束 =&gt; 排一次布局后的滚动到底, 再把透明度恢复成 1。
    ///
    /// 为什么不能边分批 Add 边滚: 每批之间都让出一帧, 界面会看到第一帧排在顶部、
    /// 下一批又把你滚到底、再下一批再滚一次 —— 长会话就是"从最上方不断瞬移下来"。
    /// 骨架在 ThreadLoading 全程保持显形, 透明列表 + 最后一次性定位到末尾,
    /// 用户看到的只有最终底部那一屏。
    /// </summary>
    private void OnThreadLoadingChanged(bool loading)
    {
        if (loading)
        {
            SetMessageListOpacity(0);
            _messageRevealPending = true;
            return;
        }
        if (!_messageRevealPending) return;
        _messageRevealPending = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            try
            {
                if (MsgScroll != null)
                {
                    // 先结清本轮布局, 确保 ExtentHeight/ViewportHeight 都是新消息流的高度。
                    MsgScroll.UpdateLayout();
                    MsgScroll.ScrollToEnd();
                }
            }
            catch { /* 页面已卸载 */ }
            finally
            {
                SetMessageListOpacity(1);
            }
        }));
    }

    private void SetMessageListOpacity(double opacity)
    {
        if (MsgList != null) MsgList.Opacity = opacity;
        if (LoadMoreBtn != null) LoadMoreBtn.Opacity = opacity;
    }

    /// <summary>把 VM 的 Tab 反映到四个 RadioButton 上(程序化切换时用)</summary>
    private void SyncTabFromVm(MessagesViewModel vm)
    {
        // 现在是 TwoWay 绑定, 理论上不需要手推; 但 DataContext 是构造函数之后才赋的,
        // 绑定引擎在那一刻可能还没把初值拉过来 —— 这里显式同步一次最稳。
        ChatTabBtn.IsChecked = vm.Tab == MsgTab.Chat;
        ReplyTabBtn.IsChecked = vm.Tab == MsgTab.Reply;
        AtTabBtn.IsChecked = vm.Tab == MsgTab.At;
        LikeTabBtn.IsChecked = vm.Tab == MsgTab.Like;
    }

    // ---------------------------------------------------------------- 离屏降级
    //
    // 私信列表是非虚拟化的 ItemsControl(外层还套着 StackPanel), 每条正文是 MessageText(RichTextBox),
    // 自带文本引擎 + FlowDocument; 长会话时内存与布局成本随会话长度线性上涨。
    // 做法与评论区同构(见 PlayerWindow.Comments.cs + Helpers/CommentWindow.cs):
    // 离视口足够远 ⇒ 换空模板, 销毁整棵气泡视觉树, 只保留容器与冻结的高度; 回到视口附近 ⇒ 换回原模板重建。
    // 冻结高度是硬要求: "查看更早的消息"的前插锚点补偿(OnLoadOlderClick)依赖 ExtentHeight 的增量,
    // 高度一变补偿量就失真, 消息会跳位。区间口径与阈值见 Helpers/MessageWindow.cs(纯函数, 可单测)。

    /// <summary>
    /// 已降级的消息容器: 记着原模板, 恢复时换回去。
    /// 状态本体是公共的 OffscreenContent.State —— 降级/恢复这套机制只有一处实现,
    /// 评论区与私信页共用。
    /// </summary>
    private sealed class MessageCardParts : OffscreenContent.State
    {
    }

    /// <summary>消息容器 => 它的降级状态(弱引用语义由容器自身生命周期决定)。</summary>
    private readonly Dictionary<ContentPresenter, MessageCardParts> _messageParts = new();

    /// <summary>离屏降级用的空模板(见 MessagesPage.xaml 的 MessagePlaceholderTemplate)。</summary>
    private DataTemplate? _messagePlaceholderTemplate;

    private DataTemplate? MessagePlaceholderTemplate
        => _messagePlaceholderTemplate ??=
           TryFindResource("MessagePlaceholderTemplate") as DataTemplate;

    /// <summary>正在跑一轮离屏扫描(防重入)。</summary>
    private bool _messageWindowUpdating;

    /// <summary>最近一次滚动方向(+1 向下 / -1 向上 / 0 未知), 用来偏置预取带。</summary>
    private int _messageScrollDirection;

    /// <summary>消息列表容器(私信正文那一份 ItemsControl)。</summary>
    private ItemsControl? MessageList => this.FindName("MsgList") as ItemsControl;

    /// <summary>
    /// 私信正文区滚动了 ⇒ 更新离屏降级窗口。
    /// 只在聊天 Tab 下做: 其它三个 Tab 是互动卡片流(不是消息气泡)。
    /// </summary>
    private void OnMsgScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0) _messageScrollDirection = e.VerticalChange > 0 ? 1 : -1;
        if (e.VerticalChange == 0 && e.ViewportHeightChange == 0 && e.ExtentHeightChange == 0) return;
        QueueMessageWindowUpdate();
    }

    /// <summary>
    /// 排一次离屏扫描(合并窗口)。
    /// 优先级分两层:
    ///   · 视口内恢复走 <see cref="DispatcherPriority.Loaded"/>(布局之后、渲染之前)
    ///     ⇒ 看得见的那一屏在这一帧就有内容, 不会先看到占位再补上;
    ///   · 离屏预取/释放走 Background(输入与渲染先走, 重活插在空闲间隙里),
    ///     整轮都放 Background 会让滚动后可见气泡短暂是空模板。
    /// </summary>
    private bool _messageWindowQueued;

    private void QueueMessageWindowUpdate()
    {
        if (_messageWindowQueued) return;
        _messageWindowQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _messageWindowQueued = false;
            RestoreVisibleMessagesNow();
            // 预取/释放是重活, 单独排到 Background, 不挤占这一帧的渲染。
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(PruneMessageContent));
        }));
    }

    /// <summary>
    /// 同步恢复视口内的消息(拖到哪一帧, 那一屏就得有内容)。
    /// 只恢复, 不释放 —— 释放是重活, 留给后台那一拍。
    /// </summary>
    private void RestoreVisibleMessagesNow()
    {
        var list = MessageList;
        var sv = MsgScroll;
        if (list == null || sv == null) return;
        if (!IsVisible || sv.ViewportHeight <= 0) return;
        if (Vm is { IsChatTab: false }) return;

        var viewport = sv.ViewportHeight;
        RestoreMessageBand(MessageWindow.RestoreNowTop(viewport),
            MessageWindow.RestoreNowBottom(viewport), int.MaxValue);
    }

    /// <summary>
    /// 按当前滚动位置更新消息的离屏降级状态。
    /// </summary>
    /// <remarks>
    /// 规则(区间见 Helpers/MessageWindow.cs):
    ///   · 视口 + 一小截余量: 同步恢复(拖到哪一帧, 那一屏就得有内容);
    ///   · 视口外预取: 按滚动方向偏置, 每轮按时间预算切片(重建一条富文本气泡要几毫秒);
    ///   · 超出 ±1 屏: 释放(只释放内容, 容器与高度保留 ⇒ 滚动位置不动)。
    /// </remarks>
    private void UpdateMessageWindow()
    {
        RestoreVisibleMessagesNow();
        PruneMessageContent();
    }

    /// <summary>
    /// 视口外的预取与释放(重活, 跑在 Background 优先级)。
    /// </summary>
    private void PruneMessageContent()
    {
        if (_messageWindowUpdating) return;
        var list = MessageList;
        var sv = MsgScroll;
        if (list == null || sv == null) return;
        if (!IsVisible || sv.ViewportHeight <= 0) return;
        // 不是聊天 Tab ⇒ 列表里不是消息气泡, 什么都不做。
        if (Vm is { IsChatTab: false }) return;

        _messageWindowUpdating = true;
        try
        {
            var viewport = sv.ViewportHeight;

            // ① 视口外预取: 按时间预算切片, 超预算就排下一帧继续。
            PrefetchMessageBand(
                MessageWindow.DirectionalPrefetchTop(viewport, _messageScrollDirection),
                MessageWindow.DirectionalPrefetchBottom(viewport, _messageScrollDirection));

            // ② 超出释放带: 放掉内容(容器与高度保留)。
            ReleaseMessageBand(
                MessageWindow.ReleaseTop(viewport),
                MessageWindow.ReleaseBottom(viewport));
        }
        finally
        {
            _messageWindowUpdating = false;
        }
    }

    /// <summary>
    /// 恢复 [bandTop, bandBottom] 区间内已被释放的消息。
    /// 用二分定位边界, 只扫带内那段 —— 每次滚动都从第 0 条扫到最后一条,
    /// 在几百条消息的长会话里是实打实的卡顿源(评论区同款教训)。
    /// </summary>
    private int RestoreMessageBand(double bandTop, double bandBottom, int maxRestores)
    {
        if (maxRestores <= 0) return 0;
        var list = MessageList;
        var sv = MsgScroll;
        if (list == null || sv == null) return 0;
        var count = list.Items.Count;
        if (count == 0) return 0;

        var restored = 0;
        var first = FindFirstMessageIndexAt(sv, bandTop);

        // 先往回扫: first 前面那几条可能已经压到带上沿
        for (var i = Math.Min(first, count) - 1; i >= 0 && restored < maxRestores; i--)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) break;
            if (!TryGetMessageBounds(card, sv, out _, out var bottom)) break;
            if (bottom < bandTop) break;
            if (TryRestoreMessageCard(card)) restored++;
        }

        for (var i = Math.Max(first, 0); i < count && restored < maxRestores; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) break;
            if (!TryGetMessageBounds(card, sv, out var top, out _)) break;
            if (top > bandBottom) break;
            if (TryRestoreMessageCard(card)) restored++;
        }
        return restored;
    }

    /// <summary>
    /// 二分查找第一条"下边缘 >= y"的消息(视口坐标, y 单调递增)。
    /// 消息在 StackPanel 里从上往下排, y 单调 ⇒ 可以二分。
    /// </summary>
    private int FindFirstMessageIndexAt(ScrollViewer sv, double y)
    {
        var list = MessageList;
        if (list == null) return 0;
        var count = list.Items.Count;
        if (count == 0) return 0;

        var lo = 0;
        var hi = count - 1;
        var result = count;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (list.ItemContainerGenerator.ContainerFromIndex(mid) is not ContentPresenter card)
            {
                // 容器还没生成: 保守地把区间左移, 下一轮再来。
                hi = mid - 1;
                continue;
            }
            if (!TryGetMessageBounds(card, sv, out _, out var bottom))
            {
                hi = mid - 1;
                continue;
            }
            if (bottom >= y)
            {
                result = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return result;
    }

    /// <summary>
    /// 预取带里按**时间预算**重建离屏消息; 超预算就停, 剩下的下一帧继续。
    /// </summary>
    private void PrefetchMessageBand(double bandTop, double bandBottom)
    {
        var list = MessageList;
        var sv = MsgScroll;
        if (list == null || sv == null) return;
        var count = list.Items.Count;
        if (count == 0) return;

        var sw = Stopwatch.StartNew();
        var restored = 0;
        var first = FindFirstMessageIndexAt(sv, bandTop);
        for (var i = Math.Max(first, 0); i < count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) break;
            if (!TryGetMessageBounds(card, sv, out var top, out _)) break;
            if (top > bandBottom) break;
            if (TryRestoreMessageCard(card)) restored++;
            if (restored >= MessageWindow.PrefetchBurst ||
                sw.Elapsed.TotalMilliseconds >= MessageWindow.PrefetchBudgetMs)
                return;
        }
    }

    /// <summary>
    /// 释放超出释放带的消息内容(容器与高度保留)。
    /// 只扫带外的两段(上方/下方), 带内完全不看 ——
    /// 每条都要一次 TransformToAncestor, 全表扫在长会话里就是每帧几十毫秒。
    /// </summary>
    private void ReleaseMessageBand(double bandTop, double bandBottom)
    {
        var list = MessageList;
        var sv = MsgScroll;
        if (list == null || sv == null) return;
        var count = list.Items.Count;
        if (count == 0) return;

        // 上方: [0, firstBelowBand)
        var firstInBand = FindFirstMessageIndexAt(sv, bandTop);
        ReleaseMessageRange(0, firstInBand, sv);

        // 下方: [lastAboveBand, count)
        // 用二分找"第一条完全在带下沿之上"的起点: 从带下沿往回找。
        var lastInBand = FindFirstMessageIndexAt(sv, bandBottom) - 1;
        var start = Math.Max(lastInBand + 1, 0);
        ReleaseMessageRange(start, count, sv);
    }

    /// <summary>释放 [from, to) 里离视口足够远的消息内容。</summary>
    private void ReleaseMessageRange(int from, int to, ScrollViewer sv)
    {
        var list = MessageList;
        if (list == null) return;
        var count = list.Items.Count;
        for (var i = Math.Max(0, from); i < Math.Min(to, count); i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) continue;
            if (!TryGetMessageBounds(card, sv, out var top, out var bottom)) continue;
            if (!MessageWindow.ShouldRelease(top, bottom, sv.ViewportHeight)) continue;
            if (!TryGetMessageParts(card, out var parts)) continue;
            if (parts.Released) continue;
            ReleaseMessageCard(card, parts);
        }
    }

    /// <summary>取(或建)这条消息的降级状态。</summary>
    private bool TryGetMessageParts(ContentPresenter card, out MessageCardParts parts)
    {
        if (_messageParts.TryGetValue(card, out var found))
        {
            parts = found;
            return true;
        }
        parts = new MessageCardParts();
        var original = card.ContentTemplate;
        // 退化路径要用到正文控件: 一并收集(每张只 BFS 一次)。
        var texts = OffscreenContent.Collect<MessageText>(card);
        parts.ClearContent = () => { foreach (var t in texts) t.ReleaseContent(); };
        parts.RestoreContent = () => { foreach (var t in texts) t.RestoreContent(); };
        if (original == null) return false;   // 模板还没应用: 下一轮再收
        parts.OriginalTemplate = original;
        _messageParts[card] = parts;
        return true;
    }

    /// <summary>
    /// 释放一条离屏消息: 换空模板 ⇒ 销毁整棵气泡视觉树, 并冻结高度。
    /// </summary>
    /// <remarks>
    /// 冻结高度是硬要求: 前插锚点补偿(OnLoadOlderClick)用 ExtentHeight 增量算补偿量,
    /// 高度一变补偿量就失真 —— 消息会跳位。
    /// 模板不可用时宁可不降级, 也不能让高度/版式出问题。
    /// </remarks>
    private void ReleaseMessageCard(ContentPresenter card, MessageCardParts parts)
    {
        // 机制本体在 OffscreenContent(与评论区共用的那一份实现):
        // 换空模板 => 销毁整棵气泡视觉树; 退化路径 => 只清正文。
        var h = MessageWindow.FrozenHeight(card.ActualHeight);
        OffscreenContent.Release(card, MessagePlaceholderTemplate, parts, h);
    }

    /// <summary>把一条离屏消息的内容重建回来(换回原模板)。</summary>
    private bool TryRestoreMessageCard(ContentPresenter card)
    {
        if (!_messageParts.TryGetValue(card, out var parts)) return false;
        return OffscreenContent.Restore(card, parts);
    }

    /// <summary>取一条消息在滚动区里的上下边界(视口坐标)。</summary>
    private static bool TryGetMessageBounds(ContentPresenter card, ScrollViewer sv,
        out double top, out double bottom)
        => OffscreenContent.TryGetBounds(card, sv, out top, out bottom);

    /// <summary>
    /// 释放所有消息气泡的正文(切走聊天 Tab 时用)。
    /// 与评论区 ReleaseAllCommentContent 同款: 列表整块被隐藏, 但每条消息的
    /// RichTextBox/FlowDocument 仍然常驻 —— 长会话时那是一大块内存。
    /// 高度拿不到的(还没排版)跳过, 它本来也没有可放的内容。
    /// </summary>
    private void ReleaseAllMessageContent()
    {
        var list = MessageList;
        if (list == null) return;
        var count = list.Items.Count;
        if (count == 0) return;

        var released = 0;
        for (var i = 0; i < count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter card) continue;
            if (!TryGetMessageParts(card, out var parts)) continue;
            if (parts.Released) continue;
            ReleaseMessageCard(card, parts);
            if (parts.Released) released++;
        }
    }

    /// <summary>
    /// 消息列表整个换掉(切会话)时: 把冻结的高度与占位模板就地解除, 再丢掉缓存。
    /// 这里不要把原模板设回去: 列表马上要清空, 设回原模板会一次性重建所有离屏消息的
    /// 视觉树(RichTextBox/图片), 造成巨大的内存与 CPU 尖峰。
    /// 但冻结高度与本地占位模板必须清掉: 它们挂在容器上是本地值, 容器若被复用会带过去。
    /// </summary>
    private void ResetMessageParts()
    {
        foreach (var kv in _messageParts)
            OffscreenContent.Reset(kv.Key, kv.Value);
        _messageParts.Clear();
    }
    /// <summary>消息有增删就滚到底部, 否则发完消息看不到自己的气泡</summary>
    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 列表被整体换掉(切会话 => Messages.Clear())时, 把冻结的高度与占位模板就地解除,
        // 再丢掉缓存 —— 否则容器被复用时会带着上一条会话的冻结高度/占位模板。
        if (e.Action == NotifyCollectionChangedAction.Reset) ResetMessageParts();
        // 整段会话加载期间不逐批滚到底: 每批之间都让出一帧, 每次都滚会让长会话
        // 从顶部一批批瞬移下来。加载完成后由 OnThreadLoadingChanged 一次性定位到末尾。
        if (Vm?.ThreadLoading == true) return;
        // 只有"追加"才滚到底; 往上翻历史(Insert 到头部)时绝不能滚, 否则用户刚翻到的位置会跳走
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex >= 0)
        {
            var vm = Vm;
            if (vm != null && e.NewStartingIndex < vm.Messages.Count - 1) return;
        }
        if (e.Action is NotifyCollectionChangedAction.Add) ScrollToBottom();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        // 已经有会话就不再重复拉取(切页回来时保留当前会话与已加载的消息)
        if (Vm.Sessions.Count > 0) return;
        await Vm.LoadAsync();
        ScrollToBottom();
    }

    // ---------------------------------------------------------------- Tab

    /// <summary>
    /// 切 Tab 的副作用(翻页闸门 + 滚动)。
    /// 选中态本身由 VM 的 TabIsXxx 双向绑定负责, 这里不再碰 IsChecked ——
    /// 两边都写会互相打架。
    /// </summary>
    private void OnTabSwitched(MsgTab tab)
    {
        // 切到互动 Tab 时列表是新的, 把"已请求翻页"的闸门放开
        _feedMorePending = false;

        // 聊天 Tab 切回来时保持原滚动位置, 不强制回到底部
        if (tab == MsgTab.Chat) ScrollToBottom();
    }

    // ---------------------------------------------------------------- 会话

    private async void OnSessionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm == null) return;
        // 直接用 ListBox 自己的选中项, 不绕 Vm.Current 一圈 ——
        // 少一层"选中 → 双向绑定回写 → 再读回来"的往返, 就少一个"点了没反应"的可能。
        if ((sender as ListBox)?.SelectedItem is not MsgSession session) return;

        // 右键引起的选中: 不打开会话, 并把选中回滚到右键前的那条。
        // WPF 的 ListBoxItem 右键按下时自己也会选中行, 选中变化照样会走到这里。
        //
        // 回滚必须用高于 Render(7) 的优先级: Input(5) 比 WPF 的布局/渲染(Render(7))低,
        // 错误状态会先被排一帧版, 下一轮才回滚, 肉眼就是右栏闪一下对方的聊天页。
        // 改成 Normal(9) 后, 回滚一定在渲染之前完成。
        //
        // 顺序也不能反: 回滚自身也会触发一次 SelectionChanged。若先判"右键标记"再判
        // _restoringSelection, 这次回滚会被当成新的右键事件, 而 _selectionBeforeRightClick
        // 已被清成 null —— 于是再回滚成"没有选中", 右栏彻底变空。
        // 所以 _restoringSelection 必须最先判, 右键标记只用一次就清。
        if (_restoringSelection) return;

        if (_pendingRightClickRestore)
        {
            _pendingRightClickRestore = false;
            var shown = _selectionBeforeRightClick;
            _selectionBeforeRightClick = null;
            if (!ReferenceEquals(SessionList.SelectedItem, shown))
            {
                _restoringSelection = true;
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { SessionList.SelectedItem = shown; }
                    finally { _restoringSelection = false; }
                }), System.Windows.Threading.DispatcherPriority.Normal);
            }
            return;
        }

        await OpenSessionAsync(session);
    }

    /// <summary>
    /// 点击左侧会话行的显式入口(挂在 ListBoxItem 的 PreviewMouseLeftButtonDown 上)。
    ///
    /// 为什么不只靠 SelectionChanged: 两者都会走同一条加载逻辑(VM 内部对同一会话去重,
    /// 不会重复发请求), 但这条通路是隧道事件, 不会被任何子元素或 ListBox 自身的
    /// 选中逻辑吞掉 —— 等于给"点一下没反应"上了个保险。
    /// </summary>
    private void OnSessionRowPressed(object sender, MouseButtonEventArgs e)
    {
        if (Vm == null) return;
        if ((sender as FrameworkElement)?.DataContext is not MsgSession session) return;

        // 显式钳住选中项: 高亮不依赖 ListBox 自己的点击选中行为
        if (!ReferenceEquals(SessionList.SelectedItem, session))
            SessionList.SelectedItem = session;

        _ = OpenSessionAsync(session);
    }

    /// <summary>打开某个会话: 标题立刻切过去 + 拉取私信内容 + 滚到底</summary>
    private async System.Threading.Tasks.Task OpenSessionAsync(MsgSession session)
    {
        if (Vm == null) return;
        // 先把标题切过去, 点击有即时反馈, 不必等接口回来
        Vm.Current = session;
        await Vm.LoadThreadAsync(session);
        ScrollToBottom();
    }

    // ---------------------------------------------------------------- 头像 / 右键菜单

    /// <summary>打开 UP 主主页(视频卡片同款入口, 见 VideoCard.OnOpenUserSpace)</summary>
    private void OpenUserSpace(long mid)
    {
        if (mid <= 0)
        {
            Svc.Toast.Show("没拿到对方的 UID, 打不开主页");
            return;
        }
        new Services.NavigationDispatcher(Window.GetWindow(this)).OpenUserSpace(mid.ToString());
    }

    /// <summary>点击聊天区头像跳转对方主页。
    /// 自己的头像不跳 —— 跳自己主页应该从「我的」页进。</summary>
    private void OnPeerAvatarClick(object sender, MouseButtonEventArgs e)
    {
        // 气泡行 DataContext 是 MsgItem; 对方头像只在"对方消息"上可见
        if ((sender as FrameworkElement)?.DataContext is not MsgItem m) return;
        if (m.IsMine) return;
        OpenUserSpace(m.SenderUid);
    }

    /// <summary>
    /// 会话行的右键菜单(视觉与首页视频卡片的右键菜单一致)。
    ///
    /// 为什么挂在 PreviewMouseRightButtonDown: WPF 的 ContextMenuService 在 ContextMenuOpening
    /// 之前就已经完成"取菜单"这一步, 那时拿到的是 null, 只能手动 IsOpen; 而在右键按下时
    /// 挂到行上, 服务会在右键抬起时按正常流程弹出。
    /// 这里不手动改选中项。但 WPF 的 ListBoxItem 右键按下时自己也会选中行, 所以还要配合
    /// <see cref="OnSessionSelectionChanged"/> 里的 `_pendingRightClickRestore`
    /// 分支: 那条选中变化只回滚、不加载, 右栏保持原样。
    /// </summary>
    private void OnSessionRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement row) return;
        if (row.DataContext is not MsgSession session) return;

        // 记下右键前的显示会话 + 标记"下一次选中变化是右键引起的":
        // 选中变化在本次事件里同步发生, 复位放到 Input 优先级(本次输入处理完之后),
        // 所以既能拦住它, 又不会误伤后续真正的左键。
        _pendingRightClickRestore = true;
        _selectionBeforeRightClick = Vm?.Current;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _pendingRightClickRestore = false;
            _selectionBeforeRightClick = null;
        }), System.Windows.Threading.DispatcherPriority.Input);

        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("打开 UP 主主页", "\uE77B", () => OpenUserSpace(session.TalkerId)));
        menu.Items.Add(new Separator());

        // 打开官方消息页: 内置浏览器里有"举报/撤回"这类我们没做的操作
        menu.Items.Add(MakeMenuItem("在官方消息页打开", "\uE8A7", () =>
            Services.LinkLauncher.OpenInBrowser("https://message.bilibili.com/", Window.GetWindow(this))));

        // 每次右键都按当前行重建: ListBoxItem 会被虚拟化复用, 旧菜单的闭包指向旧会话。
        row.ContextMenu = menu;
    }

    /// <summary>与 VideoCard.MakeMenuItem 同款: 图标 + 文字(首页右键菜单的观感)</summary>
    private static MenuItem MakeMenuItem(string header, string glyph, System.Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>
    /// 返回上一级: 目标与鼠标侧键 / Esc 一致 —— 有来源页回来源页(通常就是首页),
    /// 没有才回首页, 见 MainViewModel.ResolveBackTarget。
    /// 走 GoBackFromChild 而不是 Navigate: 这样刚离开的本页会进前进栈, 侧键前进能回来。
    /// </summary>
    private void OnBackClick(object sender, RoutedEventArgs e)
        => App.MainVm.GoBackFromChild(PageKey.Messages);

    // ---------------------------------------------------------------- 输入

    /// <summary>
    /// 回车即发送(B 站网页端的习惯), Shift+Enter 换行。
    ///
    /// 必须挂 <b>PreviewKeyDown</b>(隧道)而不是 KeyDown: 输入框 AcceptsReturn=True,
    /// Enter 会在 TextBox 自己的 KeyDown 里先被吃掉并插入换行, 挂 KeyDown 到冒泡阶段
    /// 已经晚了(与评论输入框同一套做法,
    /// 见 DynamicDetailView.OnComposerKeyDown / PlayerWindow.OnCommentDraftPreviewKeyDown)。
    /// IME 组字时 WPF 报的 Key 是 ImeProcessed, 选词的回车不会误触发送。
    /// </summary>
    private void OnDraftPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
        e.Handled = true;
        if (Vm?.SendCommand.CanExecute(null) == true) Vm.SendCommand.Execute(null);
    }

    /// <summary>点表情: 把短代码插到输入框的**光标处**(不是末尾)</summary>
    private void OnEmoteClick(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        if ((sender as FrameworkElement)?.DataContext is not MsgEmote emote) return;
        if (emote.Text.Length == 0) return;

        if (DraftBox == null)
        {
            Vm.InsertEmote(emote);
            return;
        }

        // 插到光标位置而不是直接追加: 常常是"写一半 → 点个表情 → 接着写",
        // 追加到末尾会让表情跑到句子外面。
        var text = DraftBox.Text ?? "";
        var caret = DraftBox.CaretIndex;
        if (caret < 0 || caret > text.Length) caret = text.Length;

        DraftBox.Text = text.Insert(caret, emote.Text);
        // 绑的是 UpdateSourceTrigger=PropertyChanged, 上面赋值已经把 VM 的 Draft 同步好了
        DraftBox.CaretIndex = caret + emote.Text.Length;
        DraftBox.Focus();
    }

    /// <summary>选图并发送</summary>
    private async void OnPickImageClick(object sender, RoutedEventArgs e)
    {
        if (Vm == null || !Vm.HasCurrent) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要发送的图片",
            Filter = "图片文件|*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp|所有文件|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        await Vm.SendImageAsync(dialog.FileName);
        ScrollToBottom();
    }

    // ---------------------------------------------------------------- 消息体

    private void OnMessageImageClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MsgItem m && m.ImageUrl.Length > 0)
            MediaActions.ShowImage(m.ImageUrl, m.IsEmote ? "表情" : "私信图片", Window.GetWindow(this));
    }

    /// <summary>
    /// 点击私信里的分享卡片(issue #148: 转发到私信的视频只剩标题、无法跳转)。
    /// 视频分享优先进内置播放器; 番剧/专栏/动态等没有 BV 号的用内置浏览器打开原地址。
    /// 这里刻意不弹"复制链接"之类的多余确认: 和点视频卡片一样, 点一下就该有结果。
    /// </summary>
    private void OnMessageShareClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MsgItem m || m.Share is not { } share) return;

        // 能拿到 BV 号(分享自带, 或从 url 里抠出来) ⇒ 直接进内置播放器
        var bvid = share.Bvid.Length > 0 ? share.Bvid : (UrlParser.ExtractBvid(share.Url) ?? "");
        if (bvid.Length > 0)
        {
            Svc.Player.PlayVideo(bvid, share.Title);
            return;
        }

        // 专栏: 能抠出 cv/opus id 就进内置阅读页
        var articleId = UrlParser.ExtractArticleId(share.Url) ?? "";
        if (articleId.Length > 0)
        {
            new Services.NavigationDispatcher(Window.GetWindow(this)!)
                .OpenArticle(articleId, share.Title);
            return;
        }

        // 番剧 / 动态 / 直播等没有 BV 号的, 交给内置浏览器
        if (share.Url.Length > 0)
        {
            Services.LinkLauncher.OpenInBrowser(share.Url, Window.GetWindow(this));
            return;
        }

        Svc.Toast.Show("这个分享没有可跳转的地址");
    }

    /// <summary>官方通知卡片: 点右侧封面 → 打开 jump_uri(没有则退回第一个按钮地址)。</summary>
    private void OnMessageNotifyCoverClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MsgItem m && m.Notify is { } notify)
        {
            OpenNotifyUrl(notify.CoverLinkUrl);
            e.Handled = true;
        }
    }

    /// <summary>官方通知卡片: 点发送者行 → 打开 notifier.jump_url。</summary>
    private void OnMessageNotifyNotifierClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MsgItem m && m.Notify is { } notify)
        {
            OpenNotifyUrl(notify.NotifierUrl);
            e.Handled = true;
        }
    }

    /// <summary>官方通知卡片: 点底部跳转按钮。</summary>
    private void OnMessageNotifyButtonClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MsgNotifyButton button)
        {
            OpenNotifyUrl(button.Url);
            e.Handled = true;
        }
    }

    private void OpenNotifyUrl(string? rawUrl)
    {
        var url = MsgNotifyParser.ResolveUrl(rawUrl);
        if (url.Length == 0) return;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            Services.LinkLauncher.OpenInBrowser(url, Window.GetWindow(this));
            return;
        }
        if (url.StartsWith("bilibili://", StringComparison.OrdinalIgnoreCase))
        {
            Services.LinkLauncher.OpenInSystemBrowser(url);
            return;
        }
        Svc.Toast.Show("暂不支持打开此链接");
    }

    private async void OnLoadOlderClick(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        // 记住当前滚动高度: 往前插一页之后要保持视觉位置不跳
        var before = MsgScroll?.VerticalOffset ?? 0;
        var beforeExtent = MsgScroll?.ExtentHeight ?? 0;

        await Vm.LoadOlderAsync();

        // 插入的是**上方**内容, 视口要往下补上新增的高度, 否则用户会"被顶上去"
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (MsgScroll == null) return;
                // 补偿公式走纯函数(MessageWindow.AnchorCompensation), 便于单测钉住
                // "离屏降级冻结了高度 ⇒ ExtentHeight 增量只反映真正插入的内容"这条性质。
                var target = MessageWindow.AnchorCompensation(before, beforeExtent, MsgScroll.ExtentHeight);
                if (Math.Abs(target - before) > 0.5) MsgScroll.ScrollToVerticalOffset(target);
            }
            catch { /* 页面已卸载 */ }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ScrollToBottom()
    {
        // 等布局跑完再滚: 刚 Add 的那一条还没进可视树, 立刻滚是滚不到底的
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { MsgScroll?.ScrollToEnd(); } catch { /* 页面已卸载 */ }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ---------------------------------------------------------------- 互动列表

    /// <summary>滚到接近底部就自动翻下一页</summary>
    private async void OnFeedScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Vm == null || !Vm.IsFeedTab) return;
        if (sender is not ScrollViewer sv) return;
        if (sv.ScrollableHeight <= 0) return;
        // 距离底部还有 200px 就开始加载, 让"滚到底"时内容已经在了
        if (sv.VerticalOffset < sv.ScrollableHeight - 200) return;

        if (_feedMorePending) return;
        var feed = Vm.CurrentFeed;
        if (feed == null) return;

        _feedMorePending = true;
        try { await feed.LoadMoreAsync(); }
        finally { _feedMorePending = false; }
    }

    /// <summary>
    /// 点互动卡片: 「回复我的 / @我的 / 收到的赞」点击后直接看对应的评论,
    /// 而不是打开视频 —— 用评论卡片(CommentCardWindow)展示这条评论。
    /// 定位不到评论(接口形态无评论 / 点赞对象是视频)时回退:
    /// 视频进内置播放器, 其它用内置浏览器打开。
    /// </summary>
    private void OnFeedItemClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MsgFeedItem item) return;

        if (TryOpenFeedCommentCard(item)) return;

        if (item.Bvid.Length > 0)
        {
            Svc.Player.PlayVideo(item.Bvid);
            return;
        }
        if (item.ContextUri.Length > 0)
        {
            Services.LinkLauncher.OpenInBrowser(item.ContextUri, Window.GetWindow(this));
        }
    }

    /// <summary>点互动卡片的头像: 直接打开这个人的主页(不触发卡片本身的评论点击)。</summary>
    private void OnFeedAvatarClick(object sender, MouseButtonEventArgs e)
    {
        // 头像在整卡 Border 内部, MouseLeftButtonUp 会冒泡到 OnFeedItemClick —— 先吃掉。
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is MsgFeedItem item)
            OpenUserSpace(item.UserMid);
    }

    /// <summary>
    /// 用评论卡片展示这条互动消息对应的评论。返回 false = 这条消息定位不到评论,
    /// 调用方继续走"打开视频/浏览器"的老逻辑。
    /// </summary>
    private bool TryOpenFeedCommentCard(MsgFeedItem item)
    {
        if (!item.HasComment) return false;

        var owner = Window.GetWindow(this) ?? Services.SvcWindow.Main;
        if (owner == null)
        {
            Svc.Toast.Show("窗口还没准备好, 暂时打不开评论卡片");
            return false;
        }

        try
        {
            var comment = item.ToCommentCardComment();
            var host = new MsgFeedCommentCardHost(item, owner);
            var win = new CommentCardWindow(comment, host, owner);
            // 消息页这张卡不做隐藏复用: 关闭即销毁, 避免残留一个隐藏顶层窗
            win.ReuseOnHide = false;
            host.Window = win;

            // 单实例: 换一条评论时先关掉上一张卡
            _feedCardWindow?.Close();
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_feedCardWindow, win)) _feedCardWindow = null;
            };
            _feedCardWindow = win;
            win.Show();
            // 表情面板可能还没拉完: 到位后把卡片正文重绑一次, 让 [短代码] 变成表情图
            EnsureFeedCardEmotes(win, item);
            return true;
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            _feedCardWindow = null;
            Svc.Toast.Show("打开评论卡片失败");
            return false;
        }
    }

    /// <summary>
    /// 保证弹出的评论卡片能显示表情。
    /// 卡片的内容是从 msgfeed 字段拼的, 表情图要靠本地表情面板反查短代码;
    /// 面板是异步预热的, 首次点开时可能还没到位 —— 这里补一次加载, 并在到位后
    /// 用新的 CommentItem 重绑卡片正文(CommentText 会据此重排版, 短代码变图片)。
    /// </summary>
    private void EnsureFeedCardEmotes(CommentCardWindow win, MsgFeedItem item)
    {
        if (Svc.CommentEmotes.HasEmotes) return;   // 打开时已经带上表情了

        _ = Svc.CommentEmotes.EnsureLoadedAsync();

        void OnChanged()
        {
            if (!Svc.CommentEmotes.HasEmotes) return;
            Svc.CommentEmotes.Changed -= OnChanged;
            if (!ReferenceEquals(_feedCardWindow, win)) return;
            win.View.SetComment(item.ToCommentCardComment());
        }

        Svc.CommentEmotes.Changed += OnChanged;
        // 卡片先关掉就退订, 避免面板晚到时还握着一个已经关闭的窗口
        win.Closed += (_, _) => Svc.CommentEmotes.Changed -= OnChanged;
    }
}
