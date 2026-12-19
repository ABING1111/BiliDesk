using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 分区页。入口: 首页左上角 logo 的分区面板(MainWindow.NavigateToRegion)。
///
/// 卡片容器走 DeferredFill 分帧挂载(和首页同一套) —— 分区流一次 20 条, 但要能一路翻下去,
/// 不靠分帧的话每补一页都会在一次布局里同步生成 20 张卡(首页当年"点一下卡一下"的成因)。
///
/// 第一次进入/换分区/从别的页回来都不该卡顿: DeferredFill 只建一次、永驻, 换分区时靠它自己
/// 监听到 Items 的 Reset(Clear) 重建内容; 离开本页不拆墙(内存换流畅, 和首页同一取舍),
/// 不能每次 Dispose+重建 DeferredFill 或把 ItemsSource 置 null 拆掉整墙, 那会重新生成几十上百张卡。
///
/// 滚到底自动补下一页: display_id 是真游标, 接上与首页/搜索/稍后再看同一套自动加载。
/// 闸门见 <see cref="OnListScrollChanged"/>。
/// </summary>
public partial class RegionPage : UserControl
{
    private DeferredFill? _fill;
    private RegionViewModel? _hookedVm;

    public RegionPage()
    {
        InitializeComponent();
        // 屏蔽筛掉一批卡片后补下一页(否则分区页会停在半屏空白上)
        FilterService.Instance.Changed += OnFilterApplied;
        // 分区页常驻 PageLayer, 切回来时不会重新 Layout 出 ScrollChanged —— 手动按当前偏移补一次状态
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) UpdateTopRefresh(ListScroll);
        };
    }

    /// <summary>切到某个分区。同一个分区且已加载过 → 不重拉。</summary>
    public async Task OpenAsync(string name, int tid)
    {
        if (DataContext is not RegionViewModel vm) return;
        HookVm(vm);

        var sameRegion = vm.RegionName == name && vm.Tid == tid && vm.HasItems;
        if (!sameRegion)
        {
            // 换分区 = 换了一整批内容: 连续补页额度重开(见 AutoFillGuard)。
            _autoFillGuard.Reset();
            await vm.OpenAsync(name, tid);   // LoadAsync 结束时 PropertyChanged(Loading=false) 会触发挂载
            ListScroll.ScrollToTop();        // 换分区 = 换一整批内容, 停在原来的滚动位置毫无意义
        }
    }

    private void HookVm(RegionViewModel vm)
    {
        if (ReferenceEquals(_hookedVm, vm)) return;
        if (_hookedVm != null) _hookedVm.PropertyChanged -= OnVmPropertyChanged;
        _hookedVm = vm;
        _hookedVm.PropertyChanged += OnVmPropertyChanged;

        // 分区列表纳入全局屏蔽
        FilterService.Instance.Attach(vm.Items, isActive: () => IsVisible);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 数据到位(或失败清空)后(重新)挂载容器
        if (e.PropertyName == nameof(RegionViewModel.Loading) && sender is RegionViewModel vm && !vm.Loading)
            EnsureFill(vm);
    }

    /// <summary>
    /// 保证卡片墙挂上了分帧填充器。只建一次, 之后换分区靠 DeferredFill 监听 Items 的
    /// Reset 自己重建内容 —— 不能每次 Dispose+重建(那正是"进分区卡一下"的元凶)。
    /// </summary>
    private void EnsureFill(RegionViewModel vm)
    {
        if (_fill != null) return;
        _fill = new DeferredFill(CardList, vm.Items, 24);
        _fill.Start();
    }

    // ------------------------------------------------------------ 滚动到底自动补页

    /// <summary>离底部还剩这么多像素就算"到底了", 提前把下一页拉回来(与首页/搜索同值)</summary>
    private const double AutoLoadThreshold = 240;

    /// <summary>
    /// 连续自动补页的闸门(见 <see cref="AutoFillGuard"/>)。
    ///
    /// 计数只增不减(跨 await 有效), 由用户滚动 / 换分区来重置。不能在 await 结束后减回去:
    /// 那样计数器只等于"在飞请求数", 永远到不了上限 5, 连续补页没有刹车。
    /// </summary>
    private readonly AutoFillGuard _autoFillGuard = new();

    /// <summary>自动加载的公共闸门: 缩放/布局变化时不立即翻页(见 <see cref="AutoLoadThrottle"/>)。</summary>
    private readonly AutoLoadThrottle _autoLoadThrottle = new();

    /// <summary>
    /// 列表滚到接近底部(或内容不足一屏)就自动翻下一页 —— 与首页/搜索页同一套写法。
    ///
    /// 计数在 <see cref="AutoFillGuard"/> 里(它跨 await 有效), 事件处理器只负责派发。
    /// </summary>
    private void OnListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateTopRefresh(sender as ScrollViewer);
        if (sender is not ScrollViewer sv) return;
        // 先把布局变化那一类挡掉: 卡片墙补锚点的程序化滚动也带 VerticalChange,
        // 不能拿它给连续补页"充值"(见 AutoFillGuard)。
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => _ = MaybeAutoLoadAsync(sv))) return;
        if (Math.Abs(e.VerticalChange) > 0.5) _autoFillGuard.Reset();
        _ = MaybeAutoLoadAsync(sv);
    }

    /// <summary>内容接近底部 / 不足一屏就补下一页。滚动与"屏蔽后补内容"共用这一份判断。</summary>
    private async Task MaybeAutoLoadAsync(ScrollViewer? sv)
    {
        if (sv == null) return;
        if (DataContext is not RegionViewModel vm) return;
        if (!vm.HasMore || vm.Loading || vm.LoadingMore) return;
        // 连续补页上限(见 AutoFillGuard)。
        if (!_autoFillGuard.CanFill) return;
        // 分帧填充进行中: 每补一批 ScrollableHeight 都在长, 这时判"内容不够一屏"是错的,
        // 会带着空列表去拉下一页; 等填充完(补帧引发的 ScrollChanged 会再来)再判。
        if (_fill is { IsActive: true }) return;
        // 首屏还没出内容: 这一拍的高度是"转圈"撑出来的, 不是内容高度
        if (vm.Items.Count == 0) return;

        var distanceToBottom = sv.ScrollableHeight - sv.VerticalOffset;
        var contentShort = sv.ScrollableHeight < sv.ActualHeight * 0.8;
        if (distanceToBottom > AutoLoadThreshold && !contentShort) return;

        if (!_autoLoadThrottle.TryEnter()) return;

        // 只累加、不在 finally 里回退 —— 回退就等于没有上限。
        _autoFillGuard.OnFilled();
        await vm.LoadMoreAsync();
    }

    /// <summary>屏蔽条件落地后, 等布局量完再补内容</summary>
    private void OnFilterApplied()
    {
        if (!IsLoaded || !IsVisible) return;
        // 屏蔽刚筛掉一批内容: 这是"内容变短"的新前提, 连续补页额度重开一次。
        _autoFillGuard.Reset();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(async () =>
        {
            if (IsLoaded && IsVisible) await MaybeAutoLoadAsync(ListScroll);
        }));
    }

    // ------------------------------------------------------------ 右下角工具列

    /// <summary>把当前滚动偏移交给共用的「刷新 / 回到顶部」按钮。</summary>
    private void UpdateTopRefresh(ScrollViewer? sv) => BtnTopRefresh.UpdateForOffset(sv);

    /// <summary>
    /// 二合一按钮: 顶部 = 刷新本分区, 下滑 = 回到顶部。
    /// 刷新沿用原路径: 回到游标 1 重拉第一页, 并把列表滚回顶部。
    /// 由页面(而不是 VM)来做"滚回顶部": 刷新会把整批内容换成服务端此刻的快照, 停在
    /// 原来的滚动位置毫无意义; 而滚动位置是视图的事(首页 OnTopRefreshClick 同款分工)。
    /// </summary>
    private void OnTopRefreshClick(object sender, RoutedEventArgs e)
    {
        if (BtnTopRefresh.ShowsBackToTop)
        {
            ListScroll.ScrollToTop();
            return;
        }

        if (DataContext is not RegionViewModel vm) return;
        // 刷新 = 整批换内容: 连续补页额度重开。
        _autoFillGuard.Reset();
        ListScroll.ScrollToTop();
        _ = vm.RefreshAsync();
    }

    /// <summary>F5: 刷新当前分区(与工具列刷新同一条路径, 含滚回顶部)。</summary>
    public void Refresh() => OnTopRefreshClick(this, new RoutedEventArgs());
}
