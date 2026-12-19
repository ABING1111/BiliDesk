using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

/// <summary>
/// 播放器 · **播完页**(2026-12-05 重做)。
///
/// 分片职责: 「视频播完之后屏幕上是什么、能做什么」的全部 UI 状态。
///   · 背景: 当前视频封面的模糊版(纯装饰, 不参与命中);
///   · 顶部: UP 头像/名字/关注 + 重播/点赞/投币/收藏/分享;
///   · 主体: 「相关推荐」网格(数据复用右栏那份 <c>_relatedAll</c>, 不另发请求);
///   · 右下角: 自动连播倒计时胶囊(状态与动作仍在 PlayerWindow.Autoplay.cs)。
///
/// ★ 为什么单独开一个分片: 它横跨 Playback(播完/重播/seek 收起)/ Loading(换片重置)/
///   Autoplay(倒计时)三处, 塞进任何一个都会让那个分片的职责变浑。判定部分是纯函数,
///   放在 <see cref="EndPagePolicy"/> 里可以单测。
///
/// ★★★ 与「直接给 EndOverlay.Visibility 赋值」的关系(最容易写错的一点):
///   现在**只有一个入口**能改它 —— <see cref="ShowEndPage"/> / <see cref="HideEndPage"/>。
///   以前散在 Playback/Loading 里六处裸赋值, 每加一个状态(控制栏、光标、背景图)
///   就要把六处都改一遍, 必然漏。新增调用点请走这两个方法。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>播完页是否正显示在屏幕上(所有"该不该让手势/滚轮穿透"的判断都用它)。</summary>
    private bool _endPageVisible;

    /// <summary>
    /// 尺寸变化后合并重算推荐列数的节流计时器。
    /// ★ 不进字段自检清单: DispatcherTimer 由 <c>StopAllTimers</c> 反射自动停。
    /// </summary>
    private DispatcherTimer? _endPageRelayoutTimer;

    /// <summary>
    /// 互动按钮组收起前的实测宽度。Collapsed 后 WPF 不再测量它,
    /// 保留这个值才能判断窗口重新变宽时是否该把点赞/投币/收藏恢复出来。
    /// </summary>
    private double _endInteractionActionsWidth;

    // ---------------------------------------------------------------- 显示 / 收起

    /// <summary>
    /// 显示播完页。
    ///
    /// ★ 由 <see cref="HandleEndReached"/> 的"真播完"分支与 <see cref="RestoreEndedOverlay"/>
    ///   (重建失败兜底)调用。
    /// ★ 顺手收起控制栏: 播完之后 `EngineIsPlaying` 为 false, 控制栏的自动隐藏判据
    ///   (<see cref="ShouldHideControls"/>) 在非播放态恒不成立 —— 一开始不收的话它会一直压在
    ///   结束页上。★ 但用户仍可移动鼠标把它**临时唤出**(拖回去重看/调清晰度), 由 ShouldHideControls
    ///   对播完页新增的"静止自动收起"分支负责再藏起来(2026-12-06)。
    /// ★ 光标必须恢复成箭头: <see cref="HideControls"/> 会把视频区光标设成 None,
    ///   在"整页都是可点内容"的结束页上不显示指针等于没法操作。
    /// </summary>
    /// <param name="refresh">true = 同时刷新内容(首次显示); false = 只保证可见
    /// (例如"取消连播"退回普通态, 内容没变, 不必重排整张网格)。</param>
    private void ShowEndPage(bool refresh = true)
    {
        if (_closing || EndOverlay == null) return;

        _endPageVisible = true;
        EndOverlay.Visibility = Visibility.Visible;
        // 播完页不显示"控制栏收起时的底部进度"(2026-12-19): 这里盖的是页面内容,
        // 再露一条视频进度既没用、又会透过半透明遮罩露出来。
        RefreshMiniProgressVisibility(animate: false);

        // 控制栏: 立刻收掉, 并停掉那条"鼠标动了就再显示"的倒计时。
        _controlsHideTimer?.Stop();
        if (!_controlsHidden) HideControls();
        if (VideoAreaRoot != null) VideoAreaRoot.Cursor = Cursors.Arrow;

        // 两种形态: 本地文件没有 UP/推荐/互动, 只留「已播完 + 重播」。
        var simple = _isLocalPlayback;
        if (EndFullPanel != null)
            EndFullPanel.Visibility = simple ? Visibility.Collapsed : Visibility.Visible;
        if (EndSimplePanel != null)
            EndSimplePanel.Visibility = simple ? Visibility.Visible : Visibility.Collapsed;
        if (simple) SetEndAutoPanelVisible(false);

        if (refresh) RefreshEndPage();
    }

    /// <summary>
    /// 收起播完页(重播 / 拖进度条续播 / 换片)。
    /// ★ 只收 UI, 不动 `_ended` —— 那个标记的语义是"这条片子播完了", 由调用方各自维护。
    /// </summary>
    /// <param name="restoreControls">
    /// true(默认) = 把控制栏还回来。重播/续播之后用户回到播放态, 不恢复的话
    /// 要等下一次鼠标移动才看得到控件。
    /// false = 换片路径: 那边紧接着会进加载遮罩并重新起播, 由 Playing 里的
    /// 倒计时逻辑接管, 这里不必抢先把控制栏亮一下(会闪)。
    /// </param>
    private void HideEndPage(bool restoreControls = true)
    {
        var wasVisible = _endPageVisible;
        if (EndOverlay == null) { _endPageVisible = false; return; }

        _endPageVisible = false;
        EndOverlay.Visibility = Visibility.Collapsed;
        SetEndAutoPanelVisible(false);
        // ★ 背景图与倒计时小封面都是位图, 收起就放开引用。
        //   ★ 必须**同时**清掉附加属性: 下次显示时设回同一个 URL, 若附加属性值没变
        //     依赖属性回调不会触发 ⇒ 图永远不回来(设 Source=null 而 url 没变是这个坑的入口)。
        if (EndBackdropImage != null)
        {
            Cover.SetImageSource(EndBackdropImage, null);
            EndBackdropImage.Source = null;
        }
        if (EndAutoCover != null) Cover.SetSource(EndAutoCover, null);
        _endPageRelayoutTimer?.Stop();

        // ★ 把控制栏还回来: ShowEndPage 为了不压住页面内容把它收掉了(HideControls),
        //   重播/续播之后必须恢复, 否则用户回到播放态却看不到任何控件。
        //   ★ 只在"确实是从播完页退回"时才恢复: 这个方法也会在普通 seek 路径上被调用
        //     (MarkSeekIssued), 每次都 ShowControls 会让键盘跳转时控制栏莫名弹出来。
        //   ★ 换片路径传 false: 那边紧接着进加载遮罩并重新起播, 由 Playing 接管, 抢先亮一下会闪。
        if (restoreControls && wasVisible && !_closing) ShowControls();
        // 从播完页退回后按当前控制栏状态重算底部进度(2026-12-19):
        // 恢复控制栏时上面已经把它淡出; 不恢复控制栏但仍在隐藏态时则把它接回来。
        RefreshMiniProgressVisibility(animate: false);
    }

    // ---------------------------------------------------------------- 内容刷新

    /// <summary>
    /// 一次性刷新整页: 背景图 / UP 信息 / 关注态 / 动作点亮态 / 推荐网格。
    /// ★ 数据全部来自本窗口已有的字段(`_coverUrl` / `_ownerName` / `_ownerFace` / `_isFollowed`),
    ///   不额外打接口 —— 这些在 <see cref="UpdateUiFromDetail"/> 里已经取过了。
    /// </summary>
    private void RefreshEndPage()
    {
        if (_closing || !_endPageVisible) return;

        // 背景: 封面模糊铺底。用 ImageSource(512 宽)而不是 Cover.Source —— 反正要糊掉。
        if (EndBackdropImage != null)
            Cover.SetImageSource(EndBackdropImage, string.IsNullOrWhiteSpace(_coverUrl) ? null : _coverUrl);

        RefreshEndUpInfo();
        SyncEndPageActions();
        RefreshEndRelated();
        ApplyEndPagePadding();
        ApplyEndHeaderResponsive(VideoAreaRoot?.ActualWidth ?? 0);
    }

    /// <summary>
    /// UP 头像 / 名字 / 关注按钮。
    /// ★ 拿不到 mid 时(番剧 PGC / 数据残缺)整行收起: 一个没有主人的头像 + 点不动的关注
    ///   比不显示更糟。
    /// ★ 头像复用 <see cref="LoadUpAvatarAsync"/> 已经解码好的那一份(80 宽), 不重复下载;
    ///   这里只负责把位图贴到结束页那个 44px 圆框里。
    /// </summary>
    private void RefreshEndUpInfo()
    {
        var hasOwner = _ownerMid > 0 || !string.IsNullOrWhiteSpace(_ownerName);
        if (EndUpAvatarBox != null)
            EndUpAvatarBox.Visibility = hasOwner ? Visibility.Visible : Visibility.Collapsed;
        if (EndUpNameText != null)
        {
            EndUpNameText.Text = string.IsNullOrWhiteSpace(_ownerName) ? "UP 主" : _ownerName;
            EndUpNameText.Visibility = hasOwner ? Visibility.Visible : Visibility.Collapsed;
        }
        if (EndBtnFollow != null)
        {
            // 关注需要 mid(接口按 mid 走); 番剧这类拿不到 mid 的直接收起, 不留一颗点不动的键。
            EndBtnFollow.Visibility = _ownerMid > 0 ? Visibility.Visible : Visibility.Collapsed;
            EndBtnFollow.IsEnabled = _ownerMid > 0 && Svc.Session.HasLogin;
        }

        UpdateEndFollowButton();
        ApplyEndUpAvatar(_upAvatarBitmap);
    }

    /// <summary>
    /// 关注按钮的视觉。与信息栏那颗 <see cref="UpdateFollowButton"/> 同源(同一个 `_isFollowed`),
    /// 但底色/前景**写死白系** —— 播完页压在深色模糊封面上, 那颗样式的"已关注"态取主题
    /// 次要色(浅色主题下是深灰), 在这里等于看不见。
    /// </summary>
    private void UpdateEndFollowButton()
    {
        if (EndBtnFollow == null || EndFollowLabel == null) return;
        EndFollowLabel.Text = _isFollowed ? "已关注" : "+ 关注";
        EndBtnFollow.Tag = _isFollowed ? "followed" : "follow";
        EndBtnFollow.Foreground = _isFollowed
            ? new SolidColorBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF))
            : (Brush)FindResource("TextOnAccentBrush");
        EndBtnFollow.Background = _isFollowed
            ? new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF))
            : (Brush)FindResource("AccentBrush");
    }

    /// <summary>
    /// 把已解码的 UP 头像贴到结束页的圆框里(空 = 显示兜底人形图标)。
    /// ★ 位图由 <see cref="LoadUpAvatarAsync"/> 缓存并传入(见 `_upAvatarBitmap`),
    ///   这里只做"贴/不贴", 不发起下载 —— 否则同一张头像会被解两次。
    /// </summary>
    private void ApplyEndUpAvatar(BitmapSource? bmp)
    {
        if (EndUpAvatarImage == null) return;
        if (bmp == null)
        {
            EndUpAvatarImage.Source = null;
            if (EndUpAvatarFallback != null) EndUpAvatarFallback.Visibility = Visibility.Visible;
            return;
        }
        EndUpAvatarImage.Source = bmp;
        if (EndUpAvatarFallback != null) EndUpAvatarFallback.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 把右栏操作栏的"点亮态 / 计数"同步到结束页的动作按钮。
    ///
    /// ★ 由 <see cref="UpdateActionCounts"/> 末尾调用 —— 那一处是全站唯一的"点赞/投币/收藏
    ///   状态出口", 从这里再往结束页抄一份, 就不会出现"右栏点亮了、结束页还是灰的"。
    /// ★ 色相沿用操作栏那套固定值(红/金/蓝): 播完页与右栏是同一组动作, 颜色必须一致。
    /// ★ 结束页按钮本身不显示计数 —— 参考图只有图标 + 文字, 数字留给右栏。
    /// </summary>
    private void SyncEndPageActions()
    {
        if (EndBtnLike == null) return;

        ApplyEndActionVisual(EndBtnLike, _isLiked, ActionLikeColor);
        ApplyEndActionVisual(EndBtnCoin, _isCoined, ActionCoinColor);
        ApplyEndActionVisual(EndBtnFavorite, _isFavorited, ActionSaveColor);
        // 分享没有"点亮"态(一次性动作), 恒为中性白。
        ApplyEndActionVisual(EndBtnShare, false, null);
        ApplyEndActionVisual(EndBtnReplay, false, null);

        // 登录态/片源类型决定可用性: 本地文件与直播没有互动, 未登录点了只会报错。
        var canInteract = Svc.Session.HasLogin && !_isLocalPlayback && !_isLive && _aid > 0;
        if (EndBtnLike != null) EndBtnLike.IsEnabled = canInteract;
        if (EndBtnCoin != null) EndBtnCoin.IsEnabled = canInteract && !_isCoined;
        if (EndBtnFavorite != null) EndBtnFavorite.IsEnabled = canInteract;
        // 分享任何时候都能点(复制链接不需要登录)。
        if (EndBtnShare != null) EndBtnShare.IsEnabled = !_isLocalPlayback;
    }

    /// <summary>
    /// 单个动作按钮的着色。与 <see cref="ApplyActionVisual"/> 同一套规则, 但基准色不同:
    /// 操作栏未点亮是主题次要色(浅底上读得清), 这里未点亮必须是**半透明白**(深底上才读得清)。
    /// </summary>
    private void ApplyEndActionVisual(Button? btn, bool on, Color? accent)
    {
        if (btn == null) return;
        if (on && accent.HasValue)
        {
            var own = new SolidColorBrush(accent.Value);
            if (own.CanFreeze) own.Freeze();
            btn.Foreground = own;
        }
        else
        {
            btn.Foreground = new SolidColorBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF));
        }
        btn.Tag = on ? "on" : "off";
    }

    // ---------------------------------------------------------------- 推荐网格

    /// <summary>
    /// 按视频区当前宽度重算列数并挂上推荐。
    ///
    /// ★ 数据源就是右栏那份 <see cref="_relatedAll"/> —— 不重新请求。两个开关(显示相关视频 /
    ///   自动连播)任意一个开着, 那份列表就一定是已经取过的(见 LoadRelatedAsync 的说明)。
    /// ★ 关掉「显示相关视频」时整块收起: 用户在设置里明确说过"不想看推荐", 播完页
    ///   不该绕过这个意愿(虽然为了连播队列我们仍然取过数据)。
    /// ★ 条数上限 8(4 列 × 2 行), 由 <see cref="EndPagePolicy"/> 决定。
    /// </summary>
    private void RefreshEndRelated()
    {
        if (EndRelatedPanel == null || EndRelatedList == null) return;
        if (_isLocalPlayback || _isLive || !Svc.Settings.ShowRelatedVideos)
        {
            SetEndRelatedPanelVisible(false);
            EndRelatedList.ItemsSource = null;
            return;
        }

        var all = _relatedAll;
        // ★ 必须按**内容宽度**分档, 不能用视频区宽度: 内容列还扣掉了左右内边距,
        //   拿视频区宽度算会高估一档 ⇒ 4 列挤进只够 3 列的宽度 ⇒ 卡片被裁/被压扁。
        var width = VideoAreaRoot?.ActualWidth ?? 0;
        var contentWidth = EndFullPanel != null && EndFullPanel.ViewportWidth > 0
            ? Math.Min(EndPagePolicy.MaxContentWidth, EndFullPanel.ViewportWidth)
            : EndPagePolicy.ContentWidthFor(width);
        var columns = EndPagePolicy.ColumnsFor(contentWidth);
        var rows = EndPagePolicy.RowsFor(EndFullPanel?.ViewportHeight ?? 0, contentWidth, columns);
        var count = EndPagePolicy.ItemCount(columns, all.Count, rows);

        // 列数写到 ItemsControl.Tag: 模板里的 UniformGrid 直接绑它(见 XAML 注释 ——
        // 结束页在浮层窗口里, 绑 Window 会失效)。
        // ★ Tag 是 object 类型, XAML 里写的 "4" 会被解析成**字符串**; 直接比 int 永远不等,
        //   每次都重新赋值(等于每帧刷新一次面板)。统一转成 string 比较。
        var cols = columns.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!Equals(EndRelatedList.Tag, cols)) EndRelatedList.Tag = cols;
        if (count == 0)
        {
            // 还没回来 / 加载失败: 整块收起, 不留空标题(看着像功能坏了)。
            SetEndRelatedPanelVisible(false);
            EndRelatedList.ItemsSource = null;
            return;
        }

        SetEndRelatedPanelVisible(true);
        // ★ 只在"条数或首条"真的变了时换 ItemsSource: 尺寸每变一次就重挂会重建全部卡片
        //   (容器、模板、封面异步加载全重跑), 拖窗口时肉眼可见地闪。
        //   ★ 列数/行数变化时条数也会跟着变，所以这里不必单独判列数 ——
        //     列数写在 Tag 上, UniformGrid 自己会重排。
        var shown = EndRelatedList.ItemsSource as IReadOnlyList<VideoItem>;
        if (shown == null || shown.Count != count || !ReferenceEquals(shown[0], all[0]))
            EndRelatedList.ItemsSource = all.Take(count).ToList();
    }

    /// <summary>
    /// 显示/收起「相关推荐」区块, 并同步头部对齐方式。
    ///
    /// ★ 为什么头部对齐要跟着推荐区一起切(2026-12-12): 内容列 <c>EndContentColumn</c> 是
    ///   固定宽度、居中的一条"带子", 头部 <c>WrapPanel</c>(UP 信息 + 动作栏)默认铺满它。
    ///   有相关推荐时铺满是**对的** —— 头部与下方网格左缘对齐; 但关掉「显示相关视频」后网格
    ///   整块收起, 页面上只剩头部这一行, 铺满会让它在内容列里贴左, 视觉上明显偏左。
    ///   所以: 有网格 → 铺满(Stretch); 没网格 → 整行居中(Center)。
    /// </summary>
    private void SetEndRelatedPanelVisible(bool visible)
    {
        if (EndRelatedPanel != null)
            EndRelatedPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (EndHeaderPanel != null)
            EndHeaderPanel.HorizontalAlignment = visible
                ? HorizontalAlignment.Stretch
                : HorizontalAlignment.Center;
    }

    /// <summary>
    /// 播完页头部的窄窗自适应: 头部那一行按内容宽度收紧, 放不下时收起点赞/投币/收藏。
    ///
    /// ★ 连播卡片固定在右上角，内容区固定居中；这里只管头部自身的窄窗自适应。
    /// ★ 头部外层 WrapPanel 只允许「UP 信息 / 右组」整体换行; 右组内部是单行 StackPanel,
    ///   因此不可能再出现「头像一行、点赞一行、卡片一行」的三行布局。
    /// ★ 所有宽度都取实测值, 跟随字号/字体变化; 仅首次布局前使用保守估算。
    /// </summary>
    private void ApplyEndHeaderResponsive(double width)
    {
        if (EndUpNameText == null || EndRightGroup == null || width <= 0) return;

        // ★ 内容宽度必须按"视频区宽 − 左右内边距"算, 并且不超过内容列上限 ——
        //   用视频区宽度算会高估可用空间, 正是"看起来算得下、实际被挤出去"的来源。
        var contentWidth = EndPagePolicy.ContentWidthFor(width);

        // 左侧最小占用: 头像 + 名字间距 + 关注按钮 + 组右边距 + 名字至少 80 DIP。
        // 没有 UP 信息(番剧/本地片)时不替名字预留宽度。
        var hasOwner = EndUpNameText.Visibility == Visibility.Visible;
        var avatarWidth = EndUpAvatarBox is { IsVisible: true, ActualWidth: > 0 } a ? a.ActualWidth : 44;
        var followWidth = EndBtnFollow is { IsVisible: true, ActualWidth: > 0 } f ? f.ActualWidth : 92;
        var leftFixedWidth = hasOwner ? avatarWidth + 12 + 14 + followWidth + 16 : 0;
        var leftMinWidth = leftFixedWidth + (hasOwner ? 80 : 0);

        // 右侧动作栏实测。首次布局前用保守估算, 下一帧合并重排后会换成真实值。
        var rightWidth = EndRightGroup.ActualWidth > 0 ? EndRightGroup.ActualWidth : 340;

        var interactionsVisible = EndInteractionActions?.Visibility != Visibility.Collapsed;
        double interactionWidth;
        double rightWithoutInteractions;
        if (interactionsVisible)
        {
            if (EndInteractionActions is { ActualWidth: > 0 } actions)
            {
                interactionWidth = actions.ActualWidth;
                _endInteractionActionsWidth = actions.ActualWidth;
            }
            else
            {
                interactionWidth = 180;
            }
            rightWithoutInteractions = Math.Max(0, rightWidth - interactionWidth);
        }
        else
        {
            interactionWidth = _endInteractionActionsWidth > 0 ? _endInteractionActionsWidth : 180;
            rightWithoutInteractions = rightWidth;
        }

        // ★ 互动按钮只在"与 UP 信息同排放得下"时保留; 窄窗里先收它们, 不收 UP 信息。
        var showInteractions = EndPagePolicy.CanShowInteractionActions(
            contentWidth, leftMinWidth, rightWithoutInteractions, interactionWidth);

        if (showInteractions != interactionsVisible)
        {
            SetEndInteractionActionsVisible(showInteractions);
            QueueEndHeaderRelayout();
            return;
        }

        var available = contentWidth - leftFixedWidth - rightWidth;
        EndUpNameText.MaxWidth = Math.Clamp(available, 0, 320);
    }

    /// <summary>收起/恢复低优先级互动按钮; 收起前记住实测宽度, 供变宽时恢复判断。</summary>
    private void SetEndInteractionActionsVisible(bool visible)
    {
        if (EndInteractionActions == null) return;
        if (!visible && EndInteractionActions.Visibility == Visibility.Visible && EndInteractionActions.ActualWidth > 0)
            _endInteractionActionsWidth = EndInteractionActions.ActualWidth;
        EndInteractionActions.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>视频区尺寸变化(播完页可见时): 合并 120ms 后重算列数。</summary>
    private void QueueEndPageRelayout()
    {
        if (_closing || !_endPageVisible) return;
        _endPageRelayoutTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _endPageRelayoutTimer.Tick -= OnEndPageRelayoutTick;
        _endPageRelayoutTimer.Tick += OnEndPageRelayoutTick;
        _endPageRelayoutTimer.Stop();
        _endPageRelayoutTimer.Start();
    }

    private void OnEndPageRelayoutTick(object? sender, EventArgs e)
    {
        _endPageRelayoutTimer?.Stop();
        if (_closing || !_endPageVisible) return;
        RefreshEndRelated();
        ApplyEndPagePadding();
        ApplyEndHeaderResponsive(VideoAreaRoot?.ActualWidth ?? 0);
    }

    /// <summary>播完页自身视口变化时也要重排(浮层窗口的尺寸不一定传到 VideoAreaRoot)。</summary>
    private void OnEndFullPanelSizeChanged(object sender, SizeChangedEventArgs e)
        => QueueEndPageRelayout();

    /// <summary>
    /// 窄窗把播完页的左右留白从 48 收到 16(内容宽度因此多出 64 DIP)。
    /// 同时把内容列的宽度设为真实可用宽度，保证卡片按该宽度换行/换列。
    /// </summary>
    private void ApplyEndPagePadding()
    {
        if (EndFullPanel == null) return;
        var width = VideoAreaRoot?.ActualWidth ?? 0;
        if (width <= 0) return;

        var side = EndPagePolicy.HorizontalPaddingFor(width);
        var padding = EndFullPanel.Padding;
        if (Math.Abs(padding.Left - side) >= 0.5 || Math.Abs(padding.Right - side) >= 0.5)
            EndFullPanel.Padding = new Thickness(side, padding.Top, side, padding.Bottom);

        if (EndContentColumn == null) return;
        // ViewportWidth 已扣除 Padding 和滚动条占位，正是内容列可用宽度。
        // 首次布局前它可能为 0，先用视频区宽度保守估算，下一拍 SizeChanged 会修正。
        var available = EndFullPanel.ViewportWidth > 0
            ? EndFullPanel.ViewportWidth
            : Math.Max(0, width - padding.Left - padding.Right - 18);
        var contentWidth = Math.Min(EndPagePolicy.MaxContentWidth, available);
        if (Math.Abs(EndContentColumn.Width - contentWidth) >= 0.5)
            EndContentColumn.Width = contentWidth;
    }

    // ---------------------------------------------------------------- 点击

    /// <summary>点结束页上的头像/名字 → 与信息栏那条路完全相同(UP 主主页盖在主窗口内容区)。</summary>
    private void OnEndUpAvatarClick(object sender, MouseButtonEventArgs e) => OnUpPageClick(sender, e);

    /// <summary>点结束页上的关注 → 与信息栏那颗按钮共用同一个动作。</summary>
    private void OnEndFollowClick(object sender, RoutedEventArgs e) => OnFollowClick(sender, e);

    /// <summary>
    /// 点结束页上的点赞。
    /// ★ 直接复用 <see cref="OnLikeClick"/>: 它有完整的"长按三连吞点击 / 未登录提示 /
    ///   取消后锁 hover"逻辑, 抄一份必然漂移。区别只在于成功后由 UpdateActionCounts
    ///   把状态同步回本页(见 <see cref="SyncEndPageActions"/>)。
    /// </summary>
    private void OnEndLikeClick(object sender, RoutedEventArgs e) => OnLikeClick(sender, e);

    /// <summary>点结束页上的投币: 同一个投币弹窗链路。</summary>
    private void OnEndCoinClick(object sender, RoutedEventArgs e) => OnCoinClick(sender, e);

    /// <summary>点结束页上的收藏: 同一个收藏夹勾选窗。</summary>
    private void OnEndFavoriteClick(object sender, RoutedEventArgs e) => OnFavoriteClick(sender, e);

    /// <summary>
    /// 点结束页上的一张推荐卡: 换到那条视频。
    /// ★ 走 <see cref="PlayRelated"/> 而不是直接 PlayVideo —— 那里已经有"点自己没意义"
    ///   的挡板(接口滤过一次, 但同一片快速点两次仍可能撞上)。
    /// ★ bvid 从按钮的 Tag 拿: 结束页在浮层窗口里, 命令/相对源绑定都不可靠(见 XAML 注释)。
    /// </summary>
    private void OnEndRelatedClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string bvid }) return;
        PlayRelated(bvid);
    }
}
