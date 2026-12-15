using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;

namespace BiliDesk.Services;

/// <summary>
/// UI 线程冻结看门狗(2026-11-28 新增)。
///
/// ★ 要解决的正是用户报的那一类问题: "窗口冻住 → 我只能强杀进程 → 事后什么日志都没有"。
///   冻结中的 UI 线程跑不了任何异常处理器(.NET 的兜底也在那个线程上), 所以必须
///   **由另一个线程**去发现它, 并把"当时卡在哪"记下来。
///
/// ★ 三个部件:
///   ① <see cref="_probeThread"/> —— 后台线程, 定期往 UI 线程派发一个空操作,
///      **分段等**它完成。只要过了阈值还没完成, 就认定 UI 线程被卡住了。
///   ② <see cref="DiagnosticsState"/> 的"UI 线程当前操作"标记 —— 在那些**已知可能很久**
///      的活儿开始前打标记、做完撤掉。冻结发生时看一眼这个标记, 就知道它大概率卡在哪。
///   ③ <see cref="_policy"/> —— 判定阈值与"同一场冻结只报一次"的锁存(纯逻辑, 可单测)。
///
/// ★★★ **为什么必须"分段等"而不是一次性等到底**(2026-11-28 探针实测出来的坑):
///   一次性 `Task.Wait(30s)` 的写法, 只有在 UI 线程**恢复之后**才能拿到往返耗时 ——
///   也就是说"冻结报告"是在冻结**结束**时才写出来的, 而那时
///   "当时在做的那件事"早就做完了、标记也撤了 ⇒ 报告里只会写"(未标记)",
///   正好把最关键的那条线索丢掉。
///   ⇒ 改成每 200ms 问一次"回来了没": 一旦累计超过阈值, **当场**就写报告,
///     那时 UI 线程还卡着, 标记还在, 现场才是真的。
///
/// ★ 为什么不给 UI 线程抓调用栈:
///   .NET 没有跨线程抓另一个线程调用栈的公开手段(抓自己的可以, 但冻结时 UI 线程
///   根本跑不到抓栈那一步)。要拿到栈只能靠进程内 dump 或调试器, 都太重。
///   ⇒ 退而求其次: 用上面那个"当前操作"标记给出**线索**, 而不是假装能给出栈。
///   这也是为什么 <see cref="DiagnosticsState.BeginUiOperation"/> 要让各个耗时路径打标记。
///
/// ★ 线程安全: 探测线程与 UI 线程都会读写状态, 状态层自己加锁。
/// </summary>
public sealed class UiFreezeWatchdog
{
    /// <summary>两次探测之间的间隔(毫秒)。</summary>
    private const int ProbeIntervalMs = 1_000;

    /// <summary>一次探测里"分段等"的每段长度(毫秒)。</summary>
    private const int ProbeSliceMs = 200;

    /// <summary>
    /// 单次探测最多累计等多久(毫秒)。超过就放弃这一轮(UI 线程可能已经死了,
    /// 或者进程正在退出) —— 再等下去也只是白占一个线程。
    /// </summary>
    private const long ProbeWaitCapMs = 60_000;

    private readonly Dispatcher _dispatcher;
    private readonly UiFreezePolicy _policy;
    private readonly Thread _probeThread;

    /// <summary>
    /// 这一场冻结的**真实持续时长**(2026-12-05 新增)。
    ///
    /// ★ 为什么不能靠 <see cref="UiFreezePolicy"/> 报出来的那个数字:
    ///   它是"刚越过阈值的那一拍"(恒为 5.1s), 不是真实时长。冻 5 秒和冻 60 秒在日志里
    ///   长得一模一样, 于是没法回答"这次是轻微卡顿还是用户以为死机了"。
    /// ★ 为什么状态必须在这里而不是一次探测内: 探测每轮最多等 60s, 一次 90s 的冻结会跨轮,
    ///   只在轮内计时会把时长报短。详见 <see cref="UiFreezeDurationTracker"/>。
    /// </summary>
    private readonly UiFreezeDurationTracker _duration = new();

    /// <summary>进程是否正在退出(退出后不再探测, 否则 Dispatcher 已停, 探测线程会白等)。</summary>
    private volatile bool _stopping;

    /// <summary>冻结发生次数(诊断用: 一天卡了几次)。</summary>
    private int _freezeCount;

    /// <summary>最近一次冻结的描述(诊断用)。</summary>
    private volatile string _lastFreezeSummary = "(未发生过冻结)";

    public UiFreezeWatchdog(Dispatcher dispatcher, long thresholdMs = UiFreezePolicy.DefaultThresholdMs)
    {
        _dispatcher = dispatcher;
        _policy = new UiFreezePolicy(thresholdMs);

        _probeThread = new Thread(ProbeLoop)
        {
            IsBackground = true,   // 后台线程: 就算没停干净也不会拦着进程退出
            Name = "BiliDesk-UI看门狗",
            Priority = ThreadPriority.BelowNormal
        };
    }

    /// <summary>启动看门狗。</summary>
    public void Start() => _probeThread.Start();

    /// <summary>停掉看门狗(进程退出时调)。</summary>
    public void Stop()
    {
        _stopping = true;
        // 退出时收尾: 不让"半场冻结"的计时状态留到进程结束(诊断报告里会看到假数据)
        _duration.Reset();
    }

    /// <summary>最近一次冻结的描述(给导出诊断报告用)。</summary>
    public string LastFreezeSummary => _lastFreezeSummary;

    /// <summary>冻结次数(给导出诊断报告用)。</summary>
    public int FreezeCount => Volatile.Read(ref _freezeCount);

    /// <summary>探测循环(跑在后台线程上)。</summary>
    private void ProbeLoop()
    {
        while (!_stopping)
        {
            ProbeOnce();
            try { Thread.Sleep(ProbeIntervalMs); }
            catch { break; }
        }
    }

    /// <summary>
    /// 一轮探测: 派一个空操作给 UI 线程, 分段等它回来。
    /// 一旦累计超过阈值还没回来, **当场**判定为冻结并写报告(UI 线程还卡着, 现场是真的)。
    /// </summary>
    private void ProbeOnce()
    {
        DispatcherOperation op;
        try
        {
            // ★★★ 2026-12-15 从 Background(4) 提到 Input(5)。
            //   Background 低于 Normal(9)/Render(7)/Input(5)：只要派发队列里持续有 Normal 回调
            //   (封面重解码死循环、成批 InvokeAsync)，这个探针就排不上 —— 日志只剩
            //   "无响应约 5.0 秒 (未标记)"且永远没有"冻结结束"，看着像死锁其实是饿死
            //   (实测 dmp: 3,701 个 Pending 的 Normal 操作)。
            // ★ 但要说清限制: Input 只是**降低**被背景类工作饿死的概率，仍然低于 Normal。
            //   Normal 洪水照样能饿死它。所以看到这类记录时:
            //     · 先看同一时段的 "[UI 延迟] 最近一分钟偏慢" 行 —— 有值且 max 很大 ⇒ 队列饱和(用户确实卡),
            //       不是死锁;
            //     · 两者都没有、且进程仍在 ⇒ 才更像真的堵在原生/COM 调用里。
            //   判"是否真的没有执行任何托管代码"需要一份 dump 的 UI 线程栈，别靠这条日志下结论。
            op = _dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
        }
        catch
        {
            return;   // Dispatcher 已经停了(正在退出)
        }

        var sw = Stopwatch.StartNew();

        // ★★★ 2026-12-05: 冻结的**计时起点是这一轮探测的开始**, 不是"越过阈值那一刻"。
        //   第一版把 Begin 放在 ReportFreeze 里(阈值那一刻), 于是报出来的时长是
        //   "从越过阈值到恢复"—— 一次 6 秒的冻结只报 0.9 秒, 正好把最有意义的那 5 秒
        //   切掉了。真机探针(freezeprobe)抓到了这个错。
        //   ★ 为什么起点只能取到这里: UI 线程被堵住时我们没有任何手段知道它**从哪一刻**
        //     开始堵 —— 只能从"派出去的空操作迟迟不回来"推断。取本轮开始是最紧的上界
        //     (真实开始时刻最多比它早一个探测间隔, 即 1 秒)。
        _duration.Begin(Environment.TickCount64);

        var responsive = false;

        try
        {
            while (!_stopping && sw.ElapsedMilliseconds < ProbeWaitCapMs)
            {
                // ★ 分段等: 每 200ms 醒一次。UI 线程还卡着的话, 这段等待会一直超时,
                //   于是我们能在冻结**持续期间**就判定并报告 —— 而不是等它结束后才补记。
                if (op.Task.Wait(ProbeSliceMs))
                {
                    responsive = true;   // 回来了 ⇒ UI 线程是通的
                    break;
                }

                var elapsed = sw.ElapsedMilliseconds;
                var action = _policy.Tick(elapsed);
                if (action == UiFreezeAction.Report)
                    ReportFreeze(elapsed);
            }
        }
        catch
        {
            // 派发操作被取消/出错: 忽略
        }
        finally
        {
            // 这一轮结束(无论是回来了还是超时放弃):
            //   · 回来了 ⇒ 冻结结束, 解锁(下一次冻结还能再报);
            //   · 没回来 ⇒ 把它作废, 否则它还挂在派发队列里, 等 UI 线程缓过来时还会跑一遍
            //     (虽然是个空操作, 但会污染时序测量)。
            //   ★ 解锁**只能**走 OnResponsive: 用"传个小数字给 Tick"顺带解锁是错的 ——
            //     探测轮次一换(每轮最多等一分钟)锁存就被误清, 一次长冻结会重复报好几遍。
            if (responsive)
            {
                _policy.OnResponsive();
                // ★ 2026-12-05: 冻结真的结束了 —— 补一条"实际持续多久"。
                //   没有它, 日志里只有那句恒定的"无响应约 5.1 秒"(= 判定阈值), 看不出
                //   这次是轻微卡顿还是用户以为死机了。见 UiFreezeDurationTracker 的说明。
                ReportFreezeEnded();
            }
            else
            {
                try { op.Abort(); } catch { /* 已经执行了就算了 */ }
            }
        }

    }

    /// <summary>
    /// UI 线程重新响应: 若刚结束的是一场**已上报**的冻结, 补一条真实持续时长。
    ///
    /// ★ 只在"上报过"时写: 没越过阈值的轻微卡顿不该进日志(否则一天几十条噪声)。
    /// </summary>
    private void ReportFreezeEnded()
    {
        if (!_duration.OnRecovered(Environment.TickCount64, out var totalMs)) return;

        var summary = $"冻结结束, 实际持续 {totalMs / 1000.0:0.0} 秒";
        App.ReportNote($"[冻结] {summary}");
        DiagnosticsState.Note($"[冻结] {summary}");
    }

    /// <summary>确认冻结: 把现场写进日志。</summary>
    private void ReportFreeze(long elapsedMs)
    {
        var count = Interlocked.Increment(ref _freezeCount);

        // ★ 只**读取**当前这场冻结的时长并标记"已上报" —— 计时起点在 ProbeOnce 里
        //   (本轮探测开始那一刻), 不在这里。见 ProbeOnce 里那段说明。
        var realMs = _duration.NoteReport(Environment.TickCount64);

        var summary = $"UI 线程无响应约 {elapsedMs / 1000.0:0.0} 秒 (第 {count} 次)";
        _lastFreezeSummary = summary;

        // 此刻 UI 线程正在做的事(标记法, 见类注释)。
        var currentOp = DiagnosticsState.CurrentUiOperation ?? "(未标记 — 说明是某个没打标记的路径)";
        var ops = DiagnosticsState.ActiveUiOperations;

        var state = DiagnosticsState.Describe();
        App.ReportNote(
            $"[冻结] {summary}\n" +
            $"UI 线程当时正在做: {currentOp}\n" +
            (ops.Count > 1 ? $"进行中的操作: {string.Join(" → ", ops)}\n" : "") +
            $"真实持续(至此): {realMs / 1000.0:0.0} 秒\n" +
            $"\n{DescribeRuntimeSnapshot()}\n" +
            $"\n现场快照:\n{state}");

        DiagnosticsState.Note($"[冻结] {summary} (当时在做: {currentOp})");
    }

    /// <summary>
    /// 冻结现场的**运行时读数**(2026-12-05 新增)。
    ///
    /// ★ 要回答的问题: 这次冻结到底是"GC 风暴"、"布局风暴", 还是"阻塞在 IO"?
    ///   原来的报告只有"页面/视频/事件流水", 三者都长得差不多 —— 而处理方向完全不同。
    /// ★ 全部用**非阻塞**读数(GC.GetTotalMemory(forceFullCollection: false) / 计数器):
    ///   这段代码跑在探测线程上, 但一旦它自己要一次全量 GC, 就等于帮倒忙
    ///   (UI 线程正卡着, 再叠一次 GC 只会让冻结更久)。
    /// ★ 整段包在 try 里: 拿不到只是少几条读数, 绝不能让"报告冻结"这件事本身抛异常。
    /// </summary>
    private static string DescribeRuntimeSnapshot()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            using var proc = Process.GetCurrentProcess();
            return
                $"== 运行时读数 ==\n" +
                $"托管堆 = {GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024):0.0} MB\n" +
                $"GC 次数 = gen0:{GC.CollectionCount(0)} gen1:{GC.CollectionCount(1)} gen2:{GC.CollectionCount(2)}\n" +
                $"GC 碎片 = {info.FragmentedBytes / (1024.0 * 1024):0.0} MB\n" +
                $"工作集 = {proc.WorkingSet64 / (1024.0 * 1024):0.0} MB\n" +
                $"私有内存 = {proc.PrivateMemorySize64 / (1024.0 * 1024):0.0} MB\n" +
                $"线程池 = 线程 {ThreadPool.ThreadCount} / 排队 {ThreadPool.PendingWorkItemCount}\n" +
                $"进程线程数 = {proc.Threads.Count}";
        }
        catch (Exception ex)
        {
            return $"== 运行时读数 ==\n(取不到: {ex.GetType().Name})";
        }
    }
}
