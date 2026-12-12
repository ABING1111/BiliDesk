using System;
using System.Globalization;
using System.Windows;
using BiliDesk.Helpers;

namespace BiliDesk.Views.Windows;

/// <summary>睡眠定时选择框: 预设分钟数 + 自定义 1–1440 分钟。</summary>
public partial class SleepTimerWindow : FluentWindow
{
    private bool _custom;

    public SleepTimerWindow(TimeSpan? remaining, bool elapsed)
    {
        InitializeComponent();
        if (remaining is { } left)
        {
            CurrentText.Text = $"当前定时剩余 {FormatRemaining(left)}，重新设置将从现在开始计时。";
            BtnClear.Visibility = Visibility.Visible;
        }
        else if (elapsed)
        {
            CurrentText.Text = "上一次定时已经结束，播放已暂停。";
        }
        else
        {
            CurrentText.Text = "到时暂停播放。";
        }
    }

    /// <summary>用户选择的分钟数; 0 = 没有有效选择。</summary>
    public int SelectedMinutes { get; private set; }

    /// <summary>用户点了「取消定时」。</summary>
    public bool Cleared { get; private set; }

    private void OnPresetChecked(object sender, RoutedEventArgs e)
    {
        _custom = false;
        if (CustomPanel != null) CustomPanel.Visibility = Visibility.Collapsed;
        if (sender is FrameworkElement { Tag: string tag } &&
            int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
            SelectedMinutes = minutes;
    }

    private void OnCustomChecked(object sender, RoutedEventArgs e)
    {
        _custom = true;
        if (CustomPanel != null) CustomPanel.Visibility = Visibility.Visible;
        if (MinutesBox != null)
        {
            if (string.IsNullOrWhiteSpace(MinutesBox.Text)) MinutesBox.Text = "30";
            MinutesBox.Focus();
            MinutesBox.SelectAll();
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        var minutes = SelectedMinutes;
        if (_custom)
        {
            if (!int.TryParse(MinutesBox.Text?.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out minutes))
                minutes = 0;
        }

        if (!SleepTimerPolicy.IsValidMinutes(minutes))
        {
            ErrorText.Text = "请输入 1–1440 分钟";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        SelectedMinutes = minutes;
        DialogResult = true;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        Cleared = true;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private static string FormatRemaining(TimeSpan left)
    {
        var seconds = (int)Math.Ceiling(left.TotalSeconds);
        return seconds >= 3600
            ? $"{seconds / 3600}:{seconds % 3600 / 60:D2}:{seconds % 60:D2}"
            : $"{seconds / 60}:{seconds % 60:D2}";
    }
}
