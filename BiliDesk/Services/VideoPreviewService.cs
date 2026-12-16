using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Models;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace BiliDesk.Services;

/// <summary>
/// 卡片预览的"显示面"。由 <see cref="VideoCard"/> 实现, 服务只负责驱动, 不直接碰卡片控件。
///
/// ★ 为什么要这层接口: 服务是进程级单例, 若直接引用 VideoCard 会形成 Services → Views.Controls
///   的反向依赖, 也让这个类没法脱离 WPF 单独理解。接口只用 <see cref="WriteableBitmap"/> 表达
///   "把哪块画面贴上去", 卡片自己决定贴到哪个 Image、什么时候淡入淡出。
/// </summary>
public interface IVideoPreviewTarget
{
    /// <summary>预览开始出画面: 把这张位图挂到卡片的预览层(UI 线程调用)。</summary>
    void OnPreviewStarted(WriteableBitmap frame);

    /// <summary>预览结束: 收起预览层, 露出封面(UI 线程调用)。</summary>
    void OnPreviewEnded();

    /// <summary>这次没能起播(取流失败/被换卡打断): 卡片保持原样即可(UI 线程调用)。</summary>
    void OnPreviewFailed();
}

/// <summary>
/// 视频卡片"悬停自动播放预览"的进程级单例。
///
/// ## 为什么不用 VideoView(LibVLCSharp.WPF) 直接嵌进卡片
/// `VideoView` 是 <c>HwndHost</c>: 它内部是一个**原生子窗口**, 在同一个 WPF 窗口里永远画在所有
/// WPF 元素**之上**(airspace)。卡片墙是"零虚拟化 + 无限滚动"的列表, 一旦把原生窗口塞进卡片:
///   · 卡片被压到别的卡片/滚动条/浮层下面时, 视频窗口仍然浮在最上面;
///   · 圆角封面裁不住它(原生窗口不吃 WPF 的 ClipToBounds), 四个角会顶成直角;
///   · 滚动时原生窗口跟不上 WPF 的渲染节拍, 会撕裂/拖影。
/// 所以这里走 LibVLC 的**软渲染**通道(libvlc_video_set_callbacks): 让 libvlc 把解码后的画面
/// 写进一块托管侧的内存, 再拷进 <see cref="WriteableBitmap"/> —— 它就是一张普通 WPF 位图,
/// 天然参与裁剪/圆角/滚动/层级, 没有任何 airspace 问题。
/// 代价是这一路放弃硬解(CPU 解码 360P 预览, 开销可忽略), 且只在**同一时刻一张卡片**上运行。
///
/// ## 生命周期(为什么每个会话都新建 MediaPlayer)
/// 共享的 LibVLC 实例由 <see cref="VlcCore"/> 持有, 这里只按"一次预览 = 一个 MediaPlayer"的粒度
/// 创建/销毁, 并在存活期间 <see cref="VlcCore.RegisterPlayer"/>。
/// 这样既不会长时间占着原生解码器(不耽误主窗口空闲时的内存回收), 又保证
/// <see cref="VlcCore.PrepareForNewPlayer"/> 不会在预览还活着时把共享实例拆掉。
/// Stop/Dispose 会阻塞(等解码/vout 线程退出), 一律丢到后台线程, 卡片这一侧看到的是"立即收起"。
///
/// ## 并发与代次
/// 用户可能很快地从 A 卡划到 B 卡, 而 A 的"取流"还在路上。每次开始都领一个自增 token,
/// 并在每个 await 之后比对当前 token / 当前目标卡 —— 过期的一律作废, 不会出现"B 卡悬停,
/// A 卡的流却贴上来"。同一时刻只有一张卡在预览(<see cref="_session"/> 唯一)。
/// </summary>
public sealed class VideoPreviewService
{
    public static VideoPreviewService Instance { get; } = new();

    private VideoPreviewService() { }

    private readonly Dispatcher _dispatcher =
        Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    // ------------------------------------------------------------ 待生效(悬停防抖)

    /// <summary>当前悬停着的卡片。用户一移开就清掉。</summary>
    private IVideoPreviewTarget? _target;
    private VideoItem? _item;
    private DispatcherTimer? _hoverTimer;
    private bool _hoverHooked;

    // ------------------------------------------------------------ 正在播的会话

    private PreviewSession? _session;
    private DispatcherTimer? _loopTimer;

    /// <summary>预览代次。每次开始/结束都自增, 用来作废在途的取流结果。</summary>
    private int _token;

    /// <summary>playurl 缓存: bvid → (地址, 写入时刻)。见 <see cref="VideoPreviewPolicy.UrlCacheMs"/>。</summary>
    private readonly ConcurrentDictionary<string, (string Url, long CachedAt)> _urlCache = new(StringComparer.Ordinal);

    // ------------------------------------------------------------ 对外入口

    /// <summary>
    /// 卡片进入悬停。延迟 <paramref name="delayMs"/> 后若仍停在这张卡上, 才真正取流起播。
    /// 同一张卡重复调用是幂等的(已在播就保持, 不会重来)。
    /// </summary>
    public void Hover(IVideoPreviewTarget target, VideoItem item, int delayMs = VideoPreviewPolicy.HoverDelayMs)
    {
        if (target == null || !VideoPreviewPolicy.IsPreviewable(item, false)) return;

        // 同一张卡已经在播: 保持现状。
        if (_session != null && ReferenceEquals(_session.Target, target) && ReferenceEquals(_item, item))
            return;

        _target = target;
        _item = item;

        // 换了一张卡: 上一张立刻收画面(后台慢慢拆原生资源)。
        if (_session != null && !ReferenceEquals(_session.Target, target)) EndActive();

        _hoverTimer ??= new DispatcherTimer(DispatcherPriority.Background);
        if (!_hoverHooked)
        {
            _hoverHooked = true;
            _hoverTimer.Tick += OnHoverTimer;
        }
        _hoverTimer.Stop();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(0, delayMs));
        _hoverTimer.Start();
    }

    /// <summary>卡片离开悬停 / 被回收 / 点击播放: 取消待生效, 并停掉属于它的预览。</summary>
    public void Leave(IVideoPreviewTarget target)
    {
        if (ReferenceEquals(_target, target))
        {
            _target = null;
            _item = null;
            _hoverTimer?.Stop();
        }
        if (_session != null && ReferenceEquals(_session.Target, target)) EndActive();
    }

    /// <summary>进程退出前收尾: 停掉预览并清缓存(必须在 <see cref="VlcCore.Shutdown"/> 之前)。</summary>
    public void Shutdown()
    {
        _hoverTimer?.Stop();
        _target = null;
        _item = null;
        EndActive();
        _urlCache.Clear();
    }

    // ------------------------------------------------------------ 防抖 → 起播

    private void OnHoverTimer(object? sender, EventArgs e)
    {
        _hoverTimer?.Stop();
        var target = _target;
        var item = _item;
        if (target == null || item == null) return;
        StartAsync(target, item).Forget();
    }

    private async Task StartAsync(IVideoPreviewTarget target, VideoItem item)
    {
        var token = ++_token;

        string? url = null;
        try { url = await ResolveUrlAsync(item.Bvid); }
        catch (Exception ex) { App.ReportError(ex); }

        // 取流期间用户已经移开/换卡: 结果作废。
        if (token != _token || !ReferenceEquals(_target, target)) return;
        if (string.IsNullOrEmpty(url))
        {
            target.OnPreviewFailed();
            return;
        }

        PreviewSession? session = null;
        try
        {
            var lib = VlcCore.Get();
            session = new PreviewSession(target, lib, _dispatcher);

            var media = BuildMedia(lib, url);
            bool ok;
            try { ok = session.Player.Play(media); }
            finally { try { media.Dispose(); } catch { /* 播放器已持有自己那份引用 */ } }

            if (!ok)
            {
                session.TeardownInBackground();
                if (token == _token) target.OnPreviewFailed();
                return;
            }
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            session?.TeardownInBackground();
            if (token == _token) target.OnPreviewFailed();
            return;
        }

        // Play 之后用户又移开了/换了卡: 这条作废。
        if (token != _token || !ReferenceEquals(_target, target))
        {
            session.TeardownInBackground();
            return;
        }

        _session = session;
        StartLoopTimer();
    }

    /// <summary>
    /// 起播用的 Media。只取**视频** URL(预览不需要声音), 统一带 CDN 校验头 + avformat 解复用,
    /// 与播放器同一条路子(见 PlayerWindow.BuildMedia), 只是把缓冲调小、把音频整条关掉。
    /// </summary>
    private static Media BuildMedia(LibVLC lib, string url)
    {
        var options = new List<string>
        {
            ":http-referrer=https://www.bilibili.com/",
            ":http-user-agent=" + HttpDefaults.UserAgent,
            // 与播放器一致: fMP4/单流都交给 avformat, 避免内置 mp4 demux 读不全分片。
            ":demux=avformat",
            // 软渲染(vmem)本来就要把画面从显存拷回内存, 硬解只会多一次 GPU→CPU 回读, 还可能因
            // 像素格式转换失败而拿不到帧。预览是 360P, 直接软解, 稳且省心。
            ":avcodec-hw=none",
            // ★ 2026-12-16(issue #185): 预览同样是软解, 线程数也要封顶 —— 卡住的画面池一样会
            //   让这条 player 的 Stop 永不返回(见 SoftwareDecodePolicy)。
            ":avcodec-threads=" + SoftwareDecodePolicy.ThreadCount(Environment.ProcessorCount),
            // 预览静音: 不建音频输出, 省一路解码, 也不会因为多一个 aout 和主播放器打架。
            ":no-audio",
            // 预览是"随手看一眼", 延迟优先: 缓冲比正片小得多(360P 分片)。
            ":network-caching=500",
        };
        return new Media(lib, new Uri(url), options.ToArray());
    }

    private async Task<string?> ResolveUrlAsync(string bvid)
    {
        if (string.IsNullOrWhiteSpace(bvid)) return null;

        var nowTick = Environment.TickCount64;
        if (_urlCache.TryGetValue(bvid, out var cached) &&
            VideoPreviewPolicy.IsCacheFresh(nowTick, cached.CachedAt, VideoPreviewPolicy.UrlCacheMs))
            return cached.Url;

        // 列表接口不给 cid, 预览也只需要低清晰度(360P): 先取详情拿 cid, 再取流地址。
        // ★ forceDash: 不能走播放器那条"≤720P 优先 durl"的近路 —— 长视频的 durl 是一个
        //   整段巨型 MP4(实测 52 小时稿件 360P 单文件 201MB), 远端 avformat 打开它首帧极慢、
        //   常常一直出不来; 短视频(10MB)却毫秒级正常, 这就是"长视频预览卡、短视频正常"的根因。
        //   DASH 是 fMP4 分片, 从第一片就能起播, 与视频时长无关(见 ApiClient.Playurl 的 forceDash 说明)。
        var (ok, _, detail) = await Svc.Api.GetVideoAsync(bvid);
        if (!ok || detail == null || detail.Cid <= 0) return null;

        var play = await Svc.Api.GetPlayUrlAsync(bvid, detail.Cid, qn: 16, forceDash: true);
        if (!play.ok || string.IsNullOrEmpty(play.url)) return null;

        // ★ 2026-12-05: 写入前先按水位清理。原来这张表**只写不删** ——
        //   条目过期后不再被命中, 但一直留在字典里(每条还带着一个完整的带签名 URL)。
        //   见 VideoPreviewPolicy.UrlCacheMaxEntries 的说明。
        SweepUrlCacheIfNeeded();
        _urlCache[bvid] = (play.url!, Environment.TickCount64);
        return play.url;
    }

    /// <summary>
    /// 缓存条目数越过水位时清一次: 先清过期的, 仍超上限再按最旧淘汰。
    /// ★ 淘汰规则本身在 <see cref="VideoPreviewPolicy.PickEvictions"/>(纯函数, 有单测)。
    /// </summary>
    private void SweepUrlCacheIfNeeded()
    {
        if (!VideoPreviewPolicy.ShouldSweep(_urlCache.Count)) return;

        var evictions = VideoPreviewPolicy.PickEvictions(
            _urlCache.Select(kv => (kv.Key, kv.Value.CachedAt)).ToList(),
            Environment.TickCount64,
            VideoPreviewPolicy.UrlCacheMaxEntries);

        foreach (var key in evictions) _urlCache.TryRemove(key, out _);
    }

    // ------------------------------------------------------------ 循环播放

    private void StartLoopTimer()
    {
        _loopTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        if (_loopTimer.IsEnabled) return;
        _loopTimer.Tick -= OnLoopTick;
        _loopTimer.Tick += OnLoopTick;
        _loopTimer.Start();
    }

    /// <summary>
    /// 播到 <see cref="VideoPreviewPolicy.LoopAfterMs"/> 就把播放位置拨回 0, 一直是"最近 15 秒"的循环。
    /// 拨 Time 而不是重建 Media: 对已缓冲的分片是零网络开销, 也不会闪一下黑屏。
    /// </summary>
    private void OnLoopTick(object? sender, EventArgs e)
    {
        var session = _session;
        if (session == null) { _loopTimer?.Stop(); return; }
        try
        {
            var elapsed = Environment.TickCount64 - session.StartedAt;

            // 起播后迟迟没有第一帧: 放弃这一条, 别让卡片一直"空转"(见 FirstFrameTimeoutMs)。
            if (VideoPreviewPolicy.FirstFrameTimedOut(session.HasFrame, elapsed))
            {
                EndActive();
                return;
            }

            // 兜底: 失焦/切程序时 MouseLeave 可能不来, 超过最长存活时间就自动收起。
            if (VideoPreviewPolicy.ShouldAutoStop(elapsed))
            {
                EndActive();
                return;
            }
            if (session.Player.State == VLCState.Playing &&
                VideoPreviewPolicy.ShouldLoop(session.Player.Time))
                session.Player.Time = 0;
        }
        catch { /* 切流/拆解瞬间读 Time 可能抛, 忽略即可 */ }
    }

    // ------------------------------------------------------------ 收尾

    /// <summary>立即收起当前预览画面, 原生资源交给后台拆。</summary>
    private void EndActive()
    {
        _token++;
        _loopTimer?.Stop();

        var session = _session;
        _session = null;
        if (session == null) return;

        try { session.Target.OnPreviewEnded(); }
        catch (Exception ex) { App.ReportError(ex); }

        session.TeardownInBackground();
    }

    // ============================================================ 一次预览会话

    /// <summary>
    /// 一次预览: 一个 MediaPlayer + 一块 vmem 缓冲 + 一张 WriteableBitmap。
    /// 自包含, 因为它的线程模型很讲究: 解码回调在 libvlc 的线程上, 写位图必须在 UI 线程。
    /// </summary>
    private sealed class PreviewSession
    {
        public IVideoPreviewTarget Target { get; }
        public VlcMediaPlayer Player { get; }
        /// <summary>会话创建时刻(TickCount64), 供"最长存活时间"兜底。</summary>
        public long StartedAt { get; } = Environment.TickCount64;

        /// <summary>是否已经收到过至少一帧(用来判断"起播后一直没画面")。</summary>
        public bool HasFrame => Volatile.Read(ref _framesSeen) > 0;
        private int _framesSeen;

        /// <summary>帧缓冲尺寸/地址由 libvlc 的 format 回调按源宽高比决定(见 OnFormat)。</summary>
        private readonly object _bufferLock = new();
        private IntPtr _buffer;
        private int _width;
        private int _height;
        private int _pitch;
        private int _length;

        private readonly Dispatcher _dispatcher;

        // 这些委托必须用字段钉住: LibVLCSharp 只把委托的 native thunk 交给 libvlc,
        // 托管侧一旦被 GC 回收, 回调就会落空 —— 表现为"偶尔一进来就崩"。
        private readonly VlcMediaPlayer.LibVLCVideoFormatCb _formatCb;
        private readonly VlcMediaPlayer.LibVLCVideoCleanupCb _cleanupCb;
        private readonly VlcMediaPlayer.LibVLCVideoLockCb _lockCb;
        private readonly VlcMediaPlayer.LibVLCVideoDisplayCb _displayCb;
        // 帧像素的借用池: 解码线程拷出一帧, UI 线程贴完再还回来。最多 2~3 块, 不产生每帧新数组。
        private readonly ConcurrentQueue<byte[]> _pool = new();
        private readonly object _pendingLock = new();
        private (byte[] Data, int Width, int Height, int Pitch)? _pending;
        private int _uiScheduled;

        /// <summary>UI 线程上创建的预览位图; 尺寸要等 format 回调报出源宽高比后才能定。</summary>
        private WriteableBitmap? _frame;

        private volatile bool _disposed;
        private bool _registered;

        public PreviewSession(IVideoPreviewTarget target, LibVLC lib, Dispatcher dispatcher)
        {
            Target = target;
            _dispatcher = dispatcher;

            // ★★★ 不要设 `Mute = true`(2026-12-03 修"debug 版 BiliDesk 每次都被系统静音"):
            //   LibVLC 的 Mute 是**共享 LibVLC 实例级**的状态, 不是单个 MediaPlayer 的私有开关。
            //   探针实测(mutecheck): 主播放器正在播时, 同进程再 `new MediaPlayer(lib){ Mute = true }`,
            //   主播放器的 `Mute` 会立刻变成 True; 预览 Dispose 之后**仍然是 True**, 不会复原。
            //   结果就是 Windows 音量合成器里整个 BiliDesk 被静音, 用户每次都得去设置里手动取消。
            //   预览媒体本来就带 `:no-audio`(见 BuildMedia), 根本没有声音, 不需要也不允许碰 Mute。
            Player = new VlcMediaPlayer(lib);

            // ★ 不再 SetVideoFormat(固定 480×270): 那个 API 会把**任何源**拉伸到指定尺寸,
            //   libvlc 的 vmem 输出不认源宽高比。改用 format 回调, 在 libvlc 报出源宽高后
            //   按比例算输出尺寸(见 OnFormat) —— 竖屏源不会再被拉成横屏。
            //   RV32 = libvlc 的 32 位 RGB(little-endian 字节序 B,G,R,A), 正好对上 WPF 的 Bgra32。
            _formatCb = OnFormat;
            _cleanupCb = OnCleanup;
            _lockCb = OnLock;
            _displayCb = OnDisplay;
            Player.SetVideoFormatCallbacks(_formatCb, _cleanupCb);
            Player.SetVideoCallbacks(_lockCb, null, _displayCb);

            VlcCore.RegisterPlayer();
            _registered = true;
        }

        /// <summary>
        /// libvlc 建立/重建 vout 时调用: 给出源宽高, 由我们决定输出缓冲的尺寸与像素格式。
        ///
        /// ★ 这是阻止"竖屏被拉成横屏"的关键入口(2026-12-12): 固定 SetVideoFormat 只接受
        ///   一个尺寸, libvlc 会把源画面**拉伸**进去; format 回调让我们按源宽高比
        ///   把画面装进 480×480 的框(见 VideoPreviewPolicy.FitFrame), 画面本身不变形。
        ///   返回 1 = 一个平面(RV32 是紧凑打包格式)。
        /// </summary>
        private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height,
            ref uint pitches, ref uint lines)
        {
            if (_disposed) return 0;

            var (w, h) = VideoPreviewPolicy.FitFrame((int)width, (int)height);
            if (w <= 0 || h <= 0) return 0;

            var pitch = w * 4;
            var length = pitch * h;
            lock (_bufferLock)
            {
                // 同一尺寸(vout 反复协商)复用缓冲; 尺寸变了换新的, 旧的立刻释放。
                if (_buffer == IntPtr.Zero || _width != w || _height != h)
                {
                    FreeBufferLocked();
                    _buffer = Marshal.AllocHGlobal(length);
                }
                _width = w;
                _height = h;
                _pitch = pitch;
                _length = length;
            }

            var fourcc = new byte[] { (byte)'R', (byte)'V', (byte)'3', (byte)'2', 0 };
            Marshal.Copy(fourcc, 0, chroma, fourcc.Length);
            width = (uint)w;
            height = (uint)h;
            pitches = (uint)pitch;
            lines = (uint)h;
            return 1;
        }

        /// <summary>vout 关闭时 libvlc 会调这里: 释放当前缓冲。</summary>
        private void OnCleanup(ref IntPtr opaque)
        {
            lock (_bufferLock) FreeBufferLocked();
        }

        private void FreeBufferLocked()
        {
            if (_buffer == IntPtr.Zero) return;
            var old = _buffer;
            _buffer = IntPtr.Zero;
            _length = 0;
            try { Marshal.FreeHGlobal(old); } catch { }
        }

        private IntPtr OnLock(IntPtr opaque, IntPtr planes)
        {
            lock (_bufferLock)
            {
                if (_buffer == IntPtr.Zero) return IntPtr.Zero;
                // 告诉 libvlc 把这一帧写到这里。返回的也是同一块地址。
                Marshal.WriteIntPtr(planes, 0, _buffer);
                return _buffer;
            }
        }

        private void OnDisplay(IntPtr opaque, IntPtr picture)
        {
            if (_disposed) return;

            byte[] arr;
            int width, height, pitch;
            // 拷贝期间一直持锁: vout 重建时 OnFormat/OnCleanup 可能释放旧缓冲,
            // 不能让它们在半拷贝的状态下把内存还掉。
            lock (_bufferLock)
            {
                if (_buffer == IntPtr.Zero || _length <= 0) return;
                width = _width;
                height = _height;
                pitch = _pitch;

                if (!_pool.TryDequeue(out arr!) || arr.Length != _length)
                    arr = new byte[_length];

                try { Marshal.Copy(_buffer, arr, 0, _length); }
                catch { _pool.Enqueue(arr); return; }
            }

            Interlocked.Exchange(ref _framesSeen, 1);

            lock (_pendingLock)
            {
                if (_pending is { } stale) _pool.Enqueue(stale.Data);   // 上一帧还没被贴就丢掉(总是显示最新帧)
                _pending = (arr, width, height, pitch);
            }

            if (Interlocked.Exchange(ref _uiScheduled, 1) == 0)
                _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(PumpFrame));
        }

        /// <summary>
        /// UI 线程: 把最新一帧写进 WriteableBitmap。位图在**第一帧到达时**才按实际尺寸创建,
        /// 因为输出尺寸要等 libvlc 的 format 回调报出源宽高比后才能定(见 OnFormat)。
        /// ★ 预览画面的显示也由这里触发: 没有赶在起播时贴一张空位图, 用户不会看到"先空白再出帧"。
        /// </summary>
        private void PumpFrame()
        {
            Interlocked.Exchange(ref _uiScheduled, 0);

            (byte[] Data, int Width, int Height, int Pitch)? pending;
            lock (_pendingLock) { pending = _pending; _pending = null; }
            if (pending is not { } frame) return;

            if (!_disposed)
            {
                var recreate = _frame == null ||
                               _frame.PixelWidth != frame.Width ||
                               _frame.PixelHeight != frame.Height;
                if (recreate)
                    _frame = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);

                try { _frame!.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Data, frame.Pitch, 0); }
                catch { /* 拆解/换尺寸瞬间忽略 */ }

                // 第一帧或尺寸变化: 把位图交给卡片; 之后原地更新即可, 不必每帧通知。
                if (recreate)
                {
                    try { Target.OnPreviewStarted(_frame!); }
                    catch (Exception ex) { App.ReportError(ex); }
                }
            }
            _pool.Enqueue(frame.Data);
        }

        /// <summary>后台拆解: Stop/Dispose 会阻塞等待解码与 vout 线程, 不能占着 UI 线程。</summary>
        public void TeardownInBackground()
        {
            _disposed = true;
            var mp = Player;
            _ = Task.Run(() =>
            {
                try { mp.Stop(); } catch { }
                try { mp.Dispose(); } catch { }
                // Stop 通常会触发 OnCleanup 释放缓冲; 这里兜底(幂等), 防止 vout 没走到 cleanup。
                lock (_bufferLock) FreeBufferLocked();
                Unregister();
            });
        }

        private void Unregister()
        {
            if (!_registered) return;
            _registered = false;
            VlcCore.UnregisterPlayer();
        }
    }
}
