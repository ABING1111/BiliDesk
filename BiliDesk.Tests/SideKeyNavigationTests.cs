using System.Text.Json;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 鼠标侧键: 侧键返回/前进可在设置里关闭或换成其它按键;
/// 「页面翻页」可单独关闭, 关闭后返回键仍可返回上一级, 但不会跳回上一个页面。
///
/// 这一层是纯逻辑: token 解析 / 缺省回落 / 两个方向撞到同一个键时的消解 / 总开关 / 页面翻页开关。
/// 与 WPF MouseButton 的换算发生在 MainWindow, 这里不碰。
/// </summary>
public class SideKeyNavigationPolicyTests
{
    [Fact]
    public void 缺省配置是后侧键返回_前侧键前进()
    {
        var binding = SideKeyNavigationPolicy.Resolve(true, null, null);

        Assert.True(binding.Enabled);
        Assert.True(binding.PageHistoryEnabled);
        Assert.Equal(SideKeyButton.XButton1, binding.Back);
        Assert.Equal(SideKeyButton.XButton2, binding.Forward);
        Assert.True(binding.IsBack(SideKeyButton.XButton1));
        Assert.True(binding.IsForward(SideKeyButton.XButton2));
        Assert.False(binding.IsBack(SideKeyButton.XButton2));
    }

    [Fact]
    public void 总开关关闭后任何侧键都不再翻页()
    {
        var binding = SideKeyNavigationPolicy.Resolve(false, "XButton1", "XButton2");

        Assert.False(binding.Enabled);
        Assert.False(binding.IsBack(SideKeyButton.XButton1));
        Assert.False(binding.IsForward(SideKeyButton.XButton2));
    }

    [Fact]
    public void 关闭页面翻页后返回键仍可用但前进键停用()
    {
        var binding = SideKeyNavigationPolicy.Resolve(
            true, "XButton1", "XButton2", pageHistoryEnabled: false);

        Assert.True(binding.Enabled);
        Assert.False(binding.PageHistoryEnabled);
        Assert.True(binding.IsBack(SideKeyButton.XButton1));      // 返回上一级 / 关内层仍生效
        Assert.False(binding.IsForward(SideKeyButton.XButton2));  // 不再前进
    }

    [Fact]
    public void 页面翻页关闭时总开关关闭仍然全部停用()
    {
        var binding = SideKeyNavigationPolicy.Resolve(
            false, "XButton1", "XButton2", pageHistoryEnabled: false);

        Assert.False(binding.IsBack(SideKeyButton.XButton1));
        Assert.False(binding.IsForward(SideKeyButton.XButton2));
    }

    [Fact]
    public void 可以改成其它鼠标键()
    {
        var binding = SideKeyNavigationPolicy.Resolve(true, "Middle", "XButton1");

        Assert.True(binding.IsBack(SideKeyButton.Middle));
        Assert.True(binding.IsForward(SideKeyButton.XButton1));
        Assert.False(binding.IsBack(SideKeyButton.XButton1));
    }

    [Fact]
    public void 单个方向可以设为不使用而不影响另一个()
    {
        var binding = SideKeyNavigationPolicy.Resolve(true, "None", "XButton2");

        Assert.Equal(SideKeyButton.None, binding.Back);
        Assert.False(binding.IsBack(SideKeyButton.XButton1));
        Assert.True(binding.IsForward(SideKeyButton.XButton2));
    }

    [Fact]
    public void 两个方向撞到同一个键时前进让位()
    {
        var binding = SideKeyNavigationPolicy.Resolve(true, "XButton1", "XButton1");

        Assert.True(binding.IsBack(SideKeyButton.XButton1));
        Assert.Equal(SideKeyButton.None, binding.Forward);
        Assert.False(binding.IsForward(SideKeyButton.XButton1));
    }

    [Theory]
    [InlineData("notabutton", SideKeyButton.XButton1, SideKeyButton.XButton1)]
    [InlineData("", SideKeyButton.XButton1, SideKeyButton.XButton1)]
    [InlineData(null, SideKeyButton.XButton1, SideKeyButton.XButton1)]
    [InlineData("xbutton2", SideKeyButton.XButton1, SideKeyButton.XButton2)] // 大小写不敏感
    public void 非法或缺失的返回键回落默认(string? raw, SideKeyButton fallback, SideKeyButton expected)
        => Assert.Equal(expected, SideKeyNavigationPolicy.ParseToken(raw, fallback));

    [Theory]
    [InlineData("XButton1")]
    [InlineData("XButton2")]
    [InlineData("Middle")]
    [InlineData("None")]
    public void token往返稳定(string token)
    {
        var parsed = SideKeyNavigationPolicy.ParseToken(token, SideKeyButton.None);
        Assert.Equal(token, SideKeyNavigationPolicy.ToToken(parsed));
    }

    [Fact]
    public void 下拉选项包含全部鼠标键且最后是不使用()
    {
        var choices = SideKeyNavigationPolicy.CreateChoices();

        Assert.Contains(choices, c => c.Token == "XButton1");
        Assert.Contains(choices, c => c.Token == "XButton2");
        Assert.Contains(choices, c => c.Token == "Middle");
        Assert.Equal("XButton1", choices[0].Token);            // 默认返回键排第一
        Assert.Equal("None", choices[choices.Count - 1].Token); // 不使用放最后
        Assert.Equal("不使用", choices[choices.Count - 1].Label);
    }
}

/// <summary>
/// 侧键设置的**存储契约**: 新装/老配置默认值与已存值读回。
/// 与 ImageViewerWindowSettingsTests 同一套思路 —— 老用户升级不能忽然丢了侧键翻页。
/// </summary>
public class SideKeyNavigationSettingsTests
{
    [Fact]
    public void 新安装默认开启_后侧键返回_前侧键前进()
    {
        var settings = new AppSettings();
        Assert.True(settings.SideKeyNavigationEnabled);
        Assert.True(settings.SideKeyPageHistoryEnabled);
        Assert.Equal("XButton1", settings.SideKeyBackButton);
        Assert.Equal("XButton2", settings.SideKeyForwardButton);

        var store = new SettingsStore();
        Assert.True(store.SideKeyNavigationEnabled);
        Assert.True(store.SideKeyPageHistoryEnabled);
        Assert.Equal("XButton1", store.SideKeyBackButton);
        Assert.Equal("XButton2", store.SideKeyForwardButton);
    }

    [Fact]
    public void 老配置缺字段时保持默认()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{}");

        Assert.NotNull(settings);
        Assert.True(settings!.SideKeyNavigationEnabled);
        Assert.True(settings.SideKeyPageHistoryEnabled);
        Assert.Equal("XButton1", settings.SideKeyBackButton);
        Assert.Equal("XButton2", settings.SideKeyForwardButton);
    }

    [Fact]
    public void 已保存的自定义键原样读回()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(
            @"{""SideKeyNavigationEnabled"":false,""SideKeyPageHistoryEnabled"":false,""SideKeyBackButton"":""Middle"",""SideKeyForwardButton"":""None""}");

        Assert.NotNull(settings);
        Assert.False(settings!.SideKeyNavigationEnabled);
        Assert.False(settings.SideKeyPageHistoryEnabled);
        Assert.Equal("Middle", settings.SideKeyBackButton);
        Assert.Equal("None", settings.SideKeyForwardButton);
    }
}
