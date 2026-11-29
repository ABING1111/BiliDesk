using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>
/// 点播播放缓存服务(issue #67): 在应用内起一个**只监听回环地址**的极简 HTTP 代理, 带 Range 缓存。
///
/// ★ 为什么需要它: libVLC 的 HTTP access 只前向预读, 回退到已播位置必须重新向 CDN
///   拉数据(3~4 秒缓冲); 而本仓库自带的 libVLC 3.0.24 的 http 插件**没有任何**
///   "保留已下载数据"的选项(只认 http-proxy/reconnect/referrer/user-agent/network-caching)。
///   唯一可行的修法是加一层本地缓存(见 issue #67 报告者的建议)。
///
/// ★ 为什么用 <see cref="TcpListener"/> 自己写极简 HTTP, 而不是 <c>HttpListener</c>:
///   HttpListener 走 Windows HTTP.sys, 需要 URL ACL, 且在受限环境/沙箱里会直接抛
///   "句柄无效" 起不来(实测)。TcpListener 只是普通回环套接字, 无此依赖; 且我们只需要
///   服务 libVLC 一个客户端、只需 GET/HEAD + 单个 Range, 控制面很小。
///
/// ★ 怎么接: <c>PlayerWindow.BuildMedia</c> 把远端流 URL 换成这里的代理 URL;
///   libVLC 照常播放, 每个连接由 <see cref="PlaybackCacheEntry"/> 读穿缓存。
///   本地文件 / 直播不接入(它们本就没有这个问题)。
///
/// ★ 生命周期: 每窗口一个 <see cref="PlaybackCacheSession"/>; 窗口关闭即销毁并删缓存文件;
///   进程启动时清空 <c>pcache</c> 目录兜底残留。
/// ★ 安全: 只绑定 <c>127.0.0.1</c> 随机端口, 路径用随机 GUID, 无外网暴露。
/// ★ 开关: 环境变量 <c>BILIDESK_PLAY_CACHE=0</c> 可完全关闭(回退直连, 便于 A/B 对比排查)。
/// </summary>
public sealed class PlaybackCacheService
{
    public static PlaybackCacheService Instance { get; } = new();

    private PlaybackCacheService() { }

    /// <summary>B 站 CDN 校验来源页, 回源必须带上。</summary>
    internal const string Referer = "https://www.bilibili.com/";

    /// <summary>媒体请求 UA, 与播放器一致(见 HttpDefaults)。</summary>
    internal static readonly string UserAgent = HttpDefaults.UserAgent;

    /// <summary>单条流最多缓存多少字节; 超过就退化为"只转发不缓存"(视频仍能播)。</summary>
    public const long MaxCacheBytesPerStream = 1536L * 1024 * 1024;   // 1.5 GiB

    /// <summary>单窗口所有流合计缓存上限; 超过时淘汰最久未用的旧条目。</summary>
    public const long MaxSessionBytes = 4L * 1024 * 1024 * 1024;      // 4 GiB

    private readonly object _gate = new();
    private readonly HashSet<PlaybackCacheSession> _sessions = new();
    private TcpListener? _listener;
    private int _port;
    private bool _started;
    private bool _disabled;
    private bool _stopped;

    private static bool EnvDisabled =>
        Environment.GetEnvironmentVariable("BILIDESK_PLAY_CACHE") == "0";

    /// <summary>是否已被禁用(环境变量 / 监听启动失败)。</summary>
    public bool IsDisabled => _disabled || EnvDisabled;

    /// <summary>为播放窗口创建一个缓存会话; 不可用时返回 null(调用方回退直连)。</summary>
    internal PlaybackCacheSession? CreateSession()
    {
        if (!EnsureStarted()) return null;
        var dir = Path.Combine(AppPaths.PlayCacheDir, Guid.NewGuid().ToString("N"));
        var session = new PlaybackCacheSession(this, dir);
        lock (_gate) _sessions.Add(session);
        return session;
    }

    /// <summary>懒启动回环监听; 成功返回 true。失败只记一次诊断并永久禁用(不影响播放)。</summary>
    public bool EnsureStarted()
    {
        lock (_gate)
        {
            if (_started) return true;
            if (_disabled || _stopped || EnvDisabled) return false;
            try
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var listener = new TcpListener(IPAddress.Loopback, 0);
                        listener.Start();
                        _listener = listener;
                        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
                        _ = Task.Run(AcceptLoopAsync);
                        _started = true;
                        return true;
                    }
                    catch
                    {
                        // 端口/套接字异常: 再试
                    }
                }
                _disabled = true;
                App.ReportNote("[PlayCache] 回环监听启动失败, 播放缓存停用(回退直连)");
                return false;
            }
            catch (Exception ex)
            {
                _disabled = true;
                App.ReportNote("[PlayCache] 初始化失败, 播放缓存停用: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>构造某条流的代理 URL(指向本机回环监听)。</summary>
    internal string BuildProxyUrl(PlaybackCacheSession session, PlaybackCacheEntry entry)
        => $"http://127.0.0.1:{_port}/s/{session.Id:N}/{entry.Id}";

    private async Task AcceptLoopAsync()
    {
        var listener = _listener;
        if (listener == null) return;
        while (!_stopped)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                var (method, target, headers) = await ReadRequestAsync(stream).ConfigureAwait(false);
                if (method == null || target == null) return;

                if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(target, UriKind.Absolute, out var abs))
                    target = abs.AbsolutePath;

                var parts = target.Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3 && parts[0] == "s" &&
                    Guid.TryParseExact(parts[1], "N", out var sid))
                {
                    PlaybackCacheSession? session = null;
                    lock (_gate)
                    {
                        foreach (var s in _sessions)
                            if (s.Id == sid) { session = s; break; }
                    }
                    var entry = session?.Find(parts[2]);
                    if (entry != null)
                    {
                        headers.TryGetValue("Range", out var range);
                        await entry.ServeAsync(stream, method, range).ConfigureAwait(false);
                        return;
                    }
                }
                await WriteSimpleAsync(stream, 404, "Not Found").ConfigureAwait(false);
            }
            catch
            {
                // 连接级异常(客户端提前断开等): 忽略
            }
        }
    }

    /// <summary>读一个请求的请求行 + 头(读到空行为止)。只关心 method / path / Range。</summary>
    private static async Task<(string? Method, string? Target, Dictionary<string, string> Headers)>
        ReadRequestAsync(NetworkStream stream)
    {
        var buf = new byte[4096];
        var sb = new StringBuilder();
        while (sb.Length < 16 * 1024)
        {
            int n;
            try { n = await stream.ReadAsync(buf.AsMemory()).ConfigureAwait(false); }
            catch { break; }
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }

        var text = sb.ToString();
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0) return (null, null, new Dictionary<string, string>());

        var lines = text.Substring(0, end).Split("\r\n");
        if (lines.Length == 0) return (null, null, new Dictionary<string, string>());
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return (null, null, new Dictionary<string, string>());

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var c = lines[i].IndexOf(':');
            if (c <= 0) continue;
            headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
        }
        return (requestLine[0], requestLine[1], headers);
    }

    /// <summary>写一个极简的固定长度响应(代理层自用, 如 404)。</summary>
    internal static async Task WriteSimpleAsync(NetworkStream stream, int status, string reason)
    {
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    internal void ForgetSession(PlaybackCacheSession session)
    {
        lock (_gate) _sessions.Remove(session);
    }

    /// <summary>启动时清空播放缓存目录(会话缓存不跨进程, 上次崩溃/强杀的残留全删)。</summary>
    public void PruneStale()
    {
        try
        {
            var dir = AppPaths.PlayCacheDir;
            if (!Directory.Exists(dir)) return;
            foreach (var sub in Directory.GetDirectories(dir))
            {
                try { Directory.Delete(sub, recursive: true); } catch { /* 正被占用则留给下次 */ }
            }
        }
        catch
        {
            // 清理失败不影响播放
        }
    }

    /// <summary>进程退出: 销毁全部会话、停止监听。</summary>
    public void Shutdown()
    {
        PlaybackCacheSession[] all;
        lock (_gate)
        {
            _stopped = true;
            all = new PlaybackCacheSession[_sessions.Count];
            _sessions.CopyTo(all);
            _sessions.Clear();
        }
        foreach (var s in all)
        {
            try { s.Dispose(); } catch { /* ignore */ }
        }
        try { _listener?.Stop(); } catch { /* ignore */ }
        _listener = null;
        _started = false;
    }
}
