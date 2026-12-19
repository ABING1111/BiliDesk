using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 图片查看器「浅色模式」(2026-12-19) 的契约。
///
/// 用户决定: 独立主题(跟随应用主题 / 深色 / 浅色, 默认跟随应用主题) + 顶栏太阳/月亮按钮 +
/// 设置页「通用 → 外观」一行; 浅色是**整体浅色**(画布/顶栏/工具条胶囊/状态提示/文字图标一起变)。
///
/// ★ 断言只读源码文本(测试工程不引 WPF, 见 BiliDesk.Tests.csproj)。钉住的都是"改错了不报错"的点:
///   · 色板少一个键 / 两套键名不一致 → 另一套主题下静默露底;
///   · 查看器 XAML 残留深色字面量 → 浅色下浅底浅字看不清;
///   · 顶栏按钮写成 FollowApp / 退订漏掉 / 设置页或搜索索引漏登记。
/// </summary>
public class ImageViewerThemeTests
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
    private static string DarkXaml() => Read("BiliDesk", "Themes", "Colors.Dark.xaml");
    private static string ThemeServiceSource() => Read("BiliDesk", "Helpers", "ThemeService.cs");
    private static string ViewerXaml() => Read("BiliDesk", "Views", "Windows", "ImagePreviewWindow.xaml");
    private static string ViewerCode() => Read("BiliDesk", "Views", "Windows", "ImagePreviewWindow.xaml.cs");
    private static string SettingsTabs() => Read("BiliDesk", "Views", "Pages", "Settings", "SettingsTabs.xaml");
    private static string SettingsVm() => Read("BiliDesk", "ViewModels", "SettingsViewModel.cs");

    private static string ColorOf(string xaml, string key)
    {
        var m = Regex.Match(xaml, "x:Key=\"" + Regex.Escape(key) + "\"\\s+Color=\"#(?<c>[0-9A-Fa-f]{6,8})\"");
        Assert.True(m.Success, $"色板里找不到 {key} 的颜色");
        return m.Groups["c"].Value.ToUpperInvariant();
    }

    private static string[] KeysOf(string source, string field)
    {
        var m = Regex.Match(source, Regex.Escape(field) + @"\s*=\s*\{(?<body>[^}]*)\}", RegexOptions.Singleline);
        Assert.True(m.Success, $"源码里找不到 {field} 的数组字面量");
        return Regex.Matches(m.Groups["body"].Value, "\"(?<k>[A-Za-z0-9]+)\"")
            .Select(x => x.Groups["k"].Value).ToArray();
    }

    private static readonly string[] ExpectedKeys =
    {
        "ImageViewerCanvasBrush", "ImageViewerTextPrimaryBrush", "ImageViewerTextSecondaryBrush",
        "ImageViewerTextMutedBrush", "ImageViewerIconBrush",
        "ImageViewerButtonHoverBrush", "ImageViewerButtonPressedBrush",
        "ImageViewerGroupBrush", "ImageViewerGroupBorderBrush",
        "ImageViewerStatusBrush", "ImageViewerStatusTextBrush",
    };

    [Fact]
    public void 新配置与老配置默认跟随应用主题()
    {
        Assert.Equal(ImageViewerTheme.FollowApp, new AppSettings().ImageViewerTheme);
        Assert.Equal(ImageViewerTheme.FollowApp, new SettingsStore().ImageViewerTheme);

        var old = JsonSerializer.Deserialize<AppSettings>("{}");
        Assert.NotNull(old);
        Assert.Equal(ImageViewerTheme.FollowApp, old!.ImageViewerTheme);
    }

    [Fact]
    public void 显式深浅色可原样读回且非法枚举回落跟随应用()
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        Assert.Equal(ImageViewerTheme.Light,
            JsonSerializer.Deserialize<AppSettings>("{\"ImageViewerTheme\":\"Light\"}", options)!.ImageViewerTheme);
        Assert.Equal(ImageViewerTheme.Dark,
            JsonSerializer.Deserialize<AppSettings>("{\"ImageViewerTheme\":\"Dark\"}", options)!.ImageViewerTheme);

        // 手改配置成不存在的数字 → ApplySanitized 必须回落 FollowApp 而不是未定义成员
        var store = new SettingsStore();
        var sanitize = typeof(SettingsStore).GetMethod("ApplySanitized",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(sanitize);
        sanitize!.Invoke(store, new object[] { new AppSettings { ImageViewerTheme = (ImageViewerTheme)99 } });
        Assert.Equal(ImageViewerTheme.FollowApp, store.ImageViewerTheme);
    }

    [Fact]
    public void 持久化字段已进快照()
    {
        // 读写成对: ApplySanitized 读了、Snapshot 漏写 = 存得下、重启就丢
        var store = new SettingsStore { ImageViewerTheme = ImageViewerTheme.Light };
        var snapshot = typeof(SettingsStore).GetMethod("Snapshot",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(snapshot);
        var s = Assert.IsType<AppSettings>(snapshot!.Invoke(store, null));
        Assert.Equal(ImageViewerTheme.Light, s.ImageViewerTheme);
    }

    [Fact]
    public void 两套色板都有全部查看器键且深色档等于原来的硬编码色()
    {
        var light = LightXaml();
        var dark = DarkXaml();
        var theme = ThemeServiceSource();

        // ImageViewerKeys 与预期清单一致
        Assert.Equal(ExpectedKeys.OrderBy(k => k, StringComparer.Ordinal),
            KeysOf(theme, "ImageViewerKeys").OrderBy(k => k, StringComparer.Ordinal));

        foreach (var key in ExpectedKeys)
        {
            Assert.True(Regex.IsMatch(light, "x:Key=\"" + key + "\"\\s+Color=\"#"), $"Colors.Light.xaml 缺 {key}");
            Assert.True(Regex.IsMatch(dark, "x:Key=\"" + key + "\"\\s+Color=\"#"), $"Colors.Dark.xaml 缺 {key}");
        }

        // 深色档 = 新增浅色模式之前的硬编码色(改了就说明深色观感回归了)
        Assert.Equal("0B0B0B", ColorOf(dark, "ImageViewerCanvasBrush"));
        Assert.Equal("F0F0F0", ColorOf(dark, "ImageViewerTextPrimaryBrush"));
        Assert.Equal("E0E0E0", ColorOf(dark, "ImageViewerTextSecondaryBrush"));
        Assert.Equal("D0D0D0", ColorOf(dark, "ImageViewerTextMutedBrush"));
        Assert.Equal("F2F2F2", ColorOf(dark, "ImageViewerIconBrush"));
        Assert.Equal("33FFFFFF", ColorOf(dark, "ImageViewerButtonHoverBrush"));
        Assert.Equal("4DFFFFFF", ColorOf(dark, "ImageViewerButtonPressedBrush"));
        Assert.Equal("CC1B1B1B", ColorOf(dark, "ImageViewerGroupBrush"));
        Assert.Equal("B31A1A1A", ColorOf(dark, "ImageViewerStatusBrush"));
        Assert.Equal("E6E6E6", ColorOf(dark, "ImageViewerStatusTextBrush"));

        // 浅色档: 画布是浅灰, 文字/图标是深色(不再是白字)
        Assert.Equal("F3F3F3", ColorOf(light, "ImageViewerCanvasBrush"));
        Assert.Equal("E61A1A1A", ColorOf(light, "ImageViewerTextPrimaryBrush"));
        Assert.Equal("E61A1A1A", ColorOf(light, "ImageViewerIconBrush"));
        Assert.Equal("E61A1A1A", ColorOf(light, "ImageViewerStatusTextBrush"));
    }

    [Fact]
    public void 查看器键不混入播放器与材质覆盖表()
    {
        var theme = ThemeServiceSource();
        var playerKeys = KeysOf(theme, "PlayerChromeKeys");
        var surfaceKeys = KeysOf(theme, "SurfaceKeys");
        foreach (var key in ExpectedKeys)
        {
            Assert.DoesNotContain(key, playerKeys);
            Assert.DoesNotContain(key, surfaceKeys);
        }
        // 覆盖字典必须在 Apply 里铺开并通知
        Assert.Contains("ApplyImageViewerTheme(animate);", theme);
        Assert.Contains("ImageViewerThemeChanged?.Invoke();", theme);
        Assert.Contains("IsImageViewerLight", theme);
        Assert.Contains("public void SetImageViewerTheme(ImageViewerTheme mode)", theme);
    }

    [Fact]
    public void 查看器Xaml不再残留深色字面量且全部走动态资源()
    {
        var xaml = ViewerXaml();
        foreach (var literal in new[]
                 {
                     "#0B0B0B", "#F2F2F2", "#CC1B1B1B", "#B31A1A1A",
                     "#F0F0F0", "#E0E0E0", "#D0D0D0", "#E6E6E6", "#33FFFFFF", "#4DFFFFFF"
                 })
        {
            // 只允许出现在注释里(历史说明); 去掉 XML 注释后再查
            var stripped = Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);
            Assert.DoesNotContain(literal, stripped, StringComparison.OrdinalIgnoreCase);
        }

        var noComments = Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);
        foreach (var key in ExpectedKeys)
            Assert.Contains($"DynamicResource {key}", noComments);

        // 顶栏渐变两份仍在窗口资源里, 由代码选用
        Assert.Contains("x:Key=\"ViewerTopBarDarkBrush\"", xaml);
        Assert.Contains("x:Key=\"ViewerTopBarLightBrush\"", xaml);
        Assert.Contains("x:Name=\"TopBarScrim\"", xaml);

        // 既有约束保留: 底部通栏 Border 仍然没有 Background(那条黑带已删, 别加回来)
        Assert.Contains("<Border VerticalAlignment=\"Bottom\" Padding=\"10,8,10,10\">", xaml);
    }

    [Fact]
    public void 太阳月亮按钮在底部工具条且写显式深浅色()
    {
        var xaml = ViewerXaml();
        Assert.Contains("x:Name=\"BtnViewerTheme\"", xaml);
        Assert.Contains("Click=\"OnViewerThemeToggleClick\"", xaml);
        Assert.Contains("x:Name=\"ViewerThemeGlyph\"", xaml);

        // 位置(2026-12-19 用户要求): 从顶栏挪到底部工具条最后一组, 不再在顶栏里
        var noComments = Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);
        var topBarAt = noComments.IndexOf("VerticalAlignment=\"Top\" Height=\"44\"", StringComparison.Ordinal);
        var bottomAt = noComments.IndexOf("<Border VerticalAlignment=\"Bottom\" Padding=\"10,8,10,10\">", StringComparison.Ordinal);
        var themeBtnAt = noComments.IndexOf("x:Name=\"BtnViewerTheme\"", StringComparison.Ordinal);
        var navAt = noComments.IndexOf("x:Name=\"NavGroup\"", StringComparison.Ordinal);
        Assert.True(topBarAt > 0 && bottomAt > topBarAt && themeBtnAt > bottomAt,
            "主题切换按钮应在底部工具条里, 不能回到顶栏");
        Assert.True(navAt > 0 && themeBtnAt > navAt, "主题切换按钮应是底部工具条的最后一组");
        // 按钮在底部工具条里, 不需要也不应再写 WindowChrome 命中测试
        var btnTag = noComments.Substring(themeBtnAt, noComments.IndexOf('>', themeBtnAt) - themeBtnAt + 1);
        Assert.DoesNotContain("IsHitTestVisibleInChrome", btnTag);

        var code = ViewerCode();
        Assert.Contains("ViewerThemeLightGlyph = \"\\uE706\"", code);
        Assert.Contains("ViewerThemeDarkGlyph = \"\\uE708\"", code);
        Assert.Contains("private void OnViewerThemeToggleClick", code);
        Assert.Contains("private void UpdateViewerThemeButton", code);
        Assert.Contains("ThemeService.Instance.SetImageViewerTheme(", code);
        Assert.Contains("ImageViewerTheme.Dark", code);
        Assert.Contains("ImageViewerTheme.Light", code);
        // 按钮只写显式 Light/Dark, 不写 FollowApp; 判据用解析后的生效值
        Assert.Contains("IsImageViewerLight", code);
        var toggle = code.Substring(code.IndexOf("private void OnViewerThemeToggleClick", StringComparison.Ordinal));
        toggle = toggle.Substring(0, toggle.IndexOf("private void UpdateViewerThemeButton", StringComparison.Ordinal));
        // 去掉注释行再查(注释里会写"不写 FollowApp"这样的说明)
        var toggleCode = string.Join("\n", toggle.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("FollowApp", toggleCode);

        // 订阅与退订成对: 漏退订 = 反复开关查看器后事件悬挂
        Assert.Contains("ImageViewerThemeChanged += OnViewerThemeChanged", code);
        Assert.Contains("ImageViewerThemeChanged -= OnViewerThemeChanged", code);
    }

    [Fact]
    public void 设置页通用外观有图片查看器主题行且搜索索引已登记()
    {
        var xaml = SettingsTabs();
        var generalAt = xaml.IndexOf("GeneralTabTemplate", StringComparison.Ordinal);
        var playbackAt = xaml.IndexOf("PlaybackTabTemplate", StringComparison.Ordinal);
        var playerAt = xaml.IndexOf("Text=\"播放器主题\"", StringComparison.Ordinal);
        var viewerAt = xaml.IndexOf("Text=\"图片查看器主题\"", StringComparison.Ordinal);
        Assert.True(generalAt > 0 && playbackAt > generalAt);
        Assert.True(playerAt > generalAt && viewerAt > playerAt && viewerAt < playbackAt,
            "「图片查看器主题」应在通用页外观、紧跟在「播放器主题」之后");
        Assert.Contains("ItemsSource=\"{Binding ImageViewerThemeOptions}\"", xaml);
        Assert.Contains("SelectedItem=\"{Binding ImageViewerThemeSelected, Mode=TwoWay}\"", xaml);

        var vm = SettingsVm();
        Assert.Contains("ImageViewerThemeOptions", vm);
        Assert.Contains("SetImageViewerTheme((ImageViewerTheme)idx)", vm);

        var catalog = Read("BiliDesk", "Models", "SettingsSearchCatalog.cs");
        Assert.Contains("\"图片查看器主题\"", catalog);
    }
}
