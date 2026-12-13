using BiliDesk.Helpers;

namespace BiliDesk.Tests;

/// <summary>
/// 弹幕文字效果(2026-12-14)的纯逻辑契约。
///
/// ★ 这里钉死的四件事:
///   ① 默认档是「描边」, 且与枚举数值**解耦** —— 缺字段的配置靠属性初始化值落到它;
///   ② 枚举数值是存储契约: 0/1/2/3 一旦发布不能再变(手改过的数字配置要还能对上);
///   ③ 重墨比描边粗, 投影只在 45°投影档生效(否则设置项之间会互相串效果);
///   ④ 尺寸随字号缩放 —— 弹幕字号可调到 50%~300%, 写死像素会在大字号下失去效果。
/// </summary>
public class DanmakuTextEffectTests
{
    [Fact]
    public void 默认档是描边()
    {
        Assert.Equal(DanmakuTextEffect.Outline, DanmakuTextEffects.Default);
        Assert.Equal("描边", DanmakuTextEffects.Label(DanmakuTextEffects.Default));
    }

    [Fact]
    public void 枚举数值是存储契约()
    {
        Assert.Equal(0, (int)DanmakuTextEffect.HeavyInk);
        Assert.Equal(1, (int)DanmakuTextEffect.Outline);
        Assert.Equal(2, (int)DanmakuTextEffect.Shadow45);
        Assert.Equal(3, (int)DanmakuTextEffect.Off);
    }

    [Fact]
    public void 老配置缺字段时默认描边()
    {
        // ★ 这是"默认描边"的真实落地路径: 老用户的 settings.json 里没有这个键,
        //   反序列化必须落到属性初始化值(不能靠枚举的 default 0, 那还是重墨)。
        var settings = System.Text.Json.JsonSerializer.Deserialize<BiliDesk.Models.AppSettings>("{}")!;
        Assert.Equal(DanmakuTextEffect.Outline, settings.DanmakuTextEffect);
    }

    [Fact]
    public void 四档文案与枚举一一对应()
    {
        Assert.Equal(new[] { "重墨", "描边", "45°投影", "关" }, DanmakuTextEffects.Labels);
        Assert.Equal(DanmakuTextEffects.Count, DanmakuTextEffects.Labels.Length);

        Assert.Equal("描边", DanmakuTextEffects.Label(DanmakuTextEffect.Outline));
        Assert.Equal("45°投影", DanmakuTextEffects.Label(DanmakuTextEffect.Shadow45));
        Assert.Equal("关", DanmakuTextEffects.Label(DanmakuTextEffect.Off));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(99)]
    public void 未定义档位回落到默认描边(int raw)
    {
        Assert.Equal(DanmakuTextEffects.Default,
            DanmakuTextEffects.Normalize((DanmakuTextEffect)raw));
    }

    [Fact]
    public void 重墨比描边粗_其余档位不描边()
    {
        var heavy = DanmakuTextEffects.OutlineThickness(DanmakuTextEffect.HeavyInk, 24);
        var outline = DanmakuTextEffects.OutlineThickness(DanmakuTextEffect.Outline, 24);

        Assert.True(outline > 0);
        Assert.True(heavy > outline, "重墨必须明显比描边粗, 否则两档没有区分意义");

        Assert.Equal(0, DanmakuTextEffects.OutlineThickness(DanmakuTextEffect.Shadow45, 24));
        Assert.Equal(0, DanmakuTextEffects.OutlineThickness(DanmakuTextEffect.Off, 24));
    }

    [Fact]
    public void 投影只在45度档生效且横纵一致()
    {
        var offset = DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.Shadow45, 24);
        Assert.True(offset > 0);
        // 45° 的定义: 横纵同一个偏移量(渲染控件两轴都用这一个值)
        Assert.Equal(offset, DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.Shadow45, 24));

        Assert.Equal(0, DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.HeavyInk, 24));
        Assert.Equal(0, DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.Outline, 24));
        Assert.Equal(0, DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.Off, 24));
    }

    [Fact]
    public void 尺寸随字号缩放_非法字号不产生负数()
    {
        Assert.True(DanmakuTextEffects.OutlineThickness(DanmakuTextEffect.Outline, 48)
                    > DanmakuTextEffects.OutlineThickness(DanmakuTextEffect.Outline, 24));
        Assert.True(DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.Shadow45, 48)
                    > DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.Shadow45, 24));

        Assert.Equal(0, DanmakuTextEffects.OutlineThickness(DanmakuTextEffect.HeavyInk, 0));
        Assert.Equal(0, DanmakuTextEffects.ShadowOffset(DanmakuTextEffect.Shadow45, -1));
    }
}