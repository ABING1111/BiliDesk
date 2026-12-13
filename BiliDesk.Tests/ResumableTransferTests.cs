using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 断点续传的端到端回归(2026-12-13): 用本机假源站模拟 B 站 CDN 的几种真实响应。
///
/// 这四类响应判错的表现都是"文件看起来下完了但播不了":
///   · 206 正常续写 → 必须从断点后开始写, 不能重复前面的字节;
///   · 200 忽略 Range → 必须丢弃旧片段从头写, 不能接在后面;
///   · Content-Range 起点不符 → 同样从头重下;
///   · 416 且本地已完整 → 视为成功, 不能报失败。
/// </summary>
public class ResumableTransferTests
{
    private static byte[] Payload(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++) data[i] = (byte)(i * 37 + 11);
        return data;
    }

    private static HttpClient NewClient() => new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None
    });

    [Fact]
    public async Task 已有断点时只写剩余字节()
    {
        var data = Payload(200_000);
        using var origin = new FakeOrigin(data);
        var file = Path.Combine(Path.GetTempPath(), "bd-resume-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            // 先写前 80KB, 模拟上次中断
            await File.WriteAllBytesAsync(file, data.AsSpan(0, 80_000).ToArray());

            using var http = NewClient();
            var result = await ResumableTransfer.DownloadAsync(
                http, new[] { origin.Url }, file, "https://www.bilibili.com/",
                new ResumableTransfer.Checkpoint { Bytes = 80_000, ETag = origin.ETag },
                (_, _) => { }, 0, data.Length, CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(data.Length, result.Bytes);
            Assert.Equal(data, await File.ReadAllBytesAsync(file));
            // 服务端必须收到 Range 请求(而不是整段重下)
            Assert.Contains(origin.LastRange, r => r == "bytes=80000-");
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task 服务端忽略Range时从头重下()
    {
        var data = Payload(120_000);
        using var origin = new FakeOrigin(data) { IgnoreRange = true };
        var file = Path.Combine(Path.GetTempPath(), "bd-resume-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await File.WriteAllBytesAsync(file, new byte[60_000]);   // 半截垃圾数据

            using var http = NewClient();
            var result = await ResumableTransfer.DownloadAsync(
                http, new[] { origin.Url }, file, "https://www.bilibili.com/",
                new ResumableTransfer.Checkpoint { Bytes = 60_000, ETag = origin.ETag },
                (_, _) => { }, 0, data.Length, CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(data, await File.ReadAllBytesAsync(file));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ContentRange起点不符时丢弃旧片段()
    {
        var data = Payload(100_000);
        using var origin = new FakeOrigin(data) { RangeStartOverride = 0 };
        var file = Path.Combine(Path.GetTempPath(), "bd-resume-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await File.WriteAllBytesAsync(file, new byte[40_000]);

            using var http = NewClient();
            var result = await ResumableTransfer.DownloadAsync(
                http, new[] { origin.Url }, file, "https://www.bilibili.com/",
                new ResumableTransfer.Checkpoint { Bytes = 40_000, ETag = origin.ETag },
                (_, _) => { }, 0, data.Length, CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(data, await File.ReadAllBytesAsync(file));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task 本地已完整时416视为成功()
    {
        var data = Payload(50_000);
        using var origin = new FakeOrigin(data);
        var file = Path.Combine(Path.GetTempPath(), "bd-resume-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await File.WriteAllBytesAsync(file, data);

            using var http = NewClient();
            var result = await ResumableTransfer.DownloadAsync(
                http, new[] { origin.Url }, file, "https://www.bilibili.com/",
                new ResumableTransfer.Checkpoint { Bytes = data.Length, ETag = origin.ETag },
                (_, _) => { }, 0, data.Length, CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(data.Length, result.Bytes);
            Assert.Equal(data, await File.ReadAllBytesAsync(file));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task 取消保留已写字节并标记取消()
    {
        var data = Payload(4_000_000);
        using var origin = new FakeOrigin(data);
        var file = Path.Combine(Path.GetTempPath(), "bd-resume-" + Guid.NewGuid().ToString("N") + ".part");
        using var cts = new CancellationTokenSource();
        try
        {
            using var http = NewClient();
            var result = await ResumableTransfer.DownloadAsync(
                http, new[] { origin.Url }, file, "https://www.bilibili.com/",
                new ResumableTransfer.Checkpoint(),
                (_, _) => cts.Cancel(), 0, data.Length, cts.Token);

            Assert.True(result.Cancelled);
            // 取消可能发生在第一次回调之前(连接阶段), 这时还没建文件;
            // 关键是"已写的字节被如实带回", 而不是删掉断点。
            if (File.Exists(file))
                Assert.Equal(new FileInfo(file).Length, result.Bytes);
            Assert.Equal(result.Bytes, Math.Max(0, result.Bytes));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    /// <summary>最小的可 Range 假源站(TcpListener), 可切换"忽略 Range"与"故意回错起点"。</summary>
    private sealed class FakeOrigin : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _data;
        private readonly Task _loop;
        private readonly List<string> _ranges = new();

        public string Url { get; }
        public string ETag { get; } = "\"test-etag-1\"";
        public bool IgnoreRange { get; init; }
        public long? RangeStartOverride { get; init; }

        public IReadOnlyList<string> LastRange
        {
            get { lock (_ranges) return _ranges.ToArray(); }
        }

        public FakeOrigin(byte[] data)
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

                    long? start = null;
                    long end = _data.Length - 1;
                    foreach (var line in sb.ToString().Split("\r\n"))
                    {
                        if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                        var spec = line.Substring("Range:".Length).Trim();
                        if (spec.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            spec = spec.Substring("bytes=".Length);
                        var dash = spec.IndexOf('-');
                        if (dash < 0) continue;
                        if (long.TryParse(spec.AsSpan(0, dash), out var s)) start = s;
                        var right = spec.Substring(dash + 1);
                        if (right.Length > 0 && long.TryParse(right, out var e))
                            end = Math.Min(e, _data.Length - 1);
                    }

                    if (start != null)
                    {
                        lock (_ranges)
                        {
                            _ranges.Add($"bytes={start}-");
                            if (_ranges.Count > 8) _ranges.RemoveAt(0);
                        }
                    }

                    var useRange = start != null && !IgnoreRange;
                    if (useRange && start >= _data.Length)
                    {
                        Write(ns, Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{_data.Length}\r\n" +
                            "Content-Length: 0\r\nConnection: close\r\n\r\n"));
                        return;
                    }

                    var from = useRange ? (RangeStartOverride ?? start!.Value) : 0;
                    var len = (int)(_data.Length - from);
                    var head = new StringBuilder();
                    head.Append(useRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    if (useRange) head.Append($"Content-Range: bytes {from}-{_data.Length - 1}/{_data.Length}\r\n");
                    head.Append($"ETag: {ETag}\r\n");
                    head.Append($"Content-Length: {len}\r\nConnection: close\r\n\r\n");
                    Write(ns, Encoding.ASCII.GetBytes(head.ToString()));
                    ns.Write(_data, (int)from, len);
                    ns.Flush();
                }
                catch
                {
                    // 客户端提前断开(取消用例)是预期行为
                }
            }
        }

        private static void Write(NetworkStream ns, byte[] data) => ns.Write(data, 0, data.Length);

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _loop.Wait(1000); } catch { /* ignore */ }
        }
    }
}
