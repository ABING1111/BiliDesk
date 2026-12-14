using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Models;
using LibVLCSharp.Shared;

namespace BiliDesk.Services;

/// <summary>
/// LibVLC 原生实例的进程级单例。
///
/// 为什么必须做成单例:
/// 之前每个播放器窗口都在构造函数里 new 一个 LibVLC, 在窗口关闭时 Dispose —— 而
/// LibVLCSharp 的 Core.Initialize / new LibVLC 属于"全进程只能初始化一次"的原生状态。
/// 快速反复开关播放器窗口时, 原生库被反复创建/销毁, 加上窗口销毁期间仍有原生回调
/// 进入托管代码, 会抛出 Windows 级错误弹窗:
///     "Exception Processing Message 0xc0000005 - Unexpected parameters"
/// (0xc0000005 = 访问违例, 不是 .NET 异常, 所以 DispatcherUnhandledException 兜不住它)
///
/// 现在统一由这里持有, 只在进程退出时释放一次。窗口开关只是挂载/卸载 MediaPlayer,
/// 不再触碰原生库的生命周期, 既消除了崩溃, 也让再次打开播放器变得更快。
/// </summary>
public static class VlcCore
{
    private static readonly object Gate = new();
    private static LibVLC? _instance;
    /// <summary>创建 _instance 时用的重采样模块(端点/设置变化时据此判断要不要重建)。</summary>
    private static string? _instanceAudioResampler;
    private static int _livePlayers;

    /// <summary>libvlc.dll / libvlccore.dll 所在目录</summary>
    public static string LibVlcDirectory =>
        Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");

    /// <summary>
    /// libvlc 插件目录(&lt;outdir&gt;/libvlc/win-x64/plugins/&lt;cat&gt;/*.dll)。
    ///
    /// ★ 为什么是"跟 libvlc.dll 放一起"而不是输出根目录(2026-09-26 瘦身时定的):
    ///   libvlccore 的插件扫描找的就是 libvlc.dll **同目录**下的 plugins/。以前我们把 plugins/
    ///   另拷一份到根目录、把 VLC_PLUGIN_PATH 指向那里, 结果发布包里同一套插件出现两次(-90MB)。
    ///   实测(bd-probe-vlc 探针, 在被测输出目录真播一段 MP4): 只留这一份时加载的模块数一模一样(497),
    ///   连 VLC_PLUGIN_PATH 指向不存在的目录都照样能播 —— 说明唯一必需的就是这一份。
    /// </summary>
    public static string PluginsDirectory =>
        Path.Combine(LibVlcDirectory, "plugins");

    /// <summary>高质量重采样模块: 有滤波器, 44.1→48 不会把镜像折回带内(见下面那段说明)。</summary>
    public const string AudioResamplerSpeex = "speex";

    /// <summary>
    /// 交给 libvlc 按优先级挑(= ugly: 采样率相同直接透传, 需要变比时最近邻)。
    /// 1.8.2 及以前的行为; 蓝牙端点用它避开 speex 接管时钟漂移补偿(见下面那段说明)。
    /// </summary>
    public const string AudioResamplerAny = "any";

    /// <summary>
    /// 诊断/应急覆盖: 值同 <see cref="ResolveAudioResampler"/> 的 preference
    /// (auto / speex / any / compat / ugly)。给"让用户零构建 A/B"留的入口。
    /// </summary>
    public const string AudioResamplerEnvVar = "BILIDESK_AUDIO_RESAMPLER";

    /// <summary>
    /// 设置项 → 解析器的偏好串(auto / speex / any)。
    /// </summary>
    public static string PreferenceOf(AudioResamplerMode mode) => mode switch
    {
        AudioResamplerMode.Speex => "speex",
        AudioResamplerMode.Compat => "any",
        _ => "auto",
    };

    /// <summary>
    /// 解析本次播放该用哪个重采样模块(**纯函数**, 便于单测)。
    ///
    /// 优先级: <paramref name="environmentOverride"/> &gt; <paramref name="preference"/> &gt; 端点类型。
    /// 端点类型是最后的兜底: **蓝牙 → any, 其它/未知 → speex** ——
    /// 为什么只能按端点而不是按采样率判断, 见 <see cref="BuildCoreArguments"/> 里的说明。
    /// </summary>
    public static string ResolveAudioResampler(string? preference = null,
        bool defaultOutputIsBluetooth = false, string? environmentOverride = null)
    {
        var choice = NormalizeResamplerChoice(
            string.IsNullOrWhiteSpace(environmentOverride) ? preference : environmentOverride);
        return choice switch
        {
            "speex" => AudioResamplerSpeex,
            "any" => AudioResamplerAny,
            _ => defaultOutputIsBluetooth ? AudioResamplerAny : AudioResamplerSpeex,
        };
    }

    /// <summary>偏好串归一化: 认得的映射到具体模块, 其余(含手改的垃圾值)一律 auto。</summary>
    private static string NormalizeResamplerChoice(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            "speex" => "speex",
            "any" or "ugly" or "compat" => "any",
            _ => "auto",
        };

    /// <summary>
    /// 开新播放器窗口前的准备(在 <see cref="Get"/> / new MediaPlayer **之前**调用, UI 线程)。
    ///
    /// ★★★ 2026-11-22 实测结论: **媒体级 `:audio-resampler=` 对 aout 无效, 别改回去**。
    ///   探针 select 模式(全局 speex + 媒体 ugly, mmdevice 输出)的原生日志里仍然是
    ///   `using audio resampler module "speex_resampler"`。原因: libvlc 的 MediaPlayer
    ///   自己持有一个 input_resource 并把它传给 input, aout 的父对象是 **MediaPlayer**,
    ///   不在 input 的继承链上 —— input 上的媒体选项 aout 根本读不到。
    ///   (对照: `:network-caching` / `:demux` 都是 input 的子对象读的, 所以它们有效。)
    ///   ⇒ 只能进程级选模块: 端点/设置变了且**当前没有播放器窗口**时在这里重建共享实例,
    ///     下一次起播生效; 有窗口在播就不动它(反复创建/销毁原生库是 0xc0000005 的高发场景)。
    /// </summary>
    public static void PrepareForNewPlayer()
    {
        lock (Gate)
        {
            if (_instance == null || Volatile.Read(ref _livePlayers) > 0) return;
            var resampler = CurrentAudioResampler();
            if (resampler == _instanceAudioResampler) return;
            App.ReportNote($"[Audio] 重采样模块变化, 重建 LibVLC: {_instanceAudioResampler ?? "-"} → {resampler}");
            DisposeInstanceLocked();
        }
    }

    /// <summary>按当前设置 + 当前默认输出端点解析出这次播放要用的模块。</summary>
    public static string CurrentAudioResampler() =>
        ResolveAudioResampler(PreferenceOf(SettingsStore.Instance.AudioResamplerMode),
            AudioOutputProfile.IsDefaultBluetooth(),
            Environment.GetEnvironmentVariable(AudioResamplerEnvVar));

    /// <summary>
    /// 构造共享 LibVLC 的基础参数(纯函数, 便于单测)。
    /// 只放会改变播放行为的选项; 诊断日志开关由 <paramref name="nativeDebugLog"/> 控制。
    /// <paramref name="audioResampler"/> 为 null 时按 any(兼容模式), 生产路径由
    /// <see cref="CurrentAudioResampler"/> 传具体模块。
    /// </summary>
    public static List<string> BuildCoreArguments(int networkCachingMs, VideoOutputMode videoOutput,
        bool nativeDebugLog = false, string? audioResampler = null)
    {
        var args = new List<string>
        {
            "--intf=dummy",
            "--no-osd",
            "--network-caching=" + networkCachingMs,

            // ★★★ 2026-11-21 / 2026-11-22 关于「音频重采样」，两条结论必须一起看：
            //
            //  ① **电流音**：VLC 3 的 --audio-resampler 默认 "any" 实际选中 ugly(最近邻/线性)，
            //     不是包里同样存在的 speex。B 站音轨绝大多数是 44.1kHz，而 Windows 声卡的
            //     混音格式几乎都是 48kHz ⇒ 每条视频都在经过 44.1→48 的重采样：
            //       · 实测(探针 bd-probe-audiodump 的 mem 模式: 44.1k/1kHz 正弦 → 48k 后
            //         把 PCM 抓回托管侧做正弦拟合)：
            //           ugly  THD+N = -27.7dB, 带内杂散 2.9k/4.9k = -42dBFS(信号 -8.7dBFS)
            //           speex THD+N = -85.5dB, 同一对杂散 = -116dB
            //         2.9k/4.9k 正是 44.1±1kHz 的镜像被 48k 采样折叠到的位置 ——
            //         听感就是持续的高频"电流声/数码味"。
            //
            //  ② **蓝牙耳机卡顿(1.8.3 回归)**：`--audio-resampler=speex` 是**全局**的，而
            //     aout 的重采样器**不是只在需要变比时才建**——`aout_FiltersNew()` 无条件调用
            //     FindResampler()，注释原文是 "the resampler needs to run even if resampling is 0"。
            //     ugly 在 1:1 时 `DoWork()` 直接原样返回 block(零开销)，而 speex 的
            //     `audio resampler` 子模块 **OpenResampler() 不检查采样率**(只有对应的
            //     audio converter 那个 Open() 检查)，所以 1:1 也会真的每块跑一遍 64 抽头
            //     定点 sinc。
            //     A2DP 耳机常见就是 44.1k，正好和 B 站 AAC 同为 44.1k ⇒ 这类设备上旧版这条链
            //     是直通，强制 speex 后却全程在做重采样。更要命的是这个对象**同时是 VLC 的
            //     时钟漂移补偿器**：`aout_DecSynchronize()` 判定 |drift| 超阈值后，每块把
            //     `fmt_in.i_rate` 改 ±2Hz，speex 每次都要 `speex_resampler_set_rate()` →
            //     `update_filter()`(重算约 520 个 sinc 值 + 重标定分数相位)。
            //     蓝牙是独立时钟、端点延迟大且抖，漂移补偿几乎一直开着；直连音响不会。
            //     ⇒ 症状就是"只有蓝牙一卡一卡"。
            //   ⇒ 结论: 默认回到 any(兼容模式); Auto 当年仅给直连端点 speex, 蓝牙端点保持 any。
            //     判断只能按端点类型：蓝牙 48k 端点对 44.1k 源同样会走 speex + 漂移补偿，
            //     按"源采样率 == 端点采样率"判会漏掉这一类。
            //   ★ 2026-12-15(issue #171): Auto 已停用并从设置选项移除 —— 老配置读盘时由
            //     AudioResamplerPreference.Normalize 归一成 Compat(any)。下面这个 Auto 分支
            //     只留作纯函数/旧调用兼容, 设置页不会再产生它（显式选 Speex 的用户仍保留）。
            //   ★ 该选项对 mmdevice/WASAPI 以及 afile/amem 所有 aout 都生效, 也覆盖
            //     直播/重连/聆听态。它只能在**进程级**设置 —— aout 的父对象是 MediaPlayer,
            //     读不到媒体级 `:audio-resampler=`(实测, 见 PrepareForNewPlayer 的说明);
            //     端点/设置变化由 PrepareForNewPlayer 在"没有播放器窗口"时重建实例来跟进。
            //   ★ speex_resampler 插件随 VideoLAN.LibVLC.Windows 发布, 发布裁剪清单
            //     (BiliDesk.csproj 的 TrimLibVLCPlugins)没有删它; 万一将来被删,
            //     libvlc 找不到指定模块会回落 "any"(实测传一个不存在的模块名仍能播,
            //     只是退回 ugly), 不会导致没声音。
            "--audio-resampler=" + (audioResampler ?? AudioResamplerAny),

        };

        var vout = VoutModuleFor(videoOutput);
        if (vout != null) args.Add("--vout=" + vout);

        // ★★★ 2026-11-21: 原生日志**只能**用 --verbose=2 打开详细级别。
        //   别再加 `--file-logging` / `--logfile=...`: 3.0.24 的 Windows 发布包
        //   plugins/logger/ 里只有 console logger, 没有 file logger 模块, 这两个选项
        //   在这个构建里不存在, 传了会让 `new LibVLC` 直接抛异常(详见 Get 里的说明)。
        //   落盘改由 Get 在实例创建后调用 SetLogFile() 完成。
        if (nativeDebugLog) args.Add("--verbose=2");

        return args;
    }

    /// <summary>
    /// 视频输出模块(2026-11-20, issue #98): 默认自动 = null, 让 libvlc 自己挑。
    /// ★ 非自动时把插件名写死在这里, 不让用户直接填字符串: 填错会得到"打不开任何视频"
    ///   且没有任何提示。可用插件已核对过(libdirect3d9_plugin / libglwin32_plugin)。
    /// </summary>
    public static string? VoutModuleFor(VideoOutputMode mode) => mode switch
    {
        VideoOutputMode.Direct3D11 => "direct3d11",
        VideoOutputMode.Direct3D9 => "direct3d9",
        VideoOutputMode.OpenGL => "glwin32",
        _ => null
    };

    /// <summary>
    /// 取得共享 LibVLC 实例; 首次调用时初始化原生库。
    /// 线程安全: 多个窗口/预热线程同时进入只会真正初始化一次。
    /// </summary>
    public static LibVLC Get()
    {
        lock (Gate)
        {
            if (_instance != null) return _instance;

            // VideoLAN.LibVLC.Windows 把原生库部署到 <outdir>/libvlc/win-x64/,
            // 而 LibVLC 默认只在 exe 同目录查找, 所以显式把路径告诉它。
            var libvlcDir = LibVlcDirectory;
            if (Directory.Exists(libvlcDir))
                Environment.SetEnvironmentVariable("LIBVLC_PATH", libvlcDir);

            try { Core.Initialize(Directory.Exists(libvlcDir) ? libvlcDir : null); }
            catch { /* 已初始化过, 忽略 */ }

            // 显式给一份插件绝对路径(和 libvlc.dll 同目录那份是同一个地方)。
            // ★ 不要再传 `--plugin-path=`: VLC 3.0.20 已经删掉了这个选项, 传了会打印
            //   "Warning: option --plugin-path no longer exists"(实测, 它不生效, 只是噪声)。
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", PluginsDirectory);

            // 网络缓冲: 用用户设置(设置页「网络缓冲」, 默认 1000 = 旧版行为)。
            // ★ 媒体级还会再带一份(见 PlayerWindow.BuildMedia), 这里给"没有带选项的路径"
            //   (直播/重播兜底/探针)一个一致的值; 运行中改设置不重建内核, 所以这里只在首次生效。
            // ★ 2026-11-01: 自动档时这里也用 BufferPolicy 算出的值 —— 没有媒体选项的路径
            //   一样该吃到"按带宽挑预读"的收益; 手动档等价于直接用设置值。
            // ★ 实测它对**起播速度**几乎没影响(缓存按网速灌), 影响的是播放中的抗抖动余量。
            //
            // ★★★ 别加**全局** `--demux=avformat`(2026-10-17 试过, 有致命副作用, 已撤回):
            //   它确实能修好 seek —— 实测 25%/70% 落点偏差都是 0ms(基线是 -32万ms)。
            //   **但它会把所有输入(包括 DASH 的 input-slave 音轨)都强制成 avformat**,
            //   且在旧版 3.0.20 + 同进程连开多个 LibVLC 时会让 seek 后直接进 Ended。
            //   ★ 2026-11-05: 现在改在 **Media 级**只给需要的那条流加 `:demux=avformat`
            //     (见 PlayerWindow.BuildMedia), 3.0.24 实测双流 + 远跳/HEVC 均正常;
            //     更重要的是它修掉了 mp4 demux 读不出 fMP4 最后分片、导致片尾静音的 bug。
            //   ⇒ 保持这里不传全局选项, 各片源在 BuildMedia 里自行决定。
            var caching = BufferPolicy.Resolve(BufferMediaKind.VodSingle, null, shortVideo: false,
                SettingsStore.Instance.NetworkCachingMs, SettingsStore.Instance.AutoBufferPolicy);

            var mode = SettingsStore.Instance.VideoOutputMode;
            var vout = VoutModuleFor(mode);
            var debug = Environment.GetEnvironmentVariable("BILIDESK_VLC_DEBUG") == "1";
            // 2026-11-22: 重采样模块不再写死 speex —— 蓝牙端点必须回到 any(见 BuildCoreArguments)。
            //   新安装默认 Compat(any); 旧配置里的 Auto 已在读盘时归一成 Compat(issue #171),
            //   这里仍保留 auto 解析分支: 环境变量覆盖与纯函数单测还在用。
            //   它是**进程级**选项: 端点/设置变化由 PrepareForNewPlayer 在开新播放器前重建实例,
            //   不在本方法里重建(这里可能正被预热线程调用)。
            var resampler = CurrentAudioResampler();
            var args = BuildCoreArguments(caching, mode, debug, resampler);

            // ★ 2026-11-14(issue #81): 原生日志开关。
            //   排查"播放几小时后卡死/断流"时必须看 libvlc 自己怎么说 ——
            //   "got disconnected, trying to reconnect" / "reconnection failed" /
            //   HTTP 403 这些只存在于原生日志里, 上层代码完全看不到。
            //   ⇒ 设 BILIDESK_VLC_DEBUG=1 就把原生日志落到 %LocalAppData%\BiliDesk\vlc-native.log。
            //   ★ 默认**不开**: debug 级别的日志很啰嗦, 挂一晚上能写几十 MB。
            //
            //   ★★★ 2026-11-21 修这个开关本身: 以前是往 args 里塞
            //     `--file-logging` + `--logfile=...`, 但 VideoLAN.LibVLC.Windows 3.0.24 的
            //     plugins/logger/ 里**只有 libconsole_logger_plugin.dll, 没有 file logger 模块**
            //     (libvlccore.dll 里连 "file-logging" 字符串都没有)。于是这两个选项在
            //     这个构建里是"未知选项", `new LibVLC(args)` 会直接抛
            //       "vlc: unknown option or missing mandatory argument `--file-logging'"
            //     —— 用户一设开关, 播放器反而打不开任何视频。
            //     现在改用 libvlc_log_set_file(LibVLCSharp 的 SetLogFile): 它直接传一个
            //     FILE*, 不经过 logger 插件, 因此不受裁剪影响。--verbose=2 仍要传,
            //     否则 libvlc 默认只上报 error 级(由 BuildCoreArguments 负责)。
            if (debug)
            {
                // 2026-11-20(issue #98): 排查"NVIDIA 叠加层把本应用当成游戏"时,
                // 先确认叠加层模块(nvspcap64.dll)到底有没有注入到本进程 —— 没有注入的话,
                // 换 vout 也是白换, 应该去 NVIDIA App 侧关叠加层。只在 debug 开关下记一条。
                try
                {
                    var nvModules = Process.GetCurrentProcess().Modules
                        .Cast<ProcessModule>()
                        .Select(m => m.ModuleName)
                        .Where(n => n.Contains("nvspcap", StringComparison.OrdinalIgnoreCase)
                                 || n.Contains("nvoglv", StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    App.ReportNote(
                        $"视频输出={vout ?? "auto"}, NVIDIA 图形模块={(nvModules.Length == 0 ? "未加载" : string.Join(", ", nvModules))}");
                }
                catch
                {
                    // 拿不到模块列表只是少一条诊断, 不影响播放
                }

                // 2026-11-22: 音频重采样选谁、为什么 —— 排查"蓝牙耳机一卡一卡"时,
                // 一眼要能看到当前端点是不是蓝牙、最终选了哪个模块(见 AudioOutputProfile)。
                App.ReportNote("[Audio] " + AudioOutputProfile.Describe(resampler));
            }

            _instance = new LibVLC(args.ToArray());
            _instanceAudioResampler = resampler;

            if (debug)
            {
                try
                {
                    // 注意: 每次启动会覆盖旧内容(与原来的 --logfile 行为一致)
                    _instance.SetLogFile(Path.Combine(AppPaths.DataDir, "vlc-native.log"));
                }
                catch (Exception ex)
                {
                    // 数据目录不可写 / FILE* 拿不到: 宁可不记日志, 也不能让播放器起不来
                    App.ReportError(ex);
                }
            }

            return _instance;
        }
    }

    /// <summary>
    /// 后台预热: 把原生库初始化 + 插件扫描的开销提前到"用户已经表现出要看的意图"时,
    /// 这样第一次点开视频通常不用再等那几百毫秒。
    ///
    /// ★★★ 2026-11-09: 不再在**启动**时预热。实测(本机 1080p/125%)LibVLC 的插件扫描
    ///   会让进程常驻多约 **28MB 私有内存 / 31MB 工作集** —— 而绝大多数启动会话
    ///   用户根本没点视频。现在改为**第一次悬停视频卡片时**再预热(见 VideoCard.OnMouseEnter),
    ///   既保住了"悬停→点击"这段通常有几百毫秒的准备时间, 又不让只看列表的用户白付这笔内存。
    ///   真的一启动就点视频(没经过悬停)也不会坏, 只是首次打开多等一次初始化。
    ///
    /// ★ 设环境变量 <c>BILIDESK_NO_VLC_PREWARM=1</c> 可完全关闭预热(内存敏感时用)。
    /// 失败只写日志, 不影响启动(真正的错误会在用户点开视频时暴露)。
    /// </summary>
    public static void PrewarmOnDemand()
    {
        if (Environment.GetEnvironmentVariable("BILIDESK_NO_VLC_PREWARM") == "1") return;
        if (Interlocked.Exchange(ref _prewarmStarted, 1) != 0) return;

        _ = Task.Run(() =>
        {
            try { Get(); }
            catch (Exception ex) { App.ReportError(ex); }
        });
    }

    private static int _prewarmStarted;

    /// <summary>当前有没有存活的播放器窗口(供"空闲回收"避让正在播放/暂停的视频)。</summary>
    public static bool HasLivePlayers => Volatile.Read(ref _livePlayers) > 0;

    /// <summary>登记一个窗口级 MediaPlayer(PlayerWindow 构造成功后调用)</summary>
    public static void RegisterPlayer() => Interlocked.Increment(ref _livePlayers);

    /// <summary>注销一个窗口级 MediaPlayer(PlayerWindow 关闭时调用)</summary>
    public static void UnregisterPlayer() => Interlocked.Decrement(ref _livePlayers);

    /// <summary>
    /// 进程退出时释放共享实例。
    /// 只有在"没有任何窗口级 MediaPlayer 存活"时才真正 Dispose:
    /// 退出瞬间若还有播放器没拆干净, 释放原生库正是 0xc0000005 访问违例的高发场景。
    /// 此时宁可交给操作系统回收(进程马上就结束了), 也不要冒弹错误框的风险。
    /// </summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            if (Volatile.Read(ref _livePlayers) > 0) return;
            DisposeInstanceLocked();
        }
    }

    /// <summary>
    /// 释放共享实例(调用方必须持有 <see cref="Gate"/>, 且已确认没有存活窗口)。
    /// 日志文件是原生 FILE*: 必须在 Dispose 之前关掉, 否则句柄和缓冲都要靠 CRT 退出时兜底。
    /// </summary>
    private static void DisposeInstanceLocked()
    {
        if (_instance == null) return;
        try { _instance.CloseLogFile(); } catch { /* 退出/重建阶段忽略 */ }
        try { _instance.Dispose(); } catch { /* 退出/重建阶段忽略 */ }
        _instance = null;
        _instanceAudioResampler = null;
    }
}
