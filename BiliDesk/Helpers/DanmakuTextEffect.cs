using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 弹幕文字的"墨色效果"(2026-12-14 新增)。
///
/// ★ 这里的数值是**存储契约**, 不是审美排序:
///   配置里可能存着档位名(settings.json 用字符串枚举), 也可能被手改成数字;
///   数值一旦发布就不能再动, 新增档位只能往后加(不能插在中间)。
/// ★ 默认档与枚举值**解耦**: 默认由 <see cref="DanmakuTextEffects.Default"/> 和两处
///   属性初始化值决定(现在是「重墨」)。老配置缺字段时反序列化保留属性初始化值,
///   所以"默认值改档"不需要迁移老配置, 也不会动已经显式保存过档位的用户。
/// ★ 枚举名与界面文案分开: 界面文案在 <see cref="DanmakuTextEffects.Labels"/>,
///   改文案不会动存取的值。
/// </summary>
public enum DanmakuTextEffect
{
    /// <summary>重墨(默认): 明显加粗的深色外圈, 压在亮画面上最清楚。</summary>
    HeavyInk = 0,

    /// <summary>描边: 细深色外圈, 比重墨轻一档。</summary>
    Outline = 1,

    /// <summary>45°投影: 只在右下方投一道硬阴影, 不加外圈, 观感最轻。</summary>
    Shadow45 = 2,

    /// <summary>关: 纯文字, 与新增本设置之前完全一致。</summary>
    Off = 3,
}

/// <summary>
/// 弹幕文字效果的**纯逻辑**部分(不依赖 WPF, 可单测)。
///
/// ★ 为什么把尺寸公式抽出来:
///   渲染控件(Views/Controls/DanmakuOutlinedText)只负责"按给定的粗细去画",
///   而"多重算重墨、多细算描边、投影偏移多少"是**产品决定**, 必须能脱离 UI 断言,
///   否则调整观感时只能靠肉眼猜, 探针也测不到。
///
/// ★ 所有尺寸都以**字号的比例**给出, 不是写死的像素:
///   用户可以把弹幕字号调到 50%~300%, 写死 2px 的外圈在 300% 时几乎看不见、
///   在 50% 时又糊住整个字。
/// </summary>
public static class DanmakuTextEffects
{
    /// <summary>
    /// 默认效果 = 「重墨」(2026-12-14 用户定稿: 弹幕默认配置为
    /// 区域 25% / 不透明度 80% / 字号 100% / 速度适中 / 胶囊底衬关 / 重墨)。
    /// ★ 它是**新配置/缺字段配置**的落地值, 由 AppSettings 与 SettingsStore 的属性初始化值引用;
    ///   Normalize 遇到非法档位也回落到这里。已显式保存过档位的用户不受影响。
    /// </summary>
    public const DanmakuTextEffect Default = DanmakuTextEffect.HeavyInk;

    /// <summary>四档的中文文案, 下标与枚举值一一对应(设置页/播放器弹层共用)。</summary>
    public static readonly string[] Labels = { "重墨", "描边", "45°投影", "关" };

    /// <summary>枚举值个数。Normalize 用它判断"是不是合法档位"。</summary>
    public const int Count = 4;

    /// <summary>
    /// 把配置里的值收拢到合法档位。
    /// ★ 手改配置可能塞进 7 / -1 这类未定义值, 不能让它们流到渲染分支里(会走进 default 变成"没效果")。
    /// </summary>
    public static DanmakuTextEffect Normalize(DanmakuTextEffect value)
        => (int)value is >= 0 and < Count ? value : Default;

    /// <summary>档位文案; 未定义值按默认档出文案。</summary>
    public static string Label(DanmakuTextEffect value) => Labels[(int)Normalize(value)];

    /// <summary>
    /// 描边向外扩展的厚度(DIP, 0 = 这一档不描边)。
    ///
    /// ★ 返回的是"露在字形外面的那一半": 渲染时画笔线宽要乘 2 ——
    ///   画笔以轮廓线为中心向两侧各铺一半, 内侧那半会被后画上去的字面盖住。
    /// ★ 重墨取 0.09em(24px 字号约 2.2px), 描边取 0.05em(约 1.2px):
    ///   两档在正常观看距离下必须能一眼分出强弱, 否则设置项失去意义。
    /// </summary>
    public static double OutlineThickness(DanmakuTextEffect value, double fontSize)
    {
        if (fontSize <= 0) return 0;
        return Normalize(value) switch
        {
            DanmakuTextEffect.HeavyInk => Math.Max(1.8, fontSize * 0.09),
            DanmakuTextEffect.Outline => Math.Max(1.0, fontSize * 0.05),
            _ => 0,
        };
    }

    /// <summary>
    /// 45°投影的横向/纵向偏移(DIP, 0 = 这一档不投影)。
    /// ★ 真正的 45°: 两个方向同一个值, 否则看起来是斜的而不是"右下方的影子"。
    /// ★ 取 0.075em(24px 字号约 1.8px): 再小就被描边档的观感淹没, 再大会明显与文字脱开。
    /// </summary>
    public static double ShadowOffset(DanmakuTextEffect value, double fontSize)
    {
        if (fontSize <= 0) return 0;
        return Normalize(value) == DanmakuTextEffect.Shadow45
            ? Math.Max(1.2, fontSize * 0.075)
            : 0;
    }
}