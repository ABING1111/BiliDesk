using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.ViewModels;
using BiliDesk.Views;

namespace BiliDesk;

public partial class App : Application
{
    /// <summary>
    /// 程序版本号 —— **单一来源**, 改版本只动这一处。
    /// 同步点(漏一个就会出现"关于页写 1.2.3、安装包文件名还是 1.2.2"这种不一致):
    ///   BiliDesk.csproj 的 &lt;Version&gt;、Publish\installer.iss 的 MyAppVersion、发布.ps1 的默认 $Version。
    /// </summary>
    public const string AppVersion = "1.9.6";

    public static MainViewModel MainVm { get; } = new();

    /// <summary>
    /// "程序真的要退出了"。
    ///
    /// 为什么需要它: 关闭键默认是"最小化到托盘"(见 MainWindow.OnClosing), 那条路径会
    /// Cancel 掉关闭事件 —— 而托盘菜单的「退出」和系统关机走的是同一个应用退出流程,
    /// 必须能绕过它。所有"确实要退出"的入口先把这个置 true 再 Shutdown。
    /// </summary>
    public static bool IsExiting { get; set; }

    /// <summary>
    /// 当前进程是否由 BiliDesk 自己启动(而不是探针/测试工程在进程内引用)。
    ///
    /// 探针会在自己的 EXE 里 `new App()` 复用 App.xaml 资源; 此时入口程序集是探针,
    /// WPF 会把 pack URI(包括相对路径的主题字典)按入口程序集解析, 找不到 BiliDesk 里的资源。
    /// 这类宿主也不该跑完整启动流程 —— 否则会抢单实例、建主窗口/托盘、起后台轮询。
    /// </summary>
    private static bool IsRealAppHost
    {
        get
        {
            var entry = Assembly.GetEntryAssembly();
            // entry 为 null 的宿主(极少数非托管宿主)按正常启动处理, 不要误判成探针
            return entry is null || ReferenceEquals(entry, typeof(App).Assembly);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // ★★★ 全局异常兜底必须放在**最前面**。
        //   2026-11-07 修: 原来它注册在 Svc.Settings.Load()/Session.Load()/VlcCore.Prewarm()
        //   之后 —— 初始化阶段的任何异常(配置文件被手改坏、LibVLC 原生库加载失败、
        //   数据目录不可写)会直接闪退, 且 errors.txt 里一个字都不会有, 用户与作者都拿不到线索。
        //   处理器自身只引用 AppPaths/App.ReportError, 不依赖任何服务, 前移无副作用。
        DispatcherUnhandledException += (_, args) =>
        {
            ReportError(args.Exception);
            // 致命异常(OOM/栈溢出/非法结构)继续"处理"只会让进程停在更坏的状态:
            // 记完日志就放行, 让进程按它自己的方式结束。
            var fatal = args.Exception is OutOfMemoryException
                or StackOverflowException
                or AccessViolationException;
            if (fatal) return;
            // 弹框节流: 初始化竞态或坏接口可能让这个处理器几秒内被触发十几次,
            // 连环弹框会把用户锁死在"点掉-又弹"里, 看不到任何可操作的东西。
            // ★ 2026-11-17: 探针/测试宿主只写日志, 不弹模态框 —— 否则 agent 每跑一次
            //   任务都会被这个框卡住(探针的异常栈已经完整落在 errors.txt 里)。
            if (IsRealAppHost && CanShowErrorDialog())
                MessageBox.Show(
                    "程序遇到一个错误, 已记录到\n" + AppPaths.LogFile + "\n\n" + args.Exception.Message,
                    "BiliDesk 出错了", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) ReportError(ex);
        };

        // 悬停提示默认要等 1000ms(系统 MouseHoverTime), 用户要求"出现得快一点"(2026-11-27)。
        // 放在建窗口之前: 全局默认值一改, 之后创建的每一个 ToolTip 都按新延时走。
        ToolTipTiming.Apply();

        // ★★★ 探针/测试宿主: 只提供 App.xaml 资源, 不跑真实启动流程。
        //   2026-11-17 修"agent 一执行任务就弹『找不到资源 assets/app.png』":
        //   探针在自己的 EXE 里 new App(), 入口程序集不是 BiliDesk —— 上面的兜底只记日志,
        //   这里直接返回, 避免创建 MainWindow/托盘、抢单实例、起后台轮询。
        //   需要的服务由探针自己初始化(见 .probes/*/Program.cs)。
        if (!IsRealAppHost)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return;
        }

        // ★★★ 单实例闸门必须放在**最前面**, 在初始化任何服务之前。
        //   为什么: 第二个实例一旦跑起来, 它会 Load 同一份 session.json/settings.json,
        //   再 Save 回去就会覆盖第一个进程刚写的状态(登录态/设置互相打架), 还会多占一份
        //   LibVLC 原生库。所以"不是第一个"时要把整个启动流程掐掉。
        //   把已在跑的实例叫到前台这件事由 SingleInstance 自己通过管道转达(见该文件)。
        if (!SingleInstance.Acquire())
        {
            // 不建任何窗口, 直接退出。用 Shutdown() 而不是 Environment.Exit():
            // 这时还没有窗口/托盘资源, 但走 WPF 的正规退出路径更稳。
            Shutdown();
            return;
        }

        // 系统关机/注销: 必须真的退出, 不能因为"关闭到托盘"把注销流程卡住
        SessionEnding += (_, _) => IsExiting = true;

        // 初始化数据目录与各项服务
        AppPaths.Init();
        Svc.Settings.Load();
        // 快捷键覆盖项存在 settings.json 里, 读盘后要立刻建好生效映射 ——
        // 漏了这一步的表现是"设置里明明改过键, 重启后又全变回默认"。
        Svc.Shortcuts.Reload();
        // 列表屏蔽条件存在 settings.json 里, 必须在 Load 之后同步一次。
        // (FilterService 构造时也读, 这行是兜住"更早被 XAML 的 x:Static 提前实例化"的顺序意外)
        FilterService.Instance.Reload();
        // ★ 崩溃转储: 按设置登记/移除 LocalDumps 与转储目录。
        //   createdump 只在**进程启动前**认环境变量(见 CrashDumpService), 所以如果设置开着、
        //   而本进程不是带 DOTNET_Dbg* 启动的, 这里带环境变量重启自己一次 ——
        //   否则 WPF Invariant.FailFast / 原生崩溃一个转储都不会留下。
        //   放在单实例闸门之后、建窗口之前: 只有第一个实例重启, 用户看不到窗口闪动。
        Svc.Settings.ApplyCrashDumpSetting();
        if (Svc.Settings.CrashDumpEnabled
            && CrashDumpService.TryRelaunchForCrashDump(CrashDumpService.DefaultDumpDirectory))
        {
            SingleInstance.ReleaseForRelaunch();
            Shutdown(0);
            return;
        }
        Svc.Theme.Initialize();
        Svc.Session.Load();
        // 本机观看历史(history.json)已整体移除: 历史统一看 B 站账号的云端记录。
        // 旧文件不读取也不删除 —— 万一用户日后需要, 数据还在原处。
        Svc.SearchHistory.Load();

        // 本机收藏夹(favorites.json)已整体移除: 收藏统一走 B 站账号的云端收藏夹。
        // 旧文件不再读取, 也不主动删除 —— 万一用户日后需要, 数据还在原处。

        // 后台预热 LibVLC 原生库。
        // ★★★ 2026-11-09: 不再在启动时预热(会让"只看列表"的用户白付约 28MB 常驻内存)。
        //   改为第一次悬停视频卡片时预热(见 VlcCore.PrewarmOnDemand 的说明) ——
        //   "悬停→点击"通常有几百毫秒, 足够把插件扫描跑完; 真没跑完也只是首次打开稍慢。
        //   (VlcCore 仍是进程级单例, 避免播放器反复开关导致的原生崩溃。)

        // 全局中键自动滚动(浏览器同款): 注册 ScrollViewer 类处理器, 一次装好全应用生效
        MiddleClickAutoscroll.Install();

        // 全局滚轮: "按设置的距离 + 弹簧物理滑过去" —— 引擎原生是逐格瞬移,
        // 观感一顿一顿的(2026-11-07 用户要求改成有滑动的曲线)。
        WheelScroll.Install();

        // ★★★ UI 线程冻结看门狗(2026-11-28 新增)。
        //   用户报"窗口冻住 → 进程消失", 而冻结中的 UI 线程跑不了任何异常处理器,
        //   .NET 的兜底也在那个线程上 ⇒ errors.txt 里一个字都没有。
        //   这个看门狗从**后台线程**去问 UI 线程"在吗", 累计等不到回复就认定冻结,
        //   并当场把"当时卡在哪"(靠 DiagnosticsState 的操作标记)写进日志。
        //   ★ 必须放在 Dispatcher 已就绪之后(构造时要用 Dispatcher), 也必须在
        //   单实例闸门之后 —— 第二个实例不该再起一个看门狗。
        Svc.FreezeWatchdog = new UiFreezeWatchdog(Dispatcher);
        Svc.FreezeWatchdog.Start();
        DiagnosticsState.Note("程序启动, 版本 " + AppVersion);

        // ★★★ UI 延迟常驻监控(2026-12-05 新增)。
        //   看门狗只抓 >5s 的灾难级冻结; 而用户平时抱怨的"卡"多半是几十毫秒的持续占用,
        //   那些永远到不了看门狗的阈值 ⇒ 手里没有任何"平时到底多顺"的基线。
        //   这里按 250ms 采样一次"期望触发 vs 实际触发"的差值, 每分钟汇总 p50/p95/max
        //   写进诊断状态(不占事件流水, 只有明显变差才追加一条)。
        //   ★ 必须放在 Dispatcher 就绪之后(构造时要用它), 也必须在单实例闸门之后。
        //   ★ 设 BILIDESK_NO_UI_LATENCY=1 可完全关闭(与其它诊断开关同风格)。
        Svc.UiLatency = new UiLatencyMonitor(Dispatcher);
        Svc.UiLatency.Start();

        // 顺带清理短视频的本地合流缓存(vcache)。
        // 平时每次合流完都会清一次, 这里再补一道: 用户如果从此不再看短视频,
        // 那批文件就再也没机会被清理了。放线程池里跑, 不占启动时间。
        _ = System.Threading.Tasks.Task.Run(ShortVideoCache.Prune);

        // 播放缓存(pcache, issue #67)的残留清理: 它是**会话级**临时缓存, 只在某个播放窗口
        // 存活期间有效。正常关窗会删; 这里兜底上次崩溃/强杀留下的目录。同样丢线程池。
        _ = System.Threading.Tasks.Task.Run(PlaybackCacheService.Instance.PruneStale);

        // 下载队列(2026-12-13): 上次退出时还在"下载中"的任务降级为"暂停", 等用户显式继续。
        // ★ 必须在任何下载入口可用之前跑完(它是同步的且很快), 否则界面会先看到
        //   一个"正在下载"但其实早已中断的条目。丢线程池会让缓存页闪一下旧状态。
        DownloadQueueStore.Instance.ResetInterrupted();

        // 封面图磁盘缓存(imgcache)的自动清理。
        // ★ 必须放在启动时做一次: 用户关了程序之后, 上一次会话里攒下的冷门封面
        //   没有机会再被"按下载量触发"的清理碰到 —— 而实测重度使用两天就能堆到 759MB。
        //   放线程池、不 await: 几千个文件的枚举不能挡启动。
        // ★ 运行期间还有一道"攒够 200 次新下载 + 间隔 30 分钟"的清理, 见 CoverLoader.NotifyCacheWritten。
        _ = System.Threading.Tasks.Task.Run(CoverLoader.PruneDiskCache);

        // 首次启动: 先过免责声明这道门。
        // 放在建主窗口**之前** —— 不同意就直接 Shutdown, 用户不该看到主界面一闪而过。
        // 老版本升级上来的用户也会被问一次: 声明里有"账号风控/数据丢失风险自担"这类实质内容,
        // 让所有人在同一份文本上确认一次更稳妥。
        if (!Svc.Settings.DisclaimerAccepted)
        {
            // ★ 这一句是"点了同意却退出了程序"的修复。
            //
            // App.xaml 里 ShutdownMode = OnMainWindowClose, 而 WPF 会把**第一个创建的窗口**
            // 认成 Application.MainWindow —— 在这里就是免责声明窗口。于是用户点「同意并继续」、
            // 窗口一关, WPF 认为"主窗口关闭了", 直接在 OnStartup 里把整个进程 Shutdown 掉,
            // 后面那两行创建主窗口的代码根本来不及执行。对外表现就是: 同意完程序自己没了。
            //
            // 改法: 过声明这道门期间先切到"只有显式 Shutdown 才退出", 拿到真正的主窗口后再改回去。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var disclaimer = new Views.Windows.DisclaimerWindow();
            disclaimer.ShowDialog();
            if (!disclaimer.Agreed)
            {
                Shutdown();
                return;
            }
            Svc.Settings.AcceptDisclaimer();
        }

        var main = new MainWindow();
        SvcWindow.Main = main;
        Svc.Navigate = new NavigationDispatcher(main);
        // 显式指定主窗口, 并把关窗即退出这条规则挂到它身上
        // (声明窗口已经占过一次 MainWindow 的位置, 这里不重新指认的话关掉主窗口不会退出程序)
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();

        // 系统托盘: 双击回主界面, 右键可退出(失败只记日志, 不影响启动)
        TrayService.Instance.Initialize();

        // UP 主动态新消息: 应用级轮询, 不依赖动态页是否打开。
        // 启动后立刻拉一次, 之后每 60 秒一次; 导航栏红点与动态页左栏共用这份状态。
        DynamicNotifyService.Instance.Start();

        // ★ 补齐写操作风控 Cookie(2026-11-12 修"换了扫码登录之后点赞报风控"):
        //   用户的 session.json 是上一版登录流程写的, 里面没有 b_nut/sid 这几项,
        //   而它们在 WebView2 的 Profile 里本来就躺着。启动后读一次即可, 用户无感 ——
        //   否则就得让用户"退出登录再登一次"才能用上点赞, 对这个修复来说太贵。
        //   后台做、不 await: WebView2 初始化要几百毫秒, 不能挡启动。
        // ★ 写操作风控预热(2026-10-12 用户报"冷门视频点赞报 -352 风控依然存在"):
        //   把设备指纹激活(buvid ExClimbWuzhi)提前到启动时做, 而不是等用户第一次点赞。
        //   否则用户点下点赞的那一刻要多等一次网络往返, 体感就是"点了没反应"。
        //   只读的静默请求, 失败无副作用。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(1500);
            try { await Svc.Api.WarmUpWriteAsync(); } catch { /* 预热失败不阻塞启动 */ }
        });

        BackfillRiskCookiesAsync();

        // ★ 用户**又双击了一次 exe**: 已经在跑的这个实例收到管道通知, 把主窗口叫到前台。
        //   只挡"不双开"而不做这件事, 用户看到的是"双击图标毫无反应", 会以为程序坏了。
        //   ShowRequested 在后台线程触发, 这里派发回 UI 线程再碰窗口。
        SingleInstance.ShowRequested += () =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // 复用托盘那套"显示主窗口"的逻辑(它已经处理了最小化还原 + Show + Activate)
                TrayService.Instance.ShowMainWindow();
                // 顺带把主窗口置顶闪一下: 只 Activate 有时会被其它前台窗口压住
                if (SvcWindow.Main is { } w)
                {
                    if (w.WindowState == WindowState.Minimized)
                        w.WindowState = WindowState.Normal;
                    w.Show();
                    w.Activate();
                    w.Topmost = true;
                    w.Topmost = false;   // 立刻取消: 只是借它把窗口顶到最前, 不做常驻置顶
                    w.Focus();
                }
            }));

        // 自动检查更新: 主界面起来后等 6 秒再查(避开启动高峰, 也别让"检查"和首屏加载抢网络)。
        // 查询本身是匿名请求; 失败会按原因弹出节流提示(24h 最多一次, 完全断网静默),
        // 细节见 UpdateChecker.AutoCheckAsync / NotifyFailureAsync。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(6000);
            await UpdateChecker.AutoCheckAsync();
        });
    }

    /// <summary>
    /// 从 WebView2 的 Profile 补齐写操作风控 Cookie(见 <see cref="SessionManager.BackfillRiskCookies"/> 的说明)。
    ///
    /// ★ 用**临时**隐藏的 WebView2(2026-11-07 P4), 不碰用户正在看的那个 —— 初始化一个 WebView2
    ///   要几百毫秒, 不能在启动路径上同步等它, 更不能抢正在显示的控件。
    /// ★ 全程静默: 这只是"锦上添花"的补齐, 失败/取不到都只是维持原状(旧行为), 不该打扰用户。
    /// </summary>
    private static async void BackfillRiskCookiesAsync()
    {
        try
        {
            if (!Svc.Session.HasLogin) return;

            // ★★ 设备指纹(buvid3/buvid4)优先补齐, 且**不依赖 WebView2**(2026-10-12 16:33 实测):
            //   用户重新扫码登录后 session.json 里 buvid3/buvid4/b_nut 全是空的, 点赞照旧报风控。
            //   这三个值 SPI 接口就能领到, 没必要等 WebView2 起不来就整体放弃。
            //   (登录窗口里也补了一次, 但那里是 fire-and-forget 被 Close() 掐断过 —— 双保险。)
            if (string.IsNullOrEmpty(Svc.Session.Current.Buvid3) ||
                string.IsNullOrEmpty(Svc.Session.Current.Buvid4))
            {
                await Svc.Api.EnsureBuvidAsync();
            }

            if (Svc.Session.HasRiskCookies) return;

            // ★ 用**临时**隐藏 WebView2(2026-11-07 P4): 以前是主窗口里常驻一个 1×1 的控件,
            //   初始化过之后那组 Chromium 进程会一直挂到进程退出 —— 登录用户即便从不打开
            //   内嵌网页, 也要常年付这 80~150MB。现在只在补齐这一下用一次, 用完立刻 Dispose。
            //   (详见 WebView2Service.CreateHiddenAsync 的说明。)
            var ok = false;
            try
            {
                await Svc.WebView2.WithHiddenAsync(async wv =>
                {
                    var cookies = await WebView2Service.ReadBiliCookiesAsync(wv);
                    Svc.Session.BackfillRiskCookies(cookies);
                    ok = true;
                });
            }
            catch
            {
                // 临时控件建不起来(WebView2 运行时装不上/被策略禁用): 下面还有兜底
            }

            // ★ WebView2 拿不到也要把 b_nut 补上: 它是登录时刻时间戳, 不依赖浏览器
            //   (2026-10-12: 原来这条路上是 return, 于是"WebView2 起不来"就等于"永远不补 b_nut")
            if (!ok) Svc.Session.BackfillRiskCookies(new Dictionary<string, string>());
        }
        catch
        {
            // 静默: 补不齐就退回改动前的行为(带 6 个 Cookie), 不会更坏
        }
    }

    /// <summary>记录异常到日志文件</summary>
    public static void ReportError(Exception ex)
    {
        try
        {
            lock (LogGate)
            {
                // 上限保护: errors.txt 只保留最近的错误(发布后没有任何清理它的途径,
                // 无限追加会在装了几年后变成几十 MB 的"古董日志", 反而没人看)。
                // ★ 2026-11-07 改为轮转而不是整份删除: 旧版超 1MB 直接 f.Delete(),
                //   正要排查的问题现场说没就没; 挪成 errors.txt.old, 现场永远保留最近两份。
                var f = new FileInfo(AppPaths.LogFile);
                if (f.Exists && f.Length > 1024 * 1024)
                {
                    var old = AppPaths.RotatedLogFile;
                    try { f.MoveTo(old, overwrite: true); }
                    catch { try { f.Delete(); } catch { /* 挪不掉也删不掉, 追加继续 */ } }
                }

                // ★ 带调用栈: SessionManager 这类"守卫主动上报"的合成异常没有原始堆栈,
                //   不补栈的话日志里只有一句话, 定位不到是哪条调用路径触发的。
                // ★ ex 本身有堆栈时原样输出(ToString 已含), 只给"干净"的合成异常补。
                var hasStack = !string.IsNullOrEmpty(ex.StackTrace);
                var body = hasStack ? ex.ToString() : ex + Environment.NewLine + Environment.NewLine +
                    new System.Diagnostics.StackTrace(1);
                File.AppendAllText(AppPaths.LogFile,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {body}\n\n");
            }
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>日志写入闸门: 多线程同时 AppendAllText 会抛 IOException("正由另一进程使用"), 串行化之。</summary>
    private static readonly object LogGate = new();

    /// <summary>
    /// 记一条**非异常**的诊断信息(2026-11-20, issue #98: 视频输出模块 / NVIDIA overlay 是否注入)。
    /// ★ 只在排查开关(如 BILIDESK_VLC_DEBUG=1)下调用, 普通运行不写;
    ///   因此不做单独的轮转 —— 它会追加到与错误日志同一个文件, 轮转由 <see cref="ReportError"/> 负责。
    /// </summary>
    public static void ReportNote(string note)
    {
        try
        {
            lock (LogGate)
                File.AppendAllText(AppPaths.LogFile,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [诊断] {note}\n\n");
        }
        catch
        {
            // 诊断写入失败不影响任何功能
        }
    }

    /// <summary>错误弹框节流: 同一分钟内最多弹两次, 其余只记日志(见 DispatcherUnhandledException 里的说明)。</summary>
    private static DateTime _lastErrorDialogUtc;
    private static int _errorDialogCountThisMinute;

    private static bool CanShowErrorDialog()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastErrorDialogUtc).TotalMinutes >= 1)
        {
            _lastErrorDialogUtc = now;
            _errorDialogCountThisMinute = 0;
        }
        if (++_errorDialogCountThisMinute > 2) return false;
        return true;
    }

    /// <summary>进程退出: 释放共享的 LibVLC 原生实例(窗口关闭时不释放, 避免反复创建销毁)</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        DynamicNotifyService.Instance.Stop();
        // ★ 2026-12-05: 这两份落盘已改成"后台合并写"(见 AsyncFileWriter), 退出前必须
        //   同步排空在途写 —— 否则"最后一次写完就退出"会丢掉那一笔。
        //   顺序放在 Stop 之后: Stop 不会再产生新的写入。
        DynamicNotifyService.FlushPendingSaves();
        // 播放进度: 退出前把内存里的最后一次位置落盘(播放器关窗时通常已经写过, 这里是兜底)。
        Svc.PlaybackProgress.Flush();
        // 设置是"异步合并写"的(见 SettingsStore.Save), 退出前把还在队列里的最后一次写入落盘,
        // 否则刚改完设置就退出会丢(表现是"改了的选项下次启动又变回去了")
        Svc.Settings.Flush();
        // 托盘图标先摘: 不摘的话 Explorer 会缓存一个"幽灵图标"直到鼠标划过
        TrayService.Instance.Dispose();
        // 看门狗的探测线程是后台线程(不会拦退出), 但显式停掉更干净:
        // 退出时 Dispatcher 已经在停, 探测线程会一直等一个永远不会来的派发。
        Svc.FreezeWatchdog?.Stop();
        // UI 延迟监控的计时器挂在 Dispatcher 上, 退出时停掉(否则可能在拆窗口期间还 Tick 一次)
        Svc.UiLatency?.Stop();
        // 播放缓存: 停掉回环监听、销毁残留会话(正常情况下各播放窗口已自己清过)。
        PlaybackCacheService.Instance.Shutdown();
        // 卡片悬停预览: 先停掉预览的 MediaPlayer, 再释放共享 LibVLC —— 顺序反了会让预览的解码线程
        // 在一个已经销毁的实例上回调(原生访问违例)。
        VideoPreviewService.Instance.Shutdown();
        VlcCore.Shutdown();
        base.OnExit(e);
    }
}
