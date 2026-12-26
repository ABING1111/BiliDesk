using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>
/// 一条远端点播流(视频流或 input-slave 音轨)的本地 Range 缓存条目。
///
/// 目的(issue #67): libVLC 的 HTTP access 只做前向预读, 已播过的字节会被丢弃,
/// 回退时要重新向 CDN 发 Range → 3~4 秒缓冲。这里把 libVLC 实际拉过的字节顺手 tee 到本地文件,
/// 之后回退到已看过位置时直接从本地吐, 不再回源。libVLC 只看到一条普通的可 Range HTTP 流。
///
/// 工作方式(按请求读穿 / read-through): 收到 Range 请求后按目标区间顺序拼装响应 ——
/// 已缓存部分读本地文件, 缺口部分向 CDN 发新的 Range 请求(边写缓存边转发)。
///
/// 并发: 同一 token 可能同时有新旧两条请求(seek 时旧连接未断、新连接已来)。
///   - 文件读写全部在 <see cref="_fileGate"/> 短临界区内完成;
///   - 网络读写不持锁, 允许并发回源(极少数重复拉同一段, 字节相同、幂等, 无害)。
///
/// 不含任何播放语义: 只搬运字节+存盘, 不解容器、不改内容(原样转发)。
/// </summary>
internal sealed class PlaybackCacheEntry : IDisposable
{
    /// <summary>文件读/写块。</summary>
    private const int IoChunkBytes = 64 * 1024;

    private readonly string _url;
    private readonly string _referer;
    private readonly string _userAgent;
    private readonly string _cachePath;
    private readonly PlaybackCacheSession _owner;
    private readonly ByteRangeSet _ranges = new();

    private readonly object _fileGate = new();
    private FileStream? _write;
    private FileStream? _read;

    private long _total;               // 0 = 总长未知
    private bool _totalProbeFailed;
    private string? _contentType;
    private bool _cacheDisabled;       // IO 失败 / 超单流上限 → 只转发不缓存
    private volatile bool _disposed;

    private Task? _probeTask;
    /// <summary>整个条目的上游取消源：会话/播放器关闭时取消所有在飞回源与探测，不留下卡在 CDN 的任务。</summary>
    private readonly CancellationTokenSource _upstreamCts = new();

    public string Id { get; }
    public long CachedBytes => _ranges.CachedBytes;
    public DateTime LastAccessUtc { get; private set; } = DateTime.UtcNow;

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            // 必须不解压: 否则字节数与 Content-Length 对不上, Range 语义全乱。
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public PlaybackCacheEntry(string id, string url, string cachePath,
        string referer, string userAgent, PlaybackCacheSession owner)
    {
        Id = id;
        _url = url;
        _cachePath = cachePath;
        _referer = referer;
        _userAgent = userAgent;
        _owner = owner;
        // 不在构造/注册时预热 HEAD/1 字节探测：那会跟 mpv 第一条真实请求抢 CDN 连接。
        // 首次播放请求直接回源并在响应头里学总长（见 ServeFirstFromZeroAsync）。
    }

    private long Total => Interlocked.Read(ref _total);

    // ------------------------------------------------------------------ 服务一个请求

    /// <summary>处理 libVLC 的一个连接(一个 HTTP 请求), 直接写原始 HTTP 响应到 <paramref name="stream"/>。</summary>
    public async Task ServeAsync(NetworkStream stream, string method, string? rangeHeader)
    {
        if (_disposed)
        {
            await PlaybackCacheService.WriteSimpleAsync(stream, 404, "Not Found").ConfigureAwait(false);
            return;
        }
        LastAccessUtc = DateTime.UtcNow;

        try
        {
            var isHead = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

            var total = Total;
            // 首包（bytes=0- / 整段 GET）不先等 bytes=0-0 探测：直接发起真实回源，响应头到就转发第一块数据。
            if (total <= 0 && !isHead && IsRangeFromZero(rangeHeader))
            {
                await ServeFirstFromZeroAsync(stream, hasClientRange: !string.IsNullOrWhiteSpace(rangeHeader))
                    .ConfigureAwait(false);
                return;
            }
            if (total <= 0) { await EnsureTotalAsync().ConfigureAwait(false); total = Total; }

            if (total <= 0)
            {
                // 拿不到总长(极少数): chunked-less, 以"读到连接关闭"为界顺流。
                var hs = HttpRangeHeader.TryParse(rangeHeader, 0, out var s0, out _, out _) ? s0 : 0;
                await ServeUnknownTotalAsync(stream, hs, isHead).ConfigureAwait(false);
                return;
            }

            var hasRange = HttpRangeHeader.TryParse(rangeHeader, total, out var start, out var endInc, out _);
            if (!hasRange) { start = 0; endInc = total - 1; }

            if (start >= total || endInc < start)
            {
                await WriteHeaderAsync(stream, 416, "Range Not Satisfiable", new List<(string, string)>
                {
                    ("Content-Range", $"bytes */{total}"),
                    ("Content-Length", "0")
                }).ConfigureAwait(false);
                return;
            }

            var endEx = endInc + 1;
            var status = hasRange ? 206 : 200;
            var reason = hasRange ? "Partial Content" : "OK";
            var headers = BuildHeaders(start, endInc, total, endEx - start, hasRange);

            await WriteHeaderAsync(stream, status, reason, headers).ConfigureAwait(false);
            if (isHead) return;

            await ServeRangeAsync(start, endEx, stream).ConfigureAwait(false);
        }
        catch (IOException) { /* 客户端断开: 正常路径 */ }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[PlayCache] serve 异常: " + ex);
        }
    }

    private List<(string, string)> BuildHeaders(long start, long endInc, long total, long length, bool partial)
    {
        var headers = new List<(string, string)>();
        if (!string.IsNullOrEmpty(_contentType)) headers.Add(("Content-Type", _contentType!));
        headers.Add(("Accept-Ranges", "bytes"));
        headers.Add(("Content-Length", length.ToString()));
        if (partial) headers.Add(("Content-Range", HttpRangeHeader.FormatContentRange(start, endInc, total)));
        return headers;
    }

    /// <summary>客户端 Range 是否从 0 开始的整段请求（"bytes=0-" / "bytes=0-123" / 无 Range）。</summary>
    private static bool IsRangeFromZero(string? rangeHeader)
    {
        if (string.IsNullOrWhiteSpace(rangeHeader)) return true;
        var s = rangeHeader.Trim();
        return s.StartsWith("bytes=0-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 总长未知时的首包：立刻向 CDN 发真实 GET（Range: bytes=0-），收到响应头即回客户端并边转发边缓存；
    /// 总长/Content-Type 从同一响应头学习。这样冷启动只付一次 CDN RTT，不再被探测请求串行拖慢。
    /// </summary>
    private async Task ServeFirstFromZeroAsync(NetworkStream stream, bool hasClientRange)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        request.Headers.TryAddWithoutValidation("Referer", _referer);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        request.Headers.Range = new RangeHeaderValue(0, null);
        using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _upstreamCts.Token)
            .ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            await WriteHeaderAsync(stream, 416, "Range Not Satisfiable",
                new List<(string, string)> { ("Content-Length", "0") }).ConfigureAwait(false);
            return;
        }
        if (!resp.IsSuccessStatusCode)
        {
            await PlaybackCacheService.WriteSimpleAsync(stream, 502, "Bad Gateway").ConfigureAwait(false);
            return;
        }
        TryLearnMeta(resp);
        var total = Total;
        var headers = new List<(string, string)>();
        if (total > 0)
        {
            headers.Add(("Accept-Ranges", "bytes"));
            headers.Add(("Content-Length", total.ToString()));
            headers.Add(("Content-Range", HttpRangeHeader.FormatContentRange(0, total - 1, total)));
            if (!string.IsNullOrEmpty(_contentType)) headers.Insert(0, ("Content-Type", _contentType!));
            await WriteHeaderAsync(stream, hasClientRange ? 206 : 200,
                hasClientRange ? "Partial Content" : "OK", headers).ConfigureAwait(false);
        }
        else
        {
            headers.Add(("Accept-Ranges", "bytes"));
            if (!string.IsNullOrEmpty(_contentType)) headers.Insert(0, ("Content-Type", _contentType!));
            await WriteHeaderAsync(stream, 200, "OK", headers).ConfigureAwait(false);
        }

        await using var src = await resp.Content.ReadAsStreamAsync(_upstreamCts.Token).ConfigureAwait(false);
        var buf = new byte[IoChunkBytes];
        long p = 0;
        while (!_disposed)
        {
            int read;
            try { read = await src.ReadAsync(buf.AsMemory(0, buf.Length), _upstreamCts.Token).ConfigureAwait(false); }
            catch { break; }
            if (read <= 0) break;
            try { await stream.WriteAsync(buf.AsMemory(0, read), _upstreamCts.Token).ConfigureAwait(false); }
            catch { break; }
            TryCacheWrite(p, buf, read);
            p += read;
        }
    }

    private static async Task WriteHeaderAsync(NetworkStream stream, int status, string reason,
        List<(string, string)> headers)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        foreach (var (k, v) in headers)
            sb.Append(k).Append(": ").Append(v).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>按 [start,endEx) 顺序拼装响应: 已缓存段读文件, 缺口段回源。</summary>
    private async Task ServeRangeAsync(long start, long endEx, Stream output)
    {
        var buf = new byte[IoChunkBytes];
        var pos = start;
        while (pos < endEx && !_disposed)
        {
            var cached = ReadCached(pos, endEx, buf);
            if (cached > 0)
            {
                await output.WriteAsync(buf.AsMemory(0, cached)).ConfigureAwait(false);
                pos += cached;
                continue;
            }

            var nextStart = _ranges.NextCachedStart(pos);
            var gapEnd = nextStart == long.MaxValue ? endEx : Math.Min(endEx, nextStart);
            if (gapEnd <= pos) gapEnd = endEx;   // 防御: 理论不会发生
            var moved = await FetchAndTeeAsync(pos, gapEnd, output).ConfigureAwait(false);
            if (moved <= 0) break;   // 回源失败/EOF: 停止(响应会被截断, 由播放器侧自愈兜底)
            pos += moved;
        }
    }

    /// <summary>总长未知时的降级路径: 不写 Content-Length, 以连接关闭为 EOF。</summary>
    private async Task ServeUnknownTotalAsync(NetworkStream stream, long start, bool isHead)
    {
        var headers = new List<(string, string)> { ("Accept-Ranges", "bytes") };
        if (!string.IsNullOrEmpty(_contentType)) headers.Insert(0, ("Content-Type", _contentType!));
        await WriteHeaderAsync(stream, 200, "OK", headers).ConfigureAwait(false);
        if (isHead) return;

        var buf = new byte[IoChunkBytes];
        var pos = start;
        while (!_disposed)
        {
            var cached = ReadCached(pos, long.MaxValue, buf);
            if (cached > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, cached)).ConfigureAwait(false);
                pos += cached;
                continue;
            }
            var moved = await FetchAndTeeAsync(pos, null, stream).ConfigureAwait(false);
            if (moved <= 0) break;
            break;   // 开区间回源会一路走到 EOF 才返回
        }
    }

    // ------------------------------------------------------------------ 本地缓存 IO

    /// <summary>从本地缓存读一段(只在 [pos,endEx) 落在已缓存区间内时返回 &gt; 0)。</summary>
    private int ReadCached(long pos, long endEx, byte[] buf)
    {
        lock (_fileGate)
        {
            if (_read == null) return 0;
            var runEnd = _ranges.ContiguousEndFrom(pos);
            if (runEnd <= pos) return 0;
            var n = Math.Min(Math.Min(runEnd, endEx) - pos, buf.Length);
            if (n <= 0) return 0;
            try
            {
                _read.Position = pos;
                return _read.Read(buf, 0, (int)n);
            }
            catch
            {
                return 0;
            }
        }
    }

    private void TryCacheWrite(long pos, byte[] buf, int len)
    {
        if (_cacheDisabled || _disposed || len <= 0) return;
        if (_ranges.CachedBytes + len > PlaybackCacheService.MaxCacheBytesPerStream)
        {
            // 这条流已经缓存到上限: 后面只转发不再写盘(仍能正常播放, 只是不再"留住")
            _cacheDisabled = true;
            return;
        }

        var ok = false;
        lock (_fileGate)
        {
            try
            {
                if (_write == null) OpenFilesLocked();
                if (_write == null) { _cacheDisabled = true; return; }
                _write.Position = pos;
                _write.Write(buf, 0, len);
                // 不再每 64KB 调 Flush：同一进程的独立只读句柄从 OS 页缓存即可立即读到刚写入的字节，
                // Flush 每块都触发一次内核刷写只会把代理吞吐拖慢（顺序回放缓存和当前读取都不依赖落盘）。
                _ranges.Add(pos, pos + len);
                ok = true;
            }
            catch
            {
                _cacheDisabled = true;
            }
        }
        if (ok) _owner.OnEntryBytesWritten(this, len);
    }

    private void OpenFilesLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 先建写句柄(OpenOrCreate 会创建文件), 再开只读句柄: 只读 + OpenOrCreate 在文件不存在时会失败。
            _write = new FileStream(_cachePath, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
            _read = new FileStream(_cachePath, FileMode.OpenOrCreate, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
        }
        catch
        {
            try { _write?.Dispose(); } catch { /* ignore */ }
            try { _read?.Dispose(); } catch { /* ignore */ }
            _write = null;
            _read = null;
            _cacheDisabled = true;
        }
    }

    // ------------------------------------------------------------------ 回源

    /// <summary>
    /// 从 CDN 拉 <c>[pos, endExclusive)</c>, 边转发给客户端边写缓存。返回实际转发的字节数(0=失败/EOF)。
    /// <paramref name="endExclusive"/> 传 null 表示"开区间"(bytes=pos-), 一路流到 EOF。
    /// 不带 If-Range/If-None-Match(部分线路对条件 Range 敏感, 见 CdnService 注释)。
    ///
    /// 为什么一次拉整个缺口(而不是小段): 顺序播放时缺口就是"到文件末尾", 一次开区间请求
    /// 即可边播边缓存; 若按小段反复请求, 一部电影要发成千上万次 Range, 反而更慢。
    /// </summary>
    private async Task<long> FetchAndTeeAsync(long pos, long? endExclusive, Stream output)
    {
        if (endExclusive.HasValue && endExclusive.Value <= pos) return 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.TryAddWithoutValidation("Referer", _referer);
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            request.Headers.Range = new RangeHeaderValue(
                pos, endExclusive.HasValue ? endExclusive.Value - 1 : (long?)null);

            using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _upstreamCts.Token)
                .ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return 0;
            if (!resp.IsSuccessStatusCode) return 0;
            // 服务器忽略 Range 回了整段(200)且我们要的不是开头 ⇒ 字节对不上, 放弃。
            if (resp.StatusCode == HttpStatusCode.OK && pos > 0) return 0;

            TryLearnMeta(resp);

            await using var src = await resp.Content.ReadAsStreamAsync(_upstreamCts.Token).ConfigureAwait(false);
            var buf = new byte[IoChunkBytes];
            var p = pos;
            while ((!endExclusive.HasValue || p < endExclusive.Value) && !_disposed)
            {
                var want = endExclusive.HasValue
                    ? (int)Math.Min(buf.Length, endExclusive.Value - p)
                    : buf.Length;
                int read;
                try { read = await src.ReadAsync(buf.AsMemory(0, want), _upstreamCts.Token).ConfigureAwait(false); }
                catch { break; }
                if (read <= 0) break;
                try { await output.WriteAsync(buf.AsMemory(0, read)).ConfigureAwait(false); }
                catch { break; }   // 客户端断开
                TryCacheWrite(p, buf, read);
                p += read;
            }
            return p - pos;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>从一次响应里学总长/类型(只在还未知时学)。</summary>
    private void TryLearnMeta(HttpResponseMessage resp)
    {
        if (Total <= 0)
        {
            long t = 0;
            var cr = resp.Content.Headers.ContentRange;
            if (cr is { HasLength: true, Length: { } len }) t = len;
            else if (resp.Content.Headers.ContentLength is { } cl) t = cl;
            if (t > 0) Interlocked.Exchange(ref _total, t);
        }
        _contentType ??= resp.Content.Headers.ContentType?.ToString();
    }

    /// <summary>首次(或长未知时)探测总长: 用 1 字节 Range 读响应头即得 total。</summary>
    private Task EnsureTotalAsync()
        => Total > 0 || _totalProbeFailed
            ? Task.CompletedTask
            : LazyInitializer.EnsureInitialized(ref _probeTask, ProbeTotalAsync);

    private async Task ProbeTotalAsync()
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_upstreamCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.TryAddWithoutValidation("Referer", _referer);
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            request.Headers.Range = new RangeHeaderValue(0, 0);

            using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) { _totalProbeFailed = true; return; }
            TryLearnMeta(resp);
            if (Total <= 0) _totalProbeFailed = true;
        }
        catch
        {
            _totalProbeFailed = true;
        }
    }

    // ------------------------------------------------------------------ 清理

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _upstreamCts.Cancel(); } catch { /* 已取消 */ }
        lock (_fileGate)
        {
            try { _write?.Dispose(); } catch { /* ignore */ }
            try { _read?.Dispose(); } catch { /* ignore */ }
            _write = null;
            _read = null;
            _ranges.Clear();
        }
        try { if (File.Exists(_cachePath)) File.Delete(_cachePath); } catch { /* 下次启动 Prune 收拾 */ }
    }
}
