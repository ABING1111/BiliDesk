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
/// 线程模型：libmpv 的句柄 API 本身线程安全；本类在 <see cref="_gate"/> 下维护快照字段，
/// 事件回调在锁外触发，避免订阅者重入死锁。
///
/// 事件订阅者应尽快返回（尤其 SnapshotChanged 会随 time-pos 频繁触发），不要在里面做重活。
/// </summary>
public sealed class MpvPlayerEngine : IDisposable
{
    /// <summary>开始新文件时清掉的"每个文件一组"的属性（音量/静音/速度等全局属性保留）。</summary>
    private static readonly string[] PerFileProps =
    {
        "time-pos", "duration", "paused-for-cache", "eof-reached", "estimated-frame-number",
        "track-list/count", "container-fps", "estimated-vf-fps", "aid",
        "video-codec", "audio-codec-name", "hwdec-current", "current-vo",
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, object?> _props = new(StringComparer.Ordinal);
    private readonly List<string> _optionFailures = new();

    private IntPtr _ctx;
    private readonly MpvEngineConfig _config;
    private Thread? _eventThread;
    private volatile bool _stop;
    private bool _disposed;

    private bool _fileLoaded;
    private bool _fileEnded;
    private int _endReason = -1;
    private int _endError;
    private string? _lastError;

    /// <summary>
    /// 缓存的真实音轨 ID 列表（不含 Disable 哨兵）。
    /// 由事件线程在 FILE_LOADED / track-list/count 变化时读取并缓存 ——
    /// UI 线程读快照即可，绝不能在加载期同步调 mpv_get_property（会等 mpv 核心锁，卡住界面）。
    /// </summary>
    private int[] _audioTrackIds = Array.Empty<int>();

    /// <summary>初始化时被 mpv 拒绝的选项（诊断用；正常情况下为空）。</summary>
    public IReadOnlyList<string> OptionFailures
    {
        get { lock (_gate) return _optionFailures.ToArray(); }
    }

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
            try { MpvNative.mpv_terminate_destroy(_ctx); } catch { }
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
    /// 直接读 mpv 的 estimated-frame-number（不会通过属性观察推送，只能直读）。
    /// 原生 get_property 在 mpv 核心忙（加载/打开文件）时会等待核心锁 ⇒ 绝不要在 UI 线程
    /// 的常规心跳/快照路径上调用；只给已在播放态的冻结检测等低频诊断用。
    /// </summary>
    public long ReadEstimatedFrameNumber()
    {
        var ctx = _ctx;
        if (_disposed || ctx == IntPtr.Zero) return -1;
        return MpvNative.GetPropertyInt64(ctx, "estimated-frame-number", MpvFormat.Int64, out var frames) >= 0
            ? frames : -1;
    }

    // ---------------------------------------------------------------- 控制

    /// <summary>
    /// 加载媒体并开始播放；<paramref name="startSeconds"/> &gt; 0 时作为 mpv 文件级 start 选项生效。
    ///
    /// <paramref name="referrer"/>：本次文件的 HTTP Referer（null = 默认 https://www.bilibili.com/；
    /// 直播需要 https://live.bilibili.com/{roomId}）。每次 Load 都显式写回，不依赖粘性值。
    ///
    /// <paramref name="extraOptions"/>：逐文件选项（键为 mpv 选项名，值按 mpv 语法）。
    /// 同样经 <c>options/&lt;name&gt;</c> 属性写入（与 audio-files/start 同一机制），调用方
    ///   需要每次给全该组键（如 hwdec / vd-lavc-threads），否则上一次的粘性值会继续生效。
    /// </summary>
    public int Load(MpvMediaSource source, double startSeconds = 0, string? referrer = null,
        IReadOnlyDictionary<string, string>? extraOptions = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        var ctx = RequireContext();
        lock (_gate)
        {
            _fileLoaded = false;
            _fileEnded = false;
            _endReason = -1;
            _endError = 0;
            _lastError = null;
        }
        var perFile = MpvOptionsBuilder.BuildPerFileOptions(source, startSeconds);
        // 逐文件选项在 mpv 0.42 的 libmpv 实测：
        //   · loadfile 第 4 参（client API 的 NODE_MAP 形式）能返回成功但不生效（audio-files/start 都不起作用）；
        //   · 初始化之后走属性路径 options/<name> 才可靠：options/audio-files=<音轨 URL>、options/start=<秒> 均生效；
        //   · 它们是粘的 ⇒ 每次 Load 都显式写回（无音轨写 ""，不续播写 "none"），不能只写有值的那次。
        //   错误只记进 OptionFailures 不抛：音轨挂了也应继续放视频（由上层诊断）。
        var audioFiles = perFile.TryGetValue("audio-files", out var af) ? af : "";
        var rcAudio = MpvNative.SetPropertyString(ctx, "options/audio-files", audioFiles);
        if (rcAudio < 0)
        {
            lock (_gate) _optionFailures.Add($"options/audio-files: {MpvNative.ErrorString(rcAudio)}");
        }
        var startArg = perFile.TryGetValue("start", out var st) ? st : "none";
        var rcStart = MpvNative.SetPropertyString(ctx, "options/start", startArg);
        if (rcStart < 0)
        {
            lock (_gate) _optionFailures.Add($"options/start: {MpvNative.ErrorString(rcStart)}");
        }
        var referrerArg = string.IsNullOrWhiteSpace(referrer) ? MpvOptionsBuilder.DefaultReferrer : referrer!;
        var rcRef = MpvNative.SetPropertyString(ctx, "referrer", referrerArg);
        if (rcRef < 0)
        {
            lock (_gate) _optionFailures.Add($"referrer: {MpvNative.ErrorString(rcRef)}");
        }
        if (extraOptions != null)
        {
            foreach (var kv in extraOptions)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                var rcOpt = MpvNative.SetPropertyString(ctx, "options/" + kv.Key, kv.Value ?? "");
                if (rcOpt < 0)
                {
                    lock (_gate) _optionFailures.Add($"options/{kv.Key}: {MpvNative.ErrorString(rcOpt)}");
                }
            }
        }
        return MpvNative.Command(ctx, "loadfile", source.VideoUrl);
    }

    public int Play() => SetPause(false);

    public int Pause() => SetPause(true);

    public int SetPause(bool paused) => MpvNative.SetPropertyString(RequireContext(), "pause", paused ? "yes" : "no");

    /// <summary>跳转。exact=true（默认）精确到帧；false 只落到关键帧。</summary>
    public int Seek(double seconds, bool exact = true) =>
        MpvNative.Command(RequireContext(), "seek", seconds.ToString("0.###", CultureInfo.InvariantCulture), exact ? "absolute+exact" : "absolute+keyframes");

    public int SetSpeed(double rate) =>
        MpvNative.SetPropertyString(RequireContext(), "speed", rate.ToString("0.###", CultureInfo.InvariantCulture));

    /// <summary>音量 0–100（与现有设置 PlayerVolume 同口径）。</summary>
    public int SetVolume(double volume) =>
        MpvNative.SetPropertyString(RequireContext(), "volume", volume.ToString("0.###", CultureInfo.InvariantCulture));

    public int SetMute(bool mute) => MpvNative.SetPropertyString(RequireContext(), "mute", mute ? "yes" : "no");

    /// <summary>
    /// 音量均衡(响度归一化)实时开关。直接写 mpv 的 <c>af</c> 属性(音频滤镜链):
    /// 播放中切换会立即重建滤镜链, 不用重新加载媒体; 该属性跨 loadfile 保持粘性。
    /// 返回 mpv 状态码(&lt;0 为失败, 上层记诊断日志即可, 不影响正常播放)。
    /// </summary>
    public int SetVolumeNormalization(bool enabled) =>
        MpvNative.SetPropertyString(RequireContext(), "af",
            enabled ? MpvOptionsBuilder.VolumeNormalizationFilter : "");

    /// <summary>选择音轨：aid 为 mpv 的轨道 id（字符串）；"auto" = 自动，"no" = 禁用音频。</summary>
    public int SetAudioTrack(string track) =>
        MpvNative.SetPropertyString(RequireContext(), "aid", string.IsNullOrWhiteSpace(track) ? "auto" : track.Trim());

    /// <summary>停止并卸载当前文件（会收到 reason=stop 的 EndFile 事件）。</summary>
    public int Stop() => MpvNative.Command(RequireContext(), "stop");

    /// <summary>透传任意 mpv 命令（留给上层处理罕见操作；常规播放请用上面的专用方法）。</summary>
    public int Command(params string[] args) => MpvNative.Command(RequireContext(), args);

    // ---------------------------------------------------------------- 直接读属性（罕见值，例如分辨率/渲染像素格式）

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
    /// 读取当前文件的轨道列表（mpv 的 <c>track-list</c>，经子路径属性逐项读取，按文件内顺序返回）。
    /// 拿不到（未加载文件/正在拆解）返回空列表。仅给上层做音轨自愈/诊断，低频调用。
    /// </summary>
    public IReadOnlyList<MpvTrackInfo> GetTracks()
    {
        var ctx = _ctx;
        if (!IsUsable || ctx == IntPtr.Zero) return Array.Empty<MpvTrackInfo>();
        if (MpvNative.GetPropertyInt64(ctx, "track-list/count", MpvFormat.Int64, out var count) < 0 || count <= 0)
            return Array.Empty<MpvTrackInfo>();
        var list = new List<MpvTrackInfo>((int)Math.Min(count, 16));
        for (long i = 0; i < count; i++)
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

    /// <summary>在事件线程上刷新音轨 ID 缓存（不占 UI 线程；读不到时保留空表）。</summary>
    private void RefreshAudioTracks()
    {
        try
        {
            var ids = new List<int>();
            foreach (var t in GetTracks())
            {
                if (!string.Equals(t.Type, "audio", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.Id >= 0) ids.Add(t.Id);
            }
            var next = ids.ToArray();
            lock (_gate) _audioTrackIds = next;
        }
        catch { /* 过渡期读不到轨道时留给下一次属性变更 */ }
    }

    /// <summary>
    /// 在事件线程上把 estimated-frame-number 读进快照缓存。
    /// 该属性不会触发 observe 通知，只能由事件线程在 time-pos 推进时顺带直读；
    /// 这样 UI 线程读 Snapshot 永远是纯内存操作，不会因加载/缓冲时的核心锁而卡住。
    /// </summary>
    private void RefreshFrameNumber()
    {
        var frames = ReadEstimatedFrameNumber();
        if (frames < 0) return;
        lock (_gate) _props["estimated-frame-number"] = frames;
    }

    private static string? GetPropertyStringFor(IntPtr ctx, string name)
    {
        try { return MpvNative.GetPropertyString(ctx, name); }
        catch { return null; }
    }

    // ---------------------------------------------------------------- 事件线程

    private bool IsUsable => !_disposed && _ctx != IntPtr.Zero;

    private IntPtr RequireContext()
    {
        if (!IsUsable) throw new ObjectDisposedException(nameof(MpvPlayerEngine));
        return _ctx;
    }

    private void EventLoop()
    {
        while (!_stop)
        {
            var ptr = MpvNative.mpv_wait_event(_ctx, 0.05);
            if (ptr == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<MpvEvent>(ptr);
            switch ((MpvEventId)ev.EventId)
            {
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
                    break;

                case MpvEventId.FileLoaded:
                    lock (_gate) { _fileLoaded = true; }
                    RefreshAudioTracks();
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
                    // 起播/恢复时轨道已齐: 再刷一次音轨缓存, 保证首次 Playing 的音频健康采样读到真实音轨数。
                    RefreshAudioTracks();
                    RaiseStateChanged(() => PlaybackRestart?.Invoke());
                    break;

                case MpvEventId.VideoReconfig:
                    RaiseStateChanged(() => VideoReconfig?.Invoke());
                    break;

                case MpvEventId.PropertyChange:
                    if (HandleProperty(ev.Data, out var changed))
                    {
                        if (changed == "track-list/count" || changed == "aid")
                            RefreshAudioTracks();
                        if (changed == "time-pos")
                        {
                            bool loaded;
                            lock (_gate) loaded = _fileLoaded;
                            if (loaded) RefreshFrameNumber();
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

    // ---------------------------------------------------------------- 释放

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;

        var thread = _eventThread;
        if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            try { thread.Join(1500); } catch { }
        }

        var ctx = _ctx;
        _ctx = IntPtr.Zero;
        if (ctx != IntPtr.Zero)
        {
            try { MpvNative.mpv_terminate_destroy(ctx); } catch { }
        }
        GC.SuppressFinalize(this);
    }
}
