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
/// 按职责拆成多个 partial 分片, 分片清单与动机见 ApiClient.Core.cs 头部说明。
/// </summary>
public partial class ApiClient
{

    /// <summary>
    /// 短视频的"本地合流"时长阈值(毫秒)。只对极短片(≤60 秒)生效。
    ///
    /// B 站的 DASH 把画面和声音分成两个文件, 播放器只能用 LibVLC 的 `input-slave` 把音轨挂上去 ——
    /// 那是两个各自独立的输入(各自解复用、时钟、EOF), 远距离 seek 恢复比单个本地文件慢得多。
    /// 本地合流的收益是 seek 更快更准; 但"下完再播"会把起播变成下载(3 分钟 1080P 约 20MB, 慢线路要十几秒),
    /// 所以只保留最划算的一档: ≤60 秒且 ≤8MB(见 ShortVideoCache.WorthCaching)才预下, 超过直接远端双流起播。
    /// (fMP4 尾段漏读问题已由 Media 级 `:demux=avformat` 修掉, 见 PlayerWindow.BuildMedia, 不再是合流的理由。)
    /// </summary>
    private const long ShortVideoRemuxThresholdMs = 60_000;

    /// <summary>
    /// 清晰度目录(可选请求)的最长等待时间。它只影响菜单, 绝不能让起播陪它一起等:
    /// 主 durl 地址已经拿到时, 目录晚到/被限流(GetJsonAsync 的 -412 退避最长 4.5s)
    /// 都不该拖住第一帧。超时就直接用 durl 自己的 accept_quality 兜底。
    /// </summary>
    private static readonly TimeSpan QualityCatalogTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 动态导航接口的增量查询(新动态红点用)。
    ///
    /// 接口仍是 feed/nav(扁平、轻量), 与综合动态列表(feed/all, 见 ApiClient.Dynamic.cs)分开:
    ///   · 可以带 `update_baseline` —— 接口会按这个基线返回 `update_num`(基线以上的新动态数),
    ///     这是 B 站自己统计的"有多少条新动态", 比本地拿 bvid 逐个比对可靠;
    ///   · 解析的是轻量的 <see cref="DynamicNavEntry"/>(id/mid/时间), 不需要视频卡片字段。
    ///
    /// 返回: 条目、下一页 offset、has_more、本次响应里的 update_baseline、update_num。
    /// </summary>
    public async Task<(bool ok, string? err, List<DynamicNavEntry>? entries,
        string? nextOffset, bool hasMore, string? updateBaseline, int updateNum)>
        GetDynamicNavAsync(string? offset = null, string? updateBaseline = null)
    {
        var entries = new List<DynamicNavEntry>();
        try
        {
            await EnsureBuvidAsync();
            var ps = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(offset)) ps["offset"] = offset;
            if (!string.IsNullOrEmpty(updateBaseline)) ps["update_baseline"] = updateBaseline;

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/nav", ps,
                sign: true, referer: "https://t.bilibili.com/");
            if (code != 0 || data == null)
                return (false, code == -101 ? "请先登录后查看动态" : (msg ?? "动态加载失败"),
                    null, null, false, null, 0);

            var d = data.Value;
            var hasMore = d.TryGetProperty("has_more", out var hm) &&
                          (hm.ValueKind == JsonValueKind.True ||
                           (hm.ValueKind == JsonValueKind.Number && hm.GetInt32() == 1));
            var next = d.TryGetProperty("offset", out var off) && off.ValueKind == JsonValueKind.String
                ? off.GetString() : null;
            var baseline = d.TryGetProperty("update_baseline", out var ub) &&
                           ub.ValueKind == JsonValueKind.String
                ? ub.GetString() : null;
            var updateNum = d.TryGetProperty("update_num", out var un) &&
                            un.ValueKind == JsonValueKind.Number
                ? un.GetInt32() : 0;

            if (d.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in list.EnumerateArray())
                {
                    var entry = ParseDynamicNavEntry(e);
                    if (entry != null) entries.Add(entry);
                }
            }
            return (true, null, entries, next, hasMore, baseline, updateNum);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, ex.Message, null, null, false, null, 0);
        }
    }

    /// <summary>把一条动态解析成红点判断用的轻量元数据。</summary>
    private static DynamicNavEntry? ParseDynamicNavEntry(JsonElement e)
    {
        try
        {
            var id = GetStr(e, "id_str");
            if (id.Length == 0)
            {
                // 旧形态偶尔把 id 放在 rid; 用数字转字符串兜底。
                var rid = GetLong(e, "rid");
                if (rid > 0) id = rid.ToString();
            }
            if (id.Length == 0) return null;

            var mid = 0L;
            if (e.TryGetProperty("author", out var au) && au.ValueKind == JsonValueKind.Object)
                mid = GetLongLoose(au, "mid");
            if (mid <= 0) mid = GetLongLoose(e, "uid");
            if (mid <= 0) return null;

            var authorName = "";
            if (e.TryGetProperty("author", out var auName) && auName.ValueKind == JsonValueKind.Object)
                authorName = GetStr(auName, "name");
            if (authorName.Length == 0) authorName = GetStr(e, "uname");

            // 头像: 与 author.name 同一个对象里的 author.face; 扁平形态偶尔
            // 把它放在顶层 face, 一并兜底。Normalize 统一 http→https,
            // 与 portal 解析(GetRecentUpdatedUpsAsync)里对 face 的处理保持一致。
            var authorFace = "";
            if (e.TryGetProperty("author", out var auFace) && auFace.ValueKind == JsonValueKind.Object)
                authorFace = UrlUtil.Normalize(GetStr(auFace, "face"));
            if (authorFace.Length == 0) authorFace = UrlUtil.Normalize(GetStr(e, "face"));

            var flatType = 0;
            var typeText = GetStr(e, "type");
            if (typeText.Length > 0) int.TryParse(typeText, out flatType);
            else if (e.TryGetProperty("type", out var tv) && tv.ValueKind == JsonValueKind.Number)
                flatType = tv.GetInt32();

            var bvid = flatType == 8 ? DynamicParser.ExtractBvidFromJumpUrl(GetStr(e, "jump_url")) : "";
            if (bvid.Length == 0) bvid = GetStr(e, "bvid");

            // 复用视频那边的 pub_time 解析(相对时间反推 + 原文), 返回的 Pubdate 是近似秒。
            var tmp = new VideoItem();
            ReadDynamicPubTime(e, tmp);

            return new DynamicNavEntry
            {
                Id = id,
                Mid = mid,
                AuthorName = authorName,
                AuthorFace = authorFace,
                Pubdate = tmp.Pubdate,
                Bvid = bvid,
                Type = flatType,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 动态条目的发布时间。两条解析路径的字段名不一样, 都收敛到这里, 免得各写一份漂移:
    ///   · modules 路径: module_author.pub_ts(时间戳) + pub_time(排好版的文本)
    ///   · 扁平路径:     只有 pub_time
    /// pub_time 多数是"2小时前"这种文本, 但也见过把时间戳当字符串给的形态 ——
    /// 纯数字就按时间戳用, 否则原样当展示文本(见 VideoItem.PubTimeLabel / PubText)。
    /// </summary>
    private static void ReadDynamicPubTime(JsonElement e, VideoItem item)
    {
        item.Pubdate = GetLong(e, "pub_ts");
        var t = GetStr(e, "pub_time");
        if (t.Length == 0) return;
        if (item.Pubdate <= 0)
        {
            // 纯数字 = 接口真给了时间戳(实测见过这种形态) ⇒ 是精确值
            if (long.TryParse(t, out var ts) && ts > 0) item.Pubdate = ts;
            else
            {
                // 从 "2小时前" 反推 ⇒ 近似值, 悬停提示要加"约"
                item.Pubdate = ParseDynamicTime(t);
                item.PubDateApprox = item.Pubdate > 0;
            }
        }
        // 原文一律留一份(即使已经算出了时间戳): 卡片上直接显示用接口原文, 悬浮才看精确时间
        // (见 VideoItem.PubText); Pubdate 那份供悬停提示和"按时间排序"等使用。
        item.PubTimeLabel = t;
    }

    /// <summary>
    /// 把动态接口的 `pub_time` 文本换算成大致的时间戳。
    ///
    /// 接口常见写法: "刚刚" / "27分钟前" / "2小时前" / "昨天 18:54" / 更早的 "09-20"、"yyyy-MM-dd HH:mm"。
    /// 接口只给这个展示文本, 不给时间戳。相对文本只能拿本机当前时间反推(与本机时钟差几分钟属正常, 不做校准);
    /// 换算出的 Pubdate 供悬停提示和"按时间排序"使用, 直接显示仍用原文(见 VideoItem.PubText)。
    /// 认不出来返回 0, 由调用方回落原文。
    /// </summary>
    private static long ParseDynamicTime(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return 0;
        var now = DateTime.Now;
        if (s == "刚刚") return ToEpoch(now);

        if (s.EndsWith("分钟前", StringComparison.Ordinal) &&
            int.TryParse(s[..^3], out var min)) return ToEpoch(now.AddMinutes(-min));
        if (s.EndsWith("小时前", StringComparison.Ordinal) &&
            int.TryParse(s[..^3], out var hr)) return ToEpoch(now.AddHours(-hr));
        if (s.EndsWith("天前", StringComparison.Ordinal) &&
            int.TryParse(s[..^2], out var day)) return ToEpoch(now.AddDays(-day));

        // "昨天 18:54" / "昨天"
        if (s.StartsWith("昨天", StringComparison.Ordinal))
        {
            var rest = s.Length > 2 ? s[2..].Trim() : "";
            var d = now.Date.AddDays(-1);
            if (rest.Length > 0)
            {
                if (!DateTime.TryParseExact(rest, "HH:mm",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var t2)) return 0;
                d = d.AddHours(t2.Hour).AddMinutes(t2.Minute);
            }
            return ToEpoch(d);
        }

        // 绝对日期: "09-20" / "09-20 14:30" / "yyyy-MM-dd" / "yyyy-MM-dd HH:mm"
        string[] patterns = { "MM-dd HH:mm", "MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" };
        foreach (var p in patterns)
        {
            if (!DateTime.TryParseExact(s, p, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var d)) continue;
            // 没带年份的写法按"今年"算(接口用这种写法时指的就是今年)。
            // 但必须挡住跨年: 一月初看到接口给的 "12-31", 按今年算会得到未来时间(悬停显示明年、排序排到最前);
            // 比"现在"还晚就说明指的是去年。
            if (p.StartsWith("MM"))
            {
                d = new DateTime(now.Year, d.Month, d.Day, d.Hour, d.Minute, 0);
                if (d > now) d = d.AddYears(-1);
            }
            return ToEpoch(d);
        }
        return 0;
    }

    private static long ToEpoch(DateTime local)
        => new DateTimeOffset(local).ToUnixTimeSeconds();

    /// <summary>一条 DASH 音轨候选(普通 AAC / 杜比 / Hi-Res 无损)。</summary>
    private sealed class AudioCandidate
    {
        public int Id { get; init; }
        public long Bandwidth { get; init; }
        public string Codecs { get; init; } = "";
        public bool FromFlac { get; init; }
        public bool FromDolby { get; init; }
        public JsonElement Json { get; init; }
        public List<string> Urls { get; init; } = new();
    }

    /// <summary>音轨优先级: 无损 > 杜比 > 192K/132K/64K AAC。</summary>
    private static int AudioRank(AudioCandidate a)
    {
        if (a.FromFlac) return 400;
        if (a.FromDolby) return 300;
        return a.Id switch
        {
            30280 => 200,   // 192K
            30232 => 180,   // 132K
            30216 => 160,   // 64K
            _ => 100
        };
    }

    /// <summary>
    /// 按指定档位打分。返回值 int.MinValue = 这一档被排除(不参与比较)。
    ///
    /// 降级规则(与画质那边同一套思路):
    ///   · 精确命中指定档 → 最高分(1000 + 档位高度), 保证一定排第一;
    ///   · 比指定档低的可用档 → 500 + 高度, 取其中最高的那条(宁可低也不要没有);
    ///   · 比指定档高的可用档 → 100 + 高度, 只有在"低的都没有"时才会用到
    ///     (例如选了 132K, 而这条视频只有无损 —— 有声音总比没声音好)。
    /// 不能直接用 AudioRank: 那个是"音质绝对值排序", 无法表达"指定档位就要那个码率(省带宽/设备兼容)"。
    /// </summary>
    private static int AudioRank(AudioCandidate a, AudioTier wanted)
    {
        if (wanted == AudioTier.Auto) return AudioRank(a);
        var wantLevel = AudioPreference.LevelOf((int)wanted);
        var level = AudioPreference.LevelOf(a.Id);
        // flac/dolby 节点里的 id 实测就是 30251/30250, 但兜底按来源再确认一次 ——
        // 某些视频的 dolby 节点 id 可能是别的值(接口历史上变过), 不能只信 id。
        if (a.FromFlac && level < AudioPreference.LevelOf(30251)) level = AudioPreference.LevelOf(30251);
        if (a.FromDolby && level < AudioPreference.LevelOf(30250)) level = AudioPreference.LevelOf(30250);

        if (level == wantLevel) return 1000 + level;
        if (level < wantLevel) return 500 + level;
        return 100 + level;
    }

    /// <summary>
    /// 把 dash.audio / dash.dolby.audio / dash.flac.audio 里的一段节点收进候选表。
    /// flac.audio 是对象而不是数组, dolby.audio 是数组 —— 两种都认。
    /// B 站同时给 baseUrl/backupUrl 与 base_url/backup_url, 两套字段都要读。
    /// </summary>
    private static void CollectAudioCandidates(List<AudioCandidate> into, JsonElement node,
        bool fromFlac, bool fromDolby)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in node.EnumerateArray())
                CollectAudioCandidates(into, a, fromFlac, fromDolby);
            return;
        }
        if (node.ValueKind != JsonValueKind.Object) return;

        var urls = new List<string>();
        var baseUrl = GetStr(node, "baseUrl");
        if (baseUrl.Length == 0) baseUrl = GetStr(node, "base_url");
        if (baseUrl.Length > 0) urls.Add(baseUrl);

        var backup = node.TryGetProperty("backupUrl", out var bu) ? bu : default;
        if (backup.ValueKind != JsonValueKind.Array && node.TryGetProperty("backup_url", out var bu2))
            backup = bu2;
        if (backup.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in backup.EnumerateArray())
            {
                var s = u.GetString();
                if (!string.IsNullOrEmpty(s) && !urls.Contains(s)) urls.Add(s);
            }
        }
        if (urls.Count == 0) return;

        into.Add(new AudioCandidate
        {
            Id = GetInt(node, "id"),
            Bandwidth = GetLong(node, "bandwidth"),
            Codecs = GetStr(node, "codecs"),
            FromFlac = fromFlac,
            FromDolby = fromDolby,
            Json = node,
            Urls = urls,
        });
    }

    /// <summary>
    /// 「最近更新的关注 UP」列表(新动态红点用)。
    ///
    /// 接口: GET /x/polymer/web-dynamic/v1/portal
    ///   data.up_list = [{ mid, uname, face, has_update }] —— B 站自己统计的
    ///   "这个 UP 最近有没有更新", 服务端判定, 不依赖本地基准。
    ///
    /// 需要它而不能只靠 feed/nav: feed/nav 只返回近期动态(通常几天内), 关注人数多时更早的更新会被挤出动态流,
    /// 红点永远亮不起来。portal 的 up_list 覆盖面更广, 用来给"有没有新动态"打底; feed/nav 的 id 用来算条数。
    /// face 字段要留着: 左栏的未读占位行(还没被分页加载出来的 UP)只能从这里拿头像,
    /// 缺了它那一格会显示别人的头像(虚拟化回收时旧图没清掉)。
    /// </summary>
    public async Task<(bool ok, string? err, List<(long mid, string name, string face, bool hasUpdate)>? ups)>
        GetRecentUpdatedUpsAsync()
    {
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/polymer/web-dynamic/v1/portal",
                new Dictionary<string, string>(),
                referer: "https://t.bilibili.com/");
            if (code != 0 || data == null)
                return (false, code == -101 ? "请先登录" : (msg ?? "请求失败"), null);

            var ups = new List<(long, string, string, bool)>();
            if (data.Value.TryGetProperty("up_list", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in list.EnumerateArray())
                {
                    var mid = GetLongLoose(e, "mid");
                    if (mid <= 0) continue;
                    var hasUpdate = e.TryGetProperty("has_update", out var hu) &&
                                    (hu.ValueKind == JsonValueKind.True ||
                                     (hu.ValueKind == JsonValueKind.Number && hu.GetInt32() == 1));
                    ups.Add((mid, GetStr(e, "uname"), UrlUtil.Normalize(GetStr(e, "face")), hasUpdate));
                }
            }
            return (true, null, ups);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>获取视频播放地址。
    /// 优先 DASH 流(最高可用清晰度), 视频/音频分离——播放器用 input-slave 合并音轨;
    /// DASH 完全不可用时回退 durl 单流。
    /// 返回 (ok, err, 主 url、备选 urls、时长、可用清晰度列表、实际返回的清晰度、
    /// 音轨 url(仅 DASH)、以及短视频的本地合流规格(非 null 表示播放器可以去下它并
    /// 合成本地文件, 见 ShortVideoCache))。
    ///
    /// 以 `(bool ok, string? err, ...)` 开头与本类其它方法一致, 失败原因(网络失败/大会员专属/
    /// 该清晰度无 DASH 也无 durl)能直接透给调用方。
    /// </summary>
    /// <param name="audioTier">
    /// 指定的音质档位(播放器音质按钮)。
    /// null / <see cref="AudioTier.Auto"/> = 走"无损 &gt; 杜比 &gt; 192K &gt; 132K &gt; 64K"排序;
    /// 指定档位时只取那一档, 该档不可用则降到不高于它的最高可用档
    /// (见下方选轨分支), 与画质那边的降级规则同一套思路。
    /// </param>
    /// <param name="needFullQualityMenu">
    /// 首次加载时是否补一份完整的清晰度目录。
    /// 只在 ≤720P 的 durl 主路上有意义: durl 封顶 720P, 它的 accept_quality 不足以
    /// 支撑菜单(见 <see cref="FetchDashQualityCatalogAsync"/>)。切档不需要传 ——
    /// 播放器会把新取到的档位合并进已有菜单, 见 Helpers.QualityMenuPolicy。
    /// </param>
    /// <param name="forceDash">
    /// 跳过「≤720P 优先走 durl 合流单流」这条优化, 直接用 DASH 分片流(卡片悬停预览)。
    ///
    /// 预览必须强走 DASH: durl 对长视频是一个整段巨型 MP4(52 小时稿件 qn=16 单文件约 201MB),
    /// libvlc 用 avformat 打开这种远端大文件要先探测/扫描索引, 首帧会拖很久甚至出不来;
    /// 而 DASH 是 fMP4 分片, 从第一片就能起播, 与时长无关。预览只输出 480×270 软解画面, 360P 分片够用。
    /// 默认 false, 不影响播放器既有的取流策略。
    /// </param>
    public Task<(bool ok, string? err, string? url, List<string> backups, long durationMs,
        List<(int qn, string label)> qualities, int actualQn, string? audioUrl, DashStreams? remux,
        long lastPlayMs, long lastPlayCid, List<int> audioIds, int actualAudioId)>
        GetPlayUrlAsync(string bvid, long cid, int qn = 80, AudioTier? audioTier = null,
            bool needFullQualityMenu = false, bool forceDash = false, CancellationToken ct = default)
        => Task.Run(() => GetPlayUrlCoreAsync(bvid, cid, qn, audioTier, needFullQualityMenu, forceDash, ct));

    private async Task<(bool ok, string? err, string? url, List<string> backups, long durationMs,
        List<(int qn, string label)> qualities, int actualQn, string? audioUrl, DashStreams? remux,
        long lastPlayMs, long lastPlayCid, List<int> audioIds, int actualAudioId)>
        GetPlayUrlCoreAsync(string bvid, long cid, int qn, AudioTier? audioTier,
            bool needFullQualityMenu, bool forceDash, CancellationToken ct)
    {
        var qualities = new List<(int qn, string label)>();
        try
        {
            await EnsureBuvidAsync();

            // 音质流的开关同时决定 fnval: 4048 才会带出 dash.flac / dash.dolby。
            // 放在 durl 分支之前, 清晰度目录请求也要用它决定 fnval(与主 DASH 取流一致)。
            var wantHighQualityStreams = Svc.Settings.PreferHighQualityAudio ||
                (audioTier != null && AudioPreference.Normalize(audioTier ?? AudioTier.Auto) != AudioTier.Auto);

            // durl 合流单流按需优先(仅 ≤720P)。
            //
            // DASH 双流要用 `:input-slave` 把音轨挂到视频流上, 而 libvlc 3.0.20 在带 input-slave 的组合下,
            // 对 frag-MP4 的远距离 seek 会内部失败(cannot seek ⇒ 位置掉回开头), 表现为"拖过去又跳回去、画面卡死"。
            // durl(fnval=1) 是音视频已合流的单个 MP4, 不需要 input-slave; 配 `:demux=avformat` 后远距离 seek 准确。
            // 代价: durl 封顶 720P(带不带 ApplyTryLook 都一样), 只有确实要 ≤720P 时才值得走 durl。
            //
            // 两个必须避开的坑:
            //   ① 不能"无条件先试 durl": 默认档 1080P 时 durl 只返回 [64,16], `actualQn` 变 64,
            //      播放器又用 actualQn 覆盖 `_currentQn`(见 FillQualityMenu), 之后每条视频都被钉死在 720P。
            //      durl 的 accept_quality 只代表这条通道(封顶 720P), 不能当成整条视频的档位目录:
            //      首次加载用 FetchDashQualityCatalogAsync 并行补一份完整目录, 切档靠播放器合并旧列表(QualityMenuPolicy)。
            //   ② AutoQn(=0) 不是最低画质, 而是"自动(最高可用)"(见 QualityPreference, 内部换算成 120/4K)。
            //      判"是否 ≤720P"必须先排除它 —— 直接写 `qn <= 64` 会把 0 也吃进去, 默认就落进 durl 那条路。
            var isAuto = qn == QualityPreference.AutoQn;
            if (!isAuto && qn <= 64 && !forceDash)
            {
                // 目录请求与 durl 并行: 只在首次加载(needFullQualityMenu)时发,
                // 起播延迟取两者较慢的那个, 而不是两次请求相加。失败返回空表, 下面回退
                // 到 durl 自己的 accept_quality, 不影响能不能播。
                var catalogTask = needFullQualityMenu
                    ? FetchDashQualityCatalogAsync(bvid, cid, wantHighQualityStreams, ct)
                    : null;

                var (mUrl, mBackups, mQn, mQualities, durMux, lastPlayMsMux, lastPlayCidMux) =
                    await FetchMuxedAsync(bvid, cid, qn, ct);
                // durl 会静默降档: 部分视频 qn=32 时 durl 返回 accept_quality=[64,16]、quality=16
                // (480P 单流往往只在 DASH 里有), 直接播会变成"点了 480 却在放 360"。
                // 所以只有 durl 真的给到请求档位(或更高)才用, 否则落到下面的 DASH 重新按 qn 选流。
                var durlHonored = MuxedQualityPolicy.HonorsRequest(qn, mQn, mQualities);
                if (!string.IsNullOrEmpty(mUrl) && !durlHonored)
                    System.Diagnostics.Trace.WriteLine(
                        $"[Muxed] qn={qn} 被服务端降级到 {mQn}, 改走 DASH 保证清晰度");
                if (!string.IsNullOrEmpty(mUrl) && durlHonored)
                {
                    // 菜单优先级: DASH 目录 > durl 的 accept_quality。
                    //   durl 列表只到 720P, 用它会把 1080P/4K 从菜单里抹掉。
                    List<(int qn, string label)> menu;
                    if (catalogTask != null)
                    {
                        // 目录是可选增强: 限时等待, 超时就用 durl 自己的列表, 不拖住起播。
                        try { menu = await catalogTask.WaitAsync(QualityCatalogTimeout); }
                        catch (TimeoutException) { menu = FilterPlayableQualities(mQualities); }
                    }
                    else menu = FilterPlayableQualities(mQualities);
                    if (menu.Count == 0 && mQualities.Count > 0)
                        menu = FilterPlayableQualities(mQualities);
                    // durl 实际拿到的档位必须在菜单里(目录偶尔可能漏掉这一档)
                    if (mQn > 0 && !menu.Any(q => q.qn == mQn))
                    {
                        menu.Add((mQn, QnToLabel(mQn)));
                        menu.Sort((a, b) => b.qn.CompareTo(a.qn));
                    }
                    if (menu.Count > 0) qualities = menu;
                    return (true, null, mUrl, mBackups, durMux, qualities, mQn, null, null,
                        lastPlayMsMux, lastPlayCidMux, new List<int>(), 0);
                }
                // durl 取不到(多段切片/大会员/该档无源) → 落到下面的 DASH, 行为与手术前一致
            }

            // ---- DASH: 清晰度不受 html5 平台 720P 限制 ----
            // fnval=4048 才带出全部 DASH 流, 否则拿不到
            // dash.flac(30251 Hi-Res 无损) / dash.dolby(30250 杜比)。
            // 关闭「优先高音质音轨」时仍用 16, 避免改变视频流集合 ——
            // 除非在播放器里明确指定了音质档位(那时必须带 4048, 否则选无损等于没选)。
            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = qn.ToString(),
                ["fnval"] = wantHighQualityStreams ? "4048" : "16",
                ["fnver"] = "0",
                ["fourk"] = "1"
            };
            ApplyTryLook(ps);
            var (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true, ct: ct);
            if (code == 0 && data != null &&
                data.Value.TryGetProperty("dash", out var dash) && dash.ValueKind == JsonValueKind.Object)
            {
                long dur = data.Value.TryGetProperty("timelength", out var tl) && tl.ValueKind == JsonValueKind.Number
                    ? tl.GetInt64() : 0;

                // 上次播放进度(毫秒)与上次播放的分 P cid。B 站网页版就是靠这两个字段做续播的;
                // 拿流时顺手带回, 不需要再发一次历史接口。
                long lastPlayMs = 0, lastPlayCid = 0;
                if (data.Value.TryGetProperty("last_play_time", out var lpt) &&
                    lpt.ValueKind == JsonValueKind.Number)
                    lastPlayMs = lpt.GetInt64();
                if (data.Value.TryGetProperty("last_play_cid", out var lpc) &&
                    lpc.ValueKind == JsonValueKind.Number)
                    lastPlayCid = lpc.GetInt64();

                string? videoUrl = null, audioUrl = null;
                var backups = new List<string>();
                int chosenQn = 0;
                // 可选音轨 id 列表(从高到低)与最终选中的 id —— 播放器的音质弹层用。
                var audioIds = new List<int>();
                var actualAudioId = 0;
                // 短视频做本地合流要用到这几项(码率用于估算体积, 其余写进容器)
                JsonElement? chosen = null;
                JsonElement? chosenAudio = null;

                if (dash.TryGetProperty("video", out var videos) && videos.ValueKind == JsonValueKind.Array)
                {
                    // 收集可用清晰度(按 id 去重, 从高到低)
                    var seen = new HashSet<int>();
                    foreach (var v in videos.EnumerateArray())
                    {
                        var id = GetInt(v, "id");
                        if (id > 0 && seen.Add(id))
                            qualities.Add((id, QnToLabel(id)));
                    }
                    qualities.Sort((a, b) => b.qn.CompareTo(a.qn));
                    // 菜单只列能正常渲染的档: 杜比视界/HDR/8K 在这里挡掉。
                    // fnval=4048 是为了音轨(无损/杜比)才带上的, 它顺带把这三档视频流也
                    // 放进了 dash.video; 但播放器渲染不了它们, 列出来只会让人点了发现
                    // 画面发灰/卡死。选流逻辑不受影响(见下面的兜底)。
                    FilterPlayableQualities(qualities);

                    // 选流: 不超过请求 qn 的最高清晰度; 同档优先 HEVC。
                    //
                    // 同档优先 hevc 而不是 avc: 同一档清晰度服务端同时给 avc 与 hevc 两条流时,
                    // hevc 声明码率约为 avc 的一半(如 id=80 1080P: avc 2.67Mbps / hevc 1.34Mbps; 4K 档省 44%),
                    // 同画质下数据量少一半左右, 显著减少起播/跳转的缓冲。硬解(VLC 默认 avcodec-hw=any)
                    // 对 hevc 与 avc 同样支持, 不是拿兼容性换速度。
                    // av01(若有)排在最后: 体积更小但硬解支持面窄, 不主动选。
                    JsonElement best = default; int bestId = 0; int bestRank = -1;
                    foreach (var v in videos.EnumerateArray())
                    {
                        var id = GetInt(v, "id");
                        var codec = GetStr(v, "codecs");
                        if (id <= 0 || id > qn) continue;
                        var rank = CodecRank(codec);
                        if (bestId == 0 || id > bestId || (id == bestId && rank > bestRank))
                        {
                            best = v; bestId = id; bestRank = rank;
                        }
                    }
                    // 请求的 qn 不可用时取最高档(同档仍按上面的编码优先级挑)
                    // 兜底也要守住"自动不落进杜比视界/HDR/8K"这条规则:
                    // 直接取整个列表的最高一条时, 视频里有 DV 流会挑中 126; 而这条路径的触发条件
                    // 恰恰是"qn 太低/该档没源", 此时最不想要的就是一条渲染不了的高档流。
                    // 所以先只在"常规档"里挑, 整条视频真的只有 DV/HDR/8K 时才退回最高档(宁可播也别什么都不播)。
                    if (bestId == 0 && videos.GetArrayLength() > 0)
                    {
                        var foundRegular = false;
                        foreach (var v in videos.EnumerateArray())
                        {
                            var id = GetInt(v, "id");
                            if (id <= 0 || QualityPreference.IsUnsupportedTier(id)) continue;
                            var rank = CodecRank(GetStr(v, "codecs"));
                            if (!foundRegular || id > bestId || (id == bestId && rank > bestRank))
                            {
                                best = v; bestId = id; bestRank = rank;
                                foundRegular = true;
                            }
                        }
                        if (!foundRegular)
                        {
                            foreach (var v in videos.EnumerateArray())
                            {
                                var id = GetInt(v, "id");
                                var rank = CodecRank(GetStr(v, "codecs"));
                                if (id > bestId || (id == bestId && rank > bestRank))
                                {
                                    best = v; bestId = id; bestRank = rank;
                                }
                            }
                        }
                    }
                    if (bestId > 0)
                    {
                        // 线路选择交给 CdnService(设置页可配)。
                        // 它负责三件事: 按用户策略(跟随服务端/手动指定)选线路、
                        // 剔除 PCDN、候选全被过滤时回退。详细依据见 Services/CdnService.cs。
                        // 不能只靠"优先非 mcdn"的静态规则: 认不出伪装域名 ——
                        // B 站给过 `mv0bz14m.edge.mountaintoys.cn`(query 里 os=mcdn), 域名看不出 PCDN 特征。
                        var cands = new List<string>();
                        var baseUrl = GetStr(best, "baseUrl");
                        if (baseUrl.Length > 0) cands.Add(baseUrl);
                        if (best.TryGetProperty("backupUrl", out var bu) && bu.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var u in bu.EnumerateArray())
                            {
                                var s = u.GetString();
                                if (!string.IsNullOrEmpty(s)) cands.Add(s);
                            }
                        }
                        if (cands.Count > 0)
                        {
                            var picked = await CdnService.Instance.SelectUrlAsync(cands[0], cands);
                            videoUrl = picked;
                            // 备用线路 = 其余候选(去重、且不包含已选中的那条)
                            foreach (var c in cands)
                                if (!string.Equals(c, picked, StringComparison.Ordinal) && !backups.Contains(c))
                                    backups.Add(c);
                            chosenQn = bestId;
                            chosen = best;
                        }
                    }
                }

                // ---- 选音轨(支持 Hi-Res 无损 / 杜比) ----
                (audioUrl, chosenAudio, audioIds, actualAudioId) = SelectDashAudio(dash, audioTier);

                if (!string.IsNullOrEmpty(videoUrl))
                {
                    // ---- 短视频: 顺带给出"本地合流"所需的规格(播放器后台下载并合成本地文件) ----
                    // 注意这里不改播放地址: 起播仍然用远端 DASH(零等待), 合流是后台在做,
                    // 就绪后播放器再切过去。见 ShortVideoRemuxThresholdMs 的说明。
                    DashStreams? remux = null;
                    if (dur > 0 && dur <= ShortVideoRemuxThresholdMs &&
                        !string.IsNullOrEmpty(audioUrl) && chosen != null && chosenAudio != null)
                    {
                        var v = chosen.Value;
                        var au = chosenAudio.Value;
                        remux = new DashStreams
                        {
                            VideoUrl = videoUrl!,
                            AudioUrl = audioUrl!,
                            DurationMs = dur,
                            VideoBandwidth = GetLong(v, "bandwidth"),
                            VideoCodecs = GetStr(v, "codecs"),
                            VideoWidth = GetInt(v, "width"),
                            VideoHeight = GetInt(v, "height"),
                            AudioBandwidth = GetLong(au, "bandwidth"),
                            AudioCodecs = GetStr(au, "codecs")
                        };
                    }
                    return (true, null, videoUrl, backups, dur, qualities, chosenQn, audioUrl, remux,
                        lastPlayMs, lastPlayCid, audioIds, actualAudioId);
                }
            }

            // ---- 2. 回退 durl 单流 ----
            // durl 同时也是 ≤720P 的主路; 这里保留兜底: DASH 取不到(付费/大会员/该档无源)时, 单流往往还能救回来。
            var (mUrl2, mBackups2, mQn2, mQualities2, dur2, lastPlayMs2, lastPlayCid2) =
                await FetchMuxedAsync(bvid, cid, qn, ct);
            if (mUrl2 == null)
                return (false, "DASH 与 durl 都没能取到可播放的地址(可能是大会员/付费专属, 或该清晰度无源)",
                    null, new List<string>(), 0, qualities, 0, null, null, 0, 0,
                    new List<int>(), 0);
            if (mQualities2.Count > 0) qualities = FilterPlayableQualities(mQualities2);
            return (true, null, mUrl2, mBackups2, dur2, qualities, mQn2, null, null,
                lastPlayMs2, lastPlayCid2, new List<int>(), 0);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "获取播放地址失败: " + ex.Message,
                null, new List<string>(), 0, qualities, 0, null, null, 0, 0,
                new List<int>(), 0);
        }
    }

    /// <summary>
    /// 只取 DASH 独立音轨地址(强制走 DASH 响应, 不走 durl 合流单流分支)。
    ///
    /// ≤720P 且 durl 命中请求档位时, <see cref="GetPlayUrlAsync"/> 会把音视频合流地址作为主路返回,
    /// 那份返回的 audioUrl 为 null —— 但片源本身在 DASH 里通常仍有独立音轨(例如 BV1coS4zXERz
    /// 在 720P durl 下没有 audioUrl, forceDash 后 dash.audio 有 3 条)。「听视频」在用户点击时
    /// 用这个方法补取音轨, 不额外增加平时起播的并发请求。
    /// </summary>
    public Task<(bool ok, string? err, string? audioUrl)> GetDashAudioUrlAsync(
        string bvid, long cid, AudioTier? audioTier = null, CancellationToken ct = default)
        => Task.Run(() => GetDashAudioUrlCoreAsync(bvid, cid, audioTier, ct), ct);

    private async Task<(bool ok, string? err, string? audioUrl)> GetDashAudioUrlCoreAsync(
        string bvid, long cid, AudioTier? audioTier, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(bvid) || cid <= 0)
            return (false, "参数不完整", null);

        try
        {
            await EnsureBuvidAsync();
            var wantHighQualityStreams = Svc.Settings.PreferHighQualityAudio ||
                (audioTier != null && AudioPreference.Normalize(audioTier ?? AudioTier.Auto) != AudioTier.Auto);
            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = QualityPreference.HighestQn.ToString(),
                ["fnval"] = wantHighQualityStreams ? "4048" : "16",
                ["fnver"] = "0",
                ["fourk"] = "1"
            };
            ApplyTryLook(ps);

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true, ct: ct);
            if (code != 0 || data == null ||
                !data.Value.TryGetProperty("dash", out var dash) || dash.ValueKind != JsonValueKind.Object)
                return (false, msg ?? $"获取音轨失败 (code {code})", null);

            var (audioUrl, _, _, _) = SelectDashAudio(dash, audioTier);
            return string.IsNullOrEmpty(audioUrl)
                ? (false, "这条视频没有可用的音轨", (string?)null)
                : (true, null, audioUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "已取消", null);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "获取音轨失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 从 dash 节点里收集并挑选一条音轨: 普通 AAC 在 dash.audio, 高音质在 dash.dolby.audio / dash.flac.audio。
    /// 返回 (选中地址, 选中节点, 可选音轨 id 列表, 实际音轨 id)。主取流与按需补音轨共用这一份选轨规则。
    /// </summary>
    private static (string? audioUrl, JsonElement? chosenAudio, List<int> audioIds, int actualAudioId)
        SelectDashAudio(JsonElement dash, AudioTier? audioTier)
    {
        var audioIds = new List<int>();
        var actualAudioId = 0;
        string? audioUrl = null;
        JsonElement? chosenAudio = null;

        // 关闭「优先高音质音轨」时只看 dash.audio; 明确指定音质档位时必须把高音质节点也收进来。
        var wantHighQuality = Svc.Settings.PreferHighQualityAudio ||
                              (audioTier != null && AudioPreference.Normalize(audioTier ?? AudioTier.Auto) != AudioTier.Auto);
        var audioCandidates = new List<AudioCandidate>();
        if (dash.TryGetProperty("audio", out var audios))
            CollectAudioCandidates(audioCandidates, audios, fromFlac: false, fromDolby: false);
        if (wantHighQuality)
        {
            if (dash.TryGetProperty("dolby", out var dolby) &&
                dolby.ValueKind == JsonValueKind.Object &&
                dolby.TryGetProperty("audio", out var dolbyAudio))
                CollectAudioCandidates(audioCandidates, dolbyAudio, fromFlac: false, fromDolby: true);
            if (dash.TryGetProperty("flac", out var flac) &&
                flac.ValueKind == JsonValueKind.Object &&
                (!flac.TryGetProperty("display", out var flacDisplay) ||
                 flacDisplay.ValueKind != JsonValueKind.False) &&
                flac.TryGetProperty("audio", out var flacAudio))
                CollectAudioCandidates(audioCandidates, flacAudio, fromFlac: true, fromDolby: false);
        }

        if (audioCandidates.Count == 0) return (null, null, audioIds, 0);

        foreach (var a in audioCandidates)
            if (a.Id > 0 && !audioIds.Contains(a.Id)) audioIds.Add(a.Id);
        audioIds.Sort((a, b) => AudioPreference.LevelOf(b).CompareTo(AudioPreference.LevelOf(a)));

        // 选轨: 指定档位时按"精确命中 → 不高于它的最高可用档 → 最低的更高档"降级;
        // 自动档按 Hi-Res > 杜比 > 192K > 132K > 64K, 同档再比带宽。
        var wanted = AudioPreference.Normalize(audioTier ?? AudioTier.Auto);
        AudioCandidate? bestAudio = null;
        var bestRank = int.MinValue;
        foreach (var a in audioCandidates)
        {
            var rank = AudioRank(a, wanted);
            if (rank == int.MinValue) continue;
            if (bestAudio == null || rank > bestRank ||
                (rank == bestRank && a.Bandwidth > bestAudio.Bandwidth))
            {
                bestAudio = a;
                bestRank = rank;
            }
        }
        if (bestAudio == null)
        {
            foreach (var a in audioCandidates)
                if (bestAudio == null || a.Bandwidth > bestAudio.Bandwidth)
                    bestAudio = a;
        }

        if (bestAudio != null && bestAudio.Urls.Count > 0)
        {
            audioUrl = CdnService.Instance.SelectSecondaryUrl(bestAudio.Urls[0], bestAudio.Urls);
            chosenAudio = bestAudio.Json;
            actualAudioId = bestAudio.Id;
            System.Diagnostics.Trace.WriteLine(
                $"[AudioPick] id={bestAudio.Id} bw={bestAudio.Bandwidth} " +
                $"codecs={bestAudio.Codecs} flac={bestAudio.FromFlac} dolby={bestAudio.FromDolby} " +
                $"want={wanted}");
        }

        return (audioUrl, chosenAudio, audioIds, actualAudioId);
    }

    /// <summary>
    /// 请求 durl(单流)并挑出可直接播放的那一条, 返回 (url, 备用线路, 实际清晰度, 清晰度列表, 时长)。
    ///
    /// 三个必须注意的地方:
    ///   1. 不要带 `platform=html5`。带上它一律返回 `-404 啥都木有`, qn=80 在 pc 平台才能正常拿到 durl。
    ///   2. durl 可能是多段(长视频被切片, 每段带 order)。播放器只会播第一条,
    ///      所以这里要求"必须只有一段"才算可用 —— 宁可让上面回退到 DASH, 也不要给出
    ///      一条"播到一半就没了"的地址。
    ///   3. 可能静默降档: 部分视频 durl 没有 480P 单流
    ///      (qn=32 → quality=16, accept_quality=[64,16])。调用方必须用
    ///      <see cref="MuxedQualityPolicy"/> 校验是否真的给到请求档, 不能直接把这份地址
    ///      当成用户选择的结果。
    /// </summary>
    private async Task<(string? url, List<string> backups, int qn,
        List<(int qn, string label)> qualities, long durationMs,
        long lastPlayMs, long lastPlayCid)>
        FetchMuxedAsync(string bvid, long cid, int qn, CancellationToken ct = default)
    {
        var qualities = new List<(int qn, string label)>();
        var backups = new List<string>();
        try
        {
            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = qn.ToString(),
                ["fnval"] = "1",
                ["fnver"] = "0",
                ["fourk"] = "1"
            };
            var (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true, ct: ct);
            if (code != 0 || data == null) return (null, backups, 0, qualities, 0, 0, 0);

            long dur = data.Value.TryGetProperty("timelength", out var tl) && tl.ValueKind == JsonValueKind.Number
                ? tl.GetInt64() : 0;
            long lastPlayMs = 0, lastPlayCid = 0;
            if (data.Value.TryGetProperty("last_play_time", out var lpt) &&
                lpt.ValueKind == JsonValueKind.Number)
                lastPlayMs = lpt.GetInt64();
            if (data.Value.TryGetProperty("last_play_cid", out var lpc) &&
                lpc.ValueKind == JsonValueKind.Number)
                lastPlayCid = lpc.GetInt64();

            var segs = new List<string>();
            if (data.Value.TryGetProperty("durl", out var durl) && durl.ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in durl.EnumerateArray())
                {
                    var u = GetStr(seg, "url");
                    if (!string.IsNullOrEmpty(u)) segs.Add(u);
                }
            }
            // 多段没法播(播放器不会自动续下一段), 当作拿不到
            if (segs.Count != 1) return (null, backups, 0, qualities, dur, lastPlayMs, lastPlayCid);

            var actualQn = GetInt(data.Value, "quality");
            if (data.Value.TryGetProperty("accept_quality", out var aq) && aq.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in aq.EnumerateArray())
                    if (q.ValueKind == JsonValueKind.Number)
                        qualities.Add((q.GetInt32(), QnToLabel(q.GetInt32())));
            }
            if (qualities.Count == 0 && actualQn > 0)
                qualities.Add((actualQn, QnToLabel(actualQn)));
            qualities.Sort((a, b) => b.qn.CompareTo(a.qn));

            return (segs[0], backups, actualQn, qualities, dur, lastPlayMs, lastPlayCid);
        }
        catch
        {
            // 解析失败按"没有可用地址"处理, 交给调用方走降级(报错/回落 durl) ——
            // 这里刻意不 ReportError: 拿到了 200 但结构不认识属于内容问题, 不该弹窗打扰。
            return (null, backups, 0, qualities, 0, 0, 0);
        }
    }

    /// <summary>
    /// 把一份清晰度列表里播放器暂时渲染不了的档位剔掉(杜比视界/HDR/8K), 原地修改并返回它。
    ///
    /// 在取流层过滤而不是在 FillQualityMenu 里: qualities 同时喂给"菜单可选项"和"按钮上显示的档位名",
    /// 只在 UI 层滤会出现"菜单里没有、按钮上还写着杜比视界"的割裂。放在这里, 播放器的三条取流路径
    /// (DASH / ≤720P 主路 durl / DASH 失败兜底 durl)一次覆盖, 切档后重新取流也自动生效。
    /// 判据与"自动选流要跳过的档"同源, 见 <see cref="QualityPreference.IsUnsupportedTier"/>。
    /// 只动可选范围, 不动选流: 整条视频只有这些流时仍按原兜底挑一条播(宁可播也别黑屏)。
    /// 下载路径(ApiClient.Download)刻意不走这里 —— 下载是存文件, 不经过播放器渲染,
    /// 8K/HDR/杜比视界照样可以下。
    /// </summary>
    private static List<(int qn, string label)> FilterPlayableQualities(
        List<(int qn, string label)> qualities)
    {
        qualities.RemoveAll(x => QualityPreference.IsUnsupportedTier(x.qn));
        return qualities;
    }

    /// <summary>
    /// 只取 DASH 的清晰度目录(dash.video[].id), 供播放器清晰度菜单使用。
    ///
    /// ≤720P 为了 seek 可靠走 durl(fnval=1)合流单流, 而 durl 封顶 720P, 它的 accept_quality 只有 [64,16] 这类低档;
    /// 把那份列表当成菜单, 1080P/4K 就会被抹掉且切不回去。菜单必须以 DASH 的 dash.video 为准 ——
    /// 它才是"这个视频实际能拿到哪些档"的完整目录。
    /// 只解析目录: 不选 CDN、不选音轨、不生成播放地址。与 FetchMuxedAsync 并行跑,
    /// 且只在"默认画质 ≤720P 的首次打开"调用一次(见 needFullQualityMenu); 切档由播放器合并旧列表。
    /// 固定用 <see cref="QualityPreference.HighestQn"/>(120) 请求: qn 只决定默认选哪条,
    /// 不决定 dash.video 里列出哪些流(见 ApplyTryLook); 用最高请求档能一次问全账号 / 免登录 1080P 可用的档位。
    /// 失败返回空表, 调用方回退 durl 列表。
    /// </summary>
    private async Task<List<(int qn, string label)>> FetchDashQualityCatalogAsync(
        string bvid, long cid, bool wantHighQualityStreams, CancellationToken ct = default)
    {
        var catalog = new List<(int qn, string label)>();
        try
        {
            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = QualityPreference.HighestQn.ToString(),
                ["fnval"] = wantHighQualityStreams ? "4048" : "16",
                ["fnver"] = "0",
                ["fourk"] = "1"
            };
            ApplyTryLook(ps);
            // riskRetries: 0 —— 目录是可选请求, 命中 -412 时不要退避重试(1.5s→3s),
            // 否则会白白把首次起播拖长; 直接返回空表交给 durl 列表兜底。
            var (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true, riskRetries: 0, ct: ct);
            if (code != 0 || data == null) return catalog;
            if (!data.Value.TryGetProperty("dash", out var dash) ||
                dash.ValueKind != JsonValueKind.Object) return catalog;
            if (!dash.TryGetProperty("video", out var videos) ||
                videos.ValueKind != JsonValueKind.Array) return catalog;

            var seen = new HashSet<int>();
            foreach (var v in videos.EnumerateArray())
            {
                var id = GetInt(v, "id");
                if (id > 0 && seen.Add(id))
                    catalog.Add((id, QnToLabel(id)));
            }
            catalog.Sort((a, b) => b.qn.CompareTo(a.qn));
            return FilterPlayableQualities(catalog);
        }
        catch
        {
            // 目录是锦上添花: 失败就用 durl 自己的 accept_quality, 不影响起播。
            return new List<(int qn, string label)>();
        }
    }

    /// <summary>
    /// 未登录时补上"免登录 1080P"参数(仿 PiliPlus 的做法)。
    ///
    /// 只加 try_look 或只加 dm_img_* 四个都无效: 必须 try_look=1 与四个 dm_img_* 同时成立才放行
    /// (未登录 dash.video id 从 [16,32] 变为 [16,32,64,80], 即 720P + 1080P 解锁)。
    /// try_look 触发"试看"通道, 四个 dm_img_* 是被校验的设备指纹, 四个一个都不能少
    /// (单独抽掉 dm_img_inter 就会退回 [16,32])。PiliPlus 曾因只发 try_look 导致免登录 1080P 失效(issue #2020)。
    ///
    /// 实测确认不需要: Cookie(完全无 session 也能解锁)、改 UA / Referer / Origin / env / app-key / x-bili-aurora-zone、
    /// 把 fnval 从 16 改成 4048、动 fourk / fnver。qn 不决定返回哪些流(qn=16 照样返回 [16,32,64,80]),
    /// 只决定哪一条带可播放地址。
    ///
    /// 能力上限只到 1080P(id=80); 1080P+(112) / 60帧(116) / 4K(120) / HDR 匿名拿不到(账号等级限制)。
    /// 番剧(PGC)不适用 —— 那条接口匿名返回空 dash。
    /// data.quality 在 qn=80 时会返回 64, 但 dash.video 里确实有 id=80 的 1920x1080 流;
    /// 判断清晰度必须看 dash.video[].id, 不能看它。
    /// 这是一套设备指纹启发式校验, B 站随时可能改判据, 失败要能静默回退(最坏退回 360P/480P, 不影响播放)。
    /// </summary>
    private static void ApplyTryLook(Dictionary<string, string> ps)
    {
        // 只在"未登录 + 开着该开关"时发。
        // 已登录时 B 站按账号等级给流, 发这个参数没有意义(还可能干扰), 所以直接不发。
        if (SessionManager.Instance.HasLogin) return;
        if (!SettingsStore.Instance.NoLogin1080P) return;

        ps["try_look"] = "1";
        // 四个设备指纹参数必须成组出现, 缺一不可。
        // 必须是进程内固定的一组, 不能每次随机: 否则同一 buvid 每次请求都带着一组全新的设备指纹,
        // 服务端眼里就是"一台设备在不断更换硬件特征" ⇒ 判为爬虫 ⇒ -412(退出登录后无法播放的根因)。
        // 重新登录后正常, 因为 SESSDATA 给设备特征不一致背了书。取值本身几乎不被校验(形状像指纹即可),
        // 所以固定下来的成本为零。
        ps["dm_img_list"] = "[]";
        ps["dm_img_str"] = StableDeviceFingerprint(16, 64);
        ps["dm_cover_img_str"] = StableDeviceFingerprint(32, 128);
        ps["dm_img_inter"] = "{\"ds\":[],\"wh\":[0,0,0],\"of\":[0,0,0]}";
    }

    /// <summary>dm_img_str 的进程内缓存(一台设备一套, 见 StableDeviceFingerprint)</summary>
    private static string? _imgStrCache;

    /// <summary>dm_cover_img_str 的进程内缓存(与上面那份相互独立)</summary>
    private static string? _coverImgStrCache;

    /// <summary>
    /// 进程内固定的"设备指纹"随机串: 同一字段每次调用返回同一个值。
    ///
    /// 不能每次都随机(见 ApplyTryLook): 同一 buvid 每次请求都换一组硬件特征,
    /// 服务端会判为"设备特征不稳定的爬虫"而稳定 -412; 只有长驻进程连续取流才会暴露。
    /// </summary>
    private static string StableDeviceFingerprint(int minLen, int maxLen)
    {
        // 用 maxLen 区分两个字段, 各缓存一份(彼此独立, 但各自稳定)
        if (maxLen <= 64)
            return _imgStrCache ??= RandomBase64(minLen, maxLen);
        return _coverImgStrCache ??= RandomBase64(minLen, maxLen);
    }

    /// <summary>生成指定长度范围内的随机 base64 串(用于 dm_img_str / dm_cover_img_str)</summary>
    private static string RandomBase64(int minLen, int maxLen)
    {
        var n = Random.Shared.Next(minLen, maxLen + 1);
        var bytes = new byte[n];
        Random.Shared.NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>清晰度 id 转显示名</summary>
    public static string QnToLabel(int qn) => qn switch
    {
        127 => "8K",
        126 => "杜比视界",
        125 => "HDR",
        120 => "4K",
        116 => "1080P60",
        112 => "1080P+",
        100 => "智能修复",
        80 => "1080P",
        74 => "720P60",
        64 => "720P",
        32 => "480P",
        16 => "360P",
        _ => qn + "P"
    };

}
