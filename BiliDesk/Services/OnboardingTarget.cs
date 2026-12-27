using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// <see cref="IOnboardingTarget"/> 的真实实现：把向导的每一步落到 Svc.Theme / Svc.Settings。
///
/// 这里只做转发，不写业务判断：选值范围、落盘、广播事件都由 SettingsStore / ThemeService
/// 自己负责（与设置页走同一批入口，所以在向导里改和设置页改的效果一模一样）。
/// 每一项都是"即时生效"的：主题、强调色、字体、字号、缩放、列数、画质、弹幕、连播、关闭方式
/// 都是设置页里同样会立刻生效的那几条路径，因此向导里点完就能在主窗口上看到结果。
/// </summary>
public sealed class SvcOnboardingTarget : IOnboardingTarget
{
    public static SvcOnboardingTarget Instance { get; } = new();

    private SvcOnboardingTarget() { }

    private static SettingsStore Settings => Svc.Settings;

    public AppTheme ThemeMode => Svc.Theme.Mode;

    public void SetThemeMode(AppTheme mode) => Svc.Theme.SetMode(mode);

    /// <summary>
    /// 当前强调色。
    /// "跟随系统"时 ThemeService.Accent 已经被落定成系统色的实际值，
    /// 所以这里直接取 Accent 即可；是否"跟随系统"由 <see cref="IsAccentSystem"/> 单独回答。
    /// </summary>
    public string AccentHex => ThemeService.ToHex(Svc.Theme.Accent);

    public bool IsAccentSystem => Svc.Theme.IsAccentSystem;

    public void SetAccent(string value) => Svc.Theme.SetAccent(value);

    public string UiFont => Settings.UiFontFamily;

    public void SetUiFont(string stored) => Settings.SetUiFont(stored);

    public int UiTextScalePercent => Settings.UiTextScalePercent;

    public void SetUiTextScalePercent(int percent) => Settings.SetUiTextScalePercent(percent);

    public int UiScalePercent => Settings.UiScalePercent;

    public void SetUiScalePercent(int percent) => Settings.SetUiScalePercent(percent);

    public BackdropMaterial BackdropMaterial => Settings.AcrylicMaterial;

    public void SetBackdropMaterial(BackdropMaterial material) => Settings.SetAcrylicMaterial(material);

    public bool SingleWindowMode => Settings.SingleWindowMode;

    public void SetSingleWindowMode(bool value) => Settings.SetSingleWindowMode(value);

    public int CardColumns => Settings.CardColumns;

    public void SetCardColumns(int columns) => Settings.SetCardColumns(columns);

    public int PreferredQualityQn => Settings.PreferredQualityQn;

    public void SetPreferredQuality(int qn) => Settings.SetPreferredQuality(qn);

    public bool DanmakuEnabled => Settings.DanmakuEnabled;

    public bool DanmakuPillBackground => Settings.DanmakuPillBackground;

    public int DanmakuOpacityPercent => Settings.DanmakuOpacityPercent;

    public int DanmakuFontScalePercent => Settings.DanmakuFontScalePercent;

    public DanmakuTextEffect DanmakuTextEffect => Settings.DanmakuTextEffect;

    /// <summary>
    /// 弹幕外观四项一次写入。
    /// 前两个位置参数（显示区域、智能屏蔽）必须传当前值：它们是必填项，传常量会把用户在
    /// 设置页调好的区域比例/屏蔽策略悄悄覆盖掉（见 UpdateDanmakuSettings 的说明）。
    /// </summary>
    public void SetDanmakuLook(bool enabled, int opacityPercent, int fontScalePercent, bool pillBackground)
        => Settings.UpdateDanmakuSettings(
            enabled,
            Settings.DanmakuAreaPercent,
            Settings.DanmakuSmartFilter,
            opacityPercent: opacityPercent,
            fontScalePercent: fontScalePercent,
            pillBackground: pillBackground);

    /// <summary>
    /// 弹幕文字效果: 只改这一项。其余弹幕外观从当前设置原样带回 ——
    /// 与 <see cref="SetDanmakuLook"/> 同一条约定, 在向导里切描边档不会顺手重置底衬/字号。
    /// </summary>
    public void SetDanmakuTextEffect(DanmakuTextEffect effect)
        => Settings.UpdateDanmakuSettings(
            Settings.DanmakuEnabled,
            Settings.DanmakuAreaPercent,
            Settings.DanmakuSmartFilter,
            textEffect: effect);

    public bool AutoPlayNext => Settings.AutoPlayNext;

    public void SetAutoPlayNext(bool value) => Settings.SetAutoPlayNext(value);

    public bool CloseToTray => Settings.CloseToTray;

    public void SetCloseToTray(bool value) => Settings.SetCloseToTray(value);

    public bool SponsorBlockEnabled => Settings.SponsorBlockEnabled;

    public bool ShowRelatedVideos => Settings.ShowRelatedVideos;

    /// <summary>
    /// SetShowRelatedVideos 会广播 RelatedVideosChanged：已经打开的播放器立刻收掉/补上右侧列表，
    /// 不用等下一次换片 —— 所以向导里点完就能看到播放器跟着变。
    /// </summary>
    public void SetShowRelatedVideos(bool value) => Settings.SetShowRelatedVideos(value);

    /// <summary>
    /// 类别固定传 sponsor —— 向导这一页只说"跳过广告（赞助片段）"，
    /// 用户在设置页勾的其它类别（自我介绍/片尾…）会在下一次从设置页改动时按原逻辑重写，
    /// 这里只承诺"赞助片段"。
    /// </summary>
    public void SetSponsorBlock(bool enabled) => Settings.SetSponsorBlock(enabled, SponsorCategories.Sponsor);
}
