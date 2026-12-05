using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>
/// 动态页左栏「未读红点」的**本地基准**: 每个 UP 主上次看到的最新一条动态的 id。
///
/// ★ 2026-11-06 起存的是动态 id(id_str, 雪花 id); 旧版存的是 bvid。
///   读取时两种都兼容: 数字 id 按大小比较, BV 开头的按 bvid 在动态流里的位置换算。
///   (服务见 <see cref="DynamicNotifyService"/>。)
///
/// ★ 为什么是本地判断而不是问接口(2026-10-15 用户选定):
///   B 站官方的"新动态"是服务端基线(请求带 update_baseline, 返回 update_num),
///   而本客户端走的那条动态接口没接这套。要拿它就得换接口 + 改请求参数, 风险大;
///   于是在本地记一份"上次看到的最新一条", 刷新时对不上就亮红点 —— 零接口改动。
///
/// ★ 语义边界(用户可能问"为什么红点不消失"): 红点表示"这个 UP 有新投稿, 你还没单独点进去看过",
///   **看一眼全部动态不算已读**(否则页面默认就停在全部动态, 红点一进页面就被自己清掉, 等于没有)。
///   点开某个 UP 才清它自己的红点。
///
/// ★ 首次运行只会建立基准、不显示红点: 没有基准时若直接判定"全是新的", 第一次打开动态页
///   会满屏红点 —— 那不是"有更新", 那只是"以前没记过"。
///
/// 落盘位置: %LocalAppData%\BiliDesk\dynamic_seen.json(与其它数据文件同一处)。
/// 读写全部包在 try/catch 里: 红点是锦上添花, 文件损坏/无权限都不能影响动态页本身。
///
/// ★ **只允许在 UI 线程调用**(Set/Flush/TryGet 都一样): 静态的 _map/_dirty 没有任何锁,
///   目前所有调用点都在 FollowViewModel 的 Dispatcher.InvokeAsync 里, 是安全的 ——
///   但那是"碰巧安全"。将来若有人在后台线程直接调这两个方法, 就是一次无声的数据竞争
///   (字典被并发写会抛 InvalidOperationException, 或更糟: 悄悄丢掉一条基准)。
/// </summary>
public static class DynamicSeenStore
{
    private static string FilePath => Path.Combine(AppPaths.DataDir, "dynamic_seen.json");

    private static Dictionary<long, string>? _map;
    private static bool _dirty;

    private static Dictionary<long, string> Map => _map ??= Load();

    /// <summary>当前记了多少个 UP 的基准。首次运行判断用它(0 = 还没建过基准)。</summary>
    public static int Count => Map.Count;

    private static Dictionary<long, string> Load()
    {
        try
        {
            // DataDir 还没就位时(理论上只有启动极早期)不碰文件系统 ——
            // Path.Combine("", "x.json") 会算出**相对路径**, 写出去就落到进程当前目录了
            if (string.IsNullOrEmpty(AppPaths.DataDir)) return new Dictionary<long, string>();
            if (!File.Exists(FilePath)) return new Dictionary<long, string>();
            var map = JsonSerializer.Deserialize<Dictionary<long, string>>(File.ReadAllText(FilePath));
            return map ?? new Dictionary<long, string>();
        }
        catch
        {
            // 读失败(损坏/无权限)等价于"没有基准": 下一次全部动态加载会重建基准, 不会崩
            return new Dictionary<long, string>();
        }
    }

    /// <summary>取某个 UP 上次看到的最新一条动态的 bvid; 没有基准时返回 false</summary>
    public static bool TryGet(long mid, out string bvid)
    {
        if (mid <= 0) { bvid = ""; return false; }
        return Map.TryGetValue(mid, out bvid!) && !string.IsNullOrEmpty(bvid);
    }

    /// <summary>记下某个 UP 最新看到的动态(只改内存, 落盘见 <see cref="Flush"/>)</summary>
    public static void Set(long mid, string bvid)
    {
        if (mid <= 0 || string.IsNullOrEmpty(bvid)) return;
        if (Map.TryGetValue(mid, out var old) && old == bvid) return;
        Map[mid] = bvid;
        _dirty = true;
    }

    /// <summary>取消关注时忘掉这个 UP 的基准(重新关注后从当前最新一条重新开始)。</summary>
    public static void Remove(long mid)
    {
        if (mid <= 0) return;
        if (Map.Remove(mid)) _dirty = true;
    }

    /// <summary>
    /// 把这一批改动写回磁盘。
    /// ★ 单独留一个 Flush 而不是让 Set 自己写: 首次加载会一次性给几十个 UP 建基准,
    ///   每个都写一遍文件就是几十次磁盘 IO —— 批量处理完写一次即可。
    /// ★ _dirty 在**写成功之后**才清: 放在 try 外面的话, 写盘失败(磁盘满/被占用/无权限)
    ///   会把"还没落盘"这件事一起丢掉, 下一次 Set 之前不再有任何重试机会 ——
    ///   表现是"红点这一整轮全白记了"。
    /// </summary>
    public static void Flush()
    {
        if (!_dirty) return;
        if (string.IsNullOrEmpty(AppPaths.DataDir)) return;   // 同上: 宁可不存, 也不写到相对路径
        try
        {
            // ★ 2026-12-05 性能: 落盘改走**后台合并写**。
            //   Flush 由 DynamicNotifyService.ApplyEntries 在 **UI 线程**、且持着它的 _gate
            //   的情况下调用(每 60 秒一轮, 一轮可能建几十个 UP 的基准) ——
            //   同步写盘就变成"每分钟一次 UI 线程上的文件 IO"。
            //   序列化仍在调用线程上做(纯内存), 写盘交给 AsyncFileWriter。
            // ★ _dirty 语义: 这里是"已排进写队列"就清。写盘真的失败时
            //   (磁盘满/无权限 —— 极少见) 由下一次 Set 重新置脏自然重试:
            //   ApplyEntries 每轮都会 Set 有变化的 UP, 之后紧跟一次 Flush。
            //   永久失败(如目标盘只读)属于本就无法保存的情况, 不为此加轮询重试。
            Writer.Post(JsonSerializer.Serialize(Map));
            _dirty = false;
        }
        catch
        {
            // 序列化失败只影响"下次启动红点准不准", 不该打扰用户;
            // _dirty 保持 true, 下一次 Flush 会再试一遍
        }
    }

    /// <summary>
    /// 后台合并写的落盘器(2026-12-05)。
    /// ★ 必须懒建: 路径依赖 AppPaths.DataDir, 那是 AppPaths.Init() 才赋值的。
    /// </summary>
    private static AsyncFileWriter? _writer;

    private static AsyncFileWriter Writer
        => _writer ??= new AsyncFileWriter(Path.Combine(AppPaths.DataDir, "dynamic_seen.json"));

    /// <summary>
    /// 进程退出前排空在途写(App.OnExit 调)。
    /// ★ 没有它, "最后一次 Flush 刚排进后台队列就退出"会丢掉那一轮的红点基准。
    /// </summary>
    public static void FlushAll()
    {
        _writer?.Flush();
    }
}
