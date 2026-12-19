using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{

    /// <summary>
    /// 是否正在关闭(窗口已隐藏, 但原生资源拆解尚未完成)。
    /// PlayerService 必须据此判断"不能复用" —— 否则复用到的窗口会在拆解结束时被 Close(),
    /// 表现为"点了视频又立刻自动退出"。
    /// </summary>
    public bool IsClosing => _closing;

    /// <summary>
    /// 当前是否真的在出声/走画面。
    /// ★ 只给"播放页入口"那类**低频** UI 用(30fps 的声波定时器本来就在读它),
    ///   不要塞进逐帧路径 —— 每次读都会碰一次 LibVLC 原生对象。
    /// </summary>
    public bool IsPlaying
    {
        get
        {
            if (_closing) return false;
            try { return _mp?.IsPlaying == true; }
            catch { return false; }   // 拆解途中原生对象可能已失效
        }
    }

    /// <summary>
    /// 播放/暂停/播完状态变化。由 <see cref="UpdatePlayButton"/> 统一触发(那里本来就负责读 IsPlaying),
    /// 关闭时再补一次, 让主窗口的「播放页」按钮立刻收起。
    /// </summary>
    public event Action? PlaybackStateChanged;

    private bool _reportedIsPlaying;

    /// <summary>已应用默认标签的稿件。切分 P 或重试仍在同一稿件, 保留用户手选的标签。</summary>
    private string _infoTabBvid = "";

    /// <summary>
    /// 把"当前是否在播放"通知出去, 值没变就什么都不做。
    /// ★ 必须在 UI 线程调用 —— 所有调用点(Playing/Paused/EndReached 的派发体、OnClosing)
    ///   都已经在 UI 线程, 订阅方(PlayerFab)可以直接更新控件。
    /// </summary>
    private void NotifyPlaybackStateChanged()
    {
        var playing = IsPlaying;
        if (playing == _reportedIsPlaying) return;
        _reportedIsPlaying = playing;
        PlaybackStateChanged?.Invoke();
    }

    /// <summary>
    /// 待定位的评论(消息页「点击回复 → 在播放器里定位到这条评论」用, 2026-12-04)。
    /// 0 = 没有待定位目标。换片时由 <see cref="ResetForNewMedia"/> 之后显式设置。
    /// </summary>
    private long _pendingFocusRpid;
    private long _pendingFocusRootRpid;

    /// <summary>
    /// 待定位的分P 序号(链接带 <c>?p=N</c> 时由 <see cref="PlayVideo"/> 写入, 2026-12-13)。
    /// 0 = 没有指定。分P 的 cid 要等详情回来才知道, 所以这里只存序号,
    /// 由 <see cref="LoadVideoAsync"/> 在拿到 pages 之后换算成 cid。
    /// ★ 属于"这一片": <see cref="ResetForNewMedia"/> 清零, PlayVideoCore 在它之后重新写入。
    /// </summary>
    private int _pendingPage;

    /// <summary>
    /// 切换视频(用于 PlayerService 复用窗口场景): 停止当前播放, 加载新 bvid。
    /// </summary>
    /// <param name="page">
    /// 要播的分P 序号(1 起; 0 = 第一个 P)。链接带 <c>?p=N</c> 时由
    /// <see cref="Services.BiliMediaRouter"/> 传进来 —— 具体 cid 要等详情回来才知道,
    /// 所以这里只记下序号, 由 <see cref="LoadVideoAsync"/> 解析。
    /// </param>
    public void PlayVideo(string bvid, BangumiPlaylist? bangumi = null, int page = 0)
        => PlayVideoCore(bvid, bangumi, 0, 0, page);

    /// <summary>
    /// 播放视频并定位到某条评论(消息页卡片点「回复」时调用)。
    /// 复用窗口时也生效: 若本来就是这条视频在播, 不重新加载, 直接跳到评论区定位。
    /// </summary>
    public void PlayVideoAndFocusComment(string bvid, long commentRpid, long rootRpid)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;
        // 同一条视频正在播: 不必重载, 直接定位(否则会把正在看的位置冲掉)
        if (bvid == _currentBvid && _mp.IsPlaying)
        {
            _pendingFocusRpid = commentRpid;
            _pendingFocusRootRpid = rootRpid;
            // 确保评论页在、且评论已加载(不然根评论定位没有列表可用)
            if (TabComments != null && TabComments.IsChecked != true)
                TabComments.IsChecked = true;
            else if (!_commentsLoaded)
                _ = LoadCommentsAsync();
            _ = FocusPendingCommentAfterVideoReadyAsync();
            return;
        }
        PlayVideoCore(bvid, null, commentRpid, rootRpid);
    }

    /// <summary>
    /// <see cref="PlayVideo"/> / <see cref="PlayVideoAndFocusComment"/> 的共同实现。
    /// ★ 聚焦目标必须在 <see cref="ResetForNewMedia"/> **之后**写: 那个方法会把每片状态清空。
    /// ★ <paramref name="page"/> 同理: 它属于"这一片", 必须在本方法里(ResetForNewMedia 之后)
    ///   重新写入, 否则会被重置清掉。
    /// </summary>
    private void PlayVideoCore(string bvid, BangumiPlaylist? bangumi,
        long focusRpid, long focusRootRpid, int page = 0)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;
        if (bvid == _currentBvid && _mp.IsPlaying)
        {
            // 同一条视频已经在播: 带 ?p=N 且目标 P 与当前不同才换段, 否则什么都不用做
            // (重载会把正在看的位置冲掉)。
            if (page > 0)
            {
                foreach (var p in _pages)
                {
                    if (p.Page != page) continue;
                    if (p.Cid != _currentCid) _ = SwitchToPageAsync(p);
                    return;
                }
                // 分P 列表还没加载出来: 退回重载, 由 LoadVideoAsync 按 _pendingPage 解析
            }
            else
            {
                return;
            }
        }
        // 普通换片: 丢弃可能残留的「播放全部」待装配队列, 并结束上一次播放全部会话(2026-12-06)。
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        try { _mp.Stop(); } catch { }
        _currentBvid = bvid;
        _isLocalPlayback = false;
        _isLive = false;
        // ★ 诊断: 记下"正在放哪一路" —— 冻结现场的快照里要有它
        //   (见 Services/DiagnosticsState)。
        DiagnosticsState.Set("播放中视频", bvid);
        DiagnosticsState.Note($"开始播放 {bvid}");
        SetBangumiPlaylist(bangumi);
        ResetForNewMedia();
        _pendingFocusRpid = focusRpid;
        _pendingFocusRootRpid = focusRootRpid;
        _pendingPage = page > 0 ? page : 0;
        _ = LoadVideoAsync();
    }

    // ------------------------------------------------------------ 简介折叠 + 相关视频(2026-10-12)

    /// <summary>点相关视频卡片: 换成那个视频</summary>
    public RelayCommand PlayRelatedCommand { get; }

    /// <summary>简介是否处于"展开"态。默认 false = 折叠(短简介看不出来, 长简介默认收起)。</summary>
    private bool _descExpanded;

    /// <summary>相关视频的加载代次: 换片后作废上一片的在飞请求</summary>
    private int _relatedGen;

    /// <summary>
    /// 「展开简介」按钮。
    ///
    /// ★ 折叠判据抽在 <see cref="DescFoldPolicy"/>: "要不要折 / 按钮出不出现 / MaxHeight 给多大"
    ///   是**一组**结论, 拆开写必然自相矛盾(比如按钮藏了但 MaxHeight 还夹着 108)。
    ///
    /// ★★ 测量部分必须遵守两条顺序约束:
    ///   ① 判据是"文本**不限高**时需要多高", 所以 Measure 之前**必须先把 MaxHeight 摘掉**:
    ///      WPF 的 Measure 会遵守 MaxHeight —— 折叠态下 MaxHeight 就是 108,
    ///      于是 DesiredSize.Height 拿回来恒等于 108, 与阈值比较永远不成立
    ///      ⇒ 按钮**永远不出现**(实测: 40 行简介 + 展开按钮 Collapsed + DesiredHeight=108)。
    ///   ② try/finally 不能省: Measure 抛异常时若没装回去, 简介就会永远失去高度上限(撑满整屏)。
    /// ★ 另一个容易写错的替代品是读 ActualHeight: 折叠态下它也被 MaxHeight 夹住,
    ///   同样永远判不出"超没超"。必须用无上限的那次测量。
    /// ★ 宽度未知(窗口还没布局)时直接隐藏按钮: 那时的 0 宽度会算出 0 高度,
    ///   判成"不溢出"就对了, 但纯属巧合, 所以这里显式处理而不是让它自然走完。
    /// ★★ 关掉「显示相关视频」时**在宽度判据之前**就展开: 此时简介不再需要为下方的
    ///   推荐列表让位置(用户 2026-11-16 报的"关了相关视频, 简介还是折着")。
    ///   提前处理也保证"在评论 tab 上改设置"时同样生效 —— 那一刻宽度是 0, 走宽度早退
    ///   会把旧的 MaxHeight 留在那里, 切回简介 tab 先看到一个仍然折着的简介。
    /// </summary>
    private void UpdateDescFold()
    {
        if (DescText == null || BtnDescFold == null) return;

        if (!Svc.Settings.ShowRelatedVideos)
        {
            // 不测量(needed 传 0 即可): 结果与简介多长无关, 永远是"整段展开 + 无按钮"。
            ApplyDescFoldResult(DescFoldPolicy.Decide(relatedVisible: false, _descExpanded, 0));
            return;
        }

        var width = DescText.ActualWidth;
        if (width <= 1)
        {
            // 还没量到宽度: 先不显示。等布局跑完由 SizeChanged 再调一次。
            BtnDescFold.Visibility = Visibility.Collapsed;
            return;
        }

        // ★ 临时摘掉 MaxHeight 再量 —— 见方法说明。try/finally 不能省。
        var needed = 0d;
        try
        {
            DescText.MaxHeight = double.PositiveInfinity;
            DescText.Measure(new Size(width, double.PositiveInfinity));
            needed = DescText.DesiredSize.Height;
        }
        finally
        {
            // 先装回折叠态的上限; 真正的值由下面 ApplyDescFoldResult 统一写。
            // 不装回的话, 一旦下面抛异常, 简介就永远没有高度上限了。
            DescText.MaxHeight = DescFoldPolicy.CollapsedHeight;
        }

        ApplyDescFoldResult(DescFoldPolicy.Decide(relatedVisible: true, _descExpanded, needed));
    }

    /// <summary>
    /// 应用 <see cref="DescFoldPolicy"/> 的结论(状态 + MaxHeight + 按钮可见性 + 文案)。
    /// ★ 三个值一起写: 只改其中一个就会出现"按钮藏了简介还折着"这类半截状态。
    /// </summary>
    private void ApplyDescFoldResult(DescFoldPolicy.Result result)
    {
        _descExpanded = result.Expanded;
        DescText.MaxHeight = result.MaxHeight;
        BtnDescFold.Visibility = result.ShowButton ? Visibility.Visible : Visibility.Collapsed;
        ApplyDescFoldText();
    }

    /// <summary>
    /// 「展开/收起」那行文字的**唯一**写法点(文案 + 箭头一起换方向)。
    ///
    /// ★ 为什么单独抽出来: 文案与箭头(Path 的 Tag)必须在**同一次**调用里同步更新,
    ///   而它们分属两个不同的对象(TextBlock 与 Path)。留在 UpdateDescFold 里就地写没问题,
    ///   但一旦以后新增第二个入口(比如键盘快捷键/右键菜单)忘了改箭头方向,
    ///   就会出现"点了展开, 文字说收起、箭头还朝下"这种自相矛盾的按钮。
    /// ★ 箭头是 Themes/Styles.xaml 里的 FoldChevronStyle: 一个**向下的 chevron**,
    ///   展开时靠 Tag=True 触发 180° 翻转 —— 不是换成另一个字符, 所以两个状态的
    ///   墨迹尺寸与基线完全一致(旧版 ⌄/⌃ 会上下跳)。
    /// </summary>
    private void ApplyDescFoldText()
    {
        if (BtnDescFoldLabel != null) BtnDescFoldLabel.Text = _descExpanded ? "收起简介" : "展开简介";
        // Tag=True 时 FoldChevronStyle 把箭头翻 180°(朝上 = 收起)
        if (BtnDescFoldGlyph != null) BtnDescFoldGlyph.Tag = _descExpanded;
        if (BtnDescFold != null) BtnDescFold.ToolTip = _descExpanded ? "收起简介" : "展开完整简介";
    }

    /// <summary>展开/收起简介</summary>
    private void OnDescFoldClick(object sender, RoutedEventArgs e)
    {
        _descExpanded = !_descExpanded;
        UpdateDescFold();
        // 展开后要把焦点挪开: 按钮在浅色主题下有焦点框, 停在上挺难看;
        // 而且按空格(播放/暂停)会打在按钮上而不是视频。
        DescText.Focus();
    }

    // ------------------------------------------------------------ 视频标签(issue #98)

    /// <summary>
    /// 异步取当前视频的标签并挂到信息栏(2026-11-20, issue #98)。
    /// ★ 与相关视频/字幕同款: 不 await 在起播链里; 失败静默 —— 标签只是补充信息,
    ///   不能因为它没拿到就让标题/简介/播放出问题。
    /// ★ 代次闸门: 用户连点两个视频时, 慢的那份标签不能盖到新视频上。
    /// </summary>
    private async Task LoadVideoTagsAsync(int gen, string bvid)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;

        var (ok, _, tags) = await Svc.Api.GetVideoTagsAsync(bvid);
        if (_closing || gen != _loadGen) return;
        if (TagList == null) return;

        if (!ok || tags.Count == 0)
        {
            TagList.ItemsSource = null;
            TagList.Visibility = Visibility.Collapsed;
            return;
        }
        TagList.ItemsSource = tags;
        TagList.Visibility = Visibility.Visible;
    }

    /// <summary>换片 / 直播 / 本地文件时先把标签收掉, 免得停在上一片视频的 tag 上。</summary>
    private void ClearVideoTags()
    {
        if (TagList == null) return;
        TagList.ItemsSource = null;
        TagList.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 点标签 = 用 BiliDesk 自己的搜索页搜这个标签(2026-11-20, issue #98)。
    ///
    /// ★ 不走内置浏览器: 标签点开就是要看这个标签下的视频, 在应用内搜出来的就是原生卡片,
    ///   点开直接进原生播放器; 跳 WebView2 反而要重新加载网页、还得再点一次才能播。
    /// ★ 主窗口正常存在时走 <see cref="MainWindow.NavigateToSearch"/>: 切到搜索页、不新开窗口,
    ///   并把最小化的主窗口还原到前台。极端情况(启动早期/主窗口未登记)退回独立搜索窗口 ——
    ///   那条路同样是原生 SearchPage, 仍然不碰 WebView。
    /// </summary>
    private void OnTagClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || tag.Length == 0) return;

        if (SvcWindow.Main is { } main)
        {
            main.NavigateToSearch(tag);
            return;
        }

        Svc.Navigate?.OpenSearch(tag);
    }

    /// <summary>
    /// 载入当前视频的相关视频。
    ///
    /// ★★ 2026-10-13 用户报"相关视频只有 8 个, 添加更多视频, 往下滑刷新":
    ///   接口一次就返 40 条且翻页无效(实测 ps/pn 都不影响, 见 GetRelatedAsync 的说明),
    ///   所以这里把结果存在 <see cref="_relatedAll"/>, 界面只挂前
    ///   <see cref="RelatedPageSize"/> 条; 滚到附近时由 <see cref="ShowMoreRelated"/>
    ///   再补一批。列表用 <see cref="_relatedItems"/> 这个 ObservableCollection, 追加即刷新,
    ///   不重排已有卡片(详见该字段的说明)。
    ///
    /// ★★ 2026-12-13 用户要求"接口返回的 40 条砍成 10 条, 只允许划 10 条":
    ///   落库前先截到 <see cref="RelatedMaxItems"/> 条 —— 首屏 5 + 补一批 5 就到顶,
    ///   自动连播队列与「已关注」回填也只用这 10 条, 不会再多请求/多展示。
    /// </summary>
    private async Task LoadRelatedAsync(string bvid)
    {
        if (_closing || string.IsNullOrEmpty(bvid)) return;

        // ★ 两个用途, 两个开关, 互不替代(2026-11-19):
        //   ① 「显示相关视频」—— 决定信息栏里**看不看得到**这一块;
        //   ② 「自动连播」     —— 把同一份列表固定成**播放队列**(见 PlayerWindow.Autoplay)。
        //   所以关掉显示时**仍然要请求**, 只是不往界面上挂。两个都关才一个请求都不发。
        var showPanel = Svc.Settings.ShowRelatedVideos;
        var needQueue = Svc.Settings.AutoPlayNext;
        if (!showPanel && !needQueue)
        {
            // ClearRelatedPanel 还会让在途请求的 gen 作废, 双保险。
            ClearRelatedPanel();
            return;
        }

        // 直播/本地文件没有"相关视频"这回事(见 LoadLiveAsync 里对 DescText 的处理)
        if (RelatedPanel == null || RelatedList == null) return;

        var gen = ++_relatedGen;

        // 先清空再转圈: 不清的话上一次的卡片会一直挂在界面上, 而那批推荐与当前视频无关。
        _relatedAll = new List<VideoItem>();
        _relatedShown = 0;
        ClearRelatedItems();
        if (showPanel)
        {
            if (!ReferenceEquals(RelatedList.ItemsSource, _relatedItems))
                RelatedList.ItemsSource = _relatedItems;
            RelatedPanel.Visibility = Visibility.Visible;
            RelatedLoadingRing.Visibility = Visibility.Visible;
            // 骨架(2026-12-13): 面板刚被清空过(见上面的 ClearRelatedItems), 这里必为空,
            // 所以直接置 true; 与右上角那只小转圈并存 —— 转圈占标题行, 骨架占列表区, 不冲突。
            RelatedSkeleton.IsActive = true;
            RelatedHint.Text = "正在加载…";
        }

        var (ok, err, items) = await Svc.Api.GetRelatedAsync(bvid);
        // 代次比对: 换片后这批结果就不属于当前视频了, 丢掉(与 ClearDanmaku 那套同款闸门)
        if (_closing || gen != _relatedGen) return;

        if (showPanel)
        {
            RelatedLoadingRing.Visibility = Visibility.Collapsed;
            RelatedSkeleton.IsActive = false;
            RelatedHint.Text = "";
        }

        if (!ok || items == null || items.Count == 0)
        {
            // ★ 失败/为空时把整块藏起来, 而不是留一个空标题 + 一句报错:
            //   "相关视频"下面是空的比不显示更糟(看着像功能坏了)。
            //   真的想给用户一个交代, 那该走 Toast, 而这属于后台补充信息, 不该打扰。
            if (showPanel) RelatedPanel.Visibility = Visibility.Collapsed;
            // 保持位置的换片拿不到新推荐时，收起占位并按新内容夹取一次。
            if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
            // 只写 errors.txt 不弹窗: 相关视频是后台补充信息, 失败不该打断看片。
            // 包一层 Exception 是因为 App.ReportError 只收 Exception(它的唯一用途就是落盘),
            // 这里不去动那个公共签名 —— 加一个 string 重载会让人以为"失败可以不记录"。
            App.ReportError(new InvalidOperationException($"相关视频加载失败({bvid}): {err ?? "未知错误"}"));
            return;
        }

        // ★ 只保留前 10 条(2026-12-13 用户要求)。GetRange 会复制一份引用列表, 之后
        //   AppendRelatedRange/MarkRelatedFollowedAsync/自动连播都从这份截断后的列表走。
        _relatedAll = items.Count > RelatedMaxItems ? items.GetRange(0, RelatedMaxItems) : items;

        // 自动连播: 这份列表就是"固定播放队列"(只有会话起点那一份会被采纳, 见实现说明)。
        //   优先级上它排在分P / 合集链之后 —— 前两者都接不上时才轮到相关视频。
        ApplyAutoPlayVideoChain(bvid, _relatedAll);

        // 播完页可能正显示着(用户在播完页上改了设置/换了片又重新播完): 推荐网格同步刷新。
        if (_endPageVisible) RefreshEndRelated();

        if (showPanel)
        {
            // 先挂第一批(打开播放器先看到 5 条, 不一下铺满)
            _relatedShown = Math.Min(RelatedPageSize, _relatedAll.Count);
            AppendRelatedRange(0, _relatedShown);
            if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore();

            // 相关接口(archive/related)与热门同构, 字段表里没有 is_followed:
            // 卡片先出来, 再异步补「已关注」标签(与搜索页同一套做法)。
            // ★ 面板不显示时这一步纯属白打一次接口, 跳过。
            MarkRelatedFollowedAsync(_relatedAll, gen).Forget();
        }
    }

    /// <summary>
    /// 相关视频展示后, 异步给卡片补「已关注」标签(2026-11-14)。
    ///
    /// 相关接口不下发 is_followed, 只能拿本批作者的 mid 去
    /// <see cref="ApiClient.GetFollowedMidsAsync"/> 批量问一次(接口一次最多 40 个,
    /// 这里传的是截断后的整批列表, 最多 10 个)。三条约束与搜索页完全一致:
    ///   · **不挡列表**: 卡片先出来, 关注状态回来后再改 IsAuthorFollowed ——
    ///     VideoItem 带 INPC, 标签会自己出现, 不需要重挂 ItemsSource;
    ///   · **按代次丢弃**: 换片后在飞的这批 mid 已经不属于当前视频, 直接跳过;
    ///   · **失败静默**: 未登录时这个接口本来就是 -101, 标签只是装饰。
    ///
    /// ★ 给**整批已截断的列表**(最多 10 条)打标而不是只给首屏 5 条: ShowMoreRelated 后续补的是同一批
    ///   条目对象, 标签已经在数据上, 滚到第 9 条时不会又变回没有。
    /// </summary>
    private async Task MarkRelatedFollowedAsync(IReadOnlyList<VideoItem> items, int gen)
    {
        if (_closing || !Svc.Session.HasLogin || items.Count == 0) return;

        var mids = items.Where(i => i.OwnerMid > 0)
                        .Select(i => i.OwnerMid)
                        .Distinct()
                        .ToList();
        if (mids.Count == 0) return;

        var (ok, _, followed) = await Svc.Api.GetFollowedMidsAsync(mids);
        if (!ok || followed.Count == 0) return;

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (_closing || gen != _relatedGen) return;
            foreach (var item in items)
            {
                // 只置 true: 条目初始都是 false, 没有"取消关注"需要同步回去的场景。
                if (followed.Contains(item.OwnerMid)) item.IsAuthorFollowed = true;
            }
        });
    }

    /// <summary>
    /// 设置页「显示相关视频」开关变化。
    ///
    /// ★ 关闭: 立即清空并隐藏整块 —— 不等换片, 否则用户改完设置看不到任何反应。
    /// ★ 打开: 当前是在线视频就重新加载; 直播/本地文件没有 bvid(或已标记本地播放),
    ///   本来就没有相关视频, 直接跳过。
    /// ★ 重新加载走 LoadRelatedAsync 的代次闸门: 快速开关两次也只保留最后一次结果。
    /// ★★ 简介折叠与相关视频是**联动**的(2026-11-16): 关掉后简介不再需要让位置,
    ///   要立刻整段展开; 重新打开后恢复折叠。所以这里必须先重算一次折叠 ——
    ///   否则改了设置, 推荐列表没了、简介却还折着, 信息栏里平白多出一个「展开简介」。
    /// </summary>
    private void OnRelatedVideosSettingChanged()
    {
        if (_closing) return;
        // ★ 放在分支之前: 两个方向都要重算(关掉 → 展开, 打开 → 重新按 6 行折叠)。
        UpdateDescFold();
        if (!Svc.Settings.ShowRelatedVideos)
        {
            ClearRelatedPanel();
            if (IsRestoringInfoScrollForCurrentVideo) FinishInfoScrollRestore(restoreOffset: false);
            // 播完页同样要跟着收起推荐区(用户明确说过不想看推荐)。
            if (_endPageVisible) RefreshEndRelated();
            return;
        }
        if (_isLive || _isLocalPlayback || string.IsNullOrEmpty(_currentBvid)) return;
        _ = LoadRelatedAsync(_currentBvid);
    }

    /// <summary>
    /// 信息栏滚动: 滚到相关视频附近时把下一批补上(用户要求"往下滑刷新出更多相关视频")。
    ///
    /// ★ 判据是"相关视频列表的**底部**离视口底部还有不到一屏", 不是"滚到底":
    ///   等用户真的滚到最底才补, 会先出现"列表空了半屏"的空白期, 看着像没有了。
    /// ★ 只在往下滚的方向补: 往上滚回来时不该再 append(已经补过的就在那儿)。
    ///   <see cref="ShowMoreRelated"/> 本身幂等, 这里加方向判断是省掉无谓的 ItemsSource 重挂 ——
    ///   每次重挂都会让 ItemsControl 重新生成全部容器, 一屏卡片会闪一下。
    /// </summary>
    private void OnInfoScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_closing) return;
        if (sender is not ScrollViewer sv) return;

        // 分P 弹层(2026-11-22): 弹层的位置锚在**不滚动**的信息栏外层, 页面一滚它就会
        // 悬在完全不相干的内容上(用户截图: 滚到相关视频了, 分P 面板还浮在那儿)。
        // 信息栏自己滚动视作"离开这个入口"的动作, 直接收起 —— 与网页/系统下拉层的行为一致。
        // ★★ 必须判 OriginalSource: ScrollChanged 是**冒泡**的路由事件, 弹层里分P 列表
        //    自己的 ScrollViewer 滚动时, 事件也会送到 InfoScroll 的这个处理器上
        //    (实测: sender=InfoScroll, OriginalSource=列表自己的 ScrollViewer,
        //     VerticalChange=列表滚了多少)。只看 VerticalChange 会把"在面板里滚列表"
        //     误判成"页面在滚", 面板刚滚一下就被自己关掉(用户报)。
        // ★ 判 VerticalChange 而不是每次 ScrollChanged: 内容变高/变宽导致的布局事件
        //   也会触发本事件, 那种情况下弹层不该被关掉。
        if (ReferenceEquals(e.OriginalSource, sv) && Math.Abs(e.VerticalChange) > 0.5)
            ClosePagesPopup();
        // 历史换片保持位置期间，占位高度与新列表的 extent 变化都是程序性的。
        // 这时不能顺手补页/加载评论，否则会在恢复前继续改变新列表高度。
        if (IsRestoringInfoScrollForCurrentVideo)
        {
            UpdateCommentBackToTop(sv);
            return;
        }
        // 回到顶部要先于"往上滚就返回"判定: 往上滚回阈值以内时它也要熄灭
        UpdateCommentBackToTop(sv);
        // issue #89: 向下滚时把右下角工具列淡出, 别让它一直压着评论最右侧几列字
        UpdateCommentFabAutoHide(e);

        // ★★ 评论内容窗口必须**两个方向都处理**(2026-11-09):
        //   旧实现 `VerticalChange < 0` 直接 return, 向上滚动时既不恢复也不释放 ——
        //   用户按住滚动条拖回已经看过的内容, 看到的先是空模板, 要等别的时机才刷出来。
        //   视口内同步恢复(拖到哪一帧, 那一屏就得有内容)。
        // ★★★ 2026-11-17 修滑动卡顿: 不再"单帧位移大就 forceLayout" ——
        //   平滑滚轮(WheelScroll)一格 ≈120px, 拖滚动条更是每帧大跳, 旧判定几乎逐帧
        //   命中, 把整个外层滚动区的脏布局每帧同步结清, 拖拽发涩。现在先直接量坐标,
        //   RestoreVisibleCommentCardsNow 内部只在"该恢复却一张没恢复出来"时才兜底
        //   UpdateLayout 重扫(见该方法说明)。方向记下来给预取带偏置用。
        if (e.VerticalChange > 0) _commentScrollDirection = 1;
        else if (e.VerticalChange < 0) _commentScrollDirection = -1;
        RestoreVisibleCommentCardsNow();
        QueueCommentContentWindow();

        // 往上滚不补**新内容**(相关视频与评论都是"向下无限加载")
        if (e.VerticalChange < 0) return;

        MaybeShowMoreRelated(sv);
        // 评论翻页(issue #55, 2026-11-08): 不在评论 tab / 详情页打开时由内部闸门挡住
        MaybeLoadMoreComments(sv);
    }

    /// <summary>
    /// 相关视频补页(逻辑与原 OnInfoScrollChanged 完全一致, 只是拆出来给两条加载路径共用入口)。
    /// ★ 判据是"相关视频列表的**底部**离视口底部还有不到一屏", 不是"滚到底":
    ///   等用户真的滚到最底才补, 会先出现"列表空了半屏"的空白期, 看着像没有了。
    /// </summary>
    private void MaybeShowMoreRelated(ScrollViewer sv)
    {
        if (_closing || _relatedShown >= _relatedAll.Count) return;
        // 评论 tab 下相关视频整块是隐藏的(IntroPanel 被折叠, 但 RelatedPanel 自身的
        // Visibility 仍是 Visible) —— 这里要显式挡一下, 否则滚评论也会一直给相关视频补页。
        if (CommentsPanel != null && CommentsPanel.Visibility == Visibility.Visible) return;
        // 换片后 _relatedAll 是空的, 上面的闸门已经挡住; 这里再确认面板是显示的,
        // 免得在"评论 tab"下也补(相关视频属于简介 tab, 评论 tab 下整块是隐藏的)。
        if (RelatedPanel == null || RelatedPanel.Visibility != Visibility.Visible) return;

        var targetBottom = RelatedList.TransformToVisual(sv)
            .Transform(new Point(0, RelatedList.ActualHeight)).Y;
        if (targetBottom - (sv.VerticalOffset + sv.ViewportHeight) < sv.ViewportHeight)
            ShowMoreRelated();
    }

    /// <summary>相关视频每批抬高多少目标条数(滚到附近时按这个量往后推)</summary>
    /// ★ 2026-12-13 由 8 降到 5: 用户要求"少显示几条、把剩下的卡片放大", 卡片从 96×54 长到 128×72
    ///   以后再挂 8 条, 首屏就只剩半列能看。条数只是"一次挂几张", 继续往下滚会按同样的步长补,
    ///   总数由 <see cref="RelatedMaxItems"/> 封顶(10 条)。
    private const int RelatedPageSize = 5;

    /// <summary>
    /// 相关视频最多保留/展示多少条(2026-12-13 用户要求: 接口给 40 条, 只允许划 10 条)。
    /// ★ 截断在 <see cref="LoadRelatedAsync"/> 落库那一步, 之后补页、自动连播队列、
    ///   「已关注」回填都从截断后的列表走 —— 只需要这一处上限, 各条链路不会各自漂移。
    /// </summary>
    private const int RelatedMaxItems = 10;

    /// <summary>当前视频的相关视频**全量**(接口一次给 40 条, 落库时截到 <see cref="RelatedMaxItems"/> 条;
    /// 界面最终挂到 <see cref="_relatedShown"/> 条)</summary>
    private List<VideoItem> _relatedAll = new();

    /// <summary>
    /// 界面**目标**展示条数(不是"已挂上的条数", 已挂上的是 <see cref="_relatedItems"/>.Count)。
    /// 换片时归零。
    ///
    /// ★★ 2026-11-21: 为什么要有"目标"这一层 —— 见 <see cref="_relatedItems"/> 的 ②。
    /// </summary>
    private int _relatedShown;

    /// <summary>已经排过一次"逐条补上"的调度; 滚动时避免排几十个回调(与评论的 RevealScheduled 同款)</summary>
    private bool _relatedRevealScheduled;

    /// <summary>
    /// 已经挂到界面上的相关视频(绑定到 <see cref="RelatedList"/> 的唯一一份 ItemsSource)。
    ///
    /// ★★★ 2026-11-21 修"相关视频往下滑卡顿、加载完后就不再卡"(两件事, 缺一不可):
    ///
    ///   ① **不能重挂 ItemsSource**。旧实现每补一批都
    ///      `RelatedList.ItemsSource = _relatedAll.GetRange(...)` —— 换 ItemsSource
    ///      等于把已生成的卡片全部丢弃重建(容器、DataTemplate、绑定、封面的 Cover.Source
    ///      附加属性全部重跑)。探针实测(Debug, 真 PlayerWindow): 五批 8/16/24/32/40 条
    ///      分别 **89 / 117 / 173 / 253 / 272ms**, 每次都把首条容器换掉; 改成只追加后
    ///      已有容器一个都不重建。
    ///   ② **一次只建一张卡**(见 <see cref="_relatedRevealScheduled"/>)。只做 ① 仍然一批
    ///      40~57ms 卡一下 —— 探针实测单张相关视频卡(建树 + 测量)4~9ms, 8 张一起建就是
    ///      44ms, 远超一帧预算。改成一帧一张后实测每帧 4.1~8.5ms(平均 5.6ms), 落在
    ///      16.7ms 的帧预算内。
    ///
    /// ★ 为什么补页会自己连起来(与"加载完全后就不卡"直接相关): 补页让列表变高, 高度变化
    ///   本身就会发一次 ScrollChanged, 于是 `MaybeShowMoreRelated` 又被判为"快到底了"。
    ///   探针里**不用任何用户滚动**, 8 条挂上后立刻变 16 条 —— 一次手势内直接补到 40 条。
    ///   这正是旧写法"一次滑动里连续重建三四遍整表"的来源。
    ///
    /// ★ 这里**不做去重**: 接口一次返的 40 条本身不重复, 追加的又是同一份 <see cref="_relatedAll"/>
    ///   的切片, 不存在"同一条进两次"的可能。
    /// </summary>
    private readonly ObservableCollection<VideoItem> _relatedItems = new();

    /// <summary>
    /// 把 <see cref="_relatedAll"/> 的 [from, to) 段**一次性**追加到界面集合。
    ///
    /// ★ 只给首屏用(打开播放器时先看到 5 条): 那一下发生在起播链里,
    ///   用户本来就在等, 40ms 不刺眼。**后续补页走 <see cref="ScheduleRelatedReveal"/>
    ///   逐条加**, 别在这里一次塞一批(理由见 <see cref="_relatedItems"/> 的 ②)。
    /// </summary>
    private void AppendRelatedRange(int from, int to)
    {
        for (var i = Math.Max(0, from); i < to && i < _relatedAll.Count; i++)
            _relatedItems.Add(_relatedAll[i]);
    }

    /// <summary>
    /// 清空界面上的相关视频, 但**保留** ItemsSource 绑定。
    ///
    /// ★ 保留绑定是为了下一次 LoadRelatedAsync 不必再换一次 ItemsSource: 集合清空时
    ///   ItemsControl 收到 Reset, 容器照样全部拆掉(换片本来也该拆)。
    /// </summary>
    private void ClearRelatedItems()
    {
        if (_relatedItems.Count > 0) _relatedItems.Clear();
    }

    /// <summary>
    /// 把界面展示目标往后推一批(信息栏滚到相关视频附近时调)。
    ///
    /// ★ 幂等 + 到顶即停: 已经全展示完时什么都不做。
    /// ★ 换片后 <see cref="_relatedAll"/> 是空的, 这里直接返回 —— 不会把上一片的
    ///   推荐补进新片的列表(那是"点下去跳到不相干视频"的老 bug)。
    /// ★★★ 这里**只改目标, 不建卡片**: 真正的挂载交给 <see cref="ScheduleRelatedReveal"/>
    ///   逐帧做。探针实测每张卡建树+测量 4~9ms(Debug), 一批 8 张一起建就是 40~70ms 的冻结,
    ///   而滚轮/拖动滚动条时的卡顿就是这么来的 —— 补页本身不该占满一整帧。
    /// </summary>
    private void ShowMoreRelated()
    {
        if (_closing || _relatedShown >= _relatedAll.Count) return;
        _relatedShown = Math.Min(_relatedShown + RelatedPageSize, _relatedAll.Count);
        ScheduleRelatedReveal();
    }

    /// <summary>
    /// 排一次"逐条补上"(一次回调只加一条, 加到目标为止)。
    ///
    /// ★ 用 Background 优先级: 输入、布局、渲染都排在它前面, 所以它只在**帧间空隙**里跑。
    ///   这正是要的效果 —— 滑动时每帧只多花一张卡的钱, 而不是一口气 44ms。
    /// ★ 防重入: 连续滚动会不停抬目标, 但回调只该有一条在队里(与评论的
    ///   <c>_commentRevealScheduled</c> 同样做法)。
    /// </summary>
    private void ScheduleRelatedReveal()
    {
        if (_closing || _relatedRevealScheduled) return;
        _relatedRevealScheduled = true;
        Dispatcher.BeginInvoke(new Action(RevealRelatedOne), DispatcherPriority.Background);
    }

    /// <summary>
    /// 逐条补上的单步: 加一条, 没到目标就再排一次。
    ///
    /// ★ 索引直接用 `_relatedItems.Count`: 挂上的永远是从 <see cref="_relatedAll"/> 开头起
    ///   连续的一段, 所以"已挂条数"就是下一条的下标, 不需要额外游标。
    /// ★ 换片后两个集合都清空(`_relatedShown` 也归零), 这里的第一道闸门直接把这次回调
    ///   变成空转 —— 不会把新片的条目按旧下标记进去。
    /// </summary>
    private void RevealRelatedOne()
    {
        _relatedRevealScheduled = false;
        if (_closing) return;
        if (_relatedItems.Count >= _relatedShown) return;
        if (_relatedItems.Count >= _relatedAll.Count) return;
        _relatedItems.Add(_relatedAll[_relatedItems.Count]);
        if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore();
        if (_relatedItems.Count < _relatedShown) ScheduleRelatedReveal();
    }

    /// <summary>相关视频卡片的点击: 切到那个 bvid</summary>
    private void PlayRelated(object? param)
    {
        // ★ 必须真的转成 string 再用: CommandParameter 从 XAML 过来是 object,
        //   直接拿它和 _currentBvid 比是**引用比较** —— 编译器会警告 CS0252,
        //   而运行时几乎永远不相等, 表现为"点了相关视频没反应"。
        var bvid = param as string;
        if (_closing || string.IsNullOrEmpty(bvid)) return;
        // 点自己没意义(接口那边已经滤掉了, 这里再挡一道是防"同一片快速点两次")
        if (bvid == _currentBvid) return;
        PlayVideo(bvid);
    }

    /// <summary>
    /// 打开一个直播间。
    /// 与点播的区别: 直播没有总时长/进度、没有弹幕回放、也没有三连与历史进度上报,
    /// 所以互动按钮全部禁用(复用 _isLocalPlayback 那套判断), 进度条置灰。
    /// </summary>
    public void PlayLive(long roomId, string? roomTitle = null)
    {
        if (_closing || roomId <= 0) return;
        if (_isLive && roomId == _liveRoomId && _mp.IsPlaying) return;
        try { _mp.Stop(); } catch { }
        _currentBvid = "";
        _isLocalPlayback = true;   // 没有在线上下文: 不打接口、不互动、不上报
        _isLive = true;
        _liveRoomId = roomId;
        SetBangumiPlaylist(null);  // 直播间没有"番剧选集"这回事
        // 直播不属于任何「播放全部」会话: 一并作废并收起播放顺序面板(2026-12-06)。
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        ResetForNewMedia();
        if (!string.IsNullOrEmpty(roomTitle)) VideoTitleText.Text = roomTitle;
        // 上/下一个视频(2026-11-25): 直播间和点播视频一样算"一条"。
        // ★ 房名拿不到时用"直播间 {roomId}"兜底 —— 箭头 ToolTip 不能是一片空白。
        NoteHistoryOpened(PlayerHistoryEntry.ForLive(roomId,
            string.IsNullOrWhiteSpace(roomTitle) ? $"直播间 {roomId}" : roomTitle));
        _ = LoadLiveAsync(roomId);
    }

    /// <summary>连接直播间: 取直播流地址 → 起播</summary>
    private async Task LoadLiveAsync(long roomId)
    {
        ShowLoading("正在连接直播间…");
        FailOverlay.Visibility = Visibility.Collapsed;

        // ★ issue #146: 这是一次新的直播连接会话 —— 作废还挂在 await 里的旧重连任务,
        //   并把断流重连预算清零(用户重试/换房间不该继承上一轮的次数)。
        _liveConnectionGen++;
        _liveReconnectAttempts = 0;
        _liveReconnectInFlight = false;
        _livePlayingSince = 0;

        try
        {
            if (!string.IsNullOrEmpty(VideoTitleText.Text))
            {
                Title = VideoTitleText.Text + " - BiliDesk";
                TitleText.Text = VideoTitleText.Text;
            }
            ViewCountText.Text = "--";
            DanmakuCountText.Text = "--";
            PubDateText.Text = "直播中";
            UpNameText.Text = "直播间 " + roomId;
            UpDescText.Text = "B 站直播";
            DescText.Text = "这是一个直播间。弹幕实时来自直播间, 没有进度条与历史记录, 互动按钮在直播中不可用。";
            // 直播没有"相关视频"(接口只认视频稿件 bvid), 直接把整块藏掉,
            // 否则会停在上一片残留的推荐列表上 —— 那是**别的视频**的推荐。
            ClearRelatedPanel();
            // 直播也没有标签: 别让上一个视频的 tag 留在信息栏里
            ClearVideoTags();
            UpAvatarBox.Background = (Brush)FindResource("AccentSoftFillBrush");
            UpAvatarFallback.Visibility = Visibility.Visible;

            // 直播没有总时长: 进度条禁用 + 时间位写"直播中"。
            // 注意 UpdateProgressUi 里有 `Length > 0` 的判断, 直播的 Length 一直是 0,
            // 所以它本来就不会去覆盖这里显示的文案。
            ProgressSlider.IsEnabled = false;
            // 直播没有进度: 控制栏收起时的底部进度线也必须立即收掉(2026-12-19)。
            RefreshMiniProgressVisibility(animate: false);
            TimeText.Text = "直播中";
            // 直播清晰度: 档位要等取流接口返回才知道(g_qn_desc), 先清空,
            // 否则按钮/弹层里还挂着上一条点播视频的档位。
            _qualities.Clear();
            FillQualityMenu(0);
            // 取流成功后会按 g_qn_desc 填入真实档位; 这一句只是"还没拿到时"的占位。
            if (QualityText != null) QualityText.Text = "直播";
            if (CommentHint != null) CommentHint.Text = "直播没有评论区";
            UpdateButtonState();

            // ★★ 直播弹幕(2026-11-13, 2026-11-17 提到取流**之前**):
            //   WS 握手是一条很长的串行链 —— room_init → getDanmuInfo(首次还要 nav 取 WBI 密钥)
            //   → 连 wss(最多 8s 超时, 多 host 依次试) → 鉴权。原来它排在 await 取流之后,
            //   于是"取流完成 → 才开始连弹幕", 两段耗时直接相加, 用户看到的就是
            //   "进直播间要等一会才出现弹幕"。
            //   ⇒ 现在就发起, 与取流**并行**跑; 首条弹幕的上屏时间基本只剩 WS 握手本身。
            //   ★ 失败/未开播那两条分支里已有 StopLiveDanmaku, 不需要额外处理。
            ResetLiveDanmakuLayer();
            StartLiveDanmaku(roomId);
            // 主播信息面板同样并行, 晚一点回填不影响播放
            _ = LoadLiveRoomInfoAsync(roomId);

            var (ok, err, url, actualQn, qualities, urls) = await Svc.Api.GetLivePlayUrlAsync(roomId, _liveQn);
            if (_closing) return;
            if (!ok || string.IsNullOrEmpty(url))
            {
                StopLiveDanmaku();
                ShowFail(err ?? "无法获取直播流地址");
                return;
            }
            _lastPlayUrl = url;
            _lastAudioUrl = null;   // 直播是单流, 没有独立的音轨
            // 记下全部候选线路: 之后断流重连要靠它轮换 host(见 PickNextLiveUrl)。
            _liveUrlCandidates = urls;
            _liveUrlIndex = 0;

            // 直播清晰度菜单: 以接口给的 g_qn_desc 为准(直播 qn 与点播不是同一套)
            _qualities.Clear();
            _qualities.AddRange(qualities);
            if (actualQn > 0) { _currentQn = actualQn; _liveQn = actualQn; }
            FillQualityMenu(actualQn);

            if (!PlayLiveStream(url, roomId))
            {
                StopLiveDanmaku();
                ShowFail("直播流播放失败, 可能已经下播");
            }
        }
        catch (Exception ex)
        {
            ShowFail("打开直播间失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 用直播流地址起播(初次连接与"切换清晰度"共用)。
    ///
    /// ★ 直播流地址必须带 Referer / UA —— 直播 CDN 比点播校验得更严:
    ///   不带 Referer 时常见表现就是"能拿到地址但播不出来"(403/直接 EOF)。
    /// ★ 缓冲值走 BufferPolicy 统一决策(手动档取 max(用户值,1000), 自动档 2000)。
    /// </summary>
    private bool PlayLiveStream(string url, long roomId)
    {
        var liveCaching = BufferPolicy.Resolve(BufferMediaKind.Live, url, shortVideo: false,
            Svc.Settings.NetworkCachingMs, Svc.Settings.AutoBufferPolicy);
        // ★ 2026-12-05: :live-caching 单独决策 —— 原来与 network-caching 同值,
        //   直播又不进卡顿检测, 所以缓冲永远不会自适应; 现在按"断流重连次数"加深。
        var liveStreamCaching = BufferPolicy.ResolveLiveCaching(url,
            Svc.Settings.NetworkCachingMs, Svc.Settings.AutoBufferPolicy);
        var liveOptions = new List<string>
        {
            ":no-video-title-show",
            ":http-referrer=https://live.bilibili.com/" + roomId,
            ":http-user-agent=" + PlayerUserAgent,
            // 直播同样是长连接: 断了以后自己重连(同 BuildMedia 里那条说明)
            ":http-reconnect",
            // 直播是持续流: 加大缓存, 别让 LibVLC 因为"看起来卡住"就早早判定结束
            ":network-caching=" + liveCaching,
            ":live-caching=" + liveStreamCaching
        };

        var media = new Media(_libVLC, new Uri(url), liveOptions.ToArray());
        // 直播是持续流, 没有可 seek 的时间轴; 标成"可靠源"让看门狗别去重建它
        _isReliableSeekSource = true;
        return PlayMedia(media);
    }

    /// <summary>
    /// 清空并隐藏「相关视频」整块。
    ///
    /// ★ 必须在每条**没有在线上下文的**播放路径上调用(直播 / 本地文件 / 换片起点):
    ///   否则上一批推荐会一直挂在界面上, 而那批是**别的视频**的推荐 ——
    ///   点下去跳到不相干的视频, 却没有任何迹象说明它过期了。
    /// ★ 顺带把代次 +1: 让还在飞的请求回来时立刻作废, 不会把旧结果又灌进来。
    /// </summary>
    private void ClearRelatedPanel()
    {
        _relatedGen++;
        // 换片/切直播: 缓存也一起丢。不清的话 OnInfoScrollChanged 里的闸门
        // (_relatedShown >= _relatedAll.Count) 会看到上一片还有"没展示完"的条数,
        // 于是把上一片的推荐补进新片的列表 —— 那是"点下去跳到不相干视频"的老 bug。
        _relatedAll = new List<VideoItem>();
        _relatedShown = 0;
        ClearRelatedItems();
        if (RelatedPanel != null) RelatedPanel.Visibility = Visibility.Collapsed;
        if (RelatedLoadingRing != null) RelatedLoadingRing.Visibility = Visibility.Collapsed;
        // ★ 骨架也要收: 这条路径是"换片/切直播"的清场, 漏了会让上一片的骨架一直呼吸到新数据到达
        if (RelatedSkeleton != null) RelatedSkeleton.IsActive = false;
        if (RelatedHint != null) RelatedHint.Text = "";
    }

    /// <summary>
    /// 播放本地文件(离线缓存页用)。
    /// 与在线播放的区别: 不查视频信息/播放地址、不加载弹幕、不上报历史、不查点赞收藏状态 ——
    /// 本地文件没有这些上下文。所以这里直接构造一个 FromPath 的 Media 丢给播放器。
    /// </summary>
    public void PlayLocalFile(string path)
    {
        if (_closing || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try { _mp.Stop(); } catch { }
        _currentBvid = "";
        _isLocalPlayback = true;
        _isLive = false;
        SetBangumiPlaylist(null);  // 本地文件没有选集/连播
        // 本地文件同样不属于「播放全部」会话: 作废会话并收起播放顺序面板(2026-12-06)。
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        ResetForNewMedia();
        // 本地文件没有 bvid, 自然也没有相关视频
        ClearRelatedPanel();
        LoadLocalFile(path);
        // 上/下一个视频(2026-11-25): 本地文件同样算"一条"(标题与 LoadLocalFile 保持一致)。
        NoteHistoryOpened(PlayerHistoryEntry.ForLocal(path, Path.GetFileNameWithoutExtension(path)));
    }

    /// <summary>
    /// 离线缓存页的「播放」入口: 与 <see cref="PlayLocalFile"/> 相同, 但会带上下载记录里的
    /// 弹幕/字幕/分轨音轨(2026-12-13)。没有记录时等价于普通本地文件播放。
    /// </summary>
    public void PlayDownloadedFile(string path)
    {
        var entry = Svc.DownloadedVideos.TryGet(path);
        if (entry == null)
        {
            PlayLocalFile(path);
            return;
        }

        if (_closing || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try { _mp.Stop(); } catch { }
        _currentBvid = "";
        _isLocalPlayback = true;
        _isLive = false;
        SetBangumiPlaylist(null);
        ResetAutoPlaySession();
        EndPlayOrderSessionUi();
        ResetForNewMedia();
        ClearRelatedPanel();
        LoadLocalFile(path, entry);
        NoteHistoryOpened(PlayerHistoryEntry.ForLocal(path, Path.GetFileNameWithoutExtension(path)));
    }

    /// <summary>
    /// 把"本片源要请求的清晰度"快照成设置里的「默认画质」。
    ///
    /// ★ 为什么单独一个方法: 有**三**条起播路径需要它, 各写一遍必然漏一条 ——
    ///   构造函数(带 bvid 直接开)、ResetForNewMedia(复用窗口换片)、以及将来新增的入口。
    ///   实际漏过一次的原形就摆在眼前: 只放 ResetForNewMedia 时, "带 bvid 开新窗口"这条
    ///   路径拿到的是字段初值而不是用户设置。
    ///
    /// ★ 为什么不沿用上一个视频手动切到的档位: 那个选项叫**默认**画质 —— 手动切清晰度只对
    ///   当前这一条有效, 下一条仍然从用户选定的默认档起播(B 站客户端同款语义)。
    ///
    /// ★ 为什么走 <see cref="QualityPreference.RequestQn"/> 而不是直接赋值:
    ///   设置页把「自动(最高可用)」存成哨兵值 0, 而发给接口的必须是"最高可用档"(120/4K,
    ///   见 QualityPreference.HighestQn —— 封顶在能正常渲染的档, 不含杜比视界/HDR/8K)。
    ///   同时 RequestQn 内部会 Normalize —— 配置被手改坏 / 存着已下线的档位时,
    ///   不会把一个谁也不认识的 qn 发进取流请求。
    /// </summary>
    private void ApplyPreferredQuality()
    {
        _currentQn = QualityPreference.RequestQn(Svc.Settings.PreferredQualityQn);
        // ★ 顺手把控件栏那个清晰度按钮的文案摆成"**本次要请求的**档位"(2026-10-04)。
        //
        // 为什么必须在这里写一次: XAML 里 `QualityText` 的初值是写死的 "1080P"。
        // 用户把默认画质设成 720P / 4K 之后, 从"点开视频"到"取流成功调用 FillQualityMenu"
        // 之间——以及**取流直接失败**那条路(ShowFail 后 return, 根本不会调 FillQualityMenu)
        // ——按钮上都会挂着一个 "1080P", 而那既不是用户选的档、也不是正在播的档。
        // 之前写死 qn=80 时它与请求一致所以看不出来, 有了这个设置项就变成实打实的错报。
        // 本地文件/直播那两条路随后会各自用 "本地"/"直播" 覆盖掉它, 不受这里影响。
        if (QualityText != null)
            QualityText.Text = QualityPreference.ShortLabelOf(Svc.Settings.PreferredQualityQn);
    }

    /// <summary>
    /// 换片源前把"上一条视频的痕迹"清干净。
    /// 尤其是 _commentsLoaded / CommentList.ItemsSource —— 原来没清, 于是同一个播放器窗口
    /// 换视频之后评论 tab 里一直挂着上一条视频的评论(而且不会再重新加载)。
    /// </summary>
    private void ResetForNewMedia()
    {
        // 「N 人正在看」属于"这一条视频": 换片/进直播/开本地文件一律先停表并隐藏,
        // 否则旧数字会挂在新片上, 或在直播/本地文件上残留一个无意义的人数。
        StopOnlineViewers();

        // 历史换片已在调用前写好新 bvid 并 BeginInfoScrollRestore，快照要保留；
        // 其它换片入口(推荐卡/连播/合集/直播/本地)则必须作废旧快照并撤掉占位。
        if (_infoScrollRestore is { } restore && restore.Bvid != _currentBvid)
            CancelInfoScrollRestore();

        // ★★★ 换到另一条片源时把信息栏滚回顶部(2026-12-13 用户报"换新视频后右侧又滑到上一条的位置"):
        //   ScrollViewer 的**目标偏移**不会因为内容变矮而丢掉 —— 内容塌缩时它只把显示位置夹回去,
        //   等新视频的相关视频长出来, 它又把旧偏移(夹到新的可滚动高度)恢复出来,
        //   看上去就是"新播放器自己往下滑到原先的位置"(离线探针 500 → Reset 后 0 → 新内容后 91.2 复现)。
        //   所以要在清内容之前显式把目标写成 0。
        //   历史前进/后退例外: 那时 BeginInfoScrollRestore 已经存了快照, 恢复逻辑自己会滚回原位。
        if (_infoScrollRestore == null) InfoScroll?.ScrollToTop();

        // ★ 自动连播: 换片就收掉倒计时。本条换片可能是连播自己发起的(已经停表, 幂等),
        //   更可能是用户手动换的 —— 后者若还留着倒计时, 它会在新片播到一半时突然换走。
        //   注意: 会话状态(队列/起点)**这里不清**, 由 EnsureAutoPlaySession 显式决定。
        CancelAutoPlayCountdown();

        // ★ 2026-11-19(issue #88): 换片立刻让旧 input 的事件作废。
        //   旧 input 的 EndReached/TimeChanged 可能在派发队列里排在新片加载之后才执行 ——
        //   不换代次的话, 它会用"上一条视频播完了"把刚起来的新片盖成「已播完」。
        _mediaEpoch++;
        // 换片源(含进直播/开本地文件)立刻作废还挂在 await 里的旧头像回填 ——
        // 否则上一条视频的头像会在新片/本地文件的兜底人形图标上盖回来。
        _upAvatarGen++;
        // 粉丝/获赞统计同理: 不作废的话, 上一位 UP 的数字会写在直播/本地文件那一行上。
        _upStatsGen++;

        _indexInLib = 0;
        // 换片: 软解恢复的"稳定播放时长"重新计(见 NoteStablePlayback)。
        _vodStableMs = 0;
        _vodStableLastTick = 0;
        // 换片: 音频链路诊断重新记一次(每个片源一条, 见 LogAudioStateOnce)
        _audioStateLogged = false;
        // 「听视频」的音轨地址属于上一条视频 —— 不清的话换成新片时会拿旧音轨去播。
        // ★ _isListenMode 本身**不清**(登记在 PersistentFields): 用户切到纯音频连听几集是常态;
        //   新片的音轨地址在 LoadVideoAsync 里重新快照(见 ApplyListenAudioUrl)。
        _listenAudioUrl = null;
        _listenResumeMs = 0;
        _listenWaveTick = 0;
        _listenSeeking = false;
        _listenProgressStartValue = 0;
        _listenProgressUpdating = false;
        _listenLyricLastText = "";
        if (ListenProgressSlider != null && ListenProgressSlider.IsMouseCaptured)
            ListenProgressSlider.ReleaseMouseCapture();
        _coverUrl = "";
        _loadedListenCoverUrl = "";
        LoadListenCover("");
        // ★ 每个片源开始时都把"要请求的清晰度"快照成设置里的「默认画质」(2026-10-04)。
        //   放在这里而不是只放构造函数里, 是为了让"设置页改完 → 点开下一个视频"立刻生效,
        //   不必重启。
        ApplyPreferredQuality();
        // 清晰度菜单属于"这一片": 换片先清空, 否则加载期间(或取流失败)点开菜单
        // 看到的还是上一条视频的档位。按钮文案已由上面 ApplyPreferredQuality 用
        // ShortLabelOf 写好, 这里不能改调 FillQualityMenu(0) —— 它用的是完整
        // LabelOf("自动 (最高可用)"), 会把控制栏那个小按钮撑宽。
        _qualities.Clear();
        QualityList?.Items.Clear();
        _danmaku.Clear();
        _danmakuRaw.Clear();
        // 本机发出去的弹幕属于"上一条视频": 不清的话, 新片的同一时间点会冒出上一片的"我"弹幕
        // (它们还会在重新加载弹幕时被 MergeMyDanmaku 并回来)(2026-12-12)。
        _myDanmaku.Clear();
        CloseDanmakuSendPanel();
        DanmakuDraft?.Clear();
        // 相关视频同属"上一条视频"的界面内容: 换片瞬间就必须清掉, 不能等新片的
        // 异步请求回来 —— 那中间几百毫秒里, 界面上挂着的还是**上一条**的推荐,
        // 用户一点就跳到一个跟当前标题完全对不上的视频。
        ClearRelatedPanel();
        // SponsorBlock: 上一片的片段数据与"已处理"记录全部作废。
        // 掐掉那个查询同样重要 —— 否则上一个视频的响应回来了会写进新视频的状态。
        CancelSponsorFetch();
        _sponsorRaw = Array.Empty<SponsorSegment>();
        _sponsorActive = Array.Empty<SponsorSegment>();
        _sponsorHandled.Clear();
        _lastSkipSeg = null;
        HideSkipNotice();
        // 进度条上的旧色块也要立刻清掉: 本地文件/直播这两条路根本不会去取片段,
        // 不主动刷新的话上一条视频的色块会一直挂在进度条上。
        RenderSponsorMarks();
        // 合集订阅按钮属于"这一片"的合集: 换片必须收起, 等新片确认有合集再查(2026-12-13)。
        ResetSeasonSubscribeForNewMedia();
        _totalMs = 0;
        // 新的直播/视频都从服务端默认清晰度开始; 同一直播的重连/重播不经过这里, 会沿用上次选的档。
        _liveQn = 0;
        _currentCid = 0;
        _aid = 0;
        // 收藏夹列表是按 aid 查的: 换片后上一条的缓存必须作废。
        InvalidateFavFolderCache();
        // 换片源: 上一片的合流任务立刻作废(否则会白下几十兆, 也可能把结果写进新片的键)
        CancelRemuxPrefetch();
        _ownerMid = 0;
        _commentsLoaded = false;
        // 消息页的"定位评论"目标属于上一片: 换片默认清掉。
        // ★ PlayVideoAndFocusComment 会在本方法**之后**重新写入, 不会被这里误清。
        _pendingFocusRpid = 0;
        _pendingFocusRootRpid = 0;
        // 链接里 ?p=N 指定的分P 同属"这一片": PlayVideoCore 会在本方法之后重新写入。
        _pendingPage = 0;
        // 评论翻页状态属于"上一条视频": 游标必须清, 否则新片会拿旧游标去要第二页,
        // 拿回来的是别人家评论。失败标记/防重入闸也一起复位。
        // ★ 代次 +1: 上一条视频在途的首屏/翻页请求回来时必须被丢弃。
        _commentListVersion++;
        _commentNext = 0;
        _commentHasMore = false;
        _commentLoadingMore = false;
        _commentLoadMoreFailed = false;
        ResetCommentCardParts();
        // 工具列的"滚动自动收起"状态(issue #89)同属"这一片"的评论区: 换片先把它放回来。
        // ★ 这里必须**先**复位字段再交给 SetCommentFabBarHidden: 该方法在 CommentFabBar
        //   还没就绪(构造期/尚未应用模板)时会直接返回, 字段若留在 true, 新片的评论区
        //   会一进去就是隐藏态, 而且要等到第一次反向滚动才恢复。
        _commentFabBarHidden = false;
        SetCommentFabBarHidden(false, animate: false);
        _commentItems.Clear();
        _commentContentWindowTimer?.Stop();
        _commentContentWindowTimer = null;
        // 下载状态属于"上一条视频"(见 UpdateActionCounts 里那个绿色终态)
        _cacheDownloaded = false;
        // 评论总数属于"上一条视频" —— 不清的话换了片子那句"共 N 条评论"还挂着旧数字,
        // 而排序入口的可见性正是跟着它走的。排序**方式**(_commentSort)不清: 那是用户习惯。
        _commentTotal = 0;
        // tab 上那个评论数小标签同理: 本地文件/直播根本不会再有新数字, 上一条的必须摘掉
        UpdateCommentCountBadge(0);
        // 本次实际排序回到用户偏好(_commentSort); 新视频重新试热门, 热门空再回退成时间
        _effectiveCommentSort = _commentSort;
        _commentReturnRpid = 0;
        _videoBackdropGuardTicks = 0;
        // 音频自愈的"上次检查时刻"(_audioHealCheckAt)不清: 它是宽限期计时基准,
        // 跨片保持最多把新片的第一次检查推迟 1.5s; 清零反而会在 aout 未就绪时立刻误检。
        // 遮罩安全网的"上次位置"同理要归零: 留着上一片的进度会让新片的第一次 TimeChanged
        // 被当成"在推进", 把刚弹出的加载遮罩误收掉。
        _lastLoadingRevealMs = -1;
        UpdateCommentSortUi(visible: false);
        UpdateCommentMoreUi();
        // 换片时把评论详情也收掉(tab 文案与返回链接一并还原),
        // 否则新片子一进来右侧就挂着上一条视频的评论详情页
        if (CommentDetailPanel != null) CloseCommentDetail();
        // 弹出式评论卡片同样属于"上一条视频": 换片先把这张卡藏起来(不销毁, 下次秒开)
        HideCommentCardForReuse();
        if (CommentList != null) CommentList.ItemsSource = null;
        if (CommentHint != null) CommentHint.Text = "加载评论中…";
        // 上一条视频没写完的评论草稿不能带到下一条去(用户点开新视频发现输入框里
        // 还留着给上一个视频写了一半的话, 会以为是自己点错了)
        CommentDraft?.Clear();
        // 表情墙也是"上一条视频"的状态: 换片后还挂着表情面板会让人以为输入框里已经有内容
        CommentEmoteWall?.Close();
        _postingComment = false;
        // 直播弹幕草稿与发送闸同属"上一条片源"(2026-11-28): 换片/换直播间不能把
        // 上一间没发出去的话带过去, 也不能让新房间继承一个永远不释放的"发送中"状态。
        _sendingLiveDanmaku = false;
        LiveDanmakuDraft?.Clear();
        // 点播弹幕发送闸同理(2026-12-12)
        _sendingVideoDanmaku = false;
        // 进度上报的节流状态也要重置, 让新视频的第一条云端历史能立刻落地
        Svc.HistorySync.Reset();
        // 直播弹幕连接属于"上一条片源": 换片/换直播间必须立即停。
        // ★ 渲染层虽然会按 _isLive 判断, 但不主动断开就会白占一条 WS 连接,
        //   切走之后还在持续收别人的弹幕。
        StopLiveDanmaku();
        // 字幕同属"上一条视频": 轨道/时间轴/开关态/延迟全部清掉, 在飞的请求立刻掐。
        // (自动显示偏好是跨片的设置值, 不在这里动 —— 新片加载后按它重新起显。)
        ResetSubtitleForNewMedia();
        // 章节同理(2026-11-21): 列表/刻度/胶囊/弹层全部清掉。★ 必须在这里清而不是等
        // 新片的响应: 从换片到 player/v2 回来有几百毫秒, 那期间挂在控制栏上的还是上一条
        // 视频的章名, 点开也是上一个视频的章节列表。
        ResetChaptersForNewMedia();
        // 清掉屏幕上残留的弹幕(防泄漏)并重置泳道占用
        DanmakuCanvas.Children.Clear();
        ResetLanes();
        TimeText.Text = "00:00 / 00:00";
        ProgressSlider.Value = 0;
        // 新片子当然还没播完: 清掉结尾状态与"重播"遮罩, 否则切下一条视频时会挂着上一段的遮罩
        _ended = false;
        _eofBlackActive = false;
        // "播完后的跳转"那个闸同样要清: 它描述的是**上一条**视频末尾那次操作。
        _seekAfterEndedGuard = false;
        if (VideoAreaRoot != null) VideoAreaRoot.Background = VideoAreaBackBrush;
        _seekGraceUntil = 0;
        // 清掉跳转看门狗与"提前结束自救"的上一片痕迹
        _pendingSeekMs = -1;
        _seekObservedMs = -1;
        _seekFromMs = -1;
        _seekElsewhereSeenMs = -1;
        _seekBounceSeenMs = -1;
        _seekBounceAt = -1;
        _seekIssuedAt = -1;
        _lastSeekTargetMs = -1;
        // 2026-12-15(issue #171): 连发 seek 的合并队列 / 频繁跳转预算 / 长暂停恢复态一律属于"这一片"。
        _queuedSeekMs = -1;
        _queuedSeekQuietUntil = 0;
        _seekStormPolicy.Reset();
        _pausedAtTick = 0;
        _longPauseResumeInFlight = false;
        // ★★★ 2026-11-19(issue #93): 这条字段登记在 PerMediaStateFields 里, 但以前**从来没清过**。
        //   上一条视频残留的续播目标会被新片的 Playing 事件消费 —— 轻则跳错位置("播放记录对不上"),
        //   重则目标超过新视频长度, seek 直接落到流尾触发假 EOF("一打开就提示已播完")。
        _resumeAfterSwitchMs = 0;
        _resumeByStartTime = false;
        _resumeIsSeekTarget = false;
        _eofSeekRebuildTried = false;
        _eofFallbackToStartTried = false;
        _progressDragStartValue = 0;
        // 拖动气泡也要收: 换片时若正好在拖进度条, 气泡会带着上一条视频的时间留在屏幕上。
        _progressDragMoved = false;
        HideProgressDragHint();
        // 进度条画面预览属于"这一片"(2026-11-29): 快照信息/帧坐标/在途令牌全部清掉,
        // 并把图框收起来 —— 否则换片瞬间气泡上还挂着上一条视频的缩略图。
        _thumbPreview.Reset();
        SetThumbFrameVisible(false);
        if (ProgressHintImage != null) ProgressHintImage.Source = null;
        HideVolumePctHint();
        // ★ 换片时若正按着进度条: 除了清标志, 还必须**放掉鼠标捕获并复位 _isSeeking**
        //   (2026-11-20 拖动改由代码接管后新增)。否则捕获会一直留在进度条上, 新片的
        //   每一次点击都被重定向过去; 而 _isSeeking 为真会让进度条永不回写、控制栏永不隐藏。
        //   ★ 顺序: 先复位 _isSeeking 再 ReleaseMouseCapture —— 释放会触发
        //     LostMouseCapture → FinishProgressScrub, 那时它看到"已经不在拖动"就直接返回,
        //     不会拿着新片的 _mp 发一条莫名其妙的 seek。
        _isSeeking = false;
        if (ProgressSlider != null && ProgressSlider.IsMouseCaptured)
            ProgressSlider.ReleaseMouseCapture();
        // ★ 长按快进也要收: 若停在长按态换片, MediaPlayer 上的速率会**跟着留到新片子**
        //   (速率是 MediaPlayer 的属性, 不随 Media 重置 —— 实测)。所以这里必须先恢复。
        //   顺带把 _longPressFired 清掉 —— 否则新片的第一次 Up 会走进"结束快进"分支。
        //   ★ 2026-11-21: 走 CancelFastForward 一并收掉倍速浮层 —— 换片时若正按着,
        //     浮层的「已恢复」收场不会来, 只 StopFastForward 会把它留在新片上。
        CancelFastForward();
        _longPressFired = false;
        // ★★★ 2026-11-21: 换片时这一次"按住手势"整体作废 —— 松手事件属于**上一条视频**,
        //   落到新片上就是误操作:
        //     · → 还按着: 松手会走 KeyUp 的"短按"分支, 在新片里莫名前进 5 秒(用户复现);
        //     · 鼠标还按着: Up 会被当成配对成功的单击, 把新片切换成暂停/播放。
        //   两个标记都设成"丢弃配对的松手"; 下一次按下(KeyDown / MouseDown)会自动复位。
        _videoGestureActive = false;
        _suppressSingleClick = false;
        // 键盘长按快进的倍速与计时器同属"这一次手势": 换片必须停掉并复位
        _forwardKeyTimer?.Stop();
        _forwardKeyFast = false;
        _forwardKeyArmed = false;
        // 长按点赞三连的"抑制窗口"与在途闸属于上一片: 不清的话换片后 1.5 秒内的第一次
        // 点赞会被 OnLikeClick 当成"长按三连松手那次 Click"吞掉(见 OnLikeClick)。
        _tripleComboAt = 0;
        _tripleComboBusy = false;
        // "长按取消"的时间戳同理: 留着会让新片 1 秒内的第一次点赞被当成取消后的余波吞掉。
        _likePressCancelAt = 0;
        // 进度条立即归零(不走淡出): 新片子的第一次长按必须从 0 开始画(含确认阶段复位)。
        ResetLikePressProgress();
        // 激活点击补偿同理: 轮询计时器与按压起点都属于"这一次点击", 换片一律收掉。
        StopActivationClickCompensation();
        _activationClickStartTick = 0;
        // 复位"该恢复到几倍速"的记录: 它只描述**本片**那次长按, 不该带到下一片
        // (下一片起播速率由 _mp.Rate 自己决定, 这里只是清掉上一个手势的账)。
        _rateBeforeFastForward = 1.0f;
        RestoreVolumeAfterSeek();   // 上一片若停在 seek 静音中, 别把静音带进新片
        // 心跳间隔也要还原: 上一片可能停在了"跳转等待期"的 100ms 上没来得及还原
        if (_progressTimer != null) _progressTimer.Interval = ProgressTickIdle;
        _lastKnownMs = 0;
        _eofResumeCount = 0;
        _lastEofResumeMs = 0;
        // 卡顿检测状态同样要清: 换片后上一片"时间停在哪"的参照已经没意义, 留着会立刻误判成卡顿
        _stallLastMs = -1;
        _stallTicks = 0;
        // 卡顿自愈的预算与地址保鲜信息同属"这一片": 重建次数、签名到期时间、候选线路全部重来。
        // ★ _stallRecoveryInFlight 也要清: 上一片的自愈任务可能还挂在 await 上, 它自己会用
        //   _loadGen 作废旧结果; 但闸门留着会让新片的第一次卡顿永远等不到重建。
        _stallPolicy.Reset();
        _stallRecoveryInFlight = false;
        // 重建闸门(2026-12-16, issue #185)同理: 上一片可能正卡在 async 重建里,
        // 闸门留着会让新片的第一次重建被静默丢弃(表现为"换片后拖进度条没反应")。
        _rebuildInFlight = false;
        // 画面输出冻结自愈同样属于"这一片": 换片后重新观察新片的 DisplayedPictures,
        // 上一片的恢复预算/在途闸/放弃提示都不能带过来。
        _voutPolicy.Reset();
        _voutRecoveryInFlight = false;
        _lastVoutSampleAt = -1;
        _voutGiveUpToasted = false;
        _voutStatsUnavailableLogged = false;
        // 音频卡顿/掉线自愈(2026-11-29): 采样时刻、在途闸、放弃提示、统计不可用标记都属于"这一片"。
        _audioPolicy.Reset();
        _audioRecoveryInFlight = false;
        _lastAudioSampleAt = -1;
        _audioGiveUpToasted = false;
        _audioStatsUnavailableLogged = false;
        // 音频掉线兜底(2026-12-05, issue #150): 状态机/放弃提示/seek 静音计时同属"这一片"。
        _audioOutagePolicy.Reset();
        _audioOutageGiveUpToasted = false;
        _seekMuteStuckSince = -1;
        // 播放期内存回收节流(86b6c46 漏登记字段): 换片重新计, 否则新片要等上一片的冷却。
        _lastPlaybackTrimCheck = 0;
        _backups.Clear();
        _playUrlDeadline = 0;
        _playUrlFetchedAt = 0;
        _urlRefreshAttemptAt = 0;
        _urlRefreshInFlight = false;
        _playUrlRefreshedAt = 0;
        _errorRecoveryTried = false;
        // 直播断流自动重连(issue #146): 预算/在途闸/会话代次都属于"这一片",
        // 换片必须复位 —— 否则上一间直播的重连任务会拿旧房间号去重连。
        ResetLiveReconnectState();
        // 进度显示的两个基线一并清: 不清的话"尾部只进不退"钳制会把新片钉在上一片的旧进度上
        _anchorMs = -1;
        _displayedMs = -1;
        // 播完页同属"上一条视频"的界面内容: 换片瞬间收起(并放开背景位图引用)。
        // ★ 走统一入口 HideEndPage, 不再裸赋值 EndOverlay.Visibility —— 那会漏掉
        //   背景图引用、倒计时胶囊与 _endPageVisible 三个状态。
        // ★ restoreControls 保持默认 true: ShowEndPage 收掉了控制栏, 换片后必须还回来,
        //   否则新片起播时控件栏一直是隐形的(要等鼠标动一下才出现)。
        HideEndPage();
        // 动作栏的实测宽度随 HideEndPage 一起作废(2026-12-10): 留着上一片的宽度,
        // 新片首次布局前 ApplyEndHeaderResponsive 会按旧宽度决定消息是否收起。
        _endInteractionActionsWidth = 0;
        // 进度条默认可用; 直播那条路会再把它置灰
        if (ProgressSlider != null) ProgressSlider.IsEnabled = true;
        // 底部进度线的"目标显隐"与图层的瞬时状态属于上一条视频(2026-12-19):
        // 先归零并收掉, 再按当前控制栏状态重算(若换片时控制栏恰好收着, 底部进度会在新片里接着出现)。
        ResetMiniProgressForNewMedia();
        RefreshMiniProgressVisibility(animate: false);
        // 弹幕按钮的可用性取决于 _isLive / _isLocalPlayback, 调用方都已在这之前设好这两个标志
        UpdateDanmakuButton();
        // 直播看聊天列表, 点播看信息面板 —— 切换点就是换片源(调用方已设好 _isLive)
        UpdateLiveLayout();
        // 发弹幕入口跟着片源类型走(直播/本地文件隐藏)(2026-12-12)
        UpdateDanmakuSendComposer();
        if (_isLive || _isLocalPlayback)
        {
            _infoTabBvid = "";
            if (TabIntro != null) TabIntro.IsChecked = true;
        }
        // 「听视频」的可用性同样取决于那两个标志(直播/本地文件没有独立音轨)。
        // ★ 必须在 _isListenMode 已经确定之后调: 它内部会在"不支持聆听"时顺手退出聆听态,
        //   否则聆听遮罩会盖在一个根本没有音轨的本地文件上。
        UpdateListenButtonState();
        // 「稍后再看」的点亮态属于"上一条视频", 一起清掉。放这里而不是 UpdateUiFromDetail:
        // 直播 / 本地离线缓存那两条路不走详情流程, 不清的话会挂着上一条视频的强调色。
        SetInWatchLater(false);
        // 合集: 换片就要把"上一个合集的列表"整个丢掉, 否则普通视频那一瞬间会挂着旧合集的条目
        // (点开面板那一帧还看得见)。★ 面板的**展开态**(_seasonOpen)不在这里清 —— 它登记在
        // PersistentFields 里: 用户连着看几集是常态, 每换一集都把面板收起来很烦。
        _currentSeasonEpisode = null;
        _season = null;
        _hasSeason = false;
        // ★ 这里**不**清 _switchingSeasonEpisode: 它的复位点是 SwitchToSeasonEpisodeAsync 的
        //   finally(与 _switchingQuality 同款)。本方法正是被那次换片调用的 —— 在这里清掉它,
        //   整个 await LoadVideoAsync() 期间闸门就是开的, 连点两集照样能叠起来跑。
        ClearSeasonUi(collapsePanel: false);
        // 换片时**不关**面板(collapsePanel: false): 用户开着面板点下一集是常态, 关掉会在
        // 整个加载过程里闪一下。列表内容已清空, 这里就地显示"加载中", 等 ApplySeason 灌数据。
        // 真到了没有合集的新片, ApplySeason 会把面板整个收起来。
        if (_seasonOpen)
        {
            if (SeasonHint != null) SeasonHint.Text = "正在获取合集…";
            if (SeasonLoadingRing != null) SeasonLoadingRing.Visibility = Visibility.Visible;
            // 骨架(2026-12-13): 上面刚 ClearSeasonUi 过, 列表必为空, 直接铺。
            if (SeasonSkeleton != null) SeasonSkeleton.IsActive = true;
        }
        UpdateSeasonButtonState();

        // 分P: 与合集同款处理 —— 换片先把上一片的分P 列表整个丢掉, 入口按钮也收起来,
        // 等新详情到了由 ApplyPages 重新决定要不要露出来。
        // 弹层强制关掉: 分P 弹层是 Popup(独立 HWND), 不关的话它会**浮在下一条视频上面**,
        // 里面还是上一条的分P 列表 —— 而合集面板是窗口内的 Grid, 收起就跟着一起没了。
        _pages = new List<VideoPage>();
        _hasPages = false;
        ClosePagesPopup();
    }

    /// <summary>
    /// 把合集列表的内容清干净(入口按钮、标题、副标题、提示、加载圈、选中项、**条目本身**)。
    ///
    /// 单独抽出来是因为它有多个调用点 —— 换片时、详情加载完发现没有合集时。
    /// 两处各写一遍必然漏(尤其"底部加载圈没停"这种, 表现是加载完了圈还在转)。
    /// </summary>
    /// <param name="collapsePanel">
    /// 是否**顺便把面板收起来**。换片时必须传 false: 用户开着面板点下一集是常态,
    /// 换片期间把面板收掉会在整个加载过程里闪一下, 体验上像是"点一下面板没了"。
    /// 只有在"确定这个视频没有合集"时才收面板。
    /// </param>
    private void ClearSeasonUi(bool collapsePanel)
    {
        if (collapsePanel && SeasonPanel != null) SeasonPanel.Visibility = Visibility.Collapsed;
        if (SeasonTitleText != null) SeasonTitleText.Text = "";
        if (SeasonMetaText != null) SeasonMetaText.Text = "";
        if (SeasonHint != null) SeasonHint.Text = "";
        if (SeasonLoadingRing != null) SeasonLoadingRing.Visibility = Visibility.Collapsed;
        if (SeasonSkeleton != null) SeasonSkeleton.IsActive = false;
        // ★★ 必须把 ItemsSource 也清掉, 不能只清 SelectedIndex(2026-10-02 探针实测出来的):
        //   换片时不关面板(见上面 collapsePanel 的说明), 于是从"点了下一集"到
        //   LoadVideoAsync 真正灌回新数据之间有几秒的窗口期 —— 那段时间面板是**开着**的。
        //   只清选中项的话, 列表里挂着的是**上一个合集**的条目, 而底部还写着"正在获取合集…",
        //   自相矛盾。更糟的是此时点一条旧条目会走到 OnSeasonEpisodeSelected:
        //   它的判据是 ep.Bvid != _currentBvid, 而 _currentBvid 已经是新视频了 ⇒ 恒真
        //   ⇒ 会拿旧合集的条目去换片, 播出一个跟用户点的东西无关的视频。
        //   (ApplySeason 保证重新灌数据, 所以这里清成 null 是安全的。)
        if (SeasonList != null)
        {
            SeasonList.ItemsSource = null;
            SeasonList.SelectedIndex = -1;
        }
    }

    // ------------------------------------------------------------ 换片重置的自检

    /// <summary>
    /// 「每片状态」字段清单 = <see cref="ResetForNewMedia"/> 必须清掉的那些。
    ///
    /// 为什么需要这份清单 + 自检: 换片重置那 60 多行是**手工维护**的, 而播放器是"换片就清"
    /// 的结构 —— 漏清一个字段不报错、不告警, 只会让新片悄悄继承上一片的残留(三连状态、
    /// 清晰度、seek 看门狗的锚点……), 表现为"换个视频还带着上一个的状态", 极难定位。
    ///
    /// 与 <see cref="StopAllTimers"/> 的区别: 定时器可以**自动**停(全停即可), 但重置**不能自动** ——
    /// 每个字段该清成什么值不一样, 有的还要连带清集合/退订/刷 UI, 反射猜不出来。
    /// 所以这里退一步: 清单仍然手写, 但用自检保证"新增字段时不会忘了登记"。
    /// </summary>
    private static readonly string[] PerMediaStateFields =
    {
        // 三连 / 关注 / 稍后再看等"上一条视频"的态
        nameof(_isLiked), nameof(_isFollowed), nameof(_isFavorited), nameof(_favBusy),
        nameof(_favFoldersAid), nameof(_isInWatchLater), nameof(_watchLaterBusy), nameof(_isCoined),
        nameof(_likeCount), nameof(_coinCount), nameof(_favCount), nameof(_cacheDownloaded),
        // 播放源标识
        nameof(_isLocalPlayback), nameof(_isLive), nameof(_liveRoomId), nameof(_liveQn), nameof(_currentCid),
        nameof(_aid), nameof(_ownerMid), nameof(_ownerName), nameof(_ownerFace),
        nameof(_videoTitle), nameof(_currentQn), nameof(_currentBvid),
        // 链接 ?p=N 指定的分P 序号(2026-12-13): 属于"这一片", 换片必须清 ——
        // 留着会把下一条视频莫名播到第 N 个 P。
        nameof(_pendingPage),
        nameof(_coverUrl),           // 封面属于"这一片"(聆听态的画面锚点)
        // 「听视频」的音轨地址与恢复进度: 换片后要重新取, 留着上一条的会播错东西
        nameof(_listenAudioUrl), nameof(_listenResumeMs), nameof(_listenWaveTick),
        nameof(_listenSeeking), nameof(_listenProgressStartValue), nameof(_listenProgressUpdating), nameof(_listenLyricLastText),
        nameof(_listenCoverGen), nameof(_loadedListenCoverUrl),
        nameof(_lastPlayUrl), nameof(_lastAudioUrl),   // 出错诊断日志要打"当时正在播的地址"
        // 字幕(2026-11-15): 轨道/时间轴/开关态/延迟/加载标志全部属于"这一片" ——
        //   换片后必须重取, 留着上一条的时间轴会把 A 视频的字幕打在 B 视频画面上。
        //   ★ _subtitleLan 与 _subtitleDelayMs 也在清单里: 前者的持久偏好存在
        //     SettingsStore.SubtitleLan(跨片), 这里这个实例值换片时由
        //     SelectSubtitleTrackAsync 重新落定; 延迟几乎总是"这一片"的特性(不持久化)。
        nameof(_subtitleOn), nameof(_subtitleLoadingTracks), nameof(_subtitleLoadingCues),
        nameof(_subtitleNeedsLogin), nameof(_fillingSubtitleMenu), nameof(_subtitleError),
        nameof(_subtitleLan), nameof(_subtitleDelayMs), nameof(_subtitleLastText),
        nameof(_subtitleFontSliderSyncing),
        // 进度 / 时长 / EOF 自救
        nameof(_totalMs), nameof(_lastKnownMs), nameof(_eofResumeCount), nameof(_lastEofResumeMs),
        nameof(_resumeAfterSwitchMs), nameof(_ended), nameof(_eofBlackActive), nameof(_anchorMs), nameof(_anchorWall),
        nameof(_displayedMs),
        // 播完页(2026-12-05): 它的可见性属于"这一片" —— 换片必须收起(由 HideEndPage 统一做)。
        //   登记在每片清单里, 否则 DEBUG 自检会点名"未登记字段"。
        nameof(_endPageVisible),
        // 动作栏的实测宽度(2026-12-10): 它是"这一片"的布局缓存, 换片由 ResetForNewMedia 归零,
        //   否则新片在首次 ApplyEndHeaderResponsive 之前会拿上一片的宽度做可见性判断。
        nameof(_endInteractionActionsWidth),
        // "播完后的跳转"那两个闸(见 SeekTo 里 _ended 的分支): 描述的是本片末尾那次操作
        nameof(_seekAfterEndedGuard),
        // 跳转看门狗
        nameof(_pendingSeekMs), nameof(_seekDeadline), nameof(_seekRetries),
        nameof(_seekObservedMs), nameof(_seekElsewhereSeenMs), nameof(_seekFromMs),
        nameof(_seekGraceUntil), nameof(_seekMuteSavedVolume), nameof(_isSeeking),
        nameof(_seekRebuildTried), nameof(_seekBounceSeenMs), nameof(_seekBounceAt),
        nameof(_seekIssuedAt), nameof(_lastSeekTargetMs), nameof(_resumeByStartTime),
        nameof(_eofSeekRebuildTried), nameof(_progressDragStartValue),
        // 连发 seek 的合并队列与频繁跳转预算(2026-12-15, issue #171)
        nameof(_queuedSeekMs), nameof(_queuedSeekQuietUntil),
        // 长暂停后的恢复重建(2026-12-15, issue #171)
        nameof(_pausedAtTick), nameof(_longPauseResumeInFlight),
        // ":start-time 定位没生效"的补救预算(2026-11-20): 属于"这一次重建"的态,
        // 换片必须复位, 否则下一条视频会少给一次兜底机会。
        nameof(_startTimeRebuildRetried), nameof(_rebuiltViaStartTime),
        nameof(_eofFallbackToStartTried),
        nameof(_resumeIsSeekTarget),
        nameof(_progressDragMoved),
        nameof(_audioHealCheckAt),
        nameof(_volumeRestoreDeadline), nameof(_volumeRestoreTries),
        nameof(_lastLoadingRevealMs),
        // 卡顿检测
        nameof(_stallLastMs), nameof(_stallTicks),
        // 卡顿自愈与播放地址保鲜(2026-11-14, issue #81): 都属于"这一片" ——
        // 换片后重建预算、地址到期时间、在途闸全部要重来。
        nameof(_stallRecoveryInFlight),
        // 重建闸门(2026-12-16, issue #185): 重建改成 async 后的"只放一条进来"标记,
        // 与 _stallRecoveryInFlight 同属"这一片"的在途闸 —— 换片必须复位。
        nameof(_rebuildInFlight),
        // 画面输出冻结自愈(2026-11-22, issue #119): 采样时刻/在途闸/放弃提示都属于"这一片"。
        nameof(_lastVoutSampleAt), nameof(_voutRecoveryInFlight),
        nameof(_voutGiveUpToasted), nameof(_voutStatsUnavailableLogged),
        // 音频卡顿/掉线自愈(2026-11-29): 采样时刻/在途闸/放弃提示/统计不可用标记都属于"这一片"。
        nameof(_lastAudioSampleAt), nameof(_audioRecoveryInFlight),
        nameof(_audioGiveUpToasted), nameof(_audioStatsUnavailableLogged),
        // 音频掉线兜底(2026-12-05, issue #150): 放弃提示与 seek 静音计时同属"这一片"。
        // (状态机 _audioOutagePolicy 是引用类型, 自检不审; ResetForNewMedia 里已 Reset 它。)
        nameof(_audioOutageGiveUpToasted), nameof(_seekMuteStuckSince),
        // ---- 2026-12-05 补登记(此前 86b6c46 新增字段漏登记, errors.txt 自检点名) ----
        // 直播线路轮换 / 断流重连的预算与时刻(换片/换直播间必须复位, 见 ResetLiveReconnectState)。
        nameof(_liveUrlIndex), nameof(_liveReconnectAttempts), nameof(_liveReconnectInFlight),
        nameof(_livePlayingSince),
        // 播放期内存回收的节流时刻 / 软解恢复的稳定时长: 都属于"这一片", 换片重新计。
        nameof(_lastPlaybackTrimCheck), nameof(_vodStableMs), nameof(_vodStableLastTick),
        // 评论"待定位 rpid"(从消息/分享进来时要求滚到某条评论): 属于上一条视频的目标, 换片必须清。
        nameof(_pendingFocusRpid), nameof(_pendingFocusRootRpid),
        nameof(_playUrlDeadline), nameof(_playUrlFetchedAt),
        nameof(_urlRefreshAttemptAt), nameof(_urlRefreshInFlight),
        nameof(_playUrlRefreshedAt), nameof(_errorRecoveryTried),
        // 弹幕
        nameof(_indexInLib), nameof(_audioStateLogged), nameof(_lastLaneCalcWidth),
        nameof(_lastLaneCalcHeight),
        // 直播聊天列表的"跟随底部"开关: 每次换片源/换直播间都重新开始跟随
        nameof(_liveChatAutoScroll),
        // 「听视频」在这条片源上可不可用(2026-11-29): 直播/本地没有独立音轨, 换片必须重算 ——
        // 不清的话从本地文件换到普通视频, 胶囊会一直收着(直到下一次 UpdateListenButtonState)。
        nameof(_listenUsable),
        // 直播弹幕发送的在途闸(2026-11-28): 换片必须放开, 否则新直播间会一直"发送中"。
        nameof(_sendingLiveDanmaku),
        // 点播弹幕发送的在途闸(2026-12-12): 同理, 换片必须放开。
        nameof(_sendingVideoDanmaku),
        // 直播弹幕的时钟模式与聊天批次计数(2026-11-17): 都属于"这一路片源"——
        //   _dmClockLive 不清的话切回点播后弹幕时钟不再校准(见 StopLiveDanmaku);
        //   _liveChatTickCounter 不清会让新直播间从一个随机的批次相位开始。
        nameof(_dmClockLive), nameof(_liveChatTickCounter),
        // 异步代次(旧请求回来时必须已作废)
        nameof(_remuxGen), nameof(_loadingGen), nameof(_kaomojiIndex),
        // UP 主头像代次(2026-12-10): 换片源时必须 +1, 让上一条视频的头像回填作废。
        //   (它是只增不清的单调计数, 登记在这里是为让自检知道"这个字段有归属"。)
        nameof(_upAvatarGen),
        // UP 主粉丝/获赞代次(2026-12-13): 与头像同一类, 换片源时 +1, 挡掉慢到的 card 响应。
        nameof(_upStatsGen),
        // 界面交互态
        nameof(_switchingQuality), nameof(_fillingQualityMenu), nameof(_updatingSlider),
        nameof(_commentsLoaded), nameof(_postingComment), nameof(_longPressFired),
        // 长按快进的状态与 _longPressFired 同类(都是"这一次手势"的瞬时态): 换片必须复位。
        // ★ _rateBeforeFastForward 也登记在这里 —— 它决定"松手恢复到几倍速",
        //   不跟着换片复位的话, 新片子的第一次长按会恢复到上一片记下的速率。
        nameof(_isFastForwarding), nameof(_rateBeforeFastForward),
        // 长按快进的目标倍速(2026-11-03): 属于"这一次长按"的瞬时态。
        // ★ 2026-11-28(issue #131): 它现在**已经不是**唯一的档位来源 —— 用户选的档位落盘在
        //   SettingsStore.FastForwardRate, 每次长按开始时由 StartFastForward 现读。
        //   所以这里清不清都不会丢用户的记忆; 保留登记是因为它仍然只描述"本次手势"。
        nameof(_fastForwardTarget),
        // 键盘长按"快进"键的倍速标记(2026-11-12; 2026-11-28 快捷键可配置后改名):
        // 属于"这一次按键", 换片必须复位。
        nameof(_forwardKeyFast),
        // "这一次按下仍归快进管"的标记: 同属这一次按键的瞬时态, 换片必须清 ——
        // 否则新片的第一次快进键松手会被误判成短按(或反过来吞掉应有的跳转)。
        nameof(_forwardKeyArmed),
        nameof(_commentTotal),
        // 评论翻页(2026-11-08, issue #55): 游标/是否还有下一页/在途闸/失败标记都属于"这一片"
        nameof(_commentNext), nameof(_commentHasMore),
        nameof(_commentLoadingMore), nameof(_commentLoadMoreFailed),
        nameof(_effectiveCommentSort),
        nameof(_suppressSingleClick), nameof(_controlsHidden), nameof(_isFullscreen),
        // 底部进度线的目标显隐(2026-12-19): 与 _controlsHidden 绑定, 换片时由 ResetMiniProgressForNewMedia 复位。
        nameof(_miniProgressShown),
        // ---- 2026-10-31 补登记(此前 errors.txt 里一直被自检点名) ----
        nameof(_descExpanded),          // 简介折叠态: UpdateUiFromDetail 每片复位
        nameof(_relatedGen),            // 相关视频加载代次: LoadRelatedAsync 自增
        nameof(_relatedShown),          // 相关视频已展示条数: LoadRelatedAsync/ClearRelatedPanel 复位
        nameof(_relatedRevealScheduled),// 相关视频"逐条补上"的调度闸(2026-11-21): 换片必须放开
        nameof(_isReliableSeekSource),  // seek 可靠性标志: BuildMedia 按片源设置
        nameof(_dmClockRate),           // 弹幕时钟倍率: 换片后由 CalibrateDanmakuClock 重新校准
        nameof(_commentReturnRpid),     // 评论详情返回锚: 属于"上一条评论详情", 换片必须归零
        nameof(_videoBackdropGuardTicks), // vout 底色守护计数: 3 秒自收尾的瞬态
        nameof(_audioHealCheckAt),      // 音频自愈上次检查时刻: 跨片保持宽限意义, 不必清(见该字段)
        // 合集: 「这个视频有没有合集」属于"这一片"的属性, 换片必须重算。
        // 不清的话换了普通视频入口还挂着, 点开是个空面板。
        // (_currentSeasonEpisode / _season 是引用类型, 自检只审值类型与 string, 不在清单里;
        //  但它们在 ResetForNewMedia 里同样被清了 —— 清单只负责"别漏", 不负责穷举。)
        nameof(_hasSeason), nameof(_switchingSeasonEpisode),
        // 分P 与合集是一对: 同样是"每片重算 + 换片闸门"。别只加一个漏一个。
        nameof(_hasPages), nameof(_switchingPage),
        // ---- 2026-11-12 补登记 ----
        // 评论区四个 UI/代次状态(此前一直漏登记, errors.txt 每开一个播放器就点一次名):
        // 回到顶部按钮显隐、分批展示调度闸、列表代次、内容窗口扫描闸, 全部是"这一片"的。
        nameof(_commentBackToTopShown), nameof(_commentRevealScheduled),
        nameof(_commentListVersion), nameof(_commentWindowUpdating),
        // 评论工具列的滚动收起态(2026-11-20, issue #89): 换片时已显式复位(见 ResetForNewMedia)。
        nameof(_commentFabBarHidden),
        // 评论预取的滚动方向与"截断续排"闸(2026-11-20): 由 ResetCommentCardParts 归零 ——
        // 它们描述的是"这一份列表"的滚动历史, 换列表后必须重新判断方向。
        nameof(_commentScrollDirection), nameof(_commentPrefetchContinueScheduled),
        // 长按点赞三连: "最近一次长按触发时刻"与在途闸都属于这一片 ——
        // 换片后必须复位, 否则上一片留下的 1.5 秒抑制窗口会吞掉新片的第一次点赞。
        nameof(_tripleComboAt), nameof(_tripleComboBusy),
        // 长按进度条的两个量(2026-11-12): 按压起点与"已提交给三连"标记都是这一次点击的瞬时态。
        nameof(_likePressStartTick), nameof(_likePressCommitted),
        // 点击/长按取消判定: 按下时刻、"最近一次长按取消"时间戳、是否通过 0.5 秒确认,
        // 同属"这一次点击"的瞬时态(时间戳必须清掉, 否则新片的第一次点击会被旧时刻吞掉)。
        nameof(_likeDownTick), nameof(_likePressCancelAt), nameof(_likeConfirmed),
        // 激活点击补偿(覆盖层第一次点击被吞, 见 PlayerWindow.VideoArea.cs): 三个量都是
        // "这一次点击"的瞬时态, 换片时鼠标多半早已抬起, 复位成初值即可。
        nameof(_activationClickPending), nameof(_activationLongPress), nameof(_activationClickStartTick),
        // 章节(2026-11-21): 章节列表本身是引用类型(自检不审), 由 ResetChaptersForNewMedia 清。
        // 这里没有需要登记的值类型字段 —— 当前章是每帧按播放位置现算的, 不落状态。
    };

    /// <summary>
    /// 明确**跨片保持**的值类型字段 —— 不该进每片清单, 也不该被自检点名。
    /// 分类错了自检会报出来, 改这里即可, 别去动 <see cref="PerMediaStateFields"/> 消警告。
    ///
    /// ★ 这张表装两种东西, 别混淆:
    ///   ① **用户偏好/设置**(音量、弹幕开关、排序方式…)—— 换片必须保持, 清了是 bug;
    ///   ② **窗口级的瞬态与订阅标记**(关闭标记、黑幕闸、Rendering 订阅…)—
    ///      它们活不到换片那一刻, 或者由事件自动收敛, 所以"不需要清"。
    ///   两种都不该被自检点名, 但只有 ① 是"必须保持"的语义。
    /// </summary>
    private static readonly string[] PersistentFields =
    {
        nameof(_volumeCache),        // 音量是用户偏好, 换片不该重置
        nameof(_lastNonZeroVolume),
        nameof(_wheelAccum),         // 滚轮音量累计, 瞬时量
        nameof(_danmakuOn),          // 弹幕总开关是设置项
        nameof(_danmakuColorful),    // 彩色弹幕是设置项
        nameof(_danmakuAreaRatio),   // 弹幕显示区域是设置项
        nameof(_laneHeight),         // 泳道高随字号走, 跟着设置走
        // ★ 外观三项(2026-10-12)同理是**用户偏好**: 换片时必须保持, 清了就等于"换个视频
        //   弹幕又变回默认大小/速度"—— 那是用户马上会报上来的 bug。
        //   与 _danmakuAreaRatio 同一类, 三项+泳道高都是设置驱动的派生量。
        nameof(_danmakuFontSize), nameof(_danmakuOpacity), nameof(_danmakuSpeedLevel),
        nameof(_danmakuScrollSeconds), nameof(_danmakuFixedSeconds),
        // 弹幕字体(2026-11-14)同理是设置驱动的派生量(跟随全局界面字体): 换片必须保持。
        // 引用类型自检本来不审, 登记在这里是把"跨片保持"的语义固化下来。
        nameof(_danmakuFont),
        // 胶囊底衬开关(2026-11-05)同理是**用户偏好**: 换片必须保持,
        // 清了就等于"换个视频弹幕又变回纯文字" —— 那是用户马上会报上来的 bug。
        nameof(_danmakuPill),
        // 弹幕文字效果(2026-12-14)同理是**用户偏好**: 换片必须保持,
        // 清了就等于"换个视频弹幕又变回默认的描边"。
        nameof(_danmakuTextEffect),
        nameof(_teardownDone),       // 拆解只做一次
        nameof(_playerRegistered),   // 注册计数, 生命周期是窗口而非片源
        // 倍速弹层/窗口几何记忆(2026-11-03 未提交改动, 位置 2026-11-07)的窗口级状态
        nameof(_fillingSpeedMenu),   // 填充倍速列表时抑制 SelectionChanged, 纯 UI 瞬时闸
        nameof(_hasNormalPlacement), nameof(_placementSettling), nameof(_hasPlacementSettleSample), // 常规几何快照与稳定期(2026-11-14 重做)
        nameof(_windowPlacementSaved), // 本次窗口是否已落盘几何
        // ---- 2026-12-05 补登记(86b6c46 / 之前新增的窗口级字段, errors.txt 自检点名) ----
        // 上次是否最大化、边缘缩放是否临时放宽 MinWidth: 都是窗口级显示/交互态, 换片不该清。
        nameof(_windowWasMaximized), nameof(_edgeResizeMinWidthRelaxed),
        // 进全屏前是否常规最大化(2026-12-15): 窗口级显示态, 全屏里连播下一集也要保持 ——
        // 退出全屏靠它决定回最大化还是回普通窗口(见 ApplyFullscreenLayout)。
        nameof(_fullscreenReturnMaximized),
        // "上次是最大化"的待兑现标记(2026-12-15): 构造期置位、SourceInitialized 里兑现,
        //   窗口生命周期内只会有一次, 与片源无关。
        nameof(_restoreMaximizedPending),
        // 直播连接代次(单调递增, 用来作废还挂在 await 里的旧重连任务 —— 与 _mediaEpoch/_loadGen 同理, 不能清)。
        nameof(_liveConnectionGen),
        // 播放缓存会话"每窗口只尝试建一次"的闸: 与窗口级的 _playCacheSession 配对, 换片不清。
        nameof(_playCacheSessionTried),
        nameof(_seasonOpen),         // 合集面板的展开态: 用户开着面板连看几集是常态, 换片收起它很烦
        // ---- 2026-11-19 自动连播(见 PlayerWindow.Autoplay.cs) ----
        // ★ 一次连播会话本来就跨好几条视频, 所以这些字段**必须跨片保持**:
        //   ResetForNewMedia 里清了队列, 连播第二集就断在半路了。
        //   会话什么时候作废由 EnsureAutoPlaySession(每次 LoadVideoAsync 开头)显式判定。
        nameof(_autoPlaySessionActive), nameof(_autoPlayOriginBvid), nameof(_autoPlayExpectedBvid),
        nameof(_autoPlayVideoChainBvid), nameof(_autoPlayVideoCursor), nameof(_autoPlayCountdown),
        // 下面几个是引用类型(自检本来不审), 登记在这里是把"跨片保持"的语义固化下来:
        //   _autoPlayPending 只在倒计时中存在(换片时由 CancelAutoPlayCountdown 收掉);
        //   三个链则要活整场会话(分P 链每次加载都会按当前 P 重建)。
        nameof(_autoPlayPending), nameof(_autoPlayPageChain), nameof(_autoPlaySeasonChain),
        nameof(_autoPlayVideoChain),
        // 「播放全部」(2026-12-06): 外部指定队列的会话标记与待装配队列, 同样要活整场会话。
        nameof(_autoPlayForcedQueue), nameof(_pendingExternalQueue),
        // 「播放顺序」面板(2026-12-06): 清单与展开态同样属于整场播放全部会话, 换片必须保持
        // (清它的唯一入口是 EndPlayOrderSessionUi, 不在 ResetAutoPlaySession 里清 ——
        //  后者在装配待队列时也会被调用, 那时不能抹掉刚建好的清单)。
        nameof(_playOrderItems), nameof(_playAllOpen),
        // 番剧选集表(2026-11-19): 同一季连播几集都用它, 换片绝不能清 ——
        //   清了第二集就变成"普通视频", 选集面板与连播链一起消失。
        nameof(_bangumi),
        nameof(_isFillWindow),       // 「铺满窗口」是窗口级的显示模式(同 _isFullscreen), 换片不该把它弹回去
        nameof(_isInfoExpand),       // 「详情栏展开」同理: 窗口级显示模式, 连看几集时用户就是只想看评论/简介
        nameof(_infoExpandApplied),  // ApplyInfoPanelState 上一次套用的展开态(纯 UI 比对缓存, 换片会重算)
        nameof(_isMiniWindow),       // 「小窗」同理: 窗口级的显示模式, 换片/连播下一集仍留在小窗里
        // 「窗口置顶」(2026-12-05): 窗口级显示模式(同 _isFillWindow) —— 用户点了置顶连看几集,
        //   换片不该把它弹回去。★ 不落盘, 只活在本次窗口里(用户明确要求)。
        nameof(_alwaysOnTop),
        // 「窗口太窄自动收起信息栏」(2026-11-29): 窗口级布局状态(同 _isFillWindow) ——
        //   它由窗口宽度决定, 换片不该把信息栏弹回来(那时窗口还是那么窄, 弹回来又会立刻收起)。
        //   判定与阈值见 PlayerWindow.Responsive.cs。
        nameof(_isInfoAutoCollapsed),
        nameof(_commentSort),        // 评论排序是用户看评论的习惯(同 _seasonOpen): 选过一次就一直是那个顺序
        nameof(_isListenMode),       // 「听视频」是窗口级的播放模式(同 _isFullscreen): 换片不该把它弹回视频
        // 睡眠定时: 一次播放会话跨多条视频/分P, 换片必须继续计时; 关窗才取消。
        nameof(_sleepTimer), nameof(_sleepUiTimer), nameof(_sleepPausing),
        nameof(_listenVolumeUpdating),
        // hover 预览锁是"上一次操作的瞬时反馈"(750ms 自己过期, 与片源无关), 不属于任何一片
        nameof(_actionHoverLockUntil),
        // ---- 2026-10-12 补登记: 以下 8 个都是**窗口级**的瞬态/订阅标记, 换片不该清 ----
        //
        // ★★ 为什么它们不属于"每片状态": 自检只问"这个字段换片时该不该清", 而答案可以是
        //   "不该"—— 登记在这里就是把这个答案固化下来, 免得后人看到 errors.txt 又去
        //   ResetForNewMedia 里补一堆实际不需要的重置代码(那反而会引入新 bug)。
        //
        // 关闭流程标记(见字段声明处的说明): 窗口生命周期, 与片源无关
        nameof(_closing),
        // 手势"这一下是否由 Down 起步"的标记(左键/右键各一份): 它们描述的是**当前这一次点击**,
        //   窗口关闭/换片时鼠标多半早已抬起, 留着初值 false 即可;
        //   真按住不放时换片本来就是不可能的操作, 清了也没有可观察差异。
        nameof(_videoGestureActive), nameof(_rightGestureActive),
        nameof(_danmakuClockAttached),
        // 弹幕时钟的三个量: 靠 _mp.TimeChanged(约 4Hz)自动校准 —— 换片后新片一开播,
        //   下一次 TimeChanged 就把 _dmClockMedia 推到新片时间, 260ms 内自然收敛。
        //   ★ 特意**不**在 ResetForNewMedia 里清: 那会与 CalibrateDanmakuClock 抢写,
        //     而后者才是权威来源(2026-11-11 为修"暂停回跳"刚把权威收敛到它)。
        nameof(_dmClockMedia), nameof(_dmClockStamp), nameof(_dmClockRunning),
        // ---- 2026-10-30 补登记: 起播优化新增的三个窗口级瞬态 ----
        // 加载链代次与闸门: 换片时**故意不清** —— 新一次加载会自己 ++_loadGen 让旧的作废;
        //   清成 0 反而可能让旧任务的代次与新任务撞上。闸门由 LoadVideoAsync 的 finally 收敛。
        nameof(_loadGen), nameof(_loadRunning),
        // 本地文件章节的读取代次(2026-11-28): 同 _loadGen —— 窗口级单调计数, 换片不清;
        //   每次打开本地文件自己 ++, 后台读盘回来时用它判断"用户是不是已经换片了"。
        nameof(_localChapterGen),
        // Media input 代次(2026-11-19): 窗口级**单调**计数, 换片不清 —— 它的语义正是
        // "换片要作废旧事件", 清回同一个值反而会让旧事件重新撞上。
        nameof(_mediaEpoch),
        // 信息栏滚动恢复的代次(见 InfoScroll.cs): 同样是窗口级**单调**计数 ——
        //   Begin/Cancel/Finish 各自递增, 用来作废已经排队的恢复回调; 换片不清。
        nameof(_infoScrollRestoreGeneration),
        // 首帧计时器(引用类型, 自检本来也不审, 这里登记只是表明它是窗口级瞬态)
        nameof(_playWatch),
        // 弹幕滑杆的回灌闸门(2026-10-30): 构造期间必须保持 true 挡住 XAML 初始 Value 的写回;
        //   换片不该碰它 —— 它是窗口级初始化状态, 不是"这一片"的弹幕设置。
        nameof(_syncingDanmakuLook),
        // 评论输入面板的展开态(2026-11-01): 窗口级 UI 瞬态 ——
        //   用户开着面板换片是常态(草稿都不清, 面板更不能收), 保持原样即可。
        nameof(_composerOpen),
        // 输入框的"展开高度"态(2026-11-01): 同样是窗口级 UI 偏好 ——
        //   用户展开了写长文, 换片/收面板再回来不该被打回 66px。发成功才归位(见 PostCommentAsync)。
        nameof(_composerExpanded),
        // ---- 2026-11-12 补登记 ----
        // 评论限流冷却是 **IP 级**的(见 Comments.cs 的说明): 换一个视频照样被拦,
        // 所以必须跨片保持 —— 清了会让用户"换个视频又立刻撞一轮限流"。
        nameof(_commentCooldownUntilUtc), nameof(_commentCooldownSeconds),
        // ---- 2026-11-20 补登记: 以下 6 个都是**窗口级**的瞬态/闸门/代次, 换片不该清 ----
        //
        // 「听视频」的切换闸: 它是 async 停流期间的防重入标记, 由自己的 finally 收尾。
        //   换片时若清成 false, 那条在途链回来仍会按 loadGen 自行作废; 清了反而多一个
        //   "闸门被外力打开"的窗口, 让第二次点击另起一条链。
        nameof(_listenSwitching),
        // 上/下一个视频(2026-11-25)的换片闸: 与 _listenSwitching 同类 —— async 停流期间的
        //   防重入标记, 由自己的 finally 收尾。★ 特别注意**不能清**: ResetForNewMedia 正是在
        //   这个闸门里面调用的, 清成 false 等于把闸门打开, 第二次点箭头会另起一条加载链。
        nameof(_switchingHistory),
        // 「播放页」按钮的状态广播缓存: 它记的是"上一次通知出去的值", 换片时新片一开播
        //   就会由 UpdatePlayButton 重新收敛(暂停/停止 → 播放必有一次变化), 不需要清。
        nameof(_reportedIsPlaying),
        // 同一稿件换分 P 也走 ResetForNewMedia, 保留这个标记才不会再次套上默认标签。
        nameof(_infoTabBvid),
        // 字幕导出已有当前轨快照, 可能跨片保存。防重入闸由导出自己的 finally 收尾。
        nameof(_subtitleExporting),
        // 背景材质的三个 resize 闸(见 VideoArea.cs): 全部挂在**窗口尺寸**上, 与片源无关。
        //   _backdropSuspendQueued 是"已排一次延迟停材质"的合并标记(回调自己复位);
        //   _backdropResizeArmed 是"首次定位已结束"的一次性闸门(只在 OnLoaded 后置 true);
        //   _modalResizeInProgress 跟踪 WM_ENTERSIZEMOVE/EXITSIZEMOVE 的模态循环 ——
        //   换片时若正好在拖窗口, 清掉它会让 SuspendBackdropForResize 改走"尺寸静止恢复"分支。
        nameof(_backdropSuspendQueued), nameof(_backdropResizeArmed), nameof(_modalResizeInProgress),
        // 视频覆盖层已集成为主窗口子 HWND、布局/拖动守护已挂载: 都是窗口生命周期状态, 换片不该清。
        nameof(_videoOverlayIntegrated), nameof(_videoOverlayLayoutHooked), nameof(_restoreOverlayAfterModal),        // 模态拖动期间钉住浮层落点(2026-12-13): 纯 UI 瞬时闸, 由 WM_ENTERSIZEMOVE/EXITSIZEMOVE
        //   成对开关, 与片源无关 —— 换片时若正好在拖窗口, 清掉它会让库的按屏坐标写入在拖动中途
        //   把面板顶偏(就是"按住窗口拖动时听视频画布漂移"那个 bug)。
        nameof(_overlayModalMoving),
        // ---- 2026-11-21 章节 ----
        // 控制栏的窄窗形态: 挂在**视频区宽度**上, 与片源无关, 换片不该把它弹回宽窗形态
        //   (否则换一条视频的瞬间胶囊会先撑开再收起, 闪一下)。
        nameof(_chaptersCompact),
        // 填充章节弹层时抑制 SelectionChanged: 与 _fillingSpeedMenu 同款纯 UI 瞬时闸,
        //   由 FillChapterMenu 的 finally 收尾, 与片源无关。
        nameof(_fillingChapterMenu),
        // 点弹幕空降时间点的时刻(TickCount64, 2026-12-12): 只用于"600ms 内别让激活点击补偿
        //   再补一次播放/暂停"。跨片保留无害 —— 它自带 600ms 时间窗, 换片时早就过期了。
        nameof(_danmakuSeekHandledAt),
        // 合集订阅(2026-12-13): 查询代次与在途闸都属于"这一片"的合集。
        // (_seasonSubscribed 是可空布尔, 自检只审非可空值类型与 string; 已由 ResetSeasonSubscribeForNewMedia 清。)
        nameof(_seasonSubscribeGen), nameof(_seasonSubscribeBusy),
    };

    /// <summary>
    /// 换片重置覆盖度自检: 找出既没登记为"每片状态"、也没登记为"跨片保持"的字段。
    ///
    /// 新增 <c>private bool/int/long/double/string</c> 字段却忘了在上面两张表里登记时,
    /// 它会出现在 errors.txt 里 —— 这是"漏清字段"唯一能被自动发现的入口。
    ///
    /// 只在 DEBUG 下编译进调用点(<see cref="ConditionalAttribute"/>), Release 零开销。
    /// 定时器字段不在审计范围内(它们由 <see cref="StopAllTimers"/> 自动处理)。
    /// </summary>
    [Conditional("DEBUG")]
    private static void VerifyResetCoverage()
    {
        var known = new HashSet<string>(
            PerMediaStateFields.Concat(PersistentFields), StringComparer.Ordinal);

        var unlisted = StateFieldNames()
            .Where(n => !known.Contains(n))
            .ToList();

        if (unlisted.Count == 0) return;

        App.ReportError(new InvalidOperationException(
            "[PlayerWindow] 以下字段未登记到 PerMediaStateFields(每片需清)或 PersistentFields(跨片保持): "
            + string.Join(", ", unlisted)
            + " —— 换片时它会保留上一条视频的残留。请归类后补进对应清单。"));
    }

    /// <summary>
    /// XAML 编译器自动生成、但**不带任何特性标记**的字段名 —— 必须显式排除。
    ///
    /// ★★ 为什么不能靠特性过滤(2026-10-12 实测):
    ///   `PlayerWindow.g.cs` 生成的 `private bool _contentLoaded;` 是 `InitializeComponent()`
    ///   的防重入标记。它与手写字段同属一个部分类, 所以 `DeclaredOnly` 拦不住;
    ///   类型正好是 bool, 于是被自检当成"漏登记的状态字段"—— errors.txt 里因此刷了 **397 条**
    ///   (同一句话每打开一个视频报一次, 日志涨到 797KB)。
    ///   而它**既没有 `CompilerGeneratedAttribute` 也没有 `GeneratedCodeAttribute`**
    ///   (只有相邻的 `InitializeComponent` 方法带 GeneratedCode, 字段本身光秃秃),
    ///   类上同样没有标记 ⇒ 反射层面没有任何判据能区分它与手写字段。
    ///   (试过按 CompilerGenerated 过滤, 探针实测生成字段数为 0, 那条路走不通。)
    /// ⇒ 只能按名字排除。这个名字由 XAML 编译器固定生成, 全项目唯一, 不会与业务字段撞。
    /// </summary>
    private static readonly HashSet<string> XamlGeneratedFieldNames = new(StringComparer.Ordinal)
    {
        "_contentLoaded",
    };

    /// <summary>
    /// "简单状态"字段名的缓存。字段集合在类型加载后就固定了, 而自检会在**每次打开播放器**时跑,
    /// 没必要重复反射 ~500 个字段(DEBUG 下每次开窗的一笔固定开销)。
    /// </summary>
    private static readonly Lazy<string[]> StateFieldNameCache = new(CollectStateFieldNames);

    private static IEnumerable<string> StateFieldNames() => StateFieldNameCache.Value;

    /// <summary>取本类里所有"简单状态"字段名(值类型 + string, 不含 UI 元素/集合/定时器/服务引用)</summary>
    private static string[] CollectStateFieldNames()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        return typeof(PlayerWindow).GetFields(flags)
            // ★★ XAML 编译器生成的字段必须排除(2026-10-12, errors.txt 里刷了 381 次的那条),
            //   原因与为什么只能按名字排除, 见 XamlGeneratedFieldNames 的注释。
            .Where(f => !XamlGeneratedFieldNames.Contains(f.Name))
            .Where(f => !typeof(DispatcherTimer).IsAssignableFrom(f.FieldType))
            .Where(f => f.FieldType.IsPrimitive || f.FieldType == typeof(string)
                        || f.FieldType.IsEnum
                        || f.FieldType == typeof(decimal) || f.FieldType == typeof(DateTime))
            .Select(f => f.Name)
            .ToArray();
    }

    /// <summary>
    /// 打开本地缓存文件并起播。
    ///
    /// 全程同步 —— 以前它是 <c>async Task</c> 却没有任何 await, 靠一句
    /// <c>await Task.CompletedTask;</c> 收尾。那种写法有两个坏处: ① 让"这里其实不异步"这件事
    /// 看不出来; ② 异常会进 Task 里, 而调用方是 <c>_ = LoadLocalAsync(...)</c>(丢弃返回值),
    /// 等于无人观察。方法内已有 try/catch 兜底, 所以这里直接做成同步方法最诚实。
    /// </summary>
    private void LoadLocalFile(string path, DownloadedVideoEntry? entry = null)
    {
        ShowLoading("正在打开本地文件…");
        FailOverlay.Visibility = Visibility.Collapsed;
        try
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var title = string.IsNullOrWhiteSpace(entry?.Title) ? name : entry!.Title;
            TitleText.Text = title;
            Title = title + " - BiliDesk";
            VideoTitleText.Text = title;
            ViewCountText.Text = "--";
            DanmakuCountText.Text = "--";
            PubDateText.Text = "--";
            UpNameText.Text = "本地文件";
            UpDescText.Text = "离线缓存";
            DescText.Text = "这是离线缓存里的本地文件, 没有在线视频的简介与评论。";
            ClearVideoTags();
            UpAvatarBox.Background = (Brush)FindResource("AccentSoftFillBrush");
            UpAvatarFallback.Visibility = Visibility.Visible;
            UpdateButtonState();

            // 本地文件没有清晰度可选, 清空菜单避免显示上一条视频的清晰度
            _qualities.Clear();
            FillQualityMenu(0);
            if (QualityText != null) QualityText.Text = "本地";

            // ★ 分轨任务: 视频与音频是两个文件, 用 :input-slave 挂起来(与在线 DASH 双流同一条路)。
            var audioPath = !string.IsNullOrEmpty(entry?.AudioPath) && File.Exists(entry!.AudioPath)
                ? entry.AudioPath
                : VideoTrackPaths.FindSiblingAudio(path);
            var media = new Media(_libVLC, path, FromType.FromPath);
            if (_closing) { media.Dispose(); return; }
            if (!string.IsNullOrEmpty(audioPath))
            {
                media.AddOption(":input-slave=" + new Uri(audioPath).AbsoluteUri);
                _isReliableSeekSource = false;
            }
            else
            {
                // 本地文件是单文件源, seek 一次到位(与 durl 合流单流同性质)
                _isReliableSeekSource = true;
            }
            _lastPlayUrl = path;
            // 本地缓存可能由下载器写入了 chpl 章节: 直接读文件, 不请求接口。
            // 老缓存没有章节时返回 false, _chapters 保持空, 行为与以前一致。
            // ★ 读盘放后台线程: moov 上限 64MB, 在 UI 线程同步读会卡住界面并推迟起播。
            //   读完再回 UI 线程落地, 用 _localChapterGen 作废"用户已经换片"的结果。
            var chapterGen = ++_localChapterGen;
            _ = LoadLocalChaptersAsync(path, chapterGen);
            PlayMedia(media);

            // 随包弹幕/字幕(2026-12-13): 下载时保存的 sidecar, 直接读文件, 不请求接口。
            LoadLocalSidecars(entry, path);
        }
        catch (Exception ex)
        {
            if (!_closing) ShowFail("打开本地文件失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 读下载时保存的弹幕 XML 与字幕 SRT。没有 sidecar 时保持"本地文件没有弹幕/字幕"的旧行为。
    /// ★ 解析失败只记诊断日志 —— 附属文件坏了不该让离线播放失败。
    /// </summary>
    private void LoadLocalSidecars(DownloadedVideoEntry? entry, string videoPath)
    {
        if (_closing) return;

        var danmakuPath = !string.IsNullOrEmpty(entry?.DanmakuPath) && File.Exists(entry!.DanmakuPath)
            ? entry.DanmakuPath
            : videoPath.Substring(0, videoPath.Length - Path.GetExtension(videoPath).Length) +
              DownloadSidecars.DanmakuSuffix;

        if (File.Exists(danmakuPath))
        {
            var gen = _mediaEpoch;
            _ = Task.Run(() =>
            {
                try { return DanmakuXml.Parse(File.ReadAllText(danmakuPath)); }
                catch { return new List<RawDanmaku>(); }
            }).ContinueWith(task =>
            {
                if (_closing || gen != _mediaEpoch || !_isLocalPlayback) return;
                var list = task.Result;
                if (list.Count == 0) return;
                _danmakuRaw.Clear();
                _danmakuRaw.AddRange(list);
                _danmaku.Clear();
                _danmaku.AddRange(ApplyDanmakuFilter(_danmakuRaw));
                _indexInLib = 0;
                ResetLanes();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        var stem = Path.GetFileNameWithoutExtension(videoPath);
        var subtitles = entry?.SubtitlePaths
            .Where(file => DownloadSidecars.IsSubtitleFor(stem, file) && File.Exists(file))
            .ToList() ?? new List<string>();
        if (subtitles.Count == 0)
        {
            // 旧记录没存路径: 按同名规则扫一遍, 有就用
            try
            {
                var directory = Path.GetDirectoryName(videoPath) ?? "";
                if (Directory.Exists(directory))
                    subtitles = Directory.EnumerateFiles(directory, stem + ".*" + DownloadSidecars.SubtitleSuffix)
                        .Where(file => DownloadSidecars.IsSubtitleFor(stem, file))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ToList();
            }
            catch
            {
                subtitles = new List<string>();
            }
        }

        foreach (var file in subtitles)
        {
            try
            {
                if (!File.Exists(file)) continue;
                var cues = SubtitleParser.ParseSrt(File.ReadAllText(file));
                if (cues.Count == 0) continue;
                var lan = Path.GetFileNameWithoutExtension(file);
                var dot = lan.LastIndexOf('.');
                if (dot >= 0) lan = lan.Substring(dot + 1);

                _subtitleTracks.Add(new BiliDesk.Models.SubtitleTrack
                {
                    Id = lan,
                    Lan = lan,
                    LanDoc = lan,
                    Url = file,
                    LocalCues = cues
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[Player] 读取本地字幕失败: " + ex.Message + "\n");
            }
        }
        var preferred = SubtitleParser.PickPreferred(_subtitleTracks, Svc.Settings.SubtitleLan);
        if (preferred?.LocalCues is { } localCues)
        {
            _subtitleCues.Clear();
            _subtitleCues.AddRange(localCues);
            _subtitleLan = preferred.Lan;
            _subtitleOn = Svc.Settings.SubtitleEnabled;
            if (_subtitleOn)
            {
                _subtitleLastText = "\0";
                StartSubtitleTimer();
                RefreshSubtitleNow();
            }
        }
        UpdateSubtitleButton();
        UpdateSubtitleHint();
    }

    /// <summary>
    /// 后台读本地文件的 chpl 章节, 读完回 UI 线程落地。
    ///
    /// ★ 为什么不在 <see cref="LoadLocalFile"/> 里同步读: 那是 UI 线程, moov 上限 64MB,
    ///   同步读既卡界面又推迟起播(本地文件是"打开就能看"的场景)。
    /// ★ 为什么用代次而不是"文件还在不在": 用户在这几十毫秒里可能已经换了片或关了窗口 ——
    ///   老章节盖到新片上就是串台(与字幕/在线章节同款防串闸)。
    /// </summary>
    private async Task LoadLocalChaptersAsync(string path, int gen)
    {
        try
        {
            // Task.Run 里读盘; await 之后回到 UI 线程(捕获了 UI 同步上下文)。
            var read = await Task.Run(() =>
            {
                var ok = Mp4ChapterReader.TryRead(path, out var list, out _);
                return (ok, list);
            });
            if (!read.ok || read.list.Count == 0) return;

            if (_closing || gen != _localChapterGen || !_isLocalPlayback) return;
            ApplyChapters(read.list);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[Player] 读取本地章节失败: " + ex.Message + "\n");
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // ★ 软件缩放(issue #161): 倍率一变, 信息栏列宽与窗口下限都要跟着重算。
        //   订阅放在这里(而不是构造函数)才能保证**晚于**基类的订阅: 基类 FluentWindow 在
        //   SourceInitialized 里订阅同一事件、只负责重施 LayoutTransform; 先变换、后列宽,
        //   中间那一拍不会用"新列宽 + 旧变换"排出错误布局。
        //   ★ 先 -= 再 +=: 防御性写法, 窗口若被复用再次触发 Loaded 也不会重复订阅。
        Svc.Settings.LayoutChanged -= OnLayoutChangedForInfoPanel;
        Svc.Settings.LayoutChanged += OnLayoutChangedForInfoPanel;
        if (TabIntro != null && TabComments?.IsChecked != true) TabIntro.IsChecked = true;
        UpdateButtonState();
        // 窗口是复用的: 按当前状态(铺满/常规)同步一次信息栏与窗口最小尺寸
        ApplyInfoPanelState();
        // 窗口大小/位置记忆: 按记忆位置做一次"实体化后的二次定位", 再采一份常规几何。
        // ★ 旧实现这里直接读 Left/Top 记下 —— 而 Show() 之前的定位在 PerMonitorV2/高缩放下
        //   可能是偏的(第二次打开跑到左上角), 记下来就等于把错误位置固化成"记忆"。
        //   现在的顺序: 二次定位(可能含一次 SetWindowPos 校正) → 采快照 → 进稳定期补采。
        ReapplyRememberedPlacementAfterRealized();
        CaptureNormalPlacement();
        BeginPlacementTransition();
        // ★ 2026-11-16: 首次布局/二次定位都跑完后, 才把 SizeChanged 当成"用户改窗口大小"。
        //   在这之前停材质会让打开播放器时材质闪一下(见 _backdropResizeArmed 的说明)。
        //   ★ 放在 await LoadVideoAsync() **之前**: 加载慢的时候用户也可能拖窗口。
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(() => _backdropResizeArmed = true));
        // 「铺满窗口」按钮的字形初值: XAML 里写的是"进入前"那个字形(E9A6), 这里按实际状态
        // 再同步一次 —— 窗口是复用的, 复用到一个"上次已铺满"的窗口时不能显示成未铺满。
        UpdateFillWindowButton();
        // 「详情栏展开」把手同理(2026-11-28): 复用到"上次已展开"的窗口时箭头要朝右。
        UpdateInfoExpandButton();
        // 「窗口置顶」图钉同理(2026-12-05): 复用到"上次已置顶"的窗口时要把图钉点亮,
        // 并把实际 Topmost 再套一次(状态是窗口级的, 换片不清)。
        UpdateAlwaysOnTopButton();
        ApplyTopmost();
        // 顶栏「播放器主题」太阳/月亮(2026-12-16): 复用到"上次是深色播放器主题"的窗口时,
        // XAML 里那个太阳初值必须换成月亮。
        UpdatePlayerThemeButton();
        // ★ 这条路径(带 bvid 直接 new 出窗口)**不走 ResetForNewMedia**(与 ApplyPreferredQuality
        //   当年踩的是同一个坑), 所以「听视频」按钮的可用性也要在这里同步一次。
        //   位置在 LoadVideoAsync **之前**: UpdateListenButtonState 依赖 _isLive/_isLocalPlayback,
        //   而这两个标志由调用方在构造后、Show 前就已设好。
        UpdateListenButtonState();
        // 聆听态是跨窗口复用的窗口级模式: 复用一个"上次停在聆听态"的窗口时,
        // 顶栏按钮与遮罩都要还原成聆听态(否则按钮说"听视频"、实际播的是音轨)
        if (_isListenMode) ApplyListenMode(true);
        // 上/下一个视频(2026-11-25): 历史是进程级的, 新窗口一打开就按现有的栈摆好箭头状态
        // (随后的 LoadVideoAsync 会再记一次账并刷新)。
        UpdateHistoryButtons();
        // 覆盖层窗口(VideoView 的 ForegroundWindow)这时才建出来 —— 把它集成成主窗口的子 HWND,
        // 并挂上键盘/鼠标处理; 否则点过一次视频/控制栏之后快捷键就全哑了(见 HookOverlayKeyboard)。
        HookOverlayKeyboard();
        // ★ 覆盖层窗口建好之后要**补一次**显隐同步(2026-11-28):
        //   上面那句 ApplyInfoPanelState 跑在 HookOverlayKeyboard 之前, 那时
        //   ForegroundWindow 还没建出来(反射拿不到), "详情栏展开 ⇒ 藏浮层"那一步被静默跳过了。
        //   不补的话, 复用一个"上次停在展开态"的窗口时会看到左上角那条闪动的播放器边缘。
        ApplyVideoOverlayVisibility(_isInfoExpand);
        // ★ WM_NCHITTEST 钩子(2026-11-28): 让展开态的贴边把手不被系统缩放带吃掉。
        //   必须在这里(Loaded)挂 —— 详见 HookNonClientHitTest 的说明。
        HookNonClientHitTest();
        // ★ 2026-11-03: 尽早把视频宿主窗口治成近黑底(不等第一帧/Vout)。
        //   放在 Loaded 优先级: 此时 VideoView 的模板与原生宿主窗口已经建好;
        //   拿不到句柄也没关系, Vout/Playing 还会再调(见 StartVideoBackdropFix)。
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closing) return;
            // ★ 2026-12-13: 先按当前配色把边带定色(浅色模式要填白), 再刷宿主窗口。
            ApplyVideoBackdropTint();
        }));
        // ★ 不重复启动: 新窗口第一次打开时 PlayerService 已经先调过 PlayVideo(→LoadVideoAsync),
        //   Loaded 事件随后才到。没有这个闸门就会跑两遍详情/取流/测速, 甚至
        //   "先远端起播、下完再切本地"二次重启(2026-10-30 起播慢的隐藏原因之一)。
        if (!_loadRunning && !string.IsNullOrEmpty(_currentBvid)) await LoadVideoAsync();
    }

    // ------------------------------------------------------------ 加载流程

    /// <summary>
    /// 拉详情 → 取流 → 播放。
    ///
    /// ★ <paramref name="cid"/>: 指定要播的**分P**。0 = 走默认(pages[0])。
    ///   分P 是同一个 bvid 切成几段, 换段只换 cid(见 SwitchToPageAsync),
    ///   所以这里用参数传, 不去改 _currentBvid —— 改了会把弹幕/历史/三连的归属整个搞错。
    /// </summary>
    private async Task LoadVideoAsync(long cid = 0)
    {
        if (string.IsNullOrEmpty(_currentBvid)) return;

        // ★ 自动连播(2026-11-19): 先判"这次换片是连播自己接上的, 还是用户手动换的"。
        //   手动换 ⇒ 旧队列作废重开。必须放在这里(加载最开头): 后面 ApplySeason 要据此建连播链。
        EnsureAutoPlaySession();

        // ★ 每次进入都取一个新代次: 上一次在飞的加载(点了另一条视频/另一个分P)立刻作废。
        //   没有这一道时, 连点两张卡片会跑两条完整的加载链, 后回来的那条会把画面/标题盖掉。
        var gen = ++_loadGen;
        _loadRunning = true;
        if (_infoTabBvid != _currentBvid)
        {
            _infoTabBvid = _currentBvid;
            // 消息里的评论链接比默认标签优先。同一稿件切分 P 时不抢用户当前的标签。
            var tab = _pendingFocusRpid > 0 || Svc.Settings.OpenVideoOnComments ? TabComments : TabIntro;
            if (tab != null) tab.IsChecked = true;
        }
        var sw = Stopwatch.StartNew();
        long tDetail = 0, tPlayUrl = 0, tRemux = 0, tSponsor = 0;

        ShowLoading("正在获取视频信息…");
        FailOverlay.Visibility = Visibility.Collapsed;
        // 换片先把标签收掉: 新视频的 tag 要等接口回来, 不能停在上一片上面
        ClearVideoTags();
        try
        {
            var (detailOk, detailErr, detail) = await Svc.Api.GetVideoAsync(_currentBvid);
            tDetail = sw.ElapsedMilliseconds;
            // 加载期间用户可能已经关掉窗口/换了片, 此时不能再碰任何 UI/原生对象
            if (_closing || gen != _loadGen) return;
            if (detail == null)
            {
                // 现在 err 会带真实原因(接口码/异常), 不用再写死一句猜测的话
                ShowFail(detailErr ?? "获取视频信息失败, 可能视频已删除或不可用");
                if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
                return;
            }
            // ★ cid 优先级: 调用方指定的分P > 链接里的 ?p=N > pages[0]。
            //   合集换片那条路不传 cid(它是"换 bvid", 落回 pages[0] 与原行为完全一致),
            //   分P 换段那条路传具体 cid。
            //   2026-12-13: 链接带 ?p=N 时调用方只给得出序号, cid 在这里按 pages 换算。
            var resolvedCid = cid;
            if (resolvedCid <= 0 && _pendingPage > 0)
            {
                foreach (var page in detail.Pages)
                {
                    if (page.Page != _pendingPage) continue;
                    resolvedCid = page.Cid;
                    break;
                }
                // ★ 用完即清: 它只描述"这次打开要落在哪个 P"。留着的话, 用户之后手动
                //   切到别的 P 再触发一次重试(重试传 cid=0), 会被它拉回原来的 P。
                _pendingPage = 0;
            }
            _currentCid = resolvedCid > 0 ? resolvedCid : detail.Cid;
            _aid = detail.Aid;
            // 进度条悬停预览(2026-11-29): 与后面的取流**并行**去拉快照, 不 await、不挡起播;
            // 失败静默(没有预览而已)。用当前代次 gen, 换片后旧响应自动作废。
            _ = LoadVideoShotAsync(gen, ResolveShotAid(), _currentCid);
            _ownerMid = detail.OwnerMid;
            _ownerName = detail.Owner;
            UpdateUiFromDetail(detail);
            if (_isListenMode) UpdateListenPlayerInfo();
            // 上/下一个视频(2026-11-25): 详情到手、cid 已确定 ⇒ 这一条**真的打开了**, 记进历史。
            // ★ 放在这里而不是方法开头: 详情取不到 / 视频已删这些失败分支不该进历史。
            NoteHistoryOpened(PlayerHistoryEntry.ForVideo(
                _currentBvid, _currentCid, detail.Title, _bangumi));
            // 标签: 与字幕/相关视频同款, 后台取, 不挡起播(失败静默, 见 LoadVideoTagsAsync)
            _ = LoadVideoTagsAsync(gen, _currentBvid);
            // 合集数据在详情里就已经解析好了(见 ApiClient.GetVideoAsync), 这里零额外请求。
            // 放在 UpdateUiFromDetail 之后: 它要用刚设好的 _currentCid/_aid 来定位"当前是第几集"。
            // ★ 番剧(PGC)的分集表不在 view 接口里, 由选集页带进来(见 BuildBangumiSeason);
            //   这里统一成"先问番剧、没有再吃 ugc_season"。
            ApplySeason(ResolveSeasonForCurrentVideo(detail.Season));
            // 分P 同理, 零额外请求。放在 ApplySeason 之后: 两者抢的是同一块信息栏, 后写的赢。
            ApplyPages(detail.Pages);
            // 「播放顺序」(2026-12-06): 刷新播放全部面板的高亮/文案与入口显隐。
            // 放在 ApplySeason/ApplyPages 之后: 它们会按"是否播放全部会话"决定合集/分P 入口的显隐。
            ApplyPlayOrderUi();

            if (_currentCid <= 0)
            {
                ShowFail("无法获取视频 cid, 播放中止");
                if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
                return;
            }

            // ★ 评论标签可能在打开视频时按默认设置选中, 或从同稿件的上一分 P 保留下来。
            //   它已经处于选中态时 Checked 事件不会再触发, 新视频的评论就永远不加载 ——
            //   用户看到的就是"停在评论区、一片空白, 必须先点简介再点回来"(2026-10-30)。
            //   这里补一次(与取流并行, 不占起播时间)。
            WriteLibVLCDebug($"\n[Load] 详情就绪 aid={_aid} cid={_currentCid} tabComments={TabComments?.IsChecked}\n");
            if (_pendingFocusRpid > 0)
            {
                // 消息页「打开出处」带的定位目标: 确保切到评论页并做定位(评论列表/楼中楼)。
                // ★ 已经在评论 tab 时 Checked 不会再触发, 必须显式再拉一次 —— 否则新视频
                //   的评论根本没加载, 定位必然落空(用户看到的就是"没有高亮、要自己翻")。
                if (TabComments != null && TabComments.IsChecked != true)
                    TabComments.IsChecked = true;   // 触发 TabComments_Checked → LoadCommentsAsync
                else
                    _ = LoadCommentsAsync();
                _ = FocusPendingCommentAfterVideoReadyAsync();
            }
            else if (TabComments?.IsChecked == true)
            {
                _ = LoadCommentsAsync();
            }

            // ★ 片段查询**立刻发起, 与下面"取播放地址 / 合流下载"并行** ——
            // 起播**不等它**(服务端首包可能很慢); 回来得早才做开场空降,
            // 否则由 500ms 心跳补跳(见 BeforePlayApplySponsorAsync)。
            var sponsorTask = FetchSponsorSegmentsAsync();

            // ★ 播放器信息(字幕轨 + 章节)**并行发起**(2026-11-15 / 2026-11-21):
            //   用的是刚定下来的 cid, 且**不 await** —— 轨道列表/章节晚几秒到完全没关系
            //   (本来就该等画面出来), 绝不能挡在起播前面。
            //   传本代次 gen: 用户连点两个视频时, 慢的那个响应不能盖到新视频上。
            _ = LoadPlayerInfoAsync(gen);

            SetLoadingText("正在获取播放地址…");
            // 默认请求 1080P(qn=80), B 站会按登录态/大会员返回实际可用的清晰度
            var (playOk, playErr, main, backups, durMs, qualities, actualQn, audioUrl, remux,
                 lastPlayMs, lastPlayCid, _, _) =
                await Svc.Api.GetPlayUrlAsync(_currentBvid, _currentCid, _currentQn,
                    Svc.Settings.PreferredAudioTier, needFullQualityMenu: true);
            tPlayUrl = sw.ElapsedMilliseconds;
            if (_closing || gen != _loadGen) return;
            // 以前这里不判成败, 直接拿 main 往下走 —— 取不到地址时 main 是 null, 一路走到
            // BuildMedia(null) 才炸, 用户看到的是一句语焉不详的"打开失败"。
            // 现在把 API 层给的原因直接透出去(见 ApiClient.GetPlayUrlAsync 的说明)。
            if (!playOk && string.IsNullOrEmpty(main))
            {
                ShowFail(playErr ?? "获取播放地址失败, 请稍后重试");
                return;
            }
            _totalMs = durMs;
            UpdateTotalDurationText();
            // 章节通常比 playurl 先回来(它与字幕一起发, 不挡起播), 那时还不知道总时长,
            // 刻度画不出来。这里拿到 durMs 后补画一次(2026-11-21)。
            RenderChapterMarks();
            // ★ 菜单只增不减(2026-11-20): 与切档同一条规则 —— 本视频已经见过的档位
            //   不能被一次"只回了低档"的取流结果抹掉。换片时 ResetForNewMedia 已清空,
            //   所以这里不会把上一条视频的档位带过来。
            var mergedQualities = QualityMenuPolicy.Merge(_qualities, qualities);
            _qualities.Clear();
            _qualities.AddRange(mergedQualities);
            FillQualityMenu(actualQn);
            // 音质: 播放器不再提供切换入口(2026-11-14), 音轨偏好只在设置页选;
            // 取流时仍然把偏好带过去(见 GetPlayUrlAsync 的 PreferredAudioTier 参数)。

            // ---- 续播: 本机记录优先, 没有本机记录时用 playurl 返回的 B 站云端进度 ----
            // ★ 进度选择放在"取流成功"之后、起播之前: 这时 durMs 已知道, 可以过滤掉
            //   "太靠前"和"已经播到片尾"的无效进度。
            var resumePlan = Svc.PlaybackProgress.ChooseResume(
                _currentBvid, _currentCid, durMs, lastPlayMs, lastPlayCid, Svc.Settings.AutoResume);
            var resumeMs = resumePlan?.PosMs ?? 0;

            // ---- 极短片(≤60s / ≤8MB): 先合流成本地文件再播; 其余一律远端双流直接起播 ----
            // 顺序: 已缓存 -> 直接播本地; 没缓存 -> 2.5 秒内下完就播本地; 下不动 -> 回落远端 DASH。
            // ★ 2026-10-30: 阈值从"3 分钟 / 150MB"收到"1 分钟 / 8MB"。旧阈值下大多数
            //   短视频都要先整片下载, 起播被拖成 10~45 秒(用户报"加载慢/卡住")。
            //   实测 15.3MB 就要 3.6 秒, 所以 8MB 才是"等得起"的体量上限。
            //
            // ★ 只在播**第一个 P** 时才碰本地缓存(2026-10-11 加分P时补的):
            //   ShortVideoCache 的键只有 bvid, 不含 cid。多P 的短视频(每段都小于体积上限,
            //   比如一个视频切成几段 vlog)切到 P2 时会命中 P1 落盘的文件 —— 表现为
            //   "换了集还是上一段的内容"。长视频本来就超预算走不到这里,
            //   所以这个坑平时碰不到, 但短视频多P 一做分P 就会踩。
            //   与其给缓存 API 加 cid 参数(要动文件命名/清理/落盘三处), 不如认准"只缓存首 P"。
            //   ★ 2026-12-13: 改用解析后的 _currentCid 判定 —— 链接 ?p=2 时 cid 形参是 0,
            //     旧判据 `cid <= 0` 会把第 2 个 P 误当成首 P 去命中缓存。
            var isFirstPage = _currentCid == detail.Cid;
            var local = isFirstPage ? ShortVideoCache.TryGet(_currentBvid, actualQn) : null;
            if (local == null && isFirstPage && ShortVideoCache.WorthCaching(remux))
                local = await PrepareShortVideoAsync(remux!, actualQn);
            tRemux = sw.ElapsedMilliseconds;
            if (_closing || gen != _loadGen) return;

            string? url;
            string? playAudio;
            if (local != null)
            {
                url = local;
                playAudio = null;      // 本地合流是单文件源, 带 input-slave 等于给同一文件再挂一条音轨
            }
            else
            {
                url = main;
                if (string.IsNullOrEmpty(url) && backups.Count > 0) url = backups[0];
                playAudio = audioUrl;
            }
            if (string.IsNullOrEmpty(url))
            {
                ShowFail("无法获取播放地址(可能为大会员/付费视频), 请登录后重试");
                return;
            }

            SetLoadingText("正在缓冲视频…");

            // 记录要播放的 URL(诊断 + 重播时重建 Media 用)
            _lastPlayUrl = url;
            _lastAudioUrl = playAudio;
            // ★★★ 「听视频」存的必须是 **DASH 音轨地址(audioUrl)**, 不能存 playAudio。
            //   两者的区别正是"三分钟以下视频点听视频说没有音轨"的根因:
            //     短视频走**本地合流文件**那条路时 playAudio 是 null(单文件源不能挂 input-slave),
            //     但接口给的 DASH 音轨地址依然是好的、依然能单独播。
            //     以前这里写成 `= playAudio` ⇒ 短视频的 _listenAudioUrl 恒为 null ⇒
            //     点「听视频」直接报"这条视频没有可用的音轨"(2026-10-06 用户实测)。
            //   存 audioUrl 之后: 聆听态播纯音轨(省流量), 退出时用 _lastPlayUrl(本地文件)
            //   原样拼回 —— 两条路各用各的地址, 互不干扰。
            _listenAudioUrl = audioUrl;

            // ---- 播放地址保鲜(2026-11-14, issue #81) ----
            // B 站 playurl 签名实测只有约 2 小时有效期(URL 里的 deadline, Unix 秒),
            // 而"挂着听几个小时"必然跨过它。记下有效期与候选线路, 由进度心跳在到期前
            // 后台换一条新地址 —— 只换"将来重建用"的那一份, 当前在播的 input 一个字节不动。
            RememberPlayUrlFreshness(url, backups);
            _urlRefreshAttemptAt = 0;
            _playUrlRefreshedAt = 0;
            _errorRecoveryTried = false;
            _stallPolicy.Reset();
            WriteLibVLCDebug(
                $"\n[LoadVideo] bvid={_currentBvid} cid={_currentCid} qn={actualQn} url={url} audio={playAudio}\n");

            // 起播耗时诊断: 每段都是**本段耗时**(不是累计), 与 [Playing] 的 first-frame 对齐看
            WriteLibVLCDebug(
                $"\n[Timing] bvid={_currentBvid} detail={tDetail}ms " +
                $"playurl={tPlayUrl - tDetail}ms remux={tRemux - tPlayUrl}ms " +
                $"sponsor={tSponsor - tRemux}ms toPlay={sw.ElapsedMilliseconds}ms " +
                $"source={(local != null ? "local" : "remote")} qn={actualQn} " +
                $"cdnWait=0\n");

            // B站 CDN 对 Referer 和 User-Agent 有校验, 必须通过 Media 选项告诉 LibVLC;
            // DASH 流音视频分离, 用 input-slave 把音轨挂到视频流上一起播放。
            // ★ 「听视频」开着时(user 开着聆听态点了下一条视频)要直接起播**音轨单流** ——
            //   否则会先起视频流再被 EnterListenMode 切一次, 白拉一段视频数据、还多闪一次画面。
            //
            // ★★ 续播**不用** `:start-time`: 那个选项只作用于主视频流, 用 input-slave 挂进来的
            //   音轨仍然从 0 开始 ⇒ 音画不同步。改走项目里已经验证过的
            //   `_resumeAfterSwitchMs`(Playing 事件里统一 seek + 看门狗), 远端/本地两条路都适用。
            // ★★★ 2026-11-19(issue #93): 这里必须**无条件赋值**(而不是 `if (resumeMs > 0)`)。
            //   换片时若新片没有续播计划, 旧值会留在字段里, 被新片的 Playing 事件当成续播目标 ——
            //   轻则"播放记录对不上", 重则 seek 到新片长度之外 → 假 EOF → 「已播完」。
            // ★ 用接口时长先判一次"这个位置还值不值得续": 不然 Toast 会说"已从 xx 继续播放",
            //   实际 Playing 里又因为片尾/越界被跳过 —— 用户看到的位置与提示对不上。
            var resumeValid = resumePlan != null && resumeMs > 0 &&
                              ResumePolicy.IsResumable(resumeMs, durMs);
            _resumeAfterSwitchMs = resumeValid ? resumeMs : 0;

            // 片段数据: 只落地"已经回来"的结果 —— 绝不为它推迟起播(见 BeforePlayApplySponsorAsync)。
            // 放在续播赋值之后: 开场空降(片段盖住 0 秒)与"续播计划"互斥, 续播优先。
            await BeforePlayApplySponsorAsync(sponsorTask);
            tSponsor = sw.ElapsedMilliseconds;
            if (_closing || gen != _loadGen) return;

            if (resumePlan != null)
                WriteLibVLCDebug(
                    $"[Resume] plan pos={resumeMs}ms source={resumePlan.Source} dur={durMs}ms " +
                    $"valid={resumeValid}\n");
            var started = false;
            if (_isListenMode && !string.IsNullOrEmpty(_listenAudioUrl))
            {
                _listenResumeMs = 0;
                ShowLoading("正在切换到听视频…");
                started = PlayMedia(BuildMedia(_listenAudioUrl!, null));
            }
            else
            {
                // ★ 聆听态开着但这一片**取不到独立音轨**(本地合流是单文件源): 退回整路播放,
                //   并把聆听态收掉 —— 否则遮罩会说"正在聆听"而实际在播视频, 自相矛盾。
                if (_isListenMode)
                {
                    _isListenMode = false;
                    ApplyListenMode(false);
                }
                started = PlayMedia(BuildMedia(url, playAudio));
            }
            if (started && resumeValid)
            {
                var prefix = resumePlan!.Source == ResumeSource.Cloud ? "已从 B 站进度 " : "已从上次进度 ";
                Svc.Toast.Show(prefix + FormatClock(TimeSpan.FromMilliseconds(resumeMs)) + " 继续播放");
            }
            UpdateListenButtonState();
            // 加载弹幕 + 查询点赞/关注/收藏状态(用于按钮状态切换)
            _ = LoadDanmakuAsync(_currentCid);
            _ = RefreshLikeStateAsync();
            _ = RefreshFollowStateAsync();
            _ = RefreshFavStateAsync();
            _ = RefreshWatchLaterStateAsync();
        }
        catch (Exception ex)
        {
            if (!_closing && gen == _loadGen)
            {
                ShowFail("加载失败: " + ex.Message);
                if (IsRestoringInfoScrollForCurrentVideo) QueueInfoScrollRestore(allowMoreRelated: false);
            }
        }
        finally
        {
            // ★ 只有"还是当前这一代"才有资格清闸门: 被新加载顶掉的旧任务清掉的话,
            //   闸门会在新任务还在飞的时候谎报空闲, OnLoaded 又会叠一条进来。
            if (gen == _loadGen) _loadRunning = false;
        }
    }

    /// <summary>
    /// 播一个 Media, 并**立刻释放我们自己那一份引用**。
    ///
    /// ★ 为什么必须释放: `MediaPlayer.Play(media)` 内部会 `set_media` —— 播放器**自己**已经
    ///   retain 了一份, 所以 Play 之后我们这份就可以放掉, 播放不受任何影响
    ///   (LibVLCSharp 官方示例就是 `using (var media = ...) mp.Play(media)`)。
    ///
    /// 反过来, 如果我们不释放, 这个 `libvlc_media_t` 就**永远**留着 —— 它握着解复用解析出来的
    /// 东西(本地 MP4 的样本表、网络流的 track / metadata), 而且全是**原生内存**,
    /// .NET 的 GC 一点都管不到。表现就是: 每看一个视频涨一块、关掉也不回落
    /// (2026-09-27 用户报的内存问题里就有这一份)。
    ///
    /// 之前 6 个播放点全都是 `_mp.Play(new Media(...))` 直接把 Media 丢掉, 一个都没释放。
    /// </summary>
    private bool PlayMedia(Media media)
    {
        try
        {
            // ★ 2026-11-22(issue #119): 所有新 input 都从这里走, 软解开关只在这一处加。
            //   用**媒体级**选项而不是进程级 `--avcodec-hw`: ① 不需要重启应用;
            //   ② 画面冻结自愈可以在运行中把后续 Media 切成软解, 不必重建 LibVLC 实例。
            //   ★ aout 选项不能走媒体级(见 VlcCore.PrepareForNewPlayer), 但解码器是 input
            //     的子对象, 会继承 Media 上的选项 —— 这条路径与 `:demux` / `:network-caching`
            //     同类; 交付前需用探针复核原生日志确实从 D3D11VA 切到软件解码。
            // ★★★ 2026-12-16(issue #185): 软解还必须给 FFmpeg 的**帧级解码线程**封顶。
            //   只关硬解不封线程时, FFmpeg 会按核数开满 worker(16 逻辑核实测 10 个),
            //   每个 worker 都握着待输出帧, 叠加 HEVC 的 DPB 占用会瞬间吃光 LibVLC 固定
            //   大小的 picture_pool → 全部卡在 vout_GetPicture → 画面冻结且 input 线程永不退出
            //   (详见 SoftwareDecodePolicy)。上限取 2~4 条, 与真实占满画面池的 10 条相比仍有余量。
            if (PlaybackCompatibility.ShouldDisableHardwareDecoding)
            {
                foreach (var opt in SoftwareDecodePolicy.MediaOptions(true, Environment.ProcessorCount))
                {
                    try { media.AddOption(opt); } catch { /* 选项加不上就按原样播 */ }
                }
            }
            // ★ 2026-11-19(issue #88): 每次起一条新 input 都换代次。
            //   旧 input 排队中的 Playing/EndReached/TimeChanged 会因为这个比对失败被丢弃,
            //   不会再把"上一条播完了/上一条的时间"写到新片身上。
            _mediaEpoch++;
            // 首帧计时只用于诊断日志: 每次起播(含切清晰度/重播/直播)都会重置。
            // 新 input 起来后, 上一轮还在静默期里排队的 seek 目标已经过时(2026-12-15)。
            _queuedSeekMs = -1;
            _queuedSeekQuietUntil = 0;
            _playWatch = Stopwatch.StartNew();
            var ok = _mp.Play(media);
            if (!ok) _playWatch = null;   // 没播起来就别留一个永远等不到 Playing 的计时器
            return ok;
        }
        finally
        {
            try { media.Dispose(); } catch { /* 播放器持有它自己那份引用, 这里失败不影响播放 */ }
        }
    }

    /// <summary>
    /// 喂给 LibVLC 的 UA。B 站 CDN 会校验, 用浏览器 UA 最稳;
    /// 点播/直播/重播都必须带上同一份, 所以提出来共用。
    /// </summary>
    private const string PlayerUserAgent = HttpDefaults.UserAgent;

    /// <summary>
    /// 构造带 CDN 头的 Media。url 既可能是在线地址(DASH 视频流 / durl 单流), 也可能是
    /// 本地文件(离线缓存、或短视频的本地合流缓存)。
    /// DASH 流音视频分离, 用 input-slave 挂音轨; 单文件源(durl 合流 / 本地文件)传 null。
    ///
    /// ★★ 这里顺带决定两件事(2026-10-17 播放器手术):
    ///   ① demuxer —— **走 BuildMedia 的源统一用 avformat**(见下方 2026-11-05 的尾部修复);
    ///   ② <see cref="_isReliableSeekSource"/> —— 有没有挂 input-slave 就是判据。
    /// 两条都只在这里设置一次, 别处不要再改(漏一处就会让看门狗按错的类型兜底)。
    ///
    /// 本地路径必须走 FromPath: `new Uri("C:\...\x.mp4")` 会把盘符当成协议名, 抛 UriFormatException。
    /// </summary>
    private Media BuildMedia(string url, string? audioUrl, long startMs = 0)
    {
        // ★ issue #67: 远端流的 URL 换成"本地回放缓存代理"(本地文件/直播不经过这里)。
        //   代理把 libVLC 拉过的字节 tee 到磁盘, 回退到已看过位置时直接命中本地, 不再回源。
        //   本地文件走 FromPath, 不能也不必经过代理; 直播走 PlayLive, 不经过本方法。
        var mediaUrl = url;
        var mediaAudio = audioUrl;
        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            mediaUrl = TryRegisterPlayCacheUrl(url) ?? url;
            if (!string.IsNullOrEmpty(audioUrl) &&
                audioUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                mediaAudio = TryRegisterPlayCacheUrl(audioUrl) ?? audioUrl;
        }

        // B站 CDN 校验 Referer 和 User-Agent
        var options = new List<string>
        {
            ":http-referrer=https://www.bilibili.com/",
            ":http-user-agent=" + PlayerUserAgent,
            // ★★★ 2026-11-14(issue #81): 长连接被 CDN 静默掐断后自己重连。
            //   VLC 3 的 http access **默认不重连**(libhttp_plugin 里这个选项默认关),
            //   连接一断读线程就永久阻塞 —— 表现就是"正在缓冲"卡死, 而且因为 access 没
            //   报错, EncounteredError 也不会来, 上层连失败提示都拿不到。
            //   ★ 对 DASH 同样有效: `:demux=avformat` 解析到的是 VLC 的 avcodec 模块
            //     (shortcut=avformat, 已用 libvlc 3.0.24 原生日志实测确认), 它的 AVIO
            //     桥仍然走 VLC 的 access, 不是 ffmpeg 自己的 http。
            //   ★ 它只是"第一道保险": 真正静默(没有 RST)的断流它也无能为力,
            //     兜底由 UpdateStallDetector 的卡顿自愈负责。
            ":http-reconnect"
        };

        // ★★ 2026-11-05: 重建 Media 追 seek 目标时, 用 **:start-time** 让解复用器
        //   在 open 阶段直接定位。相比"起播后再设一次 Time", 它不会撞上 "input 还没稳定
        //   就二次 seek" 的窗口 —— 实测(探针 bd-probe-seekmode)起播即落在目标附近且继续推进。
        //   只对网络流加; 本地文件的重建走原来的 Playing 后设 Time。
        if (startMs > 0 && url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            options.Add(":start-time=" +
                        (startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));

        // ★★★ 2026-10-17 播放器手术第 3 步: 统一 demuxer(2026-11-05 起所有源都用 avformat)。
        //
        //   【无音轨 ⇒ 单文件源】: 加 :demux=avformat。
        //     实测(探针 bd-probe-muxed2): 合流单流配 avformat, 来回 7 跳全部准确
        //     (偏差 0.9~2.2s)且画面持续推进; 不加则落点准但**跳完冻住**(推进 0ms)。
        //
        //   【DASH 双流 / 聆听音轨】: ★★★ 2026-11-05 起**也加** `:demux=avformat`。
        //     这是"播到片尾最后几秒没声音"的真正修复:
        //       · libvlc 自带的 mp4 demux 对 B 站这种 fMP4 有 bug —— **最后一整个分片
        //         (sidx 的最后一段, 约 1.5~2.4s)根本读不出来**, 到分片边界就 EndReached。
        //         实测 42s 的短片在 39.6s 结束、22 分钟的长片在 1315.5s 结束, 结尾
        //         恰好是最后一段的长度; 而且 seek 进最后一段也一样结束(不是网络问题)。
        //       · 换 avformat 后同一片源播到 1317.2s/1317.4s(只差 0.2s 的解码尾),
        //         音轨与画面对齐, 片尾不再静音、进度条也能正常走满。
        //     历史注释里"带 input-slave 加 avformat 会 seek 后 Ended"是 3.0.20 + 同进程
        //     连开多个 LibVLC 的污染结论(bd-probe-muxed5 已平反)。当前 3.0.24 实测:
        //     双流 + avformat 连续 6 次远跳(90/10/55/5/80/30%)全部存活、落点 1~2s,
        //     43s/22min 的 H.264 与 HEVC 都验过。故不再区分, 统一走 avformat。
        //
        //   ★ 判据 `isListenAudio` 仍保留: 它只用于决定"这条 url 是音轨单流",
        //     不参与 demuxer 选择; 保留它可读性更好, 也方便以后单独调聆听态。
        var isListenAudio = _isListenMode &&
                            string.Equals(url, _listenAudioUrl, StringComparison.Ordinal);
        options.Add(":demux=avformat");
        if (string.IsNullOrEmpty(audioUrl) && !isListenAudio)
        {
            // 单文件源: 没有 slave, seek 一发即准
            _isReliableSeekSource = true;
        }
        else
        {
            // DASH 双流 / 聆听音轨单流: 远端分片 fMP4, 仍按"不可靠"处理
            // (保留看门狗 + 重建兜底; avformat 只是把落点从"掉回开头"改善到 1~2s)
            _isReliableSeekSource = false;
            if (!string.IsNullOrEmpty(audioUrl))
                options.Add(":input-slave=" + mediaAudio);
        }

        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var local = new Media(_libVLC, url, FromType.FromPath);
            foreach (var o in options) local.AddOption(o);
            return local;
        }

        // 起播缓冲(2026-10-30 新增, 设置页「起播缓冲」): 只加给网络流。
        // ★ 用**媒体级**选项而不是重建 LibVLC: 全局实例是进程单例, 改它等于要重启内核;
        //   媒体级选项下一条视频就生效, 且能各走各的(直播也一样)。
        // ★ 2026-11-01: 值不再直接取用户设置 —— 统一走 BufferPolicy(自动/手动两档),
        //   直播/自动档的规则见 Services/BufferPolicy.cs。
        var isShortVideo = _totalMs > 0 && _totalMs <= 60_000;
        // ★ 2026-11-14(issue #81): 「听视频」单独一档 —— 以前它因为 audioUrl==null 被
        //   当成 VodSingle, 自动档在带宽富余时只给 500ms 预读, 挂着听几小时时一碰抖动
        //   就 underrun(用户的报告正是"听视频时更容易卡")。音频的 2 秒缓存只有几十 KB。
        var kind = isListenAudio ? BufferMediaKind.ListenAudio
                 : string.IsNullOrEmpty(audioUrl) ? BufferMediaKind.VodSingle
                 : BufferMediaKind.VodDash;
        var cachingMs = BufferPolicy.Resolve(kind, url, isShortVideo,
            Svc.Settings.NetworkCachingMs, Svc.Settings.AutoBufferPolicy);
        WriteLibVLCDebug($"[BufferPolicy] kind={kind} short={isShortVideo} nc={cachingMs}ms " +
                         $"auto={Svc.Settings.AutoBufferPolicy}\n");
        options.Add(":network-caching=" + cachingMs);
        return new Media(_libVLC, new Uri(mediaUrl), options.ToArray());
    }

    /// <summary>
    /// 把一条远端流交给播放缓存代理, 返回代理 URL; 不可用返回 null(调用方回退直连)。
    ///
    /// ★ 每窗口只尝试创建一次会话: 服务被禁用(环境变量 / 监听起不来)时 CreateSession 返回 null,
    ///   之后不再反复尝试, 也不会重复刷日志。
    /// ★ 缓存键是**原始 URL**, 所以同一 URL 的重建(含 :start-time 重跳)会复用同一份缓存。
    /// </summary>
    private string? TryRegisterPlayCacheUrl(string url)
    {
        try
        {
            if (_playCacheSession == null && !_playCacheSessionTried)
            {
                _playCacheSessionTried = true;
                _playCacheSession = PlaybackCacheService.Instance.CreateSession();
                WriteLibVLCDebug(_playCacheSession != null
                    ? "[PlayCache] 会话已建立(远端流走本地回放缓存)\n"
                    : "[PlayCache] 未启用(回退直连)\n");
            }
            return _playCacheSession?.Register(url);
        }
        catch (Exception ex)
        {
            _playCacheSessionTried = true;
            WriteLibVLCDebug("[PlayCache] 注册失败(回退直连): " + ex.Message + "\n");
            return null;
        }
    }

    // ------------------------------------------------------------ 短视频本地合流(边播边下)

    /// <summary>后台合流任务。换片/切清晰度/关窗都要取消它 —— 否则会白下几十兆, 还可能把旧片写进新键</summary>
    private CancellationTokenSource? _remuxCts;

    /// <summary>
    /// 本会话里"下载超时过"的 bvid —— 不再为它尝试本地合流。
    ///
    /// ★ 为什么需要: 2.5 秒预算到点后回落到远端起播, 但**下一次再点开同一个视频**又会
    ///   从头等 2.5 秒。记下来之后, 本会话内直接流式起播, 用户不会再看到第二次转圈。
    ///   不持久化: 换网络/重启后值得重新试一次。
    /// </summary>
    private readonly HashSet<string> _remuxSlow = new(StringComparer.Ordinal);

    /// <summary>
    /// 合流任务的"代次"。换片/切清晰度都要作废上一次的在飞任务 ——
    /// 直接比字段(比如"cid 还一样吗")容易漏(切清晰度时 cid 是不变的), 用单调递增的代次最省心。
    /// </summary>
    private int _remuxGen;

    /// <summary>
    /// 加载代次。换片 / 换分P 只要再次进入 <see cref="LoadVideoAsync"/>, 代次就 +1 ——
    /// 上一次还在飞的加载回来时必须立刻作废, 否则会把旧视频的详情/地址/本地文件灌进新视频
    /// (表现是"换片后标题对了、画面还是上一条")。
    /// ★ 与 _remuxGen 同款, 但管的是**整条加载链**, 不只是合流任务。
    /// </summary>
    private int _loadGen;

    /// <summary>
    /// 是否有一次 LoadVideoAsync 正在飞。
    /// ★ 用来挡住 OnLoaded 的重复启动: 新窗口第一次打开时 PlayerService 先调 PlayVideo,
    ///   Loaded 事件随后才到 —— 没有这个闸门就会跑两遍详情/取流/测速, 甚至
    ///   "先远端起播、下完再切本地"二次重启(2026-10-30 起播慢的隐藏原因之一)。
    /// </summary>
    private bool _loadRunning;

    /// <summary>
    /// 本次 <see cref="PlayMedia"/> 到首帧(Playing)的计时器, 只用于 [Timing] 诊断日志。
    /// 打完即置空, 避免 seek 后重复的 Playing 事件把首帧耗时刷成无意义的数。
    /// </summary>
    private Stopwatch? _playWatch;

    /// <summary>
    /// 短视频: 下载两路并合流成本地文件, 期间在加载遮罩上显示进度。
    /// 返回合流好的本地路径; 失败 / 超时 / 被取消返回 null(调用方回落到远端 DASH)。
    ///
    /// 为什么是"下完再播"(用户 2026-09-25 选定):
    ///   前一版是"边播边下、就绪后换源"。换源那一下真机上暴露了两个问题 —— 跳转后画面花屏、
    ///   音轨不同步(根因见 DashRemuxer 里 mfhd 序列号那条)。下完再播从头到尾都是**同一个输入**,
    ///   没有换源这一步, 问题面小得多。
    ///
    /// ★ 2026-10-30 收窄: 只有"≤60 秒 且 ≤8MB"的极短片会走到这里, 且总预算 2.5 秒。
    ///   旧版对所有 ≤3 分钟的视频都先整片下载(45 秒上限), 起播被拖成 10~45 秒。
    ///
    /// 进度是"两路已下字节 / 按码率估算的总字节": 估算值来自接口的 bandwidth, 与实际有偏差,
    /// 所以到 100% 之后还可能要等一下合流(那步是纯内存拷贝, 很快)。
    /// </summary>
    private async Task<string?> PrepareShortVideoAsync(DashStreams spec, int qn)
    {
        // 本会话已经为它白等过 2.5 秒 ⇒ 直接流式起播, 不再重试。
        // ★ 必须放在创建 CTS / 清遮罩文案之前: 早退不该留下一个没人用的 CTS。
        var bvid = _currentBvid;  // 别在后台线程上读字段: 先取到本地变量
        if (_remuxSlow.Contains(bvid)) return null;

        CancelRemuxPrefetch();
        var cts = new CancellationTokenSource();
        _remuxCts = cts;
        var gen = _remuxGen;      // CancelRemuxPrefetch 里已经自增过, 这就是"本次任务"的代次

        SetLoadingText("正在准备高清播放…");
        try
        {
            // Progress<T> 在创建它的线程(UI 线程)上回调, 所以这里可以直接碰控件
            var progress = new Progress<double>(p =>
            {
                if (_closing || gen != _remuxGen) return;
                SetLoadingText(p > 0
                    ? $"正在下载高清视频 {p * 100:0}%"
                    : "正在准备高清播放…");
            });

            var result = await ShortVideoCache.PrepareAsync(bvid, qn, spec, cts.Token, progress);
            // 期间用户可能已经换片/切清晰度/关窗: 代次变了就丢掉这次结果
            if (_closing || gen != _remuxGen) return null;
            if (result.TimedOut) _remuxSlow.Add(bvid);
            if (result.Path == null) SetLoadingText("正在缓冲视频…");   // 合流没成 -> 走远端, 文案还原
            return result.Path;
        }
        finally
        {
            if (ReferenceEquals(_remuxCts, cts))
            {
                _remuxCts = null;
                cts.Dispose();
            }
        }
    }

    /// <summary>
    /// 取消正在进行的合流任务(换片 / 切清晰度 / 关窗都调它)。
    /// 用单调递增的代次作废在飞任务: 只比"cid 还是不是同一个"会漏 —— 切清晰度时 cid 不变。
    /// </summary>
    private void CancelRemuxPrefetch()
    {
        _remuxGen++;
        try { _remuxCts?.Cancel(); } catch { /* 已经结束 */ }
        _remuxCts?.Dispose();
        _remuxCts = null;
    }

    /// <summary>
    /// 当前分P 挂在标题后面的后缀, 如 <c>" - P12 S05E08 收获"</c>。
    /// 不是多P 视频、或当前 cid 在 pages 里定位不上, 都返回空串(标题一个字不动)。
    /// </summary>
    private string CurrentPageSuffix(VideoDetail detail)
    {
        if (detail.Pages.Count <= 1 || _currentCid <= 0) return "";
        foreach (var p in detail.Pages)
            if (p.Cid == _currentCid)
                return $" - P{p.Page} {p.DisplayTitle}";
        return "";
    }

    private void UpdateUiFromDetail(VideoDetail detail)
    {
        // ★ 多P 时标题后面挂上"当前这一段"(2026-10-11):
        //   40 段的纪录片每段标题都一样("克拉克son's农场 1-5季"), 不标出来用户根本分不清
        //   自己在第几段, 切窗口(Alt-Tab)回来也是一脸茫然。官方网页版同样在标题里带 part。
        //   单P 视频一个字符都不多写。
        var pageSuffix = CurrentPageSuffix(detail);
        var displayTitle = detail.Title + pageSuffix;

        TitleText.Text = displayTitle;
        Title = displayTitle + " - BiliDesk";
        // ★ _videoTitle 保持**不含分P**: 它是要往历史/上报里写的视频名, 那是稿件的标题,
        //   不是"我现在看到第几段"。混进去会让同一稿件在历史里出现几十条重名记录。
        _videoTitle = detail.Title;
        VideoTitleText.Text = displayTitle;
        ViewCountText.Text = VideoItem.FormatCount(detail.ViewCount);
        DanmakuCountText.Text = VideoItem.FormatCount(detail.DanmakuCount);
        // 「评论」tab 的小标签: 数字来自 view 接口的 stat.reply, 与详情同一次请求
        UpdateCommentCountBadge(detail.ReplyCount);
        PubDateText.Text = detail.Pubdate > 0
            ? DateTimeOffset.FromUnixTimeSeconds(detail.Pubdate).LocalDateTime.ToString("yyyy-MM-dd")
            : "";
        // 「N 人正在看」(2026-12-06): 发布日期右侧的实时在线人数 —— 起表并立即首拉一次。
        // 放在这里(_currentCid/_aid 已就绪)而不是 LoadVideoAsync 开头: 首拉要用真实 cid。
        RestartOnlineViewers();
        UpNameText.Text = string.IsNullOrEmpty(detail.Owner) ? "UP 主" : detail.Owner;
        // 第二行: 粉丝数 · 总获赞数(2026-12-13 用户要求, 原先是「UP 主 mid: xxx」)。
        // ★ 先清空再请求: 换片瞬间不能挂着上一位 UP 的数字, 新数据由 LoadUpStatsAsync 回填。
        UpDescText.Text = "";
        _ = LoadUpStatsAsync(detail.OwnerMid);
        DescText.Text = string.IsNullOrEmpty(detail.Desc) ? "这个 UP 主很懒, 什么都没写~" : detail.Desc;
        // ★ 换片 ⇒ 折叠态必须复位: 否则在 A 片点开简介, 换到 B 片时它是展开的,
        //   而 B 片简介很短 —— 展开按钮又不显示, 用户会以为"按钮坏了"。
        _descExpanded = false;
        // 宽度可能还没变(信息栏列宽只在软件缩放变化时才变), SizeChanged 这次不会触发, 得主动判一次
        UpdateDescFold();

        // 相关视频: 与详情一起取, 走后台, 不挡起播(见 LoadRelatedAsync 的代次闸门)
        _ = LoadRelatedAsync(detail.Bvid);

        UpdateButtonState();
        // 切换视频时重置各操作按钮状态(随后的异步查询会刷新为真实值)
        _isLiked = false;
        _isFollowed = false;
        // ★ 投币态**不能**取自详情(那个字段根本不存在, 见 GetCoinCountAsync 的说明),
        //   这里先复位, 真实值由随后的 RefreshCoinStateAsync 异步补上。
        _isCoined = false;
        // 计数直接来自详情(view 接口的 stat), 比旧的"点赞/投币/收藏"三个字信息量大
        _likeCount = detail.LikeCount;
        _coinCount = detail.CoinCount;
        _favCount = detail.FavoriteCount;
        UpdateActionCounts();
        SetFavorited(false);
        // 与点赞同款: 详情带不来"本人是否投过币", 换片后单独查一次, 否则投币键恒灰
        _ = RefreshCoinStateAsync();
        // 「稍后再看」的点亮态不在这里复位 —— 它统一在 ResetForNewMedia 里清,
        // 因为直播/本地文件那两条路根本不会走到这里。
        UpdateFollowButton();
        // UP 主头像优先用 owner.face(之前误用了视频封面)
        _ownerFace = detail.OwnerFace ?? "";
        _ = LoadUpAvatarAsync(_ownerFace);
        // 视频封面: 「听视频」聆听态要拿它当视觉锚点(一眼知道在听什么)。
        // 顺手记下来, 不必等用户点了聆听再去请求详情接口。
        _coverUrl = detail.Pic ?? "";
        if (_isListenMode)
        {
            if (ListenOverlayTitle != null) ListenOverlayTitle.Text = detail.Title;
            LoadListenCover(_coverUrl);
        }

        // 本机观看历史已移除, 这里不再写本地记录。
        // 观看记录仍然会上报到云端 —— 见下方的 Svc.HistorySync。ReportAsync。
    }

    private async Task LoadUpAvatarAsync(string url)
    {
        // ★★★ 代次闸(2026-12-10 修"有些 UP 主头像不显示"):
        //   这里以前比对的是 _mediaEpoch。它在每次 PlayMedia 起新 input 时都会 +1,
        //   包括**本条视频自己的首次起播** —— 头像下载与取流是并行的, 起播快一点点,
        //   慢到的头像就被当成"上一条的"丢掉了; 只有磁盘缓存已命中、秒回的头像才稳赢。
        //   现在改用只随"头像目标变了"(发起新加载 / 换片源)推进的 _upAvatarGen。
        var gen = ++_upAvatarGen;
        // ★ 先清掉上一条视频的头像位图: 新片没有头像(url 为空)或加载失败时,
        //   播完页会继续贴上一张 —— 那是**别人**的脸(与"换片残留"同一类 bug)。
        _upAvatarBitmap = null;
        if (string.IsNullOrEmpty(url))
        {
            // 新片没有头像: 信息栏也得从上一张换回兜底人形图标, 不能留着别人的脸。
            UpAvatarBox.Background = (Brush)FindResource("AccentSoftFillBrush");
            UpAvatarFallback.Visibility = Visibility.Visible;
            return;
        }
        // 头像只有 40px 显示, 按小尺寸解码省内存
        var img = await CoverLoader.LoadAsync(url, 80);
        if (img == null) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_closing || gen != _upAvatarGen) return;
            var brush = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            UpAvatarBox.Background = brush;
            UpAvatarFallback.Visibility = Visibility.Collapsed;
            // 播完页那枚 44px 圆框复用同一份位图, 不重复下载/解码(见 PlayerWindow.EndPage.cs)
            _upAvatarBitmap = img;
            if (_endPageVisible) ApplyEndUpAvatar(img);
        });
    }

    /// <summary>
    /// 拉取当前 UP 主的粉丝数与总获赞数, 写进信息栏第二行(2026-12-13)。
    ///
    /// ★ 代次闸: 换片/进直播/开本地文件都会让 <see cref="_upStatsGen"/> 前进, 慢到的响应直接丢掉 ——
    ///   否则上一条视频的粉丝数会写在新片上(直播/本地文件那两条路根本不发请求, 最容易被覆盖)。
    /// ★ 失败静默留空: 这是补充信息, 不值得弹 Toast; 也**不回退显示 mid**
    ///   (用户明确要求 UID 区域改显示粉丝/获赞)。
    /// ★ 文案用 FormatCount: 与播放量/点赞数同一套「4.1万」口径。
    /// </summary>
    private async Task LoadUpStatsAsync(long mid)
    {
        var gen = ++_upStatsGen;
        if (mid <= 0) return;

        var (ok, _, follower, likes) = await Svc.Api.GetUpCardStatsAsync(mid);
        if (_closing || gen != _upStatsGen) return;
        if (!ok) return;
        // 两个都是 0 说明这条响应没有有效数据(风控/空壳), 宁可留空也不写「0粉丝 · 0获赞」——
        // 那会被读成"这个 UP 主没有粉丝", 比不显示更糟。
        if (follower <= 0 && likes <= 0) return;

        UpDescText.Text = VideoItem.FormatCount(follower) + "粉丝 · "
                        + VideoItem.FormatCount(likes) + "获赞";
    }

    private void ShowFail(string msg)
    {
        HideLoading();
        FailOverlay.Visibility = Visibility.Visible;
        FailText.Text = msg;
    }

    // ------------------------------------------------------------ 加载遮罩(含颜文字彩蛋)

    // 颜文字轮换的间隔。700ms 一换: 比一次典型的网络请求慢半拍, 像是"陪伴"而不是"闪烁"。
    private const int KaomojiIntervalMs = 700;
    private static readonly string[] KaomojiList =
    {
        "(´･ω･`)", "(･ω･)つ", "ヾ(≧▽≦*)o", "(๑•̀ㅂ•́)و✧", "(っ•̀ω•́)っ", "┌(・。・)┘♪"
    };
    private DispatcherTimer? _kaomojiTimer;
    private int _kaomojiIndex;

    /// <summary>
    /// 遮罩的淡入/淡出代次。
    /// 用途: 淡出动画跑完时, 如果这期间又被 ShowLoading 重新叫起(seek 卡顿反复触发就会),
    /// 不能再把遮罩藏掉 —— 用代次比对即可判断"我这一层还是不是当前的"。
    /// </summary>
    private int _loadingGen;

    /// <summary>遮罩淡入时长</summary>
    private const int LoadingFadeInMs = 130;

    /// <summary>遮罩淡出时长。比淡入稍长: 收起时慢一点, 画面过渡更自然。</summary>
    private const int LoadingFadeOutMs = 170;

    /// <summary>显示加载遮罩(顺带启动颜文字轮换)。加载遮罩统一从这里走, 不要直接碰 Visibility</summary>
    private void ShowLoading(string message)
    {
        if (_closing || LoadingOverlay == null) return;
        _loadingGen++;
        LoadingText.Text = message;

        if (LoadingOverlay.Visibility != Visibility.Visible)
        {
            // 首次显示: 基准值设 0, 再淡到 1 —— 别"啪"地糊一层黑上来
            LoadingOverlay.Opacity = 0;
            LoadingOverlay.Visibility = Visibility.Visible;
        }

        // 取"当前透明度"(挂了动画时拿到的是动画值)。已经在 1 上就不重播,
        // 否则每次换文案("获取视频信息"→"获取播放地址")都会闪一下。
        var from = LoadingOverlay.Opacity;
        if (from < 1)
        {
            LoadingOverlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(LoadingFadeInMs))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }

        StartKaomoji();
    }

    /// <summary>遮罩已经可见、只是换个文案(比如"获取视频信息"→"获取播放地址")</summary>
    private void SetLoadingText(string message)
    {
        if (_closing) return;
        LoadingText.Text = message;
        StartKaomoji();
    }

    /// <summary>收起加载遮罩(淡出)。所有收起路径都必须走这里</summary>
    private void HideLoading()
    {
        _kaomojiTimer?.Stop();
        _kaomojiTimer = null;

        if (_closing || LoadingOverlay == null) return;
        if (LoadingOverlay.Visibility != Visibility.Visible) return;

        var gen = ++_loadingGen;
        var from = LoadingOverlay.Opacity;
        if (from <= 0.001)
        {
            FinishHideLoading();
            return;
        }

        var fade = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(LoadingFadeOutMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            // 淡出期间又被 ShowLoading 接管(卡顿反复触发时会遇到) -> 不能藏
            if (_closing || gen != _loadingGen) return;
            FinishHideLoading();
        };
        LoadingOverlay.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>真正把遮罩藏起来(同时把基准透明度归零, 下次显示才能从 0 淡入)</summary>
    private void FinishHideLoading()
    {
        LoadingOverlay.BeginAnimation(OpacityProperty, null);
        LoadingOverlay.Opacity = 0;
        LoadingOverlay.Visibility = Visibility.Collapsed;
    }

    /// <summary>颜文字轮播。定时器常驻到遮罩收起为止, 避免每次 ShowLoading 都新建</summary>
    private void StartKaomoji()
    {
        if (_kaomojiTimer != null) return;
        LoadingKaomoji.Text = KaomojiList[_kaomojiIndex % KaomojiList.Length];
        _kaomojiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(KaomojiIntervalMs) };
        _kaomojiTimer.Tick += (_, _) =>
        {
            if (_closing || LoadingOverlay.Visibility != Visibility.Visible)
            {
                HideLoading();
                return;
            }
            _kaomojiIndex++;
            LoadingKaomoji.Text = KaomojiList[_kaomojiIndex % KaomojiList.Length];
        };
        _kaomojiTimer.Start();
    }

    // ------------------------------------------------------------ 播放控制

}
