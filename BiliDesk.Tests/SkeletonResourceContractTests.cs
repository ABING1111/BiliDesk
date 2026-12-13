using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 骨架屏(2026-12-13)的 **XAML 文本契约**测试。
///
/// 这套功能里有一批约束是"写错了不会报错、只会静默失效"的:
///   · 笔刷键只加在浅色里, 深色主题下 DynamicResource 查不到键 → **不报错**, 回落成透明,
///     于是深色模式骨架整个消失;
///   · 骨架笔刷被塞进 ThemeService 的材质覆盖表 → 亚克力下骨架块被染成半透明, 和卡片糊在一起;
///   · 骨架里写死 FontSize 字面量 → 不跟字号缩放走(项目里字号必须走 FsN 动态资源);
///   · x:Class 与文件名不一致 → 编译能过, 但 FindResource / 反射找不到对应类型。
/// 这些都没有运行时异常, 只能靠把 XAML 当文本对一遍。
/// </summary>
public class SkeletonResourceContractTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    /// <summary>骨架相关的三个笔刷键(见 Themes/Colors.Light.xaml)。</summary>
    private static readonly string[] SkeletonBrushKeys =
    {
        "SkeletonBaseBrush",
        "SkeletonStrongBrush",
        "SkeletonCardBackgroundBrush",
    };

    private static string ReadTheme(string file)
        => File.ReadAllText(Path.Combine(RepoRoot, "BiliDesk", "Themes", file));

    /// <summary>全部 XAML(排除 bin/obj)的文本内容。</summary>
    private static IEnumerable<(string Path, string Name, string Text)> AllXaml()
    {
        var dir = Path.Combine(RepoRoot, "BiliDesk");
        foreach (var f in Directory.EnumerateFiles(dir, "*.xaml", SearchOption.AllDirectories))
        {
            if (f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) ||
                f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
                continue;
            yield return (f, Path.GetFileName(f), File.ReadAllText(f));
        }
    }

    /// <summary>骨架自己的那几个 XAML(Skeleton*.xaml)。</summary>
    private static IEnumerable<(string Path, string Name, string Text)> SkeletonXaml()
        => AllXaml().Where(x => x.Name.StartsWith("Skeleton", StringComparison.Ordinal));

    // ------------------------------------------------------------ 笔刷键

    [Fact]
    public void 三个骨架笔刷在浅色与深色里都定义了()
    {
        // ★ 这是本套最容易漏的一处: 只往 Colors.Light.xaml 里加键, 深色主题下
        //   {DynamicResource SkeletonBaseBrush} 查不到 → WPF 静默回落成透明,
        //   骨架在深色模式下**整个消失**, 而且没有任何警告。
        var light = ReadTheme("Colors.Light.xaml");
        var dark = ReadTheme("Colors.Dark.xaml");

        foreach (var key in SkeletonBrushKeys)
        {
            Assert.True(light.Contains($"x:Key=\"{key}\""), $"浅色色板缺少 {key}");
            Assert.True(dark.Contains($"x:Key=\"{key}\""), $"深色色板缺少 {key}");
        }
    }

    [Fact]
    public void 骨架笔刷不参与材质覆盖()
    {
        // ★ 理由同 PlaceholderBrush: 骨架块是"内容还没来"的占位, 它必须保持一个中性的灰度。
        //   一旦被亚克力/云母的覆盖色染上, 它就会和底下的真实卡片糊成一片, 反而看不出在加载。
        var theme = File.ReadAllText(Path.Combine(RepoRoot, "BiliDesk", "Helpers", "ThemeService.cs"));
        var surfaceKeys = ExtractSurfaceKeys(theme);
        Assert.NotEmpty(surfaceKeys);

        foreach (var key in SkeletonBrushKeys)
            Assert.DoesNotContain(key, surfaceKeys);
    }

    /// <summary>把 ThemeService 里 SurfaceKeys 那个字符串数组的内容抠出来。</summary>
    private static List<string> ExtractSurfaceKeys(string source)
    {
        var m = Regex.Match(source, @"SurfaceKeys\s*=\s*\{(?<body>[^}]*)\}");
        Assert.True(m.Success, "没在 ThemeService 里找到 SurfaceKeys 数组");
        return Regex.Matches(m.Groups["body"].Value, "\"(?<k>[A-Za-z]+Brush)\"")
                    .Select(x => x.Groups["k"].Value)
                    .ToList();
    }

    // ------------------------------------------------------------ 骨架 XAML 自身

    [Fact]
    public void 每个骨架XAML的类名与文件名一致()
    {
        var all = SkeletonXaml().ToList();
        Assert.NotEmpty(all);

        foreach (var (_, name, text) in all)
        {
            var expected = "BiliDesk.Views.Controls." + Path.GetFileNameWithoutExtension(name);
            var m = Regex.Match(text, @"x:Class=""(?<c>[^""]+)""");
            Assert.True(m.Success, $"{name} 没有 x:Class");
            Assert.Equal(expected, m.Groups["c"].Value);
        }
    }

    [Fact]
    public void 骨架XAML里不写字号字面量()
    {
        // ★ 项目约定: 字号一律走 {DynamicResource FsN}, 由 UiTextScale 在运行时写值。
        //   骨架里其实不该有文字, 但一旦有人往里加"加载中…", 写死的 FontSize 就不会跟着缩放。
        foreach (var (_, name, text) in SkeletonXaml())
            Assert.False(Regex.IsMatch(text, @"\bFontSize\s*=\s*"""), $"{name} 里出现了 FontSize 字面量");
    }

    [Fact]
    public void 骨架XAML里不含文字节点()
    {
        // ★ 骨架屏的意义是"还没有内容", 往占位块里写"加载中…"会把灰度版式变成一块真的提示条,
        //   既挡住了它本来要模拟的布局, 又和页面自己的文案重复。
        foreach (var (_, name, text) in SkeletonXaml())
            Assert.False(Regex.IsMatch(text, @"<TextBlock\b"), $"{name} 里出现了 TextBlock");
    }

    [Fact]
    public void 骨架宿主被页面引用()
    {
        // SkeletonHost 是唯一的入口控件; 一个页面都没引用它说明接线漏了。
        var referenced = AllXaml().Count(x => x.Text.Contains("SkeletonHost", StringComparison.Ordinal));
        Assert.True(referenced >= 10, $"只有 {referenced} 个 XAML 引用了 SkeletonHost, 接线看起来漏了");
    }

    /// <summary>
    /// ★★★ 回归(2026-12-13): 页面里**不能**直接给 SkeletonHost 写 Height。
    ///
    /// 显隐开关是内层 RootLayer(见 SkeletonHost.xaml 的说明), 外层的 Height 与显隐无关 ——
    /// 于是骨架收起后那块高度仍然占着。踩到的具体症状: 我的页「收藏夹」在标题与卡片之间
    /// 空出近 300px, 卡片被顶到窗口最底下。
    /// 流内要定高请用 FillHeight(它落在 RootLayer 上)。
    /// </summary>
    [Fact]
    public void 页面不给骨架宿主直接写Height()
    {
        var offenders = new List<string>();
        foreach (var (path, name, text) in AllXaml())
        {
            // 抓 <controls:SkeletonHost ... /> 整段(可能跨行)
            foreach (Match m in Regex.Matches(text, @"<controls:SkeletonHost\b[^>]*/?>", RegexOptions.Singleline))
            {
                if (Regex.IsMatch(m.Value, @"(?<!Fill)\bHeight\s*="))
                    offenders.Add(name);
            }
        }

        Assert.True(offenders.Count == 0,
            "这些 XAML 给 SkeletonHost 写了 Height(收起后会留空白, 请改用 FillHeight): " +
            string.Join(", ", offenders));
    }

    [Fact]
    public void 骨架动效三档在设置页有入口()
    {
        var tabs = File.ReadAllText(Path.Combine(
            RepoRoot, "BiliDesk", "Views", "Pages", "Settings", "SettingsTabs.xaml"));
        Assert.Contains("骨架屏动效", tabs);
        Assert.Contains("IsSkeletonMotionFollowSystem", tabs);
        Assert.Contains("IsSkeletonMotionAlways", tabs);
        Assert.Contains("IsSkeletonMotionNever", tabs);
    }

    /// <summary>
    /// ★★★ 回归(2026-12-14): 动态页必须同时保留**整页骨架**与**内容区局部骨架**两层。
    ///
    /// 用户报"选 UP 主时画面突然空白一下再刷新"的根因是这两件事被合并成了一个判据:
    /// 切选择的 reset 分支先清空集合再请求, 于是"内容为 0"同时成立 ⇒ 整页骨架 + 主体整块
    /// Collapsed。修法是把两者拆开(ShowSkeleton 只管首屏 / ShowFeedSwitching 管换内容),
    /// 所以这里钉住: 两个绑定都要在, 谁被删掉或合并回去, 这条立刻红。
    /// </summary>
    [Fact]
    public void 动态页同时有整页骨架与内容区局部骨架()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot, "BiliDesk", "Views", "Pages", "FollowPage.xaml"));

        Assert.Contains("IsActive=\"{Binding ShowSkeleton}\"", text);
        Assert.Contains("IsActive=\"{Binding ShowFeedSwitching}\"", text);
        // 局部骨架的版式必须跟着排版走, 否则卡片墙会被铺成列表行
        Assert.Contains("Kind=\"{Binding FeedSkeletonKind}\"", text);
        // 主体(左栏 + 右栏)仍由"整页"判据控制 —— 它现在只在首屏为真
        Assert.Contains("Visibility=\"{Binding ShowFullLoading, Converter={StaticResource InvBoolToVis}}\"", text);
    }

    /// <summary>
    /// ★★★ 回归(2026-12-14): 动态卡的骨架必须与 DynamicCard **同构**。
    ///
    /// 用户报"骨架屏与动态卡的实际位置不符, 加载出来很割裂": 上一轮的局部骨架借的是通用
    /// SkeletonKind.ListRow(头像 + 三条线, 高 84), 而真实动态卡是"卡片外壳 + 整宽 16:9 封面"
    /// 的高卡(300~500)。两者一屏能铺的数量差五六倍, 骨架消失瞬间高度骤变。
    ///
    /// ★ 这里做**双向**断言(真实卡与骨架卡各自都要有那几条度量): 任何一边改了度量,
    ///   这条立刻红, 逼着两边一起改 —— 只查一边的话, 改 DynamicCard 的 Padding 时
    ///   骨架会静默偏几个像素, 那种偏差没人会在代码评审里发现, 只会在真机上"看着别扭"。
    /// </summary>
    [Fact]
    public void 动态卡骨架与真实动态卡度量一致()
    {
        var real = File.ReadAllText(Path.Combine(
            RepoRoot, "BiliDesk", "Views", "Controls", "DynamicCard.xaml"));
        var skeleton = File.ReadAllText(Path.Combine(
            RepoRoot, "BiliDesk", "Views", "Controls", "SkeletonDynamicCard.xaml"));

        // 外壳的四个度量 + 操作栏的上间距: 它们决定"灰卡落在哪、多宽、多高"
        foreach (var token in new[]
        {
            "MaxWidth=\"720\"",
            "CornerRadius=\"12\"",
            "Padding=\"18,16\"",
            "Margin=\"0,0,0,12\"",
            "Margin=\"0,14,0,0\"",
        })
        {
            Assert.True(real.Contains(token, StringComparison.Ordinal),
                $"DynamicCard.xaml 里找不到 {token} —— 真实卡的度量变了, 请同步更新本测试与骨架");
            Assert.True(skeleton.Contains(token, StringComparison.Ordinal),
                $"SkeletonDynamicCard.xaml 里找不到 {token} —— 骨架与真实动态卡的版式对不上");
        }

        // 封面必须按 16:9 随宽度算(与 DynamicCard.FitVideoHost 的 min(w*9/16, 405) 同一式),
        // 不许写死高度: 右栏宽度随窗口变, 写死的封面高在宽屏下会把整张灰卡压扁。
        Assert.Contains("AspectRatioDecorator", skeleton);
        Assert.Contains("MaxHeight=\"405\"", skeleton);

        // 外壳底色必须走主题笔刷(深色/亚克力下才跟着变), 不许写死颜色
        Assert.Contains("SkeletonCardShellStyle", skeleton);
    }

    /// <summary>
    /// ★★★ 回归(2026-12-14): 动态页的局部骨架**不许**退回通用的列表行版式。
    ///
    /// FollowViewModel 依赖一堆 Svc.* 静态单例, 没法直接 new 出来断言属性值,
    /// 所以这里对源码做文本断言 —— 与上面几条"把 XAML 当文本对一遍"是同一个思路。
    /// </summary>
    [Fact]
    public void 动态页局部骨架不复用列表行版式()
    {
        var vm = File.ReadAllText(Path.Combine(
            RepoRoot, "BiliDesk", "ViewModels", "FollowViewModel.cs"));

        // ★ 只抓 FeedSkeletonKind 那一行: 文件里的注释会提到 ListRow(讲历史原因),
        //   整文件 Contains 会被自己的注释绊倒。
        var kindLine = Regex.Match(vm, @"FeedSkeletonKind\s*=>[^;]+;");
        Assert.True(kindLine.Success, "FollowViewModel 里找不到 FeedSkeletonKind 的表达式");
        Assert.Contains("SkeletonKind.DynamicCard", kindLine.Value);
        Assert.False(kindLine.Value.Contains("SkeletonKind.ListRow", StringComparison.Ordinal),
            "FeedSkeletonKind 又用回 SkeletonKind.ListRow 了 —— 动态卡骨架必须是 DynamicCard 版式");

        // 宿主侧接线也要在: 光改 VM 的枚举值而宿主没有对应分支, 会落进 RowHost 的默认分支,
        // 表现是"骨架照旧铺成扁行", 属于静默失效。
        var hostXaml = File.ReadAllText(Path.Combine(
            RepoRoot, "BiliDesk", "Views", "Controls", "SkeletonHost.xaml"));
        Assert.Contains("DynamicHost", hostXaml);

        var hostCs = File.ReadAllText(Path.Combine(
            RepoRoot, "BiliDesk", "Views", "Controls", "SkeletonHost.xaml.cs"));
        Assert.Contains("SkeletonKind.DynamicCard", hostCs);
        Assert.Contains("SkeletonDynamicCard", hostCs);

        // 新枚举值不许与 ListRow 同值(那样 switch/is 会两个分支都命中, 版式随机)
        Assert.NotEqual(SkeletonKind.ListRow, SkeletonKind.DynamicCard);
    }
}
