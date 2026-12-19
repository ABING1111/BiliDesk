using System;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ Toast

    private System.Windows.Threading.DispatcherTimer? _localToastTimer;

    /// <summary>
    /// 播放器窗口内的轻提示(投币成功 / 已加入稍后再看 / 关注成功…)。
    /// 订阅的是全局 <see cref="Services.Svc.Toast"/> 的 Shown 事件(见 Ctor/Lifetime)。
    /// </summary>
    private void OnToast(string msg) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_closing) return;
        LocalToastText.Text = msg;
        LocalToastBorder.Visibility = Visibility.Visible;
        // ★ 淡入前必须先摘掉上一次的动画 + 归位: 连发两条 Toast 时(投币成功又来一条提示),
        //   上一次的淡出动画可能还挂着。不摘的话新淡入的起点读到的是"动画当前值"
        //   (可能已经是 0), 于是这条 Toast 是从 0 淡到 0.95 —— **等于看不见**。
        LocalToastBorder.BeginAnimation(OpacityProperty, null);
        LocalToastBorder.Opacity = 0.95;
        LocalToastBorder.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.95, 1, TimeSpan.FromMilliseconds(160))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop });
        _localToastTimer?.Stop();
        _localToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _localToastTimer.Tick += (_, _) =>
        {
            _localToastTimer.Stop();
            var a = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(280))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            a.Completed += (_, _) =>
            {
                // ★ 淡出结束后把动画摘掉并归位: 不摘的话 Opacity 被动画钉在 0,
                //   下一条 Toast 即使 Visible 也完全不显示(整块透明)。
                LocalToastBorder.BeginAnimation(OpacityProperty, null);
                LocalToastBorder.Opacity = 0.95;
                LocalToastBorder.Visibility = Visibility.Collapsed;
            };
            LocalToastBorder.BeginAnimation(OpacityProperty, a);
        };
        _localToastTimer.Start();
    }));
}
