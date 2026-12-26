using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views;

/// <summary>
/// 下载选择窗(播放器"下载"按钮 / 卡片右键"下载视频到本地"弹出的模态对话框)。
///
/// 四件事:
///   1. **选集** —— 普通视频按分 P、影视按剧集多选(全选/清空), 一次可排多条任务;
///   2. **选轨道** —— 清晰度 + 视频编码(HEVC/AVC/AV1) + 音质(Hi-Res/杜比/192K/132K/64K);
///   3. **选格式与附属文件** —— 合并 MP4 / 音视频分轨, 可选随包保存弹幕与字幕;
///   4. **提示保存位置** —— 完整路径 + 预计文件名常驻显示。
///
/// 窗口只负责收集选择: 真正的下载由调用方拿 <see cref="Requests"/> 交给
/// <see cref="VideoDownloader"/>, 窗口立刻关闭。进度走右上角独立进度条。
/// 轨道选项只来自接口这次真实返回的轨道(<see cref="DownloadOptions.VideoTracks"/>),
/// 不列出"点了必然降级"的假项 —— 只列出真正可选的清晰度组合。
/// </summary>
public partial class DownloadWindow : FluentWindow
{
    /// <summary>下载窗里的一集/一个分 P(带勾选态, 供 ItemsControl 绑定)。</summary>
    public sealed class EpisodeRow : ObservableObject
    {
        public int Index { get; init; }
        public long Cid { get; init; }
        public string Title { get; init; } = "";
        public long DurationMs { get; init; }
        public string DisplayText => string.IsNullOrWhiteSpace(Title)
            ? $"第 {Index} 集"
            : $"第 {Index} 集 · {Title}";

        private bool _isSelected = true;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }

    private readonly string _bvid;
    private readonly string _title;
    private readonly int _preferredQn;
    private string _cover;
    private string _ownerName;
    private long _pubdate;
    private readonly List<EpisodeRow> _episodes;
    private readonly long _currentCid;

    private DownloadOptions? _options;
    private DownloadVideoTrack? _selectedTrack;
    private DownloadAudioOption? _selectedAudio;
    private bool _loading;
    private bool _suppressCodecEvent;

    /// <summary>用户点了「开始下载」后组装好的任务列表; null = 取消/没选。</summary>
    public List<VideoDownloadRequest>? Requests { get; private set; }

    /// <param name="bvid">视频号</param>
    /// <param name="cid">当前分 P 的 cid(没有则传 0, 窗口内补查详情)</param>
    /// <param name="title">视频标题</param>
    /// <param name="preferredQn">默认选中的清晰度(播放器传当前实际清晰度; 列表页传设置里的默认画质)</param>
    /// <param name="cover">封面地址: 窗口顶部预览 + 写进下载记录</param>
    /// <param name="episodes">可选的分 P/剧集列表; 为空时窗口内调一次详情接口补</param>
    /// <param name="currentCid">播放器正在播的那一集(用于默认勾选与高亮), 0 = 不指定</param>
    /// <param name="owner">UP 主昵称(写音频标签; 空则窗口加载时补查)</param>
    /// <param name="pubdate">稿件发布时间 Unix 秒(写 ©day 年份标签, 可传 0)</param>
    public DownloadWindow(string bvid, long cid, string? title, int preferredQn,
        string? cover = null, IReadOnlyList<DownloadEpisode>? episodes = null,
        long currentCid = 0, string? owner = null, long pubdate = 0)
    {
        InitializeComponent();
        _bvid = bvid;
        _title = title ?? "";
        _preferredQn = preferredQn;
        _cover = cover ?? "";
        _ownerName = owner ?? "";
        _pubdate = pubdate;
        _currentCid = currentCid > 0 ? currentCid : cid;

        TitleText.Text = string.IsNullOrWhiteSpace(_title) ? "下载视频" : _title;
        RefreshCover();

        // 选集必须在 RefreshPathText 之前: 后者会按"已选集数"更新文件名提示,
        // 而 _episodes 是 readonly 字段, 晚赋值就是空引用。
        _episodes = BuildRows(episodes);
        EpisodeList.ItemsSource = _episodes;
        EpisodeHeader.Text = "选择分 P / 剧集";
        EpisodePanel.Visibility = _episodes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        RefreshPathText();

        DanmakuCheck.IsChecked = Svc.Settings.DownloadSaveDanmaku;
        SubtitleCheck.IsChecked = Svc.Settings.DownloadSaveSubtitles;
        CoverCheck.IsChecked = Svc.Settings.DownloadSaveCover;
        BuildOutputCombo();

        Loaded += OnLoadedOnce;
    }

    /// <summary>
    /// 把调用方给的分集列表(可能为空)转成可绑定行。
    /// 空列表时给一行占位 —— 让下载流程仍能跑(窗口会在读到详情后替换成真实分 P)。
    /// </summary>
    private List<EpisodeRow> BuildRows(IReadOnlyList<DownloadEpisode>? episodes)
    {
        var rows = new List<EpisodeRow>();
        if (episodes != null && episodes.Count > 0)
        {
            foreach (var episode in episodes)
            {
                if (!episode.IsValid) continue;
                rows.Add(new EpisodeRow
                {
                    Index = episode.Index,
                    Cid = episode.Cid,
                    Title = episode.Title,
                    DurationMs = episode.DurationMs
                });
            }
        }
        if (rows.Count == 0)
        {
            rows.Add(new EpisodeRow { Index = 1, Cid = _currentCid, Title = "" });
        }
        return rows;
    }

    /// <summary>头部封面缩略图: 有封面就贴, 没有就显示占位图标。</summary>
    private void RefreshCover()
    {
        var hasCover = !string.IsNullOrWhiteSpace(_cover);
        CoverBox.Visibility = hasCover ? Visibility.Visible : Visibility.Collapsed;
        CoverPlaceholder.Visibility = hasCover ? Visibility.Collapsed : Visibility.Visible;
        if (hasCover) Cover.SetSource(CoverBox, _cover);
    }

    /// <summary>
    /// 在 <c>ShowDialog()</c> **之前**调用: 把高度上限夹进"窗口将要出现的那块显示器"。
    ///
    /// 为什么不在构造函数里做: 那时 <see cref="Window.Owner"/> 还没赋上, 只能退回
    /// 鼠标位置去猜屏幕 —— 播放器在副屏、鼠标在主屏时就会按错的边界夹。
    /// 为什么必须在 Show 之前: `CenterOwner` 在 Show 那一刻按当时的高度算位置,
    /// 之后高度再变, 位置不会跟着回来。
    /// </summary>
    public void PrepareBeforeShow()
    {
        // MaxHeight 的默认值是 PositiveInfinity, 不是 0 —— 不能写 `if (MaxHeight > 0) return;`
        // 那样恒成立, 等于永远不夹(而且编译/运行都不报错, 只是窗口位置又歪了)。
        if (!double.IsInfinity(MaxHeight) && MaxHeight > 0) return;   // 已经夹过
        ClampHeightToWorkArea();
    }

    /// <summary>首次显示: 读清晰度。</summary>
    private void OnLoadedOnce(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedOnce;
        // 兜底: 调用方忘了 PrepareBeforeShow 时这里再夹一次(此时 Owner 一定已赋值)
        ClampHeightToWorkArea();
        LoadOptionsAsync().Forget();
    }

    /// <summary>把窗口高度限制在"窗口将要出现的那块显示器的工作区"内(留出标题栏与任务栏)</summary>
    private void ClampHeightToWorkArea()
    {
        try
        {
            var screen = TargetScreen();
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            var workH = screen.WorkingArea.Height / dpi.DpiScaleY;
            // 上下各留一点余量: 圆角窗口贴着屏幕边缘时观感很差, 也避免被 DWM 阴影裁到
            var max = Math.Max(240, workH - 80);
            if (MaxHeight <= 0 || MaxHeight > max) MaxHeight = max;
        }
        catch
        {
            // 拿不到屏幕信息就保持 XAML 尺寸, 不因尺寸优化影响打开
        }
    }

    /// <summary>
    /// 本窗将要出现的那块显示器。
    ///
    /// 不能只用鼠标位置: 播放器在副屏、鼠标停主屏时, 用鼠标那块屏算出来的是另一块
    /// 工作区, 居中与夹取都会按错的边界算。有 Owner 就用 Owner 的中心点(与 CenterOwner
    /// 的实际落点一致), 没有才退回鼠标位置。
    /// </summary>
    private System.Windows.Forms.Screen TargetScreen()
    {
        if (Owner is { IsLoaded: true } owner && owner.ActualWidth > 0 && owner.ActualHeight > 0)
        {
            var dpiOwner = System.Windows.Media.VisualTreeHelper.GetDpi(owner);
            var center = new System.Drawing.Point(
                (int)((owner.Left + owner.ActualWidth / 2) * dpiOwner.DpiScaleX),
                (int)((owner.Top + owner.ActualHeight / 2) * dpiOwner.DpiScaleY));
            return System.Windows.Forms.Screen.FromPoint(center);
        }
        return System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
    }

    /// <summary>
    /// 内容高度变化后重新居中, 并夹进工作区。
    ///
    /// 为什么 SizeToContent 的窗口必须手动重算一次位置: `CenterOwner` 只在 Show 那一刻
    /// 算一次, 之后窗口变高时只把下边缘往下推, 按钮会掉到屏幕外。
    /// 这里在正文铺开后再算一次: 居中于 Owner(没有 Owner 就居中于屏幕), 再夹进工作区。
    /// </summary>
    private void ReCenterInWorkArea()
    {
        try
        {
            UpdateLayout();   // 先把新高度结算出来, 否则 ActualHeight 还是旧值

            var screen = TargetScreen();
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            var work = new Rect(
                screen.WorkingArea.Left / dpi.DpiScaleX,
                screen.WorkingArea.Top / dpi.DpiScaleY,
                screen.WorkingArea.Width / dpi.DpiScaleX,
                screen.WorkingArea.Height / dpi.DpiScaleY);

            var w = ActualWidth > 0 ? ActualWidth : Width;
            var h = ActualHeight > 0 ? ActualHeight : 300;

            // 优先居中于 Owner(与 CenterOwner 的语义一致), 否则居中于屏幕工作区
            double left, top;
            if (Owner is { IsLoaded: true } owner && owner.ActualWidth > 0 && owner.ActualHeight > 0)
            {
                var ownerRect = new Rect(owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
                left = ownerRect.Left + (ownerRect.Width - w) / 2;
                top = ownerRect.Top + (ownerRect.Height - h) / 2;
            }
            else
            {
                left = work.Left + (work.Width - w) / 2;
                top = work.Top + (work.Height - h) / 2;
            }

            // 夹进工作区: 窗口比工作区还大时贴左上, 至少保证标题栏与底部按钮都在屏幕内
            left = Math.Max(work.Left, Math.Min(left, work.Right - w));
            top = Math.Max(work.Top, Math.Min(top, work.Bottom - h));

            Left = left;
            Top = top;
        }
        catch
        {
            // 定位失败就保持系统给的初始位置, 不影响使用
        }
    }

    // ------------------------------------------------------------ 读取选项

    private async System.Threading.Tasks.Task LoadOptionsAsync()
    {
        if (_loading) return;
        _loading = true;
        ShowLoading();

        try
        {
            // 分 P 列表为空(卡片入口)时补查一次详情: view 接口顺带给 pages, 零额外字段。
            if (_episodes.Count == 1 && _episodes[0].Cid <= 0)
            {
                var (ok, err, detail) = await Svc.Api.GetVideoAsync(_bvid);
                if (!IsLoaded && !IsVisible) return;
                if (!ok || detail == null || detail.Cid <= 0)
                {
                    ShowError(err ?? "获取视频信息失败");
                    ReCenterInWorkArea();
                    return;
                }
                ApplyDetail(detail);
            }

            // 音频标签需要 UP 主昵称与发布时间: 上面没查过详情(或详情里没名字)时补查一次。
            // 补查失败不阻断下载 —— 下载器在写标签前还有最后一次兜底补查。
            if (string.IsNullOrWhiteSpace(_ownerName))
            {
                var (okOwner, _, ownerDetail) = await Svc.Api.GetVideoAsync(_bvid);
                if (!IsLoaded && !IsVisible) return;
                if (okOwner && ownerDetail != null)
                {
                    _ownerName = ownerDetail.Owner;
                    if (_pubdate <= 0) _pubdate = ownerDetail.Pubdate;
                    if (string.IsNullOrWhiteSpace(_cover) && !string.IsNullOrWhiteSpace(ownerDetail.Pic))
                    {
                        _cover = ownerDetail.Pic;
                        RefreshCover();
                    }
                }
            }

            var current = _episodes.FirstOrDefault(e => e.Cid == _currentCid) ?? _episodes[0];
            var (ok2, err2, data) = await Svc.Api.GetDownloadOptionsAsync(
                _bvid, current.Cid, _title, current.DurationMs);
            if (!IsLoaded && !IsVisible) return;   // 用户在加载途中关了窗口

            if (!ok2 || data == null || data.VideoTracks.Count == 0)
            {
                ShowError(err2 ?? "没有可用的下载地址");
                // 错误态的正文也换了长度, 同样重新居中
                ReCenterInWorkArea();
                return;
            }

            _options = data;
            BuildQualityList(data);
            ShowContent();
            // 正文从"加载中"变成完整列表后窗口会变高, 必须重新居中一次(见 ReCenterInWorkArea)
            ReCenterInWorkArea();
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            ShowError("读取失败: " + ex.Message);
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>把 view 详情里的分 P 填进选集列表(卡片入口补查后调用)。</summary>
    private void ApplyDetail(VideoDetail detail)
    {
        if (string.IsNullOrWhiteSpace(_ownerName) && !string.IsNullOrWhiteSpace(detail.Owner))
            _ownerName = detail.Owner;
        if (_pubdate <= 0) _pubdate = detail.Pubdate;
        if (string.IsNullOrWhiteSpace(_cover) && !string.IsNullOrWhiteSpace(detail.Pic))
        {
            _cover = detail.Pic;
            RefreshCover();
        }
        if (detail.Pages.Count == 0) return;
        _episodes.Clear();
        foreach (var page in detail.Pages)
        {
            if (page.Cid <= 0) continue;
            _episodes.Add(new EpisodeRow
            {
                Index = page.Page > 0 ? page.Page : _episodes.Count + 1,
                Cid = page.Cid,
                Title = page.DisplayTitle,
                DurationMs = page.DurationSec > 0 ? page.DurationSec * 1000L : 0
            });
        }
        EpisodePanel.Visibility = _episodes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        EpisodeList.ItemsSource = null;
        EpisodeList.ItemsSource = _episodes;
    }

    /// <summary>
    /// 按接口返回的清晰度生成单选卡片(从高到低, 默认选中的那张自动打勾)。
    ///
    /// 同一清晰度的 HEVC/AVC/AV1 不再各占一行 —— 编码交给下面的「视频编码」下拉,
    /// 否则列表里会出现两条一模一样的 "1080P", 分不清该点哪个。
    /// Tag 里放的是"这一档默认选中的轨道"(编码优先级最高), 换编码由下拉覆盖。
    /// </summary>
    private void BuildQualityList(DownloadOptions options)
    {
        QualityPanel.Children.Clear();
        _selectedTrack = DownloadSelection.PickDefaultTrack(options.VideoTracks, _preferredQn);

        var qualities = options.VideoTracks
            .Select(t => t.Qn)
            .Distinct()
            .OrderByDescending(qn => qn)
            .ToList();

        foreach (var qn in qualities)
        {
            var track = PickTrackForQuality(options, qn);
            if (track == null) continue;

            var radio = new RadioButton
            {
                GroupName = "DownloadQuality",
                Style = (Style)FindResource("QualityCardStyle"),
                // Tag 必须排在 IsChecked 之前: IsChecked=true 会当场触发 Checked,
                // 而处理器要从 Tag 里读档位。顺序写反了默认档就设不进 _selected,
                // 界面看着已勾选、点"开始下载"却提示"还没有可下载的清晰度"。
                Tag = qn,
                Content = BuildQualityContent(track),
                IsChecked = _selectedTrack != null && track.Qn == _selectedTrack.Qn
            };
            radio.Checked += OnQualityChecked;
            QualityPanel.Children.Add(radio);
        }

        BuildCodecCombo(options);
        BuildAudioCombo(options);

        // 音轨/单流提示(含仅音频 / 仅封面的模式说明与控件禁用联动)
        UpdateOutputModeUi();

        // 头部元信息: 时长 + 档位数 + 选集数(让用户在选之前对"这条视频有什么"有个预期)
        var parts = new List<string>(3);
        if (options.DurationMs > 0)
            parts.Add("时长 " + VideoItem.FormatSeconds((int)Math.Round(options.DurationMs / 1000.0)));
        parts.Add($"{qualities.Count} 个可选清晰度");
        if (_episodes.Count > 1) parts.Add($"{_episodes.Count} 集");
        MetaText.Text = string.Join(" · ", parts);

        UpdateFileNameText();
    }

    /// <summary>某一清晰度下默认用哪条轨道(编码优先级最高、同编码码率最大)。</summary>
    private static DownloadVideoTrack? PickTrackForQuality(DownloadOptions options, int qn)
    {
        DownloadVideoTrack? best = null;
        foreach (var track in options.VideoTracks)
        {
            if (track.Qn != qn) continue;
            if (best == null ||
                DownloadSelection.CodecRank(track.Codecs) > DownloadSelection.CodecRank(best.Codecs) ||
                (DownloadSelection.CodecRank(track.Codecs) == DownloadSelection.CodecRank(best.Codecs) &&
                 track.Bandwidth > best.Bandwidth))
                best = track;
        }
        return best;
    }

    /// <summary>
    /// 编码下拉: 只列当前清晰度下真实存在的编码。
    ///
    /// 项用字符串而不是轨道对象: `SettingsComboStyle` 的模板直接把
    /// <c>SelectionBoxItem</c> 当文本显示, 对对象只会 ToString() 出类型名。
    /// 字符串项同时也让下拉项与选中态走同一套显示逻辑, 不用再依赖 DisplayMemberPath。
    /// </summary>
    private void BuildCodecCombo(DownloadOptions options)
    {
        if (_selectedTrack == null) return;
        var tracks = options.VideoTracks
            .Where(t => t.Qn == _selectedTrack.Qn)
            .ToList();

        _suppressCodecEvent = true;
        var labels = tracks
            .Select(t => string.IsNullOrEmpty(t.CodecLabel) ? "默认" : t.CodecLabel)
            .Distinct()
            .ToList();
        CodecCombo.ItemsSource = labels;
        var selectedLabel = string.IsNullOrEmpty(_selectedTrack.CodecLabel)
            ? "默认"
            : _selectedTrack.CodecLabel;
        CodecCombo.SelectedItem = labels.Contains(selectedLabel) ? selectedLabel : labels.FirstOrDefault();
        CodecCombo.IsEnabled = labels.Count > 1;
        _suppressCodecEvent = false;
    }

    /// <summary>音质下拉: 只列接口真实返回的档位; durl 单流时禁用。项同样是字符串(理由见编码下拉)。</summary>
    private void BuildAudioCombo(DownloadOptions options)
    {
        if (options.Audios.Count == 0)
        {
            AudioCombo.ItemsSource = new[] { "单流(无独立音轨)" };
            AudioCombo.SelectedIndex = 0;
            AudioCombo.IsEnabled = false;
            return;
        }

        var labels = options.Audios.Select(a => a.DisplayText).Distinct().ToList();
        AudioCombo.ItemsSource = labels;
        _selectedAudio = DownloadSelection.PickAudio(options.Audios, AudioTier.Aac192);
        var selectedLabel = _selectedAudio?.DisplayText;
        AudioCombo.SelectedItem = selectedLabel != null && labels.Contains(selectedLabel)
            ? selectedLabel
            : labels.FirstOrDefault();
        AudioCombo.IsEnabled = true;
    }

    /// <summary>按编码短名找回当前清晰度下的轨道(下拉框项是字符串)。</summary>
    private DownloadVideoTrack? FindTrackByCodecLabel(string? label)
    {
        if (_options == null || _selectedTrack == null) return null;
        var wanted = string.IsNullOrEmpty(label) ? "默认" : label;
        return _options.VideoTracks
            .Where(t => t.Qn == _selectedTrack.Qn)
            .FirstOrDefault(t => (string.IsNullOrEmpty(t.CodecLabel) ? "默认" : t.CodecLabel) == wanted);
    }

    private UIElement BuildQualityContent(DownloadVideoTrack track)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock
        {
            Text = track.Label,
            VerticalAlignment = VerticalAlignment.Center
        };
        // 代码 new 出来的 TextBlock 是局部值, 不绑令牌就永远停在设计字号
        // (改字号时这一行不动 —— 统一走 UiTextScale.BindFontSize)。
        UiTextScale.BindFontSize(label, 14.5);
        left.Children.Add(label);
        if (track.Qn >= 125)
        {
            // 8K / 杜比视界 / HDR: 提醒"下得下来但未必播得好", 免得用户以为文件坏了
            var warn = new TextBlock
            {
                Text = "部分播放器可能不支持",
                Margin = new Thickness(8, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            UiTextScale.BindFontSize(warn, 11);
            warn.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            left.Children.Add(warn);
        }
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var right = new TextBlock
        {
            Text = string.IsNullOrEmpty(track.CodecLabel)
                ? track.SizeText
                : $"{track.CodecLabel} · {track.SizeText}",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        UiTextScale.BindFontSize(right, 12);
        // 用 SetResourceReference 而不是 FindResource 取笔刷: 主题切换时颜色要跟着变,
        // 直接拿实例只是"当下这一帧的颜色"(主题笔刷是可变的)。
        right.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);

        return grid;
    }

    private void OnQualityChecked(object sender, RoutedEventArgs e)
    {
        // Tag 是 qn(不是轨道): 同一清晰度的编码由「视频编码」下拉决定
        if (sender is RadioButton { Tag: int qn } && _options != null)
        {
            var track = PickTrackForQuality(_options, qn);
            if (track == null) return;
            _selectedTrack = track;
            BuildCodecCombo(_options);
            UpdateFileNameText();
        }
    }

    private void OnCodecChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCodecEvent) return;
        var track = FindTrackByCodecLabel(CodecCombo.SelectedItem as string);
        if (track == null) return;
        _selectedTrack = track;
        UpdateFileNameText();
    }

    private void OnAudioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_options == null) return;
        var label = AudioCombo.SelectedItem as string;
        if (string.IsNullOrEmpty(label)) return;
        _selectedAudio = _options.Audios.FirstOrDefault(a => a.DisplayText == label);
        UpdateFileNameText();
    }

    // ------------------------------------------------------------ 选集

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _episodes) row.IsSelected = true;
        UpdateFileNameText();
    }

    private void OnClearSelectionClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _episodes) row.IsSelected = false;
        UpdateFileNameText();
    }

    private void OnEpisodeChecked(object sender, RoutedEventArgs e) => UpdateFileNameText();

    // ------------------------------------------------------------ 保存位置

    private void RefreshPathText()
    {
        PathText.Text = AppPaths.DownloadDir;
        PathText.ToolTip = AppPaths.DownloadDir;
        UpdateFileNameText();
    }

    /// <summary>预计文件名(下载器遇到重名会自动加序号, 这里只是让用户有个预期)</summary>
    private void UpdateFileNameText()
    {
        if (FileNameText == null || OutputCombo == null) return;
        var baseName = string.IsNullOrWhiteSpace(_title) ? _bvid : _title;
        var output = CurrentOutput();
        if (output == DownloadOutput.CoverOnly)
        {
            var safeCover = FileNameUtil.Sanitize(baseName, "cover");
            FileNameText.Text = $"文件名: {safeCover}（封面图片，扩展名按原图；只保存 1 张）";
            return;
        }

        var isAudioOnly = output == DownloadOutput.AudioOnly;
        var quality = isAudioOnly
            ? DownloadSelection.BuildAudioLabel(_selectedAudio?.Tier ?? AudioTier.Auto, _selectedAudio?.DisplayText)
            : _selectedTrack == null
                ? ""
                : DownloadSelection.BuildQualityLabel(_selectedTrack.Label, _selectedTrack.CodecLabel);
        var safe = FileNameUtil.Sanitize(
            string.IsNullOrWhiteSpace(quality) ? baseName : $"{baseName} ({quality})", "video");
        var selected = _episodes.Count(row => row.IsSelected);
        var suffix = _episodes.Count > 1 ? $" · 共 {selected} 项" : "";
        FileNameText.Text = $"文件名: {safe}{(isAudioOnly ? ".m4a" : ".mp4")}{suffix}";
    }

    private void OnChangeFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择下载位置",
                InitialDirectory = AppPaths.DownloadDir,
                Multiselect = false
            };
            if (dialog.ShowDialog() != true) return;

            var effective = Svc.Settings.SetDownloadDir(dialog.FolderName);
            RefreshPathText();
            Svc.Toast.Show("下载位置已改为 " + effective);
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("选择下载位置失败: " + ex.Message);
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = AppPaths.DownloadDir;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开文件夹失败: " + ex.Message);
        }
    }

    // ------------------------------------------------------------ 确认 / 取消

    private void BuildOutputCombo()
    {
        // 项用字符串: 模板直接把 SelectionBoxItem 当文本显示(见 BuildCodecCombo 的说明),
        // 放 KeyValuePair 会显示成 "[MuxedMp4, 合并 MP4]"。文案映射与设置页共用 DownloadSelection。
        OutputCombo.ItemsSource = new[]
        {
            DownloadSelection.LabelOfOutput(DownloadOutput.MuxedMp4),
            DownloadSelection.LabelOfOutput(DownloadOutput.Separate),
            DownloadSelection.LabelOfOutput(DownloadOutput.AudioOnly),
            DownloadSelection.LabelOfOutput(DownloadOutput.CoverOnly),
        };
        OutputCombo.SelectedItem = DownloadSelection.LabelOfOutput(Svc.Settings.DownloadOutput);
        UpdateOutputModeUi();
    }

    private DownloadOutput CurrentOutput() =>
        DownloadSelection.OutputOfLabel(OutputCombo?.SelectedItem as string);

    private void OnOutputChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateOutputModeUi();
        UpdateFileNameText();
    }

    /// <summary>
    /// 按保存格式联动控件可用性与底部说明:
    ///   · 仅音频: 只留音质可选, 画质/编码/弹幕/字幕禁用(不下载就不该暗示会随包写出);
    ///   · 仅封面: 画质/编码/音质/弹幕/字幕/封面开关全部禁用(只存一张封面原图);
    ///   · 普通视频格式: 全部恢复(画质清晰度卡只受可用编码/轨道限制)。
    /// </summary>
    private void UpdateOutputModeUi()
    {
        if (QualityPanel == null || AudioText == null) return;
        var output = CurrentOutput();
        var isAudioOnly = output == DownloadOutput.AudioOnly;
        var isCoverOnly = output == DownloadOutput.CoverOnly;
        var videoDisabled = isAudioOnly || isCoverOnly;

        QualityHeader.IsEnabled = !videoDisabled;
        QualityPanel.IsEnabled = !videoDisabled;
        CodecPanel.IsEnabled = !videoDisabled;
        DanmakuCheck.IsEnabled = !videoDisabled;
        SubtitleCheck.IsEnabled = !videoDisabled;
        CoverCheck.IsEnabled = !isCoverOnly;
        AudioCombo.IsEnabled = !isCoverOnly && _options is { Audios.Count: > 0 };

        string hint;
        if (isCoverOnly)
        {
            hint = "只保存视频封面原图，不下载音视频；同一稿件多选分 P 也只保存一张。";
        }
        else if (isAudioOnly)
        {
            hint = _options is { Audios.Count: 0 } || _options?.UseMuxed == true
                ? "当前没有独立 DASH 音轨，仅音频可能无法下载；可改用合并 MP4 或仅封面图片。"
                : "只下载所选音质并封装为 .m4a，自动写入标题、UP 主、封面等音频标签；不保存弹幕和字幕。";
        }
        else if (_options?.UseMuxed == true)
        {
            hint = "这个视频没有可用的高清分流, 只能下载音视频已合并的单流文件(最高 720P)。";
        }
        else
        {
            hint = _options?.IsPreview == true
                ? "当前账号只能拿到试看片段, 下载的时长与正片不同。"
                : "";
        }
        AudioText.Text = hint;
        AudioText.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        FallbackHint.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 记住这次的选择, 下次打开下载窗默认沿用(下载设置记忆)。
    /// 只记格式与附属文件开关 —— 清晰度/编码/音质仍按"当前播放档位"推默认。
    /// 弹幕/字幕开关只读 IsChecked(禁用不会改掉勾选态), 所以仅音频模式不会把全局弹幕默认关掉。
    /// </summary>
    private void PersistChoices(
        DownloadOutput output, bool saveDanmaku, bool saveSubtitles, bool saveCover)
    {
        var settings = Svc.Settings;
        var changed = false;
        if (settings.DownloadOutput != output)
        {
            settings.DownloadOutput = output;
            changed = true;
        }
        if (settings.DownloadSaveDanmaku != saveDanmaku)
        {
            settings.DownloadSaveDanmaku = saveDanmaku;
            changed = true;
        }
        if (settings.DownloadSaveSubtitles != saveSubtitles)
        {
            settings.DownloadSaveSubtitles = saveSubtitles;
            changed = true;
        }
        if (settings.DownloadSaveCover != saveCover)
        {
            settings.DownloadSaveCover = saveCover;
            changed = true;
        }
        if (changed) settings.Save();
    }

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        var output = CurrentOutput();
        var saveCover = CoverCheck.IsChecked == true;
        // 分轨不依赖 DashRemuxer; 合并格式下若封装组件不可用, 仍由下载器回落分轨并提示。
        var saveDanmaku = DanmakuCheck.IsChecked == true;
        var saveSubtitles = SubtitleCheck.IsChecked == true;
        PersistChoices(output, saveDanmaku, saveSubtitles, saveCover);

        // 仅封面不需要轨道解析结果(取流失败的错误态也有单独入口进来)
        if (output == DownloadOutput.CoverOnly)
        {
            Requests = BuildCoverOnlyRequests();
            if (Requests.Count > 0) Close();
            return;
        }

        if (_options == null)
        {
            Svc.Toast.Show("还没有可下载的音轨或清晰度");
            return;
        }

        var selectedEpisodes = _episodes.Where(row => row.IsSelected && row.Cid > 0).ToList();
        if (selectedEpisodes.Count == 0)
        {
            Svc.Toast.Show("请至少选择一集");
            return;
        }

        if (output == DownloadOutput.AudioOnly)
        {
            if (_selectedAudio == null || _selectedAudio.Urls.Count == 0)
            {
                Svc.Toast.Show("这个视频没有可单独下载的 DASH 音轨");
                return;
            }
            BuildAudioOnlyRequests(selectedEpisodes);
            Close();
            return;
        }

        if (_selectedTrack == null)
        {
            Svc.Toast.Show("还没有可下载的清晰度");
            return;
        }

        var audioTier = _selectedAudio?.Tier ?? AudioTier.Auto;
        var qualityLabel = DownloadSelection.BuildQualityLabel(
            _selectedTrack.Label, _selectedTrack.CodecLabel);
        var title = string.IsNullOrWhiteSpace(_title) ? _bvid : _title;

        Requests = new List<VideoDownloadRequest>(selectedEpisodes.Count);
        foreach (var episode in selectedEpisodes)
        {
            // 只有当前这一集用窗口里查到的轨道; 其它集在下载器里按同一选择重新解析。
            var isCurrent = episode.Cid == _options.Cid;
            Requests.Add(new VideoDownloadRequest
            {
                Bvid = _bvid,
                Cid = episode.Cid,
                Title = title,
                PartTitle = _episodes.Count > 1 ? episode.Title : "",
                EpisodeIndex = episode.Index,
                Qn = _selectedTrack.Qn,
                QualityLabel = qualityLabel,
                CodecLabel = _selectedTrack.CodecLabel,
                AudioTier = audioTier,
                Output = output,
                SaveDanmaku = saveDanmaku,
                SaveSubtitles = saveSubtitles,
                SaveCover = saveCover,
                // 非当前集没有地址: 标记 NeedsResolve, 由下载器按同一选择现取,
                // 避免把当前集的地址(不同 cid 的签名)拿去下别的集。
                NeedsResolve = !isCurrent,
                UseMuxed = isCurrent && _options.UseMuxed,
                VideoUrls = isCurrent && !_options.UseMuxed
                    ? new List<string>(_selectedTrack.Urls)
                    : new List<string>(),
                MuxedUrls = isCurrent && _options.UseMuxed
                    ? new List<string>(_selectedTrack.Urls)
                    : new List<string>(),
                AudioUrls = isCurrent && !_options.UseMuxed
                    ? new List<string>(_selectedAudio?.Urls ?? new List<string>())
                    : new List<string>(),
                DurationMs = isCurrent ? _options.DurationMs : episode.DurationMs,
                EstimatedBytes = isCurrent ? _selectedTrack.EstimatedBytes : 0,
                EstimatedVideoBytes = isCurrent ? _selectedTrack.EstimatedVideoBytes : 0,
                EstimatedAudioBytes = isCurrent ? _selectedTrack.EstimatedAudioBytes : 0,
                Cover = _cover,
                OwnerName = _ownerName,
                Pubdate = _pubdate,
                OpenFolderWhenDone = OpenFolderCheck.IsChecked == true
            });
        }
        Close();
    }

    private void BuildAudioOnlyRequests(List<EpisodeRow> selectedEpisodes)
    {
        var title = string.IsNullOrWhiteSpace(_title) ? _bvid : _title;
        var audio = _selectedAudio!;
        var audioLabel = DownloadSelection.BuildAudioLabel(audio.Tier, audio.DisplayText);

        Requests = new List<VideoDownloadRequest>(selectedEpisodes.Count);
        foreach (var episode in selectedEpisodes)
        {
            var isCurrent = _options != null && episode.Cid == _options.Cid;
            Requests.Add(new VideoDownloadRequest
            {
                Bvid = _bvid,
                Cid = episode.Cid,
                Title = title,
                PartTitle = _episodes.Count > 1 ? episode.Title : "",
                EpisodeIndex = episode.Index,
                QualityLabel = audioLabel,
                AudioTier = audio.Tier,
                Output = DownloadOutput.AudioOnly,
                SaveDanmaku = false,
                SaveSubtitles = false,
                SaveCover = CoverCheck.IsChecked == true,
                NeedsResolve = !isCurrent,
                // 若当前集是 durl 单流(无独立音轨地址), 保留 UseMuxed=true 触发下载器重新解析音轨
                UseMuxed = isCurrent && _options!.UseMuxed,
                AudioUrls = isCurrent && !_options!.UseMuxed
                    ? new List<string>(audio.Urls)
                    : new List<string>(),
                DurationMs = isCurrent ? _options!.DurationMs : episode.DurationMs,
                EstimatedBytes = isCurrent ? audio.EstimatedBytes : 0,
                EstimatedAudioBytes = isCurrent ? audio.EstimatedBytes : 0,
                Cover = _cover,
                OwnerName = _ownerName,
                Pubdate = _pubdate,
                OpenFolderWhenDone = OpenFolderCheck.IsChecked == true
            });
        }
    }

    private List<VideoDownloadRequest> BuildCoverOnlyRequests()
    {
        if (string.IsNullOrWhiteSpace(_cover))
        {
            Svc.Toast.Show("没有可下载的封面图片");
            return new List<VideoDownloadRequest>();
        }
        // 封面属于整个稿件(bvid 维度), 各分 P 共用一张: 只生成一条, 由 DownloadActions 直接存原图。
        return new List<VideoDownloadRequest>
        {
            new()
            {
                Bvid = _bvid,
                Cid = _episodes.FirstOrDefault(r => r.IsSelected)?.Cid ?? _currentCid,
                Title = string.IsNullOrWhiteSpace(_title) ? _bvid : _title,
                Output = DownloadOutput.CoverOnly,
                SaveDanmaku = false,
                SaveSubtitles = false,
                SaveCover = true,
                Cover = _cover,
                OpenFolderWhenDone = OpenFolderCheck.IsChecked == true
            }
        };
    }

    private void OnErrorCoverClick(object sender, RoutedEventArgs e)
    {
        var saveCover = CoverCheck.IsChecked == true;
        PersistChoices(DownloadOutput.CoverOnly,
            DanmakuCheck.IsChecked == true, SubtitleCheck.IsChecked == true, saveCover);
        Requests = BuildCoverOnlyRequests();
        if (Requests.Count > 0) Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private void OnRetryClick(object sender, RoutedEventArgs e) => LoadOptionsAsync().Forget();

    // ------------------------------------------------------------ 三态切换

    private void ShowLoading()
    {
        LoadingPanel.Visibility = Visibility.Visible;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ContentPanel.Visibility = Visibility.Collapsed;
        if (StartButton != null) StartButton.IsEnabled = false;
    }

    private void ShowError(string message)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ContentPanel.Visibility = Visibility.Collapsed;
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        ErrorCoverButton.Visibility = string.IsNullOrWhiteSpace(_cover)
            ? Visibility.Collapsed : Visibility.Visible;
        if (StartButton != null) StartButton.IsEnabled = false;
    }

    private void ShowContent()
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ContentPanel.Visibility = Visibility.Visible;
        if (StartButton != null) StartButton.IsEnabled = true;
        UpdateOutputModeUi();
        UpdateFileNameText();
    }
}
