using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 哔哩哔哩 API 客户端: 带浏览器 UA、Cookie、WBI 签名与风控降级逻辑。
/// 由单文件拆成 17 个 partial 分片, 分片清单与动机见 ApiClient.Core.cs 头部说明。
/// </summary>
public partial class ApiClient
{
    /// <summary>
    /// 获取视频弹幕(protobuf 段接口)。
    ///
    /// 为什么用这个接口: /x/v1/dm/list.so 已被 B 站废弃, 多数视频返回 404 或空 XML。
    /// /x/v2/dm/web/seg.so 把弹幕按 6 分钟一段(segment)存储,
    /// 每段独立返回一份 protobuf 二进制, 需要按段号依次拉取再合并。
    ///
    /// 拉取策略:
    ///   - 已知视频总时长时只拉需要的前 N 段(6 分钟一段), 避免长视频白拉几十个请求;
    ///   - 各段并发请求(默认 4 并发), 明显快于串行;
    ///   - 单段失败不影响其它段, 尽力而为。
    /// </summary>
    /// <param name="cid">视频 cid</param>
    /// <param name="durationSec">视频总时长(秒), &lt;=0 时按最多 20 段拉</param>
    /// <param name="max">条数上限</param>
    /// <returns>按时间排序的弹幕(时间秒 / 文本 / 模式 / 颜色)</returns>
    public async Task<List<RawDanmaku>>
        GetDanmakuAsync(long cid, int durationSec = 0, int max = 6000, CancellationToken ct = default)
    {
        var result = new List<RawDanmaku>();

        // 启动硬超时: 单 SocketsHttpHandler 实例共用连接池, 超时设 15s 就够,
        // 但外层再兜一个, 防止某个段卡住时整页干等；外部取消(换片/关窗)会立刻联动取消所有段。
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);

        try
        {
            const int segLen = 360; // B 站弹幕固定 6 分钟一段
            var segCount = durationSec > 0
                ? Math.Max(1, (int)Math.Ceiling(durationSec / (double)segLen))
                : 20;
            segCount = Math.Min(segCount, 120); // 上限保护(12 小时)

            var segments = new List<RawDanmaku>[segCount];
            var sem = new SemaphoreSlim(4); // 并发闸门: 同时最多 4 个段请求

            var tasks = new List<Task>(segCount);
            for (var i = 0; i < segCount; i++)
            {
                var index = i; // 闭包捕获
                tasks.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        segments[index] = await FetchDanmakuSegmentAsync(cid, index + 1, cts.Token)
                            .ConfigureAwait(false) ?? new List<RawDanmaku>();
                    }
                    catch
                    {
                        segments[index] = new List<RawDanmaku>();
                    }
                    finally
                    {
                        sem.Release();
                    }
                }, cts.Token));
            }

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch { /* 个别段失败无所谓 */ }

            // 按段配额采样: 几小时的长视频弹幕上万, 若合并后从前往后填满 max 就停,
            // 后半段会一条都没有。段内先排序(等间隔抽样才有意义), 每段按
            // DanmakuQuota.PerSegmentQuota 抽, 最后整体再按时间排一次。总数不会超过 max。
            var nonEmpty = 0;
            foreach (var seg in segments)
                if (seg is { Count: > 0 }) nonEmpty++;
            if (nonEmpty == 0) return result;

            var quota = DanmakuQuota.PerSegmentQuota(max, nonEmpty);
            var merged = new List<RawDanmaku>();
            foreach (var seg in segments)
            {
                if (seg is not { Count: > 0 }) continue;
                seg.Sort((a, b) => a.Time.CompareTo(b.Time));
                DanmakuQuota.SampleInto(seg, quota, merged);
            }

            merged.Sort((a, b) => a.Time.CompareTo(b.Time));
            return merged;
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
        return result;
    }

    /// <summary>
    /// 发送一条点播视频弹幕。
    ///
    /// 接口: <c>POST https://api.bilibili.com/x/v2/dm/post</c>(表单编码)
    ///   · <c>type=1</c>(视频弹幕)、<c>oid=cid</c>、<c>bvid</c> 同时带上 —— web 端就是这么发的,
    ///     只给 bvid 或只给 cid 都可能被判参数不全;
    ///   · <c>progress</c> 是弹幕在时间轴上的落点(毫秒, 不是秒);
    ///   · <c>mode</c> 1 = 滚动; 4/5 是底部/顶部, 基础版只用滚动;
    ///   · <c>pool=0</c> 是普通弹幕池(字幕弹幕是另一个池, 不要混);
    ///   · <c>csrf</c> 由 <see cref="PostFormCodeAsync"/> 自动加。
    ///
    /// 为什么不本地插一条假弹幕当作成功回显:
    /// 服务端会正常入库, 但不会把这条推回客户端(视频弹幕没有直播 WS 那种回推通道)。
    /// 所以"上屏"必须由播放器在成功后自己补一条 —— 见 PlayerWindow.PublishOwnDanmaku。
    ///
    /// 失败不抛异常: 调用方只需要一句能看懂的提示。
    /// </summary>
    public async Task<(bool ok, string? err)> SendVideoDanmakuAsync(
        string bvid, long cid, string message, long progressMs,
        int mode = 1, uint color = 0xFFFFFF, int fontSize = 25)
    {
        var text = VideoDanmakuSendPolicy.NormalizeText(message);
        if (text.Length == 0) return (false, "弹幕内容不能为空");
        if (cid <= 0 || string.IsNullOrEmpty(bvid)) return (false, "缺少视频信息");
        if (!SessionManager.Instance.HasLogin) return (false, "请先登录后再发送弹幕");

        // mode 只接受 1/4/5(滚动/底部/顶部); 其它值一律按滚动处理, 避免用户点了没反应。
        var safeMode = mode is 4 or 5 ? mode : 1;
        var progress = Math.Max(0, progressMs);

        var (code, err) = await PostFormCodeAsync(
            "https://api.bilibili.com/x/v2/dm/post",
            new Dictionary<string, string>
            {
                ["type"] = "1",
                ["oid"] = cid.ToString(),
                ["bvid"] = bvid,
                ["msg"] = text,
                ["progress"] = progress.ToString(),
                ["mode"] = safeMode.ToString(),
                ["fontsize"] = Math.Clamp(fontSize, 12, 64).ToString(),
                ["color"] = Math.Clamp((int)color, 0, 0xFFFFFF).ToString(),
                ["pool"] = "0",
            },
            referer: $"https://www.bilibili.com/video/{bvid}");

        if (code == 0) return (true, null);
        return (false, VideoDanmakuSendPolicy.DescribeError(code, err));
    }

    /// <summary>拉取单个弹幕段并解析为 RawDanmaku 列表(失败返回 null)</summary>
    private async Task<List<RawDanmaku>?> FetchDanmakuSegmentAsync(
        long cid, int segmentIndex, CancellationToken ct)
    {
        try
        {
            var url = "https://api.bilibili.com/x/v2/dm/web/seg.so" +
                      $"?type=1&oid={cid}&segment_index={segmentIndex}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var cookie = AppendFingerprint(SessionManager.Instance.BuildCookieHeader());
            if (cookie.Length > 0) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", Ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

            // 该时间段没有弹幕时, B 站返回 HTTP 304 + 头 "Bili-Status-Code: -304"
            // (不是 200 带空 body)。这属于正常情况, 返回空列表而不是当失败处理。
            if ((int)resp.StatusCode == 304) return new List<RawDanmaku>();
            if (resp.Headers.TryGetValues("Bili-Status-Code", out var codes) &&
                codes.Any(c => c.Contains("-304")))
                return new List<RawDanmaku>();
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0) return new List<RawDanmaku>();

            return DanmakuParser.ParseSegReply(bytes);
        }
        catch
        {
            return null;
        }
    }

}
