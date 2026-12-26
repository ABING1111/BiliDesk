using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace BiliDesk.Services.Playback;

/// <summary>
/// libmpv 播放引擎。
///
/// 职责边界：
///   · 只认 <see cref="MpvMediaSource"/>（媒体源形态）+ 传输控制（load/play/pause/seek/rate/volume/track/stop）；
///   · 不认识 bvid、API、WPF —— 可脱离 UI 直接驱动；
///   · 状态通过属性观察汇聚成 <see cref="Snapshot"/>，事件在内部事件线程上触发（订阅者负责切回 UI 线程）。
///
/// 线程模型（重要）：
///   · libmpv 的同步 get/set/command 都会拿 playback core 的 dispatch 锁，耗时不封顶；
///     本类所有公开控制方法只做 **非阻塞异步入队**，绝不在 UI 线程执行同步原生调用。
///   · `loadfile` 前的逐文件 options 写入必须保序：这里逐条发 mpv_set_property_async，
///     收到上一条 MPV_EVENT_SET_PROPERTY_REPLY 才发下一条，全部完成后再发 loadfile async。
///   · 音量/静音/倍速/暂停/滤镜（af）做“每个属性同时最多一条在飞、只保留最新值”的合并，
///     避免拖动滑块时把异步请求/事件环刷满；选音轨（Disable→Select）单独保序队列。
///   · estimated-frame-number / track-list 用 mpv_get_property_async 在事件线程收回复，
///     事件线程不再做任何同步 mpv_get_property；UI 读 <see cref="Snapshot"/> 永远是纯内存操作。
///   · Dispose 走 quit → 等事件线程收到 SHUTDOWN 自然退出 → 才销毁 ctx（只在后台线程调用）；
///     用 Interlocked 保证只执行一次。
/// </summary>
public sealed class MpvPlayerEngine : IDisposable
{
    private const ulong ReplyPropBase = 0x1000_0000_0000_0000UL;
    private const ulong ReplyLoadOptBase = 0x2000_0000_0000_0000UL;
    private const ulong ReplyLoadCmdBase = 0x3000_0000_0000_0000UL;
    private const ulong ReplyStopBase = 0x4000_0000_0000_0000UL;
    private const ulong ReplyAidBase = 0x5000_0000_0000_0000UL;
    private const ulong ReplyFrameToken = 0x6000_0000_0000_0001UL;
    private const ulong ReplyTracksToken = 0x6000_0000_0000_0002UL;
    private const ulong ReplyMask = 0xF000_0000_0000_0000UL;

    /// <summary>开始新文件时清掉的"每个文件一组"的属性（音量/静音/速度等全局属性保留）。</summary>
    private static readonly string[] PerFileProps =
    {
        "time-pos", "duration", "paused-for-cache", "eof-reached", "estimated-frame-number",
        "track-list/count", "container-fps", "estimated-vf-fps", "aid",
        "video-codec", "audio-codec-name", "hwdec-current", "current-vo",
    };

    private const int FrameSampleIntervalMs = 500;

    private readonly object _gate = new();
    private readonly Dictionary<string, object?> _props = new(StringComparer.Ordinal);
    private readonly List<string> _optionFailures = new();

    private IntPtr _ctx;
    private readonly MpvEngineConfig _config;
    private Thread? _eventThread;
    private volatile bool _stop;
    private volatile bool _disposed;
    private int _disposeOnce;

    private bool _fileLoaded;
    private bool _fileEnded;
    private int _endReason = -1;
    private int _endError;
    private string? _lastError;

    /// <summary>缓存音轨 ID（只由事件线程在异步 track-list 回复里写）。</summary>
    private int[] _audioTrackIds = Array.Empty<int>();

    // ---- 异步属性（合并：同时最多一条在飞，只保留最新值）
    private readonly object _propGate = new();
    private readonly Dictionary<ulong, (string Name, string Value)> _propTokens = new();
    private readonly Dictionary<string, string> _propInFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _propDesired = new(StringComparer.Ordinal);

    // ---- 音轨选择保序队列（SoftReset 的 Disable→Select 不能被合并丢掉）
    private readonly object _aidGate = new();
    private readonly Queue<string> _aidQueue = new();
    private ulong _aidInFlightToken;

    // ---- loadfile 批次（逐文件选项按回复串行，再发 loadfile）
    private readonly object _opGate = new();
    private sealed class LoadOp
    {
        public readonly List<(string Name, string Value)> Options;
        public readonly string Url;
        public LoadOp(List<(string Name, string Value)> options, string url)
        {
            Options = options;
            Url = url;
        }
    }
    private LoadOp? _latestLoad;
    private LoadOp? _activeLoad;
    private int _activeLoadIndex;
    private ulong _activeLoadToken;
    private bool _activeLoadWaitingCommand;
    private ulong _stopInFlightToken;
    private bool _stopRequested;

    private long _nextSeq;

    // ---- 异步只读采样（仅事件线程调度/接收）
    private bool _frameRequestInFlight;
    private long _lastFrameRequestTick;
    private bool _trackRequestInFlight;

    /// <summary>初始化时被 mpv 拒绝的选项（诊断用；正常情况下为空）。</summary>
    public IReadOnlyList<string> OptionFailures
    {
        get { lock (_gate) return _optionFailures.ToArray(); }
    }

    /// <summary>异步控制/加载失败（只用于日志诊断；在 mpv 事件线程触发）。</summary>
    public event Action<string>? OperationFailed;

    /// <summary>每次观察到属性变化（含 time-pos 高频变化）都会触发。</summary>
    public event Action<MpvPlaybackSnapshot>? SnapshotChanged;

    /// <summary>文件加载完成（FILE_LOADED）。</summary>
    public event Action? FileLoaded;

    /// <summary>文件结束（EOF / stop / quit / error / redirect），带原因与错误文本。</summary>
    public event Action<MpvEndFileInfo>? EndFile;

    /// <summary>起播或 seek / 解除暂停后恢复播放（PLAYBACK_RESTART）。</summary>
    public event Action? PlaybackRestart;

    /// <summary>视频输出重新配置（VIDEO_RECONFIG：分辨率/像素格式/滤镜变化或 vout 重建）。</summary>
    public event Action? VideoReconfig;

    /// <summary>mpv 日志（仅在 <see cref="MpvEngineConfig.LogLevel"/> 非 no 时有输出）。</summary>
    public event Action<string>? LogLine;

    public MpvPlayerEngine(MpvEngineConfig? config = null)
    {
        _config = config ?? new MpvEngineConfig();
        _ctx = MpvNative.mpv_create();
        if (_ctx == IntPtr.Zero)
            throw new InvalidOperationException("libmpv 初始化失败：mpv_create 返回空句柄（libmpv-2.dll 是否随程序一起发布？）");

        try
        {
            foreach (var kv in MpvOptionsBuilder.BuildOptions(_config))
            {
                var rc = MpvNative.SetOptionString(_ctx, kv.Key, kv.Value);
                if (rc < 0) _optionFailures.Add($"{kv.Key}={kv.Value}: {MpvNative.ErrorString(rc)}");
            }

            var logLevel = MpvOptionsBuilder.NormalizeLogLevel(_config.LogLevel);
            MpvNative.RequestLogMessages(_ctx, logLevel);

            var irc = MpvNative.mpv_initialize(_ctx);
            if (irc < 0)
                throw new InvalidOperationException($"libmpv 初始化失败：{MpvNative.ErrorString(irc)}");

            foreach (var (name, format) in MpvOptionsBuilder.ObservedProperties)
            {
                var rc = MpvNative.mpv_observe_property(_ctx, 0, name, format);
                if (rc < 0) _optionFailures.Add($"observe {name}: {MpvNative.ErrorString(rc)}");
            }

            _eventThread = new Thread(EventLoop)
            {
                IsBackground = true,
                Name = "BiliDesk.MpvEvents",
            };
            _eventThread.Start();
        }
        catch
        {
            try { MpvNative.TerminateDestroy(_ctx); } catch { }
            _ctx = IntPtr.Zero;
            throw;
        }
    }

    /// <summary>底层 mpv_handle（仅程序集内使用：如 <see cref="MpvRenderContext"/> 在加载前挂渲染上下文）。</summary>
    internal IntPtr NativeHandle => _ctx;

    /// <summary>当前播放状态快照（线程安全，返回副本）。只读内存缓存，不调原生接口 —— 可在 UI 线程任意调用。</summary>
    public MpvPlaybackSnapshot Snapshot
    {
        get
        {
            MpvPlaybackSnapshot snap;
            lock (_gate) snap = BuildSnapshotLocked();
            return snap;
        }
    }

    /// <summary>
    /// 直接读 mpv 的 estimated-frame-number。
    /// 只能在后台线程调用（会等 mpv 核心锁）；UI 一律读 <see cref="Snapshot"/> /
    /// 引擎内部异步采样写入的缓存值，绝不走这里。
    /// </summary>
    public long ReadEstimatedFrameNumber()
    {
        var ctx = _ctx;
        if (_disposed || ctx == IntPtr.Zero) return -1;
        return MpvNative.GetPropertyInt64(ctx, "estimated-frame-number", MpvFormat.Int64, out var frames) >= 0
            ? frames : -1;
    }

    // ---------------------------------------------------------------- 控制（全部非阻塞）

    private bool CanSubmit => !_disposed && !_stop && _ctx != IntPtr.Zero;

    private void ReportFailure(string message)
    {
        try { OperationFailed?.Invoke(message); } catch { /* 诊断失败不能打死事件线程 */ }
    }

    /// <summary>
    /// 加载媒体并开始播放；<paramref name="startSeconds"/> &gt; 0 时作为 mpv 文件级 start 选项生效。
    ///
    /// 返回 0 = 已接受（选项链与 loadfile 异步排入）；&lt;0 = 引擎已关闭/参数无效，未入队。
    /// 真正的 mpv 错误通过 <see cref="OperationFailed"/> / OptionFailures 上报。
    /// 逐文件选项与 loadfile 的严格顺序由内部异步回复链保证（不能简单并发 Task.Run）。
    /// </summary>
    public int Load(MpvMediaSource source, double startSeconds = 0, string? referrer = null,
        IReadOnlyDictionary<string, string>? extraOptions = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!CanSubmit) return -1;

        var perFile = MpvOptionsBuilder.BuildPerFileOptions(source, startSeconds);
        var audioFiles = perFile.TryGetValue("audio-files", out var af) ? af : "";
        var startArg = perFile.TryGetValue("start", out var st) ? st : "none";
        var referrerArg = string.IsNullOrWhiteSpace(referrer) ? MpvOptionsBuilder.DefaultReferrer : referrer!;

        // 顺序固定：audio-files -> start -> referrer -> 逐文件额外 options（含 hwdec/缓存参数）-> loadfile。
        var options = new List<(string, string)>(8)
        {
            ("options/audio-files", audioFiles),
            ("options/start", startArg),
            ("referrer", referrerArg),
        };
        if (extraOptions != null)
        {
            foreach (var kv in extraOptions)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                options.Add(("options/" + kv.Key, kv.Value ?? ""));
            }
        }

        lock (_opGate)
        {
            if (_disposed || _stop) return -1;
            _latestLoad = new LoadOp(options, source.VideoUrl);
            // 紧接着 Load 之前的旧暂停意图作废：新文件按正常起播。
            lock (_propGate)
            {
                _propDesired.Remove("pause");
            }
            if (_activeLoad != null || _stopInFlightToken != 0) return 0;
            StartNextLoadLocked();
        }
        return 0;
    }

    /// <summary>只能在持有 _opGate 时调用。</summary>
    private void StartNextLoadLocked()
    {
        var next = _latestLoad;
        _latestLoad = null;
        if (next == null)
        {
            _activeLoad = null;
            _activeLoadWaitingCommand = false;
            _activeLoadToken = 0;
            return;
        }
        _activeLoad = next;
        _activeLoadIndex = 0;
        _activeLoadWaitingCommand = false;
        IssueNextLoadStepLocked();
    }

    private void IssueNextLoadStepLocked()
    {
        var ctx = _ctx;
        var act = _activeLoad;
        if (act == null || _disposed || _stop || ctx == IntPtr.Zero)
        {
            _activeLoad = null;
            return;
        }

        while (_activeLoadIndex < act.Options.Count)
        {
            var (name, value) = act.Options[_activeLoadIndex];
            var token = ReplyLoadOptBase + (ulong)Interlocked.Increment(ref _nextSeq);
            _activeLoadToken = token;
            _activeLoadWaitingCommand = false;
            var rc = MpvNative.SetPropertyStringAsync(ctx, token, name, value);
            if (rc >= 0) return;
            ReportFailure($"[mpv] options 写入入队失败 {name}: {MpvNative.ErrorString(rc)}");
            _activeLoadIndex++;
        }

        // 全部选项已确认生效：最后才发 loadfile（默认 replace，不需要先同步 stop）。
        var cmdToken = ReplyLoadCmdBase + (ulong)Interlocked.Increment(ref _nextSeq);
        _activeLoadToken = cmdToken;
        _activeLoadWaitingCommand = true;
        var crc = MpvNative.CommandAsync(ctx, cmdToken, "loadfile", act.Url);
        if (crc < 0)
        {
            ReportFailure($"[mpv] loadfile 入队失败 rc={crc} kind={act.Url}");
            _activeLoad = null;
            _activeLoadWaitingCommand = false;
            _activeLoadToken = 0;
            if (_latestLoad != null) StartNextLoadLocked();
            else if (_stopRequested) IssueStopLocked();
            else if (_stopInFlightToken != 0 && _latestLoad != null) StartNextLoadLocked();
        }
    }

    private void HandleLoadSetReply(ulong token, int error)
    {
        lock (_opGate)
        {
            var act = _activeLoad;
            if (act == null || _activeLoadWaitingCommand || _activeLoadToken != token) return;
            if (error < 0)
                ReportFailure($"[mpv] options 写入失败 {act.Options[_activeLoadIndex].Name}: {MpvNative.ErrorString(error)}");
            if (_latestLoad != null)
            {
                // 新的 Load 取代旧批次：丢掉旧批次剩余选项，立刻开始最新一条。
                StartNextLoadLocked();
                return;
            }
            if (_stopRequested)
            {
                _activeLoad = null;
                _activeLoadToken = 0;
                IssueStopLocked();
                return;
            }
            _activeLoadIndex++;
            IssueNextLoadStepLocked();
        }
    }

    private void HandleLoadCommandReply(ulong token, int error)
    {
        lock (_opGate)
        {
            if (_activeLoad == null || _activeLoadWaitingCommand == false || _activeLoadToken != token) return;
            if (error < 0) ReportFailure($"[mpv] loadfile 执行失败: {MpvNative.ErrorString(error)}");
            _activeLoad = null;
            _activeLoadWaitingCommand = false;
            _activeLoadToken = 0;
            if (_latestLoad != null) StartNextLoadLocked();
            else if (_stopRequested) IssueStopLocked();
        }
    }

    private void HandleStopReply(ulong token, int error)
    {
        lock (_opGate)
        {
            if (_stopInFlightToken != token) return;
            if (error < 0 && !_stop) ReportFailure($"[mpv] stop 执行失败: {MpvNative.ErrorString(error)}");
            _stopInFlightToken = 0;
            if (_latestLoad != null) StartNextLoadLocked();
            else if (_stopRequested) IssueStopLocked();
        }
    }

    private void IssueStopLocked()
    {
        var ctx = _ctx;
        if (_disposed || _stop || ctx == IntPtr.Zero)
        {
            _stopRequested = false;
            return;
        }
        _stopRequested = false;
        var token = ReplyStopBase + (ulong)Interlocked.Increment(ref _nextSeq);
        _stopInFlightToken = token;
        var rc = MpvNative.CommandAsync(ctx, token, "stop");
        if (rc < 0)
        {
            _stopInFlightToken = 0;
            ReportFailure($"[mpv] stop 入队失败 rc={rc}");
            if (_latestLoad != null) StartNextLoadLocked();
        }
    }

    public int Play() => SetPause(false);

    public int Pause() => SetPause(true);

    public int SetPause(bool paused) => SetPropertyQueued("pause", paused ? "yes" : "no");

    /// <summary>跳转。exact=true（默认）精确到帧；false 只落到关键帧。</summary>
    public int Seek(double seconds, bool exact = true)
        => CommandFireAndForget("seek",
            seconds.ToString("0.###", CultureInfo.InvariantCulture),
            exact ? "absolute+exact" : "absolute+keyframes");

    public int SetSpeed(double rate)
        => SetPropertyQueued("speed", rate.ToString("0.###", CultureInfo.InvariantCulture));

    /// <summary>音量 0–100（与现有设置 PlayerVolume 同口径）。</summary>
    public int SetVolume(double volume)
        => SetPropertyQueued("volume", volume.ToString("0.###", CultureInfo.InvariantCulture));

    public int SetMute(bool mute) => SetPropertyQueued("mute", mute ? "yes" : "no");

    /// <summary>音量均衡(响度归一化)实时开关。异步写 af，旧值不阻塞 UI。</summary>
    public int SetVolumeNormalization(bool enabled) =>
        SetPropertyQueued("af", enabled ? MpvOptionsBuilder.VolumeNormalizationFilter : "");

    /// <summary>选择音轨："auto"/"no"/track id。Disable→Select 连续调用按调用顺序保序下发。</summary>
    public int SetAudioTrack(string track)
    {
        if (!CanSubmit) return -1;
        var wire = string.IsNullOrWhiteSpace(track) ? "auto" : track.Trim();
        lock (_aidGate)
        {
            _aidQueue.Enqueue(wire);
            if (_aidInFlightToken == 0) IssueNextAidLocked();
        }
        return 0;
    }

    private void IssueNextAidLocked()
    {
        var ctx = _ctx;
        if (_disposed || _stop || ctx == IntPtr.Zero)
        {
            _aidQueue.Clear();
            _aidInFlightToken = 0;
            return;
        }
        if (_aidQueue.Count == 0)
        {
            _aidInFlightToken = 0;
            return;
        }
        var value = _aidQueue.Dequeue();
        var token = ReplyAidBase + (ulong)Interlocked.Increment(ref _nextSeq);
        _aidInFlightToken = token;
        var rc = MpvNative.SetPropertyStringAsync(ctx, token, "aid", value);
        if (rc >= 0) return;
        _aidInFlightToken = 0;
        // 单条入队失败不拦后续（例如 aid=no 在纯视频文件上不可用）
        if (!string.Equals(value, "no", StringComparison.OrdinalIgnoreCase))
            ReportFailure($"[mpv] aid 写入入队失败 value={value}: {MpvNative.ErrorString(rc)}");
        IssueNextAidLocked();
    }

    private void HandleAidReply(ulong token, int error)
    {
        lock (_aidGate)
        {
            if (_aidInFlightToken != token) return;
            _aidInFlightToken = 0;
            if (error < 0 && !_stop) ReportFailure($"[mpv] aid 写入失败: {MpvNative.ErrorString(error)}");
            IssueNextAidLocked();
        }
    }

    /// <summary>合并异步写一个属性：同时最多一条在飞，期间的新值只保留最新，回复后补发最新值。</summary>
    private int SetPropertyQueued(string name, string value)
    {
        if (!CanSubmit) return -1;
        string? fail = null;
        int rc;
        lock (_propGate)
        {
            if (_disposed) return -1;
            _propDesired[name] = value;
            if (_propInFlight.ContainsKey(name)) return 0;
            rc = IssuePropLocked(name, value);
            if (rc < 0) fail = $"[mpv] {name} 写入入队失败: {MpvNative.ErrorString(rc)}";
        }
        if (fail != null) ReportFailure(fail);
        return rc;
    }

    /// <summary>持有 _propGate 时调用；ctx 函数内异步调用立即返回。</summary>
    private int IssuePropLocked(string name, string value)
    {
        var ctx = _ctx;
        if (_disposed || _stop || ctx == IntPtr.Zero) return -1;
        var token = ReplyPropBase + (ulong)Interlocked.Increment(ref _nextSeq);
        _propInFlight[name] = value;
        _propTokens[token] = (name, value);
        var rc = MpvNative.SetPropertyStringAsync(ctx, token, name, value);
        if (rc < 0)
        {
            _propInFlight.Remove(name);
            _propTokens.Remove(token);
        }
        return rc;
    }

    private void HandlePropReply(ulong token, int error)
    {
        string? fail = null;
        lock (_propGate)
        {
            if (!_propTokens.Remove(token, out var info)) return;
            var name = info.Name;
            if (error < 0)
            {
                // 播放/idle 期间个别属性不可用属正常（如纯视频的 audio 相关），仅记录非暂停/音量类异常
                fail = $"[mpv] {name} 写入失败: {MpvNative.ErrorString(error)}";
            }
            if (_propDesired.TryGetValue(name, out var desired) &&
                !string.Equals(desired, info.Value, StringComparison.Ordinal))
            {
                // 仍有更新值在排队：继续发最新值（保持该属性在飞状态）
                var nextToken = ReplyPropBase + (ulong)Interlocked.Increment(ref _nextSeq);
                _propInFlight[name] = desired;
                _propTokens[nextToken] = (name, desired);
                var ctx = _ctx;
                var rc = ctx == IntPtr.Zero || _disposed || _stop
                    ? -1
                    : MpvNative.SetPropertyStringAsync(ctx, nextToken, name, desired);
                if (rc < 0)
                {
                    _propInFlight.Remove(name);
                    _propTokens.Remove(nextToken);
                    _propDesired.Remove(name);
                    fail ??= $"[mpv] {name} 补发入队失败 rc={rc}";
                }
            }
            else
            {
                _propInFlight.Remove(name);
                _propDesired.Remove(name);
            }
        }
        if (fail != null && error < 0) ReportFailure(fail);
    }

    private int CommandFireAndForget(params string[] args)
    {
        if (!CanSubmit) return -1;
        return MpvNative.CommandAsync(_ctx, 0, args);
    }

    /// <summary>停止并卸载当前文件（异步 stop 命令；也会取消还没开始的最新 Load 批次）。</summary>
    public int Stop()
    {
        if (!CanSubmit) return -1;
        lock (_opGate)
        {
            if (_disposed || _stop) return -1;
            _latestLoad = null;
            _stopRequested = true;
            if (_activeLoad != null)
            {
                // 等当前这条异步回复回来后立刻转入 stop（不阻塞调用方）
                return 0;
            }
            if (_stopInFlightToken == 0) IssueStopLocked();
        }
        return 0;
    }

    /// <summary>透传任意 mpv 命令（异步、不保证与其它异步调用的全局顺序；仅留给罕见诊断操作）。</summary>
    public int Command(params string[] args) => CommandFireAndForget(args);

    // ---------------------------------------------------------------- 直接读属性（仅后台线程/渲染线程，绝不在 UI 调用）

    public string? GetPropertyString(string name) => IsUsable ? MpvNative.GetPropertyString(_ctx, name) : null;

    public double? GetPropertyDouble(string name)
    {
        if (!IsUsable) return null;
        return MpvNative.GetPropertyDouble(_ctx, name, MpvFormat.Double, out var v) >= 0 ? v : null;
    }

    public long? GetPropertyInt64(string name)
    {
        if (!IsUsable) return null;
        return MpvNative.GetPropertyInt64(_ctx, name, MpvFormat.Int64, out var v) >= 0 ? v : null;
    }

    public bool? GetPropertyFlag(string name)
    {
        if (!IsUsable) return null;
        return MpvNative.GetPropertyFlag(_ctx, name, MpvFormat.Flag, out var v) >= 0 ? v != 0 : null;
    }

    /// <summary>
    /// 同步读取 track-list（会拿 mpv 核心锁，只能在后台线程低频调用；UI/事件线程一律用异步观察快照）。
    /// </summary>
    public IReadOnlyList<MpvTrackInfo> GetTracks()
    {
        var ctx = _ctx;
        if (!IsUsable || ctx == IntPtr.Zero) return Array.Empty<MpvTrackInfo>();
        if (MpvNative.GetPropertyInt64(ctx, "track-list/count", MpvFormat.Int64, out var count) < 0 || count <= 0)
            return Array.Empty<MpvTrackInfo>();
        var n = (int)Math.Min(count, 64);
        var list = new List<MpvTrackInfo>(n);
        for (long i = 0; i < n; i++)
        {
            var prefix = "track-list/" + i.ToString(CultureInfo.InvariantCulture);
            var type = GetPropertyStringFor(ctx, prefix + "/type");
            if (string.IsNullOrEmpty(type)) continue;
            MpvNative.GetPropertyInt64(ctx, prefix + "/id", MpvFormat.Int64, out var id);
            MpvNative.GetPropertyFlag(ctx, prefix + "/selected", MpvFormat.Flag, out var selected);
            var selectedBool = selected != 0;
            list.Add(new MpvTrackInfo((int)id, type!, GetPropertyStringFor(ctx, prefix + "/title"),
                GetPropertyStringFor(ctx, prefix + "/lang"), selectedBool));
        }
        return list;
    }

    private static string? GetPropertyStringFor(IntPtr ctx, string name)
    {
        try { return MpvNative.GetPropertyString(ctx, name); }
        catch { return null; }
    }

    // ---------------------------------------------------------------- 异步只读采样（事件线程调度，绝不阻塞）

    private void RequestFrameNumberAsync()
    {
        if (_disposed || _stop || _frameRequestInFlight) return;
        var ctx = _ctx;
        if (ctx == IntPtr.Zero) return;
        _frameRequestInFlight = true;
        var rc = MpvNative.GetPropertyAsync(ctx, ReplyFrameToken, "estimated-frame-number", MpvFormat.Int64);
        if (rc < 0) _frameRequestInFlight = false;
    }

    private void RequestTrackListAsync()
    {
        if (_disposed || _stop || _trackRequestInFlight) return;
        var ctx = _ctx;
        if (ctx == IntPtr.Zero) return;
        _trackRequestInFlight = true;
        var rc = MpvNative.GetPropertyAsync(ctx, ReplyTracksToken, "track-list", MpvFormat.Node);
        if (rc < 0) _trackRequestInFlight = false;
    }

    private void HandleGetPropertyReply(MpvEvent ev)
    {
        if (ev.ReplyUserdata == ReplyFrameToken)
        {
            _frameRequestInFlight = false;
            if (ev.Error < 0 || ev.Data == IntPtr.Zero) return;
            try
            {
                var ep = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);
                if (ep.Format == MpvFormat.Int64 && ep.Data != IntPtr.Zero)
                {
                    var frames = Marshal.ReadInt64(ep.Data);
                    lock (_gate) _props["estimated-frame-number"] = frames;
                }
            }
            catch { /* 回复格式异常不影响播放 */ }
            return;
        }
        if (ev.ReplyUserdata == ReplyTracksToken)
        {
            _trackRequestInFlight = false;
            if (ev.Error < 0 || ev.Data == IntPtr.Zero) return;
            try
            {
                var ep = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);
                if (ep.Format == MpvFormat.Node && ep.Data != IntPtr.Zero)
                {
                    var ids = ParseAudioTrackIds(ep.Data);
                    lock (_gate) _audioTrackIds = ids;
                }
            }
            catch { /* 解析失败保留上一次缓存 */ }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvNode
    {
        public IntPtr Data;
        public MpvFormat Format;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvNodeList
    {
        public int Count;
        public IntPtr Values;
        public IntPtr Keys;
    }

    /// <summary>解析 MPV_FORMAT_NODE 的 track-list 数组，只取 audio 轨的 id。</summary>
    private static int[] ParseAudioTrackIds(IntPtr nodePtr)
    {
        var ids = new List<int>();
        var nodeSize = Marshal.SizeOf<MpvNode>();
        var root = Marshal.PtrToStructure<MpvNode>(nodePtr);
        if (root.Format != MpvFormat.NodeArray || root.Data == IntPtr.Zero) return Array.Empty<int>();
        var list = Marshal.PtrToStructure<MpvNodeList>(root.Data);
        for (var i = 0; i < list.Count; i++)
        {
            var item = Marshal.PtrToStructure<MpvNode>(list.Values + i * nodeSize);
            if (item.Format != MpvFormat.NodeMap || item.Data == IntPtr.Zero) continue;
            var map = Marshal.PtrToStructure<MpvNodeList>(item.Data);
            string? type = null;
            long id = -1;
            for (var j = 0; j < map.Count; j++)
            {
                var keyPtr = Marshal.ReadIntPtr(map.Keys, j * IntPtr.Size);
                var key = Marshal.PtrToStringUTF8(keyPtr) ?? "";
                var val = Marshal.PtrToStructure<MpvNode>(map.Values + j * nodeSize);
                if (key == "type" && val.Format == MpvFormat.String && val.Data != IntPtr.Zero)
                    type = Marshal.PtrToStringUTF8(val.Data);
                else if (key == "id" && val.Format == MpvFormat.Int64)
                    // mpv_node 的 union 内联存放 int64（Data 字段本身就是值，不是指向值的指针）。
                    id = val.Data.ToInt64();
            }
            if (string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase) && id >= 0)
                ids.Add((int)Math.Min(id, int.MaxValue));
        }
        return ids.Count == 0 ? Array.Empty<int>() : ids.ToArray();
    }

    // ---------------------------------------------------------------- 事件线程

    private bool IsUsable => !_disposed && _ctx != IntPtr.Zero;

    private void EventLoop()
    {
        var ctx = _ctx;
        while (!_stop && ctx != IntPtr.Zero)
        {
            IntPtr ptr;
            try { ptr = MpvNative.mpv_wait_event(ctx, 0.05); }
            catch { break; }
            if (_stop) break;
            if (ptr == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<MpvEvent>(ptr);
            switch ((MpvEventId)ev.EventId)
            {
                case MpvEventId.None:
                    break;

                case MpvEventId.Shutdown:
                    _stop = true;
                    break;

                case MpvEventId.LogMessage:
                {
                    var lm = Marshal.PtrToStructure<MpvEventLogMessage>(ev.Data);
                    var prefix = Marshal.PtrToStringUTF8(lm.Prefix) ?? "";
                    var level = Marshal.PtrToStringUTF8(lm.Level) ?? "";
                    var text = (Marshal.PtrToStringUTF8(lm.Text) ?? "").TrimEnd('\n');
                    var line = $"{prefix}/{level}: {text}";
                    var log = LogLine;
                    if (log != null) SafeInvoke(() => log(line));
                    break;
                }

                case MpvEventId.SetPropertyReply:
                    DispatchSetPropertyReply(ev.ReplyUserdata, ev.Error);
                    break;

                case MpvEventId.GetPropertyReply:
                    HandleGetPropertyReply(ev);
                    break;

                case MpvEventId.CommandReply:
                    if (ev.ReplyUserdata == 0)
                    {
                        if (ev.Error < 0 && !_stop) ReportFailure($"[mpv] command failed: {MpvNative.ErrorString(ev.Error)}");
                    }
                    else if ((ev.ReplyUserdata & ReplyMask) == ReplyLoadCmdBase)
                        HandleLoadCommandReply(ev.ReplyUserdata, ev.Error);
                    else if ((ev.ReplyUserdata & ReplyMask) == ReplyStopBase)
                        HandleStopReply(ev.ReplyUserdata, ev.Error);
                    break;

                case MpvEventId.StartFile:
                    lock (_gate)
                    {
                        _fileLoaded = false;
                        _fileEnded = false;
                        _endReason = -1;
                        _endError = 0;
                        _lastError = null;
                        _audioTrackIds = Array.Empty<int>();
                        foreach (var key in PerFileProps) _props.Remove(key);
                    }
                    _trackRequestInFlight = false;
                    _frameRequestInFlight = false;
                    break;

                case MpvEventId.FileLoaded:
                    lock (_gate) { _fileLoaded = true; }
                    RequestTrackListAsync();
                    RequestFrameNumberAsync();
                    RaiseStateChanged(() => FileLoaded?.Invoke());
                    break;

                case MpvEventId.EndFile:
                {
                    var ef = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                    var errorText = ef.Reason == MpvEndReason.Error ? MpvNative.ErrorString(ef.Error) : null;
                    lock (_gate)
                    {
                        _fileEnded = true;
                        _endReason = ef.Reason;
                        _endError = ef.Error;
                        _lastError = errorText;
                    }
                    var info = new MpvEndFileInfo(ef.Reason, ef.Error, MpvEndReason.Describe(ef.Reason), errorText);
                    RaiseStateChanged(() => EndFile?.Invoke(info));
                    break;
                }

                case MpvEventId.PlaybackRestart:
                    RequestTrackListAsync();
                    RequestFrameNumberAsync();
                    RaiseStateChanged(() => PlaybackRestart?.Invoke());
                    break;

                case MpvEventId.VideoReconfig:
                    RaiseStateChanged(() => VideoReconfig?.Invoke());
                    break;

                case MpvEventId.PropertyChange:
                    if (HandleProperty(ev.Data, out var changed))
                    {
                        if (changed is "track-list/count" or "aid" or "current-ao" or "audio-codec-name")
                            RequestTrackListAsync();
                        if (changed == "time-pos")
                        {
                            var now = Environment.TickCount64;
                            if (now - _lastFrameRequestTick >= FrameSampleIntervalMs)
                            {
                                _lastFrameRequestTick = now;
                                bool loaded;
                                lock (_gate) loaded = _fileLoaded;
                                if (loaded) RequestFrameNumberAsync();
                            }
                        }
                        var handler = SnapshotChanged;
                        if (handler != null)
                        {
                            var snapshot = Snapshot;
                            SafeInvoke(() => handler(snapshot));
                        }
                    }
                    break;
            }
        }
        // 事件线程退出前不再碰 ctx（销毁由 Dispose 在 Join 之后执行）。
    }

    private void DispatchSetPropertyReply(ulong token, int error)
    {
        switch (token & ReplyMask)
        {
            case ReplyPropBase:
                HandlePropReply(token, error);
                break;
            case ReplyLoadOptBase:
                HandleLoadSetReply(token, error);
                break;
            case ReplyAidBase:
                HandleAidReply(token, error);
                break;
        }
    }

    /// <summary>先触发具体事件（FileLoaded/EndFile/PlaybackRestart），再发一次快照通知。</summary>
    private void RaiseStateChanged(Action specific) => SafeInvoke(specific);

    private static void SafeInvoke(Action action)
    {
        try { action(); }
        catch { /* 订阅者异常不能打死 mpv 事件线程 */ }
    }

    private bool HandleProperty(IntPtr data, out string nameOut)
    {
        nameOut = "";
        if (data == IntPtr.Zero) return false;
        var ep = Marshal.PtrToStructure<MpvEventProperty>(data);
        var name = Marshal.PtrToStringUTF8(ep.Name) ?? "";
        if (name.Length == 0) return false;
        nameOut = name;

        object? value;
        if (ep.Format == MpvFormat.None || ep.Data == IntPtr.Zero)
        {
            // 属性当前不可用（文件切换/轨道消失）：从快照里移除，读取方自然落回默认值。
            lock (_gate) _props.Remove(name);
            return true;
        }

        if (ep.Format == MpvFormat.Double) value = Marshal.PtrToStructure<double>(ep.Data);
        else if (ep.Format == MpvFormat.Int64) value = Marshal.PtrToStructure<long>(ep.Data);
        else if (ep.Format == MpvFormat.Flag) value = Marshal.PtrToStructure<int>(ep.Data) != 0;
        else if (ep.Format == MpvFormat.String)
        {
            var sp = Marshal.ReadIntPtr(ep.Data);
            value = sp == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(sp);
        }
        else return false;

        lock (_gate) _props[name] = value;
        return true;
    }

    private T GetValueLocked<T>(string name, T fallback)
    {
        if (_props.TryGetValue(name, out var v) && v is T t) return t;
        return fallback;
    }

    private string? GetStringLocked(string name) =>
        _props.TryGetValue(name, out var v) ? v as string : null;

    private MpvPlaybackSnapshot BuildSnapshotLocked() => new()
    {
        TimePos = GetValueLocked("time-pos", double.NaN),
        Duration = GetValueLocked("duration", double.NaN),
        Paused = GetValueLocked("pause", false),
        PausedForCache = GetValueLocked("paused-for-cache", false),
        EofReached = GetValueLocked("eof-reached", false),
        CoreIdle = GetValueLocked("core-idle", true),
        Speed = GetValueLocked("speed", 1d),
        Volume = GetValueLocked("volume", 100d),
        Mute = GetValueLocked("mute", false),
        EstimatedFrameNumber = GetValueLocked("estimated-frame-number", -1L),
        TrackCount = GetValueLocked("track-list/count", -1L),
        AudioTrackIds = _audioTrackIds,
        ContainerFps = GetValueLocked("container-fps", double.NaN),
        EstimatedVfFps = GetValueLocked("estimated-vf-fps", double.NaN),
        DisplayFps = GetValueLocked("display-fps", double.NaN),
        CurrentAo = GetStringLocked("current-ao"),
        AudioTrackId = GetStringLocked("aid"),
        VideoCodec = GetStringLocked("video-codec"),
        AudioCodec = GetStringLocked("audio-codec-name"),
        HwdecCurrent = GetStringLocked("hwdec-current"),
        CurrentVo = GetStringLocked("current-vo"),
        FileLoaded = _fileLoaded,
        FileEnded = _fileEnded,
        EndReason = _endReason,
        EndError = _endError,
        EndReasonText = _fileEnded ? MpvEndReason.Describe(_endReason) : null,
        ErrorText = _fileEnded && _endError != 0 ? _lastError : null,
    };

    // ---------------------------------------------------------------- 释放（必须在后台线程调用）

    /// <summary>
    /// 断开并销毁 mpv 句柄。只执行一次；可能在后台线程阻塞（等核心/事件线程退出）。
    /// 顺序：异步 quit 唤醒核心 → 等事件线程收到 SHUTDOWN 自然退出 → 再用 terminate_destroy 销毁 ctx。
    /// 绝不与仍在运行的事件线程并发销毁同一 ctx。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeOnce, 1) != 0) return;
        _disposed = true;
        _stop = true;

        var ctx = _ctx;
        var thread = _eventThread;
        if (ctx == IntPtr.Zero)
        {
            GC.SuppressFinalize(this);
            return;
        }

        // 1) 用异步 quit 请求核心收尾；command_async 不拿核心锁，核心忙时也立即返回。
        try { MpvNative.CommandAsync(ctx, 0, "quit"); } catch { }
        try { MpvNative.mpv_wakeup(ctx); } catch { }

        // 2) 等事件线程收到 SHUTDOWN 退出（50ms wait_event 轮询，正常几十毫秒）。
        if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            try { thread.Join(3000); } catch { }
        }

        // 3) 事件线程已退出才销毁 ctx；若 3 秒仍无响应（核心卡死），由后台线程最后兜底 terminate，
        //    此时调用方已不在 UI 线程，不会冻结界面。
        if (thread == null || !thread.IsAlive || thread == Thread.CurrentThread)
        {
            try { MpvNative.TerminateDestroy(ctx); } catch { }
        }
        else
        {
            ReportFailure("[mpv] 事件线程 3s 未退出，强制终止播放器核心");
            try { MpvNative.TerminateDestroy(ctx); } catch { }
        }
        _ctx = IntPtr.Zero;
        GC.SuppressFinalize(this);
    }
}
