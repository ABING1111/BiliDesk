using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 直播弹幕接收服务(2026-11-13 新增): 连接 B 站弹幕 WebSocket, 把普通聊天弹幕抛给播放器。
///
/// ★ 生命周期: **每个播放器窗口一个实例**。不做全局单例 —— 弹幕连接与"当前在看哪个直播间"
///   强绑定, 单例会在换窗口/换直播间时留下没人认领的连接, 而且拿不到窗口关闭信号。
///
/// ★ 线程模型: 整个服务跑在后台 Task 上, <see cref="Received"/> / <see cref="StateChanged"/>
///   都在**后台线程**触发。订阅方(PlayerWindow)只做两件事: 入队 / Dispatcher 切回 UI,
///   绝不能在事件里直接碰 WPF 对象。
///
/// ★ 失败策略: 所有异常都在内部吞掉并转成状态事件。直播弹幕是**附加功能**,
///   任何情况下都不允许影响视频播放。
/// </summary>
public sealed class LiveDanmakuService : IDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 接收侧活性超时: 这么久**一个包都没收到**就判连接已死, 主动走重连。
    ///
    /// ★ 为什么必须有(2026-12-05): 原来 <c>ReceiveAsync</c> 直接挂在外部 token 上,
    ///   TCP 半开(拔网线 / NAT 老化 / 中间设备静默丢包)时它会**永久挂起** ——
    ///   心跳照发(SendAsync 只写进本地缓冲, 不会报错), 于是既不重连也不报错,
    ///   用户看到的就是"直播看着看着弹幕再也不动了"。
    /// ★ 取 2.5 × 心跳间隔: 服务端每 30s 回一个 op=3 心跳回执, 允许连丢两次,
    ///   第三次仍无任何包才判死 —— 宁可晚 15 秒重连, 也不要因为一次丢包就断线。
    /// ★ 不设 <c>ClientWebSocketOptions.KeepAliveInterval</c>: 它发的是 WebSocket 层 PING,
    ///   对端不回 PONG 时 .NET 会直接中止连接; B 站弹幕服务端是否回 PONG 未实测,
    ///   拿一个没验证过的行为去赌"直播弹幕能不能用"不划算。应用层超时已经覆盖半开检测。
    /// </summary>
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromMilliseconds(75_000);

    private const int ConnectTimeoutMs = 8_000;
    private const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>连上后这么快就断开, 基本可以判定"没登录被踢"(而不是网络抖动)。</summary>
    private const long FastDropWindowMs = 3_000;

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _roomId;
    private int _disposed;

    /// <summary>当前连接的房间号(0 = 没有)</summary>
    public long RoomId => Interlocked.Read(ref _roomId);

    /// <summary>是否有一条连接任务在跑(不代表已经鉴权成功)</summary>
    public bool IsRunning
    {
        get { lock (_gate) return _loop is { IsCompleted: false }; }
    }

    /// <summary>收到一条普通聊天弹幕(后台线程触发)</summary>
    public event Action<LiveDanmakuItem>? Received;

    /// <summary>连接状态变化(后台线程触发)</summary>
    public event Action<LiveDanmakuConnectionState, string?>? StateChanged;

    /// <summary>
    /// 开始接收某个直播间的弹幕。重复调用会先取消上一条连接。
    /// 立即返回 —— 真正的连接/重连全在后台跑。
    /// </summary>
    public void Start(long roomId)
    {
        if (roomId <= 0 || Volatile.Read(ref _disposed) != 0) return;

        lock (_gate)
        {
            // 旧连接的取消交给它自己的收尾(finally 里释放 CTS), 这里只发信号。
            _cts?.Cancel();
            _roomId = roomId;
            var cts = new CancellationTokenSource();
            _cts = cts;
            _loop = Task.Run(() => RunAsync(roomId, cts));
        }
    }

    /// <summary>
    /// 停止接收并等待后台循环退出。关窗路径上是 fire-and-forget 调用, 所以内部吞掉所有异常。
    /// </summary>
    public async Task StopAsync()
    {
        Task? loop;
        lock (_gate)
        {
            _cts?.Cancel();
            loop = _loop;
            _roomId = 0;
        }

        if (loop == null) return;
        try { await loop.ConfigureAwait(false); }
        catch { /* 收尾异常一律忽略 */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            _cts?.Cancel();
            _cts = null;
            _loop = null;
            _roomId = 0;
        }
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------ 主循环(连接 + 重连)

    private async Task RunAsync(long roomId, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var needLoginReported = false;
        try
        {
            // ★ attempt = 当前预算窗口内**已经重连过几次**。稳定连接够久会被清零
            //   (见 LiveDanmakuReconnectPolicy), 所以长时观看不会因为累计断线几次就永久没弹幕。
            var attempt = 0;
            while (!ct.IsCancellationRequested)
            {
                StateChanged?.Invoke(LiveDanmakuConnectionState.Connecting, null);

                // 每次(重)连都重新取房间/密钥: token 有时效, 复用上一次的只会在几十分钟后失败。
                var (ok, err, endpoint) = await Svc.Api.GetLiveDanmakuEndpointAsync(roomId)
                    .ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                if (!ok || endpoint == null)
                {
                    // 房间不存在/主播没开播这类硬失败: 重连没有意义, 如实结束。
                    StateChanged?.Invoke(LiveDanmakuConnectionState.Failed, err);
                    break;
                }

                var outcome = await RunOnceAsync(endpoint, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                if (outcome.Result == RunResult.NeedLogin)
                {
                    // 只提示一次: 重连也照样会被踢, 反复弹提示只是噪音。
                    if (!needLoginReported)
                    {
                        needLoginReported = true;
                        StateChanged?.Invoke(LiveDanmakuConnectionState.NeedLogin, "登录后才能接收直播弹幕");
                    }
                    break;
                }

                // ★ 预算回满: 刚才那条连接稳定存活够久 ⇒ 之前的断线是偶发, 不是"连不上"。
                if (LiveDanmakuReconnectPolicy.ShouldResetBudget(outcome.DurationMs)) attempt = 0;

                if (LiveDanmakuReconnectPolicy.ShouldGiveUp(attempt))
                {
                    StateChanged?.Invoke(LiveDanmakuConnectionState.Disconnected, "直播弹幕连接已断开");
                    break;
                }

                // 退避后重连。取消要能立刻打断等待, 所以用带 token 的 Delay。
                var backoff = LiveDanmakuReconnectPolicy.BackoffFor(attempt);
                try { await Task.Delay(backoff, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                attempt++;
            }
        }
        finally
        {
            // 只有"还是当前这条"时才把字段清空 —— 否则会把新连接的任务句柄误清掉
            lock (_gate)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                    _loop = null;
                }
            }
            cts.Dispose();
        }
    }

    private enum RunResult
    {
        /// <summary>连接正常结束(服务端关闭/网络断开), 可以重连</summary>
        Closed,
        /// <summary>需要登录(未登录被服务端拒绝/踢掉), 不重连</summary>
        NeedLogin,
    }

    /// <summary>
    /// 一次连接的结果 + 它存活了多久(毫秒)。
    /// ★ 存活时长是重连预算的判据: 稳定够久就把预算回满(见 <see cref="LiveDanmakuReconnectPolicy"/>)。
    /// </summary>
    private readonly struct RunOutcome
    {
        public readonly RunResult Result;
        public readonly long DurationMs;

        public RunOutcome(RunResult result, long durationMs)
        {
            Result = result;
            DurationMs = durationMs;
        }
    }

    // ------------------------------------------------------------ 单次连接

    /// <summary>连一次并量出它活了多久(计时包在外面, 免得每个 return 分支都要记得记时间)。</summary>
    private async Task<RunOutcome> RunOnceAsync(LiveDanmakuEndpoint endpoint, CancellationToken ct)
    {
        var startedAt = Environment.TickCount64;
        var result = await RunOnceCoreAsync(endpoint, ct).ConfigureAwait(false);
        return new RunOutcome(result, Environment.TickCount64 - startedAt);
    }

    private async Task<RunResult> RunOnceCoreAsync(LiveDanmakuEndpoint endpoint, CancellationToken ct)
    {
        ClientWebSocket? socket = null;
        var connectedAt = 0L;
        var authenticated = false;
        var gotAnyDanmaku = false;
        try
        {
            socket = await ConnectAsync(endpoint, ct).ConfigureAwait(false);
            if (socket == null) return RunResult.Closed;

            // ---- 鉴权 ----
            var uid = CurrentUid();
            var buvid = Svc.Session.Current.Buvid3 ?? "";
            var auth = LiveDanmakuProtocol.BuildAuthPacket(
                endpoint.RealRoomId, uid, endpoint.Token, buvid);
            await socket.SendAsync(auth.AsMemory(), WebSocketMessageType.Binary, true, ct)
                .ConfigureAwait(false);

            connectedAt = Environment.TickCount64;

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeat = HeartbeatLoopAsync(socket, heartbeatCts.Token);

            // ★ 接收侧活性(2026-12-05): 每次收到包都续期; 超过 ReceiveTimeout 一个包都没来
            //   就让 ReceiveAsync 抛 OperationCanceledException ⇒ 落到下面的 catch, 按 Closed
            //   走重连。半开连接(拔网线/NAT 老化/静默丢包)从此不会永久挂起。
            //   ★ 用同一个 CTS 反复 CancelAfter 续期, 而不是每包 new 一个 —— 热门房间每秒
            //     几百个包, 每包一个 CTS 会变成新的 GC 压力。
            using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            recvCts.CancelAfter(ReceiveTimeout);
            try
            {
                var buffer = new byte[16 * 1024];
                using var message = new MemoryStream();

                while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    message.SetLength(0);
                    var discard = false;
                    ValueWebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(buffer.AsMemory(), recvCts.Token)
                            .ConfigureAwait(false);
                        // 收到任何一帧都续期(分片续收也要续, 否则大包分片期间会被误判超时)
                        recvCts.CancelAfter(ReceiveTimeout);
                        if (result.MessageType == WebSocketMessageType.Close)
                            return Finish(authenticated);
                        if (result.MessageType != WebSocketMessageType.Binary) continue;

                        if (!discard)
                        {
                            if (message.Length + result.Count > MaxMessageBytes)
                            {
                                // 单帧过大: 丢掉这一整条消息(后面的分片继续读完, 保持协议同步)
                                discard = true;
                                message.SetLength(0);
                            }
                            else
                            {
                                message.Write(buffer, 0, result.Count);
                            }
                        }
                    } while (!result.EndOfMessage);

                    if (discard || message.Length == 0) continue;

                    foreach (var packet in LiveDanmakuProtocol.Decode(message.ToArray()))
                    {
                        switch (packet.Operation)
                        {
                            case LiveDanmakuProtocol.OpAuthReply:
                            {
                                var code = LiveDanmakuProtocol.ParseAuthCode(packet.Body);
                                if (code != 0)
                                {
                                    // 登录态无效: 未登录时这是"需要登录", 登录了则是 token 过期, 交给重连
                                    return Svc.Session.HasLogin ? RunResult.Closed : RunResult.NeedLogin;
                                }
                                authenticated = true;
                                StateChanged?.Invoke(LiveDanmakuConnectionState.Connected, null);
                                break;
                            }
                            case LiveDanmakuProtocol.OpMessage:
                            {
                                var json = Encoding.UTF8.GetString(packet.Body);
                                if (LiveDanmakuProtocol.TryParseDanmaku(json, out var item))
                                {
                                    // ★ 只有"真收到聊天弹幕"才算连接可用: 房间状态/榜单
                                    //   这类 op=5 消息在游客态也会推, 拿它们当判据会漏掉"没登录"。
                                    gotAnyDanmaku = true;
                                    Received?.Invoke(item);
                                }
                                break;
                            }
                            case LiveDanmakuProtocol.OpHeartbeatReply:
                                // ★ 心跳回执(2026-12-05): 安静房间只有它会来 —— 接收超时靠
                                //   "每次收包续期"判定, 所以这条**不需要**做任何事, 存在只是为了
                                //   明确"它不是被忽略的未知包"。
                                break;
                        }
                    }
                }

                return Finish(authenticated);
            }
            finally
            {
                heartbeatCts.Cancel();
                try { await heartbeat.ConfigureAwait(false); } catch { /* 取消/已断开 */ }
            }
        }
        catch (OperationCanceledException)
        {
            return RunResult.Closed;
        }
        catch
        {
            return RunResult.Closed;
        }
        finally
        {
            socket?.Dispose();
        }

        // 局部函数: 统一"这一轮怎么结束"的判定(连上不到 3 秒就断 = 大概率没登录被踢)
        RunResult Finish(bool isAuthenticated)
        {
            if (!isAuthenticated) return Svc.Session.HasLogin ? RunResult.Closed : RunResult.NeedLogin;

            // 鉴权成功但立刻被断开、而且一条弹幕都没收到 —— 游客态最典型的表现。
            // 已登录时同样可能发生(服务端负载/房间关闭), 这时按普通断线处理, 交给重连。
            if (!gotAnyDanmaku && Environment.TickCount64 - connectedAt < FastDropWindowMs && !Svc.Session.HasLogin)
                return RunResult.NeedLogin;

            return RunResult.Closed;
        }
    }

    /// <summary>
    /// 尝试连接候选弹幕服务器, 返回最先握手成功的那一个。全部失败返回 null。
    ///
    /// ★★★ 2026-11-20: 从"依次试"改成"并发试"。
    ///   原来是一个 foreach 串行: 首选那台不通时要等满 <see cref="ConnectTimeoutMs"/>(8s)
    ///   才开始试第二台, 两三台候选叠起来最坏十几秒 —— 用户看到的就是"进了直播间
    ///   一直没弹幕, 过很久才突然开始动"。
    ///   ⇒ 现在所有候选**同时**握手, 第一个成功的就是它; 正常情况(首选就通)耗时不变,
    ///     最坏情况从"台数 × 8s"降到"一次握手"。
    ///   ★ 收尾必须干净: 输掉的那些如果也握手成功了, 由 discard 释放, 否则每进一次
    ///     直播间就漏一个 WebSocket(见 FirstSuccessRace 的说明)。
    /// </summary>
    private static Task<ClientWebSocket?> ConnectAsync(LiveDanmakuEndpoint endpoint, CancellationToken ct)
    {
        var hosts = endpoint.Hosts.Count > 0
            ? endpoint.Hosts
            : new List<LiveDanmakuHost>
            {
                new("live.chat.bilibili.com", 2245),
                new("broadcastlv.chat.bilibili.com", 2245),
            };

        // 候选台数交给并发协调器, 每一条路一个委托; 单个连接仍然保留自己的 8s 超时
        // (兜住"TCP 通了但对端不说话"这种半死状态)。
        var attempts = new List<Func<CancellationToken, Task<ClientWebSocket?>>>(hosts.Count);
        foreach (var host in hosts)
        {
            var target = host;   // 闭包捕获(foreach 变量在新 C# 里本就独立, 这里写明意图)
            attempts.Add(token => ConnectOneAsync(target, token));
        }

        // 整体上限: 比单个连接的超时略宽一点 —— 让"某一路慢慢失败"不至于把整体拖过这个值。
        // 多一路候选就多给一点余量, 但不再随台数线性增长(并发后它们同时在跑)。
        var overallTimeout = ConnectTimeoutMs + 1_000;

        return FirstSuccessRace.RunAsync(
            attempts,
            discard: socket => socket.Dispose(),
            timeoutMs: overallTimeout,
            ct);
    }

    /// <summary>连一台候选服务器。失败返回 null(不抛, 交给并发协调器判胜负)。</summary>
    private static async Task<ClientWebSocket?> ConnectOneAsync(
        LiveDanmakuHost host, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("User-Agent", HttpDefaults.UserAgent);
            socket.Options.SetRequestHeader("Origin", "https://live.bilibili.com");

            // ★ Cookie 必须带: getDanmuInfo 拿到的 token 与请求时的登录态绑定,
            //   不带 Cookie 的连接会在鉴权阶段被踢(未登录时至少也要有 buvid)。
            var cookie = Svc.Session.BuildCookieHeader();
            if (cookie.Length > 0)
            {
                try { socket.Options.SetRequestHeader("Cookie", cookie); }
                catch { /* 个别平台不允许直接设 Cookie 头, 退化为无 Cookie 连接 */ }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeoutMs);
            await socket.ConnectAsync(new Uri($"wss://{host.Host}:{host.Port}/sub"), timeout.Token)
                .ConfigureAwait(false);
            return socket;
        }
        catch
        {
            // 失败(含"别人已胜出"导致的取消): 自己释放, 绝不把半开的 socket 交出去。
            socket.Dispose();
            return null;
        }
    }

    private static async Task HeartbeatLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var packet = LiveDanmakuProtocol.BuildHeartbeatPacket();
        try
        {
            // 先立即发一次: 服务端对"连上后迟迟没有心跳"的连接会主动断开。
            await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, ct)
                .ConfigureAwait(false);
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await Task.Delay(HeartbeatInterval, ct).ConfigureAwait(false);
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, ct)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // 连接已断/已取消: 心跳任务安静退出, 由接收循环负责收尾
        }
    }

    private static long CurrentUid()
    {
        var id = Svc.Session.Current.DedeUserID;
        return long.TryParse(id, out var uid) ? uid : 0;
    }
}
