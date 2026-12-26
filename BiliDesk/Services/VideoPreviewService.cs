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
using BiliDesk.Services.Playback;

namespace BiliDesk.Services;

/// <summary>
/// 卡片预览的"显示面"。由 <see cref="VideoCard"/> 实现, 服务只负责驱动, 不直接碰卡片控件。
///
/// 为什么要这层接口: 服务是进程级单例, 若直接引用 VideoCard 会形成 Services → Views.Controls
/// 的反向依赖, 也让这个类没法脱离 WPF 单独理解。接口只用 <see cref="WriteableBitmap"/> 表达
/// "把哪块画面贴上去", 卡片自己决定贴到哪个 Image、什么时候淡入淡出。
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
/// 视频卡片"悬停自动播放预览"的进程级单例（libmpv 软件渲染 API）。
///
/// 为什么走 libmpv 软件渲染而不是在卡片里嵌原生视频窗口：
///   · 卡片墙是虚拟化滚动列表，原生子窗口吃不到 WPF 的圆角裁剪、层级与滚动节拍；
///   · 这里用 <c>MPV_RENDER_API_TYPE_SW</c>（见 <see cref="MpvRenderContext"/>）把解码后的画面
///     渲染到一块 BGR0 内存缓冲，再贴进普通 <see cref="WriteableBitmap"/>，天然参与裁剪/圆角/滚动；
///   · 预览是 360P 的小画面，每个会话独立一个无窗 mpv 实例（<c>vo=libmpv</c>、软解、
///     <c>aid=no</c> 不选音轨、<c>ao=null</c>），会话结束在后台 Stop/Dispose；同一时刻只有一个预览。
///
/// 并发与代次：
///   用户可能快速从 A 卡划到 B 卡，而 A 的取流还在路上；每次开始自增 token，每个 await 后比对
///   当前 token/目标卡，过期请求直接丢弃，绝不让 A 的流贴到 B 卡上。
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

    /// <summary>进程退出前收尾: 停掉预览并清缓存。</summary>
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
            // libmpv 引擎 + 渲染上下文初始化首次会加载 DLL 并初始化 mpv 核心，可能耗时数百毫秒：
            // 放到后台线程创建，避免悬停触发的第一下把 UI 线程卡住。
            var dispatcher = _dispatcher;
            session = await Task.Run(() => new PreviewSession(target, dispatcher));
            if (token != _token || !ReferenceEquals(_target, target))
            {
                session.TeardownInBackground();
                return;
            }
            _session = session;
            // 预览引擎/渲染在后台线程；Load 的选项/loadfile 也全异步下发，不能把原生调用留在 UI 上。
            var rc = await Task.Run(() => session.Load(MpvMediaSource.Progressive(url!)));
            if (rc < 0)
            {
                _session = null;
                session.TeardownInBackground();
                if (token == _token) target.OnPreviewFailed();
                return;
            }
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            if (ReferenceEquals(_session, session)) _session = null;
            session?.TeardownInBackground();
            if (token == _token) target.OnPreviewFailed();
            return;
        }

        // 起播请求发出后用户又移开/换卡: 这条作废。
        if (token != _token || !ReferenceEquals(_target, target))
        {
            if (ReferenceEquals(_session, session)) _session = null;
            session.TeardownInBackground();
            return;
        }

        StartLoopTimer();
    }

    private async Task<string?> ResolveUrlAsync(string bvid)
    {
        if (string.IsNullOrWhiteSpace(bvid)) return null;

        var nowTick = Environment.TickCount64;
        if (_urlCache.TryGetValue(bvid, out var cached) &&
            VideoPreviewPolicy.IsCacheFresh(nowTick, cached.CachedAt, VideoPreviewPolicy.UrlCacheMs))
            return cached.Url;

        // 列表接口不给 cid, 预览也只需要低清晰度(360P): 先取详情拿 cid, 再取流地址。
        // forceDash: 不能走播放器那条"≤720P 优先 durl"的近路 —— 长视频的 durl 是一个
        // 整段巨型 MP4, 远端 avformat 打开它首帧极慢; DASH 是 fMP4 分片, 从第一片就能起播。
        var (ok, _, detail) = await Svc.Api.GetVideoAsync(bvid);
        if (!ok || detail == null || detail.Cid <= 0) return null;

        var play = await Svc.Api.GetPlayUrlAsync(bvid, detail.Cid, qn: 16, forceDash: true);
        if (!play.ok || string.IsNullOrEmpty(play.url)) return null;

        SweepUrlCacheIfNeeded();
        _urlCache[bvid] = (play.url!, Environment.TickCount64);
        return play.url;
    }

    /// <summary>
    /// 缓存条目数越过水位时清一次: 先清过期的, 仍超上限再按最旧淘汰。
    /// 淘汰规则本身在 <see cref="VideoPreviewPolicy.PickEvictions"/>(纯函数, 有单测)。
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
    /// 拨 seek 而不是重建会话: 对已缓冲的分片是零网络开销, 也不会闪一下黑屏。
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

            var pos = session.Engine.Snapshot.TimePos;
            if (double.IsFinite(pos) && pos > 0 &&
                VideoPreviewPolicy.ShouldLoop((long)Math.Round(pos * 1000.0)))
                session.Engine.Seek(0, exact: true);
        }
        catch { /* 切流/拆解瞬间读快照可能抛, 忽略即可 */ }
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
    /// 一次预览: 一个无窗 mpv 引擎（vo=libmpv + 软渲染 SW）+ 一块 64 字节对齐的 BGR0 缓冲 + 一张 WriteableBitmap。
    /// 更新回调来自 mpv 线程，只唤醒后台渲染线程；渲染/读原生属性都在后台线程，
    /// UI 线程只把渲染好的前景缓冲贴进 WriteableBitmap（避免加载期等 mpv 核心锁卡死界面）。
    /// </summary>
    private sealed class PreviewSession
    {
        public IVideoPreviewTarget Target { get; }
        public MpvPlayerEngine Engine { get; }

        /// <summary>会话创建时刻(TickCount64), 供"最长存活时间"兜底。</summary>
        public long StartedAt { get; } = Environment.TickCount64;

        /// <summary>是否已经收到过至少一帧(用来判断"起播后一直没画面")。</summary>
        public bool HasFrame => Volatile.Read(ref _framesSeen) > 0;
        private int _framesSeen;

        private readonly Dispatcher _dispatcher;
        private MpvRenderContext? _render;

        // 帧缓冲走"后台渲染线程 + 双缓冲": 渲染/读 mpv 原生属性都在后台，
        // UI 线程只在有 ready 帧时把前景缓冲贴进 WriteableBitmap。
        // 之前直接在 UI 线程渲染/读属性，加载期等 mpv 核心锁会把整个界面卡死。
        private readonly AutoResetEvent _frameSignal = new(false);
        private readonly Thread _renderThread;
        private readonly object _frameGate = new();

        private IntPtr _rawA;
        private IntPtr _ptrA;
        private IntPtr _rawB;
        private IntPtr _ptrB;
        private IntPtr _frontPtr;
        private IntPtr _writePtr;
        private int _width;
        private int _height;
        private int _stride;
        private int _bufferSize;
        private int _frontSerial;
        private int _copiedSerial;

        private WriteableBitmap? _frame;
        private int _uiPumpQueued;
        private int _teardownStarted;
        private volatile bool _disposed;
        private bool _runtimeRegistered;

        public PreviewSession(IVideoPreviewTarget target, Dispatcher dispatcher)
        {
            Target = target;
            _dispatcher = dispatcher;

            Engine = new MpvPlayerEngine(new MpvEngineConfig
            {
                WindowHandle = IntPtr.Zero,
                HardwareDecoding = false,          // 360P 预览软解足够，且 SW 渲染本就要回读内存
                Vo = "libmpv",                     // render API 专用 VO（无原生窗口）
                Ao = "null",                       // 不建音频输出
                EnableCache = true,
                LogLevel = "no",
                ExtraOptions = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["aid"] = "no",                // 不选音轨（预览不需要声音，也不碰系统音量）
                },
            });
            try
            {
                _render = new MpvRenderContext(Engine.NativeHandle, OnRenderUpdate);
                PlayerRuntime.RegisterPlayer();
                _runtimeRegistered = true;
                _renderThread = new Thread(RenderLoop)
                {
                    IsBackground = true,
                    Name = "BiliDesk.PreviewRender"
                };
                _renderThread.Start();
            }
            catch
            {
                try { _render?.Dispose(); } catch { }
                _render = null;
                try { Engine.Dispose(); } catch { }
                throw;
            }
        }

        public int Load(MpvMediaSource source)
        {
            // 预览不需要音频；每次 Load 写全逐文件选项，覆盖引擎默认。
            return Engine.Load(source);
        }

        /// <summary>mpv 更新回调线程：只唤醒渲染线程，绝不在回调里调 render API 或碰 UI。</summary>
        private void OnRenderUpdate()
        {
            if (_disposed) return;
            try { _frameSignal.Set(); } catch { /* 拆解后事件已释放 */ }
        }

        /// <summary>
        /// 后台渲染线程：mpv 有新帧时才软件渲染进后台缓冲，再交换前后景指针并通知 UI 贴图。
        /// HasFrame / Render / GetPropertyInt64 都可能等 mpv 核心锁，必须与 UI 线程隔离。
        /// </summary>
        private void RenderLoop()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (!_disposed)
                {
                    try { _frameSignal.WaitOne(50); } catch { break; }
                    if (_disposed) break;

                    var render = _render;
                    if (render == null) break;
                    if (!render.HasFrame()) continue;

                    EnsureSurface();
                    IntPtr write;
                    int w, h, stride;
                    lock (_frameGate)
                    {
                        write = _writePtr;
                        w = _width;
                        h = _height;
                        stride = _stride;
                    }
                    if (write == IntPtr.Zero || w <= 0 || h <= 0) continue;
                    if (render.Render(write, w, h, stride) < 0) continue;

                    Interlocked.Exchange(ref _framesSeen, 1);
                    lock (_frameGate)
                    {
                        (_frontPtr, _writePtr) = (_writePtr, _frontPtr);
                        _frontSerial++;
                    }
                    QueueUiPump();

                    // 最多约 30fps：预览是"看个意思"，不需要把 UI/解码线程跑满。
                    var wait = 16 - (int)sw.ElapsedMilliseconds;
                    if (wait > 0)
                    {
                        try { Thread.Sleep(wait); } catch { break; }
                    }
                    sw.Restart();
                }
            }
            catch { /* 拆解/换流瞬间的异常不影响卡片 */ }
            finally
            {
                try { _render?.Dispose(); } catch { }
                _render = null;
                try { Engine.Stop(); } catch { }
                try { Engine.Dispose(); } catch { }
                IntPtr rawA, rawB;
                lock (_frameGate)
                {
                    rawA = _rawA;
                    rawB = _rawB;
                    _rawA = _rawB = _ptrA = _ptrB = _frontPtr = _writePtr = IntPtr.Zero;
                    _width = _height = _stride = _bufferSize = 0;
                    _frontSerial++;
                }
                if (rawA != IntPtr.Zero) { try { Marshal.FreeHGlobal(rawA); } catch { } }
                if (rawB != IntPtr.Zero) { try { Marshal.FreeHGlobal(rawB); } catch { } }
                if (_runtimeRegistered)
                {
                    _runtimeRegistered = false;
                    PlayerRuntime.UnregisterPlayer();
                }
            }
        }

        private void QueueUiPump()
        {
            if (_disposed) return;
            if (Interlocked.Exchange(ref _uiPumpQueued, 1) != 0) return;
            try
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(PumpFrame));
            }
            catch
            {
                Interlocked.Exchange(ref _uiPumpQueued, 0);
            }
        }

        /// <summary>UI 线程：把后台渲染好的最新一帧贴到 WriteableBitmap（只做一次内存拷贝）。</summary>
        private void PumpFrame()
        {
            Interlocked.Exchange(ref _uiPumpQueued, 0);
            if (_disposed) return;
            WriteableBitmap? created = null;
            lock (_frameGate)
            {
                if (_frontPtr == IntPtr.Zero || _frontSerial == _copiedSerial ||
                    _width <= 0 || _height <= 0) return;
                var w = _width;
                var h = _height;
                var stride = _stride;
                var recreate = _frame == null || _frame.PixelWidth != w || _frame.PixelHeight != h;
                if (recreate)
                {
                    _frame = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                    created = _frame;
                }
                try
                {
                    _frame!.WritePixels(new Int32Rect(0, 0, w, h), _frontPtr, stride * h, stride);
                }
                catch { return; /* 拆解/换尺寸瞬间忽略 */ }
                _copiedSerial = _frontSerial;
            }
            if (created != null)
            {
                try { Target.OnPreviewStarted(created); }
                catch (Exception ex) { App.ReportError(ex); }
            }
        }

        /// <summary>
        /// 按源显示宽高比（考虑旋转）决定 SW 渲染目标尺寸，并分配 64 字节对齐的双份 BGR0 缓冲。
        /// 只在后台渲染线程调用（GetPropertyInt64 可能等 mpv 核心锁）。
        /// </summary>
        private void EnsureSurface()
        {
            long dw = 0, dh = 0, rot = 0;
            try
            {
                dw = Engine.GetPropertyInt64("video-params/dw") ?? 0;
                dh = Engine.GetPropertyInt64("video-params/dh") ?? 0;
                if (dw <= 0 || dh <= 0)
                {
                    dw = Engine.GetPropertyInt64("video-params/w") ?? 0;
                    dh = Engine.GetPropertyInt64("video-params/h") ?? 0;
                }
                rot = Engine.GetPropertyInt64("video-params/rotate") ?? 0;
            }
            catch { }
            if (rot % 180 != 0) (dw, dh) = (dh, dw);

            var (w, h) = VideoPreviewPolicy.FitFrame(
                (int)Math.Clamp(dw, 0, int.MaxValue), (int)Math.Clamp(dh, 0, int.MaxValue));
            if (w <= 0 || h <= 0) { w = 480; h = 270; }

            var stride = (w * 4 + 63) & ~63;
            var size = stride * h;
            if (_ptrA != IntPtr.Zero && size == _bufferSize && w == _width && h == _height) return;

            var rawA = Marshal.AllocHGlobal(size + 63);
            var rawB = Marshal.AllocHGlobal(size + 63);
            var ptrA = new IntPtr(((long)rawA.ToInt64() + 63) & ~63L);
            var ptrB = new IntPtr(((long)rawB.ToInt64() + 63) & ~63L);
            IntPtr oldA, oldB;
            lock (_frameGate)
            {
                oldA = _rawA;
                oldB = _rawB;
                _rawA = rawA;
                _ptrA = ptrA;
                _rawB = rawB;
                _ptrB = ptrB;
                _writePtr = ptrB;
                _frontPtr = ptrA;
                _width = w;
                _height = h;
                _stride = stride;
                _bufferSize = size;
                _frontSerial++;
            }
            if (oldA != IntPtr.Zero) { try { Marshal.FreeHGlobal(oldA); } catch { } }
            if (oldB != IntPtr.Zero) { try { Marshal.FreeHGlobal(oldB); } catch { } }
        }

        /// <summary>后台拆解：唤醒渲染线程，由渲染线程按生命周期约定自己释放 render/engine/缓冲。</summary>
        public void TeardownInBackground()
        {
            if (Interlocked.Exchange(ref _teardownStarted, 1) != 0) return;
            _disposed = true;
            try { _frameSignal.Set(); } catch { }
        }
    }
}
