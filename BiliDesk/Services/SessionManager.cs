using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>登录会话管理: 负责登录 Cookie 的持久化与分发</summary>
public class SessionManager
{
    public static SessionManager Instance { get; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "session.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>
    /// 全部可变状态(会话字段 + _loaded/_diskUnreadable)的唯一闸门。
    ///
    /// 为什么必须有: 本类被两条线程同时使用 ——
    ///   · UI 线程: UpdateFromCookies(登录成功) / Clear(退出登录) / BuildCookieHeader(每次请求);
    ///   · 线程池: App 启动预热(Task.Run → WarmUpWriteAsync → EnsureBuvidAsync → SetBuvid3/4 → Save)。
    /// 没锁时两个 Save 会互相踩同一个临时文件, BuildCookieHeader 也可能读到"改了一半"的会话。
    /// Monitor 是可重入的, 类内方法互相调用不会自锁。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>真正的可变会话。对外一律经 <see cref="Current"/> 发快照, 外部拿不到可变引用。</summary>
    private Session _current = new();

    /// <summary>
    /// 当前会话的快照(克隆)。
    ///
    /// 不能直接暴露可变引用: 外部(ApiClient/PassportService/WebView2Service/App)只读字段,
    /// 但线程池上的 EnsureBuvidAsync 正在补 buvid 时可能看到改了一半的状态。每次返回克隆,
    /// 读到的一定是某一瞬间的完整值; Session 是十来个 string 的小对象, 克隆成本可忽略。
    /// </summary>
    public Session Current { get { lock (_gate) return Clone(_current); } }

    /// <summary>
    /// 磁盘上的那一份是否已经读进内存了。
    ///
    /// 这是防"把登录态写没"的关键闸门: 会话的初值是全 null 的 `new Session()`,
    /// 只要没 Load 过, 任何一次 Save() 都会把磁盘上完好的登录态覆盖成空。
    /// </summary>
    private bool _loaded;

    /// <summary>
    /// 磁盘上那份文件在 Load() 时读不懂(JSON 坏了 / 被手改坏)。
    ///
    /// 它和 `!_loaded` 是两回事, 必须分开记, 否则会造出一个"永远登不上"的死局:
    /// 解析失败时既不置 _loaded(怕拿空会话覆盖那份还能人工救的文件), 又会把之后
    /// 真实登录的写入一起挡掉 —— 扫码明明成功了, 凭据却一个字落不了盘, 重启还是未登录。
    /// 解法是"把坏文件挪到一边、然后正常写"(见 ParkUnreadable): 坏数据保留下来(人工还有救),
    /// 同时也能重新登录 —— 既没有覆盖, 也没有把人卡死。
    /// </summary>
    private bool _diskUnreadable;

    /// <summary>
    /// 已保存的账号索引(多账号)。与 <see cref="_current"/> 一样只在 <see cref="_gate"/> 内读写。
    ///
    /// 它是"账号列表"的唯一来源; 凭据本身在 <c>accounts/&lt;mid&gt;.json</c>。
    /// 列表只存显示信息(mid/昵称/头像), 这样 UI 不需要为了画一行去解密整份会话。
    /// </summary>
    private List<AccountEntry> _accounts = new();

    /// <summary>
    /// "添加账号"过程中的留底。
    ///
    /// 加账号 = 用另一个账号扫码, 期间当前会话不能丢。登录成功后要把新会话
    /// 存成额外一条并切过去; 中途取消则恢复这份快照。
    /// null = 当前没有进行中的添加流程。
    /// </summary>
    private Session? _addAccountBackup;

    /// <summary>
    /// 账号存储(生产路径)。抽成字段而不是直接调静态方法, 是为了让单测能替换成临时目录 ——
    /// 否则测一次"存账号"就会覆盖用户真实的 accounts.json。
    /// </summary>
    private AccountStore _store = AccountStore.Default;

    private AccountStore Store => _store;

    /// <summary>会话变化(登录/退出)事件</summary>
    public event Action? Changed;

    /// <summary>
    /// 账号索引里的昵称/头像更新了(参数是该账号的 mid)。
    /// 在锁外触发: 订阅方可能要切回 UI 线程, 不能占着会话锁去排 Dispatcher。
    /// 首页问候语靠它把"后补到位的昵称"显示出来。
    /// </summary>
    public event Action<long>? ProfileChanged;

    /// <summary>
    /// 账号列表的快照(启动时按最近使用倒序, 运行期保持稳定)。UI 直接绑这个, 不需要自己去读文件。
    /// 运行期不按 LastUsedAt 重排: 切换账号时重排会让面板里的行整体错位 —— 点了第二行,
    /// 第二行却变成另一个账号(或直接消失到别处)。LastUsedAt 仍照常更新并落盘,
    /// 只是"显示顺序"不再跟着变; 下次启动重新排序。
    /// 每次返回新列表: 与 <see cref="Current"/> 同理, 外部拿不到内部可变引用。
    /// </summary>
    public IReadOnlyList<AccountEntry> Accounts
    {
        get { lock (_gate) return _accounts.Select(CloneAccount).ToList(); }
    }

    /// <summary>当前生效账号的 mid(未登录为 0)。</summary>
    public long CurrentMid
    {
        get { lock (_gate) return MidOf(_current); }
    }

    public bool HasLogin { get { lock (_gate) return !string.IsNullOrEmpty(_current.SessData); } }

    public void Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    _current = JsonSerializer.Deserialize<Session>(File.ReadAllText(FilePath), JsonOpts) ?? new Session();
                    _loaded = true;
                    _diskUnreadable = false;
                }
                else
                {
                    // 文件不存在 = 确实还没登录过, 这份空会话就是"真相", 允许往后落盘
                    _current = new Session();
                    _loaded = true;
                    _diskUnreadable = false;
                }
            }
            catch
            {
                // 解析失败: **不**置 _loaded(别立刻拿空会话去覆盖), 但记下"这份读不懂"。
                // 磁盘文件先留着 —— 等真的有一次要落盘的写入时, 由 ParkUnreadable() 挪走它。
                _current = new Session();
                _diskUnreadable = true;
            }

            // 多账号: 读账号索引, 并把"当前这份会话"补进索引。
            // 老用户升级后索引是空的, 而 session.json 里明明登录着 —— 不补这一条,
            // 账号列表里就一个都没有, 切号 UI 等于不存在。这里把当前 mid 补成唯一一条。
            _accounts = Store.LoadIndex();
            EnsureCurrentAccountInIndex();
        }
    }

    /// <summary>
    /// 把读不懂的那份 session.json 挪到一边(改名保留), 让后续写入能正常进行。
    ///
    /// 为什么是"改名"而不是"删掉": 那份文件可能是用户**唯一**的登录凭据,
    /// 只是恰好坏了 —— 留着它, 用户/作者还有机会从里面把 SESSDATA 捡回来。
    /// 改名之后磁盘上就没有可被覆盖的"好数据"了, 闸门一/二也不该再拦(见 Save)。
    /// 调用方必须已持有 <see cref="_gate"/>。
    /// </summary>
    private void ParkUnreadable()
    {
        if (!_diskUnreadable) return;
        try
        {
            if (File.Exists(FilePath))
            {
                var parked = FilePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(FilePath, parked, overwrite: true);
            }
        }
        catch
        {
            // 挪不动也不能把用户卡死: 下面照样允许写入(本来那份就已经读不懂了)
        }
        _diskUnreadable = false;
        _loaded = true;   // 磁盘上那份已经不在了, 现在这份空会话就是"真相"
    }

    public void Save()
    {
        // 全程持锁(包括文件 IO): 这里的不变量是"闸门判定 → 挪坏文件 → 落盘"必须原子,
        // 拆开的话并发 Save/Clear 会把闸门判定与实际写入之间的状态搞拧。
        // 会话文件只有几百字节、写入频率极低(登录/退出/补指纹), 锁内 IO 的代价可以忽略。
        lock (_gate)
        {
            try
            {
                // 磁盘上那份读不懂 -> 先挪开再写。不这么做的话, 下面的闸门一会把
                // **真实登录**的写入也挡掉, 用户就是"提示登录成功、重启仍未登录"且无法自救。
                ParkUnreadable();

                // 闸门一: 没 Load 过就绝不落盘。
                // 调用方想改会话, 前提是先知道当前会话是什么。没读过就写, 一定是覆盖。
                if (!_loaded)
                {
                    App.ReportError(new InvalidOperationException(
                        "SessionManager.Save() 在 Load() 之前被调用, 已拒绝(防止覆盖磁盘上的登录态)"));
                    return;
                }

                // 闸门二: 内存里没有登录态, 但磁盘上有 —— 这是"要把别人登出"的形状, 拒绝。
                // 不能只挡"SessData/Buvid3/Buvid4 三者全空": 只补了设备指纹就 Save 时
                // 状态是 SessData=null + Buvid3/Buvid4 有值, 三者不全空, 会把磁盘上好好的
                // 登录态覆盖掉。
                // 合法地想清空登录只有一条路: Clear()(删文件)。而"本来就是未登录"
                // 这一情形在磁盘上也是没有 SessData 的, 不会命中这条。
                if (string.IsNullOrEmpty(_current.SessData) && OnDiskHasLogin())
                {
                    App.ReportError(new InvalidOperationException(
                        "SessionManager.Save() 试图用一份未登录的会话覆盖磁盘上已登录的会话, 已拒绝"));
                    return;
                }

                // 序列化一份快照再写: 锁内拿到的是一致状态(本方法全程持锁, 直接序列化 _current 亦可,
                // 但克隆语义与对外 Current 保持一致, 万一日后有人把文件 IO 挪出锁外也不会踩空)。
                var json = JsonSerializer.Serialize(Clone(_current), JsonOpts);

                // 先写临时文件再原子替换: 直接覆写的话, 写入瞬间崩溃/断电会留下半个
                // session.json —— JSON 解析失败 = 登录态丢失, 用户要重新扫码。
                // 临时文件名带唯一后缀: 固定写 ".tmp" 时两个线程同时 Save 会互相覆盖
                // (File.Move 的 overwrite 只是兜住最后一写, 中间可能留下被写了一半的 .tmp)。
                var tmp = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, FilePath, overwrite: true);
                }
                finally
                {
                    // Move 失败时把临时文件扫掉, 免得数据目录里攒一堆 .tmp-xxx
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 尽力而为 */ }
                }
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>磁盘上那份 session.json 里有没有登录态(读不动/不存在都算没有)。调用方须持锁。</summary>
    private static bool OnDiskHasLogin()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(FilePath), JsonOpts);
            return s != null && !string.IsNullOrEmpty(s.SessData);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>从 WebView2 读取到的 Cookie 集合更新会话(登录成功后调用)</summary>
    public void UpdateFromCookies(IReadOnlyDictionary<string, string> cookies)
    {
        string? Get(string name) => cookies.TryGetValue(name, out var v) ? v : null;

        lock (_gate)
        {
            _current.SessData = Get("SESSDATA") ?? _current.SessData;
            _current.BiliJct = Get("bili_jct") ?? _current.BiliJct;
            _current.DedeUserID = Get("DedeUserID") ?? _current.DedeUserID;
            _current.DedeUserIDCkMd5 = Get("DedeUserID__ckMd5") ?? _current.DedeUserIDCkMd5;
            _current.Buvid3 = Get("buvid3") ?? _current.Buvid3;
            _current.Buvid4 = Get("buvid4") ?? _current.Buvid4;
            // 写操作风控 Cookie: 登录时浏览器里有这几个键, 不保存会导致扫码登录后点赞报风控
            // (见 Models.Session 里那一段的说明)。
            // 用 ?? 保留旧值: 新一轮登录没带这几个键时不该把已有值清掉。
            _current.BNut = Get("b_nut") ?? _current.BNut;
            _current.Sid = Get("sid") ?? _current.Sid;
            _current.BuvidFp = Get("buvid_fp") ?? _current.BuvidFp;
            _current.Blsid = Get("b_lsid") ?? _current.Blsid;
            Save();
            // 多账号: 登录/补全都同步账号文件与索引 —— 切号时读到的必须是最新凭据
            // (SESSDATA 会轮换, 只存登录那一刻的副本迟早失效)。
            PersistCurrentAccountLocked();
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// 写操作风控 Cookie 是否已经齐了(见 <see cref="Models.Session"/> 里那一段说明)。
    ///
    /// 判据只认 `b_nut` 一项: 它才是写接口风控最常被点名、且唯一可能缺失的那一个。
    /// 不能用 `b_nut` 和 `sid` 都非空当判据 —— <see cref="BackfillRiskCookies"/> 拿它当入口守卫时,
    /// 老用户 session.json 里 `sid` 一直有值, 于是恒为 true, 整个补齐方法永远不会执行。
    /// </summary>
    public bool HasRiskCookies { get { lock (_gate) return !string.IsNullOrEmpty(_current.BNut); } }

    /// <summary>
    /// 从一份浏览器 Cookie 里只补风控那几项, 不动登录凭据。
    ///
    /// 旧的 session.json 里没有这些字段; 这些值在 WebView2 的 Profile 里本来就躺着
    /// (扫码/账密登录都写过), 启动时读一次即可, 不必让用户退出登录再登一次。
    /// </summary>
    public void BackfillRiskCookies(IReadOnlyDictionary<string, string> cookies)
    {
        string? Get(string name) => cookies.TryGetValue(name, out var v) ? v : null;

        lock (_gate)
        {
            // 守卫(在锁内读同一份状态): 未登录不补; b_nut 已在就不重复补。
            if (string.IsNullOrEmpty(_current.SessData)) return;   // 没登录, 不补
            if (HasRiskCookies) return;                            // 已经齐了

            var bNut = Get("b_nut");
            var sid = Get("sid");

            // b_nut 是"登录时刻的 Unix 时间戳", 不是随机值 —— 服务端拿它算"这个会话存在多久了"。
            // 所以 Profile 里没有时也能自己造一个: 本次启动时刻就是合法的登录时刻
            // (老的 session.json 缺这个字段, 只是登录流程没记, 而不是没有登录时刻)。
            if (string.IsNullOrEmpty(bNut) && string.IsNullOrEmpty(_current.BNut))
                bNut = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

            if (string.IsNullOrEmpty(bNut) && string.IsNullOrEmpty(sid)) return;  // Profile 里也没有, 放弃

            _current.BNut = bNut ?? _current.BNut;
            _current.Sid = sid ?? _current.Sid;
            _current.BuvidFp = Get("buvid_fp") ?? _current.BuvidFp;
            _current.Blsid = Get("b_lsid") ?? _current.Blsid;
            Save();
        }
        Changed?.Invoke();
    }

    public void SetBuvid3(string buvid3)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(_current.Buvid3)) return;
            _current.Buvid3 = buvid3;
            Save();
        }
    }

    /// <summary>
    /// 强制覆盖设备指纹的第一半(buvid3)。**只有风控轮换指纹时该用**(见 ApiClient 的搜索降级链)
    /// —— 常规路径必须走 <see cref="SetBuvid3"/>, 那里有"已有就不覆盖"的保护, 保证设备身份稳定。
    /// </summary>
    public void ForceSetBuvid3(string buvid3)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(buvid3)) return;
            _current.Buvid3 = buvid3;
            Save();
        }
    }

    /// <summary>
    /// 记下设备指纹的第二半(buvid4)。
    ///
    /// 和 buvid3 不同: 每次拿到新的都要覆盖存下来, 不能像 SetBuvid3 那样"有就跳过"。
    /// 因为 `x/frontend/finger/spi` 每次都给一对全新的(不回吐已有的), 启动时优先复用本地
    /// 存的那份; 一旦又拿到新的, 就得把新的落盘, 否则内存与磁盘会分叉, 下次启动又变成另一台设备。
    /// </summary>
    public void SetBuvid4(string buvid4)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(buvid4)) return;
            if (string.Equals(_current.Buvid4, buvid4, StringComparison.Ordinal)) return;
            _current.Buvid4 = buvid4;
            Save();
        }
    }

    /// <summary>强制覆盖 buvid4, 与 <see cref="ForceSetBuvid3"/> 配套(风控轮换指纹用)。</summary>
    public void ForceSetBuvid4(string buvid4)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(buvid4)) return;
            _current.Buvid4 = buvid4;
            Save();
        }
    }

    /// <summary>
    /// 退出登录: 清空本地会话。
    ///
    /// 它是**唯一**合法的"把登录态弄没"的入口, 所以走的是"删文件"而不是"Save 一份空的" ——
    /// Save() 的两道闸门(没 Load 过不写 / 不许用未登录覆盖已登录)专门挡那种误写,
    /// 而这里是用户明确的意图, 不该被挡。删完之后 `_loaded` 保持 true:
    /// 文件没了 = 真相就是"未登录", 之后补设备指纹等写入都是合法的。
    /// </summary>
    public void Clear()
    {
        // 退出登录后无法播放、提示 B站限流: `Current = new Session()` 会把 buvid3/buvid4
        // 一起清空, 登出后这台设备在 B 站眼里变成"从没见过的新设备", 第一个请求无指纹发出、
        // 紧接着又现领指纹再重发, 稳定吃到 -412。
        // 所以登录凭据要清, 设备身份要留: buvid 是"这台机器的匿名编号", 与"我是谁(SESSDATA)"
        // 无关, 保留它既不会泄露身份, 也让登出前后的请求特征保持连续。
        lock (_gate)
        {
            var keepBuvid3 = _current.Buvid3;
            var keepBuvid4 = _current.Buvid4;
            var keepBuvidFp = _current.BuvidFp;

            _current = new Session
            {
                Buvid3 = keepBuvid3,
                Buvid4 = keepBuvid4,
                BuvidFp = keepBuvidFp,
            };
            _loaded = true;
            // 必须把保留下来的设备指纹写回磁盘: 文件已删, 若不落盘则内存里有、磁盘上无,
            // 下次重启 Load() 读不到 buvid 就变成"新设备"重新领一对, 登出后进程被杀也会白做。
            // 不复用 Save(): 它写的是 `Current`(字段全、含 bili_jct 等), 而这里只想要
            // "一个只含 buvid 的干净会话"; 且 Save() 的闸门二依赖 OnDiskHasLogin() 判断
            // 要不要拒绝覆盖, 在文件刚被删、要写一份"未登录"回去的语境下语义是拧着的。
            try
            {
                var keep = new Session
                {
                    Buvid3 = keepBuvid3,
                    Buvid4 = keepBuvid4,
                    BuvidFp = keepBuvidFp,
                };
                File.WriteAllText(FilePath, JsonSerializer.Serialize(keep, JsonOpts));
            }
            catch
            {
                // 忽略
            }

            // 退出登录时只在磁盘上确实已经没有指纹时才清 ApiClient 内存里的设备指纹
            // (让下一次重新领): `EnsureBuvidAsync()` 第一句就是"内存里这一对齐全就直接返回",
            // 若不清, 退出登录再重新扫码时它直接短路, 既不重新领也不落盘。
            // 上面 Clear() 刻意保留了 buvid3/buvid4, 所以不能无条件清 —— 否则内存空、磁盘有,
            // EnsureBuvidAsync 会从磁盘补回来, 但补齐之前那一个请求仍是无指纹的,
            // 而"零历史的新设备"正是风控最爱拦的。
            if (string.IsNullOrEmpty(_current.Buvid3) || string.IsNullOrEmpty(_current.Buvid4))
                Svc.Api.ResetBuvidCache();

            // 多账号: 退出登录 = 这个账号的凭据不再保留。
            // 只删当前这一个账号的文件, 别的账号原样留着 —— "退出登录"不该顺手清掉小号。
            var mid = MidOf(_current);
            if (mid <= 0 && !string.IsNullOrEmpty(_current.DedeUserID))
                long.TryParse(_current.DedeUserID, out mid);
            if (mid > 0)
            {
                Store.DeleteSession(mid);
                _accounts.RemoveAll(a => a.Mid == mid);
                Store.SaveIndex(_accounts);
            }
            _addAccountBackup = null;
        }

        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- 多账号
    //
    // 设计要点(改之前先读):
    //   · session.json 仍然是"当前生效会话", 切号 = 把另一份写进它 ⇒ ApiClient / WebView2 /
    //     所有 Session.Changed 订阅者零改动。
    //   · 账号凭据在 accounts/<mid>.json, 索引在 accounts.json。
    //   · 切换不经过 Save() 的两道闸门: 那两道是"防误写覆盖登录态", 而切号要写的就是
    //     另一份已登录会话。走独立的 WriteCurrentLocked()。

    /// <summary>把当前会话落成账号文件并更新索引(锁内调用)。</summary>
    private void PersistCurrentAccountLocked()
    {
        if (string.IsNullOrEmpty(_current.SessData)) return;
        var mid = MidOf(_current);
        if (mid <= 0) return;
        if (!Store.SaveSession(Clone(_current))) return;

        var entry = _accounts.FirstOrDefault(a => a.Mid == mid);
        if (entry == null)
        {
            if (_accounts.Count >= AccountStore.MaxAccounts) return;
            entry = new AccountEntry { Mid = mid };
            _accounts.Add(entry);
        }
        entry.LastUsedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Store.SaveIndex(_accounts);
    }

    /// <summary>
    /// 老用户升级后第一次启动: 索引是空的, 而 session.json 里登录着 ⇒ 把它补成第一条账号。
    /// 只补"有 SESSDATA 且 mid 有效"的那一份, 未登录不补。
    /// </summary>
    private void EnsureCurrentAccountInIndex()
    {
        if (string.IsNullOrEmpty(_current.SessData)) return;
        var mid = MidOf(_current);
        if (mid <= 0) return;
        if (_accounts.Any(a => a.Mid == mid)) return;

        var entry = new AccountEntry
        {
            Mid = mid,
            LastUsedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        _accounts.Insert(0, entry);
        Store.SaveSession(Clone(_current));
        Store.SaveIndex(_accounts);
    }

    /// <summary>登录/换号后补上昵称与头像(来自 nav 接口, 不阻塞登录流程)。</summary>
    public void UpdateAccountProfile(long mid, string? name, string? face)
    {
        if (mid <= 0) return;
        var changed = false;
        lock (_gate)
        {
            var entry = _accounts.FirstOrDefault(a => a.Mid == mid);
            if (entry == null) return;
            if (!string.IsNullOrWhiteSpace(name) && entry.Name != name)
            {
                entry.Name = name!;
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(face) && entry.Face != face)
            {
                entry.Face = face!;
                changed = true;
            }
            if (changed) Store.SaveIndex(_accounts);
        }
        if (changed) ProfileChanged?.Invoke(mid);
    }

    /// <summary>
    /// 拉某个已保存账号(不一定是当前账号)的昵称/头像并写进索引。
    /// 切号面板要显示头像+昵称, 但历史账号这两项是空的; 打开面板时逐条补齐。
    /// 用该账号自己的凭据构造 Cookie 打 nav —— 绝不动当前会话, 不会因为"补资料"被切号。
    /// 成功返回 true(索引已更新), 失败/该账号没凭据返回 false。
    /// </summary>
    public async Task<bool> RefreshAccountProfileAsync(long mid)
    {
        if (mid <= 0) return false;
        Session? session;
        lock (_gate)
        {
            if (!_accounts.Any(a => a.Mid == mid)) return false;
            session = Store.LoadSession(mid);
        }
        if (session == null || string.IsNullOrEmpty(session.SessData)) return false;

        var (ok, name, face) = await Svc.Api.GetNavProfileAsync(session);
        if (!ok) return false;
        UpdateAccountProfile(mid, name, face);
        return true;
    }

    /// <summary>
    /// 切到另一个已保存的账号。成功返回 null, 失败返回原因(界面直接 toast)。
    /// 先把当前会话存盘: 在 A 里刚做的登录态变化不能因为切到 B 而丢。
    /// </summary>
    public string? SwitchTo(long mid)
    {
        string? error = null;
        lock (_gate)
        {
            if (mid <= 0) return "账号无效";
            if (mid == MidOf(_current)) return null;

            var target = Store.LoadSession(mid);
            if (target == null) return "这个账号的登录信息已失效, 请重新登录";

            PersistCurrentAccountLocked();

            _current = target;
            _loaded = true;
            _diskUnreadable = false;
            WriteCurrentLocked();

            var entry = _accounts.FirstOrDefault(a => a.Mid == mid);
            if (entry != null)
            {
                entry.LastUsedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                // 只更新时间戳、不重排: 见 Accounts 的说明 —— 切号时重排会让账号面板里
                // 正在点的行错位。下次启动 LoadIndex 会按新时间戳排序。
                Store.SaveIndex(_accounts);
            }

            // 设备指纹是进程级缓存(ApiClient 的 _buvid3/_buvid4): 换号后必须让它重读,
            // 否则新账号的请求会带着上一个账号的指纹(风控侧看起来像"同一设备突然换了人")。
            Svc.Api.ResetBuvidCache();
        }

        if (error == null) Changed?.Invoke();
        return error;
    }

    /// <summary>开始"添加账号": 留底当前会话, 让登录窗口用另一个账号扫码。</summary>
    public void BeginAccountAdd()
    {
        lock (_gate) _addAccountBackup = Clone(_current);
    }

    /// <summary>
    /// 结束"添加账号"(登录成功或取消)。
    ///
    /// <paramref name="commit"/> = true: 把登录拿到的新会话存成额外一条并切过去;
    /// false: 恢复留底的会话(中途取消, 当前账号不能丢)。
    /// 调用方应已通过 <see cref="UpdateFromCookies"/> 写入了新会话。
    /// </summary>
    public string? CommitAccountAdd(bool commit)
    {
        string? error = null;
        lock (_gate)
        {
            var backup = _addAccountBackup;
            _addAccountBackup = null;

            if (!commit)
            {
                if (backup != null)
                {
                    _current = backup;
                    _loaded = true;
                    WriteCurrentLocked();
                }
                return null;
            }

            var mid = MidOf(_current);
            if (string.IsNullOrEmpty(_current.SessData) || mid <= 0)
            {
                error = "没有拿到登录凭据";
                if (backup != null)
                {
                    _current = backup;
                    _loaded = true;
                    WriteCurrentLocked();
                }
                return error;
            }

            if (!_accounts.Any(a => a.Mid == mid) && _accounts.Count >= AccountStore.MaxAccounts)
            {
                error = $"最多保存 {AccountStore.MaxAccounts} 个账号";
                if (backup != null)
                {
                    _current = backup;
                    _loaded = true;
                    WriteCurrentLocked();
                }
                return error;
            }

            PersistCurrentAccountLocked();
            WriteCurrentLocked();
            Svc.Api.ResetBuvidCache();
        }

        Changed?.Invoke();
        return error;
    }

    /// <summary>从列表里移除一个账号(删凭据 + 索引)。若删的是当前账号, 等同退出登录。</summary>
    public string? RemoveAccount(long mid)
    {
        if (mid <= 0) return "账号无效";
        bool wasCurrent;
        lock (_gate)
        {
            wasCurrent = mid == MidOf(_current);
            if (wasCurrent) return null;   // 当前账号走 Clear(), 由调用方判断
            Store.DeleteSession(mid);
            _accounts.RemoveAll(a => a.Mid == mid);
            Store.SaveIndex(_accounts);
        }
        Changed?.Invoke();
        return null;
    }

    /// <summary>
    /// 把当前会话写进 session.json(锁内调用, 绕开 Save 的两道闸门)。
    /// 只用于"切号/添加账号"这两条目标明确的路径 —— 它们要写的就是一份已登录会话。
    /// </summary>
    private void WriteCurrentLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Clone(_current), JsonOpts));
        }
        catch
        {
            // 写失败不抛: 内存里已经是新会话, 本次运行可用; 下次 Save() 会再写一次
        }
    }

    private static long MidOf(Session s)
        => long.TryParse(s.DedeUserID, out var mid) ? mid : 0;

    private static AccountEntry CloneAccount(AccountEntry a) => new()
    {
        Mid = a.Mid,
        Name = a.Name,
        Face = a.Face,
        LastUsedAt = a.LastUsedAt
    };

    /// <summary>构造请求用的 Cookie 头(锁内读一致快照)</summary>
    public string BuildCookieHeader()
    {
        lock (_gate) return BuildCookieHeaderFor(_current);
    }

    /// <summary>
    /// 用指定会话构造 Cookie 头(多账号补昵称/头像用)。
    /// 与 <see cref="BuildCookieHeader"/> 同源: 后者只是拿当前会话调它, 字段顺序/过滤规则完全一致。
    /// </summary>
    public static string BuildCookieHeaderFor(Session s)
    {
        var parts = new List<string>();
        void Add(string? name, string? value)
        {
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(value))
                parts.Add($"{name}={value}");
        }
        Add("SESSDATA", s.SessData);
        Add("bili_jct", s.BiliJct);
        Add("DedeUserID", s.DedeUserID);
        Add("DedeUserID__ckMd5", s.DedeUserIDCkMd5);
        Add("buvid3", s.Buvid3);
        Add("buvid4", s.Buvid4);
        // 写操作(点赞/投币/收藏)的风控 Cookie。Add 内部已过滤空值,
        // 所以老配置/未登录时它们不在, 行为与加这几个字段之前完全一致。
        Add("b_nut", s.BNut);
        Add("sid", s.Sid);
        Add("buvid_fp", s.BuvidFp);
        Add("b_lsid", s.Blsid);
        return string.Join("; ", parts);
    }

    /// <summary>克隆一份会话(Session 是纯 POCO, 逐字段拷贝即可)。调用方须持锁。</summary>
    private static Session Clone(Session s) => new()
    {
        SessData = s.SessData,
        BiliJct = s.BiliJct,
        DedeUserID = s.DedeUserID,
        DedeUserIDCkMd5 = s.DedeUserIDCkMd5,
        Buvid3 = s.Buvid3,
        Buvid4 = s.Buvid4,
        BNut = s.BNut,
        Sid = s.Sid,
        BuvidFp = s.BuvidFp,
        Blsid = s.Blsid,
    };
}
