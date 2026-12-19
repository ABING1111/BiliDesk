using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>一条本机播放进度记录。</summary>
public sealed class PlaybackProgressEntry
{
    /// <summary>上次看到的位置(毫秒)</summary>
    public long PosMs { get; set; }

    /// <summary>视频总时长(毫秒; 0 = 当时还不知道)</summary>
    public long DurMs { get; set; }

    /// <summary>最后更新时间(Unix 秒)</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>续播进度来源(只用于 Toast 文案, 不参与逻辑)。</summary>
public enum ResumeSource
{
    None = 0,
    Local = 1,
    Cloud = 2,
}

/// <summary>选定的续播方案。</summary>
public sealed class ResumePlan
{
    public long PosMs { get; init; }
    public ResumeSource Source { get; init; }
}

/// <summary>
/// 本机播放进度记录: 把"播到哪"落盘, 下次打开同一条视频时自动续播。
///
/// 为什么在云端上报之外还要存本地:
///   · 未登录 / 网络失败时云端历史不可用, 本机记录仍然能续;
///   · B 站云端上报名义上 15 秒一次, 关窗/崩溃时最多可能丢十几秒, 本机记录更准;
///   · B 站 playurl 返回的 last_play_time 是上次离开时的位置, 本机记录可以做到
///     暂停/拖动/关窗都立刻落盘。
///
/// 键 = bvid + cid: 多 P 视频每个分 P 各存一条, 不会互相覆盖。
/// 落盘位置: %LocalAppData%\BiliDesk\playback_progress.json。
/// 所有读写失败都静默忽略 —— 进度记录是锦上添花, 绝不能影响播放。
/// </summary>
public sealed class PlaybackProgressService
{
    public static PlaybackProgressService Instance { get; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "playback_progress.json");

    /// <summary>低于这个位置就连记录一起删掉(用户确实是"从头开始"了)。</summary>
    private const long RestartGuardMs = 3_000;

    /// <summary>内存里最多保留多少条(超出按最后更新时间淘汰)。</summary>
    private const int MaxEntries = 1_000;

    /// <summary>超过多少天的记录清理掉。</summary>
    private const int MaxAgeDays = 90;

    /// <summary>同一位置附近多少毫秒内不重复写内存。</summary>
    private const long SaveGranularityMs = 3_000;

    /// <summary>两次真正写盘至少间隔多久(播放中的心跳每 500ms 一次)。</summary>
    private const long FlushIntervalSeconds = 10;

    private readonly object _gate = new();
    private Dictionary<string, PlaybackProgressEntry>? _map;
    private bool _dirty;
    private long _lastFlushAt;

    /// <summary>
    /// 后台合并写的落盘器。
    ///
    /// 把落盘挪走的原因: <see cref="SaveNow"/> 由 UI 线程在
    /// "seek 落地 / 暂停 / 关窗"这些可感知的时刻调用(见 PlayerWindow.SyncProgressNow),
    /// 同步 <c>AtomicFile.WriteAllText</c> 是真实文件 IO —— SSD 上通常 &lt;1ms,
    /// 但杀软实时扫描/机械盘偶发几十毫秒, 正好落在"松手之后那一下"。
    /// 内存 map 的更新仍是同步的(微秒级), 只有写盘变成后台合并;
    /// <see cref="Flush"/> 仍然是同步排空, 供 App.OnExit 兜住最后一次。
    /// 必须懒建: <see cref="FilePath"/> 依赖 <see cref="AppPaths.DataDir"/>,
    /// 而它是 AppPaths.Init() 才赋值的。若在字段初始化时就 new, 一旦本单例在 Init 之前
    /// 被碰到, 目标路径会被冻成相对路径(写到进程当前目录去) —— 正是
    /// <see cref="FlushLocked"/> 里那道 `DataDir 为空` 的闸要防的事。
    /// </summary>
    private AsyncFileWriter? _writer;

    /// <summary>取落盘器(首次真正要写时才建; 调用方须持 <see cref="_gate"/>)。</summary>
    private AsyncFileWriter Writer => _writer ??= new AsyncFileWriter(FilePath);

    private Dictionary<string, PlaybackProgressEntry> Map
    {
        get
        {
            if (_map != null) return _map;
            _map = Load();
            return _map;
        }
    }

    private static string Key(string bvid, long cid) => bvid + ":" + cid;

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>取本机记录; 没有/不可用返回 null。</summary>
    public PlaybackProgressEntry? GetLocal(string bvid, long cid)
    {
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return null;
        lock (_gate)
        {
            return Map.TryGetValue(Key(bvid, cid), out var e) ? e : null;
        }
    }

    /// <summary>
    /// 选择本次要从哪里续播。
    ///
    /// 优先级: 本机记录 &gt; B 站 playurl 返回的 last_play_time。
    /// 本机记录是"这台设备最后一次看到的位置", 比云端上报更及时; 云端只在本机没有记录时兜底。
    /// </summary>
    public ResumePlan? ChooseResume(string bvid, long cid, long durationMs,
        long cloudMs, long cloudCid, bool autoResume)
    {
        if (!autoResume) return null;
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return null;

        // 无痕模式不读本机进度: 续播位置只跟随取流返回的云端进度 (主账号), 与 PiliPlus 一致。
        var local = IncognitoService.Instance.IsActive ? null : GetLocal(bvid, cid);
        var localValid = local != null && IsValidPosition(local.PosMs, durationMs);
        var cloudValid = cloudCid == cid && cloudMs > 0 && IsValidPosition(cloudMs, durationMs);

        if (localValid)
        {
            // 本机记录通常更及时; 但如果它已经很久没更新, 而 B 站云端进度明显不同,
            // 说明用户可能中途在网页端看过 —— 这时以云端为准, 才叫"与 B 站同步"。
            var localAge = Now - local!.UpdatedAt;
            if (cloudValid && localAge > 3_600 && Math.Abs(cloudMs - local.PosMs) > 30_000)
                return new ResumePlan { PosMs = cloudMs, Source = ResumeSource.Cloud };
            return new ResumePlan { PosMs = local.PosMs, Source = ResumeSource.Local };
        }
        if (cloudValid)
            return new ResumePlan { PosMs = cloudMs, Source = ResumeSource.Cloud };
        return null;
    }

    /// <summary>进度是否值得续播: 不能太靠前, 也不能已经播到片尾。</summary>
    /// <remarks>
    /// issue #88 / #93: 规则统一收进 <see cref="ResumePolicy"/>。
    /// 续播、EOF、片尾判定若口径不一致(如只看"距结尾 &lt; 10s"或"98%"),
    /// 长视频会 seek 进最后一个分片, 触发假 EOF 并显示"已播完"。
    /// </remarks>
    private static bool IsValidPosition(long posMs, long durationMs)
        => ResumePolicy.IsResumable(posMs, durationMs);

    /// <summary>
    /// 播放心跳里调用: 记录当前进度(内部节流, 不会每 500ms 写盘)。
    /// </summary>
    public void MaybeSave(string bvid, long cid, long posMs, long durMs,
        bool isLive, bool isLocalPlayback)
    {
        if (IncognitoService.Instance.IsActive) return;
        if (isLive || isLocalPlayback) return;
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return;

        var key = Key(bvid, cid);
        var now = Now;
        lock (_gate)
        {
            var map = Map;

            // 刚起播/被拖回开头/已经播到片尾附近: 旧进度不再成立, 删掉, 否则下次还会跳回老位置。
            // "片尾"的判定与续播、EOF 共用 <see cref="ResumePolicy"/> ——
            // 只看 10 秒尾差的话, 记录可能停在 98.5% 处, 下次照样拿来续播。
            if (posMs < RestartGuardMs || (durMs > 0 && !ResumePolicy.IsResumable(posMs, durMs)))
            {
                if (map.Remove(key)) { _dirty = true; FlushLocked(); }
                return;
            }

            if (map.TryGetValue(key, out var old) &&
                Math.Abs(old.PosMs - posMs) < SaveGranularityMs &&
                now - old.UpdatedAt < 60)
                return;

            map[key] = new PlaybackProgressEntry
            {
                PosMs = posMs,
                DurMs = durMs > 0 ? durMs : old?.DurMs ?? 0,
                UpdatedAt = now,
            };
            _dirty = true;

            if (now - _lastFlushAt >= FlushIntervalSeconds)
                FlushLocked();
        }
    }

    /// <summary>暂停 / 拖动结束 / 关窗: 立即记录并落盘。</summary>
    public void SaveNow(string bvid, long cid, long posMs, long durMs,
        bool isLive, bool isLocalPlayback)
    {
        if (IncognitoService.Instance.IsActive) return;
        if (isLive || isLocalPlayback) return;
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return;

        var key = Key(bvid, cid);
        var now = Now;
        lock (_gate)
        {
            var map = Map;
            if (posMs < RestartGuardMs || (durMs > 0 && !ResumePolicy.IsResumable(posMs, durMs)))
            {
                if (map.Remove(key)) _dirty = true;
            }
            else
            {
                map[key] = new PlaybackProgressEntry
                {
                    PosMs = posMs,
                    DurMs = durMs > 0 ? durMs : 0,
                    UpdatedAt = now,
                };
                _dirty = true;
            }
            FlushLocked();
        }
    }

    /// <summary>播完 / 用户选择从头重播: 删除这条记录。</summary>
    public void MarkCompleted(string bvid, long cid)
    {
        if (IncognitoService.Instance.IsActive) return;
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return;
        lock (_gate)
        {
            if (Map.Remove(Key(bvid, cid)))
            {
                _dirty = true;
                FlushLocked();
            }
        }
    }

    /// <summary>把内存里的改动写盘。</summary>
    public void Flush()
    {
        lock (_gate)
        {
            // 队列里有未落盘内容时, 先把它序列化排进后台写, 再同步排空 ——
            // 否则"最后一次 SaveNow 之后立刻退出"会丢掉那一次(见 _writer 的说明)。
            FlushLocked();
        }
        // 同步排空: App.OnExit 调这里, 必须保证退出前真的落盘(不能只排进后台队列)。
        // 只在真的建过落盘器时才排空: 没写过就没东西要排, 别为了 Flush 反而
        // 去碰一次文件系统(退出路径上多一次 IO 没有意义)。
        _writer?.Flush();
    }

    private void FlushLocked()
    {
        if (!_dirty) return;
        if (string.IsNullOrEmpty(AppPaths.DataDir)) return;   // 宁可不存, 也不写相对路径

        try
        {
            // 序列化仍在调用线程上做(纯内存, 微秒级, 且必须拿到一致快照),
            // 写盘交给后台合并写 —— 见 _writer 的说明。
            // 写盘真的失败(磁盘满/无权限, 极少见)不会回退 _dirty:
            // 下一拍心跳的 MaybeSave 会重新置脏并再排一次(播放中每 10 秒一次机会);
            // 永久失败属于本就无法保存的情况, 不为此加轮询重试。
            PruneLocked();
            var json = JsonSerializer.Serialize(Map);
            Writer.Post(json);
            _dirty = false;
            _lastFlushAt = Now;
        }
        catch
        {
            // 序列化失败只影响下次续播, 不打扰用户; _dirty 保持 true, 下次再试。
        }
    }

    private Dictionary<string, PlaybackProgressEntry> Load()
    {
        try
        {
            if (string.IsNullOrEmpty(AppPaths.DataDir)) return new Dictionary<string, PlaybackProgressEntry>();
            if (!File.Exists(FilePath)) return new Dictionary<string, PlaybackProgressEntry>();

            var map = JsonSerializer.Deserialize<Dictionary<string, PlaybackProgressEntry>>(
                File.ReadAllText(FilePath))
                ?? new Dictionary<string, PlaybackProgressEntry>();

            // 读入时就清一遍过期/超量记录: 否则 GetLocal 可能把几个月前的位置当成"上次进度"。
            var cutoff = Now - MaxAgeDays * 24 * 60 * 60;
            var expired = new List<string>();
            foreach (var kv in map)
                if (kv.Value == null || kv.Value.UpdatedAt < cutoff) expired.Add(kv.Key);
            foreach (var k in expired) map.Remove(k);

            if (map.Count > MaxEntries)
            {
                var ordered = new List<KeyValuePair<string, PlaybackProgressEntry>>(map);
                ordered.Sort((a, b) => a.Value.UpdatedAt.CompareTo(b.Value.UpdatedAt));
                var remove = map.Count - MaxEntries;
                for (var i = 0; i < remove && i < ordered.Count; i++)
                    map.Remove(ordered[i].Key);
            }

            _lastFlushAt = Now;
            return map;
        }
        catch
        {
            // 文件损坏/无权限 = 没有记录, 不影响播放。
            return new Dictionary<string, PlaybackProgressEntry>();
        }
    }

    /// <summary>清理过期记录与超量记录(都在持锁时调用)。</summary>
    private void PruneLocked()
    {
        var map = Map;
        if (map.Count == 0) return;

        var cutoff = Now - MaxAgeDays * 24 * 60 * 60;
        var expired = new List<string>();
        foreach (var kv in map)
            if (kv.Value.UpdatedAt < cutoff) expired.Add(kv.Key);
        foreach (var k in expired) map.Remove(k);

        if (map.Count <= MaxEntries) return;

        // 超出上限: 按最后更新时间从旧到新删。
        var ordered = new List<KeyValuePair<string, PlaybackProgressEntry>>(map);
        ordered.Sort((a, b) => a.Value.UpdatedAt.CompareTo(b.Value.UpdatedAt));
        var remove = map.Count - MaxEntries;
        for (var i = 0; i < remove && i < ordered.Count; i++)
            map.Remove(ordered[i].Key);
    }
}
