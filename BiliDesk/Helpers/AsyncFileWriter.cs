using System;
using System.Threading;
using System.Threading.Tasks;

namespace BiliDesk.Helpers;

/// <summary>
/// "快照 + 后台合并写 + 版本作废 + 退出排空" 的通用落盘组件(2026-12-05 新增)。
///
/// ★ 为什么把它抽出来: 这套写法在 <see cref="Services.SettingsStore"/> 里已经被验证过
///   (见那里的 Save/WriteLoop/Flush 与它们的注释), 而仓库里还有几处**在 UI 线程上同步写盘**的
///   路径 —— 播放进度、动态已读基准 —— 它们每写一次就是一次真实的文件 IO。
///   在 SSD 上通常 <1ms, 但杀软实时扫描/机械盘偶发能到几十毫秒; 这些调用点又恰好落在
///   "拖动进度条松手""暂停""每次轮询结束"这类**用户能感知**的时刻。
///   ⇒ 抽成一份, 各处复用同一套(已经踩过坑的)语义, 而不是各写一遍。
///
/// ★ 三条语义(每一条都对应一个曾经出过的问题):
///   ① **合并写**: 连点/连拖时只落盘最后一次的值, 磁盘 IO 次数从 N 降到 1;
///   ② **版本作废**: 从"取走内容"到"真正写盘"之间可能又来了新内容 —— 那次旧写必须跳过,
///      否则会用旧值把新值覆盖回去(表现是"改了设置下次启动又变回去了");
///   ③ **排空(Flush)**: 退出前必须等"正在写的那一半"写完 —— 否则进程被砍在
///      File.WriteAllText 中间, 会留下半个 JSON, 下次启动解析失败 = 全部数据回默认。
///
/// ★ 线程安全: <see cref="Post"/> 可以在任意线程调(内部加锁)。
///   <see cref="Flush"/> 会**阻塞**调用线程, 所以只应该在退出路径上调。
/// </summary>
public sealed class AsyncFileWriter
{
    private readonly object _gate = new();

    /// <summary>目标文件路径(构造后不变)。</summary>
    private readonly string _path;

    /// <summary>待写内容; null = 队列空。</summary>
    private string? _pending;

    /// <summary>是否已经有一个后台写循环在跑(防重复排任务)。</summary>
    private bool _writing;

    /// <summary>写入内容的版本号: 用来让"已经取走旧内容的后台写"作废。</summary>
    private int _version;

    /// <summary>"在途写已落地(或已作废)"的信号。见 <see cref="Flush"/>。</summary>
    private TaskCompletionSource<bool>? _drained;

    /// <summary>写盘失败次数(诊断用: 一直涨说明目标目录不可写)。</summary>
    private int _failures;

    /// <summary>累计成功写盘次数(诊断用)。</summary>
    private int _writes;

    /// <param name="path">目标文件路径。父目录必须已存在(本类不创建目录)。</param>
    public AsyncFileWriter(string path)
        => _path = path ?? throw new ArgumentNullException(nameof(path));

    /// <summary>目标文件路径。</summary>
    public string Path => _path;

    /// <summary>累计成功写盘次数(诊断/单测用)。</summary>
    public int WriteCount { get { lock (_gate) return _writes; } }

    /// <summary>累计失败次数(诊断/单测用)。</summary>
    public int FailureCount { get { lock (_gate) return _failures; } }

    /// <summary>
    /// 排一次写入(异步)。连续调用会合并成"最终只落最后一次"。
    /// ★ 内容必须是**调用线程上已经序列化好的快照** —— 本类不会替你冻结可变状态。
    /// </summary>
    public void Post(string contents)
    {
        if (contents == null) return;

        lock (_gate)
        {
            _pending = contents;
            _version++;
            if (_writing) return;    // 已有循环在跑, 它会看到新内容
            _writing = true;
        }
        Task.Run(WriteLoop);
    }

    /// <summary>
    /// **同步**把未落盘的内容写净(进程退出前调)。
    ///
    /// ★★★ 这里踩过一个会导致**数据丢失**的坑(2026-12-05, 由 AsyncFileWriterTests 抓到):
    ///   初版照抄了"版本号 +1 作废在途写, 然后自己补写"的写法, 但本类是**通用写手** ——
    ///   它不知道"权威内容"是什么, 只持有调用方 Post 进来的那一份。
    ///   于是"作废在途写"就等于"把唯一那份内容扔了": 退出前调 Flush 反而**什么都没写**,
    ///   下次启动读到的是更早的旧文件(或干脆没有文件)。
    ///   ⇒ 正确做法: **不**作废, 而是等后台循环把队列彻底写空, 再补一次兜底。
    ///     合并语义由 <see cref="WriteLoop"/> 里的版本比对负责(它保证只写最新那份),
    ///     Flush 只负责"等到真的落盘"。
    ///
    /// ★ 为什么是 while 循环而不是等一次: 等待期间可能又有 <see cref="Post"/> 进来,
    ///   那次会让写循环继续跑 —— 必须一直等到它**真的退出**(_pending 为空且 _writing 为 false)。
    /// </summary>
    public void Flush()
    {
        while (true)
        {
            Task? wait;
            lock (_gate)
            {
                if (!_writing) break;   // 循环已退出且队列已空: 内容都落盘了
                _drained ??= new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _drained.Task;
            }
            try { wait.Wait(); } catch { /* 等待被中断也要继续等它落盘 */ }
        }

        // 兜底: 正常情况下这里恒为 null(写循环只在队列空时才退出)。
        // 留着是为了防"将来有人改动 Post/WriteLoop 的握手顺序"时静默丢数据。
        string? leftover;
        lock (_gate)
        {
            leftover = _pending;
            _pending = null;
        }
        if (leftover != null) WriteOnce(leftover);
    }

    /// <summary>后台写循环: 有内容就写, 没有就退出并把"在写"标记还给下一个调用者。</summary>
    private void WriteLoop()
    {
        while (true)
        {
            string json;
            int version;
            lock (_gate)
            {
                if (_pending == null)
                {
                    // 队列空了: 还标记 + 唤醒等"写净"的调用方(见 Flush)
                    _writing = false;
                    SignalDrainedLocked();
                    return;
                }
                json = _pending;
                version = _version;
                _pending = null;
            }

            // 取内容到真正落盘之间可能又有更新的内容进来 ⇒ 这次写已经过时, 跳过它。
            // 跳过是安全的: 新内容还在 _pending 里, 循环下一轮会写它。
            // ★ 这就是"合并写"的落点: 连点 50 次, 真正写盘的次数远少于 50。
            if (Volatile.Read(ref _version) == version) WriteOnce(json);
        }
    }

    /// <summary>真写一次(异常吞掉并计数: 落盘失败不该影响功能)。</summary>
    private void WriteOnce(string contents)
    {
        try
        {
            AtomicFile.WriteAllText(_path, contents);
            lock (_gate) _writes++;
        }
        catch
        {
            lock (_gate) _failures++;
        }
    }

    /// <summary>唤醒所有等"写净"的调用方。调用方须持 <see cref="_gate"/>。</summary>
    private void SignalDrainedLocked()
    {
        if (_drained == null) return;
        var tcs = _drained;
        _drained = null;
        tcs.TrySetResult(true);
    }
}
