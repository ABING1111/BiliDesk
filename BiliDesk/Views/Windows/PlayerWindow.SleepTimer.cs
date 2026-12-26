using System;
using System.Windows;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Views.Windows;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : PlayerSurface
{
    /// <summary>睡眠定时策略。跨片/跨听视频保持, 窗口关闭时取消。</summary>
    private readonly SleepTimerPolicy _sleepTimer = new();

    /// <summary>每秒刷新“剩余 m:ss”并检查到点; 由 StopAllTimers 自动停。</summary>
    private DispatcherTimer? _sleepUiTimer;

    /// <summary>定时暂停动作的在途闸, 避免同一拍里重复 Pause/Toast。</summary>
    private bool _sleepPausing;

    private void OnListenSleepClick(object sender, RoutedEventArgs e) => OpenSleepTimerDialog();

    private void OpenSleepTimerDialog()
    {
        if (_closing) return;
        var dialog = new SleepTimerWindow(
            _sleepTimer.Remaining(DateTime.Now),
            _sleepTimer.Elapsed)
        {
            Owner = HostWindow
        };
        if (dialog.ShowDialog() != true) return;

        if (dialog.Cleared)
        {
            CancelSleepTimer();
            Svc.Toast.Show("已取消定时关闭");
            return;
        }

        if (dialog.SelectedMinutes > 0) StartSleepTimer(dialog.SelectedMinutes);
    }

    private void StartSleepTimer(int minutes)
    {
        if (!_sleepTimer.Start(DateTime.Now, minutes)) return;
        EnsureSleepUiTimer();
        UpdateSleepTimerUi();
        Svc.Toast.Show($"已设置 {minutes} 分钟定时关闭");
    }

    private void CancelSleepTimer()
    {
        _sleepTimer.Cancel();
        _sleepUiTimer?.Stop();
        UpdateSleepTimerUi();
    }

    private void EnsureSleepUiTimer()
    {
        if (_sleepUiTimer == null)
        {
            _sleepUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _sleepUiTimer.Tick += (_, _) => OnSleepUiTick();
        }
        _sleepUiTimer.Start();
    }

    private void OnSleepUiTick()
    {
        if (_closing) return;
        if (_sleepTimer.IsDue(DateTime.Now))
        {
            _sleepUiTimer?.Stop();
            PauseForSleepTimer();
            UpdateSleepTimerUi();
            return;
        }
        UpdateSleepTimerUi();
    }

    private void PauseForSleepTimer()
    {
        if (_sleepPausing || _closing) return;
        _sleepPausing = true;
        try
        {
            if (EngineIsPlaying)
            {
                EnginePause();
                UpdatePlayButton();
                SyncProgressNow();
            }
            Svc.Toast.Show("定时已结束，已暂停播放");
        }
        finally
        {
            _sleepPausing = false;
        }
    }

    /// <summary>把剩余时间写到听视频面板的定时按钮上; 没有活动定时时显示“定时关闭”。</summary>
    private void UpdateSleepTimerUi()
    {
        if (ListenSleepButton == null) return;
        var remaining = _sleepTimer.Remaining(DateTime.Now);
        if (remaining is { } left)
        {
            ListenSleepButton.Content = FormatSleepRemaining(left) + " 后暂停";
            return;
        }

        ListenSleepButton.Content = _sleepTimer.Elapsed ? "定时已结束" : "定时关闭";
    }

    private static string FormatSleepRemaining(TimeSpan left)
    {
        var seconds = (int)Math.Ceiling(left.TotalSeconds);
        return seconds >= 3600
            ? $"{seconds / 3600}:{seconds % 3600 / 60:D2}:{seconds % 60:D2}"
            : $"{seconds / 60}:{seconds % 60:D2}";
    }
}
