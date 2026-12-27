using System;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : PlayerSurface
{
    // ------------------------------------------------------------ Toast

    private DispatcherTimer? _localToastTimer;

    /// <summary>本地提示代次: 新提示或强制隐藏时自增, 让旧定时器 Tick / 旧淡出 Completed 作废。</summary>
    private int _localToastGen;

    /// <summary>
    /// 播放器窗口内的轻提示(投币成功 / 已加入稍后再看 / 关注成功…)。
    /// 订阅的是全局 <see cref="Services.Svc.Toast"/> 的 Shown 事件(见 Ctor/Lifetime)。
    /// </summary>
    private void OnToast(string msg) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_closing) return;
        ShowLocalToast(msg);
    }));

    private void ShowLocalToast(string msg)
    {
        if (LocalToastBorder == null || LocalToastText == null) return;
        var gen = ++_localToastGen;
        LocalToastText.Text = msg;
        LocalToastBorder.Visibility = Visibility.Visible;
        // 淡入前必须先摘掉上一次的动画并归位: 连发两条 Toast 时上一次的淡出动画可能还挂着,
        // 不摘的话新淡入的起点会读到动画当前值(可能已是 0), 这条 Toast 便从 0 淡到 0.95, 等于看不见。
        LocalToastBorder.BeginAnimation(OpacityProperty, null);
        LocalToastBorder.Opacity = 0.95;
        LocalToastBorder.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.95, 1, TimeSpan.FromMilliseconds(160))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop });

        _localToastTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _localToastTimer = timer;
        timer.Tick += (_, _) =>
        {
            // 只停自己: 闭包抓 timer 而不是读字段 _localToastTimer, 否则旧计时器迟到的一拍会误停新提示的计时器。
            timer.Stop();
            if (gen != _localToastGen) return;
            if (!ReferenceEquals(_localToastTimer, timer)) return;
            _localToastTimer = null;
            var a = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(280))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            a.Completed += (_, _) =>
            {
                if (gen != _localToastGen) return;
                // 淡出结束后摘掉动画并归位: 不摘的话 Opacity 被动画钉在 0,
                // 下一条 Toast 即使 Visible 也完全透明。
                LocalToastBorder.BeginAnimation(OpacityProperty, null);
                LocalToastBorder.Opacity = 0.95;
                LocalToastBorder.Visibility = Visibility.Collapsed;
            };
            LocalToastBorder.BeginAnimation(OpacityProperty, a);
        };
        timer.Start();
    }

    /// <summary>
    /// 立刻收起本地 Toast 并作废在途计时/淡出。关闭、休眠、换片时调用 ——
    /// 只停定时器不收起控件, 暖池复用后旧提示会永久停在右上角。
    /// </summary>
    private void HideLocalToast()
    {
        _localToastGen++;
        _localToastTimer?.Stop();
        _localToastTimer = null;
        if (LocalToastBorder == null) return;
        LocalToastBorder.BeginAnimation(OpacityProperty, null);
        LocalToastBorder.Opacity = 0.95;
        LocalToastBorder.Visibility = Visibility.Collapsed;
    }
}
