using System;
using System.Collections.Generic;
using System.Linq;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 设置向导的纯逻辑测试。
///
/// 全程用 <see cref="FakeTarget"/>，不碰 Svc / 不落盘：
/// OnboardingCatalog 的 Apply / IsSelected 都绑在 IOnboardingTarget 上，正是为了这个。
/// 测试工程不 UseWPF，所以这里只能测不碰 Brush/Window 的代码 —— 预览图元留在窗口层。
/// </summary>
public class OnboardingCatalogTests
{
    // ------------------------------------------------------------ 结构

    [Fact]
    public void 页面数是16()
    {
        Assert.Equal(16, OnboardingCatalog.PageCount);
        Assert.Equal(16, OnboardingCatalog.Build(new FakeTarget()).Count);
    }

    [Fact]
    public void 页面顺序与slug固定()
    {
        var slugs = OnboardingCatalog.Build(new FakeTarget()).Select(p => p.Slug).ToArray();
        Assert.Equal(new[]
        {
            "welcome", "theme", "accent", "material", "font", "adskip", "textscale", "uiscale",
            "columns", "windowmode", "quality", "danmaku", "autonext", "related", "close", "done",
        }, slugs);
    }

    [Fact]
    public void 每页都有标题与正文()
    {
        foreach (var page in OnboardingCatalog.Build(new FakeTarget()))
        {
            Assert.False(string.IsNullOrWhiteSpace(page.Title), page.Slug + " 没有标题");
            Assert.False(string.IsNullOrWhiteSpace(page.Body), page.Slug + " 没有正文");
            Assert.False(string.IsNullOrWhiteSpace(page.Eyebrow), page.Slug + " 没有 eyebrow");
        }
    }

    /// <summary>
    /// 每组恰好一个选中项。
    /// 这条能挡住两类错：默认值写错（零个选中，看不出现在是什么）、
    /// 以及"两个都算选中"（例如强调色同时命中默认粉和跟随系统）。
    /// </summary>
    [Fact]
    public void 每组恰好一个选中项()
    {
        foreach (var page in OnboardingCatalog.Build(new FakeTarget()))
        {
            foreach (var group in page.Groups)
            {
                var selected = group.Options.Where(o => o.IsSelected()).ToList();
                Assert.True(selected.Count == 1,
                    $"{page.Slug} 有 {selected.Count} 个选中项（应为 1）");
            }
        }
    }

    // ------------------------------------------------------------ 写入语义

    /// <summary>
    /// 每个选项 Apply 之后自己必须变成选中项。
    /// 这条同时钉住"选中态是现读设置、不是构建时缓存"：一旦有人把 IsSelected 改成缓存字段，
    /// 这里就会立刻红（缓存的话 Apply 之后读到的还是旧值）。
    /// </summary>
    [Fact]
    public void 每个选项Apply后IsSelected为真()
    {
        var pages = OnboardingCatalog.Build(new FakeTarget());
        foreach (var page in pages)
        {
            foreach (var option in page.Groups.SelectMany(g => g.Options))
            {
                option.Apply();
                Assert.True(option.IsSelected(), page.Slug + " 的「" + option.Id + "」Apply 后没有变成选中");
            }
        }
    }

    /// <summary>
    /// 弹幕页五组互不覆盖：依次改五组，最后五个值都要对。
    /// 这是最容易写错的一页 —— UpdateDanmakuSettings 有"传 null = 不改"的语义，
    /// 但如果某一项 Apply 时把别的项写成常量，就会出现"调字号顺手关掉底衬"。
    /// </summary>
    [Fact]
    public void 弹幕页多项互不覆盖()
    {
        var target = new FakeTarget();
        var page = OnboardingCatalog.Build(target).Single(p => p.Slug == "danmaku");
        Assert.Equal(5, page.Groups.Count);

        // 依次点：关弹幕 / 开底衬 / 不透明度 60 / 字号 120 / 重墨→45°投影
        // （默认是「开 + 关 + 80% + 100% + 重墨」，所以这五步每一组都换了值）
        OptionById(page, "danmaku:off").Apply();
        OptionById(page, "pill:on").Apply();
        OptionById(page, "opacity:60").Apply();
        OptionById(page, "dfont:120").Apply();
        OptionById(page, "effect:shadow").Apply();

        Assert.False(target.DanmakuEnabled);
        Assert.True(target.DanmakuPillBackground);
        Assert.Equal(60, target.DanmakuOpacityPercent);
        Assert.Equal(120, target.DanmakuFontScalePercent);
        Assert.Equal(DanmakuTextEffect.Shadow45, target.DanmakuTextEffect);

        // 再把弹幕打开、描边改成描边：另外四项必须原样保留
        OptionById(page, "danmaku:on").Apply();
        OptionById(page, "effect:outline").Apply();
        Assert.True(target.DanmakuEnabled);
        Assert.True(target.DanmakuPillBackground);
        Assert.Equal(60, target.DanmakuOpacityPercent);
        Assert.Equal(120, target.DanmakuFontScalePercent);
        Assert.Equal(DanmakuTextEffect.Outline, target.DanmakuTextEffect);
    }

    /// <summary>
    /// 弹幕描边组：固定四档、文案/顺序与枚举值一一对应，默认落在「重墨」。
    /// 与 Helpers/DanmakuTextEffectTests 的存储契约对齐：向导里写的就是设置页存的那个值。
    /// </summary>
    [Fact]
    public void 弹幕描边四档与设置枚举对应()
    {
        var target = new FakeTarget();
        var page = OnboardingCatalog.Build(target).Single(p => p.Slug == "danmaku");
        var group = page.Groups.Single(g => g.Title == "弹幕描边");

        Assert.Equal(new[] { "重墨", "描边", "45°投影", "关" }, group.Options.Select(o => o.Label).ToArray());
        Assert.Equal(DanmakuTextEffect.HeavyInk, DanmakuTextEffects.Default);
        Assert.True(OptionById(page, "effect:heavy").IsSelected());

        OptionById(page, "effect:outline").Apply();
        Assert.Equal(DanmakuTextEffect.Outline, target.DanmakuTextEffect);
        Assert.True(OptionById(page, "effect:outline").IsSelected());

        OptionById(page, "effect:off").Apply();
        Assert.Equal(DanmakuTextEffect.Off, target.DanmakuTextEffect);
        Assert.True(OptionById(page, "effect:off").IsSelected());
    }

    /// <summary>默认色点下去要落成空串（"从没自定义过"），而不是写死 #FB7299。</summary>
    [Fact]
    public void 强调色默认档落空串()
    {
        var target = new FakeTarget();
        var page = OnboardingCatalog.Build(target).Single(p => p.Slug == "accent");

        OptionById(page, "accent:00AEEC").Apply();
        Assert.Equal("#00AEEC", target.AccentValue);

        OptionById(page, "accent:default").Apply();
        Assert.Equal("", target.AccentValue);
        Assert.Equal("#FB7299", target.AccentHex);

        OptionById(page, "accent:system").Apply();
        Assert.True(target.IsAccentSystem);
    }

    // ------------------------------------------------------------ 新增的两页

    /// <summary>
    /// 材质三档默认落在「纯色」（None），单/多窗口默认落在「单窗口」（SingleWindowMode=true）——
    /// 与 SettingsStore / AppSettings 的真实默认一致，不能把默认值做成"零个选中"。
    /// </summary>
    [Fact]
    public void 材质与窗口模式默认选中当前设置()
    {
        var target = new FakeTarget();
        var pages = OnboardingCatalog.Build(target);

        var material = pages.Single(p => p.Slug == "material");
        Assert.Equal(BackdropMaterial.None, target.BackdropMaterial);
        Assert.True(OptionById(material, "material:none").IsSelected());
        Assert.False(OptionById(material, "material:mica").IsSelected());
        Assert.False(OptionById(material, "material:mica-alt").IsSelected());

        var window = pages.Single(p => p.Slug == "windowmode");
        Assert.True(target.SingleWindowMode);
        Assert.True(OptionById(window, "windowmode:single").IsSelected());
        Assert.False(OptionById(window, "windowmode:multi").IsSelected());
    }

    /// <summary>
    /// 材质与窗口模式各写各的，互不串改；再点另一个选项能切回。
    /// 窗口模式只改 SingleWindowMode，不碰任何外观设置；材质只改 BackdropMaterial。
    /// </summary>
    [Fact]
    public void 材质与窗口模式写入互不串改()
    {
        var target = new FakeTarget();
        var pages = OnboardingCatalog.Build(target);
        var material = pages.Single(p => p.Slug == "material");
        var window = pages.Single(p => p.Slug == "windowmode");

        OptionById(material, "material:mica").Apply();
        Assert.Equal(BackdropMaterial.Mica, target.BackdropMaterial);
        Assert.True(target.SingleWindowMode);

        OptionById(window, "windowmode:multi").Apply();
        Assert.False(target.SingleWindowMode);
        Assert.Equal(BackdropMaterial.Mica, target.BackdropMaterial);

        OptionById(material, "material:mica-alt").Apply();
        Assert.Equal(BackdropMaterial.MicaAlt, target.BackdropMaterial);
        Assert.False(target.SingleWindowMode);

        OptionById(window, "windowmode:single").Apply();
        Assert.True(target.SingleWindowMode);
        Assert.Equal(BackdropMaterial.MicaAlt, target.BackdropMaterial);

        OptionById(material, "material:none").Apply();
        Assert.Equal(BackdropMaterial.None, target.BackdropMaterial);
        Assert.True(target.SingleWindowMode);
    }

    /// <summary>
    /// 末页是定稿的新标语，纯文字收尾：不再带右侧示意图，也没有旧式大对勾图元。
    /// </summary>
    [Fact]
    public void 完成页使用新标语且不带示意图()
    {
        var page = OnboardingCatalog.Build(new FakeTarget()).Single(p => p.Slug == "done");
        Assert.Equal("准备就绪", page.Eyebrow);
        Assert.Equal("一切就绪，正片开场", page.Title);
        Assert.Null(page.PreviewId);
        Assert.True(page.Showcase);
        Assert.Empty(page.Groups);
    }

    /// <summary>跳过广告页的选项名直接说明结果，不再用「开启 / 关闭」。</summary>
    [Fact]
    public void 跳过广告页选项直接说明行为()
    {
        var page = OnboardingCatalog.Build(new FakeTarget()).Single(p => p.Slug == "adskip");
        Assert.Equal("广告片段，自动跳过吗？", page.Title);
        Assert.Equal(new[] { "自动跳过", "原样播放" },
            page.Groups.Single().Options.Select(o => o.Label).ToArray());
    }

    /// <summary>
    /// 相关视频：关闭只收起信息栏里的推荐区块、让信息栏更清爽，不会让视频播放区变宽。
    /// 文案不能承诺"播放区更宽"；预览图元必须把信息栏保留在固定列里（见 OnboardingIllustrations.RelatedMock）。
    /// </summary>
    [Fact]
    public void 相关视频关闭只让信息栏更清爽不改播放区()
    {
        var page = OnboardingCatalog.Build(new FakeTarget()).Single(p => p.Slug == "related");
        Assert.Contains("视频播放区大小不变", page.Body);
        Assert.DoesNotContain("播放区更宽", page.Body);
        Assert.DoesNotContain("播放区也", page.Body);

        var off = OptionById(page, "related:off");
        Assert.Equal("信息栏更清爽", off.Note);
        Assert.Equal("related:off", off.PreviewId);
    }

    // ------------------------------------------------------------ 弹窗判定

    /// <summary>
    /// 只看"看过没有"，与版本号无关（任意版本都用同一个向导）。
    /// 谁把版本比较加回来，这条就会红。
    /// </summary>
    [Fact]
    public void 向导只看是否看过()
    {
        Assert.True(OnboardingCatalog.IsDue(""));
        Assert.True(OnboardingCatalog.IsDue(null));
        Assert.False(OnboardingCatalog.IsDue("1.9.5"));
        Assert.False(OnboardingCatalog.IsDue(BiliDesk.App.AppVersion));
        Assert.False(OnboardingCatalog.IsDue(OnboardingCatalog.SeenMarker));
    }

    /// <summary>
    /// 第 1 页只有一套文案（新装与老用户看到同一个界面）。
    /// 版本号只用来决定"弹不弹"（<see cref="OnboardingCatalog.IsDue"/>），不参与首屏文案；
    /// 一旦有人把岔路加回来，这条会红。
    /// </summary>
    [Fact]
    public void 第一页只有一套文案()
    {
        var page = OnboardingCatalog.Build(new FakeTarget())[0];
        Assert.Equal("welcome", page.Slug);
        Assert.Equal("欢迎", page.Eyebrow);
        Assert.Equal("欢迎使用 BiliDesk", page.Title);
        Assert.Equal(3, page.Points.Count);
        Assert.DoesNotContain(BiliDesk.App.AppVersion, page.Eyebrow);
    }

    private static OnboardingOption OptionById(OnboardingPage page, string id)
        => page.Groups.SelectMany(g => g.Options).Single(o => o.Id == id);

    // ------------------------------------------------------------ 假目标

    /// <summary>
    /// 纯内存的设置替身：默认值**逐项对齐 SettingsStore 的真实默认**
    /// （字号 110 / 画质 80 / 弹幕开 + 底衬开 + 80% + 100% / 连播开 / 关闭到托盘 / 广告跳过关）。
    /// 强调色的落库语义也照着 ThemeService 抄：空串 = 默认粉，"system" = 跟随系统。
    /// </summary>
    private sealed class FakeTarget : IOnboardingTarget
    {
        public const string DefaultAccentHex = "#FB7299";
        public const string SystemAccentHex = "#0078D4";

        /// <summary>落盘值："" = 默认，"system" = 跟随系统，其余 = "#RRGGBB"</summary>
        public string AccentValue { get; private set; } = "";

        public AppTheme ThemeMode { get; private set; } = AppTheme.System;

        public void SetThemeMode(AppTheme mode) => ThemeMode = mode;

        public bool IsAccentSystem => string.Equals(AccentValue, "system", StringComparison.OrdinalIgnoreCase);

        public string AccentHex => IsAccentSystem
            ? SystemAccentHex
            : AccentValue.Length == 0 ? DefaultAccentHex : AccentValue;

        public void SetAccent(string value) => AccentValue = value ?? "";

        public string UiFont { get; private set; } = "";

        public void SetUiFont(string stored) => UiFont = stored ?? "";

        public int UiTextScalePercent { get; private set; } = 110;

        public void SetUiTextScalePercent(int percent) => UiTextScalePercent = percent;

        public int UiScalePercent { get; private set; } = 100;

        public void SetUiScalePercent(int percent) => UiScalePercent = percent;

        /// <summary>窗口材质(真实默认纯色 / None)。</summary>
        public BackdropMaterial BackdropMaterial { get; private set; } = BackdropMaterial.None;

        public void SetBackdropMaterial(BackdropMaterial material) => BackdropMaterial = material;

        /// <summary>单窗口模式(真实默认开；false = 多窗口 / 独立播放器窗口)。</summary>
        public bool SingleWindowMode { get; private set; } = true;

        public void SetSingleWindowMode(bool value) => SingleWindowMode = value;

        public int CardColumns { get; private set; }

        public void SetCardColumns(int columns) => CardColumns = columns <= 0 ? 0 : columns;

        public int PreferredQualityQn { get; private set; } = 80;

        public void SetPreferredQuality(int qn) => PreferredQualityQn = qn;

        /// <summary>显示区域比例：向导**不该动**它，弹幕页的 Apply 必须原样带回去。</summary>
        public int DanmakuAreaPercent { get; private set; } = 25;

        /// <summary>智能屏蔽：同上，向导不该动它。</summary>
        public bool DanmakuSmartFilter { get; private set; } = true;

        public bool DanmakuEnabled { get; private set; } = true;

        public bool DanmakuPillBackground { get; private set; } = false;

        public int DanmakuOpacityPercent { get; private set; } = 80;

        public int DanmakuFontScalePercent { get; private set; } = 100;

        /// <summary>文字效果(真实默认「重墨」)。</summary>
        public DanmakuTextEffect DanmakuTextEffect { get; private set; } = DanmakuTextEffects.Default;

        public void SetDanmakuLook(bool enabled, int opacityPercent, int fontScalePercent, bool pillBackground)
        {
            DanmakuEnabled = enabled;
            DanmakuOpacityPercent = opacityPercent;
            DanmakuFontScalePercent = fontScalePercent;
            DanmakuPillBackground = pillBackground;
        }

        public void SetDanmakuTextEffect(DanmakuTextEffect effect) => DanmakuTextEffect = effect;

        public bool AutoPlayNext { get; private set; } = true;

        public void SetAutoPlayNext(bool value) => AutoPlayNext = value;

        public bool CloseToTray { get; private set; } = true;

        public void SetCloseToTray(bool value) => CloseToTray = value;

        public bool SponsorBlockEnabled { get; private set; }

        public void SetSponsorBlock(bool enabled) => SponsorBlockEnabled = enabled;

        /// <summary>相关视频(真实默认开)。</summary>
        public bool ShowRelatedVideos { get; private set; } = true;

        public void SetShowRelatedVideos(bool value) => ShowRelatedVideos = value;
    }
}
