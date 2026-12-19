using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace BiliDesk.Helpers;

/// <summary>
/// 卡片墙专用面板: 行为与 <see cref="WrapPanel"/>(ItemWidth/ItemHeight=NaN 路径)完全一致,
/// 但把窗口宽度变化引发的全墙重测分帧摊开。
///
/// 零虚拟化 WrapPanel + 卡片 Width 绑定 <see cref="CardWall.ItemWidth"/> 时, 窗口宽度一变就重测整墙,
/// 最贵的是标题 TextBlock 的换行排版: 240 张卡一次宽度变化冻结 UI 约 180~250ms, 且随卡片数线性恶化。
/// 解法是把卡片尺寸改成容器上的本地覆盖值 (WPF 规则: 有本地值的元素不参与继承失效):
///   ① 布局当帧: 孩子约束没变, 直接用测量缓存, 只重排位置;
///   ② 之后每帧 (Background 优先级) 把一批 <see cref="BatchSize"/> 张孩子的本地值切到新宽度, 可见区优先,
///      约 15 帧后整墙收敛, 观感与"整墙拉伸"一致。
///
/// 与 CardWall 的协作: CardWall 负责按容器宽度算列数/槽宽并写在墙元素的 <see cref="CardWall.ItemWidthProperty"/>
/// (含拖动时的 120ms 合流); 本面板在孩子初始化时把当时的继承值抄成本地覆盖, 监听 ItemWidth/CoverHeight
/// 变化排队渐进切换; 排列照抄 WrapPanel, 混合宽度排版是合法的中间态。
/// </summary>
public class CardWallPanel : Panel
{
    /// <summary>
    /// 每帧切换多少个孩子。按单帧预算选: 每张卡重测约 0.8ms (Debug), 16 张约 13ms,
    /// 加上渲染约 7ms 仍能贴着 60fps; 调大会把帧间隔顶过 20ms。
    /// </summary>
    private const int BatchSize = 16;

    private bool _pumpQueued;

    /// <summary>
    /// 这一轮缩放期间宽度变过、但还没在"尺寸稳定"后收敛。
    /// 见 <see cref="CardWall.IsResizing"/> / <see cref="OnResizeSettled"/>。
    /// </summary>
    private bool _resizePending;

    /// <summary>上次 Arrange 时每个孩子的 Y 坐标(与 InternalChildren 对齐), 供"可见区优先"排序。</summary>
    private readonly List<double> _arrangeY = new();

    /// <summary>
    /// 上次 Arrange 时每个孩子的**底边** Y(= Y + 高度), 与 <see cref="_arrangeY"/> 对齐。
    /// 封面内存窗口要判"这张卡整个在带外", 只看顶边不够 —— 一张卡可能顶边在带上方、
    /// 身体还伸进视野里。
    /// </summary>
    private readonly List<double> _arrangeBottom = new();

    /// <summary>
    /// 上次 Arrange 时**最高**的一张卡(封面 + 标题区)。滚动时的封面可见带二分用它把
    /// 起始下标放宽 —— 见 <see cref="CoverWindow.IndexRange"/>。每次 Arrange 顺手更新。
    /// </summary>
    private double _maxChildHeight;

    public CardWallPanel()
    {
        // 挂上 CardWall.Enable 之后, SizeChanged 会驱动 CardWall.Update 写 ItemWidth ——
        // 那正是本面板要监听的"目标变化"信号, 见 OnPropertyChanged。
        //
        // 尺寸变化分两条路:
        //   · 普通宽度变化 (宿主窗口未变): 当帧收敛可见带 + 补锚点, 见 OnWallResized;
        //   · 缩放进行中 (CardWall.IsResizing): 只登记 _resizePending, 等 ResizeSettled 后一次性收敛 ——
        //     逐帧重排正是"缩放时卡片抽搐"的来源。
        // "缩放"只认宿主窗口的宽度变化 (见 CardWall.WindowResized): 竖向滚动条出现带来的约 18px 变窄
        // 必须当帧收敛, 否则首屏会按旧槽宽折行、每行少一张, 要等 220ms 才跳回来。
        SizeChanged += (_, e) =>
        {
            // 先判断宿主窗口是否真的改大小, 再走重排逻辑: OnWallResized 靠它决定当帧收敛还是等 settle
            // (见 CardWall.IsResizing)。0 → 实际宽度是首次布局, 不是窗口缩放 (见 CardWall.OnWallSizeChanged)。
            var windowResized = CardWall.WindowResized(this);
            var widthChanged = e.WidthChanged && e.PreviousSize.Width > 0.5;
            if (widthChanged && windowResized) CardWall.NotifyLayoutResize();
            OnWallResized(widthChanged, windowResized);
        };

        // 封面内存窗口: 卡片零虚拟化、容器永不销毁, 不放开引用的话常驻的解码封面位图会随滚动线性上涨。
        // 挂 Loaded/Unloaded 而不是构造: 那时才拿得到 ScrollViewer。
        Loaded += (_, _) =>
        {
            CardWall.ResizeSettled -= OnResizeSettled;
            CardWall.ResizeSettled += OnResizeSettled;
            AttachCoverWindow();
        };
        Unloaded += (_, _) =>
        {
            CardWall.ResizeSettled -= OnResizeSettled;
            DetachCoverWindow();
        };
        // 切页时页面只是 Visibility.Collapsed (见 MainWindow.ShowPage), 墙没被卸载, 回到这一屏必须重扫一次。
        // 回来时派到 Loaded 优先级 (布局之后) 再扫: 此刻布局还没走, _arrangeY 是上一版, TransformToAncestor
        // 甚至可能抛。用 Loaded 而不是 150ms 合并, 是因为切页动画只有 200ms, 拖到 150ms 后用户会看到闪一下。
        // IsVisibleChanged 是普通 CLR 事件 (非路由事件), sender 恒为本元素, 无需判来源。
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                // 缩放期间在别的 tab / 页面攒下的宽度变化, 回到这一屏时补一次收敛。
                // 放在 UpdateLayout 之前: ConvergeForResize 自己会付清布局并补锚点。
                if (_resizePending && !CardWall.IsResizing)
                {
                    _resizePending = false;
                    ConvergeForResize();
                }
                // 先把布局付清再扫: 页面从 Collapsed 变 Visible 的这一刻, ArrangeTop 可能还是上一次可见时的旧值
                // (折叠期间从不参与布局), 直接扫会拿过期坐标把视口内的卡片判成视口外释放。而且扫完后用户不滚动
                // 就不会再有下一轮, 一旦判错封面就永久灰, 只有改变窗口尺寸才救得回来。这里 UpdateLayout 只付一次。
                try { UpdateLayout(); } catch { /* 布局尚未就绪: 下面的扫描会自然跳过 */ }
                // 顺便重试发现 ScrollViewer: 挂载时可能还没进可视树 (见 AttachCoverWindow)。
                TryAttachScroll();
                // 诊断标记: 封面扫描会遍历整墙, 是已知的最慢路径之一。
                // 冻结看门狗靠这个标记判断 UI 线程卡在哪 (见 DiagnosticsState.BeginUiOperation)。
                using (Services.DiagnosticsState.BeginUiOperation("卡片墙封面扫描"))
                {
                    UpdateCoverWindow();
                }
                // 回到这一屏: 取消"隐藏后延迟全放"的等待(详见 ScheduleFullReleaseWhenHidden)。
                _hiddenReleaseGeneration++;
            }
            else
            {
                ReleaseOffscreenCovers();
                // 隐藏超过一小会儿后, 把**视口那一屏**也放掉 —— 隐藏页/隐藏 tab 不需要
                // 常驻任何封面(内存优先, 回来时再按可见带补, 见 Cover.Restore)。
                ScheduleFullReleaseWhenHidden();
            }
        };
    }

    /// <summary>
    /// 墙宽变了(拖窗口边缘 / 最大化还原 / 竖向滚动条出现消失 / 导航栏切档)。
    ///
    /// 普通宽度变化必须当帧把可见带同步过去, 而不是交给渐进泵:
    /// 折行按孩子当前宽度算, 而卡宽是上一次可用宽度算出来的 ⇒ 窗口一窄, 一行里最后那张就掉进下一行,
    /// 等泵把卡宽换过来又跳回来。SizeChanged 在排列之后发, 此刻改孩子本地尺寸值并让布局重新失效,
    /// WPF 会在同一次布局更新里重排完, 中间态一帧都不会被渲染。
    ///
    /// 判据是宿主窗口有没有变宽变窄 (见 <see cref="CardWall.WindowResized"/>): 窗口没变(滚动条约 18px)走当帧收敛,
    /// 否则首屏会按旧槽宽折行、每行少一张, 等 220ms 后的 ResizeSettled 才跳回来。
    /// 拖边(模态缩放)进行中仍只登记不重排: 逐帧收敛 + 渐进泵 + 锚点补偿叠在一起会表现为卡片抽搐。
    /// 最大化/还原(非模态一次性跳变)例外: 必须当帧 ConvergeForResize, 见 OnWallResized 的 IsResizing 分支。
    /// 视野上方/下方的卡片仍交给渐进泵, 它们引起的可见位移由 Reanchor 抵掉。
    /// </summary>
    /// <param name="widthChanged">
    /// 这次 SizeChanged 里墙的宽度变了吗(高度变化不算 —— 滚动加载/收敛都会让内容变高)。
    /// 折行只与宽度有关, 高度变化不用走"折行还成不成立"那一套。
    /// </param>
    /// <param name="windowResized">
    /// 这次宽度变化是不是宿主窗口改大小引起的(由 SizeChanged 里的
    /// <see cref="CardWall.WindowResized"/> 判定)。false = 页面内部版式变化(滚动条等)。
    /// </param>
    private void OnWallResized(bool widthChanged, bool windowResized)
    {
        if (CardWall.IsResizing)
        {
            _resizePending = true;

            // 最大化/还原(非模态的一次性窗口尺寸跳变): 必须在本帧就收敛, 不能等 220ms 后的 ResizeSettled。
            // 否则墙已按新宽度排而卡片本地宽度还是旧的: 例如常规窗 1246(卡宽 268) → 最大化(墙 1446),
            // 旧卡宽 5 张正好塞得下, 会先显示 5 列, 220ms 后才改回 4 列。还原方向同理。
            // 这里直接调 ConvergeForResize(从墙顶收敛到视野下沿), 不能只收可见带: 视野上方还是旧宽度的卡
            // 会按新墙宽重新折行, 把下方整段顶走。
            // windowResized 必须留着: 收敛过程中滚动条出现/消失会改墙宽, 那不是窗口缩放, 不挡掉会递归回到这里。
            // 只处理非模态的一次性跳变: 拖着窗口边缘(WM_ENTERSIZEMOVE)每帧都在变, 仍靠 120ms 合流 + settle 收敛。
            if (widthChanged && windowResized && !CardWall.IsModalResizing)
            {
                ConvergeForResize();
            }
            return;
        }

        // 护栏: 页面内部版式变化与"卡片变宽 ⇒ 封面变高 ⇒ 内容变高 ⇒ 滚动条又被顶出来"可以互相追成死循环
        // (内容高度正好卡在视口高度上时), 每轮都当帧收敛会让 WPF 的布局循环在同一帧里跑到上限, 表现为卡死。
        // 同一轮 dispatcher 里只允许为内部变化当帧收敛一次, 后续退回 220ms 的 settle 路径。
        // 只看宽度变化: 高度变化(收敛完行数变了 ⇒ 内容变高)与折行无关, 不能因此退回 settle 白等 220ms。
        if (widthChanged && !windowResized && _internalConvergeInTurn)
        {
            _resizePending = true;
            CardWall.NotifyLayoutResize();
            return;
        }

        // 补偿要等这次重排落地之后再算 —— 此刻 _arrangeY 还是"翻过一行"的旧版式。
        // 派到 Loaded 优先级 = 排在本次布局之后、渲染之前(渲染在 Render, 优先级更高)。
        QueueReanchor();

        // 折行还成立就到此为止, 别白白把整屏卡片重测一遍 —— 这是拖动窗口边缘时的性能主开关:
        // 拖动一帧只挪一两个像素, 卡宽按可用宽度整除列数算本来就有富余, 大半的帧走这条早退。
        // 判据必须用 CardWall 的目标卡宽 × 列数, 不能用孩子实际宽度: 泵跑到一半的墙半新半旧会误判
        // (见 CardWall.GetColumns 的说明)。最大化/还原不走这里, 由 ConvergeForResize 一次性做完。
        if (WrapStillFits(ActualWidth)) return;

        // 折行坏了: 目标按**当前**宽度立刻重算(拖动期间也照算, 不走 120ms 合流),
        // 并在**同一拍**把可见带切过去(见 ConvergeBand)。
        var beforeW = TargetWidth;
        var beforeCover = TargetCover;
        CardWall.RefreshNow(this);
        // 目标值一个都没变(拖动幅度小到取整后还是同一个卡宽): 整屏重测可以省掉
        if (Math.Abs(TargetWidth - beforeW) < 0.01 && Math.Abs(TargetCover - beforeCover) < 0.01) return;
        if (ConvergeBand() > 0 && widthChanged && !windowResized) MarkInternalConverge();
    }

    /// <summary>
    /// 这一轮 dispatcher 里已经为"内部版式变化"做过一次当帧收敛(见 <see cref="OnWallResized"/> 的护栏)。
    /// Background 优先级复位 = 本次渲染之后。
    /// </summary>
    private bool _internalConvergeInTurn;

    private void MarkInternalConverge()
    {
        _internalConvergeInTurn = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _internalConvergeInTurn = false);
    }

    /// <summary>尺寸稳定后由 <see cref="CardWall.ResizeSettled"/> 调用: 一次性收敛整墙。</summary>
    private void OnResizeSettled()
    {
        if (!_resizePending) return;
        // 不可见(别的 tab / 别的页面)时不付这笔钱: 等它重新可见时再收敛(见 IsVisibleChanged)。
        if (!IsVisible) return;
        _resizePending = false;
        ConvergeForResize();
    }

    /// <summary>
    /// 现在这一版折行在 <paramref name="avail"/> 这个可用宽度下还成立吗 —— 成立就一个孩子都不用动。
    ///
    /// 判据 = "按目标卡宽算出的张数"在新宽度下既塞得下、又塞不下再多一张。
    /// 用 <see cref="CardWall.GetColumns"/> 与 <see cref="TargetWidth"/>(两者都是全墙唯一的目标值)
    /// 而不是孩子的实际宽度 —— 理由见 CardWall.GetColumns 的说明。
    /// </summary>
    private bool WrapStillFits(double avail)
    {
        if (InternalChildren.Count == 0 || double.IsNaN(avail) || avail <= 0) return true;

        var cols = CardWall.GetColumns(this);
        if (cols <= 0) return false;

        var slot = TargetWidth + CardWall.Gap;    // 一张卡连外边距占的横向宽度
        if (double.IsNaN(slot) || slot <= 0) return false;

        // 塞得下 cols 张、又塞不下第 cols+1 张 ⇒ 折行跟当前宽度一致, 不用重排
        return cols * slot <= avail + 0.5 && (cols + 1) * slot > avail;
    }

    /// <summary>把指定 Y 区间内的孩子切到目标尺寸, 返回切了几个。目标由调用方保证已经算过。</summary>
    /// <param name="fromTop">
    /// true = 区间从**墙顶**开始(最大化/还原收敛用, 见 ConvergeForResize);
    /// false = 只处理"视口上下各 <see cref="BandSlack"/>"这一带(墙宽变化用, 见 OnWallResized)。
    /// </param>
    private int ConvergeBand(bool fromTop = false)
    {
        var targetW = TargetWidth;
        var targetCover = TargetCover;
        if (double.IsNaN(targetW) || targetW <= 0) return 0;

        var sv = VisualTreeUtil.FindAncestor<ScrollViewer>(this);
        var top = fromTop || sv == null ? 0 : Math.Max(0, sv.VerticalOffset - BandSlack);
        var bottom = sv == null
            ? double.MaxValue
            : sv.VerticalOffset + Math.Max(1, sv.ViewportHeight) + BandSlack;

        var changed = 0;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (child.Visibility == Visibility.Collapsed) continue;   // 隐藏项不需要收敛尺寸

            if (CardWall.GetItemWidth(child) == targetW &&
                CardWall.GetCoverHeight(child) == targetCover) continue;   // 已收敛

            var y = i < _arrangeY.Count ? _arrangeY[i] : double.MaxValue;
            // 行高(封面 + 标题 + UP 主)不超过 BandSlack, 所以"行首在带上方"= 整行在带外
            if (y < top || y > bottom) continue;

            EnsureLocalOverride(child);
            child.SetValue(CardWall.ItemWidthProperty, targetW);
            child.SetValue(CardWall.CoverHeightProperty, targetCover);
            changed++;
        }
        if (changed > 0) InvalidateMeasure();
        return changed;
    }

    /// <summary>排一次"布局落地之后再补偏移"。重复调用只会排一次。</summary>
    private void QueueReanchor()
    {
        if (_reanchorQueued) return;
        _reanchorQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _reanchorQueued = false;
            Reanchor();
        });
    }

    private bool _reanchorQueued;

    // ------------------------------------------------------------ 目标宽度变化 → 排渐进
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // CardWall.Update 把新槽位写在这面墙元素上(继承源); 对本面板而言这就是"目标变了"。
        // 只负责排队, 不在这里做判断 —— 渐进链路由 PumpStep 里的 pending 驱动,
        // 直到所有孩子收敛才自然停止(见 PumpStep 尾部注释)。
        if (e.Property == CardWall.ItemWidthProperty || e.Property == CardWall.CoverHeightProperty)
            QueuePump();
    }

    /// <summary>目标值(墙元素的继承值)。孩子切换到它就算收敛。</summary>
    private double TargetWidth => CardWall.GetItemWidth(this);
    private double TargetCover => CardWall.GetCoverHeight(this);

    // ------------------------------------------------------------ 状态变化(最大化/还原)时的收敛

    /// <summary>
    /// 窗口最大化/还原后调用: 把从墙顶到视野下沿的孩子一次性切到目标尺寸。
    ///
    /// 收敛段必须一直管到墙顶: 卡片高度跟着宽度算(封面高 = 卡宽 × 9/16), 视野上方每一行的高度都会随宽度
    /// 变化, 它们下面的一切(包括用户正看着的这一屏)整体纵向位移。这些卡片若留给渐进泵分帧收敛, 可见区会被
    /// 一批批顶走, 锚点在这段里会重挑, 抵不干净(只收敛可见带仍有约 194px 残留位移)。
    /// 迭代最多 3 趟: 收敛本身会改变行高, 把原本在段外一点的卡片挪进来, 所以每趟收敛后重新量一次边界;
    /// 段内每趟只处理还没到目标尺寸的孩子, 没有新的就 break。
    /// 收敛完照常让渐进泵接着处理视野外的卡片(动画由系统播放, 不需要旧的"保持"开关冻结子树)。
    /// </summary>
    public void ConvergeForResize()
    {
        _pumpQueued = false;    // 撤掉已排队的渐进帧, 防止它和这次收敛交错
        _resizePending = false;

        // 诊断标记: 整墙收敛是已知最慢的 UI 路径之一 (每趟都要付一次全墙布局), 冻结看门狗靠它判断卡在哪。
        using var _diagScope = Services.DiagnosticsState.BeginUiOperation("卡片墙整墙收敛");

        // 先把目标尺寸按当前宽度算出来: Wall 的 SizeChanged 要等布局走完才发, 不强制这一下读到的还是
        // 旧窗口算出的旧目标, 下面一个孩子都不会被收敛。
        CardWall.RefreshNow(this);

        if (double.IsNaN(TargetWidth) || TargetWidth <= 0) { QueuePump(); return; }

        // 收敛这一整段(含末尾那次布局)在同一个 dispatcher 回调里跑完, 中间态不会被渲染;
        // 所以只补一次滚动偏移就够。开头先调一次 = 保证锚点已经挑好(不变量成立时是空操作)。
        Reanchor();

        // 迭代最多 3 趟: 收敛本身会改变行高, 把原本在带外一点的卡片挪进带内, 所以每趟收敛后重新量一次边界。
        // fromTop: true = 从墙顶一直收敛到视野下沿(而非只收敛可见带)。缩到"只可见带"时视野上方那些卡片
        // 随后由渐进泵分帧收敛, 每批都在改上方行高把可见区一批批顶走, 锚定抵不干净(仍残留约 194px 位移)。
        // 这条路的正确性依赖一次性收敛整段, 别为省同步耗时缩范围。拖动窗口边缘那条路没有这个问题, 锚定跟得上。
        for (var pass = 0; pass < 3; pass++)
        {
            if (ConvergeBand(fromTop: true) == 0) break;  // 没有新卡片落进收敛段 → 收敛完备
            UpdateLayout();                  // 付清这一趟的布局, 才能量到新边界
        }

        Reanchor();
        // 收敛完接着把视野外剩下的卡片分帧处理完
        QueuePump();
    }

    /// <summary>
    /// 可见带上下各多收敛的余量。取 320 是因为它比"一行卡片"高(封面 ≈ 0.5625×卡宽 + 标题两行
    /// + UP 主一行, 最宽档下也就 250 上下) —— 于是"行首在带外"就等价于"整行在带外"。
    /// </summary>
    private const double BandSlack = 320;

    /// <summary>
    /// 锚点 = 视野顶部下方第一行的第一个孩子(第一个 Y ≥ 滚动偏移的)。
    ///
    /// 不取"视野顶部所在那一行"(最后一个 Y ≤ 偏移的孩子): 那一行被压在视野上沿、只露一截,
    /// 它自己的高度在收敛时也会变, 钉住它的上沿会让它下面的整屏跟着位移(曾残留约 758px)。
    /// 钉它下面那一行的上沿, 那一行及其下所有内容就都不动了; 只有上沿那一截卡片自己在原地改尺寸。
    /// 折行是顺序流式的: 一行里放几张只由前面已排下的内容决定, 所以锚点那一行的行首钉住了,
    /// 它下面每一行的位置与折行结果就都跟着钉住了。
    /// </summary>
    private int AnchorIndex(double offset)
    {
        var lastVisible = -1;
        for (var i = 0; i < _arrangeY.Count; i++)
        {
            // 隐藏项(搜索未命中)不参与锚定: 它没有高度, 钉住它对"可见区不动"毫无作用
            if (i < InternalChildren.Count && InternalChildren[i].Visibility == Visibility.Collapsed)
                continue;
            lastVisible = i;
            if (_arrangeY[i] >= offset) return i;
        }
        return lastVisible;
    }

    /// <summary>
    /// 当前盯住的锚点卡片。身份是粘的: 一旦选中就一直是它, 直到
    /// ① 偏移被别人改掉(用户自己滚了 / 被 ScrollableHeight 夹住), 或 ② 它不再挂在墙上。
    ///
    /// 必须粘: 每批重新挑"第一个 Y ≥ 偏移的孩子"会一行一行往上爬 —— 补偿后锚点行首正好落在偏移上,
    /// 一次取整就能让它翻到上一行, 视图瞬间上跳一行, 下一批再翻一行。身份固定后不变量变成
    /// "这张卡永远贴在屏幕同一个 Y", 每批重算绝对值, 既不累积误差也不级联。
    /// 记的是卡片本身而不是下标: 下标会在列表被换掉 / 容器重新生成后指向另一个条目; 记卡片的话,
    /// 切页(容器还在, 整棵树被摘下来再挂回去)能继续钉住同一张卡, 卡片真没了则 IndexOf 返回 -1 自然重挑。
    /// </summary>
    private UIElement? _anchorChild;

    /// <summary>
    /// 锚点卡片承载的数据条目(容器上的 DataContext)。
    /// 整页被摘下来再挂回去时 WPF 会把卡片容器重新生成一遍, 原来的 UIElement 已不在墙上;
    /// 靠这个数据条目才能把同一张卡找回来接着钉。列表真被换掉(刷新)时连条目也没了 → 找不到 → 自然重挑。
    /// </summary>
    private object? _anchorItem;

    /// <summary>锚点应当贴在屏幕上的 Y(= 面板内 Y − 滚动偏移)</summary>
    private double _anchorScreenY;

    /// <summary>
    /// 上一次排列时第一个孩子的数据条目。用来认"整批列表被换掉了"。
    ///
    /// 刷新是 Clear() + 逐条 Add, 换的是一整批新对象, 旧锚点记的屏幕位置对新版式毫无意义, 拿旧位置补偏移
    /// 会把视图硬拽走。_anchorItem 那道"找不到就重挑"拦不住: 推荐接口每次给的内容有重叠, 同一个条目在
    /// 刷新后依然找得到, 锚点照旧按旧位置补偿。判据取第一个孩子的 DataContext 而不是数量: 数量会随分帧
    /// 填充一格格变, 分不清"换了一批"和"还在填"; 而第一个条目换人只可能是整批被换掉(切 tab / 刷新)。
    /// </summary>
    private object? _firstItem;

    /// <summary>
    /// 挑锚点 / 校验锚点 / 把偏移补回来。**每一次"墙的版式变了"之后都要调**:
    ///   · 渐进泵改完一批卡片尺寸并 UpdateLayout 之后;
    ///   · 墙自己被重新排列之后(SizeChanged, 例如拖窗口边缘让折行变了)。
    ///
    /// 三种情况:
    ///   ① 还没有锚点 / 锚点被回收 → 按当前偏移挑一个(见 <see cref="AnchorIndex"/>), 这一趟不补;
    ///   ② 偏移不是"我们自己设过的值" → 有人动过(用户滚轮 / 被 ScrollableHeight 夹住),
    ///      重新挑一个 —— **绝不跟用户抢滚动条**(判定见 <see cref="IsOurOffset"/>);
    ///   ③ 其余 → 锚点该在屏幕哪个 Y 就把它放回哪个 Y(见 <see cref="EndAnchor"/>)。
    ///
    /// 幂等: 补过之后不变量成立, 再调一次算出来是 0 位移 → 不会来回抖, 也不会死循环。
    /// </summary>
    private void Reanchor()
    {
        var sv = VisualTreeUtil.FindAncestor<ScrollViewer>(this);

        // 整批列表被换掉了(刷新 / 切 tab): 旧锚点对新内容没有意义, 立刻作废(见 _firstItem 的说明)。
        // 判据放在最前面: 必须先于下面那些"内容太短就不补"的短路, 否则刷新中途(视图短暂为空)会漏掉这个信号。
        var first = (InternalChildren.Count > 0 ? InternalChildren[0] as FrameworkElement : null)?.DataContext;
        if (!ReferenceEquals(first, _firstItem))
        {
            _firstItem = first;
            ForgetAnchor();
            return;
        }

        // 内容短到不用滚动: 这一趟没什么可钉的, 但**不要丢掉锚点** —— 列表被清空重建的那几帧
        // 正好落在这里, 丢了的话"重新长出来"的那一次版式变化就没人补了。
        if (sv == null || sv.ScrollableHeight <= 0) return;
        // 墙被清空: 锚点和"我们设过的偏移"都作废, 等新卡片长出来重新挑
        if (InternalChildren.Count == 0) { ForgetAnchor(); return; }

        var current = sv.VerticalOffset;
        var index = AnchorIndexOf();
        if (index < 0 || !IsOurOffset(current))
        {
            PickAnchor(sv, current);
            return;                 // 刚挑好锚点: 这一趟没有"旧位置"要钉
        }

        EndAnchor(sv, index);
    }

    /// <summary>锚点卡片现在排在墙上第几个。先按容器实例找, 找不到再按数据条目找(见 _anchorItem)。</summary>
    private int AnchorIndexOf()
    {
        if (_anchorChild != null)
        {
            var i = InternalChildren.IndexOf(_anchorChild);
            if (i >= 0) return _anchorChild.Visibility == Visibility.Collapsed ? -1 : i;
        }
        if (_anchorItem == null) return -1;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            if (InternalChildren[i] is FrameworkElement fe && ReferenceEquals(fe.DataContext, _anchorItem))
            {
                _anchorChild = InternalChildren[i];    // 容器换过了, 换成新的那个
                return i;
            }
        }
        return -1;
    }

    /// <summary>挑锚点: 记住它是哪张卡、它此刻贴在屏幕哪个 Y, 并把当前偏移记进"我们自己设过的值"。</summary>
    private void PickAnchor(ScrollViewer sv, double current)
    {
        RememberOffset(current);
        var i = AnchorIndex(current);
        _anchorChild = i >= 0 && i < InternalChildren.Count ? InternalChildren[i] : null;
        _anchorItem = (_anchorChild as FrameworkElement)?.DataContext;
        if (_anchorChild == null) return;
        _anchorScreenY = _arrangeY[i] - current;
    }

    /// <summary>丢掉锚点与"我们设过的偏移"记账(内容短到不用滚动时**不要**调它, 见 Reanchor)。</summary>
    private void ForgetAnchor()
    {
        _anchorChild = null;
        _anchorItem = null;
        _recentCount = 0;
        _recentNext = 0;
    }

    /// <summary>
    /// <paramref name="offset"/> 是不是"我们自己设过的值"。
    ///
    /// 这里必须记一串值, 不能只记最后一个: ScrollToVerticalOffset 是延迟生效的(WPF 排进命令队列,
    /// 下一次布局才落位), 而布局变化期间会连续请求好几次, 队列里的中间值会依次落位。只认最后一个的话,
    /// 中间某个值一落位就被当成"用户滚了", 锚点被丢掉重挑, 沿着列表一路往上爬。
    /// 反向也一样: 请求还没落位时读到的是旧值, 那个也得算"我们的"。
    /// </summary>
    private bool IsOurOffset(double offset)
    {
        for (var i = 0; i < _recentCount; i++)
            if (Math.Abs(offset - _recentOffsets[i]) < 2) return true;
        return false;
    }

    private void RememberOffset(double offset)
    {
        _recentOffsets[_recentNext] = offset;
        _recentNext = (_recentNext + 1) % _recentOffsets.Length;
        if (_recentCount < _recentOffsets.Length) _recentCount++;
    }

    /// <summary>最近 8 次出现过的偏移(我们请求落到的 + 请求前读到的)。超过 8 次的老值会被顶掉</summary>
    private readonly double[] _recentOffsets = new double[8];
    private int _recentNext;
    private int _recentCount;

    /// <summary>
    /// 把锚点那一行"钉"回它原来的屏幕位置: 它上方那些卡片改了高度 ⇒ 锚点在面板内的 Y 变了多少,
    /// 滚动偏移就同步挪多少 ⇒ 锚点以下的一切(也就是用户正看着的这一屏)原地不动。
    ///
    /// 这是"拖动窗口边缘 / 切页 / 刷新之后页面自己滑动"的根治点: 卡片高度 = 卡宽 × 9/16,
    /// 窗口一变宽整墙都要重算, 而渐进泵分帧收敛 —— 视野上方那些卡片晚几帧才收敛, 它们一变高就把下面
    /// 整屏往下顶。偏移跟着补, 页面就不会自己滑。
    ///
    /// 调用前必须已经 UpdateLayout(): 要读的是这一批改完之后的真实位置。
    /// 锚点身份是粘的(见 <see cref="Reanchor"/>), 这里算的是"锚点该在屏幕哪个 Y"的绝对值, 不是逐批累加的增量 ——
    /// 既不累积取整误差, 也不会一行一行往上爬。上界夹 ScrollableHeight, 内容变矮时不硬顶。
    /// </summary>
    private void EndAnchor(ScrollViewer sv, int index)
    {
        if (index < 0 || index >= _arrangeY.Count) return;
        var target = Math.Clamp(_arrangeY[index] - _anchorScreenY, 0, Math.Max(0, sv.ScrollableHeight));
        var before = sv.VerticalOffset;
        if (Math.Abs(target - before) >= 0.5)
        {
            // 记一笔"这是卡片墙自己的滚动": 各页面的自动加载要忽略它(见 WasProgrammaticScroll)。
            CardWall.MarkProgrammaticScroll();
            sv.ScrollToVerticalOffset(target);
        }
        // 两个值都记账: "要求落到的"和"要求之前读到的" —— 延迟生效时读回来的就是后者
        // (见 IsOurOffset 的说明)。不记账的话下一次 Reanchor 会把自己的请求当成"用户滚了"。
        RememberOffset(target);
        RememberOffset(before);
    }

    // ------------------------------------------------------------ 封面内存窗口

    /// <summary>
    /// 滚动停止后多久扫一次(合并滚动过程中的高频 ScrollChanged)。
    /// </summary>
    private const int CoverWindowDebounceMs = 150;

    /// <summary>
    /// 每轮扫描里, **视口外**的余量带最多发起多少个恢复请求。
    ///
    /// 为什么必须限量: 释放之后会有几十上百张卡同时变成"没图", 而 <see cref="CoverLoader"/> 的解码闸门
    /// 只有 min(CPU/2, 4) 个槽。一次把余量带全部发起就是几百个任务抢 4 个槽, 视口内那一屏排在最后
    /// (回顶后视口内 24 张要等近 2 秒才出来)。视口内不限量(必须立刻出图), 余量带每轮只发一小批,
    /// 剩下的交给 150ms 防抖/1.5s 心跳的下一轮。
    /// </summary>
    private const int PrefetchBurst = 8;

    /// <summary>
    /// 滚动进行中时, 先判定"现在是不是在滚"的窗口(ms): 距上次 ScrollChanged 小于它就算在滚。
    /// 见 <see cref="UpdateCoverWindowCore"/> 里对"淘汰/GC 重活"的节流。
    /// 取 120 要小于 <see cref="CoverWindowDebounceMs"/>(150): 这样最后一拍防抖扫描时"距上次滚动"已 &gt;120,
    /// 判定为已停手, 淘汰/GC 立刻补做一次。
    /// </summary>
    private const int ScrollingIdleMs = 120;

    /// <summary>
    /// 滚动进行中, "淘汰/GC"这类整墙 O(N) 重活最多多久做一次(ms)。
    ///
    /// 为什么: ReleaseStalestCovers 要遍历整墙收集候选(O(N) 再叠加视口内张数统计),
    /// RequestTrimWhenIdle 还可能触发一次 GC。把它从每 150ms 一拍降到滚动中每 400ms 一次、
    /// 停手后立刻一次, 内存上界不变(仍按 3.5 屏常驻), 但滚动帧不再周期性背着这笔钱。
    /// </summary>
    private const int MaintainIntervalDuringScrollMs = 400;

    /// <summary>上一轮"在严格视口内"的孩子(用来增量清 <see cref="WasInViewportProperty"/>, 不必每轮扫全墙)。</summary>
    private readonly List<FrameworkElement> _lastVisible = new();

    /// <summary>上一次跑"淘汰/GC"重活的时刻(见 <see cref="MaintainIntervalDuringScrollMs"/>)。</summary>
    private long _lastMaintainTick;

    /// <summary>
    /// 本轮扫描收集到的"视口外、需要补图"的卡片(按 Y 排, 再限量发起)。
    ///
    /// 复用同一个列表: 扫描是滚动期间每 150ms 一次的常驻开销, 每轮都 new + Sort 会产生持续垃圾。
    /// 重入由 <see cref="UpdateCoverWindow"/> 挡掉, 所以复用安全。
    /// </summary>
    private readonly List<(double Top, FrameworkElement Card)> _prefetch = new();

    /// <summary>"该放掉谁"的候选缓冲(见 <see cref="ReleaseStalestCovers"/>), 同样复用。</summary>
    private readonly List<(UIElement Child, long Tick)> _staleCandidates = new();

    private ScrollViewer? _coverScroll;
    private DispatcherTimer? _coverWindowTimer;
    private bool _coverWindowQueued;

    /// <summary>
    /// 保底心跳: 即使所有事件都漏了, 也保证每 1.5 秒重扫一次。
    ///
    /// 事件驱动(ScrollChanged / ArrangeOverride / IsVisibleChanged)任何一个环节漏掉(布局被复用、
    /// 可见性变化发生在挂载之前、扫描时坐标还是旧值), 那一格就永远停在占位色上, 因为没有事件就没有
    /// 下一轮扫描。低频心跳让"最终一定会被扫描到"成为不依赖任何事件的性质。
    /// 成本: 每 1.5 秒一次 O(N) 比较(几百张卡约微秒级), 且只在可见时跑(不可见时停掉)。
    /// </summary>
    private const int CoverHeartbeatMs = 1500;

    private DispatcherTimer? _coverHeartbeat;

    private void AttachCoverWindow()
    {
        // 心跳必须无条件启动: Loaded 只发一次, 若挂载那一刻 ScrollViewer 还没进可视树就 return,
        // 会变成永久放弃 —— 心跳不启动、ScrollChanged 也不订阅, 之后只剩偶然触发的扫描。
        // 心跳先跑起来, 它每一拍都会调 <see cref="TryAttachScroll"/> 重试发现。
        StartCoverHeartbeat();
        TryAttachScroll();
    }

    /// <summary>
    /// 找到 ScrollViewer 并订阅它的滚动事件。**可以反复调用**(已订阅则直接返回)。
    ///
    /// 为什么要能重试: 卡片墙可能在 ScrollViewer 之前就 Loaded(分帧构建的页面), 不能让一时找不到
    /// 变成永久失效, 见 <see cref="AttachCoverWindow"/>。
    /// </summary>
    private void TryAttachScroll()
    {
        if (_coverScroll != null) return;
        var sv = VisualTreeUtil.FindAncestor<ScrollViewer>(this);
        if (sv == null) return;
        _coverScroll = sv;
        sv.ScrollChanged += OnCoverScrollChanged;
        // 首屏: 数据是分帧填进来的, 填完不会有 ScrollChanged —— 这里补一次。
        QueueCoverWindow();
    }

    private void DetachCoverWindow()
    {
        if (_coverScroll != null)
        {
            _coverScroll.ScrollChanged -= OnCoverScrollChanged;
            _coverScroll = null;
        }
        _coverWindowTimer?.Stop();
        // 待收的内存回收跟着墙一起停: 墙被摘掉(页面销毁)后不该再排 GC
        _trimIdleTimer?.Stop();
        _trimPending = false;
        StopCoverHeartbeat();
    }

    private void StartCoverHeartbeat()
    {
        _coverHeartbeat ??= CreateCoverHeartbeat();
        _coverHeartbeat.Start();
    }

    private void StopCoverHeartbeat() => _coverHeartbeat?.Stop();

    private DispatcherTimer CreateCoverHeartbeat()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(CoverHeartbeatMs),
        };
        t.Tick += (_, _) =>
        {
            // 不可见时不扫(省 CPU, 也让切走的页面不再动); 可见性一变 IsVisibleChanged 会重排扫描
            if (!IsVisible) return;
            // 顺便重试发现 ScrollViewer (见 TryAttachScroll): 挂载时可能还没进可视树。
            TryAttachScroll();
            UpdateCoverWindow();
        };
        return t;
    }

    private void OnCoverScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 滚动帧率统计(默认关闭, 环境变量 BILIDESK_SCROLL_PROBE=1 开启): 只记录, 不改行为。
        ScrollFrameProbe.NotifyScroll();
        // 记下用户正在滚的时刻: 封面释放引发的强制 GC 必须等滚动停下来再做
        // (见 RequestTrimWhenIdle —— 滚动中触发 gen2 GC 正是"卡一下"的来源)。
        _lastCoverScrollTick = Environment.TickCount64;
        // 只有纵向偏移/视口变化才影响可见带; 内容高度变化(分帧填充)也要重扫
        if (e.VerticalChange == 0 && e.ViewportHeightChange == 0 &&
            e.ExtentHeightChange == 0) return;
        QueueCoverWindow();
    }

    /// <summary>最近一次滚动事件的时刻(<see cref="Environment.TickCount64"/>)。见 <see cref="RequestTrimWhenIdle"/>。</summary>
    private long _lastCoverScrollTick;

    /// <summary>滚动停止多久之后才允许做内存回收。见 <see cref="RequestTrimWhenIdle"/>。</summary>
    private const int TrimIdleMs = 1200;

    private bool _trimPending;
    private DispatcherTimer? _trimIdleTimer;

    /// <summary>
    /// 释放封面之后请求一次内存回收 —— 但必须等滚动停下来。
    ///
    /// 释放发生在滚动中(常驻张数超上限, 每 150ms 扫描淘汰一批), 而 <see cref="MemoryTrim.RequestTrim"/>
    /// 会强制一次 gen2 回收; gen2 期间 UI 线程的新分配(卡片容器、绑定、布局对象)被迫等待回收收尾,
    /// 正好在"新内容进场"这一拍卡住。推迟到停手 1.2s 后收一次, 内存照样回落, 停顿落在用户已经不动的时候。
    /// </summary>
    private void RequestTrimWhenIdle()
    {
        _trimPending = true;
        if (_trimIdleTimer == null)
        {
            _trimIdleTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(TrimIdleMs),
            };
            _trimIdleTimer.Tick += (_, _) =>
            {
                _trimIdleTimer?.Stop();
                if (!_trimPending) return;
                // 还在滚(或刚滚完): 再等一轮, 不跟用户的滚动抢 CPU
                if (Environment.TickCount64 - _lastCoverScrollTick < TrimIdleMs)
                {
                    _trimIdleTimer?.Start();
                    return;
                }
                _trimPending = false;
                MemoryTrim.RequestTrim();
            };
        }
        // 每次都重新计时: 期间又释放了新的封面, 统一在"最后一次释放之后"收一次
        _trimIdleTimer.Stop();
        _trimIdleTimer.Start();
    }

    /// <summary>
    /// 合并窗口: 滚动过程中每帧都会发 ScrollChanged, 每次都全表扫一遍是白费。
    ///
    /// 只保证"有一个在途", 不重置计时器: 若每次进来都 Stop+Start, 持续滚动时计时器永远不触发,
    /// 一路滚到底都不放一张封面, 内存峰值照样堆起来。改成"已排队就直接返回"后变成稳定的 150ms 节流:
    /// 长滚动期间每 150ms 收一次, 松手后自然还有最后一次。
    /// </summary>
    private void QueueCoverWindow()
    {
        if (_coverWindowQueued) return;
        _coverWindowQueued = true;
        _coverWindowTimer ??= CreateCoverWindowTimer();
        _coverWindowTimer.Start();
    }

    private bool _coverImmediateQueued;

    /// <summary>
    /// 排版刚变化后尽快扫一次(不等 150ms 防抖)。
    ///
    /// 封面懒加载后(见 <see cref="Cover.OnSourceChanged"/>), 首屏卡片要等这一轮扫描才会去取图;
    /// 用 150ms 防抖会先看到一屏占位色再淡入。排到 Loaded 优先级(本次布局之后、渲染之前)扫一次, 卡片出来即有图。
    /// 同一时刻只排一次: 分帧填充连续排版的十几帧里, 前一轮还没跑完就合并掉。
    /// 再叠一个最短间隔(<see cref="CoverImmediateMinGapMs"/>): 追加新卡片时每帧都会走 Arrange,
    /// 而扫描是 O(全墙) 的, 80ms 间隔对"首屏立刻出图"看不出来, 中间的帧由 150ms 防抖那条路兜住。
    /// </summary>
    private void QueueCoverWindowImmediate()
    {
        if (_coverImmediateQueued || CardWall.IsResizing) return;
        if (Environment.TickCount64 - _lastCoverScanTick < CoverImmediateMinGapMs) return;
        _coverImmediateQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _coverImmediateQueued = false;
            UpdateCoverWindow();
        });
    }

    /// <summary>两次"排版后立刻扫描"之间的最小间隔(ms)。见 <see cref="QueueCoverWindowImmediate"/>。</summary>
    private const int CoverImmediateMinGapMs = 80;

    /// <summary>最近一次真扫过一次封面的时刻(用于限流, 见 <see cref="CoverImmediateMinGapMs"/>)。</summary>
    private long _lastCoverScanTick;

    private DispatcherTimer CreateCoverWindowTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(CoverWindowDebounceMs) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            _coverWindowQueued = false;
            UpdateCoverWindow();
        };
        return t;
    }

    /// <summary>
    /// 扫描入口: 同一时刻只允许一轮。
    ///
    /// 扫描本身会调 <see cref="Cover.Restore"/> —— 命中内存缓存时它是同步贴图, 沿途可能触发
    /// SizeChanged/ScrollChanged。若那些事件绕回这里, 内层扫描会把外层正在用的候选缓冲区清空。
    /// 挡掉内层是安全的: 外层这一轮马上会把它该干的事干完, 150ms 防抖 / 1.5s 心跳也还会再来。
    /// </summary>
    private void UpdateCoverWindow()
    {
        if (_covering) return;
        _covering = true;
        try { UpdateCoverWindowCore(); }
        finally { _covering = false; }
    }

    private bool _covering;

    /// <summary>
    /// 按当前滚动位置补图, 并把常驻封面张数压在上限之内。
    ///
    /// 无限滚动的首页上滚过多少张就常驻多少张, 不释放内存就永远不回落, 所以滚动时必须释放;
    /// 判据按"多久没被看到"而不是"哪张在视口内"(坐标缓存会过期 / TransformToAncestor 滞后 /
    /// 滚到底时 ScrollableHeight 被夹住, 把马上要看到的那张判成离屏就是不可逆的永久灰):
    ///   · 每轮扫描给"补图区间内"的卡片打一次 <see cref="LastSeenTickProperty"/>;
    ///   · 常驻张数超上限时只放时间戳最旧的(必然是最早被滚过去的);
    ///   · 视口内的卡片每轮都被打戳 ⇒ 结构上不可能最旧 ⇒ 不可能被误放。
    /// 再加上回到屏幕时无条件补图(force), 即使判错也只是多解码一次, 不会永久灰。
    /// 一趟扫描同时处理视口内(随扫随补)与余量带(只收集候选, 存进复用字段)。
    /// </summary>
    private void UpdateCoverWindowCore()
    {
        if (!CoverWindow.Enabled) return;

        var sv = _coverScroll ??= VisualTreeUtil.FindAncestor<ScrollViewer>(this);
        if (InternalChildren.Count == 0) return;
        if (!IsVisible) return;

        // 兜底: 这面墙不在任何 ScrollViewer 里(正常页面都有, 但模板/测试宿主可能没有)。
        // 没有滚动区就没有可见带可算 —— 直接把缺图的补上, 总比永远灰着好。
        if (sv == null)
        {
            RestoreAllMissingCovers();
            return;
        }

        var viewport = sv.ViewportHeight;
        // 视口还量不出来(切回来/首次上屏的那一拍)时必须安排重试: 直接 return 等于这一轮什么也没做,
        // 用户不滚动就不会有下一轮, 要等 1.5s 心跳。短延迟重扫(120ms)让它在布局落地后立刻补上。
        if (double.IsNaN(viewport) || viewport <= 0)
        {
            QueueCoverWindowShort();
            return;
        }

        // 补图区间与边界判据在 CoverWindow(纯函数、可单测)。
        var bands = CoverWindow.For(viewport);
        if (bands == null) return;
        var b = bands.Value;

        // 记下"真扫过"的时刻: 用来给"排版后立刻扫描"限流(见 QueueCoverWindowImmediate)。
        _lastCoverScanTick = Environment.TickCount64;

        // 这里不调 sv.UpdateLayout(): 分帧填充/追加的每一帧孩子数都和上一轮 _arrangeY 对不上,
        // 每帧都付一次全墙同步布局(240 张卡全量重测约 180~250ms), 叠在本该只花几毫秒的批量插入上,
        // 正是"新卡片出现瞬间冻结"的来源。本次 Arrange 结束后 ArrangeOverride 会再排一轮扫描
        // (见 QueueCoverWindowImmediate)。

        // 面板在滚动区里的位置只量一次, 之后每个孩子的纵向坐标 = panelTop + _arrangeY[i]。
        // _arrangeY 是 ArrangeOverride 里亲手下发的坐标, 比逐孩子 TransformToAncestor 更准也更便宜
        // (后者是渲染位置, 布局刚变化时可能滞后, 且几百张卡就是几百次可视树遍历)。
        double panelTop;
        try { panelTop = TransformToAncestor(sv).Transform(new Point(0, 0)).Y; }
        catch { return; }
        if (double.IsNaN(panelTop)) return;

        var tick = Environment.TickCount64;
        var missingInViewport = 0;
        var visibleCount = 0;

        // 只扫补图带覆盖到的孩子: _arrangeY/_arrangeBottom 是排列时记下的单调坐标, 二分出区间后
        // 只需 O(logN + 可见张数) (见 CoverWindow.IndexRange), 不再每拍 O(N) 遍历整墙。
        // 先把上一轮"视口内"标记清掉, 本轮只给可见的重新置 true, 保证 ReleaseStalestCovers 读到的
        // WasInViewport 仍是当前视口(它本身仍是 O(N), 但已被节流)。
        foreach (var prev in _lastVisible) prev.SetValue(WasInViewportProperty, false);
        _lastVisible.Clear();

        // 视口/预取带都是**视口坐标**(0 = 视口顶); _arrangeY 是面板内坐标, 二分前统一平移。
        var range = CoverWindow.IndexRange(
            _arrangeY, _arrangeBottom, b.Top - panelTop, b.Bottom - panelTop, _maxChildHeight);

        // 视口内的立刻补; 余量带只收集候选, 循环后按"离视口近"排序 + 限量发起
        // (见 PrefetchBurst), 避免一次把解码队列塞满。
        _prefetch.Clear();
        // 上界再夹一次孩子数: 容器被移除后到下一次 Arrange 之间, _arrangeY 可能还比
        // InternalChildren 长(数组要等排列才重建) —— 直接按 range 访问会越界。
        var lastIdx = Math.Min(range.Last, InternalChildren.Count - 1);
        for (var i = Math.Max(0, range.First); i <= lastIdx; i++)
        {
            var child = InternalChildren[i];
            if (child is not FrameworkElement fe) continue;

            // 隐藏项(历史页搜索未命中的卡片)不参与补图: 它排在同一个 Y、尺寸为 0。
            if (child.Visibility == Visibility.Collapsed) continue;

            // 优先用 ArrangeOverride 记下的坐标(见上面 panelTop 的说明)。
            // 本轮布局还没结算(分帧填充/追加的中间帧)时, 尾部的新孩子还没有可靠坐标 ——
            // 直接跳过, 等 ArrangeOverride 结束后的那一轮扫描再处理。
            double top;
            if (i < _arrangeY.Count) top = panelTop + _arrangeY[i];
            else continue;
            var bottom = i < _arrangeBottom.Count ? panelTop + _arrangeBottom[i] : top + fe.ActualHeight;
            if (double.IsNaN(top) || double.IsNaN(bottom)) continue;

            var inViewport = CoverWindow.InViewport(top, bottom, viewport);
            if (inViewport)
            {
                // 记下来给"离开屏幕时只放视口外"用(见 WasInViewportProperty)。
                child.SetValue(WasInViewportProperty, true);
                _lastVisible.Add(fe);
                visibleCount++;
            }

            // IndexRange 已经保证落在补图带内, 这里再判一次是防御坐标漂移。
            if (!CoverWindow.ShouldRestore(top, bottom, b)) continue;

            // 打"最后被看到"的时间戳 —— 这是释放判据(见方法头)。
            child.SetValue(LastSeenTickProperty, tick);

            if (!inViewport)
            {
                // 余量带: 只收集, 等循环结束统一按"离视口近"排序 + 限量发起。
                if (HasMissingCover(child)) _prefetch.Add((top, fe));
                continue;
            }

            // 视口内: 用户看得见, 缺一张补一张、不等不限量。
            foreach (var border in CacheCoverBorders(fe))
            {
                if (Cover.HasImage(border)) continue;
                missingInViewport++;
                // force: 用户看得到的地方必须立刻有图, 忽略失败冷却。
                Cover.Restore(border, force: true);
            }
        }

        // 视口外的余量带: 按"离视口近"优先, 且每轮限量发起 ——
        // 见上面那段说明(一次铺几百个任务会把解码队列堵死, 用户正看着的反而最后出图)。
        _prefetch.Sort(static (x, y) => x.Top.CompareTo(y.Top));
        var budget = PrefetchBurst;
        foreach (var (_, fe) in _prefetch)
        {
            if (budget <= 0) break;
            foreach (var border in CacheCoverBorders(fe))
            {
                if (Cover.HasImage(border)) continue;
                if (budget-- <= 0) break;
                Cover.Restore(border, force: true);
            }
        }

        // 常驻张数超上限 ⇒ 放掉最久没被看到的那些(见 CoverWindow.ResidentCap)。
        // 淘汰与 GC 都是整墙 O(N) 的重活: 滚动中每 400ms 最多做一次, 停手后立刻做 ——
        // 内存上界不变(仍按 3.5 屏常驻), 但不再每拍压在滚动帧上(见常量说明)。
        var scrolling = tick - _lastCoverScrollTick < ScrollingIdleMs;
        if (!scrolling || tick - _lastMaintainTick >= MaintainIntervalDuringScrollMs)
        {
            _lastMaintainTick = tick;
            var released = ReleaseStalestCovers(CoverWindow.ResidentCap(visibleCount), tick);
            if (released > 0) RequestTrimWhenIdle();
        }

        // 视口内还有空封面 ⇒ 再排一轮（恢复是异步的，本轮结束时它们还没贴上）。
        // 若这之后没有任何事件（用户不再滚动），就不会有下一轮扫描 —— 那几张会停在
        // 占位色上直到下一次心跳（1.5s）。这里主动收尾，让"滚到哪都有图"立刻成立。
        if (missingInViewport > 0) QueueCoverWindowShort();
    }

    /// <summary>
    /// 常驻封面超过 <paramref name="cap"/> 时, 放掉**最久没被看到**的卡片封面。
    ///
    /// 按"最后被看到"而不是"离视口多远": 距离依赖一次可靠的坐标判断; 而"最后被看到"是单调递增的时间戳,
    /// 谁早被滚过去谁就旧, 与布局时序、ScrollableHeight 是否被夹住都无关。
    ///
    /// 三条结构性保证(能安全在滚动里释放的全部依据):
    ///   ① 视口内的卡片永不释放 —— 直接读 <see cref="WasInViewportProperty"/>, 不靠时间戳间接推理;
    ///   ② 时间戳为 0(从没被扫描过, 通常是跳滚时被跳过的中间那几屏)不释放;
    ///   ③ 名额按"视口内有多少张卡"算, 不按"视口内有几张图"算 —— 后者会把还没加载出来的图误算成
    ///      "视口外可以多留", 于是多放一批 → 下一轮又补 → 再放, 形成震荡。
    ///
    /// 返回真正放掉的张数(给调用方决定要不要请求一次 GC)。
    /// </summary>
    private int ReleaseStalestCovers(int cap, long now)
    {
        if (cap <= 0) return 0;

        // 收集"当前有图且**不在视口内**"的卡片 + 它们的时间戳。
        // 没有图的卡片不需要放, 也不占常驻名额。
        // 复用字段: 每轮扫描都调用, 避免每次 new 一个几百元素的 List。
        var candidates = _staleCandidates;
        candidates.Clear();
        var visibleCards = 0;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (child is not DependencyObject d) continue;
            // 隐藏项(搜索未命中)不占常驻名额: 它的封面留在原地(重新可见时立刻能用),
            // 但不该把"视口内张数"撑大而挤掉真正在看的那一屏。
            if (child.Visibility == Visibility.Collapsed) continue;

            var inViewport = (bool)d.GetValue(WasInViewportProperty);
            if (inViewport) visibleCards++;

            // 保证 ①: 用户正看着的, 一律不动。
            if (inViewport) continue;

            var borders = CacheCoverBorders(child);
            if (borders.Length == 0) continue;

            var hasAny = false;
            foreach (var border in borders)
                if (Cover.HasImage(border)) { hasAny = true; break; }

            // 正在加载的卡片不参与淘汰: 放掉它并不能省下什么 —— 位图还没生成, 而任务已经在解码队列里了;
            // 更糟的是它会立刻被下一轮扫描重新发起, 形成"放掉 → 重发"的循环把解码槽全占满。
            // 只淘汰已经真的有图的卡片, 它们的位图才是真正的内存大头。
            if (!hasAny) continue;
            if (Cover.IsLoadingNow(child)) continue;

            // 保证 ②: 从没被扫描到过的卡片(tick == 0)一律不释放。首轮扫描时 TransformToAncestor 可能因
            // 布局未结算而抛异常, 那时 WasInViewport 保持默认 false 会被误判成离屏, 而 tick=0 又排在最前面
            // 必然被选中。只有确实被看到过、而且已经很久没被看到的才允许淘汰。
            var seen = (long)d.GetValue(LastSeenTickProperty);
            if (seen == 0) continue;

            candidates.Add((child, seen));
        }

        if (candidates.Count == 0) return 0;

        // 保证 ③: 名额按视口内有多少张卡算(不管有没有图)。
        var keepOutside = Math.Max(0, cap - visibleCards);
        if (candidates.Count <= keepOutside) return 0;

        var need = candidates.Count - keepOutside;
        // 多放一点点(上限的 1/4), 避免"每轮都刚好卡在线上"的反复释放/恢复。
        var margin = Math.Max(1, cap / 4);
        var target = Math.Min(candidates.Count, need + margin);

        candidates.Sort(static (a, c) => a.Tick.CompareTo(c.Tick));

        var released = 0;
        for (var i = 0; i < candidates.Count && released < target; i++)
        {
            var (child, seen) = candidates[i];
            // 刚被看到的不放: 它们可能是上一轮刚补上、用户刚滚过去的。
            // 1 秒的窗口远大于一次扫描间隔(150ms), 正常滚动时不会挡住真正的淘汰
            // (要淘汰的都是好几屏之前的, 时间戳早就超过 1 秒了)。
            if (seen != 0 && now - seen < 1000) continue;

            foreach (var border in CacheCoverBorders(child))
            {
                if (!Cover.HasImage(border)) continue;
                Cover.Release(border);
                released++;
            }
        }
        return released;
    }

    /// <summary>
    /// 短延迟重扫(120ms): 给"刚发起的恢复"留出异步贴图的时间。
    /// 只用于"视口内还有空封面"的收尾；下一轮若已贴好就不再排，不会形成长循环。
    /// </summary>
    private void QueueCoverWindowShort()
    {
        if (_coverShortQueued) return;
        _coverShortQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            await Task.Delay(120);
            _coverShortQueued = false;
            UpdateCoverWindow();
        });
    }

    private bool _coverShortQueued;

    /// <summary>这张卡还有没有任何一格没图(封面 Border 缓存为空 = 不是封面卡, 直接认为不缺)。</summary>
    private static bool HasMissingCover(UIElement child)
    {
        foreach (var border in CacheCoverBorders(child))
            if (!Cover.HasImage(border)) return true;
        return false;
    }

    /// <summary>
    /// 找到并记住这个孩子的封面 Border 列表(找不到返回空数组, 下次再试)。
    ///
    /// 只在找到时缓存: "搜到 0 个"可能是这张卡真的没有封面, 也可能是模板还没应用。
    /// 后者被缓存下来就是毒药 —— 这张卡从此永远不参与释放/恢复, 封面要么一直占内存、要么永远灰;
    /// 判据(子树是否为空)并不能可靠区分两者。代价是确实没有封面的卡片(少数)每轮都要 BFS 一次。
    /// </summary>
    private static Border[] CacheCoverBorders(UIElement child)
    {
        if (child is not DependencyObject d) return Array.Empty<Border>();
        if (d.GetValue(CoverBordersProperty) is Border[] cached) return cached;

        var borders = Cover.FindCoverBorders(d);
        if (borders.Length == 0) return Array.Empty<Border>();   // 不缓存"空"(见上)

        d.SetValue(CoverBordersProperty, borders);
        return borders;
    }

    /// <summary>
    /// 整面墙要离开屏幕了(切 tab / 切页)时, 把视口外的封面放掉。
    ///
    /// 只放视口外: 视口那一屏原位保留 ⇒ 切回来零等待; 视口外(占大头的几十张)照样释放 ⇒ 内存上界仍成立。
    /// 全放的话切回来要重新解码整屏, 150ms 时视口内还缺 24 张, 表现为切回来一片灰、滑一下才出来。
    /// 释放只发生在离开屏幕那一刻, 回到屏幕时 <see cref="UpdateCoverWindow"/> 会把补图区间内所有缺图的卡片
    /// 无条件贴回来(force), 即使判错也只是多解码一次, 不会永久灰。
    /// 判据用上一轮扫描记下的 inViewport(<see cref="WasInViewportProperty"/>) 而不是现算 TransformToAncestor:
    /// 这一刻 Visibility 刚变、布局正在失效, 位置不可靠; 上一次可见时的视口正是用户最后看到的画面。
    /// 真的停在不看的页面由 <see cref="ScheduleFullReleaseWhenHidden"/> 在 <see cref="HiddenReleaseDelayMs"/>
    /// 后把视口那一屏也放掉, 隐藏页面的封面不会长期常驻。
    /// </summary>
    private void ReleaseOffscreenCovers()
    {
        if (!CoverWindow.Enabled) return;

        var released = 0;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            // 视口内那一屏留着(切回来零等待) —— 见上面的说明。
            if (child is DependencyObject d && (bool)d.GetValue(WasInViewportProperty)) continue;

            foreach (var border in CacheCoverBorders(child))
            {
                Cover.Release(border);
                released++;
            }
        }
        if (released > 0) RequestTrimWhenIdle();
    }

    // ------------------------------------------------------------ 隐藏后的延迟全放

    /// <summary>
    /// "隐藏后延迟全放"的代数。每次隐藏/显示都 +1, 用来让之前排队的释放自然作废
    /// (用户在 2 秒内切回来就不该放)。
    /// </summary>
    private int _hiddenReleaseGeneration;

    /// <summary>隐藏多久后连视口那一屏也放掉。</summary>
    private const int HiddenReleaseDelayMs = 2000;

    /// <summary>
    /// 卡片墙不可见(切 tab / 切页面 / 最小化到托盘)后, 延迟把所有封面放掉。
    ///
    /// 不在隐藏那一刻立刻全放: 用户在 tab 之间快速来回点时, 2 秒宽限期让操作仍然零等待。
    /// 必须连视口那一屏也放: 首页有 4 个常驻 tab 墙, 每面墙都留着上次可见时那一屏(约 24 张 ≈ 12MB),
    /// 光隐藏 tab 就常驻几十 MB。回到这一屏时 <see cref="UpdateCoverWindow"/> 会按可见带无条件补回来
    /// (MemCache 命中则同步贴图; 没命中就多一次解码, 这是内存换观感的刻意取舍)。
    /// </summary>
    private void ScheduleFullReleaseWhenHidden()
    {
        if (!CoverWindow.Enabled) return;
        var gen = ++_hiddenReleaseGeneration;
        _ = ReleaseAllCoversWhenStillHiddenAsync(gen);
    }

    private async System.Threading.Tasks.Task ReleaseAllCoversWhenStillHiddenAsync(int gen)
    {
        await System.Threading.Tasks.Task.Delay(HiddenReleaseDelayMs);
        // await 之后正常会回到 UI 线程(WPF 的 DispatcherSynchronizationContext); 万一没有,
        // 不要跨线程碰视觉树 —— 直接放弃这一轮(下一轮隐藏/心跳还会再排)。
        if (!Dispatcher.CheckAccess()) return;
        if (gen != _hiddenReleaseGeneration) return;   // 期间又显示/隐藏过, 这一轮作废
        if (IsVisible) return;
        ReleaseAllCovers();
    }

    /// <summary>把这一面墙所有缺图的封面都补上(只在"找不到 ScrollViewer、无法按可见带判断"时用)。</summary>
    private void RestoreAllMissingCovers()
    {
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (child.Visibility == Visibility.Collapsed) continue;   // 隐藏项不补图
            foreach (var border in CacheCoverBorders(child))
            {
                if (!Cover.HasImage(border)) Cover.Restore(border, force: true);
            }
        }
    }

    /// <summary>把这一面墙所有卡片的封面引用都放开(不管在不在视口), 并解钉。</summary>
    private void ReleaseAllCovers()
    {
        var released = 0;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            foreach (var border in CacheCoverBorders(InternalChildren[i]))
            {
                if (!Cover.HasImage(border)) continue;
                Cover.Release(border);
                released++;
            }
        }
        if (released > 0) RequestTrimWhenIdle();
    }

    /// <summary>孩子 → 它的封面 Border 列表(缓存, 避免每次扫描都做一次子树遍历)</summary>
    private static readonly DependencyProperty CoverBordersProperty =
        DependencyProperty.RegisterAttached("CoverBorders", typeof(Border[]), typeof(CardWallPanel),
            new PropertyMetadata(null));

    /// <summary>
    /// 上一次扫描时这个孩子是否在严格视口内(0 ~ ViewportHeight)。
    ///
    /// 用途: 离开屏幕时只释放视口外的封面(<see cref="ReleaseOffscreenCovers"/>), 视口那一屏留着、切回来零等待。
    /// 不在离开那一刻现算: 那时 Visibility 刚变、布局正在失效, TransformToAncestor 拿到的位置不可靠。
    /// 判错的代价有限: 回到屏幕时 <see cref="UpdateCoverWindow"/> 会无条件补图, 放多了只是多解码一次。
    /// </summary>
    private static readonly DependencyProperty WasInViewportProperty =
        DependencyProperty.RegisterAttached("WasInViewport", typeof(bool), typeof(CardWallPanel),
            new PropertyMetadata(false));

    /// <summary>
    /// 这个孩子上一次被补图区间覆盖的时刻(<see cref="Environment.TickCount64"/>)。
    ///
    /// 这是"滚动时该放掉谁"的唯一判据。不用坐标: 坐标缓存会过期、TransformToAncestor 会滞后于
    /// VerticalOffset、滚到底时 ScrollableHeight 被夹住会让最后一行判定翻转, 一旦把马上要看到的
    /// 那张判成离屏就是不可逆的永久灰。时间戳是单调递增的整数, 谁早被滚过去谁就旧; 视口内的卡片
    /// 每轮扫描都会刷新它, 所以结构上不可能最旧。
    /// </summary>
    private static readonly DependencyProperty LastSeenTickProperty =
        DependencyProperty.RegisterAttached("LastSeenTick", typeof(long), typeof(CardWallPanel),
            new PropertyMetadata(0L));

    // ------------------------------------------------------------ 测量 / 排列

    protected override Size MeasureOverride(Size availableSize)
    {
        double constraintW = availableSize.Width;

        // 首次测量时墙还没有 ActualWidth(SizeChanged 要等整轮布局走完才发), 下面 EnsureLocalOverride
        // 会把孩子的本地覆盖值钉成继承来的设计宽 236 —— 它比按墙宽算出的槽宽大, 这一帧就会按 236 折行、
        // 每行少一张。先用测量约束宽度把目标算出来, 首帧就是对的列数。
        // 只在墙还没算过目标值时做(Columns == 0), 之后交给 SizeChanged / 拖动节流那条路。
        if (CardWall.GetColumns(this) == 0) CardWall.ApplyForConstraint(this, constraintW);

        foreach (UIElement child in InternalChildren)
        {
            // 隐藏项(历史页搜索未命中的卡片): 仍然要 Measure 一次 —— WPF 对 Collapsed 元素会在 Measure 里
            // 把 DesiredSize 清成 0; 跳过的话它会留着可见时的旧尺寸, 下面的折行仍会为它占一个槽。
            // 只是不再给它写 ItemWidth/CoverHeight 覆盖值。
            if (child.Visibility != Visibility.Collapsed) EnsureLocalOverride(child);

            // 与 WrapPanel(ItemWidth=NaN 路径)一致: 孩子按自己的显式 Width 自量。
            // 干净的孩子在这步直接命中 WPF 的测量缓存 —— 这就是"当帧只剩排位置"的关键。
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        // ↓↓↓ 以下与 WrapPanel.MeasureOverride 逐行同构(逐个累加, 放不下换行) ↓↓↓
        double x = 0, lineH = 0, extentW = 0, y = 0;
        bool firstInLine = true;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var size = InternalChildren[i].DesiredSize;
            if (double.IsNaN(size.Width) || double.IsNaN(size.Height)) continue;

            if (x + size.Width > constraintW && !firstInLine)
            {
                y += lineH;
                x = 0;
                lineH = 0;
                firstInLine = true;
            }
            x += size.Width;
            lineH = Math.Max(lineH, size.Height);
            extentW = Math.Max(extentW, x);
            firstInLine = false;
        }

        // 渐进泵可能还没排上(比如刚挂进树就跨档): 顺手排一次
        QueuePump();

        return new Size(
            double.IsInfinity(constraintW) ? extentW : constraintW,
            y + lineH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // 与 WrapPanel.ArrangeOverride 同构。孩子的期望尺寸在渐进切换期间是混合的
        // (有的新宽有的旧宽) —— 这只是合法的中间态, 每批切完就整体收敛, 可见区优先。
        double x = 0, lineH = 0, y = 0;
        bool firstInLine = true;

        _arrangeY.Clear();
        _arrangeBottom.Clear();
        _maxChildHeight = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            var size = child.DesiredSize;
            if (double.IsNaN(size.Width) || double.IsNaN(size.Height))
            {
                _arrangeY.Add(y);
                _arrangeBottom.Add(y);
                continue;
            }

            if (x + size.Width > finalSize.Width && !firstInLine)
            {
                y += lineH;
                x = 0;
                lineH = 0;
                firstInLine = true;
            }

            child.Arrange(new Rect(x, y, size.Width, size.Height));
            _arrangeY.Add(y);
            _arrangeBottom.Add(y + size.Height);
            if (size.Height > _maxChildHeight) _maxChildHeight = size.Height;

            x += size.Width;
            lineH = Math.Max(lineH, size.Height);
            firstInLine = false;
        }

        // 分帧填充会一批批地把新卡片塞进来(不会发 ScrollChanged), 首屏也可能一次排完
        // 却从没滚过 —— 每次排列之后都排一次封面窗口扫描(内部有 150ms 合并)。
        QueueCoverWindow();
        // 再排一次"布局稳定后立刻扫": 封面按可见带懒加载(见 Cover.OnSourceChanged),
        // 首次上屏不能等 150ms 防抖, 否则会看到一屏占位色再淡入。
        QueueCoverWindowImmediate();

        return finalSize;
    }

    // ------------------------------------------------------------ 渐进切换

    /// <summary>孩子没有本地覆盖值就补上(初值=当时的继承值)。这是"继承变化不再弄脏孩子"的前提。</summary>
    private void EnsureLocalOverride(UIElement child)
    {
        if (child.ReadLocalValue(CardWall.ItemWidthProperty) == DependencyProperty.UnsetValue)
        {
            double w = CardWall.GetItemWidth(child);          // 此刻的继承值
            child.SetValue(CardWall.ItemWidthProperty, w);
            child.SetValue(CardWall.CoverHeightProperty, CardWall.GetCoverHeight(child));
        }
    }

    private void QueuePump()
    {
        // 缩放进行中不排渐进帧: 等 ResizeSettled 后由 ConvergeForResize 一次性收敛整墙。
        // 否则拖动/最大化的每一帧都会排一轮"改 16 张 + 补偏移", 与 OnWallResized 叠成抽搐。
        if (CardWall.IsResizing)
        {
            _resizePending = true;
            return;
        }
        if (_pumpQueued) return;
        _pumpQueued = true;
        // Background 优先级 = DeferredFill 同款: 输入和渲染先走, 重活插在空闲间隙里。
        // 每次只排一跳, 不捕获长生命周期之外的引用 —— 墙被摘掉后链路自然断掉。
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, PumpStep);
    }

    private void PumpStep()
    {
        _pumpQueued = false;

        // 缩放期间不收敛(见 QueuePump): 已经排上的那一跳也要在这里让路。
        if (CardWall.IsResizing)
        {
            _resizePending = true;
            return;
        }

        var targetW = TargetWidth;
        var targetCover = TargetCover;
        if (double.IsNaN(targetW) || targetW <= 0) return;

        // 先把可见带整屏一次切过去(ConvergeBand 是一次性、不分批的): 分批切会出现
        // "一行里一半新一半旧"的中间态, 折行跟着翻一下 —— 那一帧正好在用户眼皮底下。
        // 视野外的照旧分批付(看不见)。拖动时 OnWallResized 已经切过, 这里就是一次空扫描。
        var bandChanged = ConvergeBand();

        // 再收集"还没切到目标"的孩子下标, 再按"离可见区中心近的优先"排,
        // 让用户视野里的卡片第一批就长成新宽度, 中间态尽量不进视野。
        List<int>? pending = null;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (child.Visibility == Visibility.Collapsed) continue;   // 隐藏项等重新可见时再收敛
            if (CardWall.GetItemWidth(child) != targetW ||
                CardWall.GetCoverHeight(child) != targetCover)
            {
                (pending ??= new List<int>(InternalChildren.Count)).Add(i);
            }
        }
        if (pending == null)
        {
            if (bandChanged == 0) return;   // 全部收敛, 链路自然终止
            InvalidateMeasure();
            return;
        }

        // ScrollViewer 只找一次: 排序要用它的可视带
        var sv = VisualTreeUtil.FindAncestor<ScrollViewer>(this);

        // 改尺寸之前先钉住"用户正看着的那一行"(见 EndAnchor)。这一批里可能有视野上方的卡片 ——
        // 它们一变高就把下面整屏往下顶, 不补偿就会表现为"拖动窗口边缘 / 切页 / 刷新之后页面自己在往下滑"。
        Reanchor();

        if (pending.Count > BatchSize)
        {
            // 可视带只算一次(别放进比较器 —— 那是 O(N log N) 次可视树遍历)
            double top = sv?.VerticalOffset ?? 0;
            double bottom = top + Math.Max(1, sv?.ViewportHeight ?? double.MaxValue);
            pending.Sort((a, b) => OrderByVisibleFirst(a, b, top, bottom));
            pending.RemoveRange(BatchSize, pending.Count - BatchSize);
        }

        foreach (var i in pending)
        {
            var child = InternalChildren[i];
            child.SetValue(CardWall.ItemWidthProperty, targetW);
            child.SetValue(CardWall.CoverHeightProperty, targetCover);
        }

        // 切了值的孩子已脏, 让下一轮测量/排列收走。
        // 链路的存续条件是"还有 pending"(由上面那次扫描决定), 而不是"目标又变了" ——
        // 若写成"目标没变就提前 return", 第一批切完链条就断, 整墙永远停在混合宽度。
        InvalidateMeasure();

        // 当场把这一批的布局付清, 再按锚点把偏移补回去 —— 两件事在同一个 dispatcher 回调里,
        // 中间态没有任何一帧被渲染过, 所以用户看到的是"卡片原地换了尺寸", 而不是"页面滑了一下"。
        // 代价只是把本来就要跑的那次布局提前到这一刻(渲染优先级排在 Background 之后, 总量不变)。
        if (_anchorChild != null && sv != null)
        {
            UpdateLayout();
            Reanchor();
        }

        QueuePump();
    }

    /// <summary>可见区优先: 孩子上次排列的 Y 落在 ScrollViewer 视野内的排最前, 其余按与视野的距离。</summary>
    private int OrderByVisibleFirst(int a, int b, double top, double bottom)
    {
        double ya = a < _arrangeY.Count ? _arrangeY[a] : double.MaxValue;
        double yb = b < _arrangeY.Count ? _arrangeY[b] : double.MaxValue;

        double da = DistanceToBand(ya, top, bottom);
        double db = DistanceToBand(yb, top, bottom);
        int c = da.CompareTo(db);
        // 同带内按索引稳定排序, 免得排序结果每帧乱跳
        return c != 0 ? c : a.CompareTo(b);
    }

    private static double DistanceToBand(double y, double top, double bottom)
        => y < top ? top - y : (y > bottom ? y - bottom : 0);
}
