using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放器信息栏列宽换算的测试(2026-12-10, issue #161)。
///
/// 只覆盖纯逻辑(不碰 WPF): 列宽必须随软件缩放同步放大, 让 InfoPanel 的**逻辑宽度恒为 400**
/// —— 这是"缩放时内容不被裁切"的充要条件(推导见 <see cref="PlayerInfoPanelWidth"/> 的注释)。
/// </summary>
public class PlayerInfoPanelWidthTests
{
    [Theory]
    [InlineData(80, 320)]     // 最小档
    [InlineData(90, 360)]
    [InlineData(100, 400)]    // 默认档: 与历史行为一致
    [InlineData(110, 440)]
    [InlineData(125, 500)]    // issue #161 的复现档位
    [InlineData(150, 600)]    // 最大档
    public void ForScale_列宽等于设计宽度乘倍率(int percent, double expected)
    {
        Assert.Equal(expected, PlayerInfoPanelWidth.ForScale(percent), precision: 3);
    }

    [Fact]
    public void ForScale_越界百分比被夹取_不会得到比设计宽度更窄的列()
    {
        // 尖角: 手改配置写进 0/负数时不能把面板压成 0 宽, 否则整栏内容全部消失。
        Assert.Equal(PlayerInfoPanelWidth.ForScale(UiScale.MinPercent), PlayerInfoPanelWidth.ForScale(0));
        Assert.Equal(PlayerInfoPanelWidth.ForScale(UiScale.MinPercent), PlayerInfoPanelWidth.ForScale(-100));
        Assert.Equal(PlayerInfoPanelWidth.ForScale(UiScale.MaxPercent), PlayerInfoPanelWidth.ForScale(999));
    }

    [Fact]
    public void 全档位_面板逻辑宽度恒为设计宽度()
    {
        // 这是 issue #161 的核心不变量: 列宽只是"物理上的让步", 逻辑宽度一旦小于 400,
        // 字号缩放叠加后就会把最宽的「稍后再看」「N人正在看」挤出面板(裁切)。
        for (var percent = UiScale.MinPercent; percent <= UiScale.MaxPercent; percent++)
        {
            var column = PlayerInfoPanelWidth.ForScale(percent);
            var logical = column * 100.0 / percent;
            Assert.True(System.Math.Abs(logical - PlayerInfoPanelWidth.Logical) < 0.11,
                $"{percent}% 下逻辑宽度是 {logical:0.##}, 期望 {PlayerInfoPanelWidth.Logical}");
        }
    }

    [Fact]
    public void ForScale_随百分比单调不减()
    {
        var prev = PlayerInfoPanelWidth.ForScale(UiScale.MinPercent);
        for (var percent = UiScale.MinPercent + 1; percent <= UiScale.MaxPercent; percent++)
        {
            var next = PlayerInfoPanelWidth.ForScale(percent);
            Assert.True(next >= prev, $"{percent}% 的列宽 {next} 比上一档 {prev} 还窄");
            prev = next;
        }
    }

    [Theory]
    [InlineData(80, 840)]     // 320+320=640 < 840 ⇒ 沿用历史基线
    [InlineData(100, 840)]    // 320+400=720 < 840
    [InlineData(125, 840)]    // 320+500=820 < 840 ⇒ 不打扰既有的窗口记忆/收栏阈值
    [InlineData(150, 920)]    // 320+600=920 ⇒ 必须抬高, 否则视频列被面板挤到 320 以下
    public void NormalMinWindowWidth_不低于基线_且能放下视频列加面板(int percent, double expected)
    {
        Assert.Equal(expected, PlayerInfoPanelWidth.NormalMinWindowWidth(percent), precision: 3);
    }

    [Fact]
    public void NormalMinWindowWidth_永远能放下视频列与信息栏()
    {
        for (var percent = UiScale.MinPercent; percent <= UiScale.MaxPercent; percent++)
        {
            var min = PlayerInfoPanelWidth.NormalMinWindowWidth(percent);
            var needed = PlayerInfoPanelWidth.VideoColumnMinWidth + PlayerInfoPanelWidth.ForScale(percent);
            Assert.True(min >= needed - 0.001, $"{percent}% 下限 {min} 放不下 {needed}");
            Assert.True(min >= PlayerInfoPanelWidth.NormalMinWindowWidthBase, $"{percent}% 下限低于基线");
        }
    }
}
