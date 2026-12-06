using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace BiliDesk.Services;

/// <summary>
/// 崩溃转储(minidump)的开关与落地(2026-11-28 新增, 2026-12-06 重做)。
///
/// ★ 为什么需要它:
///   用户报的"窗口冻住 → 进程消失"是**原生层**的崩溃 —— 典型是 libvlc 里的
///   0xc0000005(访问违例)。这类崩溃**不是 .NET 异常**, 所以
///   <c>DispatcherUnhandledException</c> 根本兜不住(errors.txt 里一个字都不会有);
///   事件查看器里也只剩一条"应用程序错误", 看不到崩在哪个模块的哪一行。
///   ⇒ 唯一能定位到具体代码路径的手段就是 minidump。
///
/// ★★★ 2026-12-06 为什么**废弃了原来的进程内 VEH**(#155/#156/#158 的真正元凶之一):
///   旧实现用 <c>AddVectoredExceptionHandler</c> + 一个**托管委托**接异常, 再调
///   <c>MiniDumpWriteDump</c>。实测发现:
///     ① 只要这个 VEH 装着, 任何 <c>Environment.FailFast</c>(WPF 的
///        <c>MS.Internal.Invariant.FailFast</c> 最终就是它)都会被 CLR 变成
///        `Invalid Program: attempted to call a UnmanagedCallersOnly method from managed code`
///        —— 退出码从正常的 0x80131623 变成 **0x80131506**。用户看到的
///        "coreclr + UnmanagedCallersOnly" 就是这么来的, 不是真的 UCO 误判;
///     ② FailFast 走的是 FailFast 通道, VEH 里那段 C# 根本执行不到 ⇒ **一个转储都写不出来**
///        (正好解释 #155 的"崩溃转储已开启, 但显示未检测到崩溃")。
///   结论: **绝不能用进程内托管 VEH 做崩溃转储**。
///
/// ★★★ 现在的做法: 用 .NET 运行时自带的 **createdump**(Windows 上随运行时一起安装):
///   在**进程启动之前**设置 `DOTNET_DbgEnableMiniDump` 等环境变量, 运行时在
///   FailFast / 原生 AV / 未处理异常时都会自动调用 createdump 写 minidump ——
///   不依赖任何进程内回调, 也不会改变进程原本的退出码。
///   ★ 环境变量只能由**父进程在 CreateProcess 时**给出(runtime 启动时读取一次);
///     在 App.OnStartup 里用 Environment.SetEnvironmentVariable 已经太晚(探针实测无效)。
///   ⇒ 因此用户打开"崩溃转储"后, 下次启动时由 <see cref="TryRelaunchForCrashDump"/>
///     带环境变量重新拉起自己(只多一次进程创建, 不建窗口/不抢单实例)。
///
/// ★ 开关: 默认**关**。设置页「问题诊断」里打开, 复现一次, 再导出诊断报告。
/// </summary>
public static class CrashDumpService
{
    /// <summary>WER 的 LocalDumps 根键(HKCU 下, 不需要管理员权限)</summary>
    public const string LocalDumpsRoot =
        @"Software\Microsoft\Windows\Windows Error Reporting\LocalDumps";

    /// <summary>WER 的转储类型: 1 = 完整转储, 2 = 小型转储(minidump)</summary>
    public const int MiniDumpType = 2;

    /// <summary>最多保留几个转储文件</summary>
    public const int MaxDumpFiles = 10;

    /// <summary>
    /// createdump 的文件名模板。`%p` = 进程 id, `%t` = 时间戳(.NET 7+ 支持)。
    /// ★ 不能写死文件名: 同一用户多次崩溃会互相覆盖, 只剩最后一份(还可能被占用写不进去)。
    /// </summary>
    public const string DumpFileNameTemplate = "BiliDesk-crash-%p-%t.dmp";

    /// <summary>标记"本进程是由崩溃转储引导重新拉起的" —— 防止无限递归重启。</summary>
    public const string BootstrappedEnvVar = "BILIDESK_DUMP_BOOTSTRAPPED";

    /// <summary>
    /// 转储目录里的"已开启"标记文件。
    /// ★ 为什么不能只信注册表: 部分安全软件/组策略会**拒绝写** HKCU 的
    ///   `Windows Error Reporting\LocalDumps`(本机探针实测 UnauthorizedAccessException)。
    ///   设置页与诊断报告不能因此显示"未开启", 否则用户以为没生效; 标记文件与注册表互为兜底。
    /// </summary>
    public const string EnabledMarkerFileName = ".crashdump-enabled";

    /// <summary>默认转储目录(数据目录下的 dumps 子目录)</summary>
    public static string DefaultDumpDirectory => Path.Combine(AppPaths.DataDir, "dumps");

    /// <summary>本平台是否支持(只有 Windows 有 createdump / WER)</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// 当前进程是否已经由带 DOTNET_Dbg* 环境变量的父进程拉起(即 createdump 已生效)。
    /// 设置页据此区分"已开启但需重启"与"本进程已生效"。
    /// </summary>
    public static bool IsRuntimeDumpActive
        => IsSupported
           && Environment.GetEnvironmentVariable("DOTNET_DbgEnableMiniDump") == "1"
           && Environment.GetEnvironmentVariable(BootstrappedEnvVar) == "1";

    /// <summary>注册表里当前登记的转储目录; 没开则 null</summary>
    public static string? CurrentDumpDirectory()
    {
        if (!IsSupported) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LocalDumpsRoot + "\\" + ExeName);
            var dir = key?.GetValue("DumpFolder") as string;
            if (!string.IsNullOrWhiteSpace(dir)) return dir;
        }
        catch
        {
            // 读不到再走标记文件兜底
        }

        // 注册表写不进去(安全软件/策略)时, 用转储目录里的标记文件判断。
        try
        {
            var fallback = DefaultDumpDirectory;
            if (!string.IsNullOrWhiteSpace(AppPaths.DataDir) &&
                File.Exists(Path.Combine(fallback, EnabledMarkerFileName)))
                return fallback;
        }
        catch { /* 忽略 */ }
        return null;
    }

    /// <summary>当前是否已开启(以注册表登记为准; 真正生效要重启进程)</summary>
    public static bool IsEnabled()
    {
        var dir = CurrentDumpDirectory();
        return !string.IsNullOrWhiteSpace(dir);
    }

    /// <summary>最近一次 Enable/Disable 的失败原因(诊断用; 成功时为 null)。</summary>
    public static string? LastEnableError { get; private set; }

    /// <summary>注册表项名(诊断用: 用户报"开了没生效"时先看这里是不是被改名了)。</summary>
    public static string DumpKeyName => ExeName;

    /// <summary>
    /// 打开转储: 建目录 + 登记 WER LocalDumps(兜底) + 返回实际生效的目录。
    /// ★ 进程内的 createdump 能力要**下次启动**才生效(见类注释), 所以这里不再装任何
    ///   进程内处理器 —— 那正是旧版把 FailFast 变成 0x80131506 的原因。
    /// </summary>
    public static string Enable(string? dumpDirectory)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("只有 Windows 支持崩溃转储");
        LastEnableError = null;

        var dir = string.IsNullOrWhiteSpace(dumpDirectory) ? DefaultDumpDirectory : dumpDirectory.Trim();
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(dir);

        // 顺手清一次老转储: 每次启动都开着的用户不该被十几个 .dmp 慢慢吃满磁盘。
        PruneOldDumps(dir);

        // 先落"已开启"标记(注册表被拦时, 设置页/诊断报告仍能正确显示状态)。
        try { File.WriteAllText(Path.Combine(dir, EnabledMarkerFileName), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); }
        catch (Exception ex) { LastEnableError = ex.GetType().Name + ": " + ex.Message; }

        // WER 的 LocalDumps 继续保留: 它能覆盖"进程被外部杀掉"这类 createdump 也接不住的情况。
        // (实测在本机/部分用户机器上 WER 不一定落盘, 所以它不是主路径, 只是兜底。)
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(LocalDumpsRoot + "\\" + ExeName, writable: true)
                            ?? throw new IOException("无法写入注册表: " + LocalDumpsRoot);
            // DumpFolder 必须是 REG_EXPAND_SZ —— WER 只认这一种类型, 写成 REG_SZ 会被忽略。
            key.SetValue("DumpFolder", dir, RegistryValueKind.ExpandString);
            key.SetValue("DumpType", MiniDumpType, RegistryValueKind.DWord);
            key.SetValue("DumpCount", MaxDumpFiles, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            // 写不进注册表不影响 createdump 主路径, 但记下原因供设置页/诊断报告排查
            LastEnableError = ex.GetType().Name + ": " + ex.Message;
        }

        return dir;
    }

    /// <summary>关闭转储(删掉注册表项与开启标记)。已在带转储环境变量的进程里要重启后才完全失效。</summary>
    public static void Disable()
    {
        if (!IsSupported) return;
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(LocalDumpsRoot + "\\" + ExeName, throwOnMissingSubKey: false);
        }
        catch
        {
            // 忽略
        }
        try
        {
            var marker = Path.Combine(DefaultDumpDirectory, EnabledMarkerFileName);
            if (File.Exists(marker)) File.Delete(marker);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>
    /// 如果用户开了崩溃转储、但当前进程不是带 DOTNET_Dbg* 环境变量启动的
    /// —— 带环境变量重新拉起自己。
    ///
    /// 返回值: true = 已经拉起新进程, 调用方应尽快退出当前进程;
    ///         false = 不需要/不能重启, 继续正常启动。
    ///
    /// ★ 必须在 **App.OnStartup 的早期**调用(还没建窗口/托盘): 重启用一次 CreateProcess
    ///   的代价用户几乎感知不到。
    /// ★ 由调用方传入转储目录(而不是这里读注册表): 注册表写入可能被安全软件/策略拦截,
    ///   但"设置里开着"这个意图是可靠的 —— 不能让它决定"要不要重启"。
    /// ★ 子进程会继承 <see cref="BootstrappedEnvVar"/>=1, 因此不会无限重启。
    /// ★ 只由"第一个实例"调用(单实例闸门之后), 第二个实例照旧只负责唤出主窗口。
    /// </summary>
    public static bool TryRelaunchForCrashDump(string? dumpDirectory)
    {
        if (!IsSupported) return false;
        if (IsRuntimeDumpActive) return false;      // 已经带环境变量, 别递归
        if (string.IsNullOrWhiteSpace(dumpDirectory)) return false;

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return false;
            var dir = Path.GetFullPath(dumpDirectory);
            Directory.CreateDirectory(dir);

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            // 原样带上命令行参数(例如以后的 --minimized); ArgumentList 会负责正确转义。
            foreach (var arg in Environment.GetCommandLineArgs().Skip(1)) psi.ArgumentList.Add(arg);

            // ★ createdump 的配置必须在进程启动前由环境给出, 详见类注释。
            ApplyDumpEnvironment(psi, dir);

            using var child = Process.Start(psi);
            return child != null;
        }
        catch
        {
            // 重启失败就按原样启动(没有转储总比打不开程序好)
            return false;
        }
    }

    /// <summary>
    /// 把 createdump 需要的环境变量写进一个 **即将启动** 的子进程配置。
    ///
    /// ★ 公开出来是为了让探针能走完全相同的配置(否则探针只能复制一份常量, 迟早分叉)。
    /// ★ 只在 `Process.Start` 之前调用才有效; 对当前已在运行的进程设置无效(runtime 只读一次)。
    /// </summary>
    public static void ApplyDumpEnvironment(ProcessStartInfo psi, string dumpDirectory)
    {
        psi.Environment["DOTNET_DbgEnableMiniDump"] = "1";
        psi.Environment["DOTNET_DbgMiniDumpType"] = "1";       // 1=Mini(栈 + 线程信息, 约 1~2MB)
        psi.Environment["DOTNET_DbgMiniDumpName"] = Path.Combine(dumpDirectory, DumpFileNameTemplate);
        psi.Environment["DOTNET_CreateDumpDiagnostics"] = "1";
        psi.Environment[BootstrappedEnvVar] = "1";
    }

    /// <summary>
    /// 转储按**本程序的文件名**登记 —— WER 是拿 exe 名去匹配 LocalDumps 子键的,
    /// 写死 "BiliDesk.exe" 会在改名/换目录后失配(用户以为开了却一个转储都没有)。
    /// </summary>
    private static string ExeName
    {
        get
        {
            try
            {
                using var p = Process.GetCurrentProcess();
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path))
                    return Path.GetFileName(path);
            }
            catch
            {
                // 拿不到就退回默认名(例如某些受限宿主)
            }
            return "BiliDesk.exe";
        }
    }

    /// <summary>
    /// 列出已有的转储文件(新的在前)。给"导出诊断报告"用。
    /// </summary>
    public static string[] ListDumpFiles(string? directory)
    {
        var dir = string.IsNullOrWhiteSpace(directory) ? DefaultDumpDirectory : directory;
        try
        {
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            return Directory.GetFiles(dir, "*.dmp", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 清洗转储目录: 只保留最近 <see cref="MaxDumpFiles"/> 个文件。
    /// 转储文件动辄几十 MB, 攒着不清会把磁盘吃满。
    /// </summary>
    public static void PruneOldDumps(string? directory)
    {
        var files = ListDumpFiles(directory);
        for (var i = MaxDumpFiles; i < files.Length; i++)
        {
            try { File.Delete(files[i]); } catch { /* 尽力而为 */ }
        }
    }

    /// <summary>
    /// 清空转储目录里的**全部**转储(用户手动清理时用, 界面上的"清空"按钮)。
    /// ★ 只删 .dmp 与 crash-notes.txt, 不碰目录里别的东西。
    /// </summary>
    public static int ClearDumps(string? directory)
    {
        var removed = 0;
        foreach (var f in ListDumpFiles(directory))
        {
            try { File.Delete(f); removed++; } catch { /* 尽力而为 */ }
        }
        try
        {
            var notes = Path.Combine(directory ?? DefaultDumpDirectory, "crash-notes.txt");
            if (File.Exists(notes)) { File.Delete(notes); removed++; }
        }
        catch { /* 忽略 */ }
        return removed;
    }
}
