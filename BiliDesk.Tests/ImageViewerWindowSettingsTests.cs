using System.Text.Json;
using System.Text.Json.Serialization;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 图片查看器窗口几何记忆的**设置契约**(2026-12-13)。
///
/// ★ 这里只钉两件事, 都是"改坏了肉眼极难发现"的那种:
///   ① 新装/老配置的默认值必须是"没记过"(0 / null / false) —— 否则老用户升级后
///      会突然被套上一个莫名其妙的窗口尺寸, 而首开应该是 XAML 的 1120×760 居中;
///   ② 已保存的合法值(含多屏负坐标)必须原样读回 —— 反序列化/清洗任何一边漏字段,
///      表现都是"设置里存着, 重启就丢", 很难定位。
///
/// ★ 夹取/可见性/最大化恢复这些**纯几何**行为由 PlayerWindowPlacementTests 覆盖,
///   查看器复用的就是同一套函数, 这里不重复测(否则同一段逻辑会有两份期望值)。
/// </summary>
public class ImageViewerWindowSettingsTests
{
    [Fact]
    public void 新安装的查看器几何是没记过()
    {
        var settings = new AppSettings();

        Assert.Equal(0, settings.ImageViewerWindowWidth);
        Assert.Equal(0, settings.ImageViewerWindowHeight);
        Assert.Null(settings.ImageViewerWindowLeft);
        Assert.Null(settings.ImageViewerWindowTop);
        Assert.False(settings.ImageViewerWindowMaximized);

        // SettingsStore 一侧是独立的属性声明, 两处都必须是"没记过"。
        var store = new SettingsStore();
        Assert.Equal(0, store.ImageViewerWindowWidth);
        Assert.Equal(0, store.ImageViewerWindowHeight);
        Assert.Null(store.ImageViewerWindowLeft);
        Assert.Null(store.ImageViewerWindowTop);
        Assert.False(store.ImageViewerWindowMaximized);
    }

    [Fact]
    public void 老配置缺字段时保持没记过()
    {
        // 老版本写下的 settings.json 里根本没有这五个键 —— 反序列化必须落到"没记过",
        // 而不是某个非零默认值(那会让升级后的第一次打开尺寸不对)。
        var settings = JsonSerializer.Deserialize<AppSettings>("{}");

        Assert.NotNull(settings);
        Assert.Equal(0, settings!.ImageViewerWindowWidth);
        Assert.Equal(0, settings.ImageViewerWindowHeight);
        Assert.Null(settings.ImageViewerWindowLeft);
        Assert.Null(settings.ImageViewerWindowTop);
        Assert.False(settings.ImageViewerWindowMaximized);
    }

    [Fact]
    public void 已保存的合法几何原样读回()
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var settings = JsonSerializer.Deserialize<AppSettings>(
            "{\"ImageViewerWindowWidth\":980,\"ImageViewerWindowHeight\":700," +
            "\"ImageViewerWindowLeft\":120,\"ImageViewerWindowTop\":90," +
            "\"ImageViewerWindowMaximized\":true}", options);

        Assert.NotNull(settings);
        Assert.Equal(980, settings!.ImageViewerWindowWidth);
        Assert.Equal(700, settings.ImageViewerWindowHeight);
        Assert.Equal(120, settings.ImageViewerWindowLeft);
        Assert.Equal(90, settings.ImageViewerWindowTop);
        Assert.True(settings.ImageViewerWindowMaximized);
    }

    [Fact]
    public void 副屏负坐标是合法位置()
    {
        // 多屏布局里副屏在主屏左侧/上方时坐标为负 —— 记忆位置必须能原样承载,
        // 不能被"必须是正数"之类的判断误杀(PlayerWindowPlacement 也是同一套约定)。
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var settings = JsonSerializer.Deserialize<AppSettings>(
            "{\"ImageViewerWindowLeft\":-1500,\"ImageViewerWindowTop\":-200}", options);

        Assert.NotNull(settings);
        Assert.Equal(-1500, settings!.ImageViewerWindowLeft);
        Assert.Equal(-200, settings.ImageViewerWindowTop);
    }

    [Fact]
    public void 记忆尺寸的下限与窗口最小尺寸一致()
    {
        // 两个常量必须与 ImagePreviewWindow.xaml 的 MinWidth/MinHeight 对齐:
        // 记进配置的尺寸若小于窗口能开到的尺寸, 恢复时会被 WPF 顶回去,
        // 表现是"记住的大小不准"。
        Assert.Equal(480, SettingsStore.ImageViewerWindowMinWidth);
        Assert.Equal(340, SettingsStore.ImageViewerWindowMinHeight);
    }
}
