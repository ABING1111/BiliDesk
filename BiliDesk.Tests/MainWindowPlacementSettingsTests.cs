using System.Text.Json;
using System.Text.Json.Serialization;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 主界面窗口几何与最大化记忆的设置契约。
///
/// 与 <see cref="ImageViewerWindowSettingsTests"/> 同一套口径:
///   ① 新装/老配置的默认值必须是"没记过最大化"(false), 否则老用户升级后会无故铺满屏幕;
///   ② 已保存的合法几何 + 最大化标记必须能原样读回, 任一字段漏配都是"重启就丢最大化"。
/// 最大化恢复判据本身由 PlayerWindowPlacementTests 的 ShouldRestoreMaximized 用例覆盖。
/// </summary>
public class MainWindowPlacementSettingsTests
{
    [Fact]
    public void 新安装与老配置的最大化默认都是false()
    {
        var settings = new AppSettings();
        Assert.True(settings.RememberMainWindowPlacement);
        Assert.Equal(0, settings.MainWindowWidth);
        Assert.Equal(0, settings.MainWindowHeight);
        Assert.Null(settings.MainWindowLeft);
        Assert.Null(settings.MainWindowTop);
        Assert.False(settings.MainWindowMaximized);

        var store = new SettingsStore();
        Assert.True(store.RememberMainWindowPlacement);
        Assert.False(store.MainWindowMaximized);

        var oldConfig = JsonSerializer.Deserialize<AppSettings>("{}", new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() }
        });
        Assert.NotNull(oldConfig);
        Assert.False(oldConfig!.MainWindowMaximized);
    }

    [Fact]
    public void 已保存的常规几何与最大化标记原样读回()
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var settings = JsonSerializer.Deserialize<AppSettings>(
            "{\"RememberMainWindowPlacement\":true," +
            "\"MainWindowWidth\":1100,\"MainWindowHeight\":760," +
            "\"MainWindowLeft\":120,\"MainWindowTop\":80," +
            "\"MainWindowMaximized\":true}", options);

        Assert.NotNull(settings);
        Assert.True(settings!.RememberMainWindowPlacement);
        Assert.Equal(1100, settings.MainWindowWidth);
        Assert.Equal(760, settings.MainWindowHeight);
        Assert.Equal(120, settings.MainWindowLeft);
        Assert.Equal(80, settings.MainWindowTop);
        Assert.True(settings.MainWindowMaximized);
    }

    [Fact]
    public void 主界面记忆尺寸下限与窗口XAML最小尺寸一致()
    {
        Assert.Equal(840, SettingsStore.MainWindowMinWidth);
        Assert.Equal(660, SettingsStore.MainWindowMinHeight);
    }
}
