using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 「稍后再看」页: 卡片墙 + 编辑模式(批量移出/清空)。
/// 页面实例被 MainWindow 缓存(常驻 PageLayer), 每次切回来由可见性变化触发重拉 —— 清单会被别的端改,
/// 而且本页只有一次请求, 重拉没有成本压力。
/// </summary>
public partial class WatchLaterPage : UserControl
{
    private WatchLaterViewModel? Vm => DataContext as WatchLaterViewModel;

    /// <summary>本地分页数据已提交, 正在等卡片墙分帧铺完(不是网络加载)。</summary>
    public static readonly DependencyProperty IsLocalPageBusyProperty = DependencyProperty.Register(
        nameof(IsLocalPageBusy), typeof(bool), typeof(WatchLaterPage),
        new PropertyMetadata(false));

    public bool IsLocalPageBusy
    {
        get => (bool)GetValue(IsLocalPageBusyProperty);
        private set => SetValue(IsLocalPageBusyProperty, value);
    }

    private int _localFillTracking;

    /// <summary>
    /// 卡片墙分帧填充器: 首屏 / 每页 60 条都按每帧小批生成容器,
    /// 不再一次性同步生成整页卡片。只建一次、永驻(与首页/分区页同一套)。
    /// </summary>
    private DeferredFill? _fill;

    /// <summary>分帧填充每帧首批生成多少张(与首页 <c>FillChunkSize</c> 同量级)。</summary>
    private const int FillChunkSize = 24;

    /// <summary>
    /// 内嵌在「我的」页下方内容区时(issue #206 自定义「我的」默认展示)为 true:
    /// 隐藏独立页的标题行与右下角「返回」按钮(编辑态标题也一并收起, 编辑计数胶囊仍在右下角浮出),
    /// 滚动、本地分页、分帧填充与编辑/刷新工具列逻辑原样复用。
    /// </summary>
    public static readonly DependencyProperty EmbeddedInMineProperty = DependencyProperty.Register(
        nameof(EmbeddedInMine), typeof(bool), typeof(WatchLaterPage),
        new PropertyMetadata(false, (d, _) => ((WatchLaterPage)d).ApplyEmbeddedMode()));

    public bool EmbeddedInMine
    {
        get => (bool)GetValue(EmbeddedInMineProperty);
        set => SetValue(EmbeddedInMineProperty, value);
    }

    private void ApplyEmbeddedMode()
    {
        var embedded = EmbeddedInMine;
        BackButton.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        HeaderGrid.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        EmbeddedHeaderHost.Visibility = embedded ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>把「我的」页的资料卡挂到滚动流最上方(或收回传 null), 让它随列表一起滚出视野。</summary>
    internal void SetEmbeddedHeader(FrameworkElement? header)
    {
        var current = EmbeddedHeaderHost.Children.Count > 0 ? EmbeddedHeaderHost.Children[0] : null;
        if (!ReferenceEquals(current, header))
        {
            EmbeddedHeaderHost.Children.Clear();
            if (header != null)
            {
                if (header.Parent is Panel oldParent) oldParent.Children.Remove(header);
                EmbeddedHeaderHost.Children.Add(header);
            }
        }
        EmbeddedHeaderHost.Visibility = header != null || EmbeddedInMine
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public WatchLaterPage()
    {
        InitializeComponent();
        // 屏蔽筛掉一批后补下一页(否则停在半屏空白上)
        FilterService.Instance.Changed += OnFilterApplied;
        // 页面常驻 PageLayer: 切回来时不一定再发 ScrollChanged, 按当前偏移补一次按钮状态
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true)
            {
                BtnTopRefresh.UpdateForOffset(ListScroll);
                await EnterAsync();
            }
        };
    }

    /// <summary>是否已经完成首次进入的加载(之后每次切回来都自动重拉)</summary>
    private bool _entered;

    /// <summary>
    /// 进入页面: 页面常驻 PageLayer 后切页只变 Visibility, Loaded 只在首次挂进可视树时触发一次。
    /// 首次进入照常加载; 每次切回来都重新拉一遍「稍后再看」(别的端/播放器里可能改过清单)。
    /// </summary>
    private async Task EnterAsync()
    {
        if (Vm is not { } vm) return;
        // 稍后再看也纳入全局屏蔽(以前这里怎么屏蔽都不生效)
        FilterService.Instance.Attach(vm.Items, isActive: () => IsVisible);
        // 分帧填充器要在首次 LoadAsync(往 Items 里灌数据)之前挂上
        EnsureFill(vm);

        if (!_entered)
        {
            _entered = true;
            await vm.LoadAsync();
            return;
        }

        // 重新拉取后从第一页开始铺: 重开连续补页额度, 避免旧计数器把自动补页刹住
        _autoFillGuard.Reset();
        await vm.LoadAsync();
        // 新内容可能重新提交了一批本地分页, 跟踪分帧填充的真实忙碌状态
        _ = TrackLocalFillAsync();
    }

    /// <summary>独立播放器窗口关闭后由主窗口通知刷新(页面一直可见, 收不到可见性变化)。</summary>
    internal Task RefreshOnReturnAsync() => _entered && IsVisible ? EnterAsync() : Task.CompletedTask;

    /// <summary>
    /// 保证卡片墙挂上分帧填充器(只建一次)。必须在首次 <see cref="WatchLaterViewModel.LoadAsync"/>
    /// **之前**调用 —— 填充器要能收到 Reset 与随后整页 Add。
    /// </summary>
    private void EnsureFill(WatchLaterViewModel vm)
    {
        if (_fill != null) return;
        _fill = new DeferredFill(CardList, vm.Items, FillChunkSize);
        _fill.Start();
    }

    /// <summary>
    /// 连续自动补页的闸门(见 <see cref="AutoFillGuard"/>)。
    ///
    /// 计数只增不减(由用户滚动 / 刷新来重置): 若 await 一结束就减回去, 计数器只等于
    ///   "在飞请求数", 永远到不了上限 5, 连续补页就没有刹车。
    ///
    /// 补页进行中必须暂停判定: 每补一批内容都在长, 这时"内容不够一屏"是假象 ——
    ///   不挡住的话几次 ScrollChanged 就把剩下所有页一口气全铺出来, 分页等于白做
    ///   (与首页分帧填充时踩的是同一个坑)。这道判断在 <see cref="MaybeAutoLoad"/> 里。
    /// </summary>
    private readonly AutoFillGuard _autoFillGuard = new();

    /// <summary>自动加载的公共闸门: 缩放/布局变化时不立即翻页(见 <see cref="AutoLoadThrottle"/>)。</summary>
    private readonly AutoLoadThrottle _autoLoadThrottle = new();

    private void OnListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        // 工具列顶部 = 刷新, 下滑 = 回到顶部
        BtnTopRefresh.UpdateForOffset(sv);
        // 先把布局变化那一类挡掉: 卡片墙补锚点的程序化滚动也带 VerticalChange,
        //   不能拿它给连续补页"充值"(见 AutoFillGuard)。
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => MaybeAutoLoad(sv))) return;
        if (Math.Abs(e.VerticalChange) > 0.5) _autoFillGuard.Reset();
        MaybeAutoLoad(sv);
    }

    /// <summary>内容接近底部 / 不足一屏就补下一页。滚动与"屏蔽后补内容"共用这一份判断。</summary>
    private void MaybeAutoLoad(ScrollViewer? sv)
    {
        if (sv == null) return;
        if (Vm is not { HasMore: true } vm) return;
        // 分帧填充进行中: 每补一批内容高度都在长, 此时"内容不够一屏"是假象 —— 暂停自动补页。
        if (_fill is { IsActive: true }) return;
        // 连续补页上限(见 AutoFillGuard): 补了还是不满一屏时不能无限自补。
        if (!_autoFillGuard.CanFill) return;

        var nearBottom = sv.ScrollableHeight - sv.VerticalOffset < 400;
        var contentShort = sv.ScrollableHeight < sv.ActualHeight * 0.8;
        if (!nearBottom && !contentShort) return;

        if (!_autoLoadThrottle.TryEnter()) return;

        // 只累加、不在"加载完"时回退 —— 回退就等于没有上限。
        _autoFillGuard.OnFilled();
        vm.ShowNextPage();
        // ShowNextPage 是纯本地同步分页: 只等 DeferredFill 把新卡片铺完, 不伪造网络等待。
        _ = TrackLocalFillAsync();
    }

    /// <summary>
    /// 本地分页提交后, 底部卡片跟随 DeferredFill 的真实忙碌状态。
    /// 每一轮都让出到 Background 优先级, 不插入延迟, 也不改变自动补页的闸门/防抖。
    /// </summary>
    private async Task TrackLocalFillAsync()
    {
        if (_fill is not { IsActive: true }) return;
        var tracking = ++_localFillTracking;
        IsLocalPageBusy = true;
        try
        {
            while (_fill is { IsActive: true })
                await Dispatcher.Yield(DispatcherPriority.Background);
        }
        finally
        {
            // 若等待期间又提交了一轮本地分页, 由最新一轮负责收起。
            if (tracking == _localFillTracking) IsLocalPageBusy = false;
        }
    }

    /// <summary>屏蔽条件落地后, 等布局量完再补内容</summary>
    private void OnFilterApplied()
    {
        if (!IsLoaded || !IsVisible) return;
        // 屏蔽刚筛掉一批内容: 这是"内容变短"的新前提, 连续补页额度重开一次。
        _autoFillGuard.Reset();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (IsLoaded && IsVisible) MaybeAutoLoad(ListScroll);
        }));
    }

    /// <summary>工具列二合一按钮: 顶部 = 刷新稍后再看, 下滑 = 回到顶部。</summary>
    private void OnTopRefreshClick(object sender, RoutedEventArgs e)
    {
        if (BtnTopRefresh.ShowsBackToTop)
        {
            ListScroll.ScrollToTop();
            return;
        }

        // 刷新 = 整批换内容: 连续补页额度重开。
        _autoFillGuard.Reset();
        if (Vm?.ReloadCommand.CanExecute(null) == true) Vm.ReloadCommand.Execute(null);
    }

    /// <summary>
    /// 返回"上一级"(入口在「我的」页): 目标与鼠标侧键 / Esc 一致 —— 有来源页回来源页,
    /// 没有才回「我的」, 见 MainViewModel.ResolveBackTarget。
    /// 走 GoBackFromChild 而不是 Navigate: 这样刚离开的本页会进前进栈, 侧键前进能回来。
    /// </summary>
    private void OnBackToMineClick(object sender, RoutedEventArgs e)
        => App.MainVm.GoBackFromChild(PageKey.WatchLater);
}
