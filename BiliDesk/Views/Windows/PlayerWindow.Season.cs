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
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 视频合集

    /// <summary>
    /// 当前正在播的那一集(不在任何合集里时为 null)。
    /// 用来给面板里的条目打"就是这条"的标, 也是判断"要不要为切集重置进度"的依据。
    /// </summary>
    private SeasonEpisode? _currentSeasonEpisode;

    /// <summary>
    /// 当前视频有没有合集(有才显示「合集」入口)。
    /// 单独一个 bool 而不是判 <c>_currentSeasonEpisode != null</c>: 入口是否出现只取决于
    /// "这个视频属于合集吗", 而 _currentSeasonEpisode 还可能因为定位不上(合集里有一条
    /// bvid/cid/aid 都对不上的脏数据)而暂时为 null —— 那种情况下面板仍该能打开。
    /// </summary>
    private bool _hasSeason;

    /// <summary>当前视频的合集(没有则 null)。面板的数据源, 也是"换片后要不要重灌列表"的依据</summary>
    private SeasonInfo? _season;

    /// <summary>
    /// "正在为切集换片"的闸门。合集列表是 ListBox, 连点两集会连续触发两次 SelectionChanged ——
    /// 不挡住就是两个 LoadVideoAsync 并发, 后回来的那个覆盖前一个, 表现是"点了 A 却播了 B"。
    /// </summary>
    private bool _switchingSeasonEpisode;

    /// <summary>
    /// 合集面板是否展开。
    ///
    /// ★ 登记在 <see cref="PersistentFields"/> 里(跨片保持): 用户开着面板连看几集是常态;
    ///   每换一集都把面板收起来, 想接着点下一集还得再展开一次, 很烦。
    ///   代价是换到普通视频时面板会空着 —— 那种情况由 ClearSeasonUi 把面板**整个收起**,
    ///   不留一个空壳面板(见 LoadVideoAsync 里没有合集的分支)。
    /// </summary>
    private bool _seasonOpen;

    // ------------------------------------------------------------ 番剧选集(2026-11-19)

    /// <summary>
    /// 番剧选集页带进来的整季分集表(普通视频为 null)。
    /// ★ 登记在 <c>PersistentFields</c>: 同一季连播几集都要用它, 换片不能清。
    ///   清它的唯一入口是 <see cref="SetBangumiPlaylist"/>(public PlayVideo 传 null 时)。
    /// </summary>
    private BangumiPlaylist? _bangumi;

    /// <summary>
    /// 由 <see cref="_bangumi"/> **合成**的合集数据(缓存, 避免每集重建 300 多个对象)。
    /// ★ 引用类型, 不在自检清单里; 换番剧时由 <see cref="SetBangumiPlaylist"/> 置空。
    /// </summary>
    private SeasonInfo? _bangumiSeasonCache;

    /// <summary>换番剧上下文(传 null = 退出番剧). 同时让合成缓存失效。</summary>
    private void SetBangumiPlaylist(BangumiPlaylist? playlist)
    {
        _bangumi = playlist;
        _bangumiSeasonCache = null;
    }

    /// <summary>
    /// 决定这一片用哪份"合集"数据喂给面板。
    ///
    /// ★ 番剧优先: PGC 的分集表只存在于 /pgc/view/web/season, 播放器加载单集走的
    ///   /x/web-interface/view 只会给 ugc_season(UGC 合集) —— 番剧根本拿不到分集表。
    ///   所以选集页把表带进来后, 这里换上一份合成的 SeasonInfo, 复用合集面板的全部能力:
    ///   高亮当前集 / 打开时滚到当前 / 点击换集 / 连播链。
    /// </summary>
    private SeasonInfo? ResolveSeasonForCurrentVideo(SeasonInfo? ugcSeason)
        => BuildBangumiSeason() ?? ugcSeason;

    /// <summary>
    /// 把番剧分集表映射成 <see cref="SeasonInfo"/>。
    /// ★ 只映射面板真正用到的字段: bvid / aid / cid / 标题 / 封面 / 时长 / 序号。
    ///   `Index` 用 1 起的序号 —— 面板左上角那枚角标显示的就是它。
    /// ★ `Title` 用 <see cref="BangumiEpisode.DisplayTitle"/>("第12话 凡人风起天南"),
    ///   因为番剧的 Title 只是"12", LongTitle 才是本集标题, 分开显示会丢信息。
    /// </summary>
    private SeasonInfo? BuildBangumiSeason()
    {
        if (_bangumi == null || _bangumi.Episodes.Count == 0) return null;
        if (_bangumiSeasonCache != null) return _bangumiSeasonCache;

        var season = new SeasonInfo
        {
            SeasonId = _bangumi.SeasonId,
            Title = _bangumi.Title,
            EpCount = _bangumi.Episodes.Count
        };

        var index = 0;
        foreach (var ep in _bangumi.Episodes)
        {
            if (string.IsNullOrEmpty(ep.Bvid)) continue;
            season.Episodes.Add(new SeasonEpisode
            {
                Bvid = ep.Bvid,
                Aid = ep.Aid,
                Cid = ep.Cid,
                Title = ep.DisplayTitle,
                Cover = ep.Cover,
                DurationSec = ep.DurationSec,
                Index = ++index
            });
        }

        _bangumiSeasonCache = season;
        return season;
    }

    /// <summary>点 tab 行右侧的「合集」: 开关面板(不请求接口 —— 数据在详情加载时就已经拿到了)</summary>
    private void OnSeasonToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closing || !_hasSeason || SeasonPanel == null) return;
        if (_seasonOpen) CloseSeasonPanel();
        else OpenSeasonPanel();
    }

    private void OnSeasonCloseClick(object sender, RoutedEventArgs e) => CloseSeasonPanel();

    private void OpenSeasonPanel()
    {
        if (_closing || SeasonPanel == null) return;
        // 播放全部会话期间合集入口是隐藏的, 这里再挡一道(防御), 保证三块浮层互斥。
        if (IsPlayOrderSession) return;
        _seasonOpen = true;
        SeasonPanel.Visibility = Visibility.Visible;
        UpdateSeasonButtonState();
        ScrollSeasonToCurrent();
    }

    /// <summary>
    /// 把合集列表滚到"正在播的那一集"并**居中**。100 多集的合集里不滚, 用户得自己找半天。
    ///
    /// ★ 必须派发到 Loaded 优先级之后: 面板刚由 Collapsed 变 Visible 时布局还没跑完,
    ///   此时 ScrollIntoView 会因为没有可视区域高度而无效(静默不滚, 不报错)。
    ///
    /// ★★ 2026-11-28 用户报"自动跳下一集后右边列表回到最开始": 本方法原先**只在手动点开
    ///   面板时**被调用(OpenSeasonPanel)。而换片会把 ItemsSource 清空重灌(见 ClearSeasonUi),
    ///   WPF 于是把偏移夹回 0; 面板的展开态却是跨片保持的(_seasonOpen 在 PersistentFields 里)
    ///   ⇒ 自动连播跳集后面板开着、列表却停在顶部, 用户要一路往下划。现在 ApplySeason 末尾
    ///   在面板开着时也调一次。
    /// </summary>
    private void ScrollSeasonToCurrent()
    {
        if (SeasonList == null) return;
        // 定位不上当前集时列表里没有高亮项 —— 没有"该滚到哪"可言, 停在顶部是对的
        var target = SeasonList.SelectedItem ?? (object?)_currentSeasonEpisode;
        if (target == null) return;
        ScrollListToItemCentered(SeasonList, target);
    }

    /// <summary>
    /// 把任意 ListBox 滚到某一项并让它落在视口**正中间**。
    ///
    /// ★ 为什么不用 ListBox.ScrollIntoView 收工: 它只保证条目"进了视口", 往下走时贴在
    ///   视口最底边 —— 当前集下面全是空的, 连播时下一集仍在屏幕外(用户还得划)。
    ///
    /// ★★ 为什么仍要**先**调一次 ScrollIntoView: 列表是虚拟化的(Pixel 滚动), 条目在视口外时
    ///   **压根没有容器**, <c>ContainerFromItem</c> 恒为 null, 量不到它的几何。ScrollIntoView
    ///   是唯一能让虚拟化面板把它"实现"出来的手段 —— 生成容器、顺带滚进视口, 然后第二拍
    ///   才按真实几何把它挪到正中。★ 别把这一步当成冗余删掉: 删了之后 100 多集的合集里
    ///   第 60 集永远拿不到容器, 重试几拍后静默放弃, 列表就还是停在顶部(等于没修)。
    ///
    /// ★ 重试拍数有上限(<see cref="ScrollRetryCount"/>): 别做成无限轮询,
    ///   那会在面板关闭后还一直占着 Dispatcher。
    /// </summary>
    private void ScrollListToItemCentered(ListBox list, object item, int attempt = 0)
    {
        if (_closing || list == null) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closing) return;
            // 这一拍期间用户可能换了片 / 换了列表内容: 条目已经不在列表里就别滚了
            if (!list.Items.Contains(item)) return;

            var sv = VisualTreeUtil.FindDescendant<ScrollViewer>(list);
            if (sv == null)
            {
                // 面板刚变可见时模板可能还没套上(可视树里根本没有 ScrollViewer): 下一拍再来
                RetryScrollToItemCentered(list, item, attempt);
                return;
            }

            // ★★ 面板刚由 Collapsed 变 Visible 时, 布局还没跑: ViewportHeight 是 0。
            //   此时算出来的"居中"是原地不动 —— 必须等下一拍, 否则"点开面板滚到当前集"
            //   这条会静默失效(探针实测)。
            if (sv.ViewportHeight <= 0)
            {
                RetryScrollToItemCentered(list, item, attempt);
                return;
            }

            // 内容不满一屏: 没有可滚的地方, 收工。★ 别在这里重试 —— 面板被收起时
            // ScrollableHeight 恒为 0, 重试只会白占四拍 Dispatcher。
            if (sv.ScrollableHeight <= 0) return;

            if (list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container)
            {
                // 容器还没生成(虚拟化列表里视口外的条目): 先让它滚进视口, 下一拍再按真实几何居中。
                // 见上面"为什么仍要先调 ScrollIntoView"。
                ScrollItemIntoView(list, item);
                RetryScrollToItemCentered(list, item, attempt);
                return;
            }

            if (container.ActualHeight <= 0)
            {
                // 容器刚生成、还没排版: 高度为 0 时算出来的偏移会把列表跳错位置
                RetryScrollToItemCentered(list, item, attempt);
                return;
            }

            double top;
            try { top = container.TransformToAncestor(sv).Transform(new Point(0, 0)).Y; }
            catch
            {
                // 容器还没接进可视树(布局未完成): 交给下一拍
                RetryScrollToItemCentered(list, item, attempt);
                return;
            }

            var target = Helpers.SeasonScrollPolicy.CenterOffset(
                sv.VerticalOffset, top, container.ActualHeight, sv.ViewportHeight, sv.ScrollableHeight);

            // 已经在正中: 收工(别每次换片都白写一次偏移、触发一轮 ScrollChanged)
            if (Math.Abs(target - sv.VerticalOffset) < 1) return;

            sv.ScrollToVerticalOffset(target);

            // ★★ 必须再校验一次(探针实测出来的竞态): ListBox 在 SelectedItem 变化后会**自己**
            //   发一次 RequestBringIntoView, 它的处理排在我们的 Loaded 回调之后 —— 于是刚居中
            //   就被它改回"贴视口底边"(实测偏移从 4112 掉回 3896, 条目底边正好压住视口底边)。
            //   这里补一拍校验: 下一拍若发现又没居中, 再纠一次; 已居中就直接收工(收敛)。
            RetryScrollToItemCentered(list, item, attempt);
        }));
    }

    /// <summary>
    /// 让虚拟化列表把某一项"实现"出来(生成容器)。
    /// ★ ScrollIntoView 在容器尚未布局时可能抛异常(与 FollowPage 里踩过的是同一个坑), 吞掉即可 ——
    ///   下一拍还会再走一遍。
    /// </summary>
    private static void ScrollItemIntoView(ListBox list, object item)
    {
        try { list.ScrollIntoView(item); }
        catch { /* 容器未就绪: 交给重试 */ }
    }

    /// <summary>
    /// 滚到当前项的重试拍数上限。见 <see cref="ScrollListToItemCentered"/> 的说明。
    /// ★ 4 拍 ≈ 换片后 2~4 帧: 足够等虚拟化面板把容器实现出来并排版, 又不会在
    ///   面板被用户关掉之后还继续空转。
    /// </summary>
    private const int ScrollRetryCount = 4;

    private void RetryScrollToItemCentered(ListBox list, object item, int attempt)
    {
        if (attempt >= ScrollRetryCount) return;
        // Background 优先级: 让这一轮布局先跑完再量, 比再排一次 Loaded 更靠后
        Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(() => ScrollListToItemCentered(list, item, attempt + 1)));
    }

    private void CloseSeasonPanel()
    {
        _seasonOpen = false;
        if (SeasonPanel != null) SeasonPanel.Visibility = Visibility.Collapsed;
        UpdateSeasonButtonState();
    }

    /// <summary>
    /// 刷新「合集」按钮的可见性与高亮态。
    /// 没有合集的视频**隐藏**按钮(而不是禁用): 右侧信息栏只有 400px, 一个常年灰着的按钮
    /// 既占位又像是坏了; 官方在没有合集时也不给入口。
    ///
    /// ★ 2026-10-03 起高亮改由 `Tag="on"/"off"` 驱动(样式里的 DataTrigger), 不再直接写
    ///   `Foreground`: 与 简介/评论 统一风格后, 点亮要连带那根 2px 下划线一起 ——
    ///   只设 Foreground 的话下划线不会亮, 看着像个半吊子的选中态。
    ///   文字颜色仍由 XAML 里那个 TextBlock 绑 Button.Foreground 拿到(全局隐式 TextBlock
    ///   样式带 Foreground setter, 优先级高于继承, 光设 Button.Foreground 是改不动它的)。
    /// </summary>
    private void UpdateSeasonButtonState()
    {
        if (BtnSeason == null) return;
        // 「播放全部」会话期间隐藏合集入口(与「播放顺序」互斥, 见 PlayerWindow.PlayOrder.cs)。
        BtnSeason.Visibility = (_hasSeason && !IsPlayOrderSession) ? Visibility.Visible : Visibility.Collapsed;
        BtnSeason.Tag = _seasonOpen ? "on" : "off";
        // ★ 番剧走同一块面板, 但用户心智里那是「选集」而不是「合集」
        //   (番剧没有 UGC 合集这个概念)。文案跟着当前上下文切换。
        var bangumi = _bangumi != null;
        if (BtnSeasonText != null) BtnSeasonText.Text = bangumi ? "选集" : "合集";
        BtnSeason.ToolTip = bangumi ? "查看/收起番剧选集" : "查看/收起视频合集";
    }

    /// <summary>详情加载完之后灌合集数据</summary>
    private void ApplySeason(SeasonInfo? season)
    {
        if (_closing) return;

        if (season == null || season.Episodes.Count == 0)
        {
            // 没有合集: 入口隐藏、面板整个收起 —— 不留一个空壳面板(上一个视频的面板可能正开着)
            _season = null;
            _currentSeasonEpisode = null;
            _hasSeason = false;
            _seasonOpen = false;
            ClearSeasonUi(collapsePanel: true);
            UpdateSeasonButtonState();
            ResetSeasonSubscribeForNewMedia();
            ApplyAutoPlaySeasonChain(null);
            return;
        }

        _season = season;
        _hasSeason = true;
        _currentSeasonEpisode = FindCurrentEpisode(season);

        ClearSeasonUi(collapsePanel: false);
        // 列表数据源 = 展平后的全部集。顺序即官方顺序(见 ApiClient.ParseSeason)
        if (SeasonList != null)
        {
            SeasonList.ItemsSource = season.Episodes;
            // 选中 = 高亮。★ 必须走 SelectedItem, 而不是"给每条算一个 IsPlaying 字段":
            // 那些条目是普通 POCO, 没有 INPC, 改了字段界面不会刷新。
            // 赋值会触发 OnSeasonEpisodeSelected —— 那一次的目标就是当前集, 会被自己短路掉。
            SeasonList.SelectedItem = _currentSeasonEpisode;
        }
        SeasonTitleText.Text = season.Title;
        // 副标题带上分组数(仅多分组时) —— 让用户知道面板是按分组排的
        SeasonMetaText.Text = season.Sections.Count > 1
            ? $"共 {season.Episodes.Count} 集 · {season.Sections.Count} 个分组"
            : $"共 {season.Episodes.Count} 集";
        // 合集订阅按钮(2026-12-13): 只有 UGC 合集 + 已登录才查/显示, 见 UpdateSeasonSubscribeState。
        UpdateSeasonSubscribeState();
        // 定位不上当前集时给一句明确说明: 好过列表里一个高亮都没有, 用户会以为坏了
        SeasonHint.Text = _currentSeasonEpisode == null ? "没能在合集里定位到当前这一集" : "";
        SeasonLoadingRing.Visibility = Visibility.Collapsed;
        SeasonSkeleton.IsActive = false;
        UpdateSeasonButtonState();
        // 面板本来开着(用户连看几集)就保持开着 —— 换片不该把面板收起来。
        // ★ 播放全部会话期间合集面板一律收起(与「播放顺序」互斥, 2026-12-06)。
        if (IsPlayOrderSession) SeasonPanel.Visibility = Visibility.Collapsed;
        else if (_seasonOpen) SeasonPanel.Visibility = Visibility.Visible;
        // 连播链: 合集与番剧共用(番剧的分集表已经被合成成同一份 SeasonInfo)。
        // ★ 必须放在 `_currentSeasonEpisode` 定下来之后 —— 它算的是"当前集之后的那些"。
        ApplyAutoPlaySeasonChain(season);
        // ★★ 2026-11-28: 面板开着(连看几集是常态)就必须把列表滚回当前集。
        //   ResetForNewMedia 清空过 ItemsSource, 偏移已被 WPF 夹回 0; 不补这一下,
        //   自动连播跳到下一集后列表就停在最顶上(用户报的正是这个)。
        //   面板关着时不滚: 那样打开面板时 OpenSeasonPanel 会再滚一次, 白跑一遍布局。
        if (_seasonOpen && !IsPlayOrderSession) ScrollSeasonToCurrent();
    }

    /// <summary>
    /// 定位"当前播的是合集里的哪一集"。
    /// 优先级: cid 精确匹配 &gt; bvid 匹配 &gt; aid 匹配。
    ///
    /// 先按 cid 是因为**同一个 bvid 可能有多个分 P**, 合集里存的是"这一集的默认分 P",
    /// 用户从搜索等入口点进来的可能是它的第 2 个分 P —— 那时 bvid 相同但实际内容不同,
    /// 用 cid 才能把"第几集"标对。取不到 cid 才退回 bvid, 再退回 aid。
    /// </summary>
    private SeasonEpisode? FindCurrentEpisode(SeasonInfo season)
    {
        if (_currentCid > 0)
        {
            var byCid = season.Episodes.FirstOrDefault(e => e.Cid == _currentCid);
            if (byCid != null) return byCid;
        }
        if (!string.IsNullOrEmpty(_currentBvid))
        {
            var byBv = season.Episodes.FirstOrDefault(e => e.Bvid == _currentBvid);
            if (byBv != null) return byBv;
        }
        if (_aid > 0)
        {
            var byAid = season.Episodes.FirstOrDefault(e => e.Aid == _aid);
            if (byAid != null) return byAid;
        }
        return null;
    }

    /// <summary>
    /// 点了合集里的某一集 → **在本窗口**换片(不新开窗口)。
    ///
    /// ★ 这里刻意**不调 Svc.Player.PlayVideo**: 那条路会走 PlayerService 的"复用闸门",
    ///   而闸门在窗口不可复用的场景下会**新建一个 PlayerWindow** —— 用户点下一集却弹出一个
    ///   新窗口, 正是任务里明确禁止的。换片的动作直接落在本窗口上, 与「切换清晰度」同款:
    ///   Stop 掉当前流 → ResetForNewMedia 清掉上一片的全部残留 → 重新走 LoadVideoAsync。
    ///
    /// ★ 不在这里手工挪 SelectedItem: ResetForNewMedia 会把列表清空, 换片完成后
    ///   ApplySeason 会重新定位并设好选中项 —— 那才是唯一的高亮来源。手工补一次反而会在
    ///   "换片失败"时留下一个高亮但没在播的条目。
    /// </summary>
    private void OnSeasonEpisodeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_closing || SeasonList == null) return;
        if (SeasonList.SelectedItem is not SeasonEpisode ep) return;
        // 选中的就是当前这一集: 不做任何换片动作。
        // (ApplySeason 里给 SelectedItem 赋值也会走到这里, 必须能自己短路掉)
        if (ep.Bvid == _currentBvid) return;
        _ = SwitchToSeasonEpisodeAsync(ep);
    }

    private async Task SwitchToSeasonEpisodeAsync(SeasonEpisode ep)
    {
        if (_closing || string.IsNullOrEmpty(ep.Bvid)) return;
        // 防连点: 上一次换片还没走完就再点一集, 会把两个 LoadVideoAsync 叠起来跑,
        // 后一个的结果覆盖前一个 —— 表现是"点了 A 结果播了 B"。用换片闸门直接挡掉。
        if (_switchingSeasonEpisode) return;
        _switchingSeasonEpisode = true;
        try
        {
            try { _mp.Stop(); } catch { }
            _currentBvid = ep.Bvid;
            // ★ 关键: 合集里的集是**在线稿件**, 不是本地文件/直播 —— 从离线缓存/直播那类入口
            //   切过来时这两个标志还是 true, 不清掉新片会被当成"没有在线上下文",
            //   弹幕 / 三连 / 历史 / 评论全都不会加载。
            _isLocalPlayback = false;
            _isLive = false;
            _liveRoomId = 0;
            ResetForNewMedia();
            await LoadVideoAsync();
        }
        finally
        {
            _switchingSeasonEpisode = false;
        }
    }

    // ------------------------------------------------------------ 视频分P

    /// <summary>
    /// 当前视频的全部分P(单P 视频也会有一项)。分P 弹层的唯一数据源。
    ///
    /// ★ 与合集严格分开存: 两者能同时存在(一个分P 稿件被收进合集), 混在一份列表里
    ///   用户根本分不清"点这条是换稿件还是换段落"。
    /// </summary>
    private List<VideoPage> _pages = new();

    /// <summary>分P 够不够两条(够才值得给入口)。单P 视频的 pages 里也只有 1 项</summary>
    private bool _hasPages;

    /// <summary>
    /// "正在换 P"的闸门, 与 <see cref="_switchingSeasonEpisode"/> 同款理由:
    /// 连点两个 P 会叠起两个 LoadVideoAsync, 后回来的覆盖先回来的。
    /// </summary>
    private bool _switchingPage;

    /// <summary>
    /// 详情加载完之后灌分P 数据。
    ///
    /// ★ 入口的显隐只认"有没有多于一个 P": 单P 视频给一个「分P」按钮纯属噪音
    ///   (对照: B 站自己在单P 视频上也不给选集)。
    /// </summary>
    private void ApplyPages(List<VideoPage> pages)
    {
        if (_closing) return;

        _pages = pages ?? new List<VideoPage>();
        _hasPages = _pages.Count > 1;

        // 自动连播: 多P 视频的"下一段"也进连播队列(2026-11-22)。
        // ★ 必须在这里而不是只在 ApplySeason: 分P 与合集/番剧是互不排斥的两份数据,
        //   没有合集的多P 视频全靠这条链, 否则播完 P1 会直接跳相关视频。
        ApplyAutoPlayPageChain();

        if (BtnPages == null) return;
        // ★ 播放全部会话期间隐藏分P 入口(与「播放顺序」互斥, 2026-12-06)。
        BtnPages.Visibility = (_hasPages && !IsPlayOrderSession) ? Visibility.Visible : Visibility.Collapsed;
        if (!_hasPages || IsPlayOrderSession) ClosePagesPopup();
        else UpdatePagesTitle();
    }

    /// <summary>关掉分P 弹层(换片 / 单P 视频时调用)。没开就别动, 免得白白改一次 IsOpen</summary>
    private void ClosePagesPopup()
    {
        if (PagesPopup == null || !PagesPopup.IsOpen) return;
        PagesPopup.IsOpen = false;
    }

    /// <summary>
    /// 按钮上显示 "分P 12/40" —— 把"现在在第几段 / 一共几段"直接写在入口上。
    /// 40 段的纪录片只靠弹层里的高亮, 用户永远不知道自己在哪一段。
    /// </summary>
    private void UpdatePagesTitle()
    {
        if (BtnPages == null || BtnPagesText == null) return;
        var cur = CurrentPageIndex();
        BtnPagesText.Text = cur > 0
            ? $"分P {cur}/{_pages.Count}"
            : $"分P ({_pages.Count})";
    }

    /// <summary>当前正在播的是第几个 P(1 起; 定位不上返回 0)</summary>
    private int CurrentPageIndex()
    {
        if (_currentCid <= 0) return 0;
        foreach (var p in _pages)
            if (p.Cid == _currentCid) return p.Page;
        return 0;
    }

    /// <summary>点「分P」: 开/收弹层。不请求接口 —— pages 跟合集一样在详情里就拿到了</summary>
    private void OnPagesToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closing || !_hasPages || PagesPopup == null) return;
        // ★ 不能直接取反 IsOpen(2026-11-14 修"点击一律是打开"): StaysOpen=False 的弹层
        //   在"再点按钮"那一下的 MouseDown 阶段就被 WPF 自动收起了, Click 到达时 IsOpen
        //   恒为 false, 取反永远走"展开"。统一走 TogglePlayerPopup 的收起时刻判定。
        TogglePlayerPopup(PagesPopup, onOpen: () =>
        {
            if (PagesList != null)
            {
                PagesList.ItemsSource = _pages;
                PagesList.SelectedItem = _pages.FirstOrDefault(p => p.Cid == _currentCid);
            }
            PagesMetaText.Text = $"共 {_pages.Count} 个分P";
            // ★ 2026-11-28: 40 段的纪录片里, 打开弹层只给高亮不滚 = 用户看到的永远是 P1,
            //   得自己往下翻找"现在播到第几段"。与合集列表共用同一套居中滚动。
            //   拿不到当前段(定位不上)就滚到第一项, 至少列表停在顶部而不是随机位置。
            var target = PagesList?.SelectedItem ?? PagesList?.Items.Cast<object>().FirstOrDefault();
            if (PagesList != null && target != null) ScrollListToItemCentered(PagesList, target);
        });
        // 高亮态跟随最终开关态(收起那条路 OnPagesPopupClosed 也会置 off, 两边一致)
        if (BtnPages != null) BtnPages.Tag = PagesPopup.IsOpen ? "on" : "off";
    }

    /// <summary>弹层外点/按 Esc 关掉弹层时, 把按钮的高亮态一并收回</summary>
    private void OnPagesPopupClosed(object sender, EventArgs e)
    {
        if (BtnPages != null) BtnPages.Tag = "off";
    }

    /// <summary>
    /// 把分P 弹层摆到「分P」入口按钮下方(2026-11-22)。
    ///
    /// ★ 为什么不再让 WPF 自己摆(<c>Placement=Bottom</c>): 按钮在信息栏的 ScrollViewer 里,
    ///   Popup 会跟踪 PlacementTarget 的布局变化 —— 滚轮一滚按钮下移, 弹层跟着下移
    ///   (用户报"分P 面板随滚轮一起向下移动")。现在 PlacementTarget 换成**不滚动**的
    ///   InfoContentHost(Ctor 里设), 每次打开按按钮的当前屏幕坐标算一次偏移。
    ///   页面滚动本身则直接**收起**弹层(见 OnInfoScrollChanged) —— 否则滚动之后弹层会
    ///   悬在完全不相干的内容上(用户截图: 滚到相关视频, 分P 面板还浮在那儿)。
    /// ★ 顺带修"整体偏右、超出窗口"(上一轮): 入口在右侧 400px 信息栏里、又排在
    ///   简介/评论/合集之后, 300px 宽的弹层左缘对齐按钮时右缘必然顶出窗口。水平/竖直
    ///   的夹取判定都是纯函数, 见 <see cref="Helpers.PopupPlacement"/>。
    /// ★ 为什么全用屏幕物理像素量: 信息栏套着 UiScale 的 LayoutTransform(见 Fields.ScaleRoot),
    ///   而弹层在独立可视树里**不参与**软件缩放 —— 两边的 DIP 不是同一个坐标系。
    ///   PointToScreen 会把 LayoutTransform 一起算进去, 也正是 WPF 摆弹层用的基准。
    /// ★★★ 为什么偏移要除以 pxPerDip 而不是 DPI: 实测(100%/125%/150% 三档探针)
    ///   HorizontalOffset/VerticalOffset 是**锚点本地 DIP** —— 锚点在带 LayoutTransform 的
    ///   子树里时, WPF 会把它再乘一次软件缩放倍数。按"100 本地 DIP = 多少屏幕像素"折算
    ///   后才是一对一的物理位移。
    /// </summary>
    private void PositionPagesPopupAtButton()
    {
        if (_closing || PagesPopup == null || BtnPages == null || InfoContentHost == null) return;

        // 宽高必须等弹层布局跑完才可信(Opened 时 Popup.ActualWidth 还是 0),
        // 所以调用方放在 DispatcherPriority.Loaded 里量 —— 与清晰度/倍速弹层的右对齐同款。
        // 拿不到 Actual 就退回 DesiredSize: 此时 Measure 一定已经跑过, 至少不会把弹层
        // 留在"锚点左上角"(Relative 的默认位置)。
        if (PagesPopup.Child is not FrameworkElement child) return;
        var width = child.ActualWidth > 0 ? child.ActualWidth : child.DesiredSize.Width;
        var height = child.ActualHeight > 0 ? child.ActualHeight : child.DesiredSize.Height;
        if (width <= 0) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
        var dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;

        // 锚点(信息栏外层, 不随 ScrollViewer 滚动)左上角的屏幕坐标,
        // 以及"1 锚点本地 DIP = 多少屏幕像素"(含 DPI 与信息栏软件缩放)。
        // ★ 必须用大跨度量: PointToScreen 会把单个 DIP 的跨度取整, 1.25px 量成 1px。
        var origin = InfoContentHost.PointToScreen(new Point(0, 0));
        var pxPerDipX = (InfoContentHost.PointToScreen(new Point(100, 0)).X - origin.X) / 100.0;
        var pxPerDipY = (InfoContentHost.PointToScreen(new Point(0, 100)).Y - origin.Y) / 100.0;
        if (pxPerDipX <= 0) pxPerDipX = dpiX;
        if (pxPerDipY <= 0) pxPerDipY = dpiY;

        var btnOrigin = BtnPages.PointToScreen(new Point(0, 0));
        var btnBottom = BtnPages.PointToScreen(new Point(0, BtnPages.ActualHeight)).Y;
        var winOrigin = PointToScreen(new Point(0, 0));
        var winRight = PointToScreen(new Point(ActualWidth, 0)).X;
        var winBottom = PointToScreen(new Point(0, ActualHeight)).Y;

        // 水平: 左缘对齐入口按钮, 装不下才整体左移(见 PopupPlacement)
        var dx = Helpers.PopupPlacement.ClampHorizontalOffset(
            btnOrigin.X, width * dpiX, winOrigin.X, winRight,
            Helpers.PopupPlacement.EdgeMargin * dpiX);
        // 竖直: 挂在按钮下方; 下方放不下就翻到上方(与 WPF Placement=Bottom 的翻面一致)
        var top = Helpers.PopupPlacement.DropdownTop(
            btnOrigin.Y, btnBottom, height * dpiY, winOrigin.Y, winBottom,
            Helpers.PopupPlacement.AnchorGap * dpiY, Helpers.PopupPlacement.EdgeMargin * dpiY);

        PagesPopup.HorizontalOffset = (btnOrigin.X + dx - origin.X) / pxPerDipX;
        PagesPopup.VerticalOffset = (top - origin.Y) / pxPerDipY;
    }

    /// <summary>
    /// 选中某个分P → 换段播放。
    ///
    /// ★ 判据是 cid 不是 bvid: 分P 之间 **bvid 完全相同**, 用 bvid 判会永远短路成"没点"。
    ///   (这正是合集那条判据 `ep.Bvid != _currentBvid` 在分P 上不成立的原因。)
    /// </summary>
    private void OnPageSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_closing || PagesList == null) return;
        if (PagesList.SelectedItem is not VideoPage p) return;
        if (p.Cid == _currentCid) return;
        PagesPopup?.SetCurrentValue(System.Windows.Controls.Primitives.Popup.IsOpenProperty, false);
        _ = SwitchToPageAsync(p);
    }

    private async Task SwitchToPageAsync(VideoPage p)
    {
        if (_closing || p.Cid <= 0) return;
        if (_switchingPage) return;
        _switchingPage = true;
        try
        {
            try { _mp.Stop(); } catch { }
            // ★ _currentBvid 一个字都不改: 分P 是同一个稿件的分段。改 bvid 会让
            //   弹幕游标 / 历史进度 / 三连状态全部挂到别的稿件上。
            //   ResetForNewMedia 照旧要调: cid 变了就是另一段内容, 进度、弹幕游标、
            //   视频总长、评论都得重来(它内部会把 _indexInLib 归零)。
            _isLocalPlayback = false;
            _isLive = false;
            _liveRoomId = 0;
            ResetForNewMedia();
            await LoadVideoAsync(p.Cid);
        }
        finally
        {
            _switchingPage = false;
        }
    }

}
