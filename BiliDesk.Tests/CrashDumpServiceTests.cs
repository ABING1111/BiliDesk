using System.Diagnostics;
using System.IO;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 崩溃转储配置的纯逻辑契约(2026-12-06 重做为 .NET 运行时 createdump)。
///
/// 背景: 旧的进程内 VEH 方案会把 <c>Environment.FailFast</c> 变成
/// "Invalid Program: attempted to call a UnmanagedCallersOnly method from managed code"
/// (退出码 0x80131506) 且一个转储都写不出来。现在改为在**子进程启动前**注入
/// DOTNET_Dbg* 环境变量, 由运行时 createdump 落盘 —— 这组用例钉住变量名/文件名模板,
/// 防止哪天有人"顺手改名"导致转储静默失效。
/// </summary>
public class CrashDumpServiceTests
{
    [Fact]
    public void DumpFileNameTemplate_带pid与时间戳占位符()
    {
        Assert.Contains("%p", CrashDumpService.DumpFileNameTemplate);
        Assert.Contains("%t", CrashDumpService.DumpFileNameTemplate);
        Assert.EndsWith(".dmp", CrashDumpService.DumpFileNameTemplate, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApplyDumpEnvironment_写入createdump所需变量()
    {
        var psi = new ProcessStartInfo("BiliDesk.exe");
        var dir = Path.Combine(Path.GetTempPath(), "bd-dumpenv-test");

        CrashDumpService.ApplyDumpEnvironment(psi, dir);

        Assert.Equal("1", psi.Environment["DOTNET_DbgEnableMiniDump"]);
        Assert.Equal("1", psi.Environment["DOTNET_DbgMiniDumpType"]);
        Assert.Equal(Path.Combine(dir, CrashDumpService.DumpFileNameTemplate),
            psi.Environment["DOTNET_DbgMiniDumpName"]);
        Assert.Equal("1", psi.Environment[CrashDumpService.BootstrappedEnvVar]);
    }

    [Fact]
    public void 开启标记文件名是固定常量()
        => Assert.Equal(".crashdump-enabled", CrashDumpService.EnabledMarkerFileName);
}
