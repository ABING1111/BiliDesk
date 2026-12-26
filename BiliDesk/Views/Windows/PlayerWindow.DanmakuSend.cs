using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

/// <summary>
/// 播放器浮层里的发弹幕入口(在线点播与直播共用)。
///
/// 点播与直播的发送语义不同:
///   · 直播走 WS 回推, 成功后不在本地插假消息(会重复, 见 PlayerWindow.LiveDanmaku.cs);
///   · 视频弹幕没有回推通道, 成功后必须由这里本地补一条进时间轴, 并立刻上屏(见 <see cref="PublishOwnDanmaku"/>)。
/// 两条通道的输入整理/错误码文案也各自独立(20 字 vs 100 字), 见 LiveDanmakuSendPolicy / VideoDanmakuSendPolicy。
/// 直播的右侧聊天面板里还有一份常驻输入框, 两处共用同一个发送闸与登录前提;
/// 浮层这份让全屏/铺满窗口(右侧栏收起)时也能发弹幕。
///
/// 点播自己的弹幕也要进 _danmaku 而不是只"闪一下":
/// 回退/重播时会再次经过这个时间点, 那条弹幕应该照常出现并保持高亮,
/// 而不是"只在上屏那一次存在"。
/// </summary>
public partial class PlayerWindow : PlayerSurface
{
    /// <summary>
    /// 本机发送成功、已经补进时间轴的弹幕(按发送顺序)。
    ///
    /// 为什么单独存一份: 弹幕列表会被"重新加载"(_danmakuRaw 替换)和
    /// "改过滤设置重算"(RefilterDanmaku)整体重建, 服务端返回里没有我们刚发的那条,
    /// 不存这一份的话它会凭空消失。重建后由 <see cref="MergeMyDanmaku"/> 并回去。
    /// </summary>
    private readonly List<RawDanmaku> _myDanmaku = new();

    /// <summary>本机发出去的弹幕最多保留多少条(一次会话里发几百条已经远超正常使用)。</summary>
    private const int MyDanmakuHistoryMax = 200;

    /// <summary>合并本地弹幕时, 与服务端条目判重的文本时间窗(秒)。</summary>
    private const double MyDanmakuDedupeSeconds = 1.5;

    /// <summary>
    /// 发送请求在途闸: 防止 Enter 连按 / 发送按钮连点把同一条弹幕发多次。
    /// 属于"这一路片源"的瞬时态: 换片必须复位, 已登记在 PerMediaStateFields 里。
    /// </summary>
    private bool _sendingVideoDanmaku;

    // ------------------------------------------------------------ 面板开关/可用状态

    /// <summary>发弹幕输入面板是否开着。</summary>
    private bool IsDanmakuSendPanelOpen
        => DanmakuSendPanel is { Visibility: Visibility.Visible };

    /// <summary>控制栏的"发弹幕"图标: 点一下展开输入面板, 再点一下收起。</summary>
    private void OnDanmakuSendClick(object sender, RoutedEventArgs e)
    {
        if (IsDanmakuSendPanelOpen) CloseDanmakuSendPanel();
        else OpenDanmakuSendPanel();
    }

    /// <summary>
    /// 打开输入面板。
    /// 面板就在视频浮层里(不是 Popup): 输入法和光标在同一个 HwndSource, 组字窗口
    /// 才能跟着输入框走(Popup HWND 里 IME 会把拼音显示到屏幕左上角)。
    /// </summary>
    private void OpenDanmakuSendPanel()
    {
        if (_closing || DanmakuSendPanel == null) return;
        ShowControls();   // 入口/面板都在控制栏附近, 保证这回别被自动收起
        DanmakuSendPanel.Visibility = Visibility.Visible;
        UpdateDanmakuSendComposer();
        // 先把原生焦点交给视频浮层(HwndSource), 再把 WPF 焦点放进输入框 ——
        // 输入法的组字/候选窗口跟着"当前焦点 HWND"的光标走, 这一步不能省。
        try { _overlayKeyboardWindow?.Focus(); } catch { /* 浮层未就绪 */ }
        DanmakuDraft?.Focus();
    }

    /// <summary>收起输入面板。焦点还留在输入框里时要交还给浮层窗口, 否则快捷键会停在已折叠元素上。</summary>
    private void CloseDanmakuSendPanel()
    {
        if (DanmakuSendPanel == null || DanmakuSendPanel.Visibility != Visibility.Visible) return;
        DanmakuSendPanel.Visibility = Visibility.Collapsed;
        if (DanmakuDraft != null && DanmakuDraft.IsKeyboardFocused)
        {
            try { _overlayKeyboardWindow?.Focus(); }
            catch { /* 浮层未就绪/正在拆解 */ }
        }
    }

    /// <summary>
    /// 发送区(入口图标 / 输入框 / 发送按钮)的可用状态。
    ///
    /// 在线点播与直播都可用: 点播要求有 cid+bvid(本地缓存没有可发送的弹幕池),
    /// 直播要求有房间号。本地文件始终隐藏。
    /// 未登录时禁用输入, 比让用户敲完再点发送报错要好(与直播发送区同一套前提)。
    /// </summary>
    private void UpdateDanmakuSendComposer()
    {
        if (_closing || BtnSendDanmaku == null || DanmakuDraft == null) return;

        var usable = CanUseDanmakuSendPanel;
        BtnSendDanmaku.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;
        if (!usable)
        {
            // 换到本地文件等不可发送的片源时, 面板留在屏幕上就成了"对着不可发送的片源打字"。
            CloseDanmakuSendPanel();
            return;
        }

        // 上限跟着片源类型走: 直播 20 字, 点播 100 字。
        // 换片源时文本虽已清空, 仍在这里同步校正, 避免旧上限残留在新片源上。
        var maxLength = DanmakuDraftMaxLength;
        if (DanmakuDraft.MaxLength != maxLength) DanmakuDraft.MaxLength = maxLength;

        var canSend = Svc.Session.HasLogin;
        DanmakuDraft.IsEnabled = canSend;
        DanmakuDraft.ToolTip = canSend ? null : "登录后才能发送弹幕";

        if (DanmakuDraftPlaceholder != null)
        {
            DanmakuDraftPlaceholder.Text = canSend ? "发个弹幕吧…" : "登录后才能发送弹幕";
            DanmakuDraftPlaceholder.Visibility = DanmakuDraft.Text.Length == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        UpdateSendDanmakuButton();
    }

    /// <summary>当前浮层发弹幕入口是否可用(在线点播 / 直播)。</summary>
    private bool CanUseDanmakuSendPanel
        => _isLive
            ? _liveRoomId > 0
            : !_isLocalPlayback && _currentCid > 0 && !string.IsNullOrEmpty(_currentBvid);

    /// <summary>浮层输入框的字数上限: 直播 20, 点播 100。</summary>
    private int DanmakuDraftMaxLength
        => _isLive ? LiveDanmakuSendPolicy.MaxTextLength : VideoDanmakuSendPolicy.MaxTextLength;

    /// <summary>发送按钮: 有内容、输入框可用、且没有请求在途时才可点。</summary>
    private void UpdateSendDanmakuButton()
    {
        if (BtnDanmakuPost == null || DanmakuDraft == null) return;

        var sending = _isLive ? _sendingLiveDanmaku : _sendingVideoDanmaku;
        BtnDanmakuPost.IsEnabled = DanmakuDraft.IsEnabled
                                   && !sending
                                   && !string.IsNullOrWhiteSpace(DanmakuDraft.Text);

        if (DanmakuDraftCount != null)
            DanmakuDraftCount.Text = $"{DanmakuDraft.Text.Length}/{DanmakuDraftMaxLength}";
    }

    /// <summary>
    /// 输入框的鼠标按下。
    ///
    /// 不能交给 TextBoxBase 的默认处理: 它在按下时会 <c>CaptureMouse()</c> 做文本选择。
    /// 播放器的视频浮层是 LibVLC 体系里的子 HWND, 点击输入框后配对的 MouseUp
    /// 不一定送得回来 —— 捕获永久卡在 TextBox 上, 整个软件点哪里都没反应(视频还在播),
    /// 最小化再恢复才正常。
    /// 这里直接吃掉按下, 手动聚焦并按点击位置放光标; 代价是拖选/双击选词不可用,
    /// 对一条最多 100 字的弹幕输入来说可以接受。
    /// </summary>
    private void OnDanmakuDraftPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || DanmakuDraft == null) return;
        if (e.ChangedButton != MouseButton.Left) return;

        e.Handled = true;
        DanmakuDraft.Focus();

        // 点击位置 → 光标位置。不能直接拿 snapToText:true 的返回值:
        // 点到最后一个字右侧空白时它只返回最后一个字符的索引, 光标会停在最后一个字前面;
        // 点在某个字的右半格也应该落到该字后面(见 TextBoxCaretPolicy 的说明)。
        var textLength = DanmakuDraft.Text.Length;
        if (textLength == 0)
        {
            DanmakuDraft.CaretIndex = 0;
            return;
        }

        var point = e.GetPosition(DanmakuDraft);
        var hitIndex = DanmakuDraft.GetCharacterIndexFromPoint(point, snapToText: false);
        if (hitIndex >= 0 && hitIndex < textLength)
        {
            var leading = DanmakuDraft.GetRectFromCharacterIndex(hitIndex).X;
            var trailing = DanmakuDraft.GetRectFromCharacterIndex(hitIndex, trailingEdge: true).X;
            DanmakuDraft.CaretIndex = TextBoxCaretPolicy.ResolveClickIndex(
                hitIndex, point.X, leading, trailing, leading, textLength);
            return;
        }

        var lastLeading = DanmakuDraft.GetRectFromCharacterIndex(textLength - 1).X;
        DanmakuDraft.CaretIndex = TextBoxCaretPolicy.ResolveClickIndex(
            -1, point.X, 0, 0, lastLeading, textLength);
    }

    private void OnDanmakuDraftChanged(object sender, TextChangedEventArgs e)
    {
        // TextBox 没有 Placeholder: 有内容时把叠在上面的提示藏掉。
        if (DanmakuDraftPlaceholder != null)
            DanmakuDraftPlaceholder.Visibility = DanmakuDraft.Text.Length == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

        UpdateSendDanmakuButton();
    }

    /// <summary>
    /// Enter 发送 / Esc 收起弹层。
    /// 用 Preview 阶段拦: 视频弹幕是单行, 不需要 Shift+Enter 换行;
    /// 把 Enter 直接吃掉可以避免 TextBox 自己插入换行/发出提示音。
    /// </summary>
    private void OnDanmakuDraftPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseDanmakuSendPanel();
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = SendDanmakuFromPanelAsync();
    }

    /// <summary>
    /// 「发送」按钮。
    /// 入口是 Border 的 PreviewMouseLeftButtonDown, 不是 Button.Click ——
    /// ButtonBase 按下时会抢鼠标捕获, 在播放器这套视频浮层输入链里 Click 永远不触发,
    /// 捕获还可能卡住整个窗口。Border 不捕获鼠标, 发送也只需要"按下"这一个动作。
    /// </summary>
    private void OnSendDanmakuPostPressed(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _ = SendDanmakuFromPanelAsync();
    }

    /// <summary>浮层输入面板的发送入口: 按当前片源类型分流到直播 / 点播发送。</summary>
    private Task SendDanmakuFromPanelAsync()
        => _isLive ? SendLiveDanmakuAsync(fromOverlayPanel: true) : SendVideoDanmakuAsync();

    /// <summary>
    /// 这次按下是否落在发弹幕输入面板里 —— 给"点空白收起面板"做判据。
    /// 面板就在视频浮层的可视树里(不跨 Popup HwndSource), 祖先链判据是可靠的。
    /// </summary>
    private bool IsInsideDanmakuSendPanel(DependencyObject? source)
    {
        if (source == null || DanmakuSendPanel == null) return false;
        return VisualTreeUtil.FindAncestor<DependencyObject>(source,
            d => ReferenceEquals(d, DanmakuSendPanel)) != null;
    }

    // ------------------------------------------------------------ 发送

    /// <summary>
    /// 发送一条视频弹幕。
    ///
    /// 成功后: 清空输入 → 本地补一条进时间轴并立即上屏(见 <see cref="PublishOwnDanmaku"/>)。
    /// 服务端不会回推视频弹幕, 不补的话会以为没发出去。
    /// 失败不清空输入: 网络抖一下就把刚写的字抹掉体验很差。
    /// 请求返回时视频可能已经换了: 用 bvid + cid 做代次校验, 避免旧请求的
    /// Toast/弹幕落到新视频里。
    /// </summary>
    private async Task SendVideoDanmakuAsync()
    {
        if (_closing || _sendingVideoDanmaku) return;
        if (_isLive || _isLocalPlayback || _currentCid <= 0) return;
        if (!Svc.Session.HasLogin) { Svc.Toast.Show("请先登录后再发送弹幕"); return; }

        var text = VideoDanmakuSendPolicy.NormalizeText(DanmakuDraft?.Text);
        if (text.Length == 0) return;

        var bvid = _currentBvid;
        var cid = _currentCid;
        // 进度取**点击发送这一刻**的媒体时间: 服务端按这个毫秒值决定它出现在哪儿。
        var progressMs = VideoDanmakuSendPolicy.ClampProgress(Math.Max(0, EngineTimeMs), _totalMs);
        var seconds = progressMs / 1000.0;

        _sendingVideoDanmaku = true;
        UpdateSendDanmakuButton();
        try
        {
            var (ok, err) = await Svc.Api.SendVideoDanmakuAsync(bvid, cid, text, progressMs);
            if (_closing) return;
            if (!string.Equals(bvid, _currentBvid, StringComparison.Ordinal) || cid != _currentCid) return;

            if (!ok)
            {
                Svc.Toast.Show(err ?? "弹幕发送失败");
                return;
            }

            DanmakuDraft?.Clear();
            // 发完就收起面板: 自己的弹幕已经在画面上高亮滚过, 不需要留着面板。
            CloseDanmakuSendPanel();
            PublishOwnDanmaku(text, seconds);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            if (!_closing) Svc.Toast.Show("弹幕发送失败");
        }
        finally
        {
            // 只有还停在同一路视频时才复位; 换片路径已经把它清成 false 了。
            if (!_closing && !_isLive && cid == _currentCid)
            {
                _sendingVideoDanmaku = false;
                UpdateSendDanmakuButton();
            }
        }
    }

    /// <summary>
    /// 把刚发送成功的弹幕补进时间轴, 并立即上屏一份(带"我"高亮)。
    ///
    /// 插入点取 <c>min(按时间的位置, 当前游标)</c>:
    ///   · 正常播放时游标后面可能还压着一两条"已到点、下一拍才发"的弹幕; 插在游标处并
    ///     把游标 +1, 这些待发项不会被我这条挤掉;
    ///   · 跳转后游标尚未收敛时(按时间的位置在游标之前), 按时间插入才是有序的。
    /// 两种情况下游标都 +1, 因为本条已经立即上屏过, 不能再被下一拍派发一次。
    /// </summary>
    private void PublishOwnDanmaku(string text, double seconds)
    {
        var item = new RawDanmaku(seconds, text, 1, 0xFFFFFF, isMine: true);
        _myDanmaku.Add(item);
        if (_myDanmaku.Count > MyDanmakuHistoryMax) _myDanmaku.RemoveAt(0);

        var at = Math.Min(LowerBound(_danmaku, seconds), _indexInLib);
        _danmaku.Insert(at, item);

        // 立即上屏: 不等下一次 Dispatch —— 网络往返后播放位置早已越过 seconds,
        // 再派发会看起来"晚了一拍"。弹幕开关关闭时不显示(但仍留在时间轴上)。
        if (_danmakuOn) AddDanmaku(text, 1, seconds, 0xFFFFFF, mine: true);

        _indexInLib = Math.Min(_indexInLib + 1, _danmaku.Count);
    }

    /// <summary>
    /// 把本机发送的弹幕并回重建后的 <see cref="_danmaku"/>(按时间有序插入)。
    /// 与服务端条目判重: 重新加载后服务端可能已经包含我们发的这条,
    /// 只比较非本机条目 + 文本相近时间, 避免同一句话出现两次。
    /// 命中判重时用本地这条替换服务端那条: 服务端条目没有 IsMine,
    /// 留着它等于"重新加载后自己的弹幕不再高亮" —— 替换后外观与发送时一致。
    /// </summary>
    private void MergeMyDanmaku()
    {
        if (_myDanmaku.Count == 0) return;

        foreach (var mine in _myDanmaku)
        {
            var insertAt = LowerBound(_danmaku, mine.Time);
            // 从 mine.Time 往前留一个窗口再开始扫: 服务端存的 progress 可能与发送值
            // 有一两毫秒到几百毫秒的取整差, 只从发送时刻往后找会漏判。
            var scanFrom = LowerBound(_danmaku, Math.Max(0, mine.Time - MyDanmakuDedupeSeconds));
            var duplicateAt = -1;
            for (var i = scanFrom; i < _danmaku.Count && _danmaku[i].Time <= mine.Time + MyDanmakuDedupeSeconds; i++)
            {
                if (_danmaku[i].IsMine) continue;
                if (string.Equals(_danmaku[i].Text, mine.Text, StringComparison.Ordinal))
                {
                    duplicateAt = i;
                    break;
                }
            }

            if (duplicateAt >= 0) _danmaku[duplicateAt] = mine;
            else _danmaku.Insert(insertAt, mine);
        }
    }
}
