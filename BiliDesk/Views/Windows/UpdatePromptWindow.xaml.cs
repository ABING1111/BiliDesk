using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.Views;

namespace BiliDesk.Views.Windows;

/// <summary>
/// 「发现新版本」弹窗。自动检查(启动后)与手动检查(设置页「检查更新」按钮)共用这一个窗口。
///
/// 按钮语义:
///   · 跳过此版本 —— 把版本号记进设置, **自动**检查对这个版本不再弹窗(手动检查仍会弹, 见下);
///   · 以后再说 —— 只关窗口, 下次自动检查还会提醒;
///   · 下载并安装 —— **应用内下载**(2026-12-16 新增): 进度 / 速度 / 剩余时间实时显示,
///     下载中按钮换成「取消下载」, 随时可以停(关窗也会停); 下完按钮变「立即安装」,
///     由官方 Inno 安装器接管进程替换 —— 客户端不自己覆盖 exe。
///   · 打开下载页 —— 兜底入口: 跳系统浏览器打开这个 Release 页(配置了更新镜像时走镜像)。
///
/// ★ 2026-11-21: 正文改为渲染后的 Markdown(见 MarkdownView)。
/// ★ 2026-12-05: 更新公告不再包含下载板块(安装包清单 / SHA256), <see cref="ReleaseNotes.Clean"/>
///   只去掉开头重复的 "## 1.8.1 更新内容" 这类标题 —— 正文完整显示。
/// </summary>
public partial class UpdatePromptWindow : FluentWindow
{
    private readonly UpdateInfo _info;

    /// <summary>这次要下载的那个资产(安装器优先, 见 <see cref="UpdateDownloader.PickAsset"/>); null = 拿不到清单</summary>
    private readonly UpdateAsset? _asset;

    /// <summary>下载中的取消源; null 表示当前没在下载(进度回调据此丢弃迟到的报告)</summary>
    private CancellationTokenSource? _downloadCts;

    /// <summary>已下载完成的本地路径; 非 null 时主按钮变成「立即安装 / 打开文件」</summary>
    private string? _downloadedPath;

    /// <summary>窗口正在关闭 —— 关闭后不要再碰控件, 也顺手取消下载</summary>
    private bool _closing;

    public UpdatePromptWindow(UpdateInfo info)
    {
        InitializeComponent();
        _info = info;

        Title = $"发现新版本 v{info.Version}";
        NewVersionText.Text = $"v{info.Version}";
        VersionLine.Text = BuildVersionLine(info);

        var notes = ReleaseNotes.Clean(info.Notes, info.Version.ToString());
        NotesView.Markdown = notes;
        EmptyNotes.Visibility = notes.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        _asset = UpdateDownloader.PickAsset(info.Assets);
        ConfigureDownloadEntry();
    }

    /// <summary>按「拿没拿到安装包清单」「是安装器还是便携包」决定主按钮的文案与可用性。</summary>
    private void ConfigureDownloadEntry()
    {
        if (_asset == null)
        {
            // 走 Atom 备用源且按约定拼的地址也不可用时才会到这里 —— 保留浏览器兜底, 按钮说明原因
            BtnDownload.IsEnabled = false;
            BtnDownload.ToolTip = "这次检查没有拿到安装包清单, 请用「打开下载页」下载";
            return;
        }

        var installer = UpdateDownloader.IsInstallerName(_asset.Name);
        BtnDownload.Content = installer ? "下载并安装" : "下载更新包";
        BtnDownload.ToolTip = _asset.Size > 0
            ? $"{_asset.Name} · {ByteSize.Format(_asset.Size)}"
            : _asset.Name;
    }

    /// <summary>「当前版本 v1.8.0 · 发布于 2026-11-20」, 缺哪段就少哪段(不写"未知日期")。</summary>
    private static string BuildVersionLine(UpdateInfo info)
    {
        var line = $"当前版本 v{App.AppVersion}";
        if (info.PublishedAt is { } published)
            line += " · 发布于 " + published.ToLocalTime().ToString("yyyy-MM-dd");
        return line;
    }

    /// <summary>手动检查也走这个窗口 —— 但手动检查时用户是主动来的, 「跳过此版本」没意义, 会由调用方隐藏</summary>
    public bool AllowSkip
    {
        get => BtnSkip.Visibility == Visibility.Visible;
        set => BtnSkip.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== 下载 ====================

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_downloadedPath != null)
        {
            RunDownloaded();
            return;
        }
        if (_asset == null || _downloadCts != null) return;

        var installer = UpdateDownloader.IsInstallerName(_asset.Name);
        var fileName = UpdateDownloader.SafeFileName(_asset.Name, _info.Version, installer);
        _downloadCts = new CancellationTokenSource();
        ShowDownloading(fileName);

        if (_asset.Size > 0)
            DownloadDetail.Text = $"共 {ByteSize.Format(_asset.Size)} · 正在连接…";

        UpdateDownloadResult? result = null;
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(OnDownloadProgress);
            result = await UpdateDownloader.DownloadAsync(_asset.Url, fileName, _asset.Size,
                AppPaths.DownloadDir, progress, _downloadCts.Token);
        }
        catch (Exception ex)
        {
            // DownloadAsync 内部已把可预期异常翻成 Error; 走到这里只能是更意外的失败(不能被吞掉)
            result = new UpdateDownloadResult { Error = ex.Message };
        }

        // ★ 收尾统一回到 UI 线程: await 之后的续体不一定在 UI 线程上(取决于宿主有没有
        //   SynchronizationContext —— 真实 WPF 应用有, 探针/测试宿主常常没有)。
        await Dispatcher.InvokeAsync(() => FinishDownload(result));
    }

    /// <summary>下载结束后的状态迁移(必须在 UI 线程上执行)。</summary>
    private void FinishDownload(UpdateDownloadResult? result)
    {
        _downloadCts?.Dispose();
        _downloadCts = null;
        if (_closing) return;

        if (result == null || (!result.Ok && !result.Cancelled && result.Error == null))
        {
            ShowFailed("下载失败");
            return;
        }
        if (result.Cancelled)
        {
            ShowCancelled();
            return;
        }
        if (!result.Ok)
        {
            ShowFailed(result.Error ?? "下载失败");
            return;
        }

        _downloadedPath = result.FilePath;
        ShowCompleted(result.FilePath);
    }

    /// <summary>下载线程推来的进度。节流已在 <see cref="UpdateDownloader"/> 里做过(约 150ms)。</summary>
    private void OnDownloadProgress(UpdateDownloadProgress progress)
    {
        // ★ 进度可能来自线程池(宿主没有 SynchronizationContext 时 Progress<T> 走线程池),
        //   所以先把自己搬回 UI 线程; 有同步上下文时 CheckAccess 直接放行, 没有额外开销。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnDownloadProgress(progress)));
            return;
        }

        // 下完/取消后可能有报到得晚的进度: 那时 _downloadCts 已经是 null, 丢掉, 别把完成态刷回 98%
        if (_closing || _downloadCts == null) return;

        DownloadBar.Visibility = progress.TotalBytes > 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadBar.Value = progress.Percent;
        DownloadPercent.Text = progress.TotalBytes > 0
            ? ((int)Math.Round(progress.Percent)) + "%"
            : "";
        DownloadDetail.Text = progress.StatusLine;
    }

    private void ShowDownloading(string fileName)
    {
        DownloadPanel.Visibility = Visibility.Visible;
        DownloadBar.Visibility = Visibility.Visible;
        DownloadTitle.Text = "正在下载 " + fileName;
        DownloadPercent.Text = "0%";
        DownloadBar.Value = 0;
        DownloadDetail.Text = "正在连接…";

        // 下载中只留「取消下载」与兜底的「打开下载页」; 主按钮藏起来, 避免重复点击开两条下载
        BtnDownload.Visibility = Visibility.Collapsed;
        BtnOpenFolder.Visibility = Visibility.Collapsed;
        BtnOpenPage.Visibility = Visibility.Collapsed;
        BtnCancelDownload.Visibility = Visibility.Visible;
        BtnCancelDownload.IsEnabled = true;
        BtnCancelDownload.Content = "取消下载";
        LeftActions.Visibility = Visibility.Collapsed;
    }

    private void ShowCompleted(string path)
    {
        var installer = UpdateDownloader.IsInstallerName(Path.GetFileName(path));

        DownloadPanel.Visibility = Visibility.Visible;
        DownloadBar.Visibility = Visibility.Visible;
        DownloadBar.Value = 100;
        DownloadTitle.Text = installer ? "安装包已下载完成" : "更新包已下载完成";
        DownloadPercent.Text = "100%";
        DownloadDetail.Text = "已保存到 " + path;

        BtnCancelDownload.Visibility = Visibility.Collapsed;
        BtnOpenFolder.Visibility = Visibility.Visible;
        BtnOpenPage.Visibility = Visibility.Visible;
        BtnDownload.Visibility = Visibility.Visible;
        BtnDownload.IsEnabled = true;
        BtnDownload.Content = installer ? "立即安装" : "打开文件";
        BtnDownload.ToolTip = installer ? "运行下载好的安装包(会关闭本程序)" : path;
        LeftActions.Visibility = Visibility.Visible;
    }

    private void ShowCancelled()
    {
        DownloadPanel.Visibility = Visibility.Visible;
        DownloadBar.Visibility = Visibility.Visible;
        DownloadBar.Value = 0;
        DownloadTitle.Text = "已取消下载";
        DownloadPercent.Text = "";
        DownloadDetail.Text = "未下载完的临时文件已删除, 随时可以重新下载。";

        BtnCancelDownload.Visibility = Visibility.Collapsed;
        BtnOpenPage.Visibility = Visibility.Visible;
        BtnOpenFolder.Visibility = _downloadedPath != null ? Visibility.Visible : Visibility.Collapsed;
        BtnDownload.Visibility = Visibility.Visible;
        BtnDownload.IsEnabled = true;
        BtnDownload.Content = "重新下载";
        LeftActions.Visibility = Visibility.Visible;
    }

    private void ShowFailed(string reason)
    {
        DownloadPanel.Visibility = Visibility.Visible;
        DownloadBar.Visibility = Visibility.Collapsed;
        DownloadTitle.Text = "下载失败";
        DownloadPercent.Text = "";
        DownloadDetail.Text = reason + "。可以点「重新下载」, 或用「打开下载页」在浏览器里下。";

        BtnCancelDownload.Visibility = Visibility.Collapsed;
        BtnOpenPage.Visibility = Visibility.Visible;
        BtnOpenFolder.Visibility = _downloadedPath != null ? Visibility.Visible : Visibility.Collapsed;
        BtnDownload.Visibility = Visibility.Visible;
        BtnDownload.IsEnabled = true;
        BtnDownload.Content = "重新下载";
        LeftActions.Visibility = Visibility.Visible;
    }

    /// <summary>取消下载: 只发取消信号, 界面等下载循环真正退出后由 ShowCancelled 统一收尾。</summary>
    private void OnCancelDownloadClick(object sender, RoutedEventArgs e)
    {
        var cts = _downloadCts;
        if (cts == null) return;

        // 先禁掉按钮再取消: 取消不是瞬时的(正在写的那个缓冲块要收尾), 双击会发两次
        BtnCancelDownload.IsEnabled = false;
        BtnCancelDownload.Content = "正在停止…";
        DownloadTitle.Text = "正在停止下载…";
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* 刚好自己结束了 */ }
    }

    /// <summary>运行已下载的安装包 / 打开下载好的文件。</summary>
    private void RunDownloaded()
    {
        var path = _downloadedPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            _downloadedPath = null;
            ShowFailed("下载好的文件已经不在了");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            // 安装器会自己处理"先关掉旧程序", 这里把提示窗收起即可
            if (UpdateDownloader.IsInstallerName(Path.GetFileName(path))) Close();
        }
        catch (Exception ex)
        {
            ShowFailed("无法启动: " + ex.Message);
        }
    }

    /// <summary>在资源管理器里选中刚下载的文件(文件被删了就退化成打开目录)。</summary>
    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var path = _downloadedPath;
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowFailed("无法打开文件夹: " + ex.Message);
        }
    }

    // ==================== 其它 ====================

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        Svc.Settings.SetSkippedVersion(_info.Version.ToString());
        Close();
    }

    private void OnLaterClick(object sender, RoutedEventArgs e) => Close();

    private void OnGithubClick(object sender, RoutedEventArgs e)
        => UpdateChecker.OpenInBrowser(_info.ReleaseUrl);

    /// <summary>
    /// 关窗即取消下载 —— 不留后台任务: 窗口没了就没人能取消/重试, 下完也不知该不该装。
    /// 取消后 <see cref="UpdateDownloader"/> 会删掉 .part 临时文件。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        _closing = true;
        try { _downloadCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        base.OnClosing(e);
    }
}
