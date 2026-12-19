using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 信息栏「N 人正在看」(2026-12-06)
    //
    // 位置: 右侧信息栏元信息行的发布日期右侧(见 PlayerWindow.xaml 的 OnlineWatchersPanel)。
    // 数据: /x/player/online/total, 每 30 秒一轮(与网页端同款统计窗口)。
    //
    // 生命周期由两处驱动:
    //   · UpdateUiFromDetail(在线视频详情到达) → RestartOnlineViewers() 起表并立即首拉一次;
    //   · ResetForNewMedia(换片/直播/本地)     → StopOnlineViewers() 停表并隐藏。
    // 关窗时 StopAllTimers() 会**反射**自动停掉本类所有 DispatcherTimer, 包括下面这个 ——
    // 所以新增定时器不需要再维护任何白名单(见 PlayerWindow.Lifetime.cs)。

    /// <summary>轮询"正在看"的定时器。null = 尚未创建(懒创建)。</summary>
    private DispatcherTimer? _onlineViewersTimer;

    /// <summary>刷新间隔。与接口的 30 秒统计窗口(ts)对齐。</summary>
    private static readonly TimeSpan OnlineViewersTick = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 为一个刚加载好的在线视频启动"正在看"轮询: 先清掉上一条的残留, 再起表并立即拉一次。
    /// 直播 / 本地文件 / 无 cid 的片源直接停表隐藏(它们没有在线稿件上下文)。
    /// </summary>
    private void RestartOnlineViewers()
    {
        HideOnlineWatchers();

        if (_isLive || _isLocalPlayback || string.IsNullOrEmpty(_currentBvid) || _currentCid <= 0)
        {
            _onlineViewersTimer?.Stop();
            return;
        }

        if (_onlineViewersTimer == null)
        {
            _onlineViewersTimer = new DispatcherTimer { Interval = OnlineViewersTick };
            _onlineViewersTimer.Tick += (_, _) => _ = RefreshOnlineViewersAsync();
        }
        _onlineViewersTimer.Start();

        // 首拉立即发: 用户一进来就能看到人数, 不必等 30 秒。
        _ = RefreshOnlineViewersAsync();
    }

    /// <summary>停止轮询并隐藏(由 ResetForNewMedia 在换片/直播/本地时统一调用)。</summary>
    private void StopOnlineViewers()
    {
        _onlineViewersTimer?.Stop();
        HideOnlineWatchers();
    }

    /// <summary>
    /// 拉一次在线人数并刷新界面。
    ///
    /// ★ 防串台: 请求前后各取一次 bvid/cid 快照, 回来时若已换片/换分P 就丢弃这次结果 ——
    ///   与弹幕/字幕/相关视频同一条闸门思路。
    /// ★ 失败不清空: ok=false(网络抖动 / -412)时直接返回, 界面上保留上一次的数字, 避免闪烁。
    /// </summary>
    private async Task RefreshOnlineViewersAsync()
    {
        if (_closing || _isLive || _isLocalPlayback) return;

        var bvid = _currentBvid;
        var cid = _currentCid;
        var aid = _aid;
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return;

        var (ok, _, totalRaw, countRaw, showTotal, showCount) =
            await Svc.Api.GetVideoOnlineViewersAsync(bvid, cid, aid);

        // await 期间可能关窗/换片/换直播: 先确认还是同一条再落地。
        if (_closing || _isLive || _isLocalPlayback) return;
        if (bvid != _currentBvid || cid != _currentCid) return;
        if (!ok) return;

        ApplyOnlineWatchers(OnlineViewerPolicy.BuildText(totalRaw, countRaw, showTotal, showCount));
    }

    /// <summary>把展示串写到信息栏; text 为空则整块隐藏, 同时收起日期末尾的分隔点。</summary>
    private void ApplyOnlineWatchers(string? text)
    {
        if (OnlineWatchersPanel == null || OnlineWatchersText == null) return;

        if (string.IsNullOrEmpty(text))
        {
            OnlineWatchersPanel.Visibility = Visibility.Collapsed;
            // ★ 分隔点在**上一组(发布日期)的末尾**(2026-12-10, issue #161 改 WrapPanel 时):
            //   放在人数这一组开头的话, 换行后的新行会以孤零零的「·」起头。
            //   没有人数时必须一起收起, 否则日期后面会留下一个悬空的「·」。
            if (OnlineWatchersSeparator != null) OnlineWatchersSeparator.Visibility = Visibility.Collapsed;
            return;
        }

        OnlineWatchersText.Text = text;
        OnlineWatchersPanel.Visibility = Visibility.Visible;
        if (OnlineWatchersSeparator != null) OnlineWatchersSeparator.Visibility = Visibility.Visible;
    }

    private void HideOnlineWatchers() => ApplyOnlineWatchers(null);
}
