using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器背景/组件配色契约：不做浅色背景模式，只保留播放器组件浅色。
///
/// 规则：
///   · 播放器不使用白色（视频边带、聆听画布、全屏底、加载/失败遮罩底）；
///   · 播放器主题选「浅色」时只改组件（控制栏面板/弹层/按钮/文字），背景始终深色。
///
/// 这些值写错了不会报错，只能把源码当文本对：
///   · 两套色板里 `PlayerChromeVideoBackdropBrush` / `PlayerChromeListenSurfaceBrush` 必须同值且深色；
///   · 原生 GDI 边带笔刷固定 #010101（云母/亚克力下纯黑会被 DWM 当透明）；
///   · 全屏底固定 Brushes.Black（不允许再出现 FullscreenLightBrush / PlayerLightTheme）；
///   · 固定深底的遮罩/聆听面板内要固定浅色文字，避免浅色组件配色下的深字压深底；
///   · 浅色组件（控制栏/弹层/小胶囊）保持原来的白面板，不受影响。
/// </summary>
public class PlayerBackdropContractTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln，无法定位仓库根");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(RepoRoot, Path.Combine(parts)));

    private static string LightXaml() => Read("BiliDesk", "Themes", "Colors.Light.xaml");
    private static string DarkXaml() => Read("BiliDesk", "Themes", "Colors.Dark.xaml");
    private static string ThemeServiceSource() => Read("BiliDesk", "Helpers", "ThemeService.cs");
    private static string NativeSource() => Read("BiliDesk", "Helpers", "VideoBackdropInterop.cs");
    private static string FullscreenSource() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.Fullscreen.cs");
    private static string PlayerXaml() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.xaml");

    private static string ColorOf(string xaml, string key)
    {
        var m = Regex.Match(xaml, "x:Key=\"" + Regex.Escape(key) + "\"\\s+Color=\"#(?<c>[0-9A-Fa-f]{6,8})\"");
        Assert.True(m.Success, $"色板里找不到 {key} 的颜色");
        return m.Groups["c"].Value.ToUpperInvariant();
    }

    [Fact]
    public void 两套色板的背景键都是深色且同值()
    {
        foreach (var (name, xaml) in new[] { ("Light", LightXaml()), ("Dark", DarkXaml()) })
        {
            Assert.True(ColorOf(xaml, "PlayerChromeVideoBackdropBrush") == "010101",
                $"{name}: PlayerChromeVideoBackdropBrush 必须是固定近黑 #010101（不再有浅色背景模式）");
            Assert.Equal("141418", ColorOf(xaml, "PlayerChromeListenSurfaceBrush"));
        }
    }

    [Fact]
    public void 原生边带固定近黑且不再有浅色切换()
    {
        var native = NativeSource();
        Assert.Contains("CreateSolidBrush(0x010101)", native);
        Assert.DoesNotContain("SetLetterboxLight", native);
        Assert.DoesNotContain("LightLetterboxBrush", native);
        Assert.DoesNotContain("PlayerLightTheme", native);
        Assert.DoesNotContain("E5E5E5", native);
    }

    [Fact]
    public void 全屏底固定纯黑且不再跟播放器浅色变白()
    {
        var full = FullscreenSource();
        Assert.Contains("FullscreenBackdropBrush => Brushes.Black", full);
        Assert.DoesNotContain("FullscreenLightBrush", full);
        Assert.DoesNotContain("PlayerLightTheme", full);
    }

    [Fact]
    public void 主题覆盖字典不再把背景键当组件键()
    {
        var theme = ThemeServiceSource();
        var start = theme.IndexOf("PlayerChromeKeys", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = theme.IndexOf("};", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var keys = theme.Substring(start, end - start);
        Assert.DoesNotContain("PlayerChromeVideoBackdropBrush", keys);
        Assert.DoesNotContain("PlayerChromeListenSurfaceBrush", keys);
    }

    [Fact]
    public void 浅色组件面板仍然是浅色白底()
    {
        var light = LightXaml();
        Assert.Equal("F2FFFFFF", ColorOf(light, "PlayerChromePanelBrush"));
        Assert.Equal("FAFFFFFF", ColorOf(light, "PlayerChromePopupBrush"));
        Assert.Equal("E6FFFFFF", ColorOf(light, "PlayerChromeChipBrush"));
        Assert.Equal("E61A1A1A", ColorOf(light, "PlayerChromeTextPrimaryBrush"));

        // 播放器顶栏与右侧信息栏都挂 AppBackgroundBrush, 跟随窗口背景材质
        Assert.DoesNotContain("PlayerSurfaceBrush", light);
        var player = PlayerXaml();
        Assert.DoesNotContain("PlayerSurfaceBrush", player);
        Assert.Contains("<Border x:Name=\"TopBar\" Grid.Row=\"0\" Background=\"{DynamicResource AppBackgroundBrush}\"", player);
        Assert.Contains("<Grid x:Name=\"InfoPanel\" Grid.Column=\"1\" Background=\"{DynamicResource AppBackgroundBrush}\">", player);
    }

    [Fact]
    public void 固定深底的遮罩与聆听面板内文字固定浅色()
    {
        var player = PlayerXaml();
        // 加载遮罩：文字浅灰 + 转圈轨道浅色（固定深底）
        Assert.Contains("<SolidColorBrush x:Key=\"PlayerChromeTextTertiaryBrush\" Color=\"#99FFFFFF\" />", player);
        Assert.Contains("<SolidColorBrush x:Key=\"ControlFillPressedBrush\" Color=\"#33FFFFFF\" />", player);
        // 聆听面板：局部深色组件色覆盖（主文字白色）
        Assert.Contains("<SolidColorBrush x:Key=\"PlayerChromeTextPrimaryBrush\" Color=\"#F2FFFFFF\" />", player);
        Assert.Contains("Background=\"{DynamicResource PlayerChromeListenSurfaceBrush}\"", player);
    }
}
