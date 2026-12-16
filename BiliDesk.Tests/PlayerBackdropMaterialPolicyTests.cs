using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器「不吃窗口背景材质」的契约(2026-12-16)。
///
/// 用户报: 开着云母/亚克力时, 播放器背景页**有概率**变成特殊材质。
/// 这条修法由两半组成, 少一半就会复发, 而且都是"改错了不报错"的那种:
///   ① 播放器窗口**不申请**材质: 材质一开, <c>GlassFrameThickness = -1</c> 就把整个客户区
///      变成 DWM 玻璃区, 而播放器里装着视频 <c>HwndHost</c> —— 玻璃区 + HwndHost 是 WPF
///      已知的随机闪烁/穿透组合(dotnet/wpf#1176)。原来只在 resize 期间临时停材质,
///      盖不住"刚打开就露"(首帧 / 二次定位 / 恢复最大化);
///   ② 播放器的**页面底**不吃材质覆盖: 它原来挂在 SurfaceKeys 里的 AppBackgroundBrush 上,
///      材质开启时会被 ThemeService 换成"壁纸色调 + 半透明"。窗口不申请材质了、页面底却
///      还是材质色 ⇒ 看起来照样是"特殊材质"。
///
/// ★ 断言只读源码文本, 不引用 WPF 类型(测试工程刻意不引 WPF, 见 BiliDesk.Tests.csproj)。
/// ★ 这两条一旦被改回去, 表现是"偶发", 靠人工回归基本抓不到 —— 所以只能钉在源码上。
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

    /// <summary>抠出某个笔刷键的色值(去 alpha, 返回 6 位十六进制)。</summary>
    private static string ColorOf(string xaml, string key)
    {
        var m = Regex.Match(xaml, "x:Key=\"" + Regex.Escape(key) + "\"\\s+Color=\"#(?<c>[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6})\"");
        Assert.True(m.Success, $"色板里找不到 {key} 的颜色");
        var c = m.Groups["c"].Value.ToUpperInvariant();
        return c.Length == 8 ? c.Substring(2) : c;
    }

    /// <summary>抠出某个字符串数组字面量的内容(用来判断某个键有没有被登记进某些表)。</summary>
    private static string StringArrayOf(string source, string field)
    {
        var m = Regex.Match(source, Regex.Escape(field) + @"\s*=\s*\{(?<body>[^}]*)\}", RegexOptions.Singleline);
        Assert.True(m.Success, $"源码里找不到 {field} 的数组字面量");
        return m.Groups["body"].Value;
    }

    /// <summary>
    /// ★★★ 播放器窗口必须**永久**不申请材质 —— 而不是只在 resize 期间临时停。
    /// 判据: 基类留了一个可以覆写成 false 的开关, 且 ApplyChrome 的下游只有一个合并判据
    /// (`suppressBackdrop`); 只要还有一处直接读 `_backdropSuspended`, 就可能漏掉"永久停用"这条。
    /// </summary>
    [Fact]
    public void 播放器窗口永久不申请背景材质()
    {
        var fluent = FluentWindow();
        Assert.Contains("protected virtual bool AllowBackdropMaterial => true;", fluent);
        Assert.Contains("var suppressBackdrop = _backdropSuspended || !AllowBackdropMaterial;", fluent);
        // 下游不许再单独读 _backdropSuspended (那是本次修的"漏一处就复发"点)
        Assert.DoesNotContain("if (_backdropSuspended)", fluent);
        Assert.DoesNotContain("!_backdropSuspended &&", fluent);
        Assert.DoesNotContain("AcrylicBackground || _backdropSuspended", fluent);

        // 播放器: 覆写成 false, 并且别在别处又把它改回 true
        var player = PlayerFields();
        Assert.Contains("protected override bool AllowBackdropMaterial => false;", player);
    }

    /// <summary>
    /// ★★ 页面底必须挂在**不吃材质覆盖**的键上: 根网格 / 顶栏 / 信息栏三处, 以及退全屏时
    /// 那句还原 —— 少一处, 那一条又会变成材质色(尤其"退全屏后背景页变成特殊材质")。
    /// </summary>
    [Fact]
    public void 播放器页面底不吃材质覆盖()
    {
        var xaml = PlayerXaml();
        Assert.Contains("<Grid x:Name=\"RootGrid\" Background=\"{DynamicResource PlayerPageBackgroundBrush}\">", xaml);
        Assert.Contains("<Border x:Name=\"TopBar\" Grid.Row=\"0\" Background=\"{DynamicResource PlayerPageBackgroundBrush}\"", xaml);
        Assert.Contains("<Grid x:Name=\"InfoPanel\" Grid.Column=\"1\" Background=\"{DynamicResource PlayerPageBackgroundBrush}\">", xaml);
        // 播放器里任何一处都不该再用会被材质染色的页面底
        Assert.DoesNotContain("DynamicResource AppBackgroundBrush", xaml);

        var fullscreen = PlayerFullscreen();
        Assert.Contains("\"PlayerPageBackgroundBrush\"", fullscreen);
        Assert.DoesNotContain("\"AppBackgroundBrush\"", fullscreen);
    }

    /// <summary>
    /// ★★ 页面底这个键本身: 深浅两套色板都要有, 取值等于窗口实色底(无材质时观感零变化),
    /// 且**不许**登记进材质覆盖表(`SurfaceKeys`)或播放器浮层配色表(`PlayerChromeKeys`) ——
    /// 前者会让材质重新染上来(本 bug 的直接原因), 后者会让"强制播放器浅/深色"把页面底也换掉。
    /// </summary>
    [Fact]
    public void 页面底键与窗口实色同色且不参与材质与播放器配色覆盖()
    {
        var light = LightXaml();
        var dark = DarkXaml();
        Assert.Equal(ColorOf(light, "WindowSolidLightBrush"), ColorOf(light, "PlayerPageBackgroundBrush"));
        Assert.Equal(ColorOf(dark, "WindowSolidDarkBrush"), ColorOf(dark, "PlayerPageBackgroundBrush"));

        var themeService = ThemeServiceSource();
        Assert.DoesNotContain("PlayerPageBackgroundBrush", StringArrayOf(themeService, "SurfaceKeys"));
        Assert.DoesNotContain("PlayerPageBackgroundBrush", StringArrayOf(themeService, "PlayerChromeKeys"));
    }
}
