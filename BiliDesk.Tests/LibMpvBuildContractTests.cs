using System;
using System.IO;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// libmpv 原生库构建契约。
///
/// 背景: libmpv-2.dll 不入库, 但 csproj 以前用 Condition="Exists(...)" 静默跳过复制,
/// 构建显示成功、运行后 P/Invoke 找不到 DLL, 视频起播失败。这里把"缺失必须让构建失败"
/// 钉死, 防止以后又退回静默跳过。
/// </summary>
public class LibMpvBuildContractTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    [Fact]
    public void 缺少libmpv原生库时构建直接报错而不是静默跳过()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot, "BiliDesk", "BiliDesk.csproj"));

        // 必须有显式存在性校验目标, 且对缺失直接 Error(不是 Warning/Condition 跳过)。
        Assert.Contains("Name=\"EnsureLibMpvNativeLibrary\"", csproj);
        Assert.Contains("!Exists('$(MSBuildProjectDirectory)\\libmpv\\win-x64\\libmpv-2.dll')", csproj);
        Assert.Contains("<Error Condition=", csproj);
        // 复制项本身不能再带 Exists 条件, 否则缺失时会被静默忽略。
        Assert.DoesNotContain("Condition=\"Exists('libmpv\\win-x64\\libmpv-2.dll')\"", csproj);
    }
}
