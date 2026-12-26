using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器「窗口背景材质作用于 WPF 界面(顶栏 + 右侧信息栏)」的契约。
///
/// 材质(云母/亚克力)是 DWM 的窗口级能力: 播放器窗口必须照常申请材质(不能永久退出),
/// 否则 WPF 的顶栏/信息栏挂了 AppBackgroundBrush 也透不出材质。真正吃材质覆盖的是
/// RootGrid 与它上面的 TopBar / InfoPanel 这几层 WPF 界面; 视频区是原生 HwndHost,
/// 始终不透明, 不参与材质。
///
/// 断言只读源码文本, 不引用 WPF 类型(测试工程刻意不引 WPF, 见 BiliDesk.Tests.csproj)。
/// </summary>
public class PlayerBackdropMaterialPolicyTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(RepoRoot, Path.Combine(parts)));

    private static string FluentWindow() => Read("BiliDesk", "Views", "FluentWindow.cs");
    private static string PlayerFields() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.Fields.cs");
    private static string PlayerXaml() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.xaml");
    private static string PlayerFullscreen() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.Fullscreen.cs");
    private static string ThemeServiceSource() => Read("BiliDesk", "Helpers", "ThemeService.cs");
    private static string LightXaml() => Read("BiliDesk", "Themes", "Colors.Light.xaml");
    private static string DarkXaml() => Read("BiliDesk", "Themes", "Colors.Dark.xaml");

    /// <summary>抠出某个字符串数组字面量的内容(用来判断某个键有没有被登记进某些表)。</summary>
    private static string StringArrayOf(string source, string field)
    {
        var m = Regex.Match(source, Regex.Escape(field) + @"\s*=\s*\{(?<body>[^}]*)\}", RegexOptions.Singleline);
        Assert.True(m.Success, $"源码里找不到 {field} 的数组字面量");
        return m.Groups["body"].Value;
    }

    /// <summary>
    /// 播放器窗口必须和其它窗口一样跟随材质设置。
    /// 判据: 基类里没有"永久停用材质"的开关, 唯一能关材质的只有 resize 期间的临时停用
    /// (_backdropSuspended); 播放器也不许再覆写回永不申请材质。
    /// </summary>
    [Fact]
    public void 播放器窗口跟随窗口背景材质()
    {
        var fluent = FluentWindow();
        Assert.DoesNotContain("AllowBackdropMaterial", fluent);
        // 亚克力已移除: 窗口层只申请云母, 不再出现 wantAcrylic / BackdropMaterial.Acrylic 分支
        Assert.DoesNotContain("wantAcrylic", fluent);
        Assert.DoesNotContain("BackdropMaterial.Acrylic", fluent);
        Assert.Contains("var wantMica = !_backdropSuspended &&", fluent);
        Assert.Contains("if (_backdropSuspended)", fluent);

        Assert.DoesNotContain("AllowBackdropMaterial", PlayerFields());
    }

    /// <summary>
    /// WPF 界面三层都挂 AppBackgroundBrush: RootGrid(底) + TopBar + InfoPanel,
    /// 材质开启时每块可见区域正好叠两层; 退全屏还原 RootGrid 也必须还原成这把键。
    /// </summary>
    [Fact]
    public void 顶栏与右侧信息栏都吃窗口背景材质()
    {
        var xaml = PlayerXaml();
        Assert.Contains("<Grid x:Name=\"RootGrid\" Background=\"{DynamicResource AppBackgroundBrush}\">", xaml);
        Assert.Contains("<Border x:Name=\"TopBar\" Grid.Row=\"0\" Background=\"{DynamicResource AppBackgroundBrush}\"", xaml);
        Assert.Contains("<Grid x:Name=\"InfoPanel\" Grid.Column=\"1\" Background=\"{DynamicResource AppBackgroundBrush}\">", xaml);
        Assert.Equal(3, Regex.Matches(xaml, "Background=\"\\{DynamicResource AppBackgroundBrush\\}\"").Count);
        // 实色的 PlayerPageBackgroundBrush 已完全退出播放器界面
        Assert.DoesNotContain("PlayerPageBackgroundBrush", xaml);

        var fullscreen = PlayerFullscreen();
        Assert.Contains("\"AppBackgroundBrush\"", fullscreen);
        Assert.DoesNotContain("\"PlayerPageBackgroundBrush\"", fullscreen);
    }

    /// <summary>
    /// AppBackgroundBrush 必须在材质覆盖表里、且不在播放器浮层配色表里(否则"强制播放器深浅色"
    /// 会把顶栏/信息栏的底换掉); 已废弃的实色 PlayerPageBackgroundBrush 不再出现在两套色板中。
    /// </summary>
    [Fact]
    public void 页面底色键参与材质覆盖且不再保留实色专用键()
    {
        var themeService = ThemeServiceSource();
        Assert.Contains("AppBackgroundBrush", StringArrayOf(themeService, "SurfaceKeys"));
        Assert.DoesNotContain("AppBackgroundBrush", StringArrayOf(themeService, "PlayerChromeKeys"));
        Assert.DoesNotContain("PlayerPageBackgroundBrush", LightXaml());
        Assert.DoesNotContain("PlayerPageBackgroundBrush", DarkXaml());
    }
}
