using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : PlayerSurface
{
    // ------------------------------------------------------------ 「听视频」纯音频模式

    /// <summary>
    /// 是否处于「听视频」纯音频模式。
    /// 登记在 <see cref="PersistentFields"/>: 它是**窗口级的播放模式**(同 _isFillWindow),
    /// 用户切到纯音频连听几集是常态, 换片不该把它弹回视频。
    /// </summary>
    private bool _isListenMode;

    /// <summary>
    /// 是否正在切换聆听态(异步停流期间)。
    ///
    /// 切换是 async: 后台 `Stop()` 要等约 1 秒, 这段时间按钮仍然可点。
    /// 没有这道闸门的话, 第二次点击会另起一条"停流 + 起播"链, 两条链谁后起播不确定,
    /// 最后可能停在"按钮说听视频、实际播的是视频"的半状态。
    /// </summary>
    private bool _listenSwitching;

    /// <summary>
    /// 「听视频」用的 DASH 音轨地址(与 _lastAudioUrl 分开存)。
    ///
    /// 为什么不能复用 _lastAudioUrl: 那个字段的语义是"当前 Media 的 input-slave",
    /// 退出聆听态要用它重建原视频组合。聆听态期间它会被改成音轨单流,
    /// 退出时就再也拼不回视频了。
    /// </summary>
    private string? _listenAudioUrl;

    /// <summary>进入聆听态前记下的进度(切流后恢复, 与切清晰度同一套机制)</summary>
    private long _listenResumeMs;

    /// <summary>声波律动定时器(顶栏小 5 根 + 画面区大 7 根共用这一个)</summary>
    private DispatcherTimer? _listenWaveTimer;
    private int _listenWaveTick;

    /// <summary>正在拖动听视频进度条(拖动期间不听 500ms 心跳回写)。</summary>
    private bool _listenSeeking;

    /// <summary>听视频进度条按下那一刻的值, 用于判断原地单击是否需要 seek。</summary>
    private double _listenProgressStartValue;

    /// <summary>程序化回写音量滑杆时压住 ValueChanged。</summary>
    private bool _listenVolumeUpdating;

    private int _lastNonZeroVolume = 80;
    private int _listenCoverGen;
    private string _loadedListenCoverUrl = "";

    /// <summary>上一次写进歌词区的文本, 相同就不碰控件。</summary>
    private string _listenLyricLastText = "";

    /// <summary>程控回写进度条时压住 ValueChanged。</summary>
    private bool _listenProgressUpdating;

    /// <summary>声波每根条的相位延迟(设计稿 .11s 一档), 单位是 tick</summary>
    private static readonly double[] ListenWavePhase = { 0, 0.11, 0.22, 0.33, 0.44, 0.55, 0.66 };

    /// <summary>
    /// 「听视频」在这条片源上是否可用(直播是连续流、本地文件没有独立音轨)。
    /// 显隐不直接写在这里: 窄窗里顶栏还要把它收掉(见 PlayerWindow.Responsive.cs 的
    /// ApplyTopBarCompaction), 两处都往 BtnListen.Visibility 上写就会出现"谁后调用谁说了算"。
    /// 这里只维护"片源层面可不可用", 由 ApplyTopBarCompaction 把两个条件合起来落一次。
    /// 登记在 PerMediaStateFields: 它描述的是"这一片", 换片后必须重算。
    /// </summary>
    private bool _listenUsable = true;

    /// <summary>
    /// 「听视频」入口的可用性。
    /// 直播是连续流(没有"音轨地址"这种可单取的东西), 本地文件也没有独立音轨 ——
    /// 点了必然失败, 所以整颗按钮收起来而不是让它点了报错(设计稿第 05 节"无音轨就别给")。
    /// </summary>
    private void UpdateListenButtonState()
    {
        if (BtnListen == null) return;
        var usable = !_isLive && !_isLocalPlayback;
        _listenUsable = usable;
        // 显隐交给顶栏那一处统一落(窄窗收起 + 无音轨收起 是两个独立条件)。
        ApplyTopBarCompaction(ActualWidth);
        // 切到不支持的模式(换成直播/本地文件)时必须把聆听态收掉 —— 否则聆听遮罩会盖在
        // 一个根本没有独立音轨的片源上(界面显示"正在聆听", 实际播的是视频)。
        // 这里只做状态与视觉的收尾, 绝不去重建 Media: 本方法是在 ResetForNewMedia
        // 里被调的, 那时 _lastPlayUrl 还是上一条视频的地址 —— 让 ExitListenModeAsync 跑
        // 完整流程会用旧地址重新起播一次, 而调用方紧接着就要播新片源了。
        if (!usable && _isListenMode)
        {
            _isListenMode = false;
            ApplyListenMode(false);
        }
    }

    private void OnListenToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        // fire-and-forget: 两个方法内部都自己 try/catch(_closing 之后尤其不能把异常
        // 抛进 async void, 那会直接崩掉进程)。用 _ = 丢弃 Task 是安全的。
        if (_isListenMode) _ = ExitListenModeAsync();
        else _ = EnterListenModeAsync();
    }

    /// <summary>
    /// 后台停流。
    ///
    /// `EngineStop()` 会阻塞等待解码/vout 线程退出(实测约 1 秒, 见 TeardownAndCloseAsync),
    /// 绝不能放在 UI 线程上: 一旦它和"刚设好的遮罩/聆听画面"挤在同一个消息里,
    /// WPF 一帧都画不出来 —— 表现就是"点听视频先卡一下(窗口定格),
    /// 等 Stop 返回后界面才突然变成听视频"。
    /// 停流本身省不掉(LibVLC 3 里已有 input 时 play() 会被忽略), 但可以丢到后台等。
    /// </summary>
    private Task StopPlayerAsync() => Task.Run(() =>
    {
        try { EngineStop(); } catch { /* 已停/未起播/窗口正在拆解 */ }
    });

    /// <summary>
    /// 拿到当前片源的独立音轨地址; 已有缓存直接复用, 没有(常见于 ≤720P 走 durl 合流单流)
    /// 则单独拉一次强制 DASH 取流补音轨。校验代次/bvid/cid, 防止把上一条片的音轨写到新片上。
    /// </summary>
    private async Task<string?> EnsureListenAudioUrlAsync(
        int expectedGen, string bvid, long cid, bool forceRefresh = false)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(_listenAudioUrl)) return _listenAudioUrl;
        if (_closing || _isLocalPlayback || string.IsNullOrEmpty(bvid) || cid <= 0) return null;

        var (ok, _, fetchedUrl) = await Svc.Api.GetDashAudioUrlAsync(
            bvid, cid, Svc.Settings.PreferredAudioTier);
        if (_closing || expectedGen != _loadGen || _currentCid != cid ||
            !string.Equals(_currentBvid, bvid, StringComparison.Ordinal)) return null;

        if (ok && !string.IsNullOrEmpty(fetchedUrl)) _listenAudioUrl = fetchedUrl;
        return _listenAudioUrl;
    }

    /// <summary>
    /// 进入「听视频」: 切到 DASH 音轨单流播放, 画面区盖上聆听视觉。
    ///
    /// 为什么真的换流(而不是只给 Media 加 :no-video):
    /// 加 :no-video 只是让 LibVLC 不解码画面, 视频流照样在下载 —— 该省的流量一点没省,
    /// 而"听视频"这个功能的全部价值恰恰是省流量(以及省电/让笔记本安静)。
    /// 所以我们改播 playurl 里那条音频地址(input-slave 用的同一条), 视频流一个字节都不拉。
    ///
    /// 起播必然要重建 Media, 所以进度必须自己接上: 走 _resumeAfterSwitchMs 那套
    /// (Playing 事件里恢复), 与切清晰度完全同一条路 —— 别在这里再写一份恢复逻辑。
    ///
    /// 为什么是 async: 先把状态与聆听视觉切好(让遮罩/声波这一帧就画出来),
    /// 再把阻塞的 Stop 丢到后台 await, 最后回来起播。这样那 1 秒是"加载转圈中",
    /// 而不是"窗口冻住"。
    /// </summary>
    private async Task EnterListenModeAsync()
    {
        if (_closing || _isListenMode || _listenSwitching) return;
        if (_isLive || _isLocalPlayback) return;

        // 先占住切换闸再取音轨: durl 片源需要补拉一次 DASH, await 期间防连点。
        // 补取失败前不动当前播放、不弹视频加载遮罩; 拿到音轨后才停流切聆听。
        _listenSwitching = true;
        var loadGen = _loadGen;
        var bvid = _currentBvid;
        var cid = _currentCid;
        try
        {
            var audioUrl = await EnsureListenAudioUrlAsync(loadGen, bvid, cid);
            if (_closing || loadGen != _loadGen || _isListenMode || _currentCid != cid ||
                !string.Equals(_currentBvid, bvid, StringComparison.Ordinal)) return;
            if (string.IsNullOrEmpty(audioUrl))
            {
                Svc.Toast.Show("这条视频没有可用的音轨");
                return;
            }

            _isListenMode = true;
            // 先在暂停/播到一半时也能接上: 用当前播放位置(拿不到就从 0 开始)
            try { _listenResumeMs = EngineTimeMs; } catch { _listenResumeMs = 0; }
            if (_listenResumeMs < 0) _listenResumeMs = 0;

            ApplyListenMode(true);
            ShowLoading("正在切换到听视频…");

            var sw = Stopwatch.StartNew();
            await StopPlayerAsync();
            WritePlayerDebug($"[Listen] enter stop={sw.ElapsedMilliseconds}ms\n");

            // 等待期间被换片 / 切清晰度 / 关窗顶掉: 交给接管的那条流程, 这里绝不再起播 ——
            // 否则会拿旧地址把新流程刚起的流盖掉(最典型的是"新片开头突然响上一集的声音")。
            if (_closing || loadGen != _loadGen || !_isListenMode) return;
            if (!string.Equals(audioUrl, _listenAudioUrl, StringComparison.Ordinal))
            {
                // 期间地址保鲜把同一分 P 的音轨换成了新签名: 用最新地址继续, 别卡在聆听遮罩+加载圈。
                if (string.IsNullOrEmpty(_listenAudioUrl)) return;
                audioUrl = _listenAudioUrl;
            }

            _resumeAfterSwitchMs = _listenResumeMs;
            _resumeByStartTime = false;
            // 音轨是单流: audioUrl 传 null, 否则等于给音频文件再挂一条音频
            PlayMedia(BuildMedia(audioUrl, null));
        }
        catch (Exception ex)
        {
            if (_closing) return;
            // 失败要退回视频态: 否则按钮/遮罩说"正在聆听", 实际什么都没有
            _isListenMode = false;
            ApplyListenMode(false);
            HideLoading();
            WritePlayerDebug($"[Listen] enter failed: {ex.Message}\n");
            Svc.Toast.Show("切换到听视频失败: " + ex.Message);
        }
        finally
        {
            _listenSwitching = false;
        }
    }

    /// <summary>
    /// 退出「听视频」: 用原来的视频 + 音轨组合重建 Media(进度同样接回来), 收掉聆听视觉。
    ///
    /// 退出时不能直接 EngineStop() 就完事: 那样视频就再也不播了。
    /// 必须用 _lastPlayUrl/_lastAudioUrl 把"进入之前那条组合"原样拼回去 ——
    /// 这正是这两个字段必须原封不动保留的原因(见 _listenAudioUrl 的说明)。
    ///
    /// 与 <see cref="EnterListenModeAsync"/> 同为两阶段: 先收聆听视觉, 后台 Stop, 回来再起播。
    /// </summary>
    private async Task ExitListenModeAsync()
    {
        if (_closing || !_isListenMode || _listenSwitching) return;

        _listenSwitching = true;
        var loadGen = _loadGen;
        // 进入之前那条组合也先抓成本地量(await 期间可能被换片/切清晰度改写)
        var url = _lastPlayUrl;
        var audioUrl = _isLocalPlayback ? null : _lastAudioUrl;
        try
        {
            _isListenMode = false;

            try { _listenResumeMs = EngineTimeMs; } catch { _listenResumeMs = 0; }
            if (_listenResumeMs < 0) _listenResumeMs = 0;

            ApplyListenMode(false);

            if (string.IsNullOrEmpty(url))
            {
                // 没有可回溯的源: 只能停下(比播着一个不知道是什么的流强)
                await StopPlayerAsync();
                if (_closing) return;
                HideLoading();
                return;
            }

            ShowLoading("正在恢复视频…");
            var sw = Stopwatch.StartNew();
            await StopPlayerAsync();
            WritePlayerDebug($"[Listen] exit stop={sw.ElapsedMilliseconds}ms\n");

            // 等待期间换片 / 切清晰度 / 又重新点了聆听: 让接管的那条流程起播
            if (_closing || loadGen != _loadGen || _isListenMode) return;
            if (!string.Equals(url, _lastPlayUrl, StringComparison.Ordinal)) return;

            _resumeAfterSwitchMs = _listenResumeMs;
            _resumeByStartTime = false;
            // 本地文件是单文件源, 不能带 input-slave
            PlayMedia(BuildMedia(url, audioUrl));
        }
        catch (Exception ex)
        {
            if (_closing) return;
            HideLoading();
            WritePlayerDebug($"[Listen] exit failed: {ex.Message}\n");
            Svc.Toast.Show("恢复视频失败: " + ex.Message);
        }
        finally
        {
            _listenSwitching = false;
        }
    }

    /// <summary>
    /// 聆听态的视觉开关(唯一改 ListenOverlay / 顶栏按钮 ToolTip 的地方)。
    /// 收在一个方法里: 按钮提示、遮罩的显隐要跟着状态换, 散着写必然出现
    /// "按钮说听视频、实际播的是音轨"这种半状态。
    /// 「听视频」是图标按钮(与旁边三颗窗口按钮一致), 顶栏没有「正在聆听 m:ss」文字,
    /// 状态由整块 ListenOverlay 表达; 秒数只写进 ToolTip。
    /// </summary>
    private void ApplyListenMode(bool on)
    {
        if (!on) _listenCoverGen++;
        if (ListenOverlay != null)
        {
            ListenOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            // 音乐播放器面板要能点按: 进入聆听态后视频区手势不再有意义。
            ListenOverlay.IsHitTestVisible = on;
        }

        // 聆听态由面板自己接管传输/音量/倍速/字幕/全屏; 底部视频控制栏收起,
        // 否则两套控制同时存在既重复又容易让用户点到旧的清晰度/弹幕按钮。
        if (ControlBar != null)
            ControlBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) HideVolumePctHint();

        // 字幕层在聆听态由歌词区代替; 退出时由 RefreshSubtitleNow 的下一跳心跳恢复。
        if (BtnListen != null)
            BtnListen.ToolTip = on
                ? "退出听视频 · " + FormatListenLabel()
                : "听视频 (只播声音, 省流量)";

        if (on)
        {
            VideoAreaRoot.Cursor = System.Windows.Input.Cursors.Arrow;
            // 聆听态没有画面: 把视频区底色压成不透明近黑, 免得浮层窗口重摆位的那几十毫秒
            // 露出底下白底的视频 HWND(拖窗口/改大小时变白、不停闪)。
            EnsureListenOverlayBackdropOpaque();
            UpdateListenPlayerInfo();
            StartListenWave();
        }
        else
        {
            StopListenWave();
            RestoreListenOverlayBackdrop();
            if (ControlBar != null) ShowControls();
            // 退出聆听态: 字幕开着的话立刻按当前时间刷一次(否则要等下一跳心跳才回来)
            if (_subtitleOn) RefreshSubtitleNow();
        }

        // 聆听态不显示"控制栏收起时的底部进度": 它有自己的 ListenProgressSlider,
        // 而且聆听遮罩盖满整个视频区, 再挂一条视频进度只会重复。立即切换, 不等淡出。
        RefreshMiniProgressVisibility(animate: false);
        ApplyListenCompactLayout(on && _isMiniWindow);
    }

    /// <summary>
    /// 聆听面板在普通窗口里是大封面 + 歌词 + 两行控件; 进 16:9 小窗后高度只有 180~315 DIP,
    /// 完整面板会被 ScrollViewer 裁掉(进度条落在首屏下方), 同时控制栏与底部细进度又都被聆听态收起。
    /// 紧凑模式只保留「单行标题 + 可拖动进度条/时间 + 传输行(含返回视频)」, 常显在 320×180 最小尺寸内;
    /// 退出小窗或退出聆听立即按原值还原。
    /// </summary>
    private void ApplyListenCompactLayout(bool compact)
    {
        if (ListenOverlayTitle == null) return;

        SetVisible(ListenCoverSection, !compact);
        SetVisible(ListenOverlayAuthor, !compact);
        SetVisible(ListenStatusText, !compact);
        SetVisible(ListenWavePanel, !compact);
        SetVisible(ListenLyricsPanel, !compact);
        SetVisible(ListenSecondaryPanel, !compact);
        if (ListenCompactReturnButton != null)
            ListenCompactReturnButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        // 紧凑外边距把内容顶在 y≈50 之后: 避开顶部 28px 拖动带与右上角 10~44px 的「还原/关闭」栏。
        if (ListenContentPanel != null)
            ListenContentPanel.Margin = compact ? new Thickness(12, 32, 12, 8) : new Thickness(24, 20, 24, 28);

        ListenOverlayTitle.Margin = compact ? new Thickness(0) : new Thickness(0, 20, 0, 0);
        ListenOverlayTitle.TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap;
        if (compact)
        {
            ListenOverlayTitle.MaxHeight = 20;
            ListenOverlayTitle.LineHeight = 18;
            ListenOverlayTitle.SetResourceReference(TextBlock.FontSizeProperty, "Fs130");
        }
        else
        {
            ListenOverlayTitle.SetResourceReference(FrameworkElement.MaxHeightProperty, "Mh26x2");
            ListenOverlayTitle.SetResourceReference(TextBlock.LineHeightProperty, "Lh260");
            ListenOverlayTitle.SetResourceReference(TextBlock.FontSizeProperty, "Fs190");
        }

        if (ListenProgressRow != null)
            ListenProgressRow.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(0, 14, 0, 0);
        if (ListenTransportPanel != null)
            ListenTransportPanel.Margin = compact ? new Thickness(0, 4, 0, 0) : new Thickness(0, 14, 0, 0);

        SetTransportButtonSize(ListenPrevButton, compact ? 30 : 42, compact ? 30 : 42, new Thickness(0));
        SetTransportButtonSize(ListenBack10Button, compact ? 38 : 48, compact ? 32 : 42, new Thickness(4, 0, 4, 0));
        SetTransportButtonSize(ListenPlayButton, compact ? 38 : 58, compact ? 38 : 58,
            compact ? new Thickness(6, 0, 6, 0) : new Thickness(8, 0, 8, 0));
        SetTransportButtonSize(ListenForward10Button, compact ? 38 : 48, compact ? 32 : 42, new Thickness(4, 0, 4, 0));
        SetTransportButtonSize(ListenNextButton, compact ? 30 : 42, compact ? 30 : 42, new Thickness(0));
        if (ListenCompactReturnButton != null)
        {
            ListenCompactReturnButton.Height = 32;
            ListenCompactReturnButton.Margin = compact ? new Thickness(6, 0, 0, 0) : new Thickness(0);
        }

        if (ListenPlayButton != null)
        {
            ListenPlayButton.ApplyTemplate();
            if (ListenPlayButton.Template?.FindName("Bd", ListenPlayButton) is Border bd)
                bd.CornerRadius = new CornerRadius(compact ? 19 : 29);
        }

        static void SetVisible(FrameworkElement? el, bool visible)
        {
            if (el != null) el.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        static void SetTransportButtonSize(Button? button, double width, double height, Thickness margin)
        {
            if (button == null) return;
            button.Width = width;
            button.Height = height;
            button.Margin = margin;
        }
    }

    /// <summary>
    /// 聆听中的完整文案: 「正在聆听 m:ss」。秒数取自播放位置, 每秒由 UpdateListenLabel 刷进 ToolTip。
    ///
    /// 抽成 FormatListenLabel(): 进入聆听态与每秒刷新必须调同一个函数, 否则两处格式会走偏。
    /// </summary>
    private string FormatListenLabel()
    {
        long ms = 0;
        try { ms = EngineTimeMs; } catch { /* 播放器未就绪 */ }
        if (ms < 0) ms = 0;
        var t = TimeSpan.FromMilliseconds(ms);
        // 分钟补两位(设计稿写的是 "0:14", 但那样字串长度会在 10 分钟那一刻从 4 位变 5 位,
        // 而按钮在顶栏右对齐的 StackPanel 里 —— 宽度一变右侧那排窗口按钮就整体挪一下,
        // 与「稍后再看」那条"整排被推走"是同一类问题。补零后小时以内长度恒定。
        //跨过 1 小时仍会多一段(视频普遍不止一小时, 不再为它牺牲可读性)。
        return t.TotalHours >= 1
            ? $"正在聆听 {(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"正在聆听 {(int)t.TotalMinutes:D2}:{t.Seconds:D2}";
    }

    private void UpdateListenLabel()
    {
        if (BtnListen == null || !_isListenMode) return;
        BtnListen.ToolTip = "退出听视频 · " + FormatListenLabel();
    }

    /// <summary>封面图: 异步取一次(解码宽度按显示尺寸的两倍, 够清晰又不浪费内存)</summary>
    private void LoadListenCover(string? url)
    {
        if (ListenCover == null) return;
        url ??= "";
        if (_loadedListenCoverUrl == url && ListenCover.Source != null) return;

        var gen = ++_listenCoverGen;
        ListenCover.Source = null;
        if (ListenCoverBackdrop != null) ListenCoverBackdrop.Background = null;
        if (ListenCoverHost != null)
        {
            ListenCoverHost.Width = 360;
            ListenCoverHost.Height = 203;
        }
        if (ListenCoverPlaceholder != null)
        {
            ListenCoverPlaceholder.Text = string.IsNullOrWhiteSpace(url) ? "暂无封面" : "正在加载封面…";
            ListenCoverPlaceholder.Visibility = Visibility.Visible;
        }
        if (string.IsNullOrWhiteSpace(url)) return;
        _ = LoadListenCoverAsync(url, gen);
    }

    private async Task LoadListenCoverAsync(string url, int gen)
    {
        BitmapImage? img = null;
        try { img = await CoverLoader.LoadAsync(url, 720); }
        catch (Exception ex)
        {
            WritePlayerDebug($"[Listen] cover failed: {ex.Message}\n");
        }
        await Dispatcher.InvokeAsync(() =>
        {
            if (_closing || gen != _listenCoverGen ||
                !string.Equals(url, _coverUrl, StringComparison.Ordinal) || ListenCover == null) return;
            if (img == null)
            {
                if (ListenCoverPlaceholder != null)
                    ListenCoverPlaceholder.Text = "封面加载失败，点击重试";
                return;
            }
            _loadedListenCoverUrl = url;
            ListenCover.Source = img;
            if (ListenCoverPlaceholder != null)
                ListenCoverPlaceholder.Visibility = Visibility.Collapsed;
            // 模糊铺底: 同一张位图(不额外解码), 只负责填 Uniform 留出的空档。
            // 与动态单图同一个做法, 观感上像"唱片封面背后那层光晕"。
            if (ListenCoverBackdrop != null)
            {
                var fill = new ImageBrush(img)
                {
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center
                };
                fill.Freeze();
                ListenCoverBackdrop.SetValue(RenderOptions.BitmapScalingModeProperty,
                    BitmapScalingMode.Linear);
                ListenCoverBackdrop.Background = fill;
            }

            // 封面框按真实宽高比调整, 完整展示封面而不是只展示正方形:
            // 16:9 用横框、竖图/方图用对应的框 —— 只把最大边限制住, 另一边按比例算。
            // 图片本身 Stretch=Uniform, 所以永远不会被裁; 框跟着图变形是为了不留下大片空档。
            if (ListenCoverHost != null && img.PixelWidth > 0 && img.PixelHeight > 0)
            {
                const double maxW = 360;
                const double maxH = 260;
                var aspect = (double)img.PixelWidth / img.PixelHeight;
                var w = maxW;
                var h = w / aspect;
                if (h > maxH) { h = maxH; w = h * aspect; }
                ListenCoverHost.Width = Math.Round(w);
                ListenCoverHost.Height = Math.Round(h);
            }
        });
    }

    private void OnListenCoverClick(object sender, MouseButtonEventArgs e)
    {
        if (_closing || ListenCover == null || ListenCover.Source != null) return;
        LoadListenCover(_coverUrl);
        e.Handled = true;
    }

    /// <summary>
    /// 启动声波律动。用 DispatcherTimer 而不是 XAML Storyboard:
    /// ① 七根条各有各的相位与高度, Storyboard 要写十几组 BeginStoryboard;
    /// ② 更重要的是退出聆听必须能一处停掉 —— Storyboard 挂在模板上时,
    /// 遮罩收起了动画还在跑, 白烧 CPU。
    /// 33ms ≈ 30fps: 声波是随机的律动, 不需要 60fps, 省一半 CPU。
    /// 只驱动聆听态画面里的 7 根大波纹。
    /// </summary>
    private void StartListenWave()
    {
        _listenWaveTick = 0;
        if (_listenWaveTimer == null)
        {
            _listenWaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _listenWaveTimer.Tick += (_, _) =>
            {
                if (_closing || !_isListenMode) { StopListenWave(); return; }
                _listenWaveTick++;
                UpdateListenWave();
                // 文案里的秒数也挂在这个心跳上: 另开一个 1 秒定时器纯属多余
                if (_listenWaveTick % 30 == 0) UpdateListenLabel();
            };
        }
        _listenWaveTimer.Start();
        UpdateListenWave();
    }

    private void StopListenWave() => _listenWaveTimer?.Stop();

    /// <summary>
    /// 逐帧算声波高度。每根条 = 相位偏移的正弦 + 一点点随机抖动,
    /// 比纯随机更像"随声音起伏"(纯随机会跳得没有节奏感)。
    ///
    /// 只驱动聆听态画面里的大波纹(BigWave1~7)。胶囊待命/聆听外观一致, 状态只靠文案区分。
    /// </summary>
    private void UpdateListenWave()
    {
        // tick 到相位: 0.82s 一个周期 ≈ 25 tick(33ms 一 tick)
        const double periodTicks = 25.0;
        var t = _listenWaveTick;

        var big = new[] { BigWave1, BigWave2, BigWave3, BigWave4, BigWave5, BigWave6, BigWave7 };
        for (var i = 0; i < big.Length; i++)
            SetWaveHeight(big[i], t, periodTicks, ListenWavePhase[i], min: 10, max: 32);
    }

    /// <summary>按相位算一根声波条的高度(0.5 + 0.5*sin 映射到 [min,max])</summary>
    private static void SetWaveHeight(Border? bar, int tick, double periodTicks, double phaseTicks,
        double min, double max)
    {
        if (bar == null) return;
        var phase = (tick + phaseTicks * periodTicks) / periodTicks * Math.PI * 2;
        var k = 0.5 + 0.5 * Math.Sin(phase);
        bar.Height = min + (max - min) * k;
    }

    // ------------------------------------------------------------ 音乐播放器面板

    private void UpdateListenPlayerInfo()
    {
        if (ListenOverlayTitle != null) ListenOverlayTitle.Text = _videoTitle;
        if (ListenOverlayAuthor != null)
            ListenOverlayAuthor.Text = string.IsNullOrWhiteSpace(_ownerName) ? "" : _ownerName;

        LoadListenCover(_coverUrl);
        UpdateListenVolumeButton();

        if (ListenVolumeSlider != null)
        {
            _listenVolumeUpdating = true;
            try { ListenVolumeSlider.Value = _volumeCache; }
            finally { _listenVolumeUpdating = false; }
        }

        if (ListenSpeedButton != null)
            ListenSpeedButton.Content = FormatRate(EngineRate);

        UpdateListenSubtitleButton();
        UpdateSleepTimerUi();
        UpdateListenPlayButton();
        UpdateListenProgressUi();
        UpdateListenTransportState();
        UpdateListenLyricsNow();
    }

    private void UpdateListenPlayButton()
    {
        if (ListenPlayButton == null) return;
        var playing = EngineIsPlaying;
        // 聆听态支持浅色底(见 PlayerChromeListenSurfaceBrush), 播放键那颗
        // 实心圆用的是 AccentBrush —— 图标必须取 TextOnAccentBrush(由 ThemeService 按强调色亮度
        // 算出来), 不能写死白色; 浅色底/浅强调色下白图标会糊掉。
        var iconBrush = PlayerChromeBrush("TextOnAccentBrush", Brushes.White);
        ListenPlayButton.Content = playing ? CreatePauseIcon(iconBrush) : CreatePlayIcon(iconBrush);
        ListenPlayButton.ToolTip = playing ? "暂停" : "播放";
        if (ListenStatusText != null)
            ListenStatusText.Text = playing ? "正在听 · 仅加载音频" : "已暂停 · 仅加载音频";
    }

    private void UpdateListenProgressUi()
    {
        if (!_isListenMode || ListenProgressSlider == null || _listenSeeking) return;
        TryReadPlayerLength(out var length);
        if (length <= 0)
        {
            ListenTimeText.Text = "00:00";
            ListenTotalText.Text = "00:00";
            return;
        }

        // 跳转在途: 显示目标而不是真实位置。聆听态播的是音轨单流, seek 受理后
        // `EngineTimeMs` 会先回旧值几十毫秒再跳过去 —— 不钉住的话滑杆会"弹回原位再跳过来"。
        // 但必须限时: 音轨单流的 `EngineLengthMs` 有时读回 0, 那时 UpdateProgressUi 的
        // 看门狗整段被跳过(它要求 Length > 0), `_pendingSeekMs` 就永远不会被清 ——
        // 不设上限的话滑杆会永久冻在目标位置。8 秒足够任何一次 seek 落地。
        var pinning = _pendingSeekMs >= 0 && !_ended &&
                      Environment.TickCount64 - _seekIssuedAt < 8000;
        if (pinning)
        {
            _listenProgressUpdating = true;
            try { ListenProgressSlider.Value = _pendingSeekMs * 1000.0 / length; }
            finally { _listenProgressUpdating = false; }
            ListenTimeText.Text = FormatClock(TimeSpan.FromMilliseconds(_pendingSeekMs));
            ListenTotalText.Text = FormatClock(TimeSpan.FromMilliseconds(length));
            return;
        }

        var ms = _ended ? length : Math.Clamp(GetDisplayedTimeMs(length), 0, length);
        if (!_listenSeeking)
        {
            _listenProgressUpdating = true;
            try { ListenProgressSlider.Value = ms * 1000.0 / length; }
            finally { _listenProgressUpdating = false; }
            ListenTimeText.Text = FormatClock(TimeSpan.FromMilliseconds(ms));
        }
        ListenTotalText.Text = FormatClock(TimeSpan.FromMilliseconds(length));
    }

    private void UpdateListenTransportState()
    {
        if (ListenPrevButton != null)
        {
            ListenPrevButton.IsEnabled = CanPlayAdjacent(-1);
            var prev = PeekAdjacentTitle(-1);
            ListenPrevButton.ToolTip = string.IsNullOrWhiteSpace(prev) ? "上一个" : "上一个：" + prev;
        }
        if (ListenNextButton != null)
        {
            ListenNextButton.IsEnabled = CanPlayAdjacent(1);
            var next = PeekAdjacentTitle(1);
            ListenNextButton.ToolTip = string.IsNullOrWhiteSpace(next) ? "下一个" : "下一个：" + next;
        }
    }

    private void UpdateListenLyricsNow()
    {
        if (ListenLyricsText == null) return;

        string text;
        if (_ended)
        {
            text = "已播完";
        }
        else if (!_subtitleOn)
        {
            text = _subtitleTracks.Count > 0
                ? "字幕已关闭，可点「字幕」开启"
                : "暂无字幕";
        }
        else if (_subtitleLoadingCues)
        {
            text = "正在加载字幕…";
        }
        else if (_subtitleCues.Count == 0)
        {
            text = "暂无字幕";
        }
        else
        {
            text = SubtitleParser.VisibleText(_subtitleCues, CurrentPlaybackMs() + _subtitleDelayMs);
            if (string.IsNullOrWhiteSpace(text)) text = "♪";
        }

        if (text == _listenLyricLastText) return;
        _listenLyricLastText = text;
        ListenLyricsText.Text = text;
    }

    private void UpdateListenSubtitleButton()
    {
        if (ListenSubtitleButton != null)
            ListenSubtitleButton.Content = _subtitleOn ? "字幕开" : "字幕";
    }

    private void OnListenPlayPauseClick(object sender, RoutedEventArgs e)
    {
        OnPlayPauseClick(this, new RoutedEventArgs());
        UpdateListenPlayButton();
    }

    private void OnListenBack10Click(object sender, RoutedEventArgs e)
    {
        SeekListenTo(CurrentPlaybackMs() - 10_000);
        UpdateListenProgressUi();
    }

    private void OnListenForward10Click(object sender, RoutedEventArgs e)
    {
        SeekListenTo(CurrentPlaybackMs() + 10_000);
        UpdateListenProgressUi();
    }

    private void OnListenPrevClick(object sender, RoutedEventArgs e) => _ = PlayAdjacentAsync(-1);
    private void OnListenNextClick(object sender, RoutedEventArgs e) => _ = PlayAdjacentAsync(1);

    private void OnListenReturnClick(object sender, RoutedEventArgs e) => _ = ExitListenModeAsync();

    /// <summary>
    /// 聆听态面板的鼠标按下。
    ///
    /// 听视频页取消点击暂停, 只保留双击全屏:
    /// 单击不再当成播放/暂停 —— 面板空白处单击什么也不做(按钮/滑杆各有各的 Click),
    /// 只有双击才切全屏。播放/暂停只认面板中间那颗大圆按钮与空格键。
    /// 必须挂 PreviewMouseLeftButtonDown 而不是 Up:
    /// WPF 只在 MouseDown 时可靠地填 `ClickCount`, 到 Up 时它常常已经回到 1 ——
    /// 挂在 Up 上的双击判断会时灵时不灵。
    /// 只认面板空白处: 落在按钮/滑杆上的双击属于控件自己(见 IsInsideInteractive)。
    /// 为什么挂在面板上而不是视频区: 聆听态下 VideoAreaRoot 的 Down/Up 都让路了
    /// (见 PlayerWindow.Danmaku.cs 里那段说明), 手势必须由面板自己接。
    /// </summary>
    private void OnListenOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || e.Handled || !_isListenMode) return;
        if (e.ClickCount < 2) return;
        if (IsInsideInteractive(e.OriginalSource as DependencyObject)) return;
        e.Handled = true;
        ToggleFullscreen();
    }

    /// <summary>这个元素是不是(或位于)按钮 / 滑杆 / 滚动条里 —— 那些地方的点击各有各的语义。</summary>
    private static bool IsInsideInteractive(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is ButtonBase or Slider or ScrollBar) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void OnListenSubtitleClick(object sender, RoutedEventArgs e)
    {
        ToggleSubtitleByKey();
        UpdateListenSubtitleButton();
        UpdateListenLyricsNow();
    }

    private void OnListenSpeedClick(object sender, RoutedEventArgs e)
    {
        if (ListenSpeedButton == null || _mpv == null) return;
        var current = EngineRate;
        var menu = new ContextMenu { PlacementTarget = ListenSpeedButton };
        foreach (var rate in SpeedPresets)
        {
            var item = new MenuItem
            {
                Header = FormatRate(rate),
                IsCheckable = true,
                IsChecked = Math.Abs(current - rate) < 0.005f
            };
            item.Click += (_, _) => ApplyPlaybackRate(rate, closePopup: false);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void OnListenVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_listenVolumeUpdating || !_isListenMode) return;
        // 两条滑杆的同步统一由 SetVolume → SyncVolumeSliders 负责:
        // 这里再写一遍会变成两处各管一半, 滚轮那条路就漏了(滚轮调音量时滑条不动)。
        SetVolume((int)Math.Round(e.NewValue), showHint: false);
    }

    private void OnListenVolumeClick(object sender, RoutedEventArgs e) => ToggleMute();

    private void UpdateListenVolumeButton()
    {
        if (_volumeCache > 0) _lastNonZeroVolume = _volumeCache;
        if (ListenVolumeButton == null || ListenVolumeIcon == null) return;
        var muted = _volumeCache == 0;
        ListenVolumeIcon.Text = muted ? "\uE74F" : "\uE767";
        ListenVolumeButton.ToolTip = muted ? "取消静音" : "静音";
    }

    private void OnListenProgressMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_closing || _mpv == null || ListenProgressSlider == null) return;
        if (e.ChangedButton != MouseButton.Left || !ListenProgressSlider.IsEnabled) return;

        _listenSeeking = true;
        _listenProgressStartValue = ListenProgressSlider.Value;
        TrackListenProgressFromPointer(e.GetPosition(ListenProgressSlider));
        ListenProgressSlider.CaptureMouse();
        // 必须吃掉这一次按下: 否则 Slider 自己的 Track/RepeatButton 会再处理一遍,
        // 把刚算好的目标值覆盖掉(这正是"单击不跳、长按才跳"的根因)。
        e.Handled = true;
    }

    /// <summary>
    /// 把指针位置换算成听视频进度条的值并立即显示, 松手时再统一 seek。
    /// 聆听态用整轨宽度映射, 已播段也按同一比例绘制。
    /// </summary>
    private void TrackListenProgressFromPointer(Point p)
    {
        if (_closing || ListenProgressSlider == null) return;
        var (offset, usable) = ListenTrackMetrics();
        if (usable <= 0) return;

        var value = ProgressScrub.ValueFromPointer(
            p.X, offset, usable, ListenProgressSlider.Minimum, ListenProgressSlider.Maximum);
        _listenProgressUpdating = true;
        try { ListenProgressSlider.Value = value; }
        finally { _listenProgressUpdating = false; }

        TryReadPlayerLength(out var length);
        if (length > 0 && ListenTimeText != null)
            ListenTimeText.Text = FormatClock(TimeSpan.FromMilliseconds(value / 1000.0 * length));
    }

    private (double offset, double usable) ListenTrackMetrics()
    {
        try
        {
            if (ListenProgressSlider?.Template?.FindName("ListenPlayedBar", ListenProgressSlider) is ProgressBar bar &&
                bar.ActualWidth > 0)
                return (0, bar.ActualWidth);
        }
        catch { /* 模板未应用时退回控件宽度 */ }
        return (0, Math.Max(1, ListenProgressSlider?.ActualWidth ?? 0));
    }

    private void OnListenProgressMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_listenSeeking) TrackListenProgressFromPointer(e.GetPosition(ListenProgressSlider));
    }

    private void OnListenProgressMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_listenSeeking) return;
        _listenSeeking = false;
        // 吃掉这一下, 避免冒泡到面板后触发额外手势。
        e.Handled = true;
        if (ListenProgressSlider.IsMouseCaptured) ListenProgressSlider.ReleaseMouseCapture();

        // 原地单击(值没变)不重复 seek, 避免打断正在播放的解复用器。
        if (!ProgressScrub.ShouldSeek(_listenProgressStartValue, ListenProgressSlider.Value)) return;
        TryReadPlayerLength(out var length);
        if (length <= 0) return;
        var target = (long)(ListenProgressSlider.Value / 1000.0 * length);
        SeekListenTo(target);
    }

    private void OnListenProgressLostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_listenSeeking) return;
        _listenSeeking = false;
        if (!ProgressScrub.ShouldSeek(_listenProgressStartValue, ListenProgressSlider.Value)) return;
        TryReadPlayerLength(out var length);
        if (length <= 0) return;
        var target = (long)(ListenProgressSlider.Value / 1000.0 * length);
        SeekListenTo(target);
    }

    /// <summary>
    /// 聆听态的跳转入口(与 <see cref="SeekTo"/> 分开一层的原因)。
    ///
    /// 为什么与 <see cref="SeekTo"/> 分开: 听视频拖进度条时不能被强制拉回原位。
    /// <see cref="SeekTo"/> 的第一道闸是 `EngineLengthMs <= 0` 就直接返回。聆听态播的是
    /// 纯音轨单流, LibVLC 对它的 Length 在某些线路上会长期返回 0(要等整个容器解析完),
    /// 于是拖完松手什么也没发生, 下一拍心跳又把滑杆写回真实位置 —— 表现就是"拉回去"。
    /// 这里改用 <see cref="TryReadPlayerLength"/> 的兜底值(详情接口给的 _totalMs)做夹取。
    ///
    /// 另外把目标钉住: 起播后到落地前 `EngineTimeMs` 会先回旧值几十毫秒,
    /// 不钉的话滑杆会先弹回去再跳过来(闪一下)。见 UpdateListenProgressUi 的 _pendingSeekMs 分支。
    /// </summary>
    private void SeekListenTo(long targetMs)
    {
        if (_closing || _mpv == null) return;
        TryReadPlayerLength(out var length);
        if (length <= 0) return;

        targetMs = Math.Clamp(targetMs, 0, Math.Max(0, length - 500));

        // 已播完: 那条 input 已经 Ended, 对它发 seek 会被 libvlc 直接丢掉 ——
        // 必须重建 Media(与主进度条"播完后拖动"同一条路, 见 SeekTo 的 _ended 分支)。
        if (_ended)
        {
            _ = RebuildMediaAndSeek(targetMs);
            return;
        }

        try { EngineTimeMs = targetMs; } catch { return; }
        MarkSeekIssued(targetMs);
        // 立即把滑杆/时间写到目标: 不等下一拍心跳, 松手那一下就有反馈
        _listenProgressUpdating = true;
        try { ListenProgressSlider.Value = targetMs * 1000.0 / length; }
        finally { _listenProgressUpdating = false; }
        if (ListenTimeText != null)
            ListenTimeText.Text = FormatClock(TimeSpan.FromMilliseconds(targetMs));
    }

    private void OnListenProgressValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_listenProgressUpdating || !_isListenMode || ListenTimeText == null) return;
        TryReadPlayerLength(out var length);
        if (length <= 0) return;
        var ms = (long)(e.NewValue / 1000.0 * length);
        ListenTimeText.Text = FormatClock(TimeSpan.FromMilliseconds(ms));
    }

    private void TryReadPlayerLength(out long length)
    {
        length = 0;
        try { length = EngineLengthMs; } catch { length = 0; }
        if (length <= 0) length = _totalMs;
    }

    /// <summary>
    /// 「上一个 / 下一个」按钮是否可用。
    ///
    /// 按"真正会播什么"来判可用性: 先看分P / 合集 / 播放全部, 再看连播队列
    /// (<see cref="PeekNextAutoPlay"/>, 与播完后自动连播同一套优先级), 最后才轮到历史。
    /// 不能只看 <see cref="PlayerHistoryStack"/> 的前进/后退: 历史栈的 Next
    /// 只在"用户先退回去过"之后才有内容 —— 正常从头看到尾时它永远是空的,
    /// 于是没有合集时每一集都显示成灰色, 而实际上播放器明明有下一条可播(连播队列里的相关视频)。
    /// </summary>
    private bool CanPlayAdjacent(int direction)
    {
        if (_closing || _isLive) return false;
        if (_hasPages)
        {
            var idx = _pages.FindIndex(p => p.Cid == _currentCid);
            return idx >= 0 && idx + direction >= 0 && idx + direction < _pages.Count;
        }
        if (_season is { } season && _currentSeasonEpisode != null)
        {
            var idx = IndexOfEpisode(season.Episodes, _currentSeasonEpisode);
            return idx >= 0 && idx + direction >= 0 && idx + direction < season.Episodes.Count;
        }
        if (IsPlayOrderSession && _playOrderItems != null)
        {
            var idx = _autoPlayVideoCursor;
            return idx >= 0 && idx + direction >= 0 && idx + direction < _playOrderItems.Count;
        }
        // 「下一个」: 连播队列里还有下一条(相关视频 / 播放全部剩余项)就可用。
        if (direction > 0 && PeekNextAutoPlay(out _)) return true;
        return direction < 0
            ? PlayerHistoryStack.Shared.Previous != null
            : PlayerHistoryStack.Shared.Next != null;
    }

    /// <summary>
    /// 取「下一条」的展示信息(不消费队列) —— 供聆听面板的下一集按钮做 ToolTip。
    /// 没有下一条时返回 null。
    /// </summary>
    private string? PeekAdjacentTitle(int direction)
    {
        if (_closing || _isLive) return null;
        if (_hasPages)
        {
            var idx = _pages.FindIndex(p => p.Cid == _currentCid);
            var t = idx + direction;
            return idx >= 0 && t >= 0 && t < _pages.Count ? _pages[t].DisplayTitle : null;
        }
        if (_season is { } season && _currentSeasonEpisode != null)
        {
            var idx = IndexOfEpisode(season.Episodes, _currentSeasonEpisode);
            var t = idx + direction;
            return idx >= 0 && t >= 0 && t < season.Episodes.Count ? season.Episodes[t].Title : null;
        }
        if (direction > 0 && PeekNextAutoPlay(out var entry) && entry != null) return entry.Title;
        if (direction < 0 && PlayerHistoryStack.Shared.Previous != null)
            return PlayerHistoryStack.Shared.Previous.Title;
        if (direction > 0 && PlayerHistoryStack.Shared.Next != null)
            return PlayerHistoryStack.Shared.Next.Title;
        return null;
    }

    private async Task PlayAdjacentAsync(int direction)
    {
        if (!CanPlayAdjacent(direction)) return;

        if (_hasPages)
        {
            var idx = _pages.FindIndex(p => p.Cid == _currentCid);
            if (idx >= 0) await SwitchToPageAsync(_pages[idx + direction]);
            return;
        }
        if (_season is { } season && _currentSeasonEpisode != null)
        {
            var idx = IndexOfEpisode(season.Episodes, _currentSeasonEpisode);
            if (idx >= 0) await SwitchToSeasonEpisodeAsync(season.Episodes[idx + direction]);
            return;
        }
        if (IsPlayOrderSession && _playOrderItems != null)
        {
            await SwitchToPlayOrderItemAsync(_autoPlayVideoCursor + direction);
            return;
        }
        // 「下一个」回落到连播队列(相关视频): 与播完后自动连播走同一条换片路。
        if (direction > 0 && PeekNextAutoPlay(out var next) && next != null)
        {
            await SwitchToAutoPlayEntryAsync(next);
            return;
        }
        await GoHistoryAsync(back: direction < 0);
    }
}
