using System;
using System.Collections.Generic;
using System.IO;

namespace BiliDesk.Services;

/// <summary>
/// 一个 <c>PlayerWindow</c> 的播放缓存会话: 持有该窗口所有远端流的缓存条目,
/// 窗口关闭时整体销毁并删除缓存文件(issue #67 要求的"关闭整条视频后再清除缓存")。
///
/// ★ 缓存键 = **原始 URL**(不含代理前缀): 同一 URL 的重建 / <c>:start-time</c> 重跳
///   会复用同一个缓存文件, 不会因为一次 seek 兜底重建就把辛苦攒下的缓存丢掉。
/// ★ 会话级字节预算 <see cref="PlaybackCacheService.MaxSessionBytes"/>: 超出时优先淘汰
///   **长时间没被访问**的旧条目(例如切清晰度/连播留下的上一条), 绝不淘汰正在写入或
///   刚刚还在读的条目 —— 那会让正在播的输入 404。
/// </summary>
internal sealed class PlaybackCacheSession : IDisposable
{
    private readonly PlaybackCacheService _service;
    private readonly string _dir;
    private readonly object _gate = new();
    private readonly Dictionary<string, PlaybackCacheEntry> _byUrl = new(StringComparer.Ordinal);
    private long _totalBytes;
    private bool _disposed;

    public Guid Id { get; } = Guid.NewGuid();

    public PlaybackCacheSession(PlaybackCacheService service, string dir)
    {
        _service = service;
        _dir = dir;
        try { Directory.CreateDirectory(dir); } catch { /* 写盘时各自 try/catch */ }
    }

    /// <summary>登记一条远端流, 返回其代理 URL; 失败返回 null(调用方回退直连)。</summary>
    public string? Register(string originalUrl)
    {
        if (_disposed || string.IsNullOrEmpty(originalUrl)) return null;

        PlaybackCacheEntry entry;
        lock (_gate)
        {
            if (!_byUrl.TryGetValue(originalUrl, out entry!))
            {
                var id = Guid.NewGuid().ToString("N");
                var path = Path.Combine(_dir, id + ".cache");
                entry = new PlaybackCacheEntry(id, originalUrl, path,
                    PlaybackCacheService.Referer, PlaybackCacheService.UserAgent, this);
                _byUrl[originalUrl] = entry;
            }
        }
        return _service.BuildProxyUrl(this, entry);
    }

    /// <summary>按条目 id 查(代理请求路由用)。</summary>
    internal PlaybackCacheEntry? Find(string entryId)
    {
        lock (_gate)
        {
            foreach (var e in _byUrl.Values)
                if (string.Equals(e.Id, entryId, StringComparison.Ordinal))
                    return e;
            return null;
        }
    }

    /// <summary>某条目写入若干字节后的预算检查(由条目在自己的写锁外回调)。</summary>
    internal void OnEntryBytesWritten(PlaybackCacheEntry entry, long delta)
    {
        long total;
        lock (_gate)
        {
            _totalBytes += delta;
            total = _totalBytes;
        }
        if (total <= PlaybackCacheService.MaxSessionBytes) return;

        // 超预算: 淘汰"最久没被访问且已闲置 10 秒以上"的其它条目。
        PlaybackCacheEntry? victim = null;
        string? victimKey = null;
        var idleBefore = DateTime.UtcNow - TimeSpan.FromSeconds(10);
        lock (_gate)
        {
            var oldest = DateTime.MaxValue;
            foreach (var kv in _byUrl)
            {
                var e = kv.Value;
                if (ReferenceEquals(e, entry)) continue;
                if (e.LastAccessUtc > idleBefore) continue;   // 最近还在用: 不能动
                if (e.LastAccessUtc < oldest) { oldest = e.LastAccessUtc; victim = e; victimKey = kv.Key; }
            }
            if (victim != null && victimKey != null)
            {
                _byUrl.Remove(victimKey);
                _totalBytes = Math.Max(0, _totalBytes - victim.CachedBytes);
            }
        }
        if (victim != null)
        {
            try { victim.Dispose(); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        List<PlaybackCacheEntry> all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = new List<PlaybackCacheEntry>(_byUrl.Values);
            _byUrl.Clear();
        }
        foreach (var e in all)
        {
            try { e.Dispose(); } catch { /* ignore */ }
        }
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* 下次启动 Prune */ }
        _service.ForgetSession(this);
    }
}
