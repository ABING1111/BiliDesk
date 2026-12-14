using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views.Controls;

namespace BiliDesk.Views.Windows;

/// <summary>
/// 首次启动设置向导。
///
/// 需求三条（2026-12-13 定稿，别改）：
///   ① 首启动接替已删除的免责声明：新用户第一次打开弹一次；老用户更新到含向导的版本也弹一次
///      （判据是"已看过哪个版本"，见 SettingsStore.NeedsOnboarding）；
///   ② 关掉就算完成：末页「完成」、点 ×、按 Esc 都写"已看过当前版本"；
///   ③ 末页**不跳转**设置页 —— 它就是"完成"。
///
/// ★ 由 App 在主窗口 Show() **之后**以 Owner=main 弹出（Show，不是 ShowDialog）：
///   向导是可跳过的引导，不该把主界面锁死，也不能被 WPF 当成 Application.MainWindow
///   （App.xaml 是 ShutdownMode=OnMainWindowClose，第一个窗口被当成主窗口时关掉它就退进程）。
/// ★ 非模态：向导打开期间主窗口照常可用，改完的设置会立刻反映到背后。
/// </summary>
public partial class OnboardingWindow : FluentWindow
{
    private IReadOnlyList<OnboardingPage> _pages;

    private readonly List<Border> _bars = new();
    private int _index;

    public OnboardingWindow()
    {
        InitializeComponent();

        _pages = OnboardingCatalog.Build();
        BuildProgress();
        ShowPage(0);

        // 主题/强调色一变就整页重建：预览图元是"构建时取笔刷"，不重建的话
        // 向导里改主题只有背景跟着变、卡片预览还是旧色（观感是"改了没生效"）。
        ThemeService.Instance.ThemeChanged += OnThemeChanged;

        // Esc = 关闭 = 完成（自绘标题栏只有三个按钮，键盘这条要自己接）
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>
    /// ★★★ 向导**不参与**软件缩放（UiScale）。
    ///   原因有二：① 窗口本身是 960×640 的固定画布，再被外层 LayoutTransform 放大一次会溢出屏幕；
    ///   ② 页内预览图元（字号 / 缩放 / 列数三页）的尺寸是设计死的，被整体缩放后五档之间的差异会被抹平，
    ///      用户看不出「80」和「150」的区别，那几页就白做了。
    /// </summary>
    protected override FrameworkElement? ScaleRoot => null;

    // ------------------------------------------------------------ 进度条

    private void BuildProgress()
    {
        ProgressBars.Children.Clear();
        _bars.Clear();

        for (var i = 0; i < _pages.Count; i++)
        {
            var bar = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 0, 6, 0),
                Background = Res("DividerBrush"),
            };
            _bars.Add(bar);
            ProgressBars.Children.Add(bar);
        }
    }

    // ------------------------------------------------------------ 翻页

    private void ShowPage(int index)
    {
        // ★ 每次渲染都重建一份页面数据。
        //   原因: 弹幕页的预览带把"显示/底衬/不透明度/字号/文字效果"五个值编进了 PreviewId（见 OnboardingCatalog），
        //   复用旧的页面对象的话，点完按钮重画出来的还是旧值 —— 那正是用户 2026-12-13 报的
        //   "上面的框一点反应都没有"。重建 14 个纯数据对象是微秒级操作，随便点。
        _pages = OnboardingCatalog.Build();

        if (_pages.Count == 0) return;
        _index = Math.Clamp(index, 0, _pages.Count - 1);

        // 进度条：当前段加宽 + 强调色，已过段强调色，未到段分隔线色
        for (var i = 0; i < _bars.Count; i++)
        {
            _bars[i].Background = Res(i <= _index ? "AccentBrush" : "DividerBrush");
            _bars[i].Width = i == _index ? 34 : 22;
        }

        BodyHost.Content = OnboardingPageRenderer.Render(_pages[_index], OnOptionSelected);

        // 第 1 页：左下「跳过」，没有「上一步」；末页主按钮是「完成」
        SkipLink.Visibility = _index == 0 ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = _index == 0 ? Visibility.Collapsed : Visibility.Visible;
        NextButton.Content = _index == 0 ? "开始设置"
            : _index == _pages.Count - 1 ? "完成"
            : "下一步";
    }

    /// <summary>
    /// 点某个选项：先写设置（立刻生效，主窗口当场跟着变），再重建当前页。
    /// ★ 重建是必要的：选中态是**现读设置**算出来的（OnboardingOption.IsSelected），
    ///   不重建的话界面还停在上一次的点选结果；强调色页的预览图元也要跟着新色重画。
    /// </summary>
    private void OnOptionSelected(OnboardingOption option)
    {
        option.Apply();
        ShowPage(_index);
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_index >= _pages.Count - 1)
        {
            // 末页「完成」= 关闭窗口 = 完成（OnClosing 写"已看过当前版本"）
            Close();
            return;
        }
        ShowPage(_index + 1);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => ShowPage(_index - 1);

    private void OnSkipClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    // ------------------------------------------------------------ 主题

    private void OnThemeChanged()
    {
        // ★ 用 BeginInvoke 让 ThemeService 先把资源字典换完再重建；
        //   直接同步重建有可能取到一半新一半旧的笔刷。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsLoaded) ShowPage(_index);
        }));
    }

    // ------------------------------------------------------------ 生命周期

    /// <summary>
    /// 关闭 = 完成。
    /// ★ 无条件写"已看过当前版本"：点 ×、按 Esc、点「完成」走的是同一条路（需求 2）。
    ///   写盘在 MarkOnboardingSeen 内部完成（含"已经看过就不重复写"的判断）。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        Svc.Settings.MarkOnboardingSeen();
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeService.Instance.ThemeChanged -= OnThemeChanged;
        base.OnClosed(e);
    }

    private static Brush Res(string key)
        => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;
}
