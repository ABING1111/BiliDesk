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
/// ★ 2026-11-07 由单文件拆成 17 个 partial 分片(纯移动、零逻辑改动),
///   分片清单与动机见 ApiClient.Core.cs 头部说明。
/// </summary>
public partial class ApiClient
{

    /// <summary>
    /// 首页「直播」tab 依次尝试的父分区。
    ///
    /// 0 = 全部(按人气排全站), 先问它; 拿不到再退回娱乐(1) 与游戏(2) 这两个大户。
    /// 只多一两次请求, 比"某个分区被风控/临时为空就整页空白"稳得多。
    /// </summary>
    private static readonly int[] LiveParentAreas = { 0, 1, 2 };

    /// <summary>
    /// 取直播列表(默认按人气排序)。
    ///
    /// 用 `room/v1/Area/getRoomList`。**不要**换成 `xlive/web-interface/v1/second/getList` ——
    /// 后者现在必返回 `-352`(风控), 同参数用 curl 直打也是 -352, 加 buvid3、加
    /// Origin/Referer、加 web_location 都一样, 属于接口本身不再对第三方开放;
    /// 这个老接口反而一直可用(实测 page_size=20 稳定给满 20 条, 且 online 严格降序)。
    ///
    /// 它的 `data` 是**裸数组**(不是 second/getList 那种 { list: [...] }), 所以解析走两条路。
    ///
    /// ★★ 2026-11-08 增加分区筛选(<paramref name="parentAreaId"/> / <paramref name="areaId"/>):
    ///   实测 `parent_area_id=16` 返回的全是购物, `parent_area_id=2&area_id=86` 全是英雄联盟。
    ///   ★ 选定具体分区后**不再走 0→1→2 的父分区兜底**: 否则「购物」没数据时会把「娱乐」
    ///     的直播间端上来, 用户看到的明明是别的分区 —— 分区筛选等于没做。
    ///     「推荐」(parent=0) 仍然保留兜底, 那是"整站没有就换个大户"的既有容错。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)>
        GetLiveListAsync(int page = 1, int parentAreaId = 0, int areaId = 0)
    {
        try
        {
            await EnsureBuvidAsync();
            string? lastErr = null;

            // 推荐 = 全部(0), 拿不到再退回娱乐(1) / 游戏(2);
            // 指定分区时只问这一个分区, 绝不串区。
            var parents = parentAreaId > 0 ? new[] { parentAreaId } : LiveParentAreas;

            foreach (var parent in parents)
            {
                var (code, msg, data) = await GetJsonAsync(
                    "https://api.live.bilibili.com/room/v1/Area/getRoomList",
                    new Dictionary<string, string>
                    {
                        ["platform"] = "web",
                        ["parent_area_id"] = parent.ToString(),
                        ["cate_id"] = "0",
                        ["area_id"] = (parentAreaId > 0 ? areaId : 0).ToString(),
                        ["sort_type"] = "online",
                        ["page"] = page.ToString(),
                        ["page_size"] = "20"
                    },
                    referer: "https://live.bilibili.com/");
                if (code != 0 || data == null)
                {
                    // 错误原文透出去(比吞掉有用): -352 是风控, -412 是被拦, 文字能说明情况
                    lastErr = msg ?? $"请求失败 (code {code})";
                    continue;
                }

                var items = new List<VideoItem>();
                foreach (var e in LiveItemsOf(data.Value))
                {
                    var roomId = GetLong(e, "roomid");
                    if (roomId <= 0) roomId = GetLong(e, "room_id");
                    if (roomId <= 0) continue;

                    // 封面字段各版本不一: cover / system_cover / user_cover / show_cover 都见过
                    var cover = GetStr(e, "cover");
                    if (cover.Length == 0) cover = GetStr(e, "system_cover");
                    if (cover.Length == 0) cover = GetStr(e, "user_cover");
                    if (cover.Length == 0) cover = GetStr(e, "show_cover");
                    if (cover.Length == 0) cover = GetStr(e, "keyframe");

                    // 直播间所属分区(卡片底部显示"UP 名 · 分区")
                    var areaName = GetStr(e, "area_v2_name");
                    if (areaName.Length == 0) areaName = GetStr(e, "area_name");

                    var item = new VideoItem
                    {
                        RoomId = roomId,
                        Title = GetStr(e, "title").StripHtml(),
                        Author = GetStr(e, "uname"),
                        // 主播 mid(直播接口里叫 uid): 卡片下方点 UP 主名也能进他的主页
                        OwnerMid = GetLong(e, "uid"),
                        Cover = UrlUtil.Normalize(cover),
                        // 直播间没有时长, 这里放"直播中"当角标, 复用卡片上那个时长位
                        Duration = "直播中",
                        ViewCount = Math.Max(0, GetLong(e, "online")),
                        AreaName = areaName
                    };
                    items.Add(item);
                }

                if (items.Count > 0) return (true, null, items);
                lastErr = "这个分区现在没有直播";
            }

            return (false, lastErr ?? "没有取到直播列表", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    // ------------------------------------------------------------ 直播分区(2026-11-08)

    /// <summary>
    /// 参考图里父分区胶囊的固定顺序。接口返回的顺序与网页版不一致(而且偶尔会少/多一个),
    /// 但用户已经看惯了「网游 / 手游 / 单机游戏 / 娱乐 …」, 按这份顺序排,
    /// 接口新加的分区自动落到末尾, 不会把熟悉的位置打乱。
    /// </summary>
    private static readonly int[] LiveAreaOrder = { 2, 3, 6, 1, 5, 9, 14, 10, 11, 13, 15, 16 };

    private List<LiveAreaGroup>? _liveAreaCache;
    private List<LiveArea>? _liveHotAreaCache;

    /// <summary>
    /// 取全部直播分区(父分区 + 子分区)。
    /// 接口: <c>/room/v1/Area/getList?show_pinyin=1</c>(公开, 无需签名)。
    /// ★ 分区数据几乎不变, 进程内缓存一份; 每次返回**深拷贝** —— 界面会把 IsSelected
    ///   写在对象上, 直接共享缓存会让下一次打开直播页还带着上一次的选中态。
    /// </summary>
    public async Task<(bool ok, string? err, List<LiveAreaGroup>? groups)> GetLiveAreasAsync()
    {
        if (_liveAreaCache != null) return (true, null, CloneLiveAreaGroups(_liveAreaCache));
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/room/v1/Area/getList",
                new Dictionary<string, string> { ["show_pinyin"] = "1" },
                referer: "https://live.bilibili.com/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取直播分区失败 (code {code})", null);

            var groups = new List<LiveAreaGroup>();
            if (data.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in data.Value.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object) continue;
                    var gid = (int)GetLongLoose(g, "id");
                    if (gid <= 0) continue;
                    var group = new LiveAreaGroup { Id = gid, Name = GetStr(g, "name") };
                    if (g.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in arr.EnumerateArray())
                        {
                            if (s.ValueKind != JsonValueKind.Object) continue;
                            var sid = (int)GetLongLoose(s, "id");
                            if (sid <= 0) continue;
                            var pid = (int)GetLongLoose(s, "parent_id");
                            group.Children.Add(new LiveArea
                            {
                                Id = sid,
                                ParentId = pid > 0 ? pid : gid,
                                Name = GetStr(s, "name")
                            });
                        }
                    }
                    groups.Add(group);
                }
            }

            groups = groups
                .OrderBy(g =>
                {
                    var idx = Array.IndexOf(LiveAreaOrder, g.Id);
                    return idx < 0 ? int.MaxValue : idx;
                })
                .ThenBy(g => g.Id)
                .ToList();

            _liveAreaCache = groups;
            return (true, null, CloneLiveAreaGroups(groups));
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "获取直播分区失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 「推荐」下面那排热门子分区。
    /// 接口: <c>/xlive/web-interface/v1/index/getList</c> 的 <c>data.area_entrance_v2.list</c>,
    /// 每项带 id / title / area_v2_parent_id。同样只取一次并缓存。
    /// </summary>
    public async Task<(bool ok, string? err, List<LiveArea>? areas)> GetLiveHotAreasAsync()
    {
        if (_liveHotAreaCache != null) return (true, null, CloneLiveAreas(_liveHotAreaCache));
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-interface/v1/index/getList",
                new Dictionary<string, string>
                {
                    ["platform"] = "web",
                    ["parent_area_id"] = "0",
                    ["page"] = "1",
                    ["page_size"] = "1"
                },
                referer: "https://live.bilibili.com/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取热门直播分区失败 (code {code})", null);

            var list = new List<LiveArea>();
            if (data.Value.TryGetProperty("area_entrance_v2", out var entrance) &&
                entrance.ValueKind == JsonValueKind.Object &&
                entrance.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    var id = GetIntSafe(e, "id");
                    if (id <= 0) continue;
                    var name = GetStr(e, "title");
                    if (name.Length == 0) continue;
                    list.Add(new LiveArea
                    {
                        Id = id,
                        ParentId = GetIntSafe(e, "area_v2_parent_id"),
                        Name = name
                    });
                }
            }
            _liveHotAreaCache = list;
            return (true, null, CloneLiveAreas(list));
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "获取热门直播分区失败: " + ex.Message, null);
        }
    }

    private static List<LiveAreaGroup> CloneLiveAreaGroups(List<LiveAreaGroup> src)
    {
        var result = new List<LiveAreaGroup>(src.Count);
        foreach (var g in src)
        {
            var group = new LiveAreaGroup { Id = g.Id, Name = g.Name };
            foreach (var c in g.Children)
                group.Children.Add(new LiveArea { Id = c.Id, ParentId = c.ParentId, Name = c.Name });
            result.Add(group);
        }
        return result;
    }

    private static List<LiveArea> CloneLiveAreas(List<LiveArea> src)
    {
        var result = new List<LiveArea>(src.Count);
        foreach (var a in src)
            result.Add(new LiveArea { Id = a.Id, ParentId = a.ParentId, Name = a.Name });
        return result;
    }

    /// <summary>
    /// 直播列表的条目枚举。兼容两种响应形态:
    ///   - 裸数组           (room/v1/Area/getRoomList)
    ///   - { list: [...] }  (xlive/.../second/getList 那一族)
    /// </summary>
    private static IEnumerable<JsonElement> LiveItemsOf(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in data.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) yield return e;
            yield break;
        }
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) yield return e;
        }
    }

    /// <summary>
    /// 取「我关注的主播」里正在直播的列表(动态页右栏"关注直播"看板的数据源, 2026-10-31 新增)。
    ///
    /// ★★★ 接口(2026-11-03 修): 直接用官方 PC 直播页左栏「关注」面板的接口
    ///   GET /xlive/web-ucenter/v1/xfetter/GetWebList?hit_ab=true
    ///     → data.rooms[]{room_id, uid, uname, face, title, live_status, …}
    ///
    ///   ★ 之前那套"两段式"(先 /x/relation/followings 再 POST
    ///     /room/v1/Room/get_status_info_by_uids)有两个致命问题:
    ///       ① 状态接口**只认 form 编码**, 发 application/json 会返回
    ///          code=1 "invalid params"; 旧代码偏偏只发 JSON, 于是看板永远是空的;
    ///       ② 只查关注列表的**第一页 30 个**, 关注数 >30 时后面的人开播永远看不到
    ///          (实测关注 200+ 人时, 正在播的人里有相当一部分排在第 30 名之后)。
    ///     现在一次请求就能拿到"全部关注里正在直播的", 与关注总数无关。
    ///
    ///   · hit_ab=true 时 data.rooms 是**全部**正在直播的(不是前 10 个);
    ///     代价是 online/live_time/cover_from_user 被置 0/空。看板只用
    ///     uname/face/title/room_id, 不受影响(头像用 face, 比房间封面更像"人")。
    ///   · live_status: 0=未开播, 1=直播中, 2=轮播。看板只收 **1**。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetFollowingLiveAsync()
    {
        try
        {
            if (!SessionManager.Instance.HasLogin)
                return (false, "请先登录后查看关注直播", null);
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-ucenter/v1/xfetter/GetWebList",
                new Dictionary<string, string> { ["hit_ab"] = "true" },
                referer: "https://live.bilibili.com/");
            if (code != 0)
                return (false, code == -352 ? "B 站风控拦截(请稍后再试)" : (msg ?? $"查询关注直播失败 (code {code})"), null);
            // code=0 但没有 data: 当作"没人在播"处理成空列表, 不能报失败 ——
            // 失败分支会保留上一次的列表, 主播下播后看板会一直挂着旧条目。
            if (data == null) return (true, null, new List<VideoItem>());

            // rooms 与 list 内容相同(接口两个字段都给); rooms 缺失时退回 list
            if (!TryGetLiveArray(data.Value, out var rooms))
                return (true, null, new List<VideoItem>());

            var items = new List<VideoItem>();
            var seenRooms = new HashSet<long>();
            foreach (var e in rooms.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                // live_status: 0=未开播, 1=直播中, 2=轮播(轮播不算"正在直播")
                if (GetIntSafe(e, "live_status") != 1) continue;

                // room_id 是真实房间号; 老字段 roomid / short_id 只作兜底
                var roomId = GetLongSafe(e, "room_id");
                if (roomId <= 0) roomId = GetLongSafe(e, "roomid");
                if (roomId <= 0) roomId = GetLongSafe(e, "short_id");
                if (roomId <= 0 || !seenRooms.Add(roomId)) continue;

                // hit_ab=true 时 room_cover/cover_from_user/keyframe 都为空,
                // 但 face(主播头像)始终有值 —— 看板头像本来就更适合用 face。
                var cover = GetStr(e, "face");
                if (cover.Length == 0) cover = GetStr(e, "cover_from_user");
                if (cover.Length == 0) cover = GetStr(e, "keyframe");
                if (cover.Length == 0) cover = GetStr(e, "room_cover");

                var author = GetStr(e, "uname");
                if (author.Length == 0) author = GetStr(e, "nickname");

                items.Add(new VideoItem
                {
                    RoomId = roomId,
                    Title = GetStr(e, "title").StripHtml(),
                    Author = author,
                    OwnerMid = GetLongSafe(e, "uid"),
                    Cover = UrlUtil.Normalize(cover),
                    Duration = "直播中",
                    ViewCount = Math.Max(0, GetLongSafe(e, "online"))
                });
            }
            // 按 人气 倒序: 看板是"谁在播"的快照, 热的排前面。
            // (hit_ab=true 时 online 恒为 0, 此时保持接口原顺序即可。)
            if (items.Exists(i => i.ViewCount > 0))
                items.Sort((a, b) => b.ViewCount.CompareTo(a.ViewCount));
            return (true, null, items);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, ex.Message, null);
        }
    }

    /// <summary>从 GetWebList 的 data 里取直播房间数组(rooms 优先, list 兜底)。</summary>
    private static bool TryGetLiveArray(JsonElement data, out JsonElement rooms)
    {
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("rooms", out rooms) && rooms.ValueKind == JsonValueKind.Array)
            return true;
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("list", out rooms) && rooms.ValueKind == JsonValueKind.Array)
            return true;
        rooms = default;
        return false;
    }

    /// <summary>
    /// 取某个直播间的播放地址(单条可直接喂给 LibVLC 的 URL)与**可选清晰度列表**。
    ///
    /// 接口: /xlive/web-room/v2/index/getRoomPlayInfo —— 返回的是一棵树:
    ///   data.playurl_info.playurl.g_qn_desc[]  (清晰度档位: qn + desc)
    ///   data.playurl_info.playurl.stream[]  (按协议分: http_stream / http_hls)
    ///     └ format[]  (按封装分: flv / ts / fmp4)
    ///         └ codec[]  (AVC / HEVC; current_qn = 实际给到的档位)
    ///             └ url_info[]  → host + base_url 拼出完整地址
    /// 优先选 http_stream + flv: 延迟最低, LibVLC 也最稳; 拿不到再退回列表里第一个。
    ///
    /// ★ 直播清晰度与点播**不是同一套 qn**(直播: 80/150/250/400/10000/20000…,
    ///   点播: 16/32/64/80/112/116/120…), 所以档位名一律以接口的 g_qn_desc 为准,
    ///   不能套 <see cref="QnToLabel"/>。
    /// </summary>
    /// <param name="qn">0 = 让服务端给默认档位; &gt;0 = 请求该档, 实际可能被降级</param>
    /// <returns>
    /// <c>urls</c> = 同一档位下的**全部候选线路**(主线路 + 备用 CDN, 按接口顺序):
    /// 断流重连时轮换 host 用(见 <see cref="Helpers.LiveUrlRotation"/>)。
    /// <c>url</c> 仍是第一条(保持既有调用方语义)。
    /// </returns>
    public async Task<(bool ok, string? err, string? url, int actualQn,
        List<(int qn, string label)> qualities, List<string> urls)> GetLivePlayUrlAsync(long roomId, int qn = 0)
    {
        try
        {
            if (roomId <= 0) return (false, "缺少直播间号", null, 0, new List<(int, string)>(), new List<string>());
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v2/index/getRoomPlayInfo",
                new Dictionary<string, string>
                {
                    ["room_id"] = roomId.ToString(),
                    ["no_playurl"] = "0",
                    ["mask"] = "1",
                    ["qn"] = Math.Max(0, qn).ToString(),  // 0 = 服务端默认(原画由登录态决定)
                    ["platform"] = "web",
                    ["protocol"] = "0,1",
                    ["format"] = "0,1,2",
                    ["codec"] = "0,1",
                    ["dolby"] = "5",
                    ["panorama"] = "1"
                },
                referer: $"https://live.bilibili.com/{roomId}");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null, 0, new List<(int, string)>(), new List<string>());

            // live_status: 0 未开播 / 1 直播中 / 2 轮播。没开播的话后面拿不到流, 直接说清楚。
            if (data.Value.TryGetProperty("live_status", out var ls) &&
                ls.ValueKind == JsonValueKind.Number && ls.GetInt32() == 0)
                return (false, "主播还没有开播", null, 0, new List<(int, string)>(), new List<string>());

            var (url, actualQn, qualities, urls) = PickLiveUrl(data.Value);
            if (url == null)
                return (false, "没有取到可用的直播流地址", null, 0, qualities, urls);
            return (true, null, url, actualQn, qualities, urls);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, 0, new List<(int, string)>(), new List<string>());
        }
    }

    // ------------------------------------------------------------ 直播弹幕(2026-11-13)

    /// <summary>
    /// 取直播弹幕的连接参数: 真实房间号 + 鉴权 token + 候选弹幕服务器。
    ///
    /// 两段接口:
    ///   ① <c>room/v1/Room/room_init?id=</c> —— 短号换真实长号。
    ///      ★ 必须换: 弹幕服务器只认长号, 短号会连到错误的房间(或直接鉴权失败)。
    ///   ② <c>xlive/web-room/v1/index/getDanmuInfo?id=</c> —— token + host_list。
    ///      ★ 这一步必须带**登录 Cookie**: 拿到的 token 与请求时的登录态绑定,
    ///        未登录时虽然也能拿到 token, 但连上后会被服务端踢掉(见 LiveDanmakuService)。
    ///      ★ 还必须带 WBI 签名 + web_location(2026-11-13 实测, 否则稳定 -352)。
    ///
    /// 失败不抛异常: 直播弹幕是附加功能, 调用方(播放器)只需要"没有弹幕"而不是崩溃。
    /// </summary>
    public async Task<(bool ok, string? err, LiveDanmakuEndpoint? endpoint)>
        GetLiveDanmakuEndpointAsync(long roomId)
    {
        try
        {
            if (roomId <= 0) return (false, "缺少直播间号", null);
            await EnsureBuvidAsync();

            // ① 真实房间号
            var (initCode, initMsg, initData) = await GetJsonAsync(
                "https://api.live.bilibili.com/room/v1/Room/room_init",
                new Dictionary<string, string> { ["id"] = roomId.ToString() },
                referer: "https://live.bilibili.com/");
            if (initCode != 0 || initData == null)
                return (false, initMsg ?? $"获取直播间信息失败 (code {initCode})", null);

            var realRoomId = GetLongLoose(initData.Value, "room_id");
            if (realRoomId <= 0) realRoomId = roomId;
            var anchorUid = GetLongLoose(initData.Value, "uid");

            // 0 = 未开播, 1 = 直播中, 2 = 轮播。轮播房间仍有弹幕, 只有 0 不必连。
            if (GetIntSafe(initData.Value, "live_status") == 0)
                return (false, "主播还没有开播", null);

            // ② 弹幕服务器与密钥
            // ★★ 2026-11-13 实测: 这个接口现在**必须带 WBI 签名 + web_location**,
            //   否则稳定返回 -352(风控)。只带 id/type 时同一 IP 也一样被拦 ——
            //   不是"偶尔抽风", 是接口本身收紧了(见探针 bd-probe-livedm)。
            //   仍然保留一次不带签名的兜底: WBI 密钥有时取不到(-400), 那时签名路直接不可用。
            var ps = new Dictionary<string, string>
            {
                ["id"] = realRoomId.ToString(),
                ["type"] = "0",
                ["web_location"] = "444.8"
            };
            var referer = $"https://live.bilibili.com/{realRoomId}";
            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v1/index/getDanmuInfo",
                ps, sign: true, referer: referer);
            if (code != 0 || data == null)
            {
                // 签名不可用(密钥获取失败/接口临时拒绝)时退回公开请求再试一次
                (code, msg, data) = await GetJsonAsync(
                    "https://api.live.bilibili.com/xlive/web-room/v1/index/getDanmuInfo",
                    ps, referer: referer);
            }
            if (code != 0 || data == null)
                return (false, msg ?? $"获取弹幕服务器失败 (code {code})", null);

            var token = GetStr(data.Value, "token");
            if (token.Length == 0) return (false, "弹幕密钥为空", null);

            var endpoint = new LiveDanmakuEndpoint
            {
                RealRoomId = realRoomId,
                AnchorUid = anchorUid,
                Token = token
            };

            if (data.Value.TryGetProperty("host_list", out var hosts) &&
                hosts.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hosts.EnumerateArray())
                {
                    if (h.ValueKind != JsonValueKind.Object) continue;
                    var host = GetStr(h, "host");
                    if (host.Length == 0) continue;
                    // ★ 只用 wss_port: 明文 ws 在现在的服务端上基本连不通, 也没必要降级。
                    var port = GetIntSafe(h, "wss_port");
                    endpoint.Hosts.Add(new LiveDanmakuHost(host, port > 0 ? port : 2245));
                }
            }

            // 接口偶尔给空列表: 用官方两个固定入口兜底, 总比"直接没弹幕"好。
            if (endpoint.Hosts.Count == 0)
            {
                endpoint.Hosts.Add(new LiveDanmakuHost("live.chat.bilibili.com", 2245));
                endpoint.Hosts.Add(new LiveDanmakuHost("broadcastlv.chat.bilibili.com", 2245));
            }

            return (true, null, endpoint);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "获取直播弹幕服务器失败: " + ex.Message, null);
        }
    }

    // ------------------------------------------------------------ 发送直播弹幕(2026-11-28)

    /// <summary>
    /// 发送一条直播间文本弹幕。
    ///
    /// 接口: <c>POST https://api.live.bilibili.com/msg/send</c>(表单编码)
    ///   · <c>roomid</c> 必须是**真实长号**; 短号在发送接口上可能被拒(页面里通常已经换成真实号)。
    ///   · <c>msg</c> 是正文, 普通账号上限 20 字(见 <see cref="LiveDanmakuSendPolicy.NormalizeText"/>)。
    ///   · <c>color</c> 基础版固定白色(16777215); <c>mode=1</c> 是滚动弹幕。
    ///   · <c>rnd</c> 必带: 服务端用它判重/限频。用当前 Unix 秒即可(官方 web 端就是秒)。
    ///   · <c>csrf</c> 由 <see cref="PostFormCodeAsync"/> 自动加; 这里再带一份
    ///     <c>csrf_token</c> —— 直播这套接口新老校验都在用, 双写最稳(私信发送已有先例)。
    ///
    /// ★ 为什么走 HTTP 而不是现有的弹幕 WebSocket:
    ///   WS 在 B 站直播里是**服务端推送**通道, 客户端只发鉴权/心跳; 发送弹幕一直走这个 HTTP 接口。
    /// ★ 成功后不本地插假消息: 服务端会把这条弹幕原样推回 WS(带真实昵称/勋章/房管身份),
    ///   播放器现有的聊天列表与滚动弹幕会自然显示, 本地再插一条只会重复。
    ///
    /// 失败不抛异常: 调用方(播放器)只需要一句能看懂的提示。
    /// </summary>
    public async Task<(bool ok, string? err)> SendLiveDanmakuAsync(
        long roomId, string message, int color = 0xFFFFFF, int mode = 1, int fontSize = 25)
    {
        var text = LiveDanmakuSendPolicy.NormalizeText(message);
        if (text.Length == 0) return (false, "弹幕内容不能为空");

        return await SendLiveDanmakuCoreAsync(roomId, text, color, mode, fontSize);
    }

    /// <summary>直播弹幕发送的公共实现: 参数校验、表单字段与错误码转换只有这一份。</summary>
    private async Task<(bool ok, string? err)> SendLiveDanmakuCoreAsync(
        long roomId, string msg, int color, int mode, int fontSize)
    {
        if (roomId <= 0) return (false, "缺少直播间号");
        if (!SessionManager.Instance.HasLogin) return (false, "请先登录后再发送弹幕");

        // mode 只接受 1/4/5(滚动/底部/顶部); 其它值一律按滚动处理, 避免用户点了没反应。
        var safeMode = mode is 4 or 5 ? mode : 1;

        var (code, err) = await PostFormCodeAsync(
            "https://api.live.bilibili.com/msg/send",
            new Dictionary<string, string>
            {
                ["roomid"] = roomId.ToString(),
                ["msg"] = msg,
                ["color"] = Math.Clamp(color, 0, 0xFFFFFF).ToString(),
                ["fontsize"] = Math.Clamp(fontSize, 12, 64).ToString(),
                ["mode"] = safeMode.ToString(),
                ["rnd"] = DateTimeOffset.Now.ToUnixTimeSeconds().ToString(),
                ["bubble"] = "0",
                ["reply_mid"] = "0",
                // PostFormCodeAsync 已经塞了 csrf, 这里再补一份 csrf_token:
                // 直播这条链路两套参数名都可能校验(与私信发送同一个历史坑)。
                ["csrf_token"] = SessionManager.Instance.Current.BiliJct ?? ""
            },
            referer: $"https://live.bilibili.com/{roomId}");

        if (code == 0) return (true, null);
        return (false, LiveDanmakuSendPolicy.DescribeError(code, err));
    }

    /// <summary>
    /// 取直播间概览(2026-11-13 新增): 主播昵称/头像、开播时间、看过人数/人气、分区、标题。
    ///
    /// 接口: <c>xlive/web-room/v1/index/getInfoByRoom?room_id=</c>(公开, 无需 WBI)。
    ///   · room_info: title / uid / live_status / live_start_time / online / area_name
    ///   · anchor_info.base_info: uname / face
    ///   · watched_show: num / text_large(服务端已按房间类型给出"人看过"或"人气"文案)
    ///
    /// ★ 失败不抛异常、也不影响播放: 播放器只是少一块"主播信息", 视频该播还得播。
    /// </summary>
    public async Task<(bool ok, string? err, LiveRoomInfo? info)> GetLiveRoomInfoAsync(long roomId)
    {
        try
        {
            if (roomId <= 0) return (false, "缺少直播间号", null);
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v1/index/getInfoByRoom",
                new Dictionary<string, string> { ["room_id"] = roomId.ToString() },
                referer: $"https://live.bilibili.com/{roomId}");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取直播间信息失败 (code {code})", null);

            var info = new LiveRoomInfo { RoomId = roomId };
            var root = data.Value;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, "直播间信息格式异常", null);

            if (root.TryGetProperty("room_info", out var room) && room.ValueKind == JsonValueKind.Object)
            {
                var id = GetLongLoose(room, "room_id");
                if (id > 0) info.RoomId = id;
                info.AnchorUid = GetLongLoose(room, "uid");
                info.Title = GetStr(room, "title");
                info.AreaName = GetStr(room, "area_name");
                info.LiveStatus = GetIntSafe(room, "live_status");
                info.LiveStartTime = GetLongSafe(room, "live_start_time");
                info.Online = GetLongSafe(room, "online");
            }

            if (root.TryGetProperty("anchor_info", out var anchor) &&
                anchor.ValueKind == JsonValueKind.Object &&
                anchor.TryGetProperty("base_info", out var baseInfo) &&
                baseInfo.ValueKind == JsonValueKind.Object)
            {
                info.AnchorName = GetStr(baseInfo, "uname");
                info.AnchorFace = UrlUtil.Normalize(GetStr(baseInfo, "face"));
            }

            if (root.TryGetProperty("watched_show", out var watched) &&
                watched.ValueKind == JsonValueKind.Object)
            {
                info.Watched = GetLongSafe(watched, "num");
                info.WatchedText = GetStr(watched, "text_large");
                if (info.WatchedText.Length == 0) info.WatchedText = GetStr(watched, "text_small");
            }

            return (true, null, info);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, "获取直播间信息失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 从 getRoomPlayInfo 的响应里挑一个播放地址, 同时带出**实际档位**、**可选档位列表**
    /// 与**同一档位下的全部候选线路**(2026-12-05)。
    ///
    /// ★ 以前只取 <c>url_info[0]</c>: 一条线路劣化时只能整条重连, 而重连后**还是取同一条**,
    ///   于是"反复断流"变成死循环。现在把该 codec 下的所有 url_info 都拼出来,
    ///   交给播放器在重连时轮换 host(见 <see cref="Helpers.LiveUrlRotation"/>)。
    /// </summary>
    private static (string? url, int actualQn, List<(int qn, string label)> qualities, List<string> urls)
        PickLiveUrl(JsonElement data)
    {
        var qualities = new List<(int qn, string label)>();
        if (!data.TryGetProperty("playurl_info", out var pi) || pi.ValueKind != JsonValueKind.Object)
            return (null, 0, qualities, new List<string>());
        if (!pi.TryGetProperty("playurl", out var pu) || pu.ValueKind != JsonValueKind.Object)
            return (null, 0, qualities, new List<string>());

        // 清晰度描述: 直播的 qn/desc(例如 10000=原画 / 400=蓝光 / 250=超清 / 150=高清 / 80=流畅)
        if (pu.TryGetProperty("g_qn_desc", out var descs) && descs.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in descs.EnumerateArray())
            {
                if (d.ValueKind != JsonValueKind.Object) continue;
                var qn = GetIntSafe(d, "qn");
                if (qn <= 0) continue;
                var label = GetStr(d, "desc");
                qualities.Add((qn, label.Length > 0 ? label : LiveQnLabel(qn)));
            }
        }

        // ★ 先收集**全部** codec 的 accept_qn: 下面挑 URL 会在第一个 http_stream/flv 处提前返回,
        //   边挑边收集会漏掉后面 codec 的档位。accept_qn 才是"这个房间真正能给的档位",
        //   g_qn_desc 只是全站档位表 —— 原样列出来就会出现"每个直播间都是全部画质"(2026-11-13 修)。
        var accepted = new HashSet<int>();
        if (pu.TryGetProperty("stream", out var allStreams) && allStreams.ValueKind == JsonValueKind.Array)
        {
            foreach (var st in allStreams.EnumerateArray())
            {
                if (!st.TryGetProperty("format", out var allFormats) || allFormats.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var f in allFormats.EnumerateArray())
                {
                    if (!f.TryGetProperty("codec", out var allCodecs) || allCodecs.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var cd in allCodecs.EnumerateArray())
                    {
                        if (!cd.TryGetProperty("accept_qn", out var aq) || aq.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var qnNode in aq.EnumerateArray())
                            if (qnNode.ValueKind == JsonValueKind.Number && qnNode.TryGetInt32(out var qv) && qv > 0)
                                accepted.Add(qv);
                    }
                }
            }
        }

        string? first = null;
        var firstQn = 0;
        List<string> firstCandidates = new();

        if (pu.TryGetProperty("stream", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var st in streams.EnumerateArray())
            {
                var protocol = GetStr(st, "protocol_name");
                if (!st.TryGetProperty("format", out var formats) || formats.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var f in formats.EnumerateArray())
                {
                    var format = GetStr(f, "format_name");
                    if (!f.TryGetProperty("codec", out var codecs) || codecs.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var cd in codecs.EnumerateArray())
                    {
                        if (!cd.TryGetProperty("url_info", out var infos) ||
                            infos.ValueKind != JsonValueKind.Array || infos.GetArrayLength() == 0)
                            continue;

                        // base_url 自带一串 query(过期时间/签名), 但**必须去掉**:
                        // 真正要保留的是 url_info[].extra, 它才是配套的参数。直接拼 base_url 的
                        // 原始 query 在多数 CDN 上也能用, 但遇到需要 extra 的节点会 403 —— 统一只取路径。
                        var path = GetStr(cd, "base_url");
                        var q = path.IndexOf('?');
                        if (q >= 0) path = path[..q];
                        if (path.Length == 0) continue;

                        // ★ 拼出这个 codec 下的**全部**候选(主线路 + 备用 CDN), 保持接口顺序。
                        var candidates = new List<string>(infos.GetArrayLength());
                        foreach (var info in infos.EnumerateArray())
                        {
                            if (info.ValueKind != JsonValueKind.Object) continue;
                            var host = GetStr(info, "host");
                            if (host.Length == 0) continue;

                            var extra = GetStr(info, "extra");
                            // extra 实测有不带 '?' 的(直接就是 "expires=..."), 直接拼会变成 ".flvexpires=...",
                            // 整条 CDN 全部 403/404 —— 表现就是"视频播放出错, 请检查网络或尝试其他清晰度"。
                            if (extra.Length > 0 && !extra.StartsWith('?')) extra = "?" + extra;
                            candidates.Add(host + path + extra);
                        }
                        if (candidates.Count == 0) continue;

                        var currentQn = GetIntSafe(cd, "current_qn");

                        // http_stream(原流) + flv 是最优解: 延迟低、LibVLC 支持最成熟
                        if (protocol == "http_stream" && format == "flv")
                            return (candidates[0], currentQn,
                                FinishLiveQualities(qualities, accepted, currentQn), candidates);

                        if (first == null)
                        {
                            first = candidates[0];
                            firstQn = currentQn;
                            firstCandidates = candidates;
                        }
                    }
                }
            }
        }

        return (first, firstQn, FinishLiveQualities(qualities, accepted, firstQn), firstCandidates);
    }

    /// <summary>
    /// 补齐并排序清晰度列表:
    ///   · g_qn_desc 缺失时用 accept_qn 兜底;
    ///   · **有 accept_qn 时只保留真正支持的档位**(全站档位表里杜比/4K/2K/高清/流畅不一定
    ///     每个房间都有, 原样列出来用户点了会没反应);
    ///   · 保证"当前实际档位"在列表里(否则菜单没有可高亮项, 用户会以为按钮坏了)。
    /// </summary>
    private static List<(int qn, string label)> FinishLiveQualities(
        List<(int qn, string label)> qualities, HashSet<int> accepted, int actualQn)
    {
        if (qualities.Count == 0)
        {
            foreach (var qn in accepted)
                qualities.Add((qn, LiveQnLabel(qn)));
        }
        else if (accepted.Count > 0)
        {
            qualities.RemoveAll(x => !accepted.Contains(x.qn));
        }

        if (actualQn > 0 && qualities.All(x => x.qn != actualQn))
            qualities.Add((actualQn, LiveQnLabel(actualQn)));

        return qualities
            .GroupBy(x => x.qn)
            .Select(g => (g.Key, g.First().label))
            .OrderByDescending(x => x.Key)
            .ToList();
    }

    /// <summary>直播清晰度的中文名。★ 直播 qn 与点播不是同一套, 不能套 QnToLabel。</summary>
    private static string LiveQnLabel(int qn) => qn switch
    {
        30000 => "杜比",
        20000 => "4K",
        15000 => "2K",
        10000 => "原画",
        400 => "蓝光",
        250 => "超清",
        150 => "高清",
        80 => "流畅",
        _ => qn.ToString()
    };

}
