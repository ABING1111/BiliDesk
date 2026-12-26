using System.Text.Json;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 单窗口模式: 默认开(内嵌到主窗口, 显式关闭则用独立播放器窗口) + 宿主/FAB 显隐纯规则。
/// </summary>
public class SingleWindowModeTests
{
    [Fact]
    public void 老配置缺字段时单窗口模式默认开启()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{}")!;
        Assert.True(settings.SingleWindowMode);
    }

    [Fact]
    public void 显式关闭的单窗口模式反序列化后保持关闭()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{\"SingleWindowMode\":false}")!;
        Assert.False(settings.SingleWindowMode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 单窗口模式可以持久化往返(bool value)
    {
        var json = JsonSerializer.Serialize(new AppSettings { SingleWindowMode = value });
        var back = JsonSerializer.Deserialize<AppSettings>(json)!;
        Assert.Equal(value, back.SingleWindowMode);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void 设置开着且主窗口就绪才内嵌(bool setting, bool ready, bool expected)
        => Assert.Equal(expected, SingleWindowModePolicy.ShouldUseEmbeddedSurface(setting, ready));

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public void 播放页入口在前台隐藏后台和小窗显示(bool hasPlayer, bool embedded, bool foreground, bool expected)
        => Assert.Equal(expected, SingleWindowModePolicy.ShouldShowPlayerFab(hasPlayer, embedded, foreground));
}
