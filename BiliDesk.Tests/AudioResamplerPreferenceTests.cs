using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 音频重采样档位的纯逻辑契约(2026-11-22)。
///
/// 设置页用**字符串**做下拉框绑定(与音质档位同一套写法), 靠 LabelOf 反查枚举。
/// 所以"显示名必须互不相同"是硬约束 —— 撞了就会一点下拉框就落到别的档位。
/// </summary>
public class AudioResamplerPreferenceTests
{
    [Fact]
    public void 显示名互不相同且可反查()
    {
        var labels = AudioResamplerPreference.All
            .Select(AudioResamplerPreference.LabelOf)
            .ToArray();

        Assert.Equal(labels.Length, labels.Distinct().Count());

        foreach (var mode in AudioResamplerPreference.All)
        {
            var label = AudioResamplerPreference.LabelOf(mode);
            var back = AudioResamplerPreference.All.FirstOrDefault(
                m => AudioResamplerPreference.LabelOf(m) == label);
            Assert.Equal(mode, back);
        }
    }

    [Fact]
    public void 非法值落回兼容模式()
    {
        Assert.Equal(AudioResamplerMode.Compat, AudioResamplerPreference.Normalize((AudioResamplerMode)99));
        Assert.Equal(AudioResamplerMode.Speex, AudioResamplerPreference.Normalize(AudioResamplerMode.Speex));
        Assert.Equal(AudioResamplerMode.Compat, AudioResamplerPreference.Normalize(AudioResamplerMode.Compat));
        // 2026-12-15 (issue #171): 旧版默认 Auto(按端点强制 speex)已停用 —— 读盘必须归一成兼容模式,
        // 否则老配置会继续把用户固定在 speex 上, 音频稳定性问题永远修不掉。
        Assert.Equal(AudioResamplerMode.Compat, AudioResamplerPreference.Normalize(AudioResamplerMode.Auto));
    }

    [Fact]
    public void 旧版Auto不再出现在下拉选项里()
    {
        Assert.DoesNotContain(AudioResamplerMode.Auto, AudioResamplerPreference.All);
        Assert.Contains(AudioResamplerMode.Compat, AudioResamplerPreference.All);
        Assert.Contains(AudioResamplerMode.Speex, AudioResamplerPreference.All);
    }

    [Fact]
    public void 新安装默认是兼容模式且排在最前()
    {
        Assert.Equal(AudioResamplerMode.Compat, AudioResamplerPreference.All[0]);
        Assert.Equal(AudioResamplerMode.Compat, new AppSettings().AudioResamplerMode);
        Assert.Equal(AudioResamplerMode.Compat, new SettingsStore().AudioResamplerMode);
    }

    [Fact]
    public void 空配置反序列化后默认兼容模式()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{}");

        Assert.NotNull(settings);
        Assert.Equal(AudioResamplerMode.Compat, settings.AudioResamplerMode);
    }

    [Theory]
    [InlineData("\"Compat\"", AudioResamplerMode.Compat)]
    [InlineData("\"Auto\"", AudioResamplerMode.Auto)]
    [InlineData("\"Speex\"", AudioResamplerMode.Speex)]
    public void 已保存的合法选择不会被默认值改写(string json, AudioResamplerMode expected)
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var settings = JsonSerializer.Deserialize<AppSettings>(
            "{\"AudioResamplerMode\":" + json + "}", options);

        Assert.NotNull(settings);
        Assert.Equal(expected, settings.AudioResamplerMode);
    }
}