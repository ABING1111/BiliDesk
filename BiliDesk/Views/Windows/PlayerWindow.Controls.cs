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
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 进度条拖动(2026-11-20 重做)

    /// <summary>
    /// 进度条左键按下: **按住轨道任意位置**即进入拖动。
    ///
    /// ★ 为什么要自己接管, 而不是继续用 WPF 的 <c>IsMoveToPointEnabled</c>:
    ///   那个属性只解决"点一下轨道直接跳过去", 按住后**拖不动** —— 指针离开滑块那 11px
    ///   范围就不再产生 DragDelta, 想微调只能反复点。用户要的是"按住哪都能拖着走"
    ///   (与网页播放器一致)。WPF 的 Track 只把拖动交给 Thumb, 没有"整轨拖动"模式,
    ///   所以按下/移动/松开这条链由这里全权负责。
    ///
    /// ★ 由此带来的三个约定(改这里时别丢):
    ///   ① <b>拖动期间不发 seek</b>: 只把指针位置换算成 Value + 气泡。拖动中反复 seek
    ///      会打断正在飞的解复用器, 表现是"越拖越卡、最后无限缓冲"。
    ///   ② <b>松手才发一次 seek</b>(见 <see cref="FinishProgressScrub"/>)。
    ///   ③ <b>捕获鼠标</b>: 指针拖出轨道(甚至拖到控制栏外)时事件仍回到这里,
    ///      否则拖到边缘就"断了", 松手也收不到 Up —— 进度条会卡在 _isSeeking 上永不恢复。
    /// </summary>
    private void OnProgressSliderPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || ProgressSlider == null || _mp == null) return;
        // 直播没有总时长(进度条已被 IsEnabled=false 置灰, 这里再兜一道)
        if (!ProgressSlider.IsEnabled) return;
        // 只认左键; 右键在视频区有"铺满窗口"的语义, 不能在这里被吃掉
        if (e.ChangedButton != MouseButton.Left) return;

        _isSeeking = true;
        // 起点值用于松手时判"有没有真的动过": 原地按一下松手不该发 seek
        _progressDragStartValue = ProgressSlider.Value;
        // 按下即算"进入拖动": 指针可能一动不动就松手(等于一次点击跳转),
        // 那种情况也要在松手时跳过去 —— 所以这里就置上, 不再等鼠标移动。
        _progressDragMoved = true;

        // 立刻把滑块移到指针处并亮气泡: 按下的那一刻就该看到"要跳到哪",
        // 而不是等第一次 MouseMove —— 原地按住不动时用户会以为没反应。
        // ★ 长度未知时也照样让滑块跟手(否则按下毫无反馈), 只是松手时不会发 seek ——
        //   判据在 FinishProgressScrub 里(那里才需要 _mp.Length 做换算)。
        TrackProgressFromPointer(e.GetPosition(ProgressSlider));

        ProgressSlider.CaptureMouse();
        // 吃掉这一下: 不让 Slider 自己的 Track/RepeatButton 再处理(那会按 DecreaseLarge/
        // IncreaseLarge 翻页, 与我们的"跟手拖动"打架)。Slider 的 Thumb 拖动也一并被挡掉。
        e.Handled = true;
    }

    /// <summary>进度条左键松开: 结束拖动并**只发一次** seek。</summary>
    private void OnProgressSliderPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (!_isSeeking) return;
        e.Handled = true;
        FinishProgressScrub();
    }

    /// <summary>
    /// 鼠标捕获丢失(拖出窗口后松开、Alt+Tab、弹窗抢焦点…): 同样要收尾。
    ///
    /// ★ 没有这条的话, 上面那条 Up 收不到时 _isSeeking 会一直为真 —— 进度条不再回写、
    ///   控制栏不再自动隐藏, 整个播放器像"卡住了"。这是必须的兜底。
    /// </summary>
    private void OnProgressSliderLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isSeeking) return;
        FinishProgressScrub();
    }

    /// <summary>
    /// 结束一次拖动: 收气泡、放捕获, 值真的变了才发 seek。
    ///
    /// ★ 必须先把 <c>_isSeeking</c> 放掉再发 seek: SeekTo → MarkSeekIssued 会按
    ///   "不在拖动中"的路径钉滑块与时间文字(见 Playback.cs 里的判断), 顺序反了那次钉值会被吞掉。
    /// ★ 与旧实现(Thumb.DragCompleted)的差别: 旧版要区分"点轨道"(WPF 先改 Value 再算拖动)
    ///   与"真拖动", 靠 DragDelta 是否来过判定; 现在两者是同一条路, 按下就已经把滑块移到指针处,
    ///   所以只需比较"松手时的值 vs 按下时的值"。
    /// </summary>
    private void FinishProgressScrub()
    {
        var value = ProgressSlider?.Value ?? 0;

        _isSeeking = false;
        _progressDragMoved = false;
        // 气泡立刻收: 松手后画面会跳到新位置, 气泡留着是多余的。
        // (若鼠标还压在轨道上, 下一条 MouseMove 会以"悬停"身份把气泡重新亮起 —— 那是对的。)
        HideProgressDragHint();
        if (ProgressSlider != null && ProgressSlider.IsMouseCaptured)
            ProgressSlider.ReleaseMouseCapture();

        // 原地按一下松手(值没变)不 seek: 已经在目标附近时 SeekTo 内部也会挡,
        // 但这里先挡掉更省一次换算, 也让"点滑块不拖动"完全无副作用。
        if (!Helpers.ProgressScrub.ShouldSeek(_progressDragStartValue, value)) return;
        if (_mp == null || _mp.Length <= 0) return;

        var targetMs = (long)Math.Round(value / 1000.0 * _mp.Length);
        // ★ 走统一入口: 由它按片源类型决定"一步到位 / 看门狗重建"。
        SeekTo(targetMs);
        // 拖动结束后**不要**立刻 SyncProgressNow: 此刻 _mp.Time 通常还只是 seek 的
        // 受理回执(目标值), 写入记录会得到一条"从没真正播放过"的进度(issue #93)。
        // 等看门狗确认落地后, 下一次 TimeChanged/心跳会自然把真实位置落库。
    }

    /// <summary>
    /// 滑块轨道的可用区间: (起点偏移, 可用宽度)。
    ///
    /// 为什么不能直接用 Slider 的宽度: Slider 的 Value 0..Max 对应的是**滑块中心**的行程 ——
    /// 滑块本身有宽度(这里是个 11px 的圆点), 于是中心在 x = 半宽 .. 宽-半宽 之间移动。
    /// 直接按控件宽度做比例, 两端各会偏掉半个滑块(约 3.5px), 长视频里看不出来,
    /// 但短视频(几十秒铺满整条)上就明显了。取模板里的 PART_Track 拿真实尺寸最准。
    ///
    /// ★ 进度条拖动 / 时刻气泡 / 松手时的 seek / 章节刻度全部走这一套公式,
    ///   任何一处单独按控件宽度算都会让"气泡说到 12:34、实际跳到 12:31"。
    /// </summary>
    private (double offset, double usable) TrackMetrics()
    {
        try
        {
            if (ProgressSlider?.Template?.FindName("PART_Track", ProgressSlider) is Track track &&
                track.ActualWidth > 0)
            {
                var thumb = track.Thumb?.ActualWidth ?? 0;
                return (thumb / 2, Math.Max(1, track.ActualWidth - thumb));
            }
        }
        catch
        {
            // 模板还没应用(或以后换了模板) -> 走下面的兜底
        }
        return (0, Math.Max(1, ProgressSlider?.ActualWidth ?? 0));
    }

    /// <summary>
    /// 把"指针在进度条内的横坐标"换算成量程值(0~1000), 同步滑块并更新气泡。
    ///
    /// ★ 换算用 <see cref="TrackMetrics"/> 的真实行程(滑块中心从 halfThumb 走到 width-halfThumb),
    ///   与时刻气泡、以及松手时的 seek 全部同一套公式 ——
    ///   否则"气泡说到 12:34、实际跳到 12:31"这种偏差在长视频里非常刺眼。
    /// ★ 指针拖出轨道时夹到两端: 拖过头就是"跳到片头/片尾", 而不是失控。
    /// </summary>
    private void TrackProgressFromPointer(Point p)
    {
        if (_closing || ProgressSlider == null) return;
        var (offset, usable) = TrackMetrics();
        if (usable <= 0) return;

        var value = Helpers.ProgressScrub.ValueFromPointer(
            p.X, offset, usable, ProgressSlider.Minimum, ProgressSlider.Maximum);

        // ★ 必须走 _updatingSlider 闸门: 直接赋 Value 会触发 OnProgressValueChanged,
        //   那条路在"非拖动"时会把值当跳转发 seek(拖动期间由 _isSeeking 挡住, 但放闸后
        //   的最后一帧可能漏出去)。这里明确表示"这是拖动写进去的, 别当跳转"。
        _updatingSlider = true;
        try { ProgressSlider.Value = value; }
        finally { _updatingSlider = false; }

        // 拖动中的气泡由这里驱动, 不用等 ValueChanged(它的时序比指针落后一拍)
        UpdateProgressDragHint(value);
    }

    /// <summary>
    /// 更新"进度条上方的时间气泡"。
    ///
    /// ★ 目的: 拖动时画面还停在原地, 用户只能从轨道上大致猜位置; 给一个精确的目标时间,
    ///   才知道自己正要跳到哪(长视频里尤其重要 —— 1 小时 23 分的视频, 轨道上 1% 就是 50 秒)。
    ///   2026-11-07 扩展: **鼠标悬停**在轨道上也显示 —— 还没按下去就能看到"这个点是几分钟"。
    /// ★ 两路输入共用本方法: 拖动(显示将要跳到的时间)与悬停(显示鼠标指的位置)。
    ///   本质都是"轨道上这个点是什么时间", 没必要两套浮层。
    /// ★ 拖动期间**不发 seek**: 发 seek 会打断正在飞的解复用器(表现: 无限缓冲),
    ///   真正的跳转等松手(见 FinishProgressScrub)。悬停本来就不改 Value, 天然不涉及。
    /// </summary>
    /// <param name="sliderValue">进度条量程上的值(0~1000): 拖动时 = 当前 Value, 悬停时 = 鼠标位置反推值</param>
    private void UpdateProgressDragHint(double sliderValue)
    {
        if (_closing || ProgressHint == null || ProgressHintLayer == null) return;
        if (_mp == null || _mp.Length <= 0) return;   // 直播/本地文件没有总时长, 没什么可提示

        // 记住这一次的目标值: 快照异步到达时用它补画(见 PlayerWindow.Thumbnail.cs 的
        // RefreshThumbnailIfVisible), 这样即使用户把指针停住不动, 图也能自己出来。
        _thumbPreview.LastHintValue = sliderValue;

        // 目标时间与真正 seek 的换算**必须一致** —— 否则气泡显示的时间和实际落点对不上,
        // 用户会以为跳错了。公式见 SeekTo / FinishProgressScrub。
        var targetMs = (long)Math.Round(sliderValue / 1000.0 * _mp.Length);
        targetMs = Math.Clamp(targetMs, 0, _mp.Length);

        // 时间读数有两个宿主(2026-12-04): 带图形态压在画面底部居中, 回退形态在图框下方。
        // ★ 两个都写: 由 SetThumbFrameVisible 决定此刻哪个可见, 这里不该关心。
        var clock = FormatClock(TimeSpan.FromMilliseconds(targetMs));
        ProgressHintText.Text = clock;
        if (ProgressHintTimeOverlay != null) ProgressHintTimeOverlay.Text = clock;
        // 章节名(2026-11-21): 气泡第二行, 指针落在某一章里才显示。
        // ★ 用同一个 targetMs 查: 气泡说的章与实际会跳到的地方永远一致(与时间行的理由相同)。
        // ★ 2026-12-04: 底板改透明后, 章名外面套了一层深色胶囊(ProgressHintChapterChip),
        //   所以要切的是**胶囊**的可见性 —— 只切里面的 TextBlock 会留下一个空胶囊。
        if (ProgressHintChapter != null)
        {
            var chapter = ChapterAt(targetMs);
            ProgressHintChapter.Text = chapter;
            var chip = ProgressHintChapterChip ?? (ProgressHintChapter.Parent as FrameworkElement);
            if (chip != null)
                chip.Visibility = chapter.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // 画面预览(2026-11-29): 按同一个 targetMs 取该时刻的雪碧图帧。
        // ★ 必须在 Measure 之前调用: 有预览时气泡会多出 192×108 的图框, 先定好尺寸,
        //   下面的 Measure/定位才会把气泡摆在正确的高度与位置(否则图一上屏就压到轨道上)。
        UpdateProgressThumbnail(targetMs);

        // ★★★ 2026-11-29 修「鼠标移上去, 气泡/预览图先闪到右下角再归位」:
        //   根因是 **Collapsed 的 FrameworkElement 调 Measure() 得到的是 0×0**
        //   (WPF 对不可见元素不做测量)。原顺序是先 Measure 再 Visibility=Visible,
        //   于是第一帧拿 w=0/h=0 去算位置 → x=centerX、y=-6, 气泡从指针的右下角冒出来;
        //   直到下一次 MouseMove(元素已可见、Measure 正常)才用真实尺寸纠正, 肉眼就是"闪一下再归位"。
        //   修法: 先让它**可见但透明**(opacity=0), 此时 Measure 拿到真实尺寸并算准位置,
        //   落位后再点亮 opacity —— 定位在同一帧内完成, 中间态看不到。
        //   老的「时长气泡」一直是同一处代码, 所以这个 bug 之前也有。
        var wasHidden = ProgressHint.Visibility != Visibility.Visible;
        if (wasHidden)
        {
            ProgressHint.Opacity = 0;
            ProgressHint.Visibility = Visibility.Visible;
        }

        // 量一次气泡的尺寸才能把它摆准(居中于滑块、且不超出轨道两端)。
        ProgressHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = ProgressHint.DesiredSize.Width;
        var h = ProgressHint.DesiredSize.Height;

        // ★ 水平位置**用滑块的真实行程**而不是直接按控件宽度反推: Thumb 在模板里是个 11px 的圆点,
        //   Value 0 对应的中心在 x=半宽 处(见 TrackMetrics)。按控件宽度反推会让气泡与滑块差半个圆点。
        var (offset, usable) = TrackMetrics();
        var ratio = Math.Clamp(sliderValue / 1000.0, 0, 1);
        var centerX = offset + usable * ratio;

        // 夹在轨道范围内: 拖到最左/最右时气泡不能飘出视频区。
        var layerWidth = ProgressHintLayer.ActualWidth;
        var x = centerX - w / 2;
        if (layerWidth > 0) x = Math.Clamp(x, 0, Math.Max(0, layerWidth - w));
        x = Math.Max(0, x);

        // 垂直方向: 浮在轨道**上方**。Canvas.Top 取负值即可浮出这个 Canvas(它只有轨道那么高)。
        var y = -h - 6;
        if (ProgressHintLayer.ActualHeight > 0)
            y = Math.Min(y, ProgressHintLayer.ActualHeight - h);

        Canvas.SetLeft(ProgressHint, x);
        Canvas.SetTop(ProgressHint, y);

        // 不做淡入: 拖动时气泡每帧都在动, 动画只会让位置与透明度不同步, 反而晃眼。
        // 上一帧若因 wasHidden 被压成 0, 这里同一帧恢复, 不会看到闪烁。
        ProgressHint.Opacity = 1;
    }

    /// <summary>隐藏"进度条时间气泡"(松手 / 鼠标离开 / 换片 / 关闭时调用)。</summary>
    private void HideProgressDragHint()
    {
        if (_closing || ProgressHint == null) return;
        // ★ 拖动中不能收: 悬停(MouseLeave)与拖动(松手)之外, 还有"拖动期间鼠标
        //   恰好滑出了轨道边界"这条交叉路径 —— 拖动未结束气泡必须留着。
        if (_isSeeking) return;
        ProgressHint.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 时长刚变为有效(视频加载完成)时, 若指针正压在进度条上, 立刻按**真实时长**重画气泡+缩略图。
    ///
    /// ★ 治的病:"刚点开视频、还在缓冲时就把光标移到进度条" —— 那时 <c>_mp.Length</c> 还是 0,
    ///   <see cref="UpdateProgressDragHint"/> 会早退, 悬停等于没发生; 视频加载完成后如果用户不再动鼠标,
    ///   气泡要么不出现、要么停在旧时长上, 缩略图也没有机会补画 —— 表现为"时间气泡有了、缩略图没有"。
    ///   在 <see cref="OnLengthChanged"/> 里补这一下: 加载完成那一刻主动按指针位置重算, 图也就跟着出来。
    /// </summary>
    private void RefreshProgressHintAtPointerIfHovering()
    {
        if (_closing || ProgressSlider == null) return;
        if (!ProgressSlider.IsMouseOver) return;
        var (offset, usable) = TrackMetrics();
        if (usable <= 0) return;
        var p = System.Windows.Input.Mouse.GetPosition(ProgressSlider);
        var ratio = Math.Clamp((p.X - offset) / usable, 0, 1);
        UpdateProgressDragHint(ratio * 1000);
    }

    // ------------------------------------------------------------ 进度条悬停提示(2026-11-07)

    /// <summary>
    /// 进度条上的鼠标移动: 拖动中跟手更新, 否则按"悬停"显示指针位置对应的时间。
    ///
    /// ★ 事件挂在 Slider 上而不是轨道 Grid 上: Slider 的命中区比那条 3px 的白轨道大得多
    ///   (模板里 Height=14 的透明 Grid), 挂 Slider 才能覆盖"压在轨道附近"的全部区域。
    /// ★ 拖动中**也走这里**(2026-11-20 起): 指针被捕获在 Slider 上, 拖出轨道后事件仍会来,
    ///   由 <see cref="TrackProgressFromPointer"/> 换算目标值 —— 这正是"按住任意位置拖"的核心。
    ///   旧版这里 `if (_isSeeking) return`, 因为那时拖动由 Thumb 自己管、鼠标位置不等于目标值;
    ///   现在拖动本身就是"指针位置 = 目标位置", 这条早退反而会让拖出轨道后画面跟不上。
    /// </summary>
    private void OnProgressSliderMouseMove(object sender, MouseEventArgs e)
    {
        if (_closing || ProgressSlider == null) return;

        // 拖动中: 指针位置就是目标位置, 跟手更新(不 seek)
        if (_isSeeking)
        {
            TrackProgressFromPointer(e.GetPosition(ProgressSlider));
            return;
        }

        if (ProgressHint == null) return;
        // 悬停: 只显示指针位置对应的时间, 不改 Value(方向键等程序化改动不走这里)
        var p = e.GetPosition(ProgressSlider);
        var (offset, usable) = TrackMetrics();
        if (usable <= 0) return;
        var ratio = Math.Clamp((p.X - offset) / usable, 0, 1);
        UpdateProgressDragHint(ratio * 1000);
    }

    /// <summary>鼠标离开进度条: 收气泡(拖动中除外 —— 那时气泡归拖动管)。</summary>
    private void OnProgressSliderMouseLeave(object sender, MouseEventArgs e)
    {
        // ★ 拖动中不收: 见 HideProgressDragHint 里的说明(拖动期间气泡只归拖动路径管)。
        if (!_isSeeking) HideProgressDragHint();
    }

    // ------------------------------------------------------------ 音量条"靠近才展开"(2026-11-14)

    /// <summary>
    /// 音量滑杆展开后的宿主宽度 = 滑杆 74 + 左侧 7px 间隙 + 右侧 2px 余量。
    /// ★ 必须与 XAML 里 Slider 的 Width=74 / Margin="7,0,0,0" 对齐:
    ///   宿主比内容窄会裁掉滑块右端, 宽了则收起/展开之间多一截空白。
    /// ★ 那 2px 余量是给**按压动画**的(2026-11-20): 白点按住时放大到 1.2 倍(11 → 13.2),
    ///   在音量满格时圆心贴着右端, 放大后右缘会超出滑杆 1.1px。宿主带 ClipToBounds,
    ///   不预留就会被切平一条边 —— 而那正好是用户按住滑块的时候, 最容易被看见。
    /// </summary>
    private const double VolumeExpandedWidth = 83;

    private void OnVolumeAreaMouseEnter(object sender, MouseEventArgs e)
    {
        if (_closing || VolumeSliderHost == null || VolumeSlider == null) return;
        // 窄窗(OnVideoAreaSizeChanged)已经把滑杆收起来了: 这时再展开只会撑出一块空白
        if (VolumeSlider.Visibility != Visibility.Visible) return;
        AnimateVolumeHost(VolumeExpandedWidth);
    }

    private void OnVolumeAreaMouseLeave(object sender, MouseEventArgs e)
    {
        if (_closing || VolumeSliderHost == null) return;
        // 指针已经离开整块音量热区: 没在拖动就把百分比卡片收掉。
        // 拖动中则留着 —— 捕获还在滑条上, 松手时 OnVolumeDragCompleted 会按指针位置
        // 决定收起滑杆并隐藏卡片; 拖出界时卡片也仍然是"当前音量"的正确反馈。
        if (VolumeSlider == null || !VolumeSlider.IsMouseCaptureWithin) HideVolumePctHint();
        // ★ 拖动中不收起: 鼠标拖到轨道边缘稍微出界一下, 滑杆就缩回去的话,
        //   手指还在按着却已经没有可拖的东西了(捕获还在 Slider 上, 但视觉上整个消失)。
        if (VolumeSlider != null && VolumeSlider.IsMouseCaptureWithin) return;
        AnimateVolumeHost(0);
    }

    /// <summary>
    /// 吃掉音量热区上的左键。
    ///
    /// ★ 热区收起时比图标宽(72px, 见 XAML), 那一带是透明的; 不拦的话点击会一路冒泡到
    ///   VideoAreaRoot, 被当成"单击视频"→ 暂停/播放。在空白处想点一下却把视频暂停了,
    ///   是很典型的"莫名其妙"反馈。滑块自己的点击由 Slider 内部处理并标记 Handled,
    ///   根本走不到这里, 所以不会误伤拖动。
    /// </summary>
    private void OnVolumeAreaMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>
    /// 拖完音量再判一次要不要收起。
    ///
    /// ★ 为什么需要: 鼠标是按着拖出去的(松手在热区外), MouseLeave 那一刻还握着鼠标捕获,
    ///   上面故意没收起 —— 松手之后不会再有第二次 MouseLeave, 滑杆就永远展着了。
    ///   这里用 DragCompleted 收尾: 指针确实不在热区里才收。
    /// </summary>
    private void OnVolumeDragCompleted(object sender, RoutedEventArgs e)
    {
        if (_closing || VolumeHoverArea == null) return;
        if (!VolumeHoverArea.IsMouseOver)
        {
            AnimateVolumeHost(0);
            HideVolumePctHint();
        }
    }

    // ------------------------------------------------------------ 音量条悬停百分比(2026-11-20)

    /// <summary>
    /// 音量滑条的 Thumb 宽度, 与 PlayerSlider 模板里的白点一致。
    /// 换算鼠标位置时要把这份宽度从行程里让出去 —— 与进度条的 TrackMetrics 同一个公式。
    /// </summary>
    private const double VolumeThumbWidth = 11;

    /// <summary>
    /// 鼠标在音量滑条上移动: 浮出"鼠标指的位置对应多少音量"的小卡片。
    /// 只做显示, 不改音量 —— 与进度条的时间气泡同语义(悬停时看到的是目标位置, 不是当前值)。
    /// </summary>
    private void OnVolumeSliderMouseMove(object sender, MouseEventArgs e)
    {
        if (_closing || VolumeSlider == null || VolumePctHint == null || VolumePctLayer == null) return;
        var usable = VolumeSlider.ActualWidth - VolumeThumbWidth;
        if (usable <= 0) return;

        var p = e.GetPosition(VolumeSlider);
        var ratio = Math.Clamp((p.X - VolumeThumbWidth / 2) / usable, 0, 1);
        UpdateVolumePctHint(p.X, ratio);
    }

    private void OnVolumeSliderMouseLeave(object sender, MouseEventArgs e) => HideVolumePctHint();

    /// <summary>
    /// 摆出音量百分比卡片。
    ///
    /// ★ 卡片挂在玻璃面板的 StackPanel 里而不是 VolumeSliderHost 里: 宿主为宽度动画带了
    ///   ClipToBounds, 气泡放在里面会被裁掉(连展开中的滑杆一起)。
    /// ★ 先 Visible 再 Measure: Collapsed 的元素量不到尺寸(DesiredSize 为 0),
    ///   第一次悬停时卡片会以左边缘而不是中心对准光标。
    /// </summary>
    /// <param name="sliderX">鼠标在滑条内的横坐标(像素)</param>
    /// <param name="ratio">鼠标在轨道上的比例(0~1)</param>
    private void UpdateVolumePctHint(double sliderX, double ratio)
    {
        VolumePctText.Text = (int)Math.Round(ratio * 100) + "%";

        VolumePctHint.Visibility = Visibility.Visible;
        VolumePctHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = VolumePctHint.DesiredSize.Width;
        var h = VolumePctHint.DesiredSize.Height;

        // 换算到浮层坐标(浮层贴在操作行下方, 所以锚点的 Y 是负值 —— 正是滑条上方)。
        var anchor = VolumeSlider.TranslatePoint(new Point(sliderX, 0), VolumePctLayer);
        var x = anchor.X - w / 2;
        var layerWidth = VolumePctLayer.ActualWidth;
        if (layerWidth > 0) x = Math.Clamp(x, 0, Math.Max(0, layerWidth - w));
        x = Math.Max(0, x);

        Canvas.SetLeft(VolumePctHint, x);
        Canvas.SetTop(VolumePctHint, anchor.Y - h - 6);
    }

    /// <summary>收起音量百分比卡片(离开滑条 / 滑条收起 / 换片 / 关闭时调用)。</summary>
    private void HideVolumePctHint()
    {
        if (VolumePctHint == null) return;
        VolumePctHint.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 展开/收起音量滑杆宿主。只动这一个 74px 元素的宽度, 重排代价可忽略;
    /// 宿主 Border 的 ClipToBounds 会把 0 宽时的滑杆**连命中测试一起裁掉**
    /// (WPF 的裁剪同时作用于渲染与命中测试), 所以收起态不会留下一块点得到的隐形条。
    /// </summary>
    private void AnimateVolumeHost(double to)
    {
        var anim = new System.Windows.Media.Animation.DoubleAnimation(to,
            TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
            // HoldEnd: 动画结束后保持终值。用 Stop 的话会弹回基准值 0, 展开态会"闪一下"
            FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd
        };
        VolumeSliderHost.BeginAnimation(FrameworkElement.WidthProperty, anim);
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_mp == null) return;
        var v = (int)VolumeSlider.Value;
        // 滑块是用户拖动时的入口, 程序化赋值(SetVolume)也会走到这 —— 同值回写, 无副作用。
        // 必须同步权威值: 否则拖完滑块再滚轮, 基数还是旧缓存(见 _volumeCache 的说明)。
        if (v > 0) _lastNonZeroVolume = v;
        _volumeCache = v;
        UpdateListenVolumeButton();
        // ★ 音量继承: 拖滑块这条路也要落盘(2026-11-12)。
        //   SetVolume 里已经存过一次, 这里是**直接拖滑块**的路径 —— 那条路不经过 SetVolume。
        //   两个入口都存, 才不会出现"滚轮调的继承了、拖滑块调的没继承"。
        Svc.Settings.SetPlayerVolume(v);
        // seek 静音期间(与 SetVolume 同一套约定): 新值记为恢复目标, 声音保持静音直到画面就绪。
        // 这里不能直接写 _mp.Volume —— 否则拖一下滑块就绕过静音, 声音又跑到画面前面去了。
        if (_seekMuteSavedVolume >= 0)
        {
            _seekMuteSavedVolume = v;
            try { _mp.Volume = 0; } catch { }
            return;
        }
        try { _mp.Volume = v; } catch { }
    }

    // ------------------------------------------------------------ 音量(滚轮 / 快捷键)

    /// <summary>一次音量调节的步进。与方向键上下保持一致, 滚轮手感不至于一格跳太多。</summary>
    private const int VolumeStep = 5;

    /// <summary>音量提示浮层的停留时长</summary>
    private static readonly TimeSpan VolumeOsdHold = TimeSpan.FromMilliseconds(1100);

    private DispatcherTimer? _volumeOsdTimer;

    /// <summary>倍速提示的淡出计时器(松手后"已恢复 1.0x"亮一下就靠它收场)</summary>
    private DispatcherTimer? _speedOsdTimer;

    /// <summary>
    /// 滚轮调音量: 上滑 +5, 下滑 -5; **长按倍速期间改为切档**(上滑加速 / 下滑减速), 与 ↑/↓ 同语义。
    ///
    /// ★ 2026-11-21: 长按倍速期间滚轮不再调音量 —— 手势里注意力都在"现在几倍速",
    ///   滚轮顺手切档比挪到方向键自然。判据同样用 _isFastForwarding(手势态)而不是
    ///   "浮层是否可见": 松手后的「已恢复 x」淡出期间浮层还亮着, 那时滚轮必须已经回到音量。
    ///
    /// 为什么用 PreviewMouseWheel 而不是 MouseWheel:
    /// 滚轮是**隧道**事件, Preview 那条从根往叶走, 挂了就能在底部控制栏的 Slider、
    /// 清晰度 Popup 的 ListBox 之前拿到事件; 否则鼠标压在控制栏上滚轮就没反应。
    /// 只挂视频区(和覆盖它的那层浮动窗口, 见 HookOverlayKeyboard) ——
    /// 鼠标在右侧信息面板/评论区时, 滚轮该滚那个列表。
    ///
    /// ⚠ **必须同时挂到 VideoView 的 ForegroundWindow**: 覆盖窗口虽是主窗口的子 HWND,
    /// 但仍是独立 HwndSource(airspace), 鼠标压在画面上时滚轮事件根本进不了主窗口的 WPF 树 ——
    /// 用户报的"滚轮调音量不灵敏"就是这个: 只有压在控制栏那一小条上才有效。
    /// 与键盘失灵、鼠标侧键失灵是同一个坑。
    ///
    /// 步进用**累计**而不是"每个事件至少一步": 标准鼠标一格 ±120, 而触控板/精密滚轮会给
    /// 一串 ±1~±40 的小值 —— 后者按"每事件至少一步"算, 轻轻一划就跳十几个百分点,
    /// 反过来显得"太灵/乱跳"。累计到一整格才走一步, 两种设备的手感就都对了。
    /// </summary>
    private void OnVideoAreaMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mp == null || _closing || e.Delta == 0) return;

        // ★★ 2026-11-03 修"自定义倍速弹层里滚轮会调音量":
        //   弹层是独立 HWND, 但它的滚轮事件仍会冒到视频区这层 PreviewMouseWheel 上
        //   (与"点弹层空白处会漏一个 Up"是同一套 airspace 特性)。
        //   弹层开着时滚轮属于弹层自己 —— 倍速列表要滚动、自定义输入要正常操作,
        //   这里必须直接放行(不设 Handled, 让 ListBox 的 ScrollViewer 接住),
        //   同时清掉累计量, 免得回到视频区时突然跳一格音量。
        if (AnyPlayerPopupOpen)
        {
            _wheelAccum = 0;
            return;
        }

        // ★★ 播完页可见时滚轮属于页面(推荐网格放不下要能竖滚), 不是调音量。
        //   放行(不设 Handled)让页内 ScrollViewer 接住 —— 与"弹层开着"同一条处理。
        if (_endPageVisible)
        {
            _wheelAccum = 0;
            return;
        }

        // 反向滚动时先清掉上次攒的余量, 否则要先"抵消"掉才动
        if (Math.Sign(e.Delta) != Math.Sign(_wheelAccum)) _wheelAccum = 0;
        _wheelAccum += e.Delta;

        var notches = _wheelAccum / 120;
        if (notches != 0)
        {
            _wheelAccum -= notches * 120;
            if (_isFastForwarding)
            {
                // ★ 2026-11-21: 长按倍速期间滚轮切档, 与 ↑/↓ 共用 TryStepFastForwardSpeed ——
                //   弹幕时钟、控制栏倍速指示、浮层高亮由它一并同步。
                //   攒了几格也只走**一档**: 三档是循环的, 一次滚两档会让人分不清方向。
                TryStepFastForwardSpeed(Math.Sign(notches));
            }
            else
            {
                // 基数用 _volumeCache 而不是 _mp.Volume: 见 _volumeCache 的说明(aout 未就绪时原生读回是 -1/旧值)
                SetVolume(_volumeCache + notches * VolumeStep);
            }
        }
        // 不够一格也要吃掉: 否则事件继续冒泡给别的可滚动控件(视频区里其实没有, 但别留隐患)
        e.Handled = true;
    }

    /// <summary>滚轮累计的余量(±120 为一格)。见 OnVideoAreaMouseWheel 的说明</summary>
    private int _wheelAccum;

    /// <summary>
    /// 应用侧的音量权威值(0~100)。
    ///
    /// 为什么不直接读 _mp.Volume(反编译 LibVLCSharp 3.8.0 确认):
    /// getter 是纯原生调用 libvlc_audio_get_volume, **没有 aout(音频输出)时返回 -1**;
    /// setter 在无 aout 时也是静默丢弃。aout 的生命周期跟媒体流走 ——
    /// 长视频走远端 DASH 双流, 起播/缓冲/拖动/换清晰度期间 aout 可能尚未就绪或刚被重建,
    /// 这时拿 _mp.Volume 当滚轮基数, 基数就是 -1/旧值, 步进全乱(用户报的"长视频滚轮调音量不灵敏")。
    /// 短视频是本地合流文件, aout 几乎秒建, 所以从来感觉不到 —— 时长相关性由此而来。
    /// 滚轮/键盘/滑块一律以本字段为基数, 原生侧只在 SetVolume 里单向写、在 Playing(aout 就绪)时补写。
    /// </summary>
    private int _volumeCache = 80;

    /// <summary>
    /// 设置音量: 同步 LibVLC 与滑块, 并弹出音量提示。
    /// 统一入口是必要的 —— 之前 ↑↓/静音键各自改一遍 _mp.Volume 和 VolumeSlider.Value,
    /// 再加一条滚轮路径就会变成三份容易走偏的代码。
    /// </summary>
    private void SetVolume(int volume, bool showHint = true)
    {
        if (_closing || _mp == null) return;
        var v = Math.Max(0, Math.Min(100, volume));
        // 权威值先落账: 之后所有路径(滚轮/键盘)都以它为基数, 不依赖原生读回(见 _volumeCache 的说明)
        if (v > 0) _lastNonZeroVolume = v;
        _volumeCache = v;
        UpdateListenVolumeButton();
        // ★ 音量继承: 用户每调一次就落盘, 下一个视频/下一次打开都用它。
        //   放在这里而不是各处调用点 —— SetVolume 是滚轮/键盘/滑块的唯一入口。
        //   SetPlayerVolume 内部有"值没变就不写"的短路, 连滚到同一值不会反复写盘。
        Svc.Settings.SetPlayerVolume(v);
        // seek 静音期间用户调音量: 把新值记为"恢复目标", 声音仍保持静音直到画面就绪 ——
        // 若直接写 _mp.Volume 会立刻出声(又变成画面没到声音先到), 而且恢复时还会覆盖用户的值。
        if (_seekMuteSavedVolume >= 0)
        {
            _seekMuteSavedVolume = v;
            try { _mp.Volume = 0; } catch { }
            SyncVolumeSliders(v);
            if (showHint) ShowVolumeHint(v);
            return;
        }
        try { _mp.Volume = v; }
        catch
        {
            SyncVolumeSliders(v);
            if (showHint) ShowVolumeHint(v);
            return;
        }
        SyncVolumeSliders(v);
        if (showHint) ShowVolumeHint(v);
    }

    private void ToggleMute()
    {
        if (_closing || _mp == null) return;
        if (_lastNonZeroVolume is <= 0 or > 100) _lastNonZeroVolume = 80;
        SetVolume(_volumeCache == 0 ? _lastNonZeroVolume : 0);
    }

    /// <summary>
    /// 把两条音量滑杆都写到同一个值(控制栏那条 + 聆听面板那条)。
    ///
    /// ★★★ 2026-12-12 修"听视频时滚轮调音量, 面板里的滑条不动":
    ///   `SetVolume` 原来只写 <see cref="VolumeSlider"/>(控制栏那条), 而聆听态下控制栏是
    ///   **收起**的 —— 用户看到的只有面板里那条, 于是滚轮明明改了音量, 滑条纹丝不动,
    ///   观感就是"滚轮没生效"。
    /// ★ 聆听面板那条要压住 ValueChanged(否则会被当成用户拖动, 反过来再调一次音量)。
    /// </summary>
    private void SyncVolumeSliders(int v)
    {
        if (VolumeSlider != null && Math.Abs(VolumeSlider.Value - v) > 0.5)
            VolumeSlider.Value = v;
        if (ListenVolumeSlider != null && Math.Abs(ListenVolumeSlider.Value - v) > 0.5)
        {
            _listenVolumeUpdating = true;
            try { ListenVolumeSlider.Value = v; }
            finally { _listenVolumeUpdating = false; }
        }
    }

    /// <summary>
    /// 浮出音量提示。调音量时画面之外没有任何反馈(音量条在底部偶尔还是自动隐藏的),
    /// 所以给一个"音量 65%"的短提示; 连续调节时只重置计时器, 不重播淡入动画,
    /// 否则每滚一格都闪一下。
    /// </summary>
    /// <summary>
    /// 浮出倍速提示(长按快进开始 / 恢复时调用)。
    ///
    /// ★ 与音量提示的差别(所以没有复用 ShowVolumeHint):
    ///   音量是"调一下、闪一下、自己淡出"; 倍速提示必须在**整个长按期间一直挂着** ——
    ///   用户按住的那几秒里要始终知道"现在是几倍速、松手会回去"。
    ///   松手时再调一次本方法(<c>hold=false</c>), 文案换成"已恢复 1.0x"并淡出。
    ///
    /// ★ 2026-11-21: <paramref name="hold"/> 同时决定「倍速选择」那一块显不显示 ——
    ///   长按期间显示(↑/↓ 可切档), 松手后收起, 提示缩回一个小胶囊。
    ///   文案由调用方给(开始 = 「倍速播放中」, 结束 = 「已恢复 x」), 档位高亮由
    ///   <see cref="SyncSpeedOsdChips"/> 按 `_fastForwardTarget` 现算。
    /// </summary>
    /// <param name="text">提示文案, 如 "倍速播放中" / "已恢复 1.0x"</param>
    /// <param name="hold">true = 常显不自动淡出(长按期间, 并显示倍速选择); false = 显示一下自己淡出</param>
    private void ShowSpeedHint(string text, bool hold)
    {
        if (_closing || SpeedOsd == null) return;

        if (SpeedOsdLabel != null) SpeedOsdLabel.Text = text;
        if (SpeedOsdSelector != null)
            SpeedOsdSelector.Visibility = hold ? Visibility.Visible : Visibility.Collapsed;
        if (hold) SyncSpeedOsdChips(animate: false);
        _speedOsdTimer?.Stop();
        _speedOsdTimer = null;

        // 每次都从"当前透明度"补到 1(同 ShowVolumeHint 的理由:
        // 上一次的淡出可能还没跑完, 从当前值补最稳, 不会出现"提示淡到一半卡住")
        SpeedOsd.Visibility = Visibility.Visible;
        SpeedOsd.BeginAnimation(OpacityProperty, null);
        // ★★★ 淡入动画**绝不能写 FillBehavior=Stop**(2026-10-14 修"缓存中长按 2x,
        //   缓存结束后倍速提示消失"): XAML 里 SpeedOsd 的基准值是 `Opacity="0"`,
        //   而 Stop 语义是"播完动画把属性还原成**基准值**" —— 于是 120ms 淡入一结束,
        //   Opacity 立刻掉回 0, 提示虽然 Visibility=Visible 却整块透明。
        //   探针 bd-probe-speedosd 实测: 第一次显示 +180ms 后 Opacity=0.00。
        //   ★ 这解释了为什么"第二次显示是好的": 上一次淡出的 Completed 里写了
        //     `Opacity = 1`, 把基准值改成了 1, 之后所有淡入的 Stop 都还原到 1。
        //     ⇒ 只有**每个进程的第一次显示**中招, 与"缓存期间长按"完全对得上
        //       (缓存期间恰好是打开视频后的第一次长按)。
        //   ★ 与 ShowVolumeHint 保持一致: 它的淡入也没写 FillBehavior(默认 Hold)。
        SpeedOsd.BeginAnimation(OpacityProperty,
            new DoubleAnimation(Math.Min(1.0, SpeedOsd.Opacity), 1, TimeSpan.FromMilliseconds(120)));

        if (hold) return;   // 长按期间: 挂着等松手

        // 松手了: 亮一下"已恢复"再淡出
        _speedOsdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _speedOsdTimer.Tick += (_, _) =>
        {
            _speedOsdTimer?.Stop();
            _speedOsdTimer = null;
            if (_closing) return;
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            fade.Completed += (_, _) =>
            {
                // 淡出期间用户可能又按住了(ShowSpeedHint 已重开): 那时不能藏
                if (_closing || _speedOsdTimer != null) return;
                // ★ 摘动画 + 归位(2026-10-13 清理动画 bug 时的同款问题):
                //   DoubleAnimation 默认 Hold 会把 Opacity 钉在 0, 下次常显就整块透明。
                SpeedOsd.BeginAnimation(OpacityProperty, null);
                SpeedOsd.Opacity = 1;
                SpeedOsd.Visibility = Visibility.Collapsed;
            };
            SpeedOsd.BeginAnimation(OpacityProperty, fade);
        };
        _speedOsdTimer.Start();
    }

    // ------------------------------------------------------------ 长按倍速: ↑/↓ 与滚轮切档(2026-11-21)

    /// <summary>
    /// 长按倍速期间按 ↑/↓ 或滚轮切档。返回 true 表示"这次输入归倍速管, 不要再落到音量"。
    ///
    /// ★ 只在 <see cref="_isFastForwarding"/> 为真时接管: 其余时候 ↑/↓ 与滚轮必须保持
    ///   "调音量"的原语义(见 OnPreviewKeyDown / OnVideoAreaMouseWheel 里的注释)
    ///   —— 这正是用户特别指出要处理的争用。
    /// ★ 切档后只改"当前加速倍速"(_fastForwardTarget), **不动** _rateBeforeFastForward:
    ///   松手要恢复的仍是按住之前那个正常倍速。
    /// </summary>
    private bool TryStepFastForwardSpeed(int direction)
    {
        if (_closing || _mp == null || !_isFastForwarding) return false;

        var next = Helpers.FastForwardSpeedPolicy.Step(_fastForwardTarget, direction);
        if (Math.Abs(next - _fastForwardTarget) > 0.001f)
        {
            _fastForwardTarget = next;
            // ★ 2026-11-28(issue #131): 切档**当场**写回配置(内存 + 异步落盘)。
            //   不放在 StopFastForward 收尾里写: 关窗/换片/失焦这些路径可能根本不走完整收尾,
            //   用户"切到 3x 然后 Alt+Tab"就会白切一次。Save 是异步合并写, 滚轮连切三档也只落一次。
            Svc.Settings.SetFastForwardRate(next);
            // 与 StartFastForward 同序: 先让弹幕时钟按新倍速落定, 再真正 SetRate
            SyncDanmakuClockRate(next);
            try { _mp.SetRate(next); } catch { /* 播放器可能刚好失效 */ }
            // 控制栏倍速指示跟着临时档位走(见 StartFastForward 里那条修复)
            UpdateSpeedText();
            SyncSpeedOsdChips();
        }
        // 方向为 0 / 脏值时 next 可能等于 current; 这一下仍然算"倍速键", 不能再落到音量
        return true;
    }

    /// <summary>
    /// 按当前加速倍速刷新 OSD 的三行档位(2026-11-21 第二版)。
    ///
    /// 视觉: 当前档 14px 粗体全亮; 上下两档 10px、透明度 0.35 —— 参考图那种
    ///   "中间亮、上下淡"的轮盘感, 同时把浮层高度从 ~90px 收到 ~50px(用户反馈太高)。
    /// 动效: <paramref name="animate"/>=true 时对透明度做 140ms 过渡, 切档像"淡入淡出";
    ///   首次显示(hold=true)要 animate=false 直接落位, 否则会把上一次的残留透明度播一遍。
    /// </summary>
    private void SyncSpeedOsdChips(bool animate = true)
    {
        ApplySpeedOsdRow(SpeedOsdChip15Text, 1.5f, animate);
        ApplySpeedOsdRow(SpeedOsdChip20Text, 2.0f, animate);
        ApplySpeedOsdRow(SpeedOsdChip30Text, 3.0f, animate);
    }

    private void ApplySpeedOsdRow(TextBlock? text, float rate, bool animate)
    {
        if (text == null) return;
        var active = Math.Abs(_fastForwardTarget - rate) <= 0.001f;

        // ★ 字号/行高按全局字号倍率换算(2026-12-05), 但**不用 DynamicResource**:
        //   这两个属性每次切档都会被这里整份覆盖, 资源引用会被局部值永久压掉。
        //   这里只取"当前倍率下的数值", 所以用 UiTextScale.Scale 而不是 BindFontSize。
        //   ★ 为什么这个 HUD 也要跟着缩放: 它是长按快进的提示, 与旁边那些浮层(音量/倍速)
        //     属于同一套视觉语言; 只缩界面文字而让 HUD 停在 10px, 在 130% 档会显得突兀。
        var pct = Helpers.UiTextScale.Percent;
        text.FontSize = Helpers.UiTextScale.Scale(active ? 14 : 10, pct);
        text.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        text.LineHeight = Helpers.UiTextScale.Scale(active ? 17 : 12, pct);

        var target = active ? 1.0 : 0.35;
        if (!animate)
        {
            // 首次显示: 摘掉旧动画直接落位(避免从上次的 0.35/1.0 过渡出"闪一下")
            text.BeginAnimation(UIElement.OpacityProperty, null);
            text.Opacity = target;
            return;
        }
        // 从**当前所见**过渡到目标: 连续按 ↑/↓ 时不会每次都从基准值跳一下
        text.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(target, TimeSpan.FromMilliseconds(140)));
    }

    /// <summary>长按收场文案: 恢复到**按下前**那个倍速(长按期间 ↑/↓ 只改加速目标, 不改正片倍速)。</summary>
    private string RestoredSpeedText()
        => "已恢复 " + FormatRate(_rateBeforeFastForward > 0 ? _rateBeforeFastForward : 1.0f);

    private void ShowVolumeHint(int volume)
    {
        if (_closing || VolumeOsd == null) return;

        VolumeOsdText.Text = volume + "%";
        // 0 用静音图标, 其余用喇叭: 一眼就能看出"是没声还是声音小"
        VolumeOsdIcon.Text = volume == 0 ? "\uE74F" : "\uE767";

        // 每次都从"当前透明度"补到 1。
        // 不要在"已经 Visible 就跳过"上做判断 —— 淡出动画还没跑完时(计时器已被置空)
        // 用户再滚一下, 浮层仍是 Visible 于是不重播, 结果它继续淡到 0 卡住,
        // 用户反而看不到任何音量反馈。从当前值补到 1 在这两种情况下都正确:
        // 已经在 1 上就是原地不动(连滚不闪), 淡出中途则接着淡回来。
        VolumeOsd.Visibility = Visibility.Visible;
        VolumeOsd.BeginAnimation(OpacityProperty,
            new DoubleAnimation(Math.Min(1.0, VolumeOsd.Opacity), 1, TimeSpan.FromMilliseconds(120)));

        _volumeOsdTimer?.Stop();
        _volumeOsdTimer = new DispatcherTimer { Interval = VolumeOsdHold };
        _volumeOsdTimer.Tick += (_, _) =>
        {
            _volumeOsdTimer?.Stop();
            _volumeOsdTimer = null;
            if (_closing) return;
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240))
            { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            fade.Completed += (_, _) =>
            {
                // 淡出期间用户又调了一次 -> ShowVolumeHint 已经重开计时器并重播淡入,
                // 这时绝对不能把浮层藏掉(表现就是"滚轮调音量提示闪一下就不见了")
                if (_closing || _volumeOsdTimer != null) return;
                // ★ 摘动画 + 归位(2026-10-13 修): 原来这里是裸 Collapsed,
                //   而 DoubleAnimation 默认 FillBehavior=Hold ⇒ Opacity 被钉死在 0,
                //   下次滚轮时浮层虽 Visible 却整块透明 —— 提示像"消失"了一样。
                VolumeOsd.BeginAnimation(OpacityProperty, null);
                VolumeOsd.Opacity = 1;
                VolumeOsd.Visibility = Visibility.Collapsed;
            };
            VolumeOsd.BeginAnimation(OpacityProperty, fade);
        };
        _volumeOsdTimer.Start();
    }

    /// <summary>隐藏音量提示并停掉它的计时器(关闭流程用)</summary>
    private void StopVolumeOsd()
    {
        _volumeOsdTimer?.Stop();
        _volumeOsdTimer = null;
    }

    /// <summary>隐藏倍速提示并停掉它的计时器(关闭流程用)</summary>
    private void StopSpeedOsd()
    {
        _speedOsdTimer?.Stop();
        _speedOsdTimer = null;
    }

    /// <summary>
    /// 立刻收掉倍速浮层(手势被外部打断时用: 失焦 / 鼠标移出 / 换片)。
    ///
    /// ★ 与 <see cref="ShowSpeedHint"/>(hold: false) 的区别: 不亮「已恢复」, 直接收起 ——
    ///   打断发生时用户多半已经不在看这个窗口, 再补一次收场提示只会在切回来时变成残影。
    /// ★ 必须"摘动画 + 归位": XAML 里 SpeedOsd 的基准 Opacity 是 0(见 ShowSpeedHint 里
    ///   那段 FillBehavior 的说明), 只 Collapsed 会让下一次淡入整块透明。
    /// </summary>
    private void HideSpeedOsd()
    {
        _speedOsdTimer?.Stop();
        _speedOsdTimer = null;
        if (SpeedOsd == null) return;
        SpeedOsd.BeginAnimation(OpacityProperty, null);
        SpeedOsd.Opacity = 1;
        SpeedOsd.Visibility = Visibility.Collapsed;
        // 选择区归位: 下一次 ShowSpeedHint(hold:false) 的收场胶囊不应该还带着三档列表
        if (SpeedOsdSelector != null) SpeedOsdSelector.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------ 倍速(预设 + 自定义, 2026-11-03)

    /// <summary>允许的最低/最高倍速。范围写在这里一处, 输入夹取与预设列表都引用它。</summary>
    private const float MinPlaybackRate = 0.25f;
    private const float MaxPlaybackRate = 4.0f;

    /// <summary>常用预设档位(顺序即弹层里的顺序)。</summary>
    private static readonly float[] SpeedPresets =
    {
        0.25f, 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f, 3.0f, 4.0f
    };

    /// <summary>填充倍速列表时抑制 SelectionChanged, 避免"打开弹层就自动改一次倍速"。</summary>
    private bool _fillingSpeedMenu;

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        if (_mp == null) return;
        // 点一下展开, 再点一下收起(见 HookPopupToggle): 只有展开时才灌列表
        TogglePlayerPopup(SpeedPopup, FillSpeedMenu);
    }

    /// <summary>
    /// 填充预设倍速列表并高亮当前倍速, 同时把当前值预填进自定义输入框。
    /// </summary>
    private void FillSpeedMenu()
    {
        if (SpeedList == null) return;
        _fillingSpeedMenu = true;
        try
        {
            SpeedList.Items.Clear();
            foreach (var rate in SpeedPresets)
                SpeedList.Items.Add(new ListBoxItem { Tag = rate, Content = FormatRate(rate) });

            var cur = _mp?.Rate ?? 1.0f;
            if (cur <= 0) cur = 1.0f;
            if (SpeedCustomText != null) SpeedCustomText.Text = FormatRateValue(cur);
            if (SpeedCustomHint != null) SpeedCustomHint.Text = "";

            // 只有与某个预设一致才高亮; 自定义值(如 1.15x)保持无选中
            var idx = Array.FindIndex(SpeedPresets, r => Math.Abs(r - cur) < 0.005f);
            SpeedList.SelectedIndex = idx;
        }
        finally
        {
            _fillingSpeedMenu = false;
        }
    }

    private void OnSpeedSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingSpeedMenu || SpeedPopup == null) return;
        if (SpeedList.SelectedItem is not ListBoxItem li || li.Tag is not float rate) return;
        ApplyPlaybackRate(rate, closePopup: true);
    }

    private void OnSpeedCustomApply(object sender, RoutedEventArgs e) => ApplyCustomSpeed();

    /// <summary>自定义输入框: Enter 应用, Esc 关闭弹层(不改变当前倍速)。</summary>
    private void OnSpeedCustomKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyCustomSpeed();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SpeedPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void ApplyCustomSpeed()
    {
        if (_mp == null) return;
        if (!TryParseSpeed(SpeedCustomText?.Text, out var rate))
        {
            ShowSpeedCustomHint($"请输入 {FormatRate(MinPlaybackRate)} – {FormatRate(MaxPlaybackRate)} 之间的数字, 例如 1.25");
            return;
        }
        // 超出范围自动夹到边界(而不是拒绝): 用户输入 10x 时给他 4x 比什么都不做更符合预期
        ApplyPlaybackRate(Math.Clamp(rate, MinPlaybackRate, MaxPlaybackRate), closePopup: true);
    }

    /// <summary>
    /// 唯一的倍速应用入口(预设 / 自定义共用)。
    /// ★ 顺序: 先让弹幕时钟按新倍速落定当前值, 再真正 SetRate ——
    ///   反过来先 SetRate 的话, SyncDanmakuClockRate 内部那句 DanmakuClock() 会
    ///   用**旧速率**外推(而媒体已经按新速率跑了), 那一下就是用户看到的"顿一下"。
    /// </summary>
    private void ApplyPlaybackRate(float rate, bool closePopup)
    {
        if (_mp == null) return;
        // 保留两位小数: 避免自定义输入留下 1.1499999 这种值, 显示与存储都不好看
        rate = Math.Clamp(MathF.Round(rate, 2), MinPlaybackRate, MaxPlaybackRate);

        // ★★ 2026-12-15(issue #171 第 1 条): 倍速没变就**不要**再调 SetRate。
        //   libvlc 每次 SetRate 都会丢掉整个音频输出缓冲(原生 "flushing buffers"),
        //   停顿 0.25~0.5s —— 点当前档位/重复回车本来不该有这一下。
        try
        {
            var currentRate = _mp.Rate;
            if (currentRate > 0 && MathF.Abs(currentRate - rate) < 0.005f)
            {
                UpdateSpeedText(rate);
                if (ListenSpeedButton != null) ListenSpeedButton.Content = FormatRate(rate);
                if (closePopup && SpeedPopup != null) SpeedPopup.IsOpen = false;
                return;
            }
        }
        catch { /* 读不到就按下面正常设置 */ }

        SyncDanmakuClockRate(rate);
        try { _mp.SetRate(rate); }
        catch
        {
            ShowSpeedCustomHint("设置倍速失败, 播放器可能正在切换片源");
            return;
        }

        UpdateSpeedText(rate);
        if (ListenSpeedButton != null) ListenSpeedButton.Content = FormatRate(rate);
        if (SpeedCustomHint != null) SpeedCustomHint.Text = "";
        if (closePopup && SpeedPopup != null) SpeedPopup.IsOpen = false;
    }

    /// <summary>把控制栏上的倍速文字同步成实际速率(不传 = 读播放器当前值)。</summary>
    private void UpdateSpeedText(float? rate = null)
    {
        var r = rate ?? _mp?.Rate ?? 1.0f;
        if (r <= 0) r = 1.0f;
        if (SpeedText != null) SpeedText.Text = FormatRate(r);
        if (ListenSpeedButton != null) ListenSpeedButton.Content = FormatRate(r);
    }

    /// <summary>带 x 后缀的显示文字, 如 1.0x / 1.25x / 4.0x。</summary>
    private static string FormatRate(float rate)
        => FormatRateValue(rate) + "x";

    /// <summary>纯数字显示(用于自定义输入框预填), 如 1.0 / 1.25。</summary>
    private static string FormatRateValue(float rate)
        => rate.ToString("0.0##", CultureInfo.InvariantCulture);

    /// <summary>解析用户输入的倍速: 允许 "1.25"、"1.25x"、逗号小数点。</summary>
    private static bool TryParseSpeed(string? text, out float rate)
    {
        rate = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var s = text.Trim();
        if (s.EndsWith("x", StringComparison.OrdinalIgnoreCase)) s = s[..^1].Trim();
        s = s.Replace(',', '.');
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out rate)
               && float.IsFinite(rate);
    }

    private void ShowSpeedCustomHint(string message)
    {
        if (SpeedCustomHint != null) SpeedCustomHint.Text = message;
    }

    /// <summary>把弹层的右缘与目标按钮的右缘对齐(放在按钮正上方)。</summary>
    private void RightAlignPopup(System.Windows.Controls.Primitives.Popup popup,
        System.Windows.FrameworkElement target)
    {
        var w = popup.ActualWidth;
        if (w <= 0 && popup.Child is FrameworkElement fe) w = fe.ActualWidth;
        if (w <= 0) w = target.ActualWidth;   // 最后的兜底: 至少不会把弹层推出窗外
        popup.HorizontalOffset = target.ActualWidth - w;
    }

    // ------------------------------------------------------------ 弹层开关: 点一下展开, 再点一下收起(2026-11-14)

    /// <summary>
    /// 各弹层最近一次"被入口按钮点击收起"的时刻(Environment.TickCount64)。
    /// 判定逻辑见 <see cref="Helpers.PopupToggle"/>。
    ///
    /// ★ 为什么用 IsOpen 的依赖属性变更回调记时刻, 而不是订阅 Closed 事件:
    ///   本项目实测(见 <see cref="AnyPlayerPopupOpen"/> 里的探针记录)Closed 事件可能**晚于**
    ///   IsOpen 的实际收起(视频区那次晚了 20ms)。等 Closed 记时刻的话, Click 到达时时刻可能
    ///   还没记上, 抑制窗口就成了死代码 —— 2026-10-13 第一版正是栽在这里。
    ///   DP 变更回调与 IsOpen 赋值**同步**触发, 不受事件先后影响。
    /// ★ 为什么只记"光标正压在入口按钮上"的那次收起: 那才是"再点一下收起"。
    ///   点别处/选条目/Esc 引起的收起不记 —— 否则"点别处收起后立刻点入口"会被误吞一下。
    /// </summary>
    private readonly Dictionary<Popup, long> _popupClosedTicks = new();

    /// <summary>
    /// 经 DependencyPropertyDescriptor.AddValueChanged 登记的 IsOpen 订阅, 关窗时逐一摘除。
    /// ★ 必须摘: AddValueChanged 把回调挂在**进程级静态**的描述符上, 不摘的话关闭后的
    ///   PlayerWindow 会被它一直引用、永远无法 GC(与当年 ThemeChanged 多订阅一次是同一种泄漏,
    ///   见构造函数里的说明)。播放器是"看完就关、下次新建"的, 漏一个就永久漏一个窗口。
    /// </summary>
    private readonly List<(Popup Popup, System.ComponentModel.DependencyPropertyDescriptor Descriptor, EventHandler Handler)> _popupToggleHooks = new();

    /// <summary>
    /// 给一个弹层 + 它的入口按钮登记「点一下展开, 再点一下收起」(构造函数里五个弹层各调一次)。
    ///
    /// ★ 两层防线, 覆盖 WPF 自动收起的两种时序:
    ///   ① 按钮的 PreviewMouseLeftButtonDown 到达时弹层**还开着** → 直接收起并吞掉这一下
    ///     (Handled ⇒ Click 不再触发)。这条路不依赖任何时间戳, 是确定性收起;
    ///   ② WPF 在按钮收到 MouseDown **之前**就已自动收起(更常见的时序: 弹层握着鼠标捕获,
    ///     外部点击先触发收起, 再把 Down 重投给按钮) → Click 照样触发,
    ///     由 <see cref="TogglePlayerPopup"/> 用收起时刻认出"这一下就是收起它的点击", 不重开。
    /// </summary>
    private void HookPopupToggle(Popup popup, Button trigger)
    {
        var descriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(Popup.IsOpenProperty, typeof(Popup));
        EventHandler onIsOpenChanged = (_, _) =>
        {
            if (popup.IsOpen) return;
            // 收起这一刻光标正压在入口按钮上 ⇒ 这次收起就是"再点一下收起"的那次按压,
            // 记下时刻供 Click 判定; 点别处/选条目/Esc 的收起不记(见 _popupClosedTicks 说明)。
            // 回调与 IsOpen 赋值同步, 光标还停在按压位置, 物理像素比较不受 WPF 输入态影响。
            if (IsCursorOverElement(trigger)) _popupClosedTicks[popup] = Environment.TickCount64;
        };
        descriptor.AddValueChanged(popup, onIsOpenChanged);
        _popupToggleHooks.Add((popup, descriptor, onIsOpenChanged));

        trigger.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_closing || !popup.IsOpen) return;
            popup.IsOpen = false;
            // 吞掉这一下: 不吞的话 Click 还会走一遍开关判定, 白白多一次状态翻转
            e.Handled = true;
        };
    }

    /// <summary>
    /// 光标此刻是否落在元素范围内(GetCursorPos + PointToScreen, 都是屏幕物理像素)。
    /// 与 HitTestResizeEdge 同款理由: 判定发生在弹层收起的回调里, 事件可能来自另一层
    /// 浮动窗口, WPF 的 IsMouseOver/命中测试此刻未必刷新, 直接比物理坐标最稳。
    /// </summary>
    private static bool IsCursorOverElement(FrameworkElement element)
    {
        try
        {
            if (!GetCursorPos(out var pt)) return false;
            var tl = element.PointToScreen(new Point(0, 0));
            var br = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            return pt.X >= tl.X && pt.X <= br.X && pt.Y >= tl.Y && pt.Y <= br.Y;
        }
        catch { return false; /* 元素已脱离可视树(窗口正在关): 不记时刻即可 */ }
    }

    /// <summary>
    /// 弹层入口按钮的统一开关入口(倍速/清晰度/弹幕区域/分P 共用)。
    /// <paramref name="onOpen"/> 只在判定为"展开"时执行(灌列表等); 收起时不动内容。
    /// </summary>
    private void TogglePlayerPopup(Popup popup, Action? onOpen = null)
    {
        if (_closing || popup == null) return;
        long? closedAt = _popupClosedTicks.TryGetValue(popup, out var tick) ? tick : null;
        switch (Helpers.PopupToggle.Decide(popup.IsOpen, closedAt, Environment.TickCount64))
        {
            case Helpers.PopupToggle.Action.Close:
                popup.IsOpen = false;
                break;
            case Helpers.PopupToggle.Action.StayClosed:
                // 这一下正是"再点一下收起": WPF 已在 MouseDown 阶段收起, 保持收起不重开
                break;
            default:
                onOpen?.Invoke();
                popup.IsOpen = true;
                break;
        }
    }

    /// <summary>关窗时摘掉全部 IsOpen 订阅(为什么必须摘, 见 <see cref="_popupToggleHooks"/>)。</summary>
    private void UnhookPopupToggles()
    {
        foreach (var (popup, descriptor, handler) in _popupToggleHooks)
        {
            try { descriptor.RemoveValueChanged(popup, handler); } catch { /* 窗口正在销毁 */ }
        }
        _popupToggleHooks.Clear();
        _popupClosedTicks.Clear();
    }

    // ------------------------------------------------------------ 清晰度

    /// <summary>填充清晰度菜单并高亮当前项(以 B 站实际返回的清晰度为准)</summary>
    private void FillQualityMenu(int actualQn)
    {
        if (QualityList == null) return;
        _fillingQualityMenu = true;
        try
        {
            QualityList.Items.Clear();
            foreach (var (qn, label) in _qualities)
                QualityList.Items.Add(new ListBoxItem { Tag = qn, Content = label });
            if (actualQn > 0) _currentQn = actualQn;
            // ★★★ 按钮上的文字必须按"**接口实际给的**档位"或"用户的偏好"来取,
            //   **绝不能**对 _currentQn 直接调 QnToLabel(2026-10-04 修):
            //   「默认画质 = 自动」时 _currentQn 是发给接口的请求上界(现在是 120/4K,
            //   见 QualityPreference.HighestQn), 而 QnToLabel 只认**真实流**里的档位名。
            //   于是本地文件/起播失败(actualQn == 0)
            //   这些"没有实际档位可显示"的路径上, 按钮会写成一个用户根本没有的档位。
            //   这里只显示**确实在播的那一档**: 有实际档位就说它, 没有(本地文件)就说用户的偏好,
            //   两者都不会把"请求用的内部值"当成画质名报给用户。
            // ★ 优先用 _qualities 里的标签: 直播的档位名来自 g_qn_desc(原画/蓝光/超清…),
            //   与点播的 QnToLabel 不是同一套 qn; 查不到才回落到点播的映射。
            string? actualLabel = null;
            foreach (var (q, l) in _qualities)
            {
                if (q == actualQn && l.Length > 0) { actualLabel = l; break; }
            }
            var label2 = actualQn > 0
                ? (actualLabel ?? ApiClient.QnToLabel(actualQn))
                : QualityPreference.LabelOf(Svc.Settings.PreferredQualityQn);
            if (QualityText != null) QualityText.Text = label2;
            // 高亮与实际清晰度匹配的项
            for (var i = 0; i < QualityList.Items.Count; i++)
            {
                if (QualityList.Items[i] is ListBoxItem li && li.Tag is int q && q == actualQn)
                {
                    QualityList.SelectedIndex = i;
                    break;
                }
            }
        }
        finally
        {
            _fillingQualityMenu = false;
        }
    }

    /// <summary>
    /// 清晰度 / 弹幕区域 / 倍速弹层是否**有任意一个开着**。
    ///
    /// ★ 为什么需要它(2026-10-13 用户报"点清晰度 → 点空白处收起 → 视频变 2 倍速"):
    ///   这几个 Popup 是 <c>StaysOpen="False"</c>, 而 Popup 是**独立 HWND**。
    ///   实测(探针 bd-probe-coin, 真实 Win32 鼠标点击, 时间戳):
    ///     <code>
    ///     12:14:38.955  VIDEO UP                ← 只有 Up, 没有 Down!
    ///     12:14:38.975  *** POPUP CLOSED ***    ← Closed 晚 20ms
    ///     </code>
    ///   ⇒ 三个"当前状态"信号在 Up 到达时**全部不可用**:
    ///     · <c>Popup.IsOpen</c> 已被 WPF 自己的收起逻辑置成 false;
    ///     · <c>Mouse.LeftButton</c> 已回报 Released;
    ///     · <c>Popup.Closed</c> 还没来。
    ///   ⇒ 第一版写在 Closed 里的时间窗是**死代码**(等它记上, Up 早跑完了),
    ///     第二版的 IsOpen 判据同样挡不住这一次 Up。
    ///
    ///   ★ 真正可靠的判据是**手势配对**: 关闭弹层那一次点击, 它的 Down 被弹层 HWND
    ///     吃掉, 只有 Up 漏进视频区 —— 也就是"没有配对 Down 的 Up"。
    ///     这种 Up 一律丢弃即可, 且**不依赖任何事件顺序**。
    /// </summary>
    private bool AnyPlayerPopupOpen
        => (QualityPopup != null && QualityPopup.IsOpen)
        || (DanmakuAreaPopup != null && DanmakuAreaPopup.IsOpen)
        || (SpeedPopup != null && SpeedPopup.IsOpen)
        || (SubtitlePopup != null && SubtitlePopup.IsOpen)
        // 发弹幕输入面板(2026-12-12)同样算"浮层开着": 面板就在视频浮层里,
        // 点外部收起那一下由 OnPreviewMouseDown 吞掉; 这里兜住"漏进来的 Up"。
        || IsDanmakuSendPanelOpen
        // 章节弹层(2026-11-21)同样算"浮层开着": 否则点弹层里的条目会被视频区当成
        // 一次单击 → 顺手把视频暂停(见上面那段手势判定的实测记录)。
        || (ChapterPopup != null && ChapterPopup.IsOpen);

    /// <summary>
    /// 视频区手势是否已经由一次 **Down** 正式起步。
    ///
    /// ★ 唯一可靠的弹层余波判据(见 <see cref="AnyPlayerPopupOpen"/> 里的实测记录):
    ///   弹层开着时按下的那一下不算视频区手势(它属于浮层), 所以这里必须为 false;
    ///   否则随后漏进来的 Up 会被当成一次完整的"单击", 于是**收起清晰度列表会把视频暂停**,
    ///   更糟的是漏进来的 Down 会起长按计时器 → 500ms 后 SetRate(2.0) 无故快进。
    /// </summary>
    private bool _videoGestureActive;

    /// <summary>
    /// 最近一次"点弹幕空降时间点"的时刻(<c>Environment.TickCount64</c>, -1 = 还没有)。
    ///
    /// ★ 为什么需要(2026-12-12 探针实测): 从别的程序切回来时, 覆盖层窗口会因为这次点击
    ///   被激活, <see cref="OnOverlayActivated"/> 的"激活点击补偿"会在按下之后才起跑;
    ///   等它的 40ms 轮询看到左键已松开, 就补一次播放/暂停 —— 表现为
    ///   "点了弹幕时间点, 视频跳过去又立刻暂停"。在按下里调 StopActivationClickCompensation
    ///   只能撤掉**已经起跑**的那一份, 挡不住之后才被激活的那一份。
    ///   因此补偿的两处入口都再看一眼这个时间窗(见 <see cref="JustHandledDanmakuSeek"/>)。
    /// </summary>
    private long _danmakuSeekHandledAt = -1;

    /// <summary>
    /// 视频区**右键**手势是否已由一次 Down 正式起步(右键那条线的 <see cref="_videoGestureActive"/>)。
    ///
    /// ★ 为什么右键要单独一份而不是复用上面那个: 两者是**并行的两条手势**,
    ///   用户完全可能左键按着拖、中途点右键; 共用一个标记会互相把对方的"配对"抹掉。
    /// </summary>
    private bool _rightGestureActive;

    private void OnQualityClick(object sender, RoutedEventArgs e)
    {
        // 点一下展开, 再点一下收起(见 HookPopupToggle)。菜单内容在起播/换档时已灌好, 这里不重灌
        TogglePlayerPopup(QualityPopup);
    }

    private void OnQualitySelected(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingQualityMenu || QualityPopup == null) return;
        if (QualityList.SelectedItem is not ListBoxItem li || li.Tag is not int qn) return;
        QualityPopup.IsOpen = false;
        if (qn == _currentQn || _switchingQuality) return;
        // ★ 直播与点播是两条完全不同的切流路径: 直播没有 cid/进度, 也不能走 DASH 重建。
        if (_isLive)
        {
            _ = SwitchLiveQualityAsync(qn);
            return;
        }
        _ = SwitchQualityAsync(qn);
    }

    // ------------------------------------------------------------ 音质

    // ★ 2026-11-14 用户要求: 播放器控制栏不再提供音质切换, 音轨偏好统一在「设置 → 播放」
    //   里选(设置页本来就有这一项, 改完下次取流生效)。原来那套「按钮 + 弹层 + 重新取流」
    //   的代码一并删掉了, 免得留下"点了没反应"或两个入口各说各话。

    /// <summary>切换清晰度: 记住播放进度, 换流后自动恢复</summary>
    private async Task SwitchQualityAsync(int qn)
    {
        if (_closing || _switchingQuality || _currentCid <= 0) return;
        _switchingQuality = true;
        try
        {
            var resumeMs = _mp.Time;
            ShowLoading("正在切换清晰度…");

            // 换清晰度 = 换成另一路流: 上一档的合流立刻作废(缓存键里带 qn, 不会互相污染)
            CancelRemuxPrefetch();

            var (_, playErr, main, backups, _, qualities, actualQn, audioUrl, remux,
                 _, _, _, _) =
                await Svc.Api.GetPlayUrlAsync(_currentBvid, _currentCid, qn,
                    Svc.Settings.PreferredAudioTier);
            if (_closing) return;

            // 和首次加载同一套: 这一档已缓存就播本地, 没缓存就下完再播(单文件源: 跳转快、结尾完整)
            var local = ShortVideoCache.TryGet(_currentBvid, actualQn);
            if (local == null && ShortVideoCache.WorthCaching(remux))
                local = await PrepareShortVideoAsync(remux!, actualQn);
            if (_closing) return;

            var url = local ?? main;
            if (string.IsNullOrEmpty(url) && backups.Count > 0) url = backups[0];
            if (string.IsNullOrEmpty(url))
            {
                // 以前这里只有一句写死的"该清晰度暂时不可用" —— 而真正的原因(大会员/付费专属 /
                // 网络失败 / 该档无源)在 API 层就被丢掉了, 用户只能反复换档试。
                Svc.Toast.Show(string.IsNullOrEmpty(playErr) ? "该清晰度暂时不可用" : playErr);
                HideLoading();
                return;
            }
            // ★ 菜单只增不减(2026-11-20): ≤720P 走 durl, 它的 accept_quality 只到 720P。
            //   直接替换会把 1080P/4K 从菜单里抹掉, 用户切一次低档就再也切不回去。
            //   合并保留本视频已经见过的全部档位, 新列表只做补充。
            var mergedQualities = QualityMenuPolicy.Merge(_qualities, qualities);
            _qualities.Clear();
            _qualities.AddRange(mergedQualities);
            FillQualityMenu(actualQn > 0 ? actualQn : qn);

            // 起播后(Playing 事件)自动恢复到切换前进度
            _resumeAfterSwitchMs = resumeMs > 2000 ? resumeMs : 0;
            _resumeByStartTime = false;   // 换清晰度走"起播后设 Time", 不是 start-time
            // 新流重新计时"提前结束自救"
            _eofResumeCount = 0;
            _lastEofResumeMs = 0;
            // 记住换过去的这一路: 之后点「重播」要回到同一个源, 而不是换回上一个清晰度
            _lastPlayUrl = url;
            // 本地合流是单文件源: 不能带 input-slave, 否则等于给同一个文件再挂一条音轨
            _lastAudioUrl = local != null ? null : audioUrl;
            // 「听视频」的音轨地址跟着新档位更新 —— 不清的话切完清晰度再进出聆听态,
            // 用的还是旧档那条音轨(可能码率不同、甚至已过期)。
            // ★ 必须取 **audioUrl** 而不是 _lastAudioUrl: 后者在本地合流那条路上是 null
            //   (单文件源不挂 input-slave), 而音轨本身是好的。理由同 LoadVideoAsync 里那段。
            _listenAudioUrl = audioUrl;
            // 地址保鲜信息随新档位一起更新(否则会拿上一条地址的 deadline 做判断)
            RememberPlayUrlFreshness(url, backups);
            // 必须先 Stop: LibVLC 3 里已有 input 在播时 play() 会被**直接忽略**,
            // 不 Stop 的话新 Media 根本不会起播 —— 这就是"切换清晰度没反应"
            try { _mp.Stop(); } catch { }
            // ★ 聆听态下切清晰度: 仍然只播音轨(用户此刻要的是声音, 不该突然出画面再切回去)。
            //   没有可用音轨时退回整路播放, 至少不会什么都不播。
            if (_isListenMode && !string.IsNullOrEmpty(_listenAudioUrl))
                PlayMedia(BuildMedia(_listenAudioUrl!, null));
            else
                PlayMedia(BuildMedia(url!, _lastAudioUrl));
            UpdatePlayButton();
        }
        catch (Exception ex)
        {
            if (_closing) return;
            Svc.Toast.Show("切换清晰度失败: " + ex.Message);
            HideLoading();
        }
        finally
        {
            _switchingQuality = false;
        }
    }

    /// <summary>
    /// 直播切换清晰度(2026-11-13)。
    ///
    /// ★ 与点播 <see cref="SwitchQualityAsync"/> 的区别:
    ///   · 直播没有 cid/总时长/进度, 重新取流后直接从当前直播位置播(服务端给的就是实时流);
    ///   · **不能停弹幕连接** —— 右侧聊天记录要连续; 只清画面上在飞的滚动弹幕(媒体时间会归零);
    ///   · 直播只有一路流(没有 DASH 音轨/合流缓存), 不碰点播那套状态。
    /// </summary>
    private async Task SwitchLiveQualityAsync(int qn)
    {
        if (_closing || _switchingQuality || _liveRoomId <= 0 || !_isLive) return;

        _switchingQuality = true;
        try
        {
            ShowLoading("正在切换清晰度…");
            var (ok, err, url, actualQn, qualities, urls) =
                await Svc.Api.GetLivePlayUrlAsync(_liveRoomId, qn);
            if (_closing || !_isLive) return;

            if (!ok || string.IsNullOrEmpty(url))
            {
                Svc.Toast.Show(string.IsNullOrEmpty(err) ? "该清晰度暂时不可用" : err);
                HideLoading();
                return;
            }

            _qualities.Clear();
            _qualities.AddRange(qualities);
            FillQualityMenu(actualQn > 0 ? actualQn : qn);
            if (actualQn > 0) _liveQn = actualQn; else _liveQn = qn;

            _lastPlayUrl = url;
            _lastAudioUrl = null;
            // 换档 = 换了一批候选线路, 轮换游标跟着归零。
            _liveUrlCandidates = urls;
            _liveUrlIndex = 0;

            // 新 input 的媒体时间从 0 开始: 在飞的弹幕时间轴对不上, 清掉(右侧聊天列表保留)。
            ResetLiveDanmakuLayer();

            // ★ LibVLC 3 里已有 input 在播时 play() 会被忽略, 必须先 Stop(与点播切清晰度同款)。
            try { _mp.Stop(); } catch { }
            if (!PlayLiveStream(url, _liveRoomId))
            {
                ShowFail("直播流播放失败, 可能已经下播");
                return;
            }
            UpdatePlayButton();
        }
        catch (Exception ex)
        {
            if (_closing) return;
            Svc.Toast.Show("切换清晰度失败: " + ex.Message);
            HideLoading();
        }
        finally
        {
            _switchingQuality = false;
        }
    }

    // ------------------------------------------------------------ 浮层配色(2026-12-13)

    /// <summary>
    /// 取一支播放器浮层配色笔刷(见 Themes/Colors.*.xaml 的 PlayerChrome*)。
    ///
    /// ★ 为什么需要它: XAML 里的颜色可以写 `DynamicResource` 自动跟随, 但**代码里算出来的**
    ///   那几处(播放/暂停矢量图标、弹幕与字幕开关的灰态、章节刻度)拿不到动态刷新,
    ///   只能在每次重算时现取一次。
    /// ★ 找不到资源时退回 <paramref name="fallback"/> 而不是抛异常: 播放器是核心路径,
    ///   宁可颜色难看一档, 也不能因为一次资源查找失败让整个窗口起不来。
    /// </summary>
    private Brush PlayerChromeBrush(string key, Brush fallback)
        => TryFindResource(key) as Brush ?? fallback;

    /// <summary>
    /// 播放器浮层配色变了(设置里切了「跟随主题 / 深色 / 浅色」)。
    /// ★ XAML 那边靠 DynamicResource 自动刷新; 这里只补**代码取色**的那几处。
    /// ★ 章节刻度已改成"固定深色底衬 + AccentBrush 动态资源芯"(2026-12-19), 不再缓存主题笔刷;
    ///   但重绘一遍仍无害, 且底部进度线的刻度会一起刷新。
    /// </summary>
    private void OnPlayerChromeChanged()
    {
        if (_closing) return;
        UpdatePlayButton();
        UpdateDanmakuButton();
        UpdateSubtitleButton();
        // 顶栏那颗太阳/月亮跟着换(2026-12-16): 图标表达的是"当前播放器主题", 配色一变就得同步。
        UpdatePlayerThemeButton();
        RenderChapterMarks();
        // 视频区边带(letterbox)是原生 GDI 笔刷, 不会跟 DynamicResource 走, 必须显式对齐。
        ApplyVideoBackdropTint();
        // ★ 聆听态(2026-12-13): 画布底色取的是 PlayerChromeListenSurfaceBrush, 而"强制浅色/
        //   强制深色"会替换覆盖字典里的**笔刷实例** —— XAML 里的 DynamicResource 会自动跟上,
        //   但代码里赋给 VideoAreaRoot.Background 的那个旧引用不会。播放键图标的颜色同理。
        if (_isListenMode)
        {
            EnsureListenOverlayBackdropOpaque();
            UpdateListenPlayButton();
        }
    }
}
