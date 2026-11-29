using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放缓存代理(issue #67)的端到端测试 —— 用一条**本机假源站**代替 B 站 CDN:
///   · 第一段前向请求 → 回源并缓存;
///   · 回退到已缓存区间 → **不再回源**(源站请求计数不变), 且字节正确;
///   · 前向缺口 → 回源拉缺口。
/// 通过反射驱动 BiliDesk 程序集内的 internal 服务/会话(测试工程不开放 InternalsVisibleTo)。
/// 假源站与代理都用 TcpListener(不用 HttpListener, 后者在受限环境里起不来)。
/// </summary>
public class PlaybackCacheProxyTests
{
    [Fact]
    public async Task BackwardSeek_IsServedFromLocalCache()
    {
        var payload = new byte[600_000];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);

        using var origin = new RangeOrigin(payload);

        var svcType = typeof(PlaybackCacheService);
        var svc = svcType.GetProperty("Instance")!.GetValue(null)!;
        var started = (bool)svcType.GetMethod("EnsureStarted")!.Invoke(svc, null)!;
        if (!started)
        {
            // 回环监听起不来: 跳过(应用侧同样会自动回退直连)。
            return;
        }

        var create = svcType.GetMethod("CreateSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var session = create.Invoke(svc, null)!;
        try
        {
            var register = session.GetType().GetMethod("Register",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var proxyUrl = (string)register.Invoke(session, new object[] { origin.Url })!;
            Assert.False(string.IsNullOrEmpty(proxyUrl));
            Assert.StartsWith("http://", proxyUrl);

            using var http = new HttpClient();

            // 1) 前向: 0..199999 未缓存 → 回源 + 缓存
            var r1 = await GetRangeAsync(http, proxyUrl, 0, 199_999);
            Assert.Equal(HttpStatusCode.PartialContent, r1.Status);
            Assert.Equal(payload.AsSpan(0, 200_000).ToArray(), r1.Data);
            var afterFirst = Volatile.Read(ref origin.Requests);
            Assert.True(afterFirst >= 1);

            // 2) 回退到已缓存区间: 50000..99999 → 命中本地, 不再回源
            var r2 = await GetRangeAsync(http, proxyUrl, 50_000, 99_999);
            Assert.Equal(HttpStatusCode.PartialContent, r2.Status);
            Assert.Equal(payload.AsSpan(50_000, 50_000).ToArray(), r2.Data);
            var afterSecond = Volatile.Read(ref origin.Requests);
            Assert.Equal(afterFirst, afterSecond);   // ★ 回退没有回源

            // 3) 前向缺口: 300000..399999 → 回源拉缺口
            var r3 = await GetRangeAsync(http, proxyUrl, 300_000, 399_999);
            Assert.Equal(HttpStatusCode.PartialContent, r3.Status);
            Assert.Equal(payload.AsSpan(300_000, 100_000).ToArray(), r3.Data);
            Assert.True(Volatile.Read(ref origin.Requests) > afterSecond);
        }
        finally
        {
            session.GetType().GetMethod("Dispose")!.Invoke(session, null);
        }
    }

    private static async Task<(HttpStatusCode Status, byte[] Data)> GetRangeAsync(
        HttpClient http, string url, long start, long end)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
        using var resp = await http.SendAsync(req);
        var data = await resp.Content.ReadAsByteArrayAsync();
        return (resp.StatusCode, data);
    }

    /// <summary>最小的可 Range 假源站(TcpListener, 服务一个固定字节数组, 统计被请求次数)。</summary>
    private sealed class RangeOrigin : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _data;
        private readonly Task _loop;
        public string Url { get; }
        public int Requests;

        public RangeOrigin(byte[] data)
        {
            _data = data;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/v";
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => Handle(client));
            }
        }

        private void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var ns = client.GetStream();
                    var sb = new StringBuilder();
                    var buf = new byte[4096];
                    while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = ns.Read(buf, 0, buf.Length);
                        if (n <= 0) return;
                        sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                    }
                    Interlocked.Increment(ref Requests);

                    long start = 0, end = _data.Length - 1;
                    var hasRange = false;
                    foreach (var line in sb.ToString().Split("\r\n"))
                    {
                        if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                        var spec = line.Substring("Range:".Length).Trim();
                        if (spec.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            spec = spec.Substring("bytes=".Length);
                        var dash = spec.IndexOf('-');
                        if (dash < 0) continue;
                        hasRange = true;
                        long.TryParse(spec.AsSpan(0, dash), out start);
                        var right = spec.Substring(dash + 1);
                        end = right.Length > 0 && long.TryParse(right, out var e)
                            ? Math.Min(e, _data.Length - 1)
                            : _data.Length - 1;
                    }

                    if (start > end || start >= _data.Length)
                    {
                        WriteAll(ns, Encoding.ASCII.GetBytes(
                            "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                        return;
                    }

                    var len = (int)(end - start + 1);
                    var head = new StringBuilder();
                    head.Append(hasRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    if (hasRange) head.Append($"Content-Range: bytes {start}-{end}/{_data.Length}\r\n");
                    head.Append("Content-Type: video/mp4\r\n");
                    head.Append($"Content-Length: {len}\r\nConnection: close\r\n\r\n");
                    WriteAll(ns, Encoding.ASCII.GetBytes(head.ToString()));
                    ns.Write(_data, (int)start, len);   // NetworkStream 同步 Write 会写全
                    ns.Flush();
                }
                catch { /* 客户端断开 */ }
            }
        }

        private static void WriteAll(NetworkStream ns, byte[] data)
            => ns.Write(data, 0, data.Length);

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _loop.Wait(1000); } catch { /* ignore */ }
        }
    }
}
