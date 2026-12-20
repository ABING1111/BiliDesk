using System;
using System.Collections.Generic;
using System.Globalization;

namespace BiliDesk.Helpers;

/// <summary>问候语的时段(边界与首页原来的分时段文案一致)</summary>
public enum GreetingSlot
{
    /// <summary>05:00 - 10:59</summary>
    Morning,
    /// <summary>11:00 - 12:59</summary>
    Noon,
    /// <summary>13:00 - 17:59</summary>
    Afternoon,
    /// <summary>18:00 - 22:59</summary>
    Evening,
    /// <summary>23:00 - 04:59</summary>
    LateNight,
}

/// <summary>一条问候语文案: 带名字的模板(含 <c>{name}</c>) + 未登录/没拿到昵称时的无名字版本。</summary>
public sealed record GreetingLine(string Template, string Guest);

/// <summary>一次抽选的结果。带上 Slot / LineIndex 是为了名字晚到时可以原样重绘、不重新随机。</summary>
public readonly record struct GreetingPick(string Text, string Face, GreetingSlot Slot, int LineIndex);

/// <summary>
/// 首页问候语的纯逻辑策略(不依赖 WPF, 可直接单测)。
///
/// 每个时段一个文案池: 第一条是基础问候(「中午好，XX」), 其余是应景的趣味欢迎语;
/// 每条都配了一份去掉名字也通顺的游客文案。未登录或索引里还没昵称时用游客文案,
/// 不会留下「中午好，」这种空称呼。
/// </summary>
public static class GreetingPolicy
{
    private const string NameToken = "{name}";

    /// <summary>昵称最多显示多少个文本元素(超出截断加省略号, 避免长昵称把标题行撑得老长)</summary>
    public const int MaxNameElements = 10;

    private static readonly GreetingLine[] MorningLines =
    {
        new("早上好，{name}", "早上好"),
        new("{name}，早餐吃了吗", "早餐吃了吗"),
        new("{name}，早起的人先享受世界", "早起的人先享受世界"),
        new("新的一天，从刷到好视频开始，{name}", "新的一天，从刷到好视频开始"),
        new("{name}，今天也要元气满满", "今天也要元气满满"),
        new("早八人加油，{name}", "早八人加油"),
        new("{name}，伸个懒腰再开刷吧", "伸个懒腰再开刷吧"),
    };

    private static readonly GreetingLine[] NoonLines =
    {
        new("中午好，{name}", "中午好"),
        new("干饭时间到，{name}", "干饭时间到"),
        new("{name}，吃饱了才有力气追番", "吃饱了才有力气追番"),
        new("午安，{name}，记得眯一会儿", "午安，记得眯一会儿"),
        new("{name}，今天的午饭有着落了吗", "今天的午饭有着落了吗"),
        new("中场休息一下，{name}", "中场休息一下"),
        new("{name}，下饭视频已就位", "下饭视频已就位"),
    };

    private static readonly GreetingLine[] AfternoonLines =
    {
        new("下午好，{name}", "下午好"),
        new("下午茶时间，{name}", "下午茶时间"),
        new("{name}，摸鱼也要记得喝水", "摸鱼也要记得喝水"),
        new("{name}，快来看看今天有什么好玩的", "快来看看今天有什么好玩的"),
        new("犯困的话，就刷会儿视频提提神吧，{name}", "犯困的话，就刷会儿视频提提神吧"),
        new("{name}，今天的状态还在线吗", "今天的状态还在线吗"),
        new("来点好康的，{name}", "来点好康的"),
    };

    private static readonly GreetingLine[] EveningLines =
    {
        new("晚上好，{name}", "晚上好"),
        new("欢迎回来，{name}", "欢迎回来"),
        new("今天辛苦啦，{name}", "今天辛苦啦"),
        new("{name}，晚饭吃了什么好吃的", "晚饭吃了什么好吃的"),
        new("{name}，今晚想看点什么", "今晚想看点什么"),
        new("卸下一天的疲惫，开刷吧，{name}", "卸下一天的疲惫，开刷吧"),
        new("晚间冲浪时间到，{name}", "晚间冲浪时间到"),
    };

    private static readonly GreetingLine[] LateNightLines =
    {
        new("夜深了，{name}", "夜深了"),
        new("{name}，熬夜冠军非你莫属", "熬夜冠军非你莫属"),
        new("睡不着？再看一集吧，{name}", "睡不着？再看一集吧"),
        new("{name}，看完这个就睡哦", "看完这个就睡哦"),
        new("夜猫子时间，{name}", "夜猫子时间"),
        new("{name}，记得把亮度调暗一点", "记得把亮度调暗一点"),
        new("深夜食堂开张，{name}今天想吃点什么", "深夜食堂开张，今天想吃点什么"),
    };

    private static readonly string[] MorningFaces = { "(｡･ω･｡)", "(＾▽＾)", "(・ω・)", "(￣▽￣)ノ" };
    private static readonly string[] NoonFaces = { "(￣▽￣)", "(＾ω＾)", "(・ω・)", "(´▽｀)" };
    private static readonly string[] AfternoonFaces = { "(´・ω・`)", "(・ω・)ノ", "(￣ω￣)", "(￣▽￣)ゞ" };
    private static readonly string[] EveningFaces = { "(￣▽￣)ノ", "(・ω・)ﾉ", "(＾▽＾)", "(´▽｀)ノ" };
    private static readonly string[] LateNightFaces = { "(。-ω-)zzz", "(-ω-)zZ", "(´-ω-`)", "(｡-ω-)" };

    /// <summary>按小时归到哪个时段。</summary>
    public static GreetingSlot SlotOf(int hour) => hour switch
    {
        >= 5 and < 11 => GreetingSlot.Morning,
        >= 11 and < 13 => GreetingSlot.Noon,
        >= 13 and < 18 => GreetingSlot.Afternoon,
        >= 18 and < 23 => GreetingSlot.Evening,
        _ => GreetingSlot.LateNight,
    };

    /// <summary>该时段的文案池(第一条是基础问候)。</summary>
    public static IReadOnlyList<GreetingLine> LinesOf(GreetingSlot slot) => slot switch
    {
        GreetingSlot.Morning => MorningLines,
        GreetingSlot.Noon => NoonLines,
        GreetingSlot.Afternoon => AfternoonLines,
        GreetingSlot.Evening => EveningLines,
        _ => LateNightLines,
    };

    /// <summary>该时段的 kaomoji 池。</summary>
    public static IReadOnlyList<string> FacesOf(GreetingSlot slot) => slot switch
    {
        GreetingSlot.Morning => MorningFaces,
        GreetingSlot.Noon => NoonFaces,
        GreetingSlot.Afternoon => AfternoonFaces,
        GreetingSlot.Evening => EveningFaces,
        _ => LateNightFaces,
    };

    /// <summary>
    /// 清洗昵称: 去掉首尾空白、把换行压成空格; 超过 <see cref="MaxNameElements"/> 个文本元素时截断加省略号。
    /// 按文本元素截而不是按 char 截 —— emoji 是代理对, 按 char 截会劈成乱码。
    /// </summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        // 先整体换掉 CRLF, 再处理落单的 CR / LF —— 否则一个换行会变成两个空格
        var trimmed = name.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (trimmed.Length == 0) return "";

        var info = new StringInfo(trimmed);
        if (info.LengthInTextElements <= MaxNameElements) return trimmed;
        return info.SubstringByTextElements(0, MaxNameElements) + "…";
    }

    /// <summary>
    /// 按当前时间抽一条问候语(文案 + kaomoji)。
    /// <paramref name="previous"/> 是上一次抽到的结果: 若仍在同一时段, 本次不会抽到同一条
    /// (池子只有一条时除外), 这样每次回首页都有新鲜感又不会连着重复。
    /// </summary>
    public static GreetingPick Pick(DateTime now, string? name, GreetingPick? previous, Random rng)
    {
        ArgumentNullException.ThrowIfNull(rng);
        var slot = SlotOf(now.Hour);
        var lines = LinesOf(slot);
        var faces = FacesOf(slot);
        var count = lines.Count;

        int index;
        if (count <= 1)
        {
            index = 0;
        }
        else if (previous is { } prev && prev.Slot == slot && prev.LineIndex >= 0 && prev.LineIndex < count)
        {
            // 在"除上一条之外的 count-1 条"里等概率抽: 先把上一条从候选里挖掉, 抽完再把后面的序号补回来
            index = rng.Next(count - 1);
            if (index >= prev.LineIndex) index++;
        }
        else
        {
            index = rng.Next(count);
        }

        var face = faces[rng.Next(faces.Count)];
        return Render(new GreetingPick("", face, slot, index), name);
    }

    /// <summary>按已有抽选结果重新渲染文案(名字到了/换了账号时用, 不重新随机)。</summary>
    public static GreetingPick Render(GreetingPick pick, string? name)
    {
        var lines = LinesOf(pick.Slot);
        var index = pick.LineIndex >= 0 && pick.LineIndex < lines.Count ? pick.LineIndex : 0;
        var line = lines[index];
        var display = NormalizeName(name);
        var text = display.Length > 0 ? line.Template.Replace(NameToken, display) : line.Guest;
        return pick with { Text = text, LineIndex = index };
    }
}
