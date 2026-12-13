using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Views.Controls;

namespace BiliDesk.Views.Windows;

/// <summary>
/// 覆盖在播放器之上的「评论卡片」窗(见 XAML 头部说明)。
///
/// ★ 只做"承载 + 贴合播放器 + 关闭", 具体内容与操作全部交给 <see cref="CommentCardView"/>。
/// ★ 贴合采用 DIP 几何: 卡片窗与播放器在同一台显示器上, Left/Top/Width/Height 的 DIP
///   与 owner 完全对应(播放器是 WindowStyle=None + WindowChrome, 客户区=窗口矩形)。
/// </summary>
public partial class CommentCardWindow : Window
{
    private readonly Window? _owner;

    /// <summary>本卡片正在展示的评论(宿主据此判断"删的是不是这张卡")。</summary>
    public CommentItem? Comment { get; private set; }

    /// <summary>
    /// 用户关闭(点遮罩/右上角/Esc)时是否只**隐藏**留作复用(2026-12-04)。
    /// true = 隐藏, 下次打开复用(秒开); 宿主真正要销毁时把它置 false 再 Close。
    /// </summary>
    public bool ReuseOnHide { get; set; } = true;

    /// <summary>卡片内容控件(供宿主注入回调)。</summary>
    public CommentCardView View => CardView;

    public CommentCardWindow(CommentItem comment, ICommentCardHost host, Window? owner)
    {
        InitializeComponent();
        Comment = comment;
        _owner = owner;
        FontFamily = UiFont.Current;

        if (owner != null)
        {
            try { Owner = owner; } catch { /* owner 句柄异常时退化为独立窗 */ }
        }

        CardView.Host = host;
        CardView.SetComment(comment);

        // 卡片正文里的「空降时间点」点击 → 交给宿主(播放器)跳转(2026-12-12)。
        // ★ 挂在本窗: 卡片内容与楼中楼回复里的 CommentText 都以冒泡路由事件上到这里。
        AddHandler(CommentText.TimestampJumpEvent,
            new EventHandler<TimestampJumpEventArgs>(OnTimestampJump));

        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        // 鼠标侧键 = 关闭评论卡片(2026-12-15 用户要求"给评论卡片补上侧键退出")。
        PreviewMouseDown += OnPreviewMouseDown;
        Closed += OnClosed;

        if (owner != null)
        {
            owner.LocationChanged += OnOwnerGeometryChanged;
            owner.SizeChanged += OnOwnerGeometryChanged;
            owner.StateChanged += OnOwnerStateChanged;
            owner.Closed += OnOwnerClosed;
        }

        // Show 前先摆好位置, 避免先在屏幕默认位置闪一帧
        Reflow();
    }

    /// <summary>
    /// 复用同一张卡片窗口时换一条评论(2026-12-04: 修"打开卡片不是秒开")。
    /// 不再 new Window / 重新解析 XAML, 只重绑内容并重新贴合播放器。
    /// </summary>
    public void SetComment(CommentItem comment)
    {
        Comment = comment;
        CardView.SetComment(comment);
        Reflow();
        // 换片时卡片只是 Hide 起来复用: 这里必须负责重新显示, 否则"打开"了却看不见。
        if (!IsVisible)
        {
            Show();
            Reflow();
            Activate();
            BtnClose?.Focus();
        }
        else
        {
            Activate();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Reflow();
        Activate();
        // 让键盘焦点落在本窗内, Esc 才能走到 PreviewKeyDown
        BtnClose?.Focus();
    }

    private void OnOwnerClosed(object? sender, EventArgs e) => Close();

    private void OnOwnerStateChanged(object? sender, EventArgs e)
    {
        if (!IsOwnerUsable()) { Close(); return; }
        if (!IsVisible) return;
        Reflow();
    }

    private void OnOwnerGeometryChanged(object? sender, EventArgs e)
    {
        if (!IsOwnerUsable()) { Close(); return; }
        if (!IsVisible) return;
        Reflow();
    }

    private bool IsOwnerUsable()
        => _owner != null && CommentCardPlacement.OwnerUsable(
            _owner.IsVisible, _owner.WindowState == WindowState.Minimized);

    /// <summary>与播放器客户端矩形严格重合, 并按可用高度收窄卡片。</summary>
    private void Reflow()
    {
        if (_owner == null) return;

        var (x, y, w, h) = MeasureOwnerClientDip();
        if (w <= 0 || h <= 0) return;

        Left = x;
        Top = y;
        Width = w;
        Height = h;

        CardBorder.MaxWidth = Math.Max(320, w - CommentCardPlacement.EdgePadding * 2);
        CardBorder.MaxHeight = CommentCardPlacement.CardMaxHeight(h);
    }

    /// <summary>
    /// 取 owner 当前**客户区**的 DIP 覆盖矩形。
    /// ★ 用客户区左上角的屏幕坐标 + 当前客户区尺寸, 而不是 owner.Left/Top ——
    ///   最大化后 Left/Top 停留在还原位置(见 <see cref="CommentCardPlacement.OverlayFromClient"/>)。
    /// </summary>
    private (double X, double Y, double Width, double Height) MeasureOwnerClientDip()
    {
        var owner = _owner;
        if (owner == null) return (0, 0, 0, 0);
        try
        {
            var origin = owner.PointToScreen(new Point(0, 0));   // 客户区左上角(屏幕物理像素)
            var dpi = GetDpiScale(owner);
            var w = owner.ActualWidth * dpi.X;
            var h = owner.ActualHeight * dpi.Y;
            if (w <= 0 || h <= 0) throw new InvalidOperationException("owner has no size");
            return CommentCardPlacement.OverlayFromClient(origin.X, origin.Y, w, h, dpi.X, dpi.Y);
        }
        catch
        {
            // 极端兜底(还没实体化/句柄无效): 退回老算法, 至少不会抛
            return CommentCardPlacement.Overlay(
                owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
        }
    }

    private static (double X, double Y) GetDpiScale(Visual visual)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1,
                dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1);
    }

    /// <summary>用户主动关闭: 默认只隐藏以便复用; 宿主销毁流程会先把 ReuseOnHide 置 false。</summary>
    private void Dismiss()
    {
        if (ReuseOnHide)
        {
            try { Hide(); return; } catch { /* 隐藏失败就退回关闭 */ }
        }
        Close();
    }

    private void OnScrimClick(object sender, MouseButtonEventArgs e)
    {
        // 点在卡片内部 → 不关闭; 只有点遮罩空白才关。
        if (CardBorder != null && CardBorder.IsMouseOver) return;
        Dismiss();
        e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();

    /// <summary>
    /// 卡片里点了空降时间点: 交给宿主跳转(2026-12-12)。
    /// ★ 宿主不支持(消息页卡片)时时间点根本不会被画成链接(见 CommentCardView 的
    ///   SetShowTimestamps), 这里的判据只是兜底。
    /// </summary>
    private void OnTimestampJump(object? sender, TimestampJumpEventArgs e)
    {
        var host = CardView?.Host;
        if (e.Handled || host == null || !host.SupportsTimestampSeek) return;
        e.Handled = true;
        host.SeekToTimestamp(e.Milliseconds);
        // ★ 卡片是铺满播放器的遮罩: 跳完就收起, 否则用户只听到声音、看不到跳过去的画面。
        host.CloseCard();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Dismiss();
        e.Handled = true;
    }

    /// <summary>
    /// 鼠标侧键 = 关闭卡片(2026-12-15)。两边的侧键都认, 与图片查看器同一套手感;
    /// 走隧道(Preview)是为了抢在遮罩/卡片内容的 MouseDown 之前。
    /// </summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1 || e.ChangedButton == MouseButton.XButton2)
        {
            Dismiss();
            e.Handled = true;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_owner != null)
        {
            _owner.LocationChanged -= OnOwnerGeometryChanged;
            _owner.SizeChanged -= OnOwnerGeometryChanged;
            _owner.StateChanged -= OnOwnerStateChanged;
            _owner.Closed -= OnOwnerClosed;
        }
        if (CardView != null) CardView.Host = null;
    }
}
