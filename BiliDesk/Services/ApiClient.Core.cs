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

// 本类按业务域拆成多个 partial 分片(纯移动、零逻辑改动):
//     · 改某个功能只需要打开对应分片 —— 评论在 Comment.cs, 弹幕在 Danmaku.cs, 取流在 Playurl.cs;
//     · partial 只是同一个类在编译期的拼接, 运行时行为与 private 互访能力和拆分前完全一致。
//   分片清单(按业务域):
//     Core        HttpClient / 基础请求(GetJsonAsync) / WBI 签名 / 设备指纹(buvid) / 风控预热
//     Feed        热门 / 分区 / 推荐 / 关注列表 / 视频详情
//     Season      视频合集(ugc_season)与相关视频
//     Playurl     取流(DASH/durl) / 音轨候选 / CDN 测速样本 / 清晰度名
//     Space       UP 主空间信息与投稿列表(含风控降级)
//     Danmaku     弹幕(protobuf 段接口)
//     User        登录态(nav) / 关系数 / 空间统计
//     Favorite    收藏夹列表(完整字段版, 「我的」页用)
//     Search      搜索(风控 voucher 降级链)与热搜
//     Interact    写操作: 点赞 / 投币 / 收藏 / 关注(POST + CSRF)
//     Comment     评论区: 读取 / 点赞点踩 / 回复
//     Live        直播: 列表 / 关注直播 / 播放地址
//     Message     私信: 会话 / 历史 / 发送 / 已读
//     Utils       JSON 解析辅助(GetStr/GetInt/GetLong 及宽松变体)
//     History     云端观看历史(视频 + 直播游标分页)
//     FavAndLater 删除/清空历史 + 收藏夹操作 + 稍后再看(含列表缓存)
//     Download    视频下载地址 / 观看进度上报 / 番剧追番(PGC) / 影视索引 / StripHtml 扩展
//     Online      视频实时在线观看人数(信息栏「N 人正在看」)

/// <summary>
/// 哔哩哔哩 API 客户端: 带浏览器 UA、Cookie、WBI 签名与风控降级逻辑。
/// </summary>
public partial class ApiClient
{
    /// <summary>
    /// 请求头里的 UA。
    ///
    /// 不要在结尾加上 "Edg/126.0.0.0" 这类浏览器品牌后缀 —— 实测(冷启动单请求)
    /// 同一个评论接口: 纯 Chrome UA 返回 20 条, 带 Edg 后缀直接 `-352`(风控)。
    /// 这类后缀会被 B 站的风控当成"非真实浏览器会话", 表现是接口时好时坏、返回被降级的短列表。
    /// 字符串本体收敛在 HttpDefaults 一份, 全项目所有出站请求共用同一份。
    /// </summary>
    private const string Ua = HttpDefaults.UserAgent;

    // bilibili 官方 JS 中的 mixinKey 置换表已移到 Helpers/Wbi.cs(纯函数, 可单测)

    private readonly HttpClient _http;
    private (string img, string sub)? _wbiKeys;
    private string? _buvid3;
    private string? _buvid4;

    /// <summary>
    /// 设备指纹领取的串行闸。
    ///
    /// 为什么需要: 进直播间时取流和直播弹幕是并行发起的(见 LoadLiveAsync),
    ///   两边都会 await <see cref="EnsureBuvidAsync"/>。冷启动时这一对是空的, 于是两条路
    ///   同时去打 spi 接口、各拿一对**全新**的 buvid 回来 —— 后写的那一对覆盖先写的,
    ///   内存与磁盘分叉, 等于这一台设备又换了一次身份(与 EnsureBuvidAsync 里那段
    ///   "推荐模型每次从零冷启动"是同一个后果)。
    /// ⇒ 用一把闸把它们串起来: 第一个进去的领, 后面的等它领完直接命中短路返回。
    /// </summary>
    private readonly SemaphoreSlim _buvidGate = new(1, 1);

    /// <summary>上一次 GetJsonAsync 解析 JSON 失败时的原始响应体(见 -2 分支)。</summary>
    private string? _lastNonJsonBody;

    public ApiClient()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Ua);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
    }

    // ---------------------------------------------------------------- 基础请求

    private async Task<(int code, string? msg, JsonElement? data)> GetJsonAsync(
        string url, Dictionary<string, string>? ps, bool sign = false, bool allowRetry = true,
        string? referer = null, bool fingerprint = true, string payloadKey = "data",
        int riskRetries = RiskRetryMax, string? cookieOverride = null,
        CancellationToken ct = default)
    {
        ps ??= new Dictionary<string, string>();
        if (sign)
        {
            var mixin = await GetMixinKeyAsync(ct).ConfigureAwait(false);
            if (mixin == null) return (-400, "WBI 密钥获取失败", null);
            SignParams(ps, mixin);
        }

        var fullUrl = url + "?" + string.Join("&",
            ps.Select(kv => $"{kv.Key}={Enc(kv.Value)}"));

        // 在 try 外声明: JSON 解析失败时 catch 里要靠它判断是不是 HTML 风控页
        byte[] bodyBytes = Array.Empty<byte>();
        var bodyOffset = 0;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, fullUrl);
            // fingerprint=false 时**故意不带**设备指纹 Cookie(见 GetCommentsAsync 的说明)
            // cookieOverride 非空 = 用**指定账号**的 Cookie(多账号补昵称/头像, 见 GetNavProfileAsync);
            //   此时不再叠加当前会话的设备指纹 —— 那是另一个账号的指纹, 混进来反而弄脏风控特征。
            // 无痕模式: 搜索类请求只带设备指纹, 不携带任何账号身份 Cookie (PiliPlus 同思路)。
            // 其它读接口与所有写操作仍走当前登录态, 主动操作不受影响。
            string cookie;
            if (cookieOverride != null) cookie = cookieOverride;
            else if (!fingerprint) cookie = "";
            else if (IncognitoService.Instance.IsActive && IsSearchUrl(url))
                cookie = AppendFingerprint(AnonymousDeviceCookie());
            else cookie = AppendFingerprint(SessionManager.Instance.BuildCookieHeader());
            if (cookie.Length > 0) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            // Referer 逐请求设置: 部分接口(如空间)校验 Referer 域名
            req.Headers.TryAddWithoutValidation("Referer", referer ?? "https://www.bilibili.com/");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            // 直接按 UTF-8 字节解析: 不必先 ReadAsStringAsync 解成字符串再 JsonDocument.Parse,
            //   每个响应都白付一份字符缓冲(信息流单页常 100KB+)。
            //   System.Text.Json 原生就是按 UTF-8 解析, 成功路径不需要那个字符串。
            bodyBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            // 防御性剥掉 UTF-8 BOM(有则从第 3 字节开始解析; 错误体还原用同一段偏移)
            bodyOffset = bodyBytes.Length >= 3
                         && bodyBytes[0] == 0xEF && bodyBytes[1] == 0xBB && bodyBytes[2] == 0xBF
                ? 3 : 0;
            int code;
            string? msg;
            JsonElement? data;
            using (var doc = JsonDocument.Parse(bodyBytes.AsMemory(bodyOffset)))
            {
                var root = doc.RootElement;
                code = root.TryGetProperty("code", out var c) ? c.GetInt32() : -999;
                msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() : null;
                // Clone: 脱离 JsonDocument 生命周期, 否则返回的是悬空引用
                //
                // payloadKey: 绝大多数接口把载荷放在根级 "data" 下, 但 PGC 那套不是 ——
                //   pgc/view/web/season 直接把内容放在根级 "result" 下, 压根没有 "data"。
                //   对它照常取 "data" 会拿到 null, 而接口明明返回 code=0 / message=success。
                //   调用方按接口的形状传 "result" 即可(见 GetBangumiDetailAsync)。
                data = root.TryGetProperty(payloadKey, out var d) &&
                       d.ValueKind != JsonValueKind.Null ? d.Clone() : null;
            }

            // WBI 签名过期(-403)时刷新密钥重试一次
            if (sign && allowRetry && code == -403)
            {
                _wbiKeys = null;
                _wbiRefreshTask = null;
                // fingerprint 必须原样透传(漏传会退回默认 true):
                //   故意不带指纹的调用方只有一个 —— 未登录评论(GetCommentsAsync, 匿名读评论
                //   不该留下设备痕迹)。它一旦撞上 -403, 重试就会突然带上指纹, 把"匿名访问"
                //   变成"带设备指纹访问", 正好与该调用点的用意相反。参数原样传下去才不会走样。
                return await GetJsonAsync(url, ps, sign: true, allowRetry: false,
                    referer: referer, fingerprint: fingerprint, payloadKey: payloadKey,
                    riskRetries: riskRetries, cookieOverride: cookieOverride, ct: ct).ConfigureAwait(false);
            }

            // -412「request was banned」= IP 级限流。
            // 实测同一请求会随机交替 code=0 / -412，固定睡 3s+1.5s 只会让交互起播无声卡 4.5 秒。
            // 改为短抖动快速重试两次（约 200ms → 700ms），总尝试次数不变，取消 token 立即生效。
            if (riskRetries > 0 && code == RiskRateLimitedCode)
            {
                var attempt = RiskRetryMax - riskRetries; // 0,1
                var delayMs = RiskBackoffMs + attempt * 450 + Random.Shared.Next(0, 120);
                System.Diagnostics.Debug.WriteLine(
                    $"[Api] {url} 命中 -412(IP 限流), 短退避 {delayMs}ms 后重试");
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                return await GetJsonAsync(url, ps, sign: sign, allowRetry: allowRetry,
                    referer: referer, fingerprint: fingerprint, payloadKey: payloadKey,
                    riskRetries: riskRetries - 1, cookieOverride: cookieOverride, ct: ct).ConfigureAwait(false);
            }

            // 退避重试之后**仍然是** -412: 说明限流窗口比我们退避的那一下更长。
            // 给一句能看懂的话, 别把 "request was banned" 这种裸英文甩给用户 ——
            // 它看起来像"账号被封了", 而实际只是"这个 IP 暂时请求过密"。
            if (code == RiskRateLimitedCode)
                return (code, "当前网络请求过于频繁(B站限流), 请稍候再试", data);

            return (code, msg, data);
        }
        catch (HttpRequestException ex)
        {
            return (-1, "网络请求失败: " + ex.Message, null);
        }
        catch (OperationCanceledException)
        {
            return (-3, "请求已取消", null);
        }
        catch (JsonException)
        {
            // 留下原始 body: 偶尔服务端回的不是 JSON 而是 HTML 风控页(HTTP 200),
            //   调用方需要看它长什么样才能区分"接口坏了"和"被风控了"(见 IsHtmlRiskPage)。
            //   只留前 4KB: 判断只看开头, 没必要把整页(可能 1MB)长期挂在静态字段上。
            _lastNonJsonBody = DecodeBodyHead(bodyBytes, bodyOffset);
            return (-2, "响应解析失败", null);
        }
    }

    /// <summary>把非 JSON 响应的前 4KB 解成文本, 供 <see cref="IsHtmlRiskPage"/> 判断(见 _lastNonJsonBody)。</summary>
    private static string DecodeBodyHead(byte[] bytes, int offset)
    {
        var len = Math.Min(Math.Max(bytes.Length - offset, 0), 4096);
        return len == 0 ? "" : Encoding.UTF8.GetString(bytes, offset, len);
    }

    // ---------------------------------------------------------------- WBI 签名

    private async Task<string?> GetMixinKeyAsync(CancellationToken ct = default)
    {
        var keys = _wbiKeys;
        if (keys == null)
        {
            Task refresh;
            lock (_wbiGate)
            {
                if (_wbiKeys == null)
                    _wbiRefreshTask ??= RefreshWbiKeysAsync();
                refresh = _wbiRefreshTask ?? Task.CompletedTask;
            }
            // 等待是共享的：一个调用方取消只取消自己的等待，不会把其他并发请求的 /nav 刷坏。
            try { await refresh.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { return null; }
            keys = _wbiKeys;
            if (keys == null) return null;
        }

        var (img, sub) = keys.Value;

        // mixin 只取置换后的前 32 位(算法本体见 Helpers/Wbi): 官方 JS 是"按表取 64 个字符,
        //   再截前 32"。大多数 wbi 接口对 w_rid 只是软校验(签错也返回数据), 只有直播弹幕的
        //   getDanmuInfo 才严格校验 —— 实测同一份参数: 64 位 mixin → code -352, 32 位 → code 0。
        //   别改回不截断的版本; 其它接口用 32 位同样能过(它们校验的就是这个官方值)。
        return Wbi.MixinKey(img, sub);
    }

    private readonly object _wbiGate = new();
    private Task? _wbiRefreshTask;

    private async Task RefreshWbiKeysAsync()
    {
        try
        {
            // 注意: nav 接口未登录时返回 -101, 但 data 里仍带有 wbi 密钥, 不能判 code==0
            var (_, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/nav", null).ConfigureAwait(false);
            if (data == null) return;

            if (data.Value.TryGetProperty("wbi_img", out var wi) &&
                wi.TryGetProperty("img_url", out var iu) &&
                wi.TryGetProperty("sub_url", out var su) &&
                iu.ValueKind == JsonValueKind.String &&
                su.ValueKind == JsonValueKind.String)
            {
                var img = NameOnly(iu.GetString()!);
                var sub = NameOnly(su.GetString()!);
                if (img.Length > 0 && sub.Length > 0) _wbiKeys = (img, sub);
            }
        }
        catch
        {
            // 忽略
        }
        finally
        {
            lock (_wbiGate) _wbiRefreshTask = null;
        }
    }

    private static string NameOnly(string url)
    {
        var idx = url.LastIndexOf('/');
        var file = idx >= 0 ? url[(idx + 1)..] : url;
        var dot = file.LastIndexOf('.');
        return dot > 0 ? file[..dot] : file;
    }

    private static void SignParams(Dictionary<string, string> ps, string mixin)
    {
        ps["wts"] = DateTimeOffset.Now.ToUnixTimeSeconds().ToString();
        var query = string.Join("&",
            ps.OrderBy(kv => kv.Key, StringComparer.Ordinal)
              .Select(kv => $"{kv.Key}={Enc(kv.Value)}"));
        ps["w_rid"] = Hashing.Md5Hex(query + mixin);
    }

    /// <summary>与 bilibili 前端一致的参数编码(等价 urllib.urlencode + 过滤!'()*)</summary>
    private static string Enc(string v)
    {
        var s = Uri.EscapeDataString(v)
            .Replace("%21", "!").Replace("%27", "'").Replace("%28", "(")
            .Replace("%29", ")").Replace("%2A", "*");
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is '!' or '\'' or '(' or ')' or '*') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- 设备指纹

    /// <summary>
    /// 获取设备指纹 Cookie(buvid3/buvid4, 降低风控 -352 触发概率的关键)。
    ///
    /// 这里有一个直接影响推荐准确度的要点: 优先复用已有那一对, 别每次都要新的。
    ///
    /// 为什么: 推荐系统靠 (buvid3 + buvid4) 认"这是同一台设备"。而
    /// `x/frontend/finger/spi` **每次调用都发一对全新的** —— 实测把已有的 buvid3/buvid4
    /// 带上再去调它, 它照样回吐两个新的, 完全不做 round-trip。所以每次启动都换一对,
    /// 等于每次开机都变成一台"从未见过的设备": 推荐模型每次从零冷启动,
    /// 用户看到的就是"推的东西东一榔头西一棒槌"。
    ///
    /// 现在的顺序: 内存 → 本地已存(session.json) → 两边都没有才真去请求 spi,
    /// 并把拿到的那一对**落盘**(见 SessionManager.SetBuvid4)。
    /// 于是正常使用下, 一台设备的身份是稳定的。
    /// </summary>
    public async Task EnsureBuvidAsync()
    {
        // 内存里这一对齐全, 直接用
        if (!string.IsNullOrEmpty(_buvid3) && !string.IsNullOrEmpty(_buvid4)) return;

        // 冷启动时取流与直播弹幕会并行进来(见 _buvidGate 的说明): 串行化, 只领一次。
        await _buvidGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 闸内再判一次: 等锁期间前一个调用可能已经领回来了。
            if (!string.IsNullOrEmpty(_buvid3) && !string.IsNullOrEmpty(_buvid4)) return;

            // 不全就先把本地存的补进来(buvid3 / buvid4 都可能只缺一个)
            var sess = SessionManager.Instance.Current;
            _buvid3 ??= sess.Buvid3;
            _buvid4 ??= sess.Buvid4;

            // 补齐后完整了 —— 不需要再打网络请求
            if (!string.IsNullOrEmpty(_buvid3) && !string.IsNullOrEmpty(_buvid4)) return;

            try
            {
                var (code, _, data) = await GetJsonAsync(
                    "https://api.bilibili.com/x/frontend/finger/spi", null);
                if (code == 0 && data != null)
                {
                    // 只补缺的那一半, 已有的绝不覆盖。
                    //   spi 一次给两个, 但已有的那个往往比它给的这个更"旧"、更被服务端认过 ——
                    //   假如本地只缺 buvid4(老版本升上来的用户就是这样), 无条件把 b_3 也收下,
                    //   就会出现"内存用新 buvid3、磁盘留旧 buvid3"的分叉:
                    //   下次启动读回来的是旧 buvid3 + 新 buvid4, 等于又换了一次设备身份。
                    if (string.IsNullOrEmpty(_buvid3) &&
                        data.Value.TryGetProperty("b_3", out var b3) &&
                        b3.ValueKind == JsonValueKind.String)
                    {
                        _buvid3 = b3.GetString();
                        if (!string.IsNullOrEmpty(_buvid3)) SessionManager.Instance.SetBuvid3(_buvid3);
                    }
                    if (string.IsNullOrEmpty(_buvid4) &&
                        data.Value.TryGetProperty("b_4", out var b4) &&
                        b4.ValueKind == JsonValueKind.String)
                    {
                        _buvid4 = b4.GetString();
                        // 必须落盘: 不存的话下次启动又变成一台新设备(见上面那段说明)
                        if (!string.IsNullOrEmpty(_buvid4)) SessionManager.Instance.SetBuvid4(_buvid4);
                    }
                }
            }
            catch
            {
                // 忽略
            }
        }
        finally
        {
            _buvidGate.Release();
        }
    }

    /// <summary>在 Cookie 基础上附加设备指纹(buvid3/buvid4)</summary>
    /// <summary>无痕模式下要匿名处理的请求: 搜索与搜索联想。</summary>
    private static bool IsSearchUrl(string url)
        => url.Contains("/search/", StringComparison.OrdinalIgnoreCase)
           || url.Contains("search.bilibili.com", StringComparison.OrdinalIgnoreCase)
           || url.Contains("/suggest", StringComparison.OrdinalIgnoreCase);

    /// <summary>只含设备指纹(buvid3/buvid4)的匿名 Cookie 串, 不含 SESSDATA / DedeUserID / csrf。</summary>
    private static string AnonymousDeviceCookie()
    {
        var s = SessionManager.Instance.Current;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(s.Buvid3)) parts.Add("buvid3=" + s.Buvid3);
        if (!string.IsNullOrEmpty(s.Buvid4)) parts.Add("buvid4=" + s.Buvid4);
        return string.Join("; ", parts);
    }

    private string AppendFingerprint(string cookie)
    {
        if (!string.IsNullOrEmpty(_buvid3) && !cookie.Contains("buvid3", StringComparison.Ordinal))
            cookie = cookie.Length > 0 ? cookie + "; buvid3=" + _buvid3 : "buvid3=" + _buvid3;
        if (!string.IsNullOrEmpty(_buvid4) && !cookie.Contains("buvid4", StringComparison.Ordinal))
            cookie = cookie.Length > 0 ? cookie + "; buvid4=" + _buvid4 : "buvid4=" + _buvid4;
        return cookie;
    }

    // ---------------------------------------------------------------- 写操作风控预热

    /// <summary>
    /// 从 Referer 推导 Origin。web 端每个 POST 都带它, 且必须与 Referer 同源。
    /// Referer 是页面地址(带路径), Origin 只要 origin 部分。
    /// </summary>
    private static string OriginFor(string? referer)
    {
        if (string.IsNullOrEmpty(referer)) return "https://www.bilibili.com";
        var i = referer.IndexOf("://", StringComparison.Ordinal);
        if (i < 0) return "https://www.bilibili.com";
        var rest = referer[(i + 3)..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? referer : referer[..(i + 3 + slash)];
    }

    /// <summary>写操作预热是否已经做过(每进程一次, 失败不重试以免拖慢用户点击)</summary>
    private bool _writeReady;

    /// <summary>
    /// B 站的 IP 级限流码: <c>-412 request was banned</c>
    ///
    /// 它不是账号/设备被封: 实测同一 IP 上"这一秒 -412、下一秒 code=0",
    ///   且完全不带 cookie 也照样被拦 ⇒ 与 buvid、登录态、参数都无关。
    ///   表现形式是短时间内请求过密, 退避一下就好(见 GetJsonAsync 里那处重试)。
    /// </summary>
    private const int RiskRateLimitedCode = -412;

    /// <summary>-412 命中后的短抖动基数(毫秒)；配合跳档约 200ms → 700ms，不再白等 4.5s。</summary>
    private const int RiskBackoffMs = 200;

    /// <summary>-412 最多重试几次(见 GetJsonAsync 里那处的实测依据)</summary>
    private const int RiskRetryMax = 2;

    /// <summary>
    /// 清掉内存里的设备指纹缓存(下次 <see cref="EnsureBuvidAsync"/> 会重新领并落盘)。
    ///
    /// 为什么需要它(退出登录再登录后风控又出现):
    ///   <see cref="EnsureBuvidAsync"/> 第一句是"内存里这一对齐全就直接返回" ——
    ///   这是为了"一台设备的身份稳定"(见该方法注释)。但退出登录会删掉 session.json,
    ///   而这个单例的 `_buvid3/_buvid4` 不会跟着清 ⇒ 重新登录后它直接短路,
    ///   既不重新领也不落盘 ⇒ 磁盘上 buvid 是空的, 写接口报风控。
    ///   由 <see cref="SessionManager.Clear"/> 调用。
    /// </summary>
    public void ResetBuvidCache()
    {
        _buvid3 = null;
        _buvid4 = null;
    }

    /// <summary>
    /// 供启动时调用的写操作预热(见 <see cref="EnsureWriteReadyAsync"/>)。
    ///
    /// 为什么要单独暴露: 预热放在"第一次点赞"那一刻的话, 那一次点击要多等
    ///   一个网络往返, 体感就是"点了没反应"。启动 1.5 秒后静默做掉, 用户无感。
    /// </summary>
    public Task WarmUpWriteAsync() => EnsureWriteReadyAsync();

    /// <summary>
    /// 当前屏幕分辨率(上报设备指纹用)。取不到就给一个常见的桌面值 ——
    /// 这个字段服务端只校验存在性, 不影响任何判断, 所以失败不需要重试。
    /// </summary>
    private static string ScreenRes()
    {
        try
        {
            var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds;
            return bounds is { } b ? $"{b.Width}x{b.Height}" : "1920x1080";
        }
        catch
        {
            return "1920x1080";
        }
    }

    /// <summary>
    /// 写操作(点赞/投币/收藏/三连)发出前的最后一道风控预热。
    ///
    /// 为什么需要它(冷门视频点赞报 -352 风控):
    ///   B 站的写接口有三层设备身份校验, 缺任何一层都可能 -352:
    ///     1) buvid3/buvid4 —— 光"有"不够, 还必须 POST 一次
    ///        `/x/internal/gaia-gateway/ExClimbWuzhi` 才算"激活";
    ///        未激活的指纹服务端视为无效, 读接口照过、写接口判风控。
    ///     2) b_nut / sid / buvid_fp / b_lsid —— 登录会话特征(已补到 Cookie 头)。
    ///     3) Origin 头 —— web 端 POST 都带, 缺了会被判成非浏览器客户端。
    ///
    /// 注意: "退出登录 → 重新扫码登录"这条路上 `EnsureBuvidAsync` 的内存短路曾导致
    ///   buvid 从未落盘(session.json 里是空的), 见 <see cref="ResetBuvidCache"/> 与
    ///   SessionManager.Clear —— 这才是冷启动后写接口报风控的真根因, 别再归咎于未激活指纹。
    ///
    /// 这个接口返回 `{"code":130212,"message":"130212","data":null}` 不是错误:
    ///   它是"已收到但不需要响应"的意思(bilibili-api issue #691), 之后写接口仍可正常放行,
    ///   不要因为看到非 0 码就以为激活失败而反复重试。
    ///
    /// 每进程只做一次且不阻塞失败: 预热失败就照常发写请求(退回预热前的行为),
    ///   绝不让"防风控"本身变成"不能点赞"。
    /// </summary>
    private async Task EnsureWriteReadyAsync()
    {
        if (_writeReady) return;
        _writeReady = true;   // 先置位: 失败也不重试(避免每次点赞都多打一次预热请求)

        // 第一层: 设备指纹必须存在(读接口已经在用, 通常已经是现成的)
        await EnsureBuvidAsync();

        // 第二层: 激活 buvid。**光拿到 buvid3/buvid4 不算激活** —— 还必须 POST 一次
        //   `/x/internal/gaia-gateway/ExClimbWuzhi` 把设备指纹上报, 服务端才认这个设备。
        //   未激活的指纹: 读接口照过、写接口判风控(这正是"能看不能赞"的根因之一)。
        //
        // 请求形态按社区实测文档(SocialSisterYi/bilibili-API-collect issue #933):
        //     POST https://api.bilibili.com/x/internal/gaia-gateway/ExClimbWuzhi
        //     Content-Type: application/x-www-form-urlencoded
        //     表单字段 payload = 一串 JSON(里面是 WebGL/分辨率/时间戳等设备特征)
        //     Cookie 需要 buvid3 / buvid4 / b_nut
        //   payload 里的编号字段服务端只校验存在性, 用公开常量即可。
        // 不需要登录态, 失败/无响应都不影响主流程。
        try
        {
            if (string.IsNullOrEmpty(_buvid3)) return;

            var cookie = "buvid3=" + _buvid3;
            if (!string.IsNullOrEmpty(_buvid4)) cookie += "; buvid4=" + _buvid4;
            var bNut = SessionManager.Instance.Current.BNut;
            if (!string.IsNullOrEmpty(bNut)) cookie += "; b_nut=" + bNut;

            // payload: 设备特征。分辨率用真实屏幕, 其余用公开常量(服务端只验存在性)。
            //   用 WinForms 的 Screen 而不是 WPF 的 SystemParameters: ApiClient 不依赖 WPF,
            //     而这是一个可能在非 UI 线程上跑的 Service(后台任务也直接调它)。
            var res = ScreenRes();
            var payload = "{\"3064\":1,\"5062\":\"" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                + "\",\"03bf\":\"https%3A%2F%2Fwww.bilibili.com%2F\",\"39c8\":\"333.1007.fp.risk\""
                + ",\"34f1\":\"\",\"d402\":\"\",\"654a\":\"\",\"6e7c\":\"" + res
                + "\",\"3c43\":{\"2673\":1,\"5766\":24,\"6527\":0,\"7003\":1,\"807e\":1}}";

            using var req = new HttpRequestMessage(HttpMethod.Post,
                "https://api.bilibili.com/x/internal/gaia-gateway/ExClimbWuzhi");
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["payload"] = payload
            });
            await _http.SendAsync(req);
        }
        catch
        {
            // 预热失败不阻塞: 见方法注释
        }
    }

}
