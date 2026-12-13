using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// 把一条媒体流下到本地文件, 支持**断点续传**。
///
/// 与旧实现(每次 FileMode.Create 从头写)的差别:
///   · 已有 .part 且长度 &gt; 0 时发 <c>Range: bytes=N-</c>, 并用 <c>If-Range: ETag</c>
///     要求服务端只在资源未变时才续传 —— 换片源/换 CDN 后接着写会把两种字节拼在一起;
///   · 206 必须校验 <c>Content-Range</c> 的起始偏移与总长; 200 表示服务端忽略了 Range,
///     这时丢掉旧片段从头写(安全, 只是浪费已下字节);
///   · 416 只在"本地已完整"时才当成功, 否则从头重下;
///   · 写入后 <c>Flush</c> 再关句柄, 由调用方原子改名 —— 看得见的文件一定是完整的。
///
/// ★ 传输过程中**不落盘签名 URL / Cookie**, 断点只记字节数与 ETag。
/// </summary>
public static class ResumableTransfer
{
    /// <summary>单条流的总尝试次数(每条候选线路算一次)。</summary>
    public const int MaxAttempts = 6;

    /// <summary>断点信息(调用方从队列索引恢复, 下载完再写回)。</summary>
    public sealed class Checkpoint
    {
        public long Bytes { get; set; }
        public string? ETag { get; set; }
        public long? TotalBytes { get; set; }
    }

    /// <summary>一次传输的结果。</summary>
    public sealed class Result
    {
        public bool Ok { get; init; }
        public long Bytes { get; init; }
        public long? TotalBytes { get; init; }
        public string? ETag { get; init; }
        public string? Error { get; init; }
        /// <summary>用户取消(不是失败), 调用方应保留断点。</summary>
        public bool Cancelled { get; init; }
    }

    /// <summary>
    /// 下载一条流。返回 Ok=false 时 <see cref="Result.Error"/> 有原因;
    /// <see cref="Result.Cancelled"/> 为 true 表示用户取消, 断点保留。
    /// </summary>
    /// <param name="progressOffset">进度条上这条流之前已完成的字节数</param>
    /// <param name="progressTotal">进度条总长(0 = 未知, 界面显示累计 MB)</param>
    public static async Task<Result> DownloadAsync(
        HttpClient http,
        IReadOnlyList<string> urls,
        string path,
        string referer,
        Checkpoint checkpoint,
        Action<long, long> progress,
        long progressOffset,
        long progressTotal,
        CancellationToken ct,
        Action<string?>? etagObserved = null)
    {
        if (urls == null || urls.Count == 0)
            return new Result { Ok = false, Error = "没有可用的下载地址" };

        // 本地已有的字节数(文件不存在 = 0)
        long existing = 0;
        try { if (File.Exists(path)) existing = new FileInfo(path).Length; }
        catch { existing = 0; }

        // 断点与本地实际长度不一致(被手动改过/上次没写完) ⇒ 丢弃旧片段, 不冒险拼接
        if (existing != checkpoint.Bytes)
        {
            TryDelete(path);
            existing = 0;
            checkpoint = new Checkpoint();
        }

        string? lastError = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (ct.IsCancellationRequested)
                return new Result { Ok = false, Cancelled = true, Bytes = existing };

            var url = urls[attempt % urls.Count];
            if (string.IsNullOrEmpty(url)) continue;

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Referer", referer);
            request.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (existing > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existing, null);
                if (!string.IsNullOrEmpty(checkpoint.ETag))
                    request.Headers.TryAddWithoutValidation("If-Range", checkpoint.ETag);
            }

            try
            {
                using var response = await http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, ct);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // 本地可能已经完整: 总长与本地长度一致就当成成功
                    var satisfiedTotal = UnsatisfiedTotal(response.Content.Headers.ContentRange);
                    if (satisfiedTotal != null && satisfiedTotal == existing && existing > 0)
                    {
                        progress(progressOffset + existing,
                            progressTotal > 0 ? progressTotal : progressOffset + existing);
                        return new Result
                        {
                            Ok = true,
                            Bytes = existing,
                            TotalBytes = satisfiedTotal,
                            ETag = checkpoint.ETag
                        };
                    }
                    TryDelete(path);
                    existing = 0;
                    checkpoint = new Checkpoint();
                    lastError = "HTTP 416 长度不符, 已从头重下";
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)response.StatusCode}";
                    continue;
                }

                var etag = response.Headers.ETag?.Tag;
                // ★ 立刻把 ETag 交给调用方落盘: 用户可能中途暂停/断电, 没有 ETag 就只能从头重下。
                if (!string.IsNullOrEmpty(etag)) etagObserved?.Invoke(etag);
                // 206 时 Content-Length 是"剩余长度"而不是总长, 总长要从 Content-Range 取
                long? totalBytes = null;
                var mode = FileMode.Create;
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (range?.From == null || range.From.Value != existing)
                    {
                        // 服务端给的区间不是我们请求的起点: 拼接会错位
                        TryDelete(path);
                        existing = 0;
                        checkpoint = new Checkpoint();
                        lastError = "Content-Range 起点不符, 已从头重下";
                        continue;
                    }
                    totalBytes = range.Length;
                    mode = FileMode.Append;
                }
                else
                {
                    // 200: 服务端忽略了 Range(或不支持), 旧片段作废
                    if (existing > 0)
                    {
                        TryDelete(path);
                        existing = 0;
                    }
                    totalBytes = response.Content.Headers.ContentLength;
                }

                // 进度条分母: 优先接口给的估算总长, 否则用响应里的总长
                var total = progressTotal > 0
                    ? progressTotal
                    : progressOffset + (totalBytes ?? 0);
                progress(progressOffset + existing, total);

                await using (var source = await response.Content.ReadAsStreamAsync(ct))
                {
                    long written = existing;
                    try
                    {
                        await using var target = new FileStream(path, mode, FileAccess.Write,
                            FileShare.None, 81920, useAsync: true);
                        var buffer = new byte[81920];
                        int read;
                        while ((read = await source.ReadAsync(buffer, ct)) > 0)
                        {
                            await target.WriteAsync(buffer.AsMemory(0, read), ct);
                            written += read;
                            progress(progressOffset + written, total);
                        }
                        await target.FlushAsync(ct);
                    }
                    finally
                    {
                        // 取消/异常时也要把已写入的字节数带回去 —— 调用方据此记录断点
                        existing = written;
                    }
                }

                return new Result
                {
                    Ok = true,
                    Bytes = existing,
                    TotalBytes = totalBytes,
                    ETag = etag
                };
            }
            catch (OperationCanceledException)
            {
                return new Result { Ok = false, Cancelled = true, Bytes = existing };
            }
            catch (Exception ex)
            {
                // 换下一条线路前保留已写入的字节: 同一 URL 的断点仍然有效,
                // 但换线路后资源身份可能不同 —— 有 ETag 时下次会带 If-Range 让服务端判断。
                lastError = ex.Message;
                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return new Result
        {
            Ok = false,
            Bytes = existing,
            Error = lastError ?? "所有线路都不可用"
        };
    }

    /// <summary>从 416 的 Content-Range 里读总长(<c>bytes */12345</c>)。</summary>
    private static long? UnsatisfiedTotal(ContentRangeHeaderValue? range) => range?.Length;

    /// <summary>删除半截文件; 失败不影响后续流程。</summary>
    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 清理失败只意味着下次会重下 */ }
    }
}
