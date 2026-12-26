using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : PlayerSurface
{
    // ------------------------------------------------------------ 字幕全链路
    //
    // 数据: /x/player/wbi/v2 拿轨道列表 → 下载字幕 JSON → 内存时间轴。
    // 渲染: WPF 浮层(SubitleLayer), 时间用媒体时间(见 RefreshSubtitleNow)。
    // 记忆: SubtitleEnabled(开关) / SubtitleLan(语言) / SubtitleFontPercent(字号)。
    //
    // 为什么不用 LibVLC 原生字幕: 要把 JSON 转成临时 SRT 文件再挂给 Media,
    // 文件生命周期/样式控制都是额外负担; WPF 层还能任意调字号与延迟。

    /// <summary>本次播放可选的字幕轨(CC + AI, 已按接口顺序去重)。属于"这一片"。</summary>
    private readonly List<SubtitleTrack> _subtitleTracks = new();

    /// <summary>当前轨道的时间轴(毫秒, 按 FromMs 有序 —— 二分查找的前提)。属于"这一片"。</summary>
    private readonly List<SubtitleCue> _subtitleCues = new();

    /// <summary>字幕当前是否处于"显示中"状态(用户显式开的, 与"有轨道"是两回事)。</summary>
    private bool _subtitleOn;

    /// <summary>轨道列表正在加载(按钮显示加载态用)。</summary>
    private bool _subtitleLoadingTracks;

    /// <summary>字幕本体正在下载(弹层提示行用)。</summary>
    private bool _subtitleLoadingCues;

    /// <summary>"有字幕但未登录拿不到"(need_login_subtitle)。提示文案用它区分"真没有"。</summary>
    private bool _subtitleNeedsLogin;

    /// <summary>填充弹层列表时抑制 SelectionChanged(与 _fillingQualityMenu 同款闸)。</summary>
    private bool _fillingSubtitleMenu;

    /// <summary>最近一次加载失败的提示(弹层显示; 空串 = 没有错误)。</summary>
    private string _subtitleError = "";

    /// <summary>当前选中的语言(lan 代码; 空串 = 没选)。换片自动选轨的偏好之一。</summary>
    private string _subtitleLan = "";

    /// <summary>字幕延迟(毫秒, 正 = 字幕延后)。本片内有效, 不持久化 —— 延迟几乎总是"这一片"的特性。</summary>
    private long _subtitleDelayMs;

    /// <summary>字幕请求的取消源: 换片、切轨和关窗时作废旧请求, 也阻止同片旧轨的响应回写。</summary>
    private CancellationTokenSource? _subtitleCts;

    /// <summary>导出在途闸: 保存对话框打开或文件还在写入时, 不重复发起导出。</summary>
    private bool _subtitleExporting;

    /// <summary>
    /// 字幕刷新心跳(100ms)。为什么不用 TimeChanged 逐条驱动: 那个事件在 seek 等待期
    /// 可能不来(看门狗路径), 而字幕必须"哪怕时间没变也要能藏/显" —— 独立心跳最省心。
    /// 定时器由反射式 StopAllTimers 自动停(见 Lifetime.cs 的说明), 不用手动清理。
    /// </summary>
    private DispatcherTimer? _subtitleTimer;

    /// <summary>上一次写到 SubtitleText 的文本。相同就不碰控件, 免得每 100ms 重排一次。</summary>
    private string _subtitleLastText = "";

    /// <summary>延迟步进(毫秒)。0.2s 一档: AI 字幕的偏差常在 ±1~3s, 0.1 太细 0.5 太粗。</summary>
    private const long SubtitleDelayStepMs = 200;

    /// <summary>延迟的上下限。±10s 之外基本就是"选错了轨", 该换轨而不是调延迟。</summary>
    private const long SubtitleDelayMaxMs = 10_000;

    // ------------------------------------------------------------ 入口与加载

    /// <summary>控制栏字幕按钮点击: 走统一的弹层开关(点一下展开, 再点一下收起)。</summary>
    private void OnSubtitleClick(object sender, RoutedEventArgs e)
    {
        FillSubtitleMenu();
        TogglePlayerPopup(SubtitlePopup);
    }

    /// <summary>
    /// 拉取播放器信息(字幕轨 + 章节; 换片后由 LoadVideoAsync 并行调起, 不 await —— 绝不阻塞起播)。
    /// 章节与字幕在同一个 player/wbi/v2 响应里, 所以这里一次请求拿两份数据;
    /// 章节不依赖字幕开关 —— 关着字幕时章节照样要能用。
    /// gen 用调用方的加载代次而不是自己的: 两者都必须跟着"这次换片"走,
    /// 用户连点两个视频时, 慢的那个响应不能盖到新视频上。
    /// </summary>
    private async Task LoadPlayerInfoAsync(int gen, CancellationToken externalToken = default)
    {
        var token = BeginSubtitleFetch();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, externalToken);
        _subtitleTracks.Clear();
        _subtitleCues.Clear();
        _subtitleError = "";
        _subtitleNeedsLogin = false;
        _subtitleLoadingTracks = true;
        _subtitleLoadingCues = false;
        _subtitleOn = false;
        HideSubtitleLayer();
        UpdateSubtitleButton();
        UpdateSubtitleHint();

        try
        {
            var (_, _, tracks, needLogin, chapters) = await Svc.Api.GetPlayerInfoAsync(
                _currentBvid, _currentCid, linked.Token);
            if (_closing || gen != _loadGen || token.IsCancellationRequested || externalToken.IsCancellationRequested) return;
            _subtitleLoadingTracks = false;
            _subtitleNeedsLogin = needLogin;
            _subtitleTracks.AddRange(tracks);
            // 章节先落地(在"有没有字幕轨"的判断之前): 它们是两件独立的事,
            // 没字幕的视频照样可能有章节(课程/纪录片都是这种)。
            // 本地文件不应用在线章节: 切到本地文件时加载不改 _loadGen, 上面那道 gen 闸拦不住,
            // 在线章节会盖到本地文件上(本地文件自己的章节是读文件拿的, 两者会打架)。
            if (!_isLocalPlayback) ApplyChapters(chapters);

            if (_subtitleTracks.Count == 0)
            {
                // 没轨道: 自动显示开着也无处可用, 弹层给一句说得清的原因
                UpdateSubtitleButton();
                UpdateSubtitleHint();
                return;
            }

            // 自动显示开着 → 选轨起显; 否则只填弹层等用户点
            if (Svc.Settings.SubtitleEnabled)
            {
                var preferred = SubtitleParser.PickPreferred(_subtitleTracks, _subtitleLan);
                if (preferred != null) await SelectSubtitleTrackAsync(preferred, gen);
                return;
            }
            UpdateSubtitleButton();
            UpdateSubtitleHint();
        }
        catch (Exception ex)
        {
            if (_closing || gen != _loadGen || token.IsCancellationRequested) return;
            _subtitleLoadingTracks = false;
            _subtitleError = ex.Message;
            UpdateSubtitleButton();
            UpdateSubtitleHint();
        }
    }

    /// <summary>
    /// 选择一条轨道并下载时间轴。
    /// 成功后把 SubtitleEnabled/SubtitleLan 一起落盘: 点开字幕这个动作本身就是
    /// 偏好表达 —— 下一个有字幕的视频应该自动起显(这正是"开启后记忆"的语义)。
    /// </summary>
    private async Task SelectSubtitleTrackAsync(SubtitleTrack track, int gen)
    {
        var token = BeginSubtitleFetch();
        _subtitleLoadingCues = true;
        _subtitleError = "";
        UpdateSubtitleHint();
        UpdateSubtitleButton();

        try
        {
            var (ok, err, cues) = await track.LoadCuesAsync(Svc.Api.GetSubtitleCuesAsync, token);
            if (_closing || gen != _loadGen || token.IsCancellationRequested) return;
            _subtitleLoadingCues = false;

            if (!ok || cues.Count == 0)
            {
                _subtitleError = err ?? "字幕内容为空";
                _subtitleOn = false;
                HideSubtitleLayer();
                UpdateSubtitleHint();
                UpdateSubtitleButton();
                return;
            }
            _subtitleCues.Clear();
            _subtitleCues.AddRange(cues);
            _subtitleLan = track.Lan;
            _subtitleOn = true;
            _subtitleLastText = "\0";   // 强制下一跳写一次文本(隐藏态刚被展示)
            // 诊断: 光看界面判断不了是"时间不走"还是"时间轴本身只有一句/首句超长"。
            // 这里写一行摘要(每片一次, 不刷屏): 轨、条数、首末条时间、本片时长 ——
            // 首条 to 接近时长就是脏数据, 分布正常则是取时间的一侧有问题。
            WritePlayerDebug(
                $"[Subtitle] track={track.Lan} cues={cues.Count} " +
                $"first={cues[0].FromMs}~{cues[0].ToMs}ms " +
                $"last={cues[^1].FromMs}~{cues[^1].ToMs}ms total={_totalMs}ms\n");
            StartSubtitleTimer();
            RefreshSubtitleNow();
            UpdateSubtitleHint();
            UpdateSubtitleButton();
            // 偏好落盘: 开关 + 语言一起记(这里 gen 已校验, 换片不会带着旧偏好跑)
            Svc.Settings.UpdateSubtitleSettings(true, track.Lan);
        }
        catch (Exception ex)
        {
            if (_closing || gen != _loadGen || token.IsCancellationRequested) return;
            _subtitleLoadingCues = false;
            _subtitleError = ex.Message;
            _subtitleOn = false;
            HideSubtitleLayer();
            UpdateSubtitleHint();
            UpdateSubtitleButton();
        }
    }

    /// <summary>快捷键 C 的开关语义: 显示中 → 关; 没显示 → 用当前偏好(上次语言/自动选轨)起显。</summary>
    private void ToggleSubtitleByKey()
    {
        if (_closing) return;
        if (_subtitleOn)
        {
            CloseSubtitle();
            return;
        }
        if (_subtitleTracks.Count == 0)
        {
            // 没轨道时给一句说得清的提示(直播/本地/未加载/真没有), 别让按键像坏了一样
            if (!_isLive && !_isLocalPlayback && _currentCid > 0 && !_subtitleLoadingTracks)
                _ = LoadPlayerInfoAsync(_loadGen);
            Svc.Toast.Show(_subtitleLoadingTracks ? "正在获取字幕轨…"
                : _subtitleNeedsLogin ? "该视频有 AI 字幕, 登录后可查看"
                : _isLive || _isLocalPlayback ? "直播与本地文件没有字幕" : "该视频暂无字幕");
            return;
        }
        var preferred = SubtitleParser.PickPreferred(_subtitleTracks,
            _subtitleOn ? _subtitleLan : Svc.Settings.SubtitleLan);
        if (preferred == null) return;
        _ = SelectSubtitleTrackAsync(preferred, _loadGen);
    }

    /// <summary>关闭字幕(弹层第一项 / 快捷键 C 在开启态下)。只关显示, 轨道数据留着可再开。</summary>
    private void CloseSubtitle()
    {
        if (_subtitleLoadingCues)
        {
            CancelSubtitleFetch();
            _subtitleLoadingCues = false;
        }
        else if (!_subtitleOn && SubtitleLayer != null && SubtitleLayer.Visibility != Visibility.Visible) return;
        _subtitleOn = false;
        _subtitleLastText = "";
        HideSubtitleLayer();
        StopSubtitleTimer();
        UpdateSubtitleButton();
        UpdateSubtitleHint();
        // 开关落盘 + 广播(设置页同步); 语言保持 —— 用户只是关显示, 不是换偏好
        Svc.Settings.UpdateSubtitleSettings(false);
    }

    private CancellationToken BeginSubtitleFetch()
    {
        CancelSubtitleFetch();
        _subtitleCts = new CancellationTokenSource();
        return _subtitleCts.Token;
    }

    /// <summary>换片/切轨/关窗时掐掉还没回来的字幕请求。</summary>
    private void CancelSubtitleFetch()
    {
        var cts = _subtitleCts;
        _subtitleCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { /* 已取消也无妨 */ }
        try { cts.Dispose(); } catch { }
    }

    // ------------------------------------------------------------ 弹层

    /// <summary>填充字幕弹层: 第一项「关闭字幕」, 其余为各轨道; 高亮当前状态。</summary>
    private void FillSubtitleMenu()
    {
        if (SubtitleList == null) return;
        _fillingSubtitleMenu = true;
        try
        {
            SubtitleList.Items.Clear();
            SubtitleList.Items.Add(new ListBoxItem { Tag = "", Content = "关闭字幕" });
            foreach (var t in _subtitleTracks)
                SubtitleList.Items.Add(new ListBoxItem { Tag = t.Lan, Content = t.DisplayName });

            // 高亮: 显示中 → 当前语言; 没显示 → 「关闭字幕」
            var want = _subtitleOn ? _subtitleLan : "";
            for (var i = 0; i < SubtitleList.Items.Count; i++)
            {
                if (SubtitleList.Items[i] is ListBoxItem li && li.Tag is string lan &&
                    string.Equals(lan, want, StringComparison.OrdinalIgnoreCase))
                {
                    SubtitleList.SelectedIndex = i;
                    break;
                }
            }

            if (SubtitleFontSlider != null && !_subtitleFontSliderSyncing)
                SubtitleFontSlider.Value = Svc.Settings.SubtitleFontPercent;
            UpdateSubtitleDelayText();
        }
        finally
        {
            _fillingSubtitleMenu = false;
        }
    }

    /// <summary>弹层选中项变化: 空 Tag = 关闭; 其余按 lan 找轨道加载。
    /// 加载失败后再点同一条轨道会重试(选同轨且未显示时不再被短路) ——
    /// 否则遇到一次网络抖动就永远点不动了。</summary>
    private void OnSubtitleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingSubtitleMenu || SubtitlePopup == null) return;
        if (SubtitleList.SelectedItem is not ListBoxItem li) return;
        SubtitlePopup.IsOpen = false;
        if (li.Tag is not string lan) return;
        if (lan.Length == 0)
        {
            CloseSubtitle();
            return;
        }
        // 同轨且已在显示: 无事可做; 同轨但没显示(失败过): 继续走重试
        if (string.Equals(lan, _subtitleLan, StringComparison.OrdinalIgnoreCase) && _subtitleOn) return;
        var track = _subtitleTracks.Find(t => string.Equals(t.Lan, lan, StringComparison.OrdinalIgnoreCase));
        if (track == null) return;
        _ = SelectSubtitleTrackAsync(track, _loadGen);
    }

    private void UpdateSubtitleHint()
    {
        if (SubtitleHintText == null) return;
        string text;
        if (_subtitleLoadingTracks) text = "正在获取字幕轨…";
        else if (_subtitleLoadingCues) text = "字幕加载中…";
        else if (_subtitleError.Length > 0) text = "加载失败: " + _subtitleError + "(可重试: 再点一次该轨道)";
        else if (_subtitleTracks.Count == 0 && _isLive) text = "直播没有字幕";
        else if (_subtitleTracks.Count == 0 && _isLocalPlayback) text = "本地文件没有字幕";
        else if (_subtitleTracks.Count == 0 && _subtitleNeedsLogin) text = "该视频有 AI 字幕, 登录后可查看";
        else if (_subtitleTracks.Count == 0) text = "该视频暂无字幕";
        else text = "";
        SubtitleHintText.Text = text;
    }

    /// <summary>同步字幕按钮的视觉态: 置灰(无轨) / 关(压暗+斜线) / 开(纯白)。</summary>
    private void UpdateSubtitleButton()
    {
        if (BtnSubtitle == null || SubtitleBtnText == null) return;
        var usable = !_isLive && !_subtitleLoadingTracks && (!_isLocalPlayback || _subtitleTracks.Count > 0);
        BtnSubtitle.IsEnabled = usable;
        BtnSubtitle.Opacity = usable ? 1.0 : 0.4;
        // 与弹幕按钮同款 —— 颜色从 PlayerChrome* 取, 深浅两套配色各自可读。
        var brush = _subtitleOn
            ? PlayerChromeBrush("PlayerChromeTextPrimaryBrush", System.Windows.Media.Brushes.White)
            : PlayerChromeBrush("PlayerChromeIconOffBrush", System.Windows.Media.Brushes.Gray);
        SubtitleBtnText.Foreground = brush;
        if (SubtitleOffSlash != null)
        {
            SubtitleOffSlash.Stroke = brush;
            SubtitleOffSlash.Visibility = _subtitleOn ? Visibility.Collapsed : Visibility.Visible;
        }
        BtnSubtitle.ToolTip = _subtitleOn
            ? "字幕: " + _subtitleLan + " (C)"
            : "字幕 (C)";
        if (BtnSubtitleExport != null)
        {
            var canExport = CanExportSubtitle;
            BtnSubtitleExport.IsEnabled = canExport;
            BtnSubtitleExport.Opacity = canExport ? 1.0 : 0.4;
        }
    }

    // ------------------------------------------------------------ 导出

    private bool CanExportSubtitle =>
        !_closing && !_isLive && !_isLocalPlayback && _subtitleOn &&
        !_subtitleLoadingTracks && !_subtitleLoadingCues && !_subtitleExporting && _subtitleCues.Count > 0;

    /// <summary>
    /// 导出入口。用 PreviewMouseLeftButtonDown 而不是 Button.Click / PreviewMouseLeftButtonUp:
    /// SubtitlePopup 是 StaysOpen="False", 弹层自身握着鼠标捕获(PopupRoot)。
    /// · Up 在弹层捕获下根本送不进可视树(实测 PreviewDown=1 / PreviewUp=0);
    /// · ButtonBase 在按下时会 CaptureMouse() 抢走捕获, 和弹层互相卡死 ——
    ///   Click 永远不触发, 捕获却一直挂在按钮上 ⇒ 整个应用鼠标都失灵。
    /// 所以「导出字幕…」做成 Border(不捕获鼠标) + PreviewDown 直接触发, 并吞掉这一下
    /// 以免再走 ButtonBase 那条抢捕获的路径。参见 XAML 里 PlayerGhostBorder 的说明。
    /// </summary>
    private void OnExportSubtitlePreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        e.Handled = true;
        _ = ExportSubtitleAsync();
    }

    private async Task ExportSubtitleAsync()
    {
        if (!CanExportSubtitle) return;
        _subtitleExporting = true;
        UpdateSubtitleButton();
        try
        {
            // 保存框是模态的, 但仍会泵消息(比如自动连播)。打开前一起快照字幕和文件名,
            // 避免换片后用旧标题保存新字幕。导出使用轨道原本的时间轴, 播放器的延迟只作用于显示。
            var cues = _subtitleCues.ToArray();
            var title = string.IsNullOrWhiteSpace(_videoTitle) ? _currentBvid : _videoTitle;
            var page = _pages.Count > 1 ? _pages.Find(p => p.Cid == _currentCid) : null;
            var part = page is { Page: > 0 } ? $"_P{page.Page}" : "";
            var name = FileNameUtil.Sanitize(title, "字幕") + part + "_" +
                       FileNameUtil.Sanitize(_subtitleLan, "字幕");
            SubtitlePopup.IsOpen = false;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出字幕",
                FileName = name + ".srt",
                InitialDirectory = AppPaths.DownloadDir,
                Filter = "SRT 字幕 (*.srt)|*.srt|纯文本 (*.txt)|*.txt",
                DefaultExt = ".srt",
                AddExtension = true,
                OverwritePrompt = true
            };
            if (dialog.ShowDialog(HostWindow) != true) return;

            var path = dialog.FileName;
            // 手填 .txt / .srt 时以文件扩展名为准, 避免保存出后缀和内容对不上的文件。
            var plainText = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".txt" => true,
                ".srt" => false,
                _ => dialog.FilterIndex == 2
            };
            var contents = plainText ? SubtitleExport.ToText(cues) : SubtitleExport.ToSrt(cues);
            if (contents.Length == 0)
            {
                Svc.Toast.Show("当前字幕轨没有可导出的内容");
                return;
            }
            // 复用 UTF-8 原子写入: 保存失败时保留已有文件, 写盘也不阻塞播放界面。
            await Task.Run(() => AtomicFile.WriteAllText(path, contents));
            if (!_closing) Svc.Toast.Show("字幕已保存");
        }
        catch (Exception ex)
        {
            if (!_closing) Svc.Toast.Show("字幕导出失败: " + ex.Message);
        }
        finally
        {
            _subtitleExporting = false;
            if (!_closing) UpdateSubtitleButton();
        }
    }

    // ------------------------------------------------------------ 延迟与字号

    // 延迟 ± 与导出一致: 用 PreviewMouseLeftButtonDown(Border 不抢捕获), 见 PlayerGhostBorder 说明。
    private void OnSubtitleDelayPlusPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        e.Handled = true;
        ShiftSubtitleDelay(+1);
    }

    private void OnSubtitleDelayMinusPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        e.Handled = true;
        ShiftSubtitleDelay(-1);
    }

    /// <summary>延迟步进。±10s 夹取 —— 出了这范围该换轨而不是继续调。</summary>
    private void ShiftSubtitleDelay(int sign)
    {
        _subtitleDelayMs = Math.Clamp(
            _subtitleDelayMs + sign * SubtitleDelayStepMs,
            -SubtitleDelayMaxMs, SubtitleDelayMaxMs);
        UpdateSubtitleDelayText();
        // 立刻按新延迟刷新一次: 0.2s 的挪动当场就能看到对没对上
        RefreshSubtitleNow();
    }

    private void UpdateSubtitleDelayText()
    {
        if (SubtitleDelayValue == null) return;
        var s = _subtitleDelayMs / 1000.0;
        SubtitleDelayValue.Text = s == 0 ? "0.0s"
            : (s > 0 ? "+" : "−") + Math.Abs(s).ToString("0.0#") + "s";
    }

    /// <summary>字号滑杆回灌闸: FillSubtitleMenu 里赋初值时不触发落盘(与 _syncingDanmakuLook 同款)。</summary>
    private bool _subtitleFontSliderSyncing;

    private void OnSubtitleFontChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
    {
        if (_subtitleFontSliderSyncing) return;
        var percent = (int)Math.Round(e.NewValue);
        if (Svc.Settings.SubtitleFontPercent == percent) return;
        Svc.Settings.SetSubtitleFontPercent(percent);
        if (SubtitleFontValue != null) SubtitleFontValue.Text = percent + "%";
        ApplySubtitleStyle();
    }

    /// <summary>设置页(或其它窗口)改了字幕设置: 同步字号与开关态。</summary>
    private void OnSubtitleSettingsChanged()
    {
        if (_closing) return;
        if (SubtitleFontSlider != null)
        {
            _subtitleFontSliderSyncing = true;
            try { SubtitleFontSlider.Value = Svc.Settings.SubtitleFontPercent; }
            finally { _subtitleFontSliderSyncing = false; }
        }
        if (SubtitleFontValue != null) SubtitleFontValue.Text = Svc.Settings.SubtitleFontPercent + "%";
        ApplySubtitleStyle();
        UpdateSubtitleButton();
    }

    // ------------------------------------------------------------ 渲染

    /// <summary>按视频区尺寸、控制栏显隐与设置算字幕字号/最大宽/底边距, 并跟随全局界面字体(规则见 SubtitleLayoutPolicy)。</summary>
    private void ApplySubtitleStyle()
    {
        if (SubtitleLayer == null || SubtitleText == null || VideoAreaRoot == null) return;
        var videoH = VideoAreaRoot.ActualHeight;
        // 基准字号随视频区高度走: 全屏(~1080)≈40px、常规(760 窗)≈22px; 小窗/矮窗下限放宽到 11 避免占掉半屏。
        var basePx = SubtitleLayoutPolicy.ComputeBasePx(videoH, _isMiniWindow);
        SubtitleText.FontSize = basePx * Svc.Settings.SubtitleFontPercent / 100.0;
        SubtitleText.LineHeight = SubtitleText.FontSize * 1.35;
        // 最大宽限在 78%: 字幕超出画面边缘必然难读, 换行比溢出好
        SubtitleText.MaxWidth = Math.Max(240, VideoAreaRoot.ActualWidth * 0.78);
        // 界面字体: 字幕层在独立浮层可视树里, 不跟窗口继承走(同弹幕层)
        SubtitleText.FontFamily = UiFont.Current;

        // 底边距: 小窗/矮窗且控制栏已隐藏时贴近底部(避开底部细进度条), 控制栏展开时避让控制栏(issue #200 问题三)。
        var bottomMargin = SubtitleLayoutPolicy.ComputeBottomMargin(videoH, _isMiniWindow, _controlsHidden);
        var margin = new Thickness(
            SubtitleLayoutPolicy.HorizontalMargin, 0,
            SubtitleLayoutPolicy.HorizontalMargin, bottomMargin);
        if (SubtitleLayer.Margin != margin) SubtitleLayer.Margin = margin;
    }

    /// <summary>显示字幕层并写入文本。空文本 = 直接隐藏。</summary>
    private void ShowSubtitleText(string text)
    {
        if (SubtitleLayer == null || SubtitleText == null) return;
        if (string.IsNullOrEmpty(text))
        {
            HideSubtitleLayer();
            return;
        }
        if (SubtitleText.Text != text) SubtitleText.Text = text;
        if (SubtitleLayer.Visibility != Visibility.Visible) SubtitleLayer.Visibility = Visibility.Visible;
    }

    private void HideSubtitleLayer()
    {
        if (SubtitleLayer == null) return;
        if (SubtitleLayer.Visibility != Visibility.Collapsed)
            SubtitleLayer.Visibility = Visibility.Collapsed;
    }

    private void StartSubtitleTimer()
    {
        _subtitleTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _subtitleTimer.Tick -= OnSubtitleTimerTick;
        _subtitleTimer.Tick += OnSubtitleTimerTick;
        _subtitleTimer.Start();
    }

    private void StopSubtitleTimer()
    {
        if (_subtitleTimer == null) return;
        _subtitleTimer.Stop();
        _subtitleTimer.Tick -= OnSubtitleTimerTick;
        _subtitleTimer = null;
    }

    private void OnSubtitleTimerTick(object? sender, EventArgs e) => RefreshSubtitleNow();

    /// <summary>
    /// 按当前媒体时间刷新字幕文本。
    ///
    /// 不能读弹幕时钟 DanmakuClock(): 它的校准点 <see cref="DispatchDanmaku"/> 在关闭弹幕时
    /// 直接 return, 会导致 `_dmClockRunning` 恒为 false、DanmakuClock() 永远返回 0,
    /// 字幕每一跳都按 0ms 查表而一直停在第一句。弹幕开关与字幕是两件事, 不该有这种耦合。
    /// (校准已挪到 <see cref="OnTimeChanged"/>, 见 PlayerWindow.Playback.cs。)
    ///
    /// 这里读媒体时间(10Hz 心跳, 不是逐帧路径, 一次原生读取可忽略), 且与章节的
    /// "当前播放位置"共用 <see cref="CurrentPlaybackMs"/>: 暂停时它不动、倍速时它按媒体
    /// 时间走、seek 后它就是落点 —— 不再经过"墙钟外推 + 校准"那层间接。
    /// </summary>
    private void RefreshSubtitleNow()
    {
        if (_closing) return;
        // 聆听态: 字幕不画在视频层上, 而是作为“歌词”写进听视频面板。
        // 已播完: 字幕层被 EndOverlay 盖着, 不刷可见性。
        if (_isListenMode)
        {
            UpdateListenLyricsNow();
            HideSubtitleLayer();
            return;
        }
        if (_ended)
        {
            HideSubtitleLayer();
            return;
        }
        if (!_subtitleOn || _subtitleCues.Count == 0)
        {
            HideSubtitleLayer();
            return;
        }
        var ms = CurrentPlaybackMs() + _subtitleDelayMs;
        var text = SubtitleParser.VisibleText(_subtitleCues, ms);
        // 文本没变就不碰控件: 100ms 心跳 × 每次都赋值 = 每 100ms 一次重排, 纯浪费
        if (text == _subtitleLastText) return;
        _subtitleLastText = text;
        ShowSubtitleText(text);
    }

    /// <summary>换片时清掉字幕的全部"这一片"状态(由 ResetForNewMedia 调用)。</summary>
    private void ResetSubtitleForNewMedia()
    {
        CancelSubtitleFetch();
        _subtitleTracks.Clear();
        _subtitleCues.Clear();
        _subtitleOn = false;
        _subtitleLoadingTracks = false;
        _subtitleLoadingCues = false;
        _subtitleNeedsLogin = false;
        _subtitleError = "";
        _subtitleDelayMs = 0;
        _subtitleLastText = "";
        _listenLyricLastText = "";
        StopSubtitleTimer();
        HideSubtitleLayer();
        UpdateSubtitleButton();
        if (SubtitleHintText != null) SubtitleHintText.Text = "";
    }
}
