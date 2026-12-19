using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using BiliDesk.Helpers;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

/// <summary>
/// 播放器 · **播放顺序**(2026-12-06)。
///
/// 分片职责: 「播放全部」(稍后再看 / 收藏夹) 会话里的**清单展示与跳转**。
///   · 会话期间信息栏 tab 行出现「播放顺序」入口, 点开是一块和「合集」同款的浮层列表;
///   · 列表 = 本次播放全部的完整清单(顺序 / 封面 / 标题 / 时长), 当前正在播的那条高亮并居中;
///   · 点任意一条 → 本窗口内换片到该条, 并**从它开始按原顺序继续往下播**。
///
/// ★ 与「合集 / 分P」的关系(用户明确要求"不要冲突"):
///   播放全部期间**隐藏**「合集」「分P」入口(见 UpdateSeasonButtonState / ApplyPages),
///   三块面板互斥; 而自动连播在强制队列模式下本来就只读外部队列, 不会误接分P/合集/相关视频。
///
/// ★ 与 <see cref="PlayerWindow.Autoplay"/> 的配合:
///   清单顺序 = `_playOrderItems`, 排队链 = `_autoPlayVideoChain`(= 清单去掉首条),
///   两者下标一一对应 ⇒ **当前播放下标 == `_autoPlayVideoCursor`**(详见 PlayAll 的说明)。
///   跳转时只改游标, 不重建队列, 因此后续仍然按原顺序推进。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>
    /// 本次「播放全部」的完整清单(含正在播的第一条), 面板的唯一数据源。
    /// ★ 引用类型, 自检不审; 登记在 <c>PersistentFields</c>: 一场会话跨多条视频, 换片不能清。
    ///   清它的唯一入口是 <see cref="EndPlayOrderSessionUi"/>。
    /// </summary>
    private List<PlayAllItem>? _playOrderItems;

    /// <summary>
    /// 「播放顺序」面板是否展开。
    /// ★ 登记在 <c>PersistentFields</c>: 用户开着面板一路挑着看是常态, 换片收起很烦
    ///   (与合集面板 <c>_seasonOpen</c> 同一套语义)。
    /// </summary>
    private bool _playAllOpen;

    /// <summary>当前是否处于「播放全部」会话(有清单即算)。</summary>
    private bool IsPlayOrderSession => _playOrderItems is { Count: > 0 };

    // ---------------------------------------------------------------- 入口 / 面板

    /// <summary>刷新「播放顺序」入口的显隐与高亮态。</summary>
    private void UpdatePlayOrderButtonState()
    {
        if (BtnPlayOrder == null) return;
        BtnPlayOrder.Visibility = IsPlayOrderSession ? Visibility.Visible : Visibility.Collapsed;
        BtnPlayOrder.Tag = _playAllOpen ? "on" : "off";
    }

    /// <summary>
    /// 换片加载完成后刷新面板内容(由 <see cref="LoadVideoAsync"/> 在 ApplySeason/ApplyPages 之后调用)。
    /// ★ 每次换片都要重设 SelectedItem / 文案: 自动连播推进后当前条变了, 面板要跟着高亮。
    /// </summary>
    private void ApplyPlayOrderUi()
    {
        UpdatePlayOrderButtonState();
        if (!IsPlayOrderSession)
        {
            ClosePlayOrderPanel();
            return;
        }

        var items = _playOrderItems!;
        var idx = _autoPlayVideoCursor;
        if (idx < 0 || idx >= items.Count) idx = 0;

        if (PlayOrderList != null)
        {
            PlayOrderList.ItemsSource = items;
            PlayOrderList.SelectedItem = items[idx];
        }
        if (PlayOrderMetaText != null)
            PlayOrderMetaText.Text = $"共 {items.Count} 个 · 正在播放第 {idx + 1} 个";

        if (_playAllOpen && PlayOrderPanel != null)
        {
            PlayOrderPanel.Visibility = Visibility.Visible;
            if (PlayOrderList != null) ScrollListToItemCentered(PlayOrderList, items[idx]);
        }
    }

    private void OnPlayOrderToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closing || !IsPlayOrderSession || PlayOrderPanel == null) return;
        if (_playAllOpen) ClosePlayOrderPanel();
        else OpenPlayOrderPanel();
    }

    private void OnPlayOrderCloseClick(object sender, RoutedEventArgs e) => ClosePlayOrderPanel();

    private void OpenPlayOrderPanel()
    {
        if (_closing || PlayOrderPanel == null || !IsPlayOrderSession) return;

        // 三块浮层互斥: 同一块信息栏只能出现一个, 否则会互相盖住。
        CloseSeasonPanel();
        ClosePagesPopup();

        _playAllOpen = true;
        PlayOrderPanel.Visibility = Visibility.Visible;
        UpdatePlayOrderButtonState();

        var items = _playOrderItems!;
        var idx = _autoPlayVideoCursor;
        if (idx < 0 || idx >= items.Count) idx = 0;

        if (PlayOrderList != null)
        {
            PlayOrderList.ItemsSource = items;
            PlayOrderList.SelectedItem = items[idx];
            ScrollListToItemCentered(PlayOrderList, items[idx]);
        }
        if (PlayOrderMetaText != null)
            PlayOrderMetaText.Text = $"共 {items.Count} 个 · 正在播放第 {idx + 1} 个";
        if (PlayOrderHint != null)
            PlayOrderHint.Text = "点任意视频，从它继续按顺序播放";
    }

    private void ClosePlayOrderPanel()
    {
        _playAllOpen = false;
        if (PlayOrderPanel != null) PlayOrderPanel.Visibility = Visibility.Collapsed;
        UpdatePlayOrderButtonState();
    }

    /// <summary>
    /// 结束「播放全部」会话的界面态(清单 / 面板 / 入口一起收干净)。
    /// ★ 必须在"离开本次会话"的所有路径上调用 —— 打开普通视频 / 直播 / 本地文件,
    ///   以及用户手动换到别的视频(见 EnsureAutoPlaySession 的强制队列分支)。
    /// ★ 幂等: 可以重复调用。
    /// </summary>
    private void EndPlayOrderSessionUi()
    {
        _playOrderItems = null;
        _playAllOpen = false;
        if (PlayOrderPanel != null) PlayOrderPanel.Visibility = Visibility.Collapsed;
        UpdatePlayOrderButtonState();
    }

    // ---------------------------------------------------------------- 选中 / 换片

    private void OnPlayOrderItemSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_closing || PlayOrderList == null) return;
        if (PlayOrderList.SelectedItem is not PlayAllItem item) return;

        var index = item.Index - 1;
        // 选中的就是当前正在播的那条: 不做任何换片动作。
        // (ApplyPlayOrderUi / OpenPlayOrderPanel 给 SelectedItem 赋值也会走到这里, 必须能自己短路)
        if (index == _autoPlayVideoCursor &&
            string.Equals(item.Bvid, _currentBvid, StringComparison.Ordinal))
            return;

        _ = SwitchToPlayOrderItemAsync(index);
    }

    /// <summary>
    /// 跳到清单里的第 <paramref name="index"/> 条(0 起) → 本窗口换片。
    ///
    /// ★ 不调 <c>Svc.Player.PlayVideo</c>: 那条路在窗口不可复用时会新建一个播放器窗口,
    ///   而播放全部必须留在本窗口(与 SwitchToAutoPlayEntryAsync / SwitchToSeasonEpisodeAsync 同理)。
    /// ★ 复用 <see cref="_switchingSeasonEpisode"/> 闸门: 与"点合集里的一集"是同一件事(换 bvid),
    ///   共用一个闸门才能挡住连点导致的两条 LoadVideoAsync 叠跑。
    /// ★ **不调 ResetAutoPlaySession**: 强制会话必须延续; 先把 `_autoPlayExpectedBvid` 设成目标,
    ///   加载开头 EnsureAutoPlaySession 就会判定"连播自己接上的"而保留队列。游标直接改成
    ///   目标下标, 于是播完这一条后仍按原顺序继续(必要时回退重播更早的条目)。
    /// </summary>
    private async Task SwitchToPlayOrderItemAsync(int index)
    {
        if (_closing) return;
        var items = _playOrderItems;
        if (items == null || index < 0 || index >= items.Count) return;
        if (_switchingSeasonEpisode) return;

        var item = items[index];
        if (string.IsNullOrEmpty(item.Bvid)) return;
        if (string.Equals(item.Bvid, _currentBvid, StringComparison.Ordinal) &&
            index == _autoPlayVideoCursor)
            return;

        _switchingSeasonEpisode = true;
        try
        {
            _autoPlayVideoCursor = index;
            _autoPlayExpectedBvid = item.Bvid;
            CancelAutoPlayCountdown();

            WritePlayerDebug($"[PlayOrder] 跳转 → #{index + 1} {item.Bvid} {item.Title}\n");

            await StopPlayerAsync();
            if (_closing) return;

            _currentBvid = item.Bvid;
            _isLocalPlayback = false;
            _isLive = false;
            _liveRoomId = 0;
            ResetForNewMedia();
            await LoadVideoAsync(0);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
        finally
        {
            _switchingSeasonEpisode = false;
        }
    }
}
