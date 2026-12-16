using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器浅色「视频区填充底」的**取值契约**(2026-12-16 压暗的中性白 #E5E5E5)。
///
/// 2026-12-16 走了两步: 暖白 #F2F0EB → 纸白 #EAE5D9(压亮度) → **同亮度的中性白 #E5E5E5**
/// (用户"改回白色, 但压暗处理": 要白, 不要纸的黄色, 亮度别再涨回去)。
///
/// 用户的要求只有一句:「只改播放器填充背景, 其他不要动」—— 于是这条底线也写进测试:
/// 边带 / 聆听画布 / 全屏底是同**一块**填充底, 必须同色; 而控制栏、弹层、信息栏一个都不许跟着改。
///
/// 这套里有两类"写错了不会报错"的坑, 只能把源码当文本对一遍:
///   · 填充底的色值分别落在 XAML 与两个 C# 文件里, 差一个字节就是缩放/进全屏时画面四周
///     露出"两种白"的接缝(2026-12-13 踩过);
///   · COLORREF 是 0x00BBGGRR, 手抄十六进制极容易把 RGB 顺序写反 —— 反了以后颜色偏蓝,
///     肉眼只会觉得"还是有点刺眼", 很难定位。
/// ★ 断言只读文件文本, 不引用 WPF 类型(测试工程刻意不引 WPF, 见 BiliDesk.Tests.csproj)。
/// </summary>
public class PlayerLightThemeContractTests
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

    private static string LightXaml() => Read("BiliDesk", "Themes", "Colors.Light.xaml");
    private static string ThemeValues() => Read("BiliDesk", "Helpers", "PlayerLightTheme.cs");
    private static string NativeSource() => Read("BiliDesk", "Helpers", "VideoBackdropInterop.cs");
    private static string FullscreenSource() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.Fullscreen.cs");

    /// <summary>抠出某个笔刷键的色值(允许带 alpha, 返回去掉 # 的 6/8 位十六进制)。</summary>
    private static string ColorOf(string xaml, string key)
    {
        var m = Regex.Match(xaml, "x:Key=\"" + Regex.Escape(key) + "\"\\s+Color=\"#(?<c>[0-9A-Fa-f]{6,8})\"");
        Assert.True(m.Success, $"色板里找不到 {key} 的颜色");
        return m.Groups["c"].Value.ToUpperInvariant();
    }

    /// <summary>
    /// ★★★ 视频边带(letterbox)、聆听态画布、全屏底 = **同一个压暗中性白**。
    /// 这三处分别落在 XAML 与两个 C# 文件, 是这套配色里唯一必须逐字节一致的地方。
    /// </summary>
    [Fact]
    public void 浅色填充底在XAML与两个CSharp落点上是同一个值()
    {
        var hex = ExtractConstant(ThemeValues(), @"BackdropHex\s*=\s*""(?<v>[0-9A-Fa-f]{6})""");

        // ① XAML: 边带键与聆听键都必须是这个压暗中性白
        var light = LightXaml();
        var backdrop = ColorOf(light, "PlayerChromeVideoBackdropBrush");
        var listen = ColorOf(light, "PlayerChromeListenSurfaceBrush");
        Assert.Equal(hex, backdrop.Substring(backdrop.Length - 6));
        Assert.Equal(hex, listen.Substring(listen.Length - 6));

        // ② 原生 GDI 笔刷取的是常量, 不许再写死字面量
        var native = NativeSource();
        Assert.Contains("CreateSolidBrush(PlayerLightTheme.BackdropColorRef)", native);
        Assert.DoesNotContain("0xEBF0F2", native);

        // ③ 全屏底的 WPF 笔刷也取常量
        var full = FullscreenSource();
        Assert.Contains("PlayerLightTheme.Backdrop", full);
        Assert.DoesNotContain("0xF2, 0xF0, 0xEB", full);
    }

    /// <summary>
    /// ★★ COLORREF 是 0x00BBGGRR —— 手抄时最容易把 RGB 写反。
    /// 这里直接从 <c>BackdropHex</c> 推出期望值, 而不是再抄一遍十六进制。
    /// </summary>
    [Fact]
    public void 原生COLORREF按BGR顺序且与XAML同色()
    {
        var source = ThemeValues();
        var hex = ExtractConstant(source, @"BackdropHex\s*=\s*""(?<v>[0-9A-Fa-f]{6})""");

        var r = hex.Substring(0, 2);
        var g = hex.Substring(2, 2);
        var b = hex.Substring(4, 2);
        var expected = ("0x00" + b + g + r).ToUpperInvariant().Replace("0X", "0x");

        var cref = ExtractConstant(source, @"BackdropColorRef\s*=\s*(?<v>0x[0-9A-Fa-f]{8})");
        Assert.Equal(expected, "0x" + cref.Substring(2).ToUpperInvariant());

        // Color.FromRgb 那三个字节也得对得上(#RRGGBB 顺序)
        var rgb = Regex.Match(source, @"Color\.FromRgb\(0x(?<r>[0-9A-Fa-f]{2}),\s*0x(?<g>[0-9A-Fa-f]{2}),\s*0x(?<b>[0-9A-Fa-f]{2})\)");
        Assert.True(rgb.Success, "PlayerLightTheme 里找不到 Color.FromRgb(...) 的写法");
        Assert.Equal(hex, (rgb.Groups["r"].Value + rgb.Groups["g"].Value + rgb.Groups["b"].Value).ToUpperInvariant());
    }

    /// <summary>
    /// ★★★ 回归守卫(2026-12-16): 用户要求「只改播放器填充背景, 其他不要动」。
    /// 浮层那三档(控制栏面板 / 弹层 / 小胶囊)必须仍是原来的**纯白**;
    /// 播放器窗口的页面底(顶栏 / 信息栏 / 根网格)不许跟着填充底变成暖色/纸白。
    ///
    /// ★ 页面底的**键**在 2026-12-16 换过一次, 这是有意的: 它从 AppBackgroundBrush 改成
    ///   PlayerPageBackgroundBrush(实色、不吃材质覆盖)。理由见
    ///   PlayerBackdropMaterialPolicyTests —— 播放器窗口不再申请云母/亚克力, 页面底若还挂
    ///   会被材质染色的 AppBackgroundBrush, 播放器背景页看起来仍然是"特殊材质"。
    ///   两个键在**无材质**时逐像素同色, 所以这条守卫的初衷(不许改配色)仍然成立。
    /// </summary>
    [Fact]
    public void 控制栏弹层与信息栏保持原样()
    {
        var light = LightXaml();
        Assert.Equal("F2FFFFFF", ColorOf(light, "PlayerChromePanelBrush"));
        Assert.Equal("FAFFFFFF", ColorOf(light, "PlayerChromePopupBrush"));
        Assert.Equal("E6FFFFFF", ColorOf(light, "PlayerChromeChipBrush"));

        // 播放器窗口的页面底: 实色、不吃材质覆盖(那个被否掉的老名字仍然不许出现)
        Assert.DoesNotContain("PlayerSurfaceBrush", light);
        var player = Read("BiliDesk", "Views", "Windows", "PlayerWindow.xaml");
        Assert.DoesNotContain("PlayerSurfaceBrush", player);
        Assert.Contains("<Grid x:Name=\"InfoPanel\" Grid.Column=\"1\" Background=\"{DynamicResource PlayerPageBackgroundBrush}\">", player);
        Assert.DoesNotContain("Background=\"{DynamicResource AppBackgroundBrush}\"", player);
    }

    private static string ExtractConstant(string source, string pattern)
    {
        var m = Regex.Match(source, pattern);
        Assert.True(m.Success, $"没在源码里找到 {pattern}");
        return m.Groups["v"].Value.ToUpperInvariant();
    }
}
