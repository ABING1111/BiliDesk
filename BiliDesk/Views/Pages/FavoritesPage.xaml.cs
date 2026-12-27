using System;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 收藏页: 只展示 B 站账号的云端收藏夹。
/// 本机收藏夹(本地 JSON)已整体移除 —— 两套互不相通的数据源只会让人困惑,
/// 播放页的"收藏"也直接保存到云端。
///
/// 版式: 整页一个 ScrollViewer, 标题随内容滚走、收藏夹胶囊吸顶
/// (见 <see cref="StickyPin"/>); 头部右上角的操作组在右下角竖列工具栏。
/// </summary>
public partial class FavoritesPage : UserControl
{
    private FavoritesViewModel? Vm => DataContext as FavoritesViewModel;

    /// <summary>是否已完成首次进入的加载(页面常驻 PageLayer, 之后每次可见都走自动刷新)</summary>
    private bool _entered;

    /// <summary>
    /// 卡片墙分帧填充器: 首屏 / 每页 20 条都按每帧小批生成容器,
    /// 不在一次布局里同步生成整页卡片。只建一次、永驻(与首页/分区页同一套)。
    /// </summary>
    private DeferredFill? _fill;

    /// <summary>分帧填充每帧首批生成多少张(与首页 <c>FillChunkSize</c> 同量级)。</summary>
    private const int FillChunkSize = 24;

    /// <summary>夹子集合变化的订阅目标(切 DataContext 时退订旧的)</summary>
    private System.Collections.ObjectModel.ObservableCollection<FavFolder>? _observedFolders;

    /// <summary>
    /// 收藏夹胶囊的吸顶: 与设置页顶部 Tab 同一套效果, 算法在 <see cref="StickyPin"/>。
    /// 构造时就要建好 —— 它从胶囊的 XAML Margin 里取水平边距与初始自然顶边。
    /// </summary>
    private readonly StickyPin _sticky;

    public FavoritesPage()
    {
        InitializeComponent();
        _sticky = new StickyPin(PageScroll, FolderBarSlot, StickyRow, StickyRowShift);
        Loaded += OnLoaded;
        SizeChanged += (_, _) =>
        {
            ScheduleOverflowUpdate();
            UpdateSkeletonBounds();
        };
        // 胶囊条(从无到有 / 折叠重排)会改变卡片墙的起始位置, 骨架遮罩要同步下移/上移
        FolderBarHost.SizeChanged += (_, _) => UpdateSkeletonBounds();
        // 页面常驻 PageLayer、只切 Visibility: 切回来时 Loaded 不会再发,
        // 而折叠期间量到的是过期版式 —— 变可见时补量一次。
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true)
            {
                _sticky.SyncDeferred();
                // 页面常驻 PageLayer, 切回来时不一定再发 ScrollChanged —— 按当前偏移补一次状态
                BtnTopRefresh.UpdateForOffset(PageScroll);
                UpdateSkeletonBounds();
                await EnterAsync();
            }
            else
            {
                // 被侧键 / Esc 退回上一级时页面只是 Collapsed, 浮层不会自己关
                // (它是独立窗口, 不跟随宿主可见性) —— 不收掉会在别的页面上悬着一块收藏夹浮层。
                FolderMorePopup.IsOpen = false;
                // 「更多」的 ContextMenu 同理: 独立弹出层, 页面隐藏时要主动收起。
                if (BtnMoreActions?.ContextMenu != null) BtnMoreActions.ContextMenu.IsOpen = false;
            }
        };
        // 纳入全局屏蔽(命中关键词的内容会被隐藏), 见 FilterService
        DataContextChanged += (_, e) =>
        {
            // 换 DataContext = 换数据源: 旧填充器绑在旧 Items 上, 作废重建。
            _fill?.Dispose();
            _fill = null;
            if (_vm != null)
            {
                _vm.ScrollToTopRequested -= OnScrollToTopRequested;
                _vm.ContentCleared -= OnContentCleared;
            }
            _vm = e.NewValue as FavoritesViewModel;
            _entered = false;
            if (_vm != null)
            {
                _vm.ScrollToTopRequested += OnScrollToTopRequested;
                _vm.ContentCleared += OnContentCleared;
                FilterService.Instance.Attach(_vm.Items, isActive: () => IsVisible);
            }
            if (e.OldValue is FavoritesViewModel old && _observedFolders != null)
                _observedFolders.CollectionChanged -= OnFoldersChanged;
            _observedFolders = null;
        };
    }

    /// <summary>当前订阅的 VM(DataContext 可能被换掉, 必须自己记一份以便退订事件)</summary>
    private FavoritesViewModel? _vm;

    /// <summary>
    /// 翻页成功后把列表滚回顶部 —— 否则用户点了第 2 页, 眼前还停在上一页的底部,
    /// 会以为"点了没反应"。(与 UP 主主页投稿页是同一套处理。)
    /// </summary>
    private void OnScrollToTopRequested()
        => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() => PageScroll?.ScrollToTop()));

    /// <summary>
    /// 换夹 / 整页重载: VM 清空数据集合之前先把分帧填充器里已显示的旧卡片同步摘掉。
    /// 不能等 DeferredFill 下一拍 Background 才重建视图 —— 切页过渡会先布局并画出
    /// 上一次收藏夹的卡片, 用户看到的就是"第一帧还是旧夹, 紧接着才换掉"。
    /// </summary>
    private void OnContentCleared()
    {
        _fill?.ClearViewNow();
        Vm?.ReportDisplayedCount(_fill?.View.Count ?? 0);
        UpdateSkeletonBounds();
        // 换夹 / 整页重载 / 清空是明确的整批切换, 不需要 120ms 防闪延迟:
        // 首帧就要把骨架立起来, 否则接口快于 120ms 时骨架来不及显形,
        // 紧接着的卡片容器生成(首次进入可达数百毫秒)会阻塞 UI, 用户只看到一段白板。
        PageSkeleton.RevealImmediately();
    }

    /// <summary>
    /// 把骨架遮罩限制在卡片墙区域: 上边贴 CardList 顶部(标题 + 收藏夹胶囊之下),
    /// 左右与卡片墙同宽。标题和胶囊选择器是真实可交互控件, 骨架不该盖住它们。
    /// </summary>
    private void UpdateSkeletonBounds()
    {
        if (!IsLoaded) return;
        try
        {
            var origin = CardList.TransformToAncestor(this).Transform(new Point(0, 0));
            var left = Math.Max(0, origin.X);
            var top = Math.Max(0, origin.Y);
            var right = Math.Max(0, ActualWidth - origin.X - CardList.ActualWidth);
            var margin = new Thickness(left, top, right, 0);
            if (SkeletonLayer.Margin != margin) SkeletonLayer.Margin = margin;
        }
        catch
        {
            // 布局尚未完成或元素已断开时保持原状, 下次尺寸/可见性变化会再算
        }
    }

    /// <summary>
    /// 进入页面: 首次加载走 LoadAsync; 之后每次切回来都自动刷新(保留当前收藏夹/搜索/页码,
    /// 拿到新数据前保留旧内容), 不再需要用户点右上角手动刷新。
    /// 页面常驻 PageLayer 后切页只变 Visibility, Loaded 不再重发 —— 入口挂在这里。
    /// </summary>
    private async Task EnterAsync()
    {
        if (Vm is not { } vm) return;
        HookFolderCollection();
        ScheduleOverflowUpdate();
        _sticky.SyncDeferred();
        UpdateSkeletonBounds();
        EnsureFill(vm);

        if (!_entered)
        {
            _entered = true;
            await vm.LoadAsync();
            return;
        }

        await vm.RefreshOnEnterAsync();
    }

    /// <summary>独立播放器窗口关闭后由主窗口通知刷新(页面本身一直可见, 收不到可见性变化)。</summary>
    internal Task RefreshOnReturnAsync() => _entered && IsVisible ? EnterAsync() : Task.CompletedTask;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        HookFolderCollection();
        ScheduleOverflowUpdate();
        _sticky.SyncDeferred();
        UpdateSkeletonBounds();
        EnsureFill(Vm);
    }

    /// <summary>
    /// 保证卡片墙挂上分帧填充器(只建一次)。必须在首次 <see cref="FavoritesViewModel.LoadAsync"/>
    /// **之前**调用 —— 填充器要能收到首次的 Reset 与随后整页 Add。
    /// </summary>
    private void EnsureFill(FavoritesViewModel vm)
    {
        if (_fill != null) return;
        _fill = new DeferredFill(CardList, vm.Items, FillChunkSize);
        _fill.Progress += OnFillProgress;
        _fill.Start();
        vm.ReportDisplayedCount(_fill.View.Count);
    }

    /// <summary>分帧填充每补进一批, 把"已显示卡片数"回填给 VM(页码栏与骨架据此显隐)。</summary>
    private void OnFillProgress(object? sender, EventArgs e)
        => Vm?.ReportDisplayedCount(_fill?.View.Count ?? 0);

    /// <summary>
    /// 订阅收藏夹集合变化(加载完成 / 追加分页都会改它): 每次都要重算折叠。
    /// 集合实例可能被 VM 整个换掉, 所以这里按当前实例挂/退订。
    /// </summary>
    private void HookFolderCollection()
    {
        if (Vm == null) return;
        if (ReferenceEquals(_observedFolders, Vm.Folders)) return;
        if (_observedFolders != null) _observedFolders.CollectionChanged -= OnFoldersChanged;
        _observedFolders = Vm.Folders;
        _observedFolders.CollectionChanged += OnFoldersChanged;
    }

    private void OnFoldersChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => ScheduleOverflowUpdate();

    /// <summary>
    /// 吸顶行右侧给"可折叠搜索圆"预留的宽度: 圆(与胶囊等高) + 与胶囊的间距 10。
    /// 搜索是浮层(同一行的右对齐 Grid 列), 不占胶囊布局; 夹子折叠算法必须主动扣掉这一条,
    /// 否则排满时最后一颗 chip /「⋯」会被那颗圆压住。
    /// </summary>
    private const double SearchReserveWidth = 44 + 10;

    /// <summary>夹子条的文字宽度全部按这个字号/字体估 —— 与 chip 样式(FavFolderChipStyle, 同 SettingsTabStyle 尺寸)一致</summary>
    private const double ChipFontSize = 13;
    /// <summary>chip 的左右内边距(20,8)+ 描边 + 右间距 4 的合计</summary>
    private const double ChipChromeWidth = 20 * 2 + 4 + 4;

    /// <summary>单条 DisplayText 的测量结果缓存(文本 → 像素宽), 夹子多时省重复排版</summary>
    private readonly System.Collections.Generic.Dictionary<string, double> _textWidthCache = new();

    /// <summary>折叠重算的合并节流: 连续变化(加载分页时一次进好几条)只算最后一遍</summary>
    private bool _overflowUpdatePending;

    private void ScheduleOverflowUpdate()
    {
        if (_overflowUpdatePending) return;
        _overflowUpdatePending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            _overflowUpdatePending = false;
            UpdateFolderOverflow();
            // 夹子条从无到有(或整条消失)会改变占位块的高度/可见性, 顺带把胶囊的
            // 自然顶边重新量一次 —— 否则第一次进页面时量到的是"还没有夹子"的版式。
            _sticky.Sync();
        }));
    }

    // ------------------------------------------------------------ 收藏夹溢出折叠

    /// <summary>主条上显示的收藏夹(划分在 UpdateFolderOverflow 完成)</summary>
    public System.Collections.ObjectModel.ObservableCollection<FavFolder> VisibleFolders { get; } = new();

    /// <summary>被折叠进「⋯」浮层的那部分收藏夹</summary>
    public System.Collections.ObjectModel.ObservableCollection<FavFolder> HiddenFolders { get; } = new();

    /// <summary>
    /// 把 Folders 划分成 主条(VisibleFolders) / 浮层(HiddenFolders)。
    ///
    /// 用纯文本测量 + 集合划分而不是"裁剪 + 视觉树量宽":
    /// 视觉树在夹子被删除后重算时给的是过期宽度, 主条会整个空掉只剩按钮。
    /// 不碰视觉树, 每颗 chip 宽度 = 文字宽 + 固定 chrome,
    /// 结果与布局引擎实测一致(同字体同字号), 且天然没有"半颗 chip"问题。
    /// </summary>
    private void UpdateFolderOverflow()
    {
        if (Vm == null || FolderBarHost.ActualWidth <= 0) return;

        // 扣掉右侧搜索圆的位置(见 SearchReserveWidth)
        var availW = FolderBarHost.ActualWidth - SearchReserveWidth;
        if (availW <= 0) return;

        // 「⋯」按钮自己的宽度(有折叠才显示, 但估算时先按"显示"算, 少一颗也比溢出强)
        var moreW = 46;

        var acc = 0.0;
        var firstOverflowIdx = -1;   // 第一颗放不下的夹子下标
        for (var i = 0; i < Vm.Folders.Count; i++)
        {
            acc += MeasureChip(Vm.Folders[i].DisplayText);
            if (acc > availW - moreW && firstOverflowIdx < 0)
            {
                firstOverflowIdx = i;
            }
        }

        // 全放得下: 主条 = 全部
        if (firstOverflowIdx < 0)
        {
            ReplaceIfChanged(VisibleFolders, Vm.Folders);
            HiddenFolders.Clear();
            FolderMoreButton.Visibility = Visibility.Collapsed;
            FolderMoreDot.Visibility = Visibility.Collapsed;
            return;
        }

        // 放不下: [0, firstOverflowIdx) 进主条, 其余进浮层
        VisibleFolders.Clear();
        for (var i = 0; i < firstOverflowIdx; i++)
            VisibleFolders.Add(Vm.Folders[i]);

        HiddenFolders.Clear();
        for (var i = firstOverflowIdx; i < Vm.Folders.Count; i++)
            HiddenFolders.Add(Vm.Folders[i]);

        FolderMoreButton.Visibility = Visibility.Visible;

        // 红点 = 当前选中的夹子被折进了浮层(别让用户以为它丢了)
        var dotVisible = false;
        for (var i = firstOverflowIdx; i < Vm.Folders.Count; i++)
        {
            if (Vm.Folders[i].IsCurrent) { dotVisible = true; break; }
        }
        FolderMoreDot.Visibility = dotVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>量一颗 chip 的总宽(文字 + 内边距 + 间距)。文本宽有缓存。</summary>
    private double MeasureChip(string text)
    {
        if (!_textWidthCache.TryGetValue(text, out var w))
        {
            // 用 FontFamily 对象而不是它的 Source 字符串: 内置默认字体的 Source 是带目录/族名的
            // 相对写法(见 UiFont.DefaultFamilyList), 单独用 new FontFamily(Source) 解析不到真正的字体。
            var typeface = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var ft = new FormattedText(
                text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, ChipFontSize, Brushes.Black,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            w = ft.Width;
            _textWidthCache[text] = w;
        }
        return w + ChipChromeWidth;
    }

    /// <summary>集合内容替换(引用不同但内容相同的项不重复 Add, 减少容器重建)</summary>
    private static void ReplaceIfChanged(
        System.Collections.ObjectModel.ObservableCollection<FavFolder> target,
        System.Collections.ObjectModel.ObservableCollection<FavFolder> source)
    {
        if (target.Count == source.Count)
        {
            var same = true;
            for (var i = 0; i < source.Count; i++)
            {
                if (!ReferenceEquals(target[i], source[i])) { same = false; break; }
            }
            if (same) return;
        }
        target.Clear();
        foreach (var f in source) target.Add(f);
    }

    private void OnFolderMoreClick(object sender, RoutedEventArgs e)
        => FolderMorePopup.IsOpen = !FolderMorePopup.IsOpen;

    /// <summary>浮层里点选了某个夹子: 收起浮层(选中本身由 SelectFolderCommand 完成)。</summary>
    private void OnFolderPopupChipClick(object sender, RoutedEventArgs e)
        => FolderMorePopup.IsOpen = false;

    /// <summary>工具列二合一按钮: 顶部 = 刷新收藏, 下滑 = 回到顶部。</summary>
    private void OnTopRefreshClick(object sender, RoutedEventArgs e)
    {
        if (BtnTopRefresh.ShowsBackToTop)
        {
            PageScroll.ScrollToTop();
            return;
        }

        if (Vm?.ReloadCommand.CanExecute(null) == true) Vm.ReloadCommand.Execute(null);
    }

    /// <summary>
    /// 「更多」按钮: 左键弹出收藏夹管理菜单(新建 / 删除当前收藏夹)。
    ///
    /// ContextMenu 不在可视树里, 不继承 DataContext —— 打开前必须显式把 DataContext
    /// 指向 VM, 否则菜单项的 Command 绑定一个都解析不到(点了没反应)。
    /// 菜单放在按钮左侧弹出: 工具列贴着窗口右缘, 往右弹会跑出屏幕。
    /// </summary>
    private void OnMoreActionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } btn) return;
        menu.DataContext = Vm;
        menu.PlacementTarget = btn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Left;
        menu.IsOpen = true;
    }

    /// <summary>
    /// 右下角工具列的返回按钮: 回"上一级"。
    /// 目标与鼠标侧键 / Esc 一致(见 MainViewModel.ResolveBackTarget): 有来源页就回来源页,
    /// 没有才回到入口页「我的」。
    /// 走 GoBackFromChild 而不是 Navigate: 这样刚离开的本页会进前进栈, 侧键前进能回来。
    /// </summary>
    private void OnBackToMineClick(object sender, RoutedEventArgs e)
        => App.MainVm.GoBackFromChild(PageKey.Favorites);

    /// <summary>列表滚动: 吸顶位移 + 工具列按钮状态</summary>
    private void OnListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        // 工具列顶部 = 刷新, 下滑 = 回到顶部
        BtnTopRefresh.UpdateForOffset(sv);
        // 吸顶要在任何滚动事件上都算(包括布局变化那几拍), 否则缩放窗口时胶囊会脱钉。
        // 它只改 RenderTransform, 不参与翻页。
        _sticky.Update();
        UpdateSkeletonBounds();
    }
}
