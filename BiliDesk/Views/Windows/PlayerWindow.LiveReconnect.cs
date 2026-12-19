using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

public partial class PlayerWindow : FluentWindow
{
    // ------------------------------------------------------------ 直播断流自动重连(2026-12-03, issue #146)
    //
    // 现象: 看 CS2 赛事直播(259 直播间)时, 画面还在播、弹幕还在滚, 却弹出
    //       「已播完 + 重播」遮罩。
    //
    // 根因: B 站直播是一条长时间 FLV 长连接。断流 / CDN 节点轮换 / 转播切源
    //       (赛事在两个比赛之间切换导播)都会让 libvlc 发一次 EndReached,
    //       而这一场其实还在继续。旧代码把「直播 EOF」直接判成 Finished,
    //       于是界面进了播完态 —— 也就是 issue 截图里的那一幕。
    //
    // 修法: 直播的 EndReached 一律先自动重连(重取播放地址 → 起新 input),
    //       只有连续重连都失败(或取流接口明确说房间已下播)才落到失败重试态。
    //       **直播永远不会显示「已播完 + 重播」**。
    //
    // ★ 为什么不直接复用 LoadLiveAsync: 那条路会重新拉主播信息、重连弹幕 WS、
    //   重置整块界面。断流时弹幕连接通常还活着, 重连弹幕反而丢消息; 这里只需要
    //   "换一条视频流", 与「切换直播清晰度」的重建方式一致。

    /// <summary>一次断流最多自动重连几次(超过就交给失败遮罩上的「重试」)。</summary>
    private const int LiveReconnectMaxAttempts = 3;

    /// <summary>重连失败后的退避间隔: 首次很快(多是瞬时断流), 后面逐渐拉长。</summary>
    private static readonly int[] LiveReconnectBackoffMs = { 1_500, 3_000, 5_000 };

    /// <summary>
    /// 稳定播放超过这个时长, 才把本次断流的重连预算清零 ——
    /// 既能防止"连上 2 秒又断"的死循环, 又让稳定看了几分钟后偶发断流还能继续救。
    /// </summary>
    private const int LiveReconnectStableMs = 30_000;

    /// <summary>本次直播连接已经自动重连过几次(稳定播放后由 <see cref="NoteLivePlaying"/> 清零)。</summary>
    private int _liveReconnectAttempts;

    /// <summary>自动重连进行中: 防止重复的 EOF 事件叠起第二条重连链。</summary>
    private bool _liveReconnectInFlight;

    /// <summary>上一次 Playing 的时刻(用于判断重连后是否"真的稳定播过一段")。</summary>
    private long _livePlayingSince;

    /// <summary>
    /// 直播连接会话代次: 用户重开直播间 / 点「重试」重新加载流时 ++,
    /// 让还挂在 await 里的旧重连任务立即作废(否则两条流会互相抢播放器)。
    /// </summary>
    private int _liveConnectionGen;

    /// <summary>起播成功且累计稳定播放够久 → 清空重连预算。由 Playing 事件调用。</summary>
    private void NoteLivePlaying()
    {
        var now = Environment.TickCount64;
        if (_livePlayingSince > 0 && now - _livePlayingSince >= LiveReconnectStableMs)
            _liveReconnectAttempts = 0;
        _livePlayingSince = now;
    }

    /// <summary>换片 / 关窗时复位直播重连状态(由 ResetForNewMedia 调用)。</summary>
    private void ResetLiveReconnectState()
    {
        _liveReconnectAttempts = 0;
        _liveReconnectInFlight = false;
        _livePlayingSince = 0;
        _liveConnectionGen++;
        // 候选线路属于"上一场直播", 换片后不能再拿来轮换。
        _liveUrlCandidates = new List<string>();
        _liveUrlIndex = 0;
    }

    /// <summary>
    /// 从候选里挑下一条直播线路: **优先 host 与当前正在播的那条不同**, 并推进轮换游标。
    /// 候选为空返回 null(调用方退回接口给的第一条)。
    /// </summary>
    private string? PickNextLiveUrl(IReadOnlyList<string> candidates)
    {
        if (candidates == null || candidates.Count == 0) return null;
        if (candidates.Count == 1)
        {
            _liveUrlIndex = 0;
            return candidates[0];
        }

        // 先找"换一条线路"; 全都同 host(接口只给了一个 CDN)时退化成单纯轮换。
        var idx = LiveUrlRotation.FindAlternateIndex(candidates, _lastPlayUrl, _liveUrlIndex + 1);
        if (idx < 0) idx = LiveUrlRotation.NextIndex(_liveUrlIndex, candidates.Count);

        _liveUrlIndex = idx;
        return candidates[idx];
    }

    /// <summary>
    /// 直播收到 EOF: 判断还能不能自动重连, 然后行动。<b>始终不会进入「已播完」态。</b>
    /// </summary>
    private void HandleLiveEndReached()
    {
        if (_closing) return;

        var action = PlaybackEndPolicy.Decide(
            posMs: 0,
            durationMs: 0,
            isLive: true,
            seekPending: false,
            seekLooksUnlanded: false,
            seekRebuildTried: false,
            canResume: false,
            resumeCount: 0,
            resumeMax: 0,
            restartFromStartTried: false,
            hasPlayableSource: !string.IsNullOrEmpty(_lastPlayUrl),
            liveReconnectCount: _liveReconnectAttempts,
            liveReconnectMax: LiveReconnectMaxAttempts);

        if (action == PlaybackEndAction.ReconnectLive)
        {
            _ = ReconnectLiveAsync();
            return;
        }

        // 预算用完 / 地址都没了: 失败重试态, 绝不显示「已播完」。
        WriteLibVLCDebug("[Live] 断流且重连预算用完 → 失败重试态(不显示已播完)\n");
        StopLiveDanmaku();
        ShowFail("直播连接中断，请点击重试");
    }

    /// <summary>
    /// 直播断流自动重连: 重取播放地址 → Stop 旧 input → 起一条全新直播流。
    /// 不动弹幕连接(视频流断了弹幕往往还在, 重连 WS 反而会丢消息)。
    /// </summary>
    private async Task ReconnectLiveAsync()
    {
        if (_closing || !_isLive || _mpv == null || _liveReconnectInFlight || _switchingQuality) return;

        var roomId = _liveRoomId;
        if (roomId <= 0)
        {
            ShowFail("直播连接中断，请点击重试");
            return;
        }

        var gen = _liveConnectionGen;
        _liveReconnectInFlight = true;
        try
        {
            // ★ 循环条件看**累计**次数, 不是本次调用内的局部计数: 一次断流救回来后
            //   如果很快又断, 下一轮 ReconnectLiveAsync 必须接着上一轮的预算往下数,
            //   否则"断-连-断-连"会变成永远重连不完的死循环。
            while (_liveReconnectAttempts < LiveReconnectMaxAttempts)
            {
                if (!IsCurrentLiveSession(roomId, gen)) return;

                _liveReconnectAttempts++;
                ShowLoading("直播流中断，正在重连…");
                WriteLibVLCDebug(
                    $"[Live] 断流重连第 {_liveReconnectAttempts}/{LiveReconnectMaxAttempts} 次 room={roomId}\n");

                var (ok, err, url, actualQn, qualities, urls) =
                    await Svc.Api.GetLivePlayUrlAsync(roomId, _liveQn);
                if (!IsCurrentLiveSession(roomId, gen)) return;

                if (!ok || string.IsNullOrEmpty(url))
                {
                    // 接口明确说房间没开播: 这一场确实结束了, 再重试也没意义。
                    if (IsLiveOfflineError(err))
                    {
                        WriteLibVLCDebug($"[Live] 房间已下播({err}) → 直播已结束\n");
                        StopLiveDanmaku();
                        ShowFail("直播已结束");
                        return;
                    }
                    WriteLibVLCDebug($"[Live] 重连取流失败: {err}\n");
                }
                else
                {
                    // ★ 2026-12-05: 断流重连优先**换一条线路**(host 与刚才那条不同)。
                    //   以前每次都取 url_info[0], 线路劣化时会反复断在同一条上。
                    _liveUrlCandidates = urls;
                    var next = PickNextLiveUrl(urls) ?? url;
                    _lastPlayUrl = next;
                    _lastAudioUrl = null;   // 直播是单流, 没有独立音轨
                    _qualities.Clear();
                    _qualities.AddRange(qualities);
                    if (actualQn > 0) { _currentQn = actualQn; _liveQn = actualQn; }
                    FillQualityMenu(actualQn);

                    // 新 input 的媒体时间从 0 开始: 在飞的滚动弹幕时间轴对不上, 清掉
                    // (右侧聊天列表保留, 与「切换直播清晰度」同款)。
                    ResetLiveDanmakuLayer();

                    // LibVLC 3 里已有 input 时 play() 会被忽略, 必须先 Stop。
                    try { EngineStop(); } catch { /* 旧 input 可能已经拆解 */ }

                    // 直播缓冲自适应: 记一次断流, 之后同一条线路的 :live-caching 会加深。
                    BufferPolicy.ReportLiveReconnect(next);

                    if (PlayLiveStream(next, roomId))
                    {
                        WriteLibVLCDebug($"[Live] 重连起播成功 host={HostOf(next)}\n");
                        return;   // 遮罩由 Playing 事件收起
                    }
                    WriteLibVLCDebug("[Live] 重连取到地址但起播失败\n");
                }

                if (_liveReconnectAttempts < LiveReconnectMaxAttempts)
                {
                    var idx = Math.Min(_liveReconnectAttempts - 1, LiveReconnectBackoffMs.Length - 1);
                    await Task.Delay(LiveReconnectBackoffMs[idx]);
                    if (!IsCurrentLiveSession(roomId, gen)) return;
                }
            }

            WriteLibVLCDebug("[Live] 自动重连全部失败 → 失败重试态\n");
            StopLiveDanmaku();
            ShowFail("直播连接中断，请点击重试");
        }
        catch (Exception ex)
        {
            WriteLibVLCDebug($"[Live] 重连异常: {ex.Message}\n");
            if (!_closing) ShowFail("直播连接中断，请点击重试");
        }
        finally
        {
            _liveReconnectInFlight = false;
        }
    }

    /// <summary>重连任务每次 await 之后都要确认: 还是同一个直播会话、没换房间、没关窗。</summary>
    private bool IsCurrentLiveSession(long roomId, int gen)
        => !_closing && _isLive && roomId == _liveRoomId && gen == _liveConnectionGen;

    /// <summary>取流接口是否明确表示"房间没在直播"(主播下播 / 未开播)。</summary>
    private static bool IsLiveOfflineError(string? err)
        => !string.IsNullOrEmpty(err) &&
           (err.Contains("还没有开播", StringComparison.Ordinal) ||
            err.Contains("未开播", StringComparison.Ordinal) ||
            err.Contains("已下播", StringComparison.Ordinal));
}
