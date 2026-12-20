using System;
using System.Collections.Generic;
using System.Linq;

namespace BiliDesk.Helpers;

/// <summary>
/// 「鼠标侧键翻页」用到的鼠标按键
/// (侧键返回上一页 / 前进下一页要能在设置里关闭或换成别的按键)。
///
/// 为什么不用 WPF 的 <see cref="System.Windows.Input.MouseButton"/>:
/// 与 <see cref="ShortcutGesture"/> 同一个理由 —— 本策略要能在 BiliDesk.Tests 里脱离 WPF
/// 直接穷举边界。MouseButton → 本枚举的换算只发生在 MainWindow(UI 边界)一处。
/// </summary>
public enum SideKeyButton
{
    /// <summary>不使用(= 这个方向没有绑定鼠标键)</summary>
    None = 0,
    /// <summary>后侧键(拇指键), Win32 的 XBUTTON1 —— 默认用于「返回上一页」</summary>
    XButton1 = 1,
    /// <summary>前侧键(拇指键), Win32 的 XBUTTON2 —— 默认用于「前进下一页」</summary>
    XButton2 = 2,
    /// <summary>鼠标中键(滚轮按下)</summary>
    Middle = 3,
}

/// <summary>
/// 解析后的「侧键」绑定: <see cref="Enabled"/> 为总开关, Back/Forward 是每个方向
/// 各自绑定的鼠标键。<see cref="IsBack"/>/<see cref="IsForward"/> 只在这一个键真的被用到时返回 true。
/// <see cref="PageHistoryEnabled"/> 只控制「页面翻页」(沿页面历史后退 / 前进):
/// 关闭后返回键仍可用于关闭内层 / 从子页面返回上一级, 但不再跳回上一个页面, 前进也不生效。
/// </summary>
public readonly record struct SideKeyBinding(
    bool Enabled, SideKeyButton Back, SideKeyButton Forward, bool PageHistoryEnabled)
{
    /// <summary>这个鼠标键是否是「返回」的绑定(总开关关闭 / 未绑定时永远 false)</summary>
    public bool IsBack(SideKeyButton button)
        => Enabled && Back != SideKeyButton.None && button == Back;

    /// <summary>这个鼠标键是否是「前进」的绑定(总开关关闭 / 页面翻页关闭 / 未绑定时永远 false)</summary>
    public bool IsForward(SideKeyButton button)
        => Enabled && PageHistoryEnabled && Forward != SideKeyButton.None && button == Forward;
}

/// <summary>设置页下拉框里的一项: 存储用 <see cref="Token"/>, 展示用 <see cref="Label"/>。</summary>
public sealed class SideKeyChoice
{
    public SideKeyChoice(string token, string label)
    {
        Token = token;
        Label = label;
    }

    /// <summary>settings.json 里存的值(与 <see cref="SideKeyButton"/> 的成员名一致)</summary>
    public string Token { get; }

    /// <summary>界面展示名</summary>
    public string Label { get; }

    // SettingsComboStyle 的选中框/下拉项都直接显示 ToString(), 这里给友好名。
    public override string ToString() => Label;
}

/// <summary>
/// 鼠标侧键的**纯规则**(不摸 WPF / 不读文件, 可单测)。
///
/// 规则:
///   · 总开关关闭 ⇒ 任何侧键都不再动作(但保留各方向已选的键, 下次打开原样回来);
///   · 页面翻页关闭 ⇒ 返回键仍可关闭内层 / 从子页面返回上一级, 但不再沿页面历史后退;
///     前进键直接停用(前进只属于页面翻页, 没有"返回上一级"语义);
///   · 某个方向选「不使用」⇒ 只有这一个方向停用, 不影响另一个;
///   · 两个方向选了同一个鼠标键 ⇒ **前进让位**(与 ShortcutMap 冲突时"目录靠前的赢、后者回落"
///     同一套思路: 返回是更常用的动作, 必须保留), 避免一个键同时触发后退和前进;
///   · 配置缺失 / 手改坏(未知 token) ⇒ 回落默认(返回=XButton1, 前进=XButton2)。
/// </summary>
public static class SideKeyNavigationPolicy
{
    public const string DefaultBackToken = "XButton1";
    public const string DefaultForwardToken = "XButton2";
    public const string NoneToken = "None";

    /// <summary>下拉框可选的全部鼠标键(顺序即展示顺序; 「不使用」放最后便于默认项在上方)</summary>
    public static IReadOnlyList<SideKeyButton> AllowedButtons { get; } = new[]
    {
        SideKeyButton.XButton1, SideKeyButton.XButton2, SideKeyButton.Middle, SideKeyButton.None,
    };

    /// <summary>枚举 → 存储 token(成员名本身, 稳定不随本地化变化)</summary>
    public static string ToToken(SideKeyButton button) => button.ToString();

    /// <summary>把单个 token 解析成枚举; 空白/未知 → fallback</summary>
    public static SideKeyButton ParseToken(string? raw, SideKeyButton fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var text = raw.Trim();
        return Enum.TryParse<SideKeyButton>(text, ignoreCase: true, out var button)
               && AllowedButtons.Contains(button)
            ? button
            : fallback;
    }

    /// <summary>「返回上一页」的按键(缺失/坏值回落 XButton1)</summary>
    public static SideKeyButton ParseBack(string? raw)
        => ParseToken(raw, SideKeyButton.XButton1);

    /// <summary>「前进下一页」的按键(缺失/坏值回落 XButton2)</summary>
    public static SideKeyButton ParseForward(string? raw)
        => ParseToken(raw, SideKeyButton.XButton2);

    /// <summary>把存储里的配置合成为一份可用的绑定(含冲突消解)。</summary>
    public static SideKeyBinding Resolve(
        bool enabled, string? backRaw, string? forwardRaw, bool pageHistoryEnabled = true)
    {
        var back = ParseBack(backRaw);
        var forward = ParseForward(forwardRaw);

        // 同一个键不能同时后退和前进 —— 前进让位(保留更常用的返回)。
        if (back != SideKeyButton.None && forward != SideKeyButton.None && back == forward)
            forward = SideKeyButton.None;

        return new SideKeyBinding(enabled, back, forward, pageHistoryEnabled);
    }

    /// <summary>界面展示名</summary>
    public static string DisplayOf(SideKeyButton button) => button switch
    {
        SideKeyButton.XButton1 => "后侧键 (XButton1)",
        SideKeyButton.XButton2 => "前侧键 (XButton2)",
        SideKeyButton.Middle => "鼠标中键",
        _ => "不使用",
    };

    /// <summary>设置页下拉框的数据源(每次返回新的只读实例; VM 缓存一份足够)。</summary>
    public static IReadOnlyList<SideKeyChoice> CreateChoices()
        => AllowedButtons.Select(b => new SideKeyChoice(ToToken(b), DisplayOf(b))).ToList();
}
