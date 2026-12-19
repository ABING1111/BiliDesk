using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 合集订阅(2026-12-13)
    //
    // 入口: 合集面板(右侧滑出的 SeasonPanel)标题下方那颗按钮。
    // ★ 为什么在播放器里也要给: 用户从首页/推荐点进合集里的一集时, 不会特意去 UP 主页找
    //   "合集和系列"再点进详情页订阅 —— 那里太深了。播到一半想追更, 就地一个按钮最直接。
    // ★ 只对 **UGC 合集** 显示(番剧选集是合成出来的 SeasonInfo, 没有 season_id 可订)。
    // ★ 未登录不显示: /x/web-interface/archive/relation 匿名返回 -101(实测),
    //   显示成"未订阅"会骗人。

    /// <summary>当前合集的订阅状态: null = 未知/查询中(按钮隐藏), true/false = 已订阅/未订阅。</summary>
    private bool? _seasonSubscribed;

    /// <summary>订阅请求在途(防连点)。</summary>
    private bool _seasonSubscribeBusy;

    /// <summary>查询订阅状态用的代次: 换片/换合集时让在途响应作废。</summary>
    private int _seasonSubscribeGen;

    /// <summary>
    /// 合集数据落地后刷新订阅按钮(由 <see cref="ApplySeason"/> 调用)。
    ///
    /// ★ 只有"真的是 UGC 合集"才查: 番剧(_bangumi != null)走的是合成 SeasonInfo,
    ///   它的 SeasonId 是番剧 season_id, 拿它去调 fav/season 是错的。
    /// </summary>
    private void UpdateSeasonSubscribeState()
    {
        _seasonSubscribed = null;
        _seasonSubscribeGen++;
        if (BtnSeasonSubscribe != null) BtnSeasonSubscribe.Visibility = Visibility.Collapsed;

        if (_closing || _season == null || _season.SeasonId <= 0) return;
        if (_bangumi != null) return;                 // 番剧选集不是 UGC 合集
        if (!Svc.Session.HasLogin) return;            // 未登录: 不显示(接口返回 -101)
        if (string.IsNullOrEmpty(_currentBvid)) return;

        var gen = _seasonSubscribeGen;
        var bvid = _currentBvid;
        var aid = _aid;
        _ = LoadSeasonSubscribeStateAsync(gen, bvid, aid);
    }

    private async Task LoadSeasonSubscribeStateAsync(int gen, string bvid, long aid)
    {
        try
        {
            var (ok, _, subscribed) = await Svc.Api.GetCollectionSubscribedAsync(bvid, aid);
            if (_closing || gen != _seasonSubscribeGen) return;
            if (!ok) return;   // 查询失败: 保持隐藏, 不误显示"未订阅"

            _seasonSubscribed = subscribed;
            ApplySeasonSubscribeUi();
        }
        catch
        {
            // 静默: 查不到就不给按钮
        }
    }

    /// <summary>按当前状态刷新按钮的文案/配色/可见性。</summary>
    private void ApplySeasonSubscribeUi()
    {
        if (BtnSeasonSubscribe == null || BtnSeasonSubscribeText == null) return;

        if (_seasonSubscribed == null || _bangumi != null)
        {
            BtnSeasonSubscribe.Visibility = Visibility.Collapsed;
            return;
        }

        var subscribed = _seasonSubscribed == true;
        BtnSeasonSubscribeText.Text = subscribed ? "已订阅" : "订阅合集";
        if (BtnSeasonSubscribeIcon != null)
            BtnSeasonSubscribeIcon.Text = subscribed ? "\uE73E" : "\uE710";
        BtnSeasonSubscribe.ToolTip = subscribed
            ? "点击取消订阅这个合集"
            : "订阅这个合集, 更新会出现在「我的订阅」";

        // ★ 两态换 Style 而不是换颜色: 未订阅是主行动(强调色), 已订阅是反向操作(次级)。
        //   换 Style 会让模板重建, 所以文案/图标要在换完之后再写一次(见上面的顺序)。
        var styleKey = subscribed ? "SubtleButtonStyle" : "AccentButtonStyle";
        if (TryFindResource(styleKey) is Style style) BtnSeasonSubscribe.Style = style;

        BtnSeasonSubscribe.Visibility = Visibility.Visible;
    }

    /// <summary>点订阅按钮: 订阅 / 取消订阅(取消要确认)。</summary>
    private async void OnSeasonSubscribeClick(object sender, RoutedEventArgs e)
    {
        if (_closing || _seasonSubscribeBusy || _season == null) return;
        if (_seasonSubscribed == null) return;
        if (_season.SeasonId <= 0) return;

        var want = !(_seasonSubscribed == true);
        if (!want && !Views.Windows.ConfirmDialog.Show(
                $"取消订阅「{_season.Title}」? 之后可以在合集面板里重新订阅。", "取消订阅", "取消订阅"))
            return;

        var previous = _seasonSubscribed;
        _seasonSubscribeBusy = true;
        _seasonSubscribed = want;   // 乐观更新
        ApplySeasonSubscribeUi();
        try
        {
            var (ok, err) = await Svc.Api.SetCollectionSubscribedAsync(_season.SeasonId, want);
            if (_closing) return;
            if (ok)
            {
                CollectionSubscriptionState.NotifyChanged();
                Svc.Toast.Show(want ? "已订阅合集" : "已取消订阅");
                return;
            }
            _seasonSubscribed = previous;
            ApplySeasonSubscribeUi();
            Svc.Toast.Show(err ?? (want ? "订阅失败" : "取消订阅失败"));
        }
        catch (Exception ex)
        {
            if (_closing) return;
            _seasonSubscribed = previous;
            ApplySeasonSubscribeUi();
            Svc.Toast.Show(ex.Message);
        }
        finally
        {
            _seasonSubscribeBusy = false;
        }
    }

    /// <summary>换片时清掉订阅按钮(由 ResetForNewMedia 调用)。</summary>
    private void ResetSeasonSubscribeForNewMedia()
    {
        _seasonSubscribed = null;
        _seasonSubscribeBusy = false;
        _seasonSubscribeGen++;
        if (BtnSeasonSubscribe != null) BtnSeasonSubscribe.Visibility = Visibility.Collapsed;
    }
}
