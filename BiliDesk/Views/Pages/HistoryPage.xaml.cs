using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>
/// 历史记录页: 云端历史(封面 + 标题 + UP 主 + 时长), 版式与首页一致 —— 卡片墙 + 浮动工具列。
/// 点击行为交给卡片自己(点封面/标题播放, 点 UP 主进主页), 页面不处理行点击。
///
/// 整页一个 ScrollViewer, 标题随内容滚走、「视频 / 直播间」胶囊吸顶(见 <see cref="StickyPin"/>);
/// 操作按钮(含编辑态)在右下角竖列, 与首页/分区页同一套 FloatingIconButtonStyle 观感。
/// </summary>
public partial class HistoryPage : UserControl
{
    private HistoryViewModel? Vm => DataContext as HistoryViewModel;

    /// <summary>是否已完成首次进入的加载(页面常驻 PageLayer, 之后每次可见都走自动刷新)</summary>
    private bool _entered;

    /// <summary>
    /// 卡片墙分帧填充器: 把"一次布局生成整页卡片容器"拆成首批 + 每帧小批。
    /// 只建一次、永驻(与首页/分区页同一套, 见 <see cref="DeferredFill"/>)。页面常驻 PageLayer,
    /// 切页不重建 —— 所以复用同一个填充器即可。
    /// </summary>
    private DeferredFill? _fill;

    /// <summary>分帧填充每帧首批生成多少张(与首页 <c>FillChunkSize</c> 同量级)。</summary>
    private const int FillChunkSize = 24;

    /// <summary>
    /// 类别胶囊的吸顶: 与设置页顶部 Tab 同一套效果, 算法在 <see cref="StickyPin"/>。
    /// 构造时就要建好 —— 它从胶囊的 XAML Margin 里取水平边距与初始自然顶边。
    /// </summary>
    private readonly StickyPin _sticky;

    /// <summary>
    /// 内嵌在「我的」页下方内容区时(issue #206 自定义「我的」默认展示)为 true:
    /// 隐藏独立页的大标题与右下角「返回」按钮, 由「我的」页自己提供外层上下文;
    /// 吸顶胶囊、编辑/刷新工具列、分帧填充与自动翻页逻辑全部原样复用。
    /// </summary>
    public static readonly DependencyProperty EmbeddedInMineProperty = DependencyProperty.Register(
        nameof(EmbeddedInMine), typeof(bool), typeof(HistoryPage),
        new PropertyMetadata(false, (d, _) => ((HistoryPage)d).ApplyEmbeddedMode()));

    public bool EmbeddedInMine
    {
        get => (bool)GetValue(EmbeddedInMineProperty);
        set => SetValue(EmbeddedInMineProperty, value);
    }

    private void ApplyEmbeddedMode()
    {
        var embedded = EmbeddedInMine;
        BackButton.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        TitleHeaderGrid.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        EmbeddedHeaderHost.Visibility = embedded ? Visibility.Visible : Visibility.Collapsed;
        HeaderSlotPanel.Margin = embedded ? new Thickness(36, 0, 36, 0) : new Thickness(36, 20, 36, 0);
        // 大标题收起/资料卡挂入后 TabSlot 位置变化, 吸顶自然顶边必须重算
        _sticky.SyncDeferred();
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
        _sticky.SyncDeferred();
    }

    public HistoryPage()
    {
        InitializeComponent();
        _sticky = new StickyPin(PageScroll, TabSlot, StickyRow, StickyRowShift);
        // 内嵌资料卡的经验条等异步数据到达后高度会变, 同步重算吸顶胶囊的自然顶边
        EmbeddedHeaderHost.SizeChanged += (_, _) =>
        {
            if (EmbeddedInMine) _sticky.SyncDeferred();
        };
        Loaded += OnLoaded;
        // 页面常驻 PageLayer、只切 Visibility: 切回来时 Loaded 不会再发,
        // 而折叠期间量到的是过期版式 —— 变可见时补量一次。
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true)
            {
                _sticky.SyncDeferred();
                // 页面常驻 PageLayer, 切回来时不一定再发 ScrollChanged —— 按当前偏移补一次状态
                BtnTopRefresh.UpdateForOffset(PageScroll);
                await EnterAsync();
            }
        };
        DataContextChanged += (_, e) =>
        {
            // 换 DataContext = 换数据源: 旧的填充器绑在旧 Entries 上, 必须作废重建。
            _fill?.Dispose();
            _fill = null;
            if (e.NewValue is not HistoryViewModel vm) return;
            _entered = false;
            // 历史列表也纳入全局屏蔽(命中关键词的记录会被隐藏), 见 FilterService
            FilterService.Instance.Attach(vm.Entries, isActive: () => IsVisible);
        };
    }

    /// <summary>
    /// 保证卡片墙挂上分帧填充器(只建一次)。必须在首次 <see cref="HistoryViewModel.LoadAsync"/>
    /// **之前**调用 —— 填充器要能收到首次的 Reset(清空)与随后整页 Add。
    /// </summary>
    private void EnsureFill(HistoryViewModel vm)
    {
        if (_fill != null) return;
        _fill = new DeferredFill(CardList, vm.Entries, FillChunkSize);
        _fill.Start();
    }

    /// <summary>工具列二合一按钮: 顶部 = 重新同步云端历史, 下滑 = 回到顶部。</summary>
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
    /// 右下角工具列的返回按钮: 回"上一级"。
    /// 目标与鼠标侧键 / Esc 一致(见 MainViewModel.ResolveBackTarget): 有来源页就回来源页,
    /// 没有(启动后直接落到本页)才回到入口页「我的」。
    /// 走 GoBackFromChild 而不是 Navigate: 这样刚离开的本页会进前进栈, 侧键前进能回来。
    /// </summary>
    private void OnBackToMineClick(object sender, RoutedEventArgs e)
        => App.MainVm.GoBackFromChild(PageKey.History);

    /// <summary>
    /// 进入页面: 首次加载走 LoadAsync(会让骨架先出现);
    /// 之后每次切回来都自动刷新一次, 但保留旧列表, 不闪骨架。
    /// 页面常驻 PageLayer 后切页只变 Visibility, Loaded 不再发 —— 所以入口挂在这里。
    /// </summary>
    private async Task EnterAsync()
    {
        if (Vm is not { } vm) return;
        _sticky.SyncDeferred();
        EnsureFill(vm);

        if (!_entered)
        {
            _entered = true;
            await vm.LoadAsync(reset: true);
            return;
        }

        await vm.RefreshOnEnterAsync();
    }

    /// <summary>独立播放器窗口关闭后由主窗口通知刷新(页面本身一直可见, 收不到可见性变化)。</summary>
    internal Task RefreshOnReturnAsync() => _entered && IsVisible ? EnterAsync() : Task.CompletedTask;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        _sticky.SyncDeferred();
        EnsureFill(Vm);
    }

    // ------------------------------------------------------------ 滚动: 吸顶 + 自动翻页

    /// <summary>自动加载的公共闸门: 缩放/布局变化时不立即翻页(见 <see cref="AutoLoadThrottle"/>)。</summary>
    private readonly AutoLoadThrottle _autoLoadThrottle = new();

    /// <summary>滚动: 先算吸顶位移, 再判"接近底部自动加载下一页"</summary>
    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        // 工具列顶部 = 刷新, 下滑 = 回到顶部
        BtnTopRefresh.UpdateForOffset(sv);
        // 吸顶要在任何滚动事件上都算(包括布局变化那几拍), 否则缩放窗口时胶囊会脱钉。
        // 它只改 RenderTransform, 不参与下面的翻页闸门。
        _sticky.Update();
        // 缩放/布局变化会连续发 ScrollChanged, 这一拍的高度不是稳定版式 —— 不能立即翻页。
        // 交给 AutoLoadThrottle 在布局稳定后补一次判断(短列表也能在稳定后补上下一页)。
        if (_autoLoadThrottle.ShouldSkipLayoutChange(e, () => _ = MaybeLoadMoreAsync(sv))) return;
        _ = MaybeLoadMoreAsync(sv);
    }

    private async Task MaybeLoadMoreAsync(ScrollViewer sv)
    {
        if (sv.ExtentHeight <= 0 || sv.ViewportHeight <= 0) return;
        if (sv.VerticalOffset < sv.ExtentHeight - sv.ViewportHeight - 240) return;
        // 搜索零命中时墙是空的(extent=0), 这条"滚到底就补一页"会一直成立, 一有布局事件
        // 就继续翻 —— 交给 HistoryViewModel 那一轮有上限的 DeepenSearch, 这里让路。
        if (Vm is { HasSearch: true, SearchMatchCount: 0 }) return;
        // 分帧填充进行中: 每补一批内容高度都在长, 此时"滚到底"是假象 —— 别拿半截高度去翻页。
        if (_fill is { IsActive: true }) return;
        if (!_autoLoadThrottle.TryEnter()) return;
        if (Vm is { HasMore: true, Loading: false, LoadingMore: false } vm)
            await vm.LoadAsync(reset: false);
    }

}
