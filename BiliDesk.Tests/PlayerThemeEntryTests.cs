using System;
using System.IO;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「播放器主题」这个设置项的登录点(2026-12-16 用户要求):
///   ① 设置里那一项从「控制栏配色」改名「播放器主题」, 并从「播放 → 播放页」搬到「通用 → 外观」;
///   ② 播放器顶栏右上角加一颗太阳/月亮, 点了随时切 —— 与设置页读写**同一个配置**。
///
/// ★ 这三条都是"改错了不报错"的: 行搬错页面照样编译通过; 按钮忘了接事件只是点不动;
///   按钮若写成 FollowApp, 应用主题一变就把用户的选择冲掉(看起来像"点了没记住")。
/// ★ 断言只读源码文本(测试工程不引 WPF, 见 BiliDesk.Tests.csproj)。
/// </summary>
public class PlayerThemeEntryTests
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

    private static string SettingsTabs() => Read("BiliDesk", "Views", "Pages", "Settings", "SettingsTabs.xaml");
    private static string PlayerXaml() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.xaml");
    private static string ThemePartial() => Read("BiliDesk", "Views", "Windows", "PlayerWindow.PlayerTheme.cs");

    /// <summary>
    /// ★★ 设置项: 标题「播放器主题」, 而且必须在**通用**模板里(不是播放模板)。
    /// 判据用模板的先后位置: SettingsTabs.xaml 里 GeneralTabTemplate 在 PlaybackTabTemplate 之前,
    /// 所以"标题出现在 PlaybackTabTemplate 之前" = 它在通用页。
    /// ★ 旧名字「控制栏配色」不许残留: 它只影响底部一条的暗示, 正是用户要改掉的那个误解。
    /// </summary>
    [Fact]
    public void 设置项改名为播放器主题且落在通用页外观()
    {
        var xaml = SettingsTabs();
        var generalAt = xaml.IndexOf("GeneralTabTemplate", StringComparison.Ordinal);
        var playbackAt = xaml.IndexOf("PlaybackTabTemplate", StringComparison.Ordinal);
        Assert.True(generalAt > 0 && playbackAt > generalAt, "SettingsTabs.xaml 的模板顺序变了, 这条判据要重写");

        var titleAt = xaml.IndexOf("Text=\"播放器主题\"", StringComparison.Ordinal);
        Assert.True(titleAt > generalAt, "设置里找不到标题为「播放器主题」的行");
        Assert.True(titleAt < playbackAt, "「播放器主题」必须在「通用」模板里(现在跑到播放页去了)");
        // 旧标题不许再作为行标题出现(注释里记"原名叫控制栏配色"是允许的, 那是迁移说明)
        Assert.DoesNotContain("Text=\"控制栏配色\"", xaml);
        // 必须落在「外观」这个区块标题之后(通用页那张卡里), 与「应用主题」同处一块 —— 两者是一对。
        var appearanceAt = xaml.IndexOf("Content=\"外观\"", StringComparison.Ordinal);
        Assert.True(appearanceAt > generalAt && appearanceAt < titleAt,
            "「播放器主题」应当排在「通用 → 外观」区块标题之后");
    }

    /// <summary>
    /// ★★★ 顶栏按钮: 存在、接了事件、字形是太阳/月亮两态。
    /// ★ 字形码位写死在 XAML + 常量两处, 这里按位置钉一遍: 太阳必须是 U+E706, 月亮 U+E708。
    ///   (实测渲染: E70B 是"一页折角的纸", 不是月亮 —— 当初差点选错。)
    /// </summary>
    [Fact]
    public void 顶栏右上角有播放器主题切换按钮()
    {
        var xaml = PlayerXaml();
        Assert.Contains("x:Name=\"BtnPlayerTheme\"", xaml);
        Assert.Contains("Click=\"OnPlayerThemeToggleClick\"", xaml);
        Assert.Contains("x:Name=\"PlayerThemeGlyph\"", xaml);
        Assert.Contains("Text=\"&#xE706;\"", xaml);
        // 位置: 用户指定「铺满窗口」紧右边 —— 即在 BtnFillWindow 之后、上一集/下一集两颗箭头之前;
        // 当然也仍在窗口控制按钮(最小化/最大化/关闭)之前。
        var fillAt = xaml.IndexOf("BtnFillWindow", StringComparison.Ordinal);
        var themeBtnAt = xaml.IndexOf("BtnPlayerTheme", StringComparison.Ordinal);
        var prevAt = xaml.IndexOf("BtnPrevVideo", StringComparison.Ordinal);
        var windowButtonsAt = xaml.IndexOf("<controls:WindowButtons", StringComparison.Ordinal);
        Assert.True(fillAt > 0 && themeBtnAt > fillAt, "播放器主题按钮应紧跟在「铺满窗口」右边");
        Assert.True(prevAt > themeBtnAt, "播放器主题按钮应排在「上一个视频」之前");
        Assert.True(windowButtonsAt > themeBtnAt, "播放器主题按钮应排在窗口控制按钮之前");

        var code = ThemePartial();
        Assert.Contains("PlayerThemeLightGlyph = \"\\uE706\"", code);
        Assert.Contains("PlayerThemeDarkGlyph = \"\\uE708\"", code);
        Assert.Contains("private void OnPlayerThemeToggleClick", code);
        Assert.Contains("private void UpdatePlayerThemeButton", code);
    }

    /// <summary>
    /// ★★★ 按钮与设置页必须读写**同一个配置**, 且按钮写的是**显式** Light/Dark。
    /// 写成 FollowApp 的话: 用户点"深色"之后, 应用主题一变播放器主题又被改回去 ——
    /// 表现就是"这颗按钮点了没记住", 而且只在换主题时才露馅, 极难复现。
    /// </summary>
    [Fact]
    public void 顶栏按钮写显式深浅且与设置页同一个配置()
    {
        var code = ThemePartial();
        Assert.Contains("ThemeService.Instance.SetPlayerChrome(", code);
        Assert.Contains("PlayerChromeTheme.Dark", code);
        Assert.Contains("PlayerChromeTheme.Light", code);
        Assert.DoesNotContain("PlayerChromeTheme.FollowApp", code);
        // 判据用解析后的"当前生效"值, 否则「跟随应用主题」时切不动
        Assert.Contains("IsPlayerChromeLight", code);
    }
}
