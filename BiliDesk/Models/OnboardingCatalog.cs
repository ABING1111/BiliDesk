using BiliDesk.Helpers;

namespace BiliDesk.Models;

/// <summary>
/// 首次启动设置向导的数据与语义（16 页文案、选项、读写映射）。
///
/// 这里刻意不出现任何 UI 类型：测试工程（net10.0-windows 但不 UseWPF）要能直接跑这些逻辑。
///   预览图元（迷你窗口 / 色板 / 字号样本…）只用一个字符串 Id 指代，真正的可视化在
///   Views/Controls/OnboardingIllustrations 里按 Id 生成。
///
/// 选中态不缓存：每个选项的 IsSelected() 现读设置值。这样"从设置页重新打开向导"
///   看到的就是当前配置，而不是上次向导里点过什么。
///
/// 写操作全部经过 <see cref="IOnboardingTarget"/>，而不是直接调 Svc.* —— 好处有两条：
///   ① 单测能传一个纯内存假实现，跑测试不会改真实配置、也不会落盘；
///   ② 真实实现集中在 Services/OnboardingTarget，与设置页共用同一批 Set* 方法。
/// </summary>
public static class OnboardingCatalog
{
    /// <summary>向导页数（进度条段数、单测的页数都读它）</summary>
    public const int PageCount = 16;

    /// <summary>向导"看过了"的标记值（写进 <c>SettingsStore.OnboardingSeen</c>）。</summary>
    public const string SeenMarker = "1";

    /// <summary>
    /// 是否需要弹向导：没看过就弹，看过就不再弹 —— 与版本号无关。
    ///
    /// 只记"看过没有"：向导对任何版本都是同一份，随时可以从 设置 → 关于 → 软件 → 设置向导 重新打开。
    /// 纯函数（不碰文件、不碰设置实例），单测直接钉住。
    /// </summary>
    public static bool IsDue(string? seen) => string.IsNullOrEmpty(seen);

    /// <summary>
    /// 默认目标（真实设置）。写成工厂而不是字段：只有真的走过 Build 才解析 SettingsStore。
    /// </summary>
    public static Func<IOnboardingTarget> DefaultTargetFactory { get; set; } =
        () => Services.SvcOnboardingTarget.Instance;

    /// <summary>构建 16 页向导数据，读写绑到真实设置。</summary>
    public static IReadOnlyList<OnboardingPage> Build()
        => Build(DefaultTargetFactory());

    /// <summary>同 <see cref="Build()"/>，但读写绑到调用方给的目标实现（测试用）。</summary>
    public static IReadOnlyList<OnboardingPage> Build(IOnboardingTarget target)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        return new List<OnboardingPage>
        {
            Welcome(),
            Theme(target),
            Accent(target),
            WindowMaterial(target),
            Font(target),
            AdSkip(target),
            TextScale(target),
            UiScale(target),
            CardColumns(target),
            WindowMode(target),
            Quality(target),
            Danmaku(target),
            AutoNext(target),
            Related(target),
            CloseAction(target),
            Done(),
        };
    }

    // ------------------------------------------------------------ 1 欢迎

    /// <summary>
    /// 第 1 页。只有一套文案：新装与老用户看到完全一样的向导。
    ///   是否弹向导由 <see cref="IsDue"/> 决定，与这一页的文案无关。
    /// </summary>
    private static OnboardingPage Welcome() => new()
    {
        Slug = "welcome",
        Showcase = true,
        PreviewId = "mini-client",
        Eyebrow = "欢迎",
        Title = "欢迎使用 BiliDesk",
        Body = "更安静的 B 站桌面客户端。花半分钟调好。",
        Points = new List<string>
        {
            "原生播放器：DASH 双流、最高 4K、弹幕可调",
            "沉浸浏览：首页、动态、收藏、历史都是原生页",
            "都归你调：主题、字体、字号、画质、关闭方式",
        },
    };
    // ------------------------------------------------------------ 2 主题

    private static OnboardingPage Theme(IOnboardingTarget t) => new()
    {
        Slug = "theme",
        Eyebrow = "外观 · 主题",
        Title = "先选个亮度",
        Body = "深色看久了不累眼，浅色更清爽。跟随系统会随 Windows 的设置自动切换。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 3,
                Options = new List<OnboardingOption>
                {
                    Option("theme:system", "跟随系统", () => t.ThemeMode == AppTheme.System,
                        () => t.SetThemeMode(AppTheme.System), preview: "theme:system"),
                    Option("theme:light", "浅色", () => t.ThemeMode == AppTheme.Light,
                        () => t.SetThemeMode(AppTheme.Light), preview: "theme:light"),
                    Option("theme:dark", "深色", () => t.ThemeMode == AppTheme.Dark,
                        () => t.SetThemeMode(AppTheme.Dark), preview: "theme:dark"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 3 强调色

    /// <summary>
    /// 六个预设色 + 跟随系统。
    /// 默认色（B 站粉）落盘存空串而不是 "#FB7299"（仓库既定约定，见 SettingsViewModel.IsAccentDefault）——
    ///   以后默认色调整时，从没主动选过的用户会跟着变。
    /// 这 6 个预设色只存在于向导里；设置页仍然只有"B 站粉 / 跟随系统 / 自定义调色盘"。
    ///   在向导里选了天蓝之后，设置页会显示成"自定义 + #00AEEC"，这是预期行为。
    /// </summary>
    private static OnboardingPage Accent(IOnboardingTarget t)
    {
        var page = new OnboardingPage
        {
            Slug = "accent",
            Eyebrow = "外观 · 强调色",
            Title = "挑一个强调色",
            Body = "按钮、进度条、选中的标签和开关都会用它。也可以跟随 Windows 的强调色。",
            PreviewId = "accent-preview",
        };

        var group = new OnboardingGroup
        {
            Title = "预设",
            Layout = OnboardingLayout.Swatches,
            Columns = 7,
        };

        // 默认色：点它等于"回到默认"，所以写空串（不是写死 #FB7299）。
        group.Options.Add(Swatch("accent:default", "B 站粉", "#FB7299",
            () => !t.IsAccentSystem && HexIs(t.AccentHex, "#FB7299"),
            () => t.SetAccent(""), t));
        group.Options.Add(Swatch("accent:00AEEC", "天蓝", "#00AEEC",
            () => !t.IsAccentSystem && HexIs(t.AccentHex, "#00AEEC"), () => t.SetAccent("#00AEEC"), t));
        group.Options.Add(Swatch("accent:20B486", "青绿", "#20B486",
            () => !t.IsAccentSystem && HexIs(t.AccentHex, "#20B486"), () => t.SetAccent("#20B486"), t));
        group.Options.Add(Swatch("accent:8B6CF5", "藕紫", "#8B6CF5",
            () => !t.IsAccentSystem && HexIs(t.AccentHex, "#8B6CF5"), () => t.SetAccent("#8B6CF5"), t));
        group.Options.Add(Swatch("accent:FF8A3D", "橘橙", "#FF8A3D",
            () => !t.IsAccentSystem && HexIs(t.AccentHex, "#FF8A3D"), () => t.SetAccent("#FF8A3D"), t));
        group.Options.Add(Swatch("accent:E5484D", "朱红", "#E5484D",
            () => !t.IsAccentSystem && HexIs(t.AccentHex, "#E5484D"), () => t.SetAccent("#E5484D"), t));
        group.Options.Add(new OnboardingOption
        {
            Id = "accent:system",
            Label = "跟随系统",
            SwatchHex = "system",
            SelectedProbe = () => t.IsAccentSystem,
            ApplyAction = () => t.SetAccent("system"),
        });

        page.Groups.Add(group);
        return page;
    }

    private static OnboardingOption Swatch(string id, string label, string hex,
        Func<bool> selected, Action apply, IOnboardingTarget t) => new()
    {
        Id = id,
        Label = label,
        SwatchHex = hex,
        SelectedProbe = selected,
        ApplyAction = apply,
    };

    private static bool HexIs(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------ 4 窗口材质

    /// <summary>
    /// 三档：纯色（不取壁纸色）/ 云母 / 云母 Alt。
    /// 选项只读写 BackdropMaterial；亚克力已从产品移除，不在这里重新引入。
    /// 选中后立刻作用于主窗口、播放器与向导本身（FluentWindow 统一响应 AcrylicChanged）。
    /// </summary>
    private static OnboardingPage WindowMaterial(IOnboardingTarget t) => new()
    {
        Slug = "material",
        Eyebrow = "外观 · 窗口材质",
        Title = "给窗口染上壁纸色",
        Body = "云母会取桌面壁纸的色调给窗口上色，不会透出后面的窗口；纯色则保持主题底色。选完立刻生效，实际色调随壁纸变化。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 3,
                Options = new List<OnboardingOption>
                {
                    Option("material:none", "纯色", () => t.BackdropMaterial == BackdropMaterial.None,
                        () => t.SetBackdropMaterial(BackdropMaterial.None),
                        note: "沿用主题底色", preview: "material:none"),
                    Option("material:mica", "云母", () => t.BackdropMaterial == BackdropMaterial.Mica,
                        () => t.SetBackdropMaterial(BackdropMaterial.Mica),
                        note: "壁纸色调更明显", preview: "material:mica"),
                    Option("material:mica-alt", "云母 Alt", () => t.BackdropMaterial == BackdropMaterial.MicaAlt,
                        () => t.SetBackdropMaterial(BackdropMaterial.MicaAlt),
                        note: "色调更淡、更平", preview: "material:mica-alt"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 5 字体

    private static OnboardingPage Font(IOnboardingTarget t) => new()
    {
        Slug = "font",
        Eyebrow = "外观 · 字体",
        Title = "界面用哪种字",
        // 精简便携版不嵌内置字体: 默认即系统字体, 文案不再提「抖音美好体」。
        Body = UiFont.HasBuiltinFonts
            ? "默认字体更圆润耐看，系统字体更紧凑。只影响客户端自己的界面，不改变视频与评论里的字。"
            : "使用系统自带的微软雅黑；只影响客户端自己的界面，不改变视频与评论里的字。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 2,
                Options = new List<OnboardingOption>
                {
                    Option("font:default", UiFont.HasBuiltinFonts ? "默认（抖音美好体）" : "默认（系统字体）",
                        () => string.IsNullOrEmpty(t.UiFont),
                        () => t.SetUiFont(""), preview: "font:default"),
                    Option("font:system", "系统字体（微软雅黑）",
                        () => !string.IsNullOrEmpty(t.UiFont),
                        () => t.SetUiFont("Microsoft YaHei UI"), preview: "font:system"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 6 广告跳过

    /// <summary>
    /// 选项名直接说结果（自动跳过 / 原样播放），不写「开启 / 关闭」——
    /// 后者要读完标题才知道开的是什么，预览上也看不出两条进度条哪条更好。
    /// 实际行为：仅跳过 sponsor 类别的赞助片段，可撤回；类别固定传 sponsor（见 OnboardingTarget）。
    /// </summary>
    private static OnboardingPage AdSkip(IOnboardingTarget t) => new()
    {
        Slug = "adskip",
        Eyebrow = "播放 · 广告跳过",
        Title = "广告片段，自动跳过吗？",
        Body = "开启后，网友标注的广告片段会在开始时直接跳到结尾，左上角提示里可以立即「撤回」。会向社区标注服务发送视频编号，不含账号信息。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 2,
                Options = new List<OnboardingOption>
                {
                    Option("skip:on", "自动跳过", () => t.SponsorBlockEnabled,
                        () => t.SetSponsorBlock(true), note: "直接跳到结尾", preview: "skip:on"),
                    Option("skip:off", "原样播放", () => !t.SponsorBlockEnabled,
                        () => t.SetSponsorBlock(false), note: "广告照常播放", preview: "skip:off"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 7 界面字号

    private static OnboardingPage TextScale(IOnboardingTarget t)
    {
        var group = new OnboardingGroup { Layout = OnboardingLayout.Rows };
        foreach (var (percent, label, preview) in new[]
                 {
                     (90, "紧凑 90%", "text:0.9"),
                     (100, "标准 100%", "text:1.0"),
                     (110, "大 110%", "text:1.1"),
                     (120, "更大 120%", "text:1.2"),
                     (130, "超大 130%", "text:1.3"),
                 })
        {
            var value = percent;
            group.Options.Add(Option("text:" + value, label,
                () => t.UiTextScalePercent == value,
                () => t.SetUiTextScalePercent(value), preview: preview));
        }

        return new OnboardingPage
        {
            Slug = "textscale",
            Eyebrow = "外观 · 字号",
            Title = "界面文字大一点",
            Body = "只放大文字，卡片和间距不动，所以一屏看到的条目数不变。设置页里还能细调行距。",
            Groups = new List<OnboardingGroup> { group },
        };
    }

    // ------------------------------------------------------------ 8 页面缩放

    private static OnboardingPage UiScale(IOnboardingTarget t)
    {
        var group = new OnboardingGroup { Layout = OnboardingLayout.Rows };
        foreach (var (percent, label, preview) in new[]
                 {
                     (80, "80 · 看得更多", "scale:0.8"),
                     (100, "100 · 默认", "scale:1.0"),
                     (110, "110", "scale:1.1"),
                     (125, "125", "scale:1.25"),
                     (150, "150 · 字最大", "scale:1.5"),
                 })
        {
            var value = percent;
            group.Options.Add(Option("uiscale:" + value, label,
                () => t.UiScalePercent == value,
                () => t.SetUiScalePercent(value), preview: preview));
        }

        return new OnboardingPage
        {
            Slug = "uiscale",
            Eyebrow = "外观 · 页面缩放",
            Title = "整窗放大",
            Body = "按比例放大整个界面，一屏能看到的条目会变少。看视频时也可以只放大右侧信息栏。",
            Groups = new List<OnboardingGroup> { group },
        };
    }

    // ------------------------------------------------------------ 9 卡片列数

    private static OnboardingPage CardColumns(IOnboardingTarget t)
    {
        var group = new OnboardingGroup { Layout = OnboardingLayout.Rows };
        foreach (var (columns, label) in new[]
                 {
                     (0, "自动 · 随窗口变化"),
                     (3, "3 个"),
                     (4, "4 个"),
                     (5, "5 个"),
                     (6, "6 个"),
                 })
        {
            var value = columns;
            group.Options.Add(Option("grid:" + value, label,
                () => t.CardColumns == value,
                () => t.SetCardColumns(value), preview: "grid:" + value));
        }

        return new OnboardingPage
        {
            Slug = "columns",
            Eyebrow = "首页 · 卡片",
            Title = "每行放几个视频",
            Body = "自动会随窗口宽度变化；固定数量时，窗口变宽也至少放这么多。",
            Groups = new List<OnboardingGroup> { group },
        };
    }

    // ------------------------------------------------------------ 10 窗口模式

    /// <summary>
    /// 单窗口 / 多窗口。「多窗口」= 另开独立播放器窗口（主窗口 + 播放器两个顶层窗口），
    /// **不是**同时播放多条：应用同一时刻只有一路播放会话（PlayerService 的既有契约）。
    /// 写入走 SingleWindowMode：true = 单窗口（默认），false = 多窗口；切换从下一次起播生效，
    /// 已在播放的视频不受影响（设置页的 SingleWindowModeHint 也是同一句承诺）。
    /// </summary>
    private static OnboardingPage WindowMode(IOnboardingTarget t) => new()
    {
        Slug = "windowmode",
        Eyebrow = "播放 · 窗口模式",
        Title = "视频在哪儿播？",
        Body = "单窗口把视频嵌进主窗口播放，不额外弹窗；多窗口会另开一个播放器窗口，主窗口可以继续浏览。仍然一次只播一条，切换从下次打开视频时生效。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 2,
                Options = new List<OnboardingOption>
                {
                    Option("windowmode:single", "单窗口", () => t.SingleWindowMode,
                        () => t.SetSingleWindowMode(true), note: "嵌在主窗口里", preview: "windowmode:single"),
                    Option("windowmode:multi", "多窗口", () => !t.SingleWindowMode,
                        () => t.SetSingleWindowMode(false), note: "另开独立窗口", preview: "windowmode:multi"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 11 默认画质

    private static OnboardingPage Quality(IOnboardingTarget t) => new()
    {
        Slug = "quality",
        Eyebrow = "播放 · 画质",
        Title = "默认画质",
        Body = "每次起播都用这一档；该档不存在或没有权限时自动降到可用的下一档。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 4,
                Options = new List<OnboardingOption>
                {
                    Option("quality:auto", "自动", () => t.PreferredQualityQn == 0,
                        () => t.SetPreferredQuality(0), preview: "quality:自动/最高可用"),
                    Option("quality:116", "1080P 60帧", () => t.PreferredQualityQn == 116,
                        () => t.SetPreferredQuality(116), preview: "quality:1080P/60 帧"),
                    Option("quality:112", "1080P 高码率", () => t.PreferredQualityQn == 112,
                        () => t.SetPreferredQuality(112), preview: "quality:1080P/高码率"),
                    Option("quality:80", "1080P", () => t.PreferredQualityQn == 80,
                        () => t.SetPreferredQuality(80), preview: "quality:1080P/标准"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 12 弹幕

    /// <summary>
    /// 弹幕页五组：显示 / 胶囊底衬 / 不透明度 / 字号 / 弹幕描边(重墨 · 描边 · 45°投影 · 关)。
    /// 每次 Apply 只改自己那一项，另外几项从目标现读 —— 否则"调字号"会顺手把底衬关掉。
    /// 真实实现里 UpdateDanmakuSettings 的必填位置参数（区域比例、智能屏蔽）也取当前值，
    ///   不能传常量把用户在设置页调好的值覆盖掉。
    /// </summary>
    private static OnboardingPage Danmaku(IOnboardingTarget t) => new()
    {
        Slug = "danmaku",
        Eyebrow = "播放 · 弹幕",
        Title = "弹幕怎么显示",
        Body = "这一页的五项都会立刻生效，播放中的弹幕也跟着变。更多外观细调在设置里。",
        // 内容最多的一页（活预览 + 五组选项），用紧凑排版才塞得进 960×640（见 OnboardingPageRenderer）
        Compact = true,
        // 预览图元要跟着这几项实时变（含第 5 段「文字效果」: 重墨/描边/45°投影/关 四档）:
        //   把当前五个值编进 Id，渲染器按值画。选中态本来就是现读设置，点完会重建当前页，
        //   所以这里取到的就是刚点下去的最新值。
        PreviewId = "danmaku:" + (t.DanmakuEnabled ? "1" : "0")
            + "," + (t.DanmakuPillBackground ? "1" : "0")
            + "," + t.DanmakuOpacityPercent
            + "," + t.DanmakuFontScalePercent
            + "," + (int)t.DanmakuTextEffect,
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Title = "显示弹幕",
                Layout = OnboardingLayout.Chips,
                Options = new List<OnboardingOption>
                {
                    Option("danmaku:on", "开", () => t.DanmakuEnabled,
                        () => t.SetDanmakuLook(true, t.DanmakuOpacityPercent, t.DanmakuFontScalePercent, t.DanmakuPillBackground)),
                    Option("danmaku:off", "关", () => !t.DanmakuEnabled,
                        () => t.SetDanmakuLook(false, t.DanmakuOpacityPercent, t.DanmakuFontScalePercent, t.DanmakuPillBackground)),
                },
            },
            new()
            {
                Title = "胶囊底衬",
                Note = "半透明圆角底衬，压在亮画面上也看得清",
                Layout = OnboardingLayout.Chips,
                Options = new List<OnboardingOption>
                {
                    Option("pill:on", "开", () => t.DanmakuPillBackground,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, t.DanmakuOpacityPercent, t.DanmakuFontScalePercent, true)),
                    Option("pill:off", "关", () => !t.DanmakuPillBackground,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, t.DanmakuOpacityPercent, t.DanmakuFontScalePercent, false)),
                },
            },
            new()
            {
                Title = "不透明度",
                Layout = OnboardingLayout.Chips,
                Options = new List<OnboardingOption>
                {
                    Option("opacity:60", "60%", () => t.DanmakuOpacityPercent == 60,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, 60, t.DanmakuFontScalePercent, t.DanmakuPillBackground)),
                    Option("opacity:80", "80%", () => t.DanmakuOpacityPercent == 80,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, 80, t.DanmakuFontScalePercent, t.DanmakuPillBackground)),
                    Option("opacity:100", "100%", () => t.DanmakuOpacityPercent == 100,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, 100, t.DanmakuFontScalePercent, t.DanmakuPillBackground)),
                },
            },
            new()
            {
                Title = "字号",
                Layout = OnboardingLayout.Chips,
                Options = new List<OnboardingOption>
                {
                    Option("dfont:90", "90%", () => t.DanmakuFontScalePercent == 90,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, t.DanmakuOpacityPercent, 90, t.DanmakuPillBackground)),
                    Option("dfont:100", "100%", () => t.DanmakuFontScalePercent == 100,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, t.DanmakuOpacityPercent, 100, t.DanmakuPillBackground)),
                    Option("dfont:120", "120%", () => t.DanmakuFontScalePercent == 120,
                        () => t.SetDanmakuLook(t.DanmakuEnabled, t.DanmakuOpacityPercent, 120, t.DanmakuPillBackground)),
                },
            },
            new()
            {
                Title = "弹幕描边",
                Layout = OnboardingLayout.Chips,
                Options = new List<OnboardingOption>
                {
                    Option("effect:heavy", DanmakuTextEffects.Labels[(int)DanmakuTextEffect.HeavyInk],
                        () => t.DanmakuTextEffect == DanmakuTextEffect.HeavyInk,
                        () => t.SetDanmakuTextEffect(DanmakuTextEffect.HeavyInk)),
                    Option("effect:outline", DanmakuTextEffects.Labels[(int)DanmakuTextEffect.Outline],
                        () => t.DanmakuTextEffect == DanmakuTextEffect.Outline,
                        () => t.SetDanmakuTextEffect(DanmakuTextEffect.Outline)),
                    Option("effect:shadow", DanmakuTextEffects.Labels[(int)DanmakuTextEffect.Shadow45],
                        () => t.DanmakuTextEffect == DanmakuTextEffect.Shadow45,
                        () => t.SetDanmakuTextEffect(DanmakuTextEffect.Shadow45)),
                    Option("effect:off", DanmakuTextEffects.Labels[(int)DanmakuTextEffect.Off],
                        () => t.DanmakuTextEffect == DanmakuTextEffect.Off,
                        () => t.SetDanmakuTextEffect(DanmakuTextEffect.Off)),
                },
            },
        },
    };

    // ------------------------------------------------------------ 13 自动连播

    private static OnboardingPage AutoNext(IOnboardingTarget t) => new()
    {
        Slug = "autonext",
        Eyebrow = "播放 · 连播",
        Title = "播完自动下一个",
        Body = "一条视频播完自动接上相关推荐里的下一条；关掉就停在结尾页，自己挑。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 2,
                Options = new List<OnboardingOption>
                {
                    Option("next:on", "自动连播", () => t.AutoPlayNext,
                        () => t.SetAutoPlayNext(true), preview: "next:on"),
                    Option("next:off", "停在结尾", () => !t.AutoPlayNext,
                        () => t.SetAutoPlayNext(false), preview: "next:off"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 14 相关视频

    /// <summary>
    /// 打开视频时右侧信息栏是否列出相关推荐。
    /// 真实默认是开（<c>ShowRelatedVideos = true</c>）。
    /// 这个开关在设置页「播放」里有同一项，改完对已经打开的播放器立刻生效
    ///   （SettingsStore.SetShowRelatedVideos 会广播 RelatedVideosChanged）。
    /// 关闭只会收起信息栏里的推荐列表（简介随之整段展开），**不会加宽视频播放区** ——
    ///   播放区与信息栏的宽度是固定的，文案与预览都不能承诺"播放区更宽"。
    /// </summary>
    private static OnboardingPage Related(IOnboardingTarget t) => new()
    {
        Slug = "related",
        Eyebrow = "播放 · 相关视频",
        Title = "要不要显示相关视频",
        Body = "打开视频时，右侧信息栏会在简介下方列出相关推荐，可以接着往下看；关掉后不再加载和显示这块内容，信息栏更清爽，视频播放区大小不变。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 2,
                Options = new List<OnboardingOption>
                {
                    Option("related:on", "显示", () => t.ShowRelatedVideos,
                        () => t.SetShowRelatedVideos(true), note: "右侧推荐列表", preview: "related:on"),
                    Option("related:off", "隐藏", () => !t.ShowRelatedVideos,
                        () => t.SetShowRelatedVideos(false), note: "信息栏更清爽", preview: "related:off"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 15 关闭方式

    private static OnboardingPage CloseAction(IOnboardingTarget t) => new()
    {
        Slug = "close",
        Eyebrow = "窗口 · 关闭",
        Title = "点关闭按钮时",
        Body = "最小化到托盘可以继续在后台收动态通知；直接退出会完全关掉客户端。",
        Groups = new List<OnboardingGroup>
        {
            new()
            {
                Columns = 2,
                Options = new List<OnboardingOption>
                {
                    Option("close:tray", "最小化到托盘", () => t.CloseToTray,
                        () => t.SetCloseToTray(true), preview: "close:tray"),
                    Option("close:exit", "直接退出", () => !t.CloseToTray,
                        () => t.SetCloseToTray(false), preview: "close:exit"),
                },
            },
        },
    };

    // ------------------------------------------------------------ 16 完成

    /// <summary>
    /// 末页：纯文字居中的收尾页（标语 + 说明 + 三枚已保存标记），不放示意图。
    /// 「开始使用」= 关闭窗口 = 完成（写"已看过"），不跳转设置页。
    /// </summary>
    private static OnboardingPage Done() => new()
    {
        Slug = "done",
        Showcase = true,
        Eyebrow = "准备就绪",
        Title = "一切就绪，正片开场",
        Body = "偏好已经保存，之后想微调，随时回「设置」。",
    };

    // ------------------------------------------------------------ 小工具

    private static OnboardingOption Option(string id, string label, Func<bool> selected, Action apply,
        string? note = null, string? preview = null) => new()
    {
        Id = id,
        Label = label,
        Note = note,
        PreviewId = preview,
        SelectedProbe = selected,
        ApplyAction = apply,
    };
}

/// <summary>一页向导。</summary>
public sealed class OnboardingPage
{
    /// <summary>稳定标识（"welcome" / "theme" / …）；进度条、测试与预览图元按它取。</summary>
    public string Slug { get; init; } = "";

    /// <summary>标题上方的小标签（"外观 · 主题" / "欢迎" / "1.9.6 · 焕新"）</summary>
    public string Eyebrow { get; init; } = "";
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";

    /// <summary>展示式布局（欢迎 / 完成）：欢迎页是左文案 + 右示意图；完成页是纯文字居中，没有选项组。</summary>
    public bool Showcase { get; init; }

    /// <summary>要点列表（只用于欢迎页）。</summary>
    public List<string> Points { get; init; } = new();

    /// <summary>右侧 / 页面级的预览图元 Id（见 Views/Controls/OnboardingIllustrations.Build）。</summary>
    public string? PreviewId { get; init; }

    /// <summary>选项组：单选页一组，弹幕页五组。</summary>
    public List<OnboardingGroup> Groups { get; init; } = new();

    /// <summary>
    /// 紧凑排版：内容较多的页（目前只有弹幕页：活预览 + 五组选项）收紧组间距与胶囊高度，
    /// 保证 960×640 的画布一屏放得下（见 OnboardingPageRenderer）。
    /// </summary>
    public bool Compact { get; init; }
}

/// <summary>一组选项（标题 + 可选说明 + 布局形态）。</summary>
public sealed class OnboardingGroup
{
    public string? Title { get; init; }
    public string? Note { get; init; }
    public OnboardingLayout Layout { get; init; } = OnboardingLayout.Cards;

    /// <summary>卡片网格的列数（Layout = Cards 时有效）。</summary>
    public int Columns { get; init; } = 2;

    public List<OnboardingOption> Options { get; init; } = new();
}

/// <summary>选项组的四种形态。</summary>
public enum OnboardingLayout
{
    /// <summary>卡片网格（主题 / 字体 / 广告跳过 / 画质 / 连播 / 关闭）。</summary>
    Cards,

    /// <summary>色板行：圆点 + 下方标签，不加卡片外框（强调色）。</summary>
    Swatches,

    /// <summary>竖排行：[预览] [标签] [选中圈]（字号 / 缩放 / 列数）。</summary>
    Rows,

    /// <summary>小胶囊（弹幕页五组）。</summary>
    Chips,
}

/// <summary>
/// 一个可选项。
/// Apply / IsSelected 都是委托：选中态现读真实设置（不缓存），写操作绑定到目标实现。
/// </summary>
public sealed class OnboardingOption
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Note { get; init; }

    /// <summary>色板项的色值（"#RRGGBB" 或 "system"）；非色板项为 null。</summary>
    public string? SwatchHex { get; init; }

    /// <summary>预览图元 Id（卡片 / 竖排行有预览，chip 没有）。</summary>
    public string? PreviewId { get; init; }

    /// <summary>当前是否选中（读真实设置）。</summary>
    public Func<bool>? SelectedProbe { get; init; }

    /// <summary>点它时写入的设置值。</summary>
    public Action? ApplyAction { get; init; }

    public bool IsSelected() => SelectedProbe?.Invoke() ?? false;

    public void Apply() => ApplyAction?.Invoke();
}

/// <summary>
/// 向导读写设置的抽象。
///
/// 为什么不让 OnboardingCatalog 直接调 Svc.Settings / Svc.Theme：
///   ① 单测（BiliDesk.Tests）不引用 WPF，也不该落盘、不该改用户真实配置；
///   ② 17 个选项各自要读一个值写一个值，集中在这里比散落在 Build 里更好核对。
///   真实实现见 Services/OnboardingTarget.cs。
/// </summary>
public interface IOnboardingTarget
{
    AppTheme ThemeMode { get; }
    void SetThemeMode(AppTheme mode);

    /// <summary>当前生效的强调色（"#RRGGBB"，跟随系统时是系统色的十六进制）。</summary>
    string AccentHex { get; }

    /// <summary>强调色是否处于"跟随系统"。</summary>
    bool IsAccentSystem { get; }

    /// <summary>写强调色："" = 默认粉，"system" = 跟随系统。</summary>
    void SetAccent(string value);

    string UiFont { get; }
    void SetUiFont(string stored);

    int UiTextScalePercent { get; }
    void SetUiTextScalePercent(int percent);

    int UiScalePercent { get; }
    void SetUiScalePercent(int percent);

    /// <summary>窗口背景材质：纯色(None) / 云母 / 云母 Alt。</summary>
    BackdropMaterial BackdropMaterial { get; }
    void SetBackdropMaterial(BackdropMaterial material);

    /// <summary>单窗口模式（默认 true）；false = 多窗口（独立播放器窗口）。</summary>
    bool SingleWindowMode { get; }
    void SetSingleWindowMode(bool value);

    int CardColumns { get; }
    void SetCardColumns(int columns);

    int PreferredQualityQn { get; }
    void SetPreferredQuality(int qn);

    bool DanmakuEnabled { get; }
    bool DanmakuPillBackground { get; }
    int DanmakuOpacityPercent { get; }
    int DanmakuFontScalePercent { get; }

    /// <summary>弹幕文字效果：重墨 / 描边 / 45°投影 / 关（默认重墨）。</summary>
    DanmakuTextEffect DanmakuTextEffect { get; }

    /// <summary>一次写入弹幕外观四项；区域比例与智能屏蔽等其余项保持不变。</summary>
    void SetDanmakuLook(bool enabled, int opacityPercent, int fontScalePercent, bool pillBackground);

    /// <summary>只改弹幕文字效果这一项；其余弹幕外观与区域比例等保持当前值不变。</summary>
    void SetDanmakuTextEffect(DanmakuTextEffect effect);

    bool AutoPlayNext { get; }
    void SetAutoPlayNext(bool value);

    bool CloseToTray { get; }
    void SetCloseToTray(bool value);

    bool SponsorBlockEnabled { get; }
    void SetSponsorBlock(bool enabled);

    bool ShowRelatedVideos { get; }
    void SetShowRelatedVideos(bool value);
}
