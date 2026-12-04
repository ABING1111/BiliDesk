using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    public CommentItem? Comment { get; }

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

        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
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
        Reflow();
    }

    private void OnOwnerGeometryChanged(object? sender, EventArgs e)
    {
        if (!IsOwnerUsable()) { Close(); return; }
        Reflow();
    }

    private bool IsOwnerUsable()
        => _owner != null && CommentCardPlacement.OwnerUsable(
            _owner.IsVisible, _owner.WindowState == WindowState.Minimized);

    /// <summary>与播放器客户端矩形严格重合, 并按可用高度收窄卡片。</summary>
    private void Reflow()
    {
        if (_owner == null) return;
        var (x, y, w, h) = CommentCardPlacement.Overlay(
            _owner.Left, _owner.Top, _owner.ActualWidth, _owner.ActualHeight);
        if (w <= 0 || h <= 0) return;

        Left = x;
        Top = y;
        Width = w;
        Height = h;

        CardBorder.MaxWidth = Math.Max(320, w - CommentCardPlacement.EdgePadding * 2);
        CardBorder.MaxHeight = CommentCardPlacement.CardMaxHeight(h);
    }

    private void OnScrimClick(object sender, MouseButtonEventArgs e)
    {
        // 点在卡片内部 → 不关闭; 只有点遮罩空白才关。
        if (CardBorder != null && CardBorder.IsMouseOver) return;
        Close();
        e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Close();
        e.Handled = true;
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
