using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 字号 / 行距缩放(2026-12-05)的**纯逻辑**与**契约**测试。
///
/// 背景: 这套功能的生效机制是"XAML 写 <c>{DynamicResource FsN}</c> / <c>{DynamicResource LhN}</c>,
/// 运行时由 <see cref="UiTextScale"/> 往字典里写值"。这带来一个**静默失效**的风险:
/// 写了 XAML 里没在 <see cref="UiTextScale.TextSizes"/> / <see cref="UiTextScale.LineHeightBases"/>
/// 里登记过的键 —— WPF 查不到键**不报错**, 直接回落属性默认值。表现是"某一处字号不跟着设置变",
/// 肉眼极难发现是哪一处。所以这里把两边对起来数。
/// </summary>
public class UiTextScaleTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    /// <summary>全部 XAML(排除 bin/obj)的文本内容。</summary>
    private static IEnumerable<(string Name, string Text)> AllXaml()
    {
        var dir = Path.Combine(RepoRoot, "BiliDesk");
        foreach (var f in Directory.EnumerateFiles(dir, "*.xaml", SearchOption.AllDirectories))
        {
            if (f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) ||
                f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
                continue;
            yield return (Path.GetFileName(f), File.ReadAllText(f));
        }
    }

    // ------------------------------------------------------------ 档位与换算

    [Fact]
    public void 倍率被夹进合法范围()
    {
        Assert.Equal(UiTextScale.MinPercent, UiTextScale.ClampPercent(0));
        Assert.Equal(UiTextScale.MinPercent, UiTextScale.ClampPercent(-50));
        Assert.Equal(UiTextScale.MaxPercent, UiTextScale.ClampPercent(999));
        Assert.Equal(110, UiTextScale.ClampPercent(110));
    }

    [Fact]
    public void 缺失或坏值回落默认档而不是下限()
    {
        // ★ 这是最容易写错的一处: 直接用 ClampPercent 会把"从没设置过"的 0 夹到 85,
        //   于是新用户拿到**比默认更小**的字号 —— 正好与"提升可读性"相反。
        Assert.Equal(UiTextScale.DefaultPercent, UiTextScale.NormalizeStored(0));
        Assert.Equal(UiTextScale.DefaultPercent, UiTextScale.NormalizeStored(-1));
        Assert.Equal(120, UiTextScale.NormalizeStored(120));
        Assert.Equal(UiTextScale.MaxPercent, UiTextScale.NormalizeStored(999));
    }

    [Fact]
    public void 行距的缺失值同样回落默认档()
    {
        Assert.Equal(UiTextScale.DefaultLineSpacing, UiTextScale.NormalizeStoredLineSpacing(0));
        Assert.Equal(UiTextScale.DefaultLineSpacing, UiTextScale.NormalizeStoredLineSpacing(-5));
        Assert.Equal(130, UiTextScale.NormalizeStoredLineSpacing(130));
        Assert.Equal(UiTextScale.MaxLineSpacing, UiTextScale.NormalizeStoredLineSpacing(9999));
    }

    [Fact]
    public void 缩放取一位小数避免浮点毛刺()
    {
        // 11 × 1.1 在二进制浮点下是 12.100000000000001, 直接存进字典会让
        // "相邻两档是否真的不同"这类判断变得不可靠。
        Assert.Equal(12.1, UiTextScale.Scale(11, 110));
        Assert.Equal(13.2, UiTextScale.Scale(12, 110));
        Assert.Equal(13.8, UiTextScale.Scale(12.5, 110));
        Assert.Equal(12.0, UiTextScale.Scale(12, 100));
    }

    [Fact]
    public void 默认档就是把基准值原样返回()
    {
        foreach (var size in UiTextScale.TextSizes)
            Assert.Equal(size, UiTextScale.Scale(size, 100));
    }

    [Fact]
    public void 字号档位表覆盖了最小到最大()
    {
        var percents = UiTextScale.Presets.Select(p => p.Percent).ToList();
        Assert.Contains(UiTextScale.DefaultPercent, percents);
        Assert.Equal(percents.OrderBy(x => x).ToList(), percents);   // 升序(界面按这个顺序排)
        Assert.All(percents, p =>
        {
            Assert.InRange(p, UiTextScale.MinPercent, UiTextScale.MaxPercent);
            Assert.Equal(0, p % 10);   // 都是整十档, 文案里不会出现 113% 这种
        });
    }

    [Fact]
    public void 行距档位表含默认档且升序()
    {
        var percents = UiTextScale.LineSpacingPresets.Select(p => p.Percent).ToList();
        Assert.Contains(UiTextScale.DefaultLineSpacing, percents);
        Assert.Equal(percents.OrderBy(x => x).ToList(), percents);
        Assert.All(percents, p => Assert.InRange(p, UiTextScale.MinLineSpacing, UiTextScale.MaxLineSpacing));
    }

    // ------------------------------------------------------------ 令牌键

    [Fact]
    public void 字号键不含小数点()
    {
        // ★ {DynamicResource Fs9.5} 里的点会被当成资源路径的一部分, 查不到且**不报错**。
        //   所以键一律用"十分之一字号"的整数形式: 9.5 → Fs95, 12 → Fs120。
        Assert.Equal("Fs95", UiTextScale.FontKey(9.5));
        Assert.Equal("Fs120", UiTextScale.FontKey(12));
        Assert.Equal("Fs125", UiTextScale.FontKey(12.5));
        Assert.Equal("Fs135", UiTextScale.FontKey(13.5));
        Assert.DoesNotContain(".", UiTextScale.FontKey(9.5));
    }

    [Fact]
    public void 行高键与限高键用同一个基准()
    {
        // 限高必须是"同一基准 × 行数", 否则第三行会露出半行再被裁掉。
        // ★ 行高键按**基准像素**命名: 19px → Lh190; 限高 2 行 → Mh19x2。
        Assert.Equal("Lh190", UiTextScale.LineHeightKey(19));
        Assert.Equal("Mh19x2", UiTextScale.ClampHeightKey(19, 2));
        Assert.Equal("Mh19x4", UiTextScale.ClampHeightKey(19, 4));
    }

    [Fact]
    public void 默认行高基准取整且贴近一点五五倍()
    {
        Assert.Equal(19.0, UiTextScale.DefaultLineHeightBase(12));     // 12 × 1.55 = 18.6 → 19
        Assert.Equal(23.0, UiTextScale.DefaultLineHeightBase(15));     // 15 × 1.55 = 23.25 → 23
        Assert.Equal(17.0, UiTextScale.DefaultLineHeightBase(11));     // 11 × 1.55 = 17.05 → 17
        // 取整后必须是整数 —— 否则令牌键会冒出 .5 之类的小数
        foreach (var size in UiTextScale.TextSizes)
            Assert.Equal(UiTextScale.DefaultLineHeightBase(size),
                         Math.Round(UiTextScale.DefaultLineHeightBase(size)));
    }

    // ------------------------------------------------------------ 与 XAML 的契约

    /// <summary>
    /// ★ 契约: XAML 里用到的每个 Fs 键都必须在 <see cref="UiTextScale.TextSizes"/> 里。
    /// 漏登记 = 那处字号静默不生效。
    /// </summary>
    [Fact]
    public void XAML里的字号键都已登记()
    {
        var known = UiTextScale.TextSizes.Select(UiTextScale.FontKey).ToHashSet(StringComparer.Ordinal);
        var used = new SortedDictionary<int, string>();
        foreach (var (name, text) in AllXaml())
        {
            foreach (Match m in Regex.Matches(text, @"\{DynamicResource (Fs\d+)\}"))
            {
                var key = m.Groups[1].Value;
                if (known.Contains(key)) continue;
                var n = int.Parse(key[2..]);
                used[n] = $"{name}: {key}";
            }
        }
        Assert.True(used.Count == 0,
            "以下字号键没有在 UiTextScale.TextSizes 里登记(会静默回落默认值):\n" +
            string.Join("\n", used.Values));
    }

    /// <summary>
    /// ★ 契约: XAML 里用到的每个 Lh 键都必须在 <see cref="UiTextScale.LineHeightBases"/> 里。
    /// </summary>
    [Fact]
    public void XAML里的行高键都已登记()
    {
        var known = UiTextScale.LineHeightBases
            .Select(UiTextScale.LineHeightKey)
            .ToHashSet(StringComparer.Ordinal);
        var used = new SortedDictionary<int, string>();
        foreach (var (name, text) in AllXaml())
        {
            foreach (Match m in Regex.Matches(text, @"\{DynamicResource (Lh\d+)\}"))
            {
                var key = m.Groups[1].Value;
                if (known.Contains(key)) continue;
                var n = int.Parse(key[2..]);
                used[n] = $"{name}: {key}";
            }
        }
        Assert.True(used.Count == 0,
            "以下行高键没有在 UiTextScale.LineHeightBases 里登记(会静默回落默认值):\n" +
            string.Join("\n", used.Values));
    }

    /// <summary>
    /// ★ 契约: 每个 Mh 键的"基准"必须是已登记的行高基准, 且行数合理。
    /// 基准对不上 = 限高与行高各算各的, 第三行会露出半行。
    /// </summary>
    [Fact]
    public void XAML里的限高键基准与行高基准一致()
    {
        var bases = UiTextScale.LineHeightBases.Select(x => (int)x).ToHashSet();
        var problems = new List<string>();
        foreach (var (name, text) in AllXaml())
        {
            foreach (Match m in Regex.Matches(text, @"\{DynamicResource Mh(\d+)x(\d+)\}"))
            {
                var basePx = int.Parse(m.Groups[1].Value);
                var lines = int.Parse(m.Groups[2].Value);
                if (!bases.Contains(basePx))
                    problems.Add($"{name}: Mh{basePx}x{lines} 的基准 {basePx} 不在 LineHeightBases 里");
                if (lines < 1 || lines > 6)
                    problems.Add($"{name}: Mh{basePx}x{lines} 的行数 {lines} 超出 1~6(字典只生成这几档)");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// ★ 契约: 文字元素不再有**字面量** FontSize(图标字体除外)。
    /// 字面量 = 用户改字号时它原地不动, 是"某些字不跟着变"这类 bug 的唯一来源。
    /// </summary>
    [Fact]
    public void 文字字号没有残留字面量()
    {
        // 图标字体: 字形按方块尺寸设计, 放大字号会把图标顶出容器, 故意保留字面量。
        var iconPat = new Regex("Segoe Fluent Icons|Segoe MDL2 Assets|Marlett");
        var leftovers = new List<string>();

        foreach (var (name, text) in AllXaml())
        {
            // 逐标签扫: 只看开了图标字体的元素**自己**, 不管后代(项目里没有靠继承的图标字体)。
            foreach (Match m in Regex.Matches(text, @"<[A-Za-z_][\w.:]*[^<>]*>"))
            {
                var tag = m.Value;
                var fs = Regex.Match(tag, @"FontSize=""([0-9]+(?:\.[0-9]+)?)""");
                if (!fs.Success) continue;
                if (tag.Contains("FontFamily=") && iconPat.IsMatch(tag)) continue;
                leftovers.Add($"{name}: {tag.Trim()}");
            }
            // Setter 形式的字面量: 只看没同时声明图标 FontFamily 的 Style 块。
            foreach (Match sm in Regex.Matches(text, @"<Style\b.*?</Style>",
                         RegexOptions.Singleline))
            {
                if (sm.Value.Contains("Property=\"FontFamily\"") && iconPat.IsMatch(sm.Value)) continue;
                foreach (Match fs in Regex.Matches(sm.Value,
                             @"Property=""FontSize""\s+Value=""[0-9]+(?:\.[0-9]+)?"""))
                {
                    leftovers.Add($"{name}: {fs.Value}");
                }
            }
        }

        Assert.True(leftovers.Count == 0,
            "以下文字元素的 FontSize 还是字面量, 改字号时不会跟着变:\n" +
            string.Join("\n", leftovers.Take(20)));
    }

    /// <summary>
    /// ★ 契约: 窗口基准字号必须走令牌(FluentWindow 里 SetResourceReference)。
    /// 322 个 TextBlock 没写 FontSize, 全靠这一层 —— 它退回字面量的话,
    /// 那批文字会原地不动。
    /// </summary>
    [Fact]
    public void 窗口基准字号绑到令牌()
    {
        var path = Path.Combine(RepoRoot, "BiliDesk", "Views", "FluentWindow.cs");
        var src = File.ReadAllText(path);
        Assert.Contains("SetResourceReference(FontSizeProperty, UiTextScale.BaseKey)", src);
    }

    /// <summary>
    /// ★ 契约: <see cref="UiTextScale.BaseKey"/> 必须与字典里真实存在的键一致。
    /// 这条是真机探针抓到的回归: 曾经把 BaseKey 手写成常量 "Fs12", 而实际键是 "Fs120"
    /// (十分之一字号), WPF 查不到键**不报错**、静默回落 12 —— 表现是"继承了窗口字号的
    /// 那 322 个 TextBlock 完全不受字号设置影响", 单看代码完全看不出来。
    /// </summary>
    [Fact]
    public void 基准字号键与字典键形式一致()
    {
        Assert.Equal("Fs120", UiTextScale.BaseKey);
        Assert.Contains(UiTextScale.FontKey(UiTextScale.BaseSize),
                        UiTextScale.TextSizes.Select(UiTextScale.FontKey));
    }

    /// <summary>
    /// ★ 契约: 换行文本必须有行高令牌(否则行距设置对它无效)。
    /// 只查 TextBlock —— TextBox 没有 LineHeight 这个依赖属性。
    /// </summary>
    [Fact]
    public void 换行文本都带行高令牌()
    {
        var missing = new List<string>();
        foreach (var (name, text) in AllXaml())
        {
            foreach (Match m in Regex.Matches(text, @"<TextBlock\b[^<>]*>"))
            {
                var tag = m.Value;
                if (!tag.Contains("TextWrapping=\"Wrap\"")) continue;
                if (tag.Contains("LineHeight=")) continue;
                missing.Add($"{name}: {tag.Trim()}");
            }
        }
        Assert.True(missing.Count == 0,
            "以下换行 TextBlock 没有 LineHeight 令牌, 行距设置对它们无效:\n" +
            string.Join("\n", missing.Take(20)));
    }

    /// <summary>
    /// ★ 契约: 播完页的「动作栏 + 连播胶囊」必须是**同一个外层子项**, 且组内用 WrapPanel。
    ///
    /// 这条钉的是一个真实 bug(2026-12-05 用户报"下一个视频卡片有的时候可能跑到下方"):
    ///   · 两者原来是外层 WrapPanel 的两个**独立子项** ⇒ 宽度不够时胶囊**单独**掉到第二行,
    ///     而动作栏还留在上面(探针实测: 窗口 ≤920 必现; 长 UP 名时 1120/1040 也会)。
    ///   · 只包成 StackPanel 不够: 组宽(≈555)比视频区还宽时 StackPanel **不折行直接溢出**,
    ///     胶囊右边那一截被裁掉 —— 把"掉行"换成了"被切"。
    ///   所以必须是"外层包成一个子项 + 组内 WrapPanel 可折行"这两层一起。
    /// </summary>
    [Fact]
    public void 动作栏与连播胶囊包成一组且组内可折行()
    {
        var path = Path.Combine(RepoRoot, "BiliDesk", "Views", "Windows", "PlayerWindow.xaml");
        var xaml = File.ReadAllText(path);

        // ① 外层组存在, 且是 WrapPanel(组内可折行)
        var groupMatch = Regex.Match(xaml, @"<WrapPanel x:Name=""EndRightGroup""[^>]*>");
        Assert.True(groupMatch.Success,
            "找不到 <WrapPanel x:Name=\"EndRightGroup\"> —— 动作栏与胶囊没有包成一组," +
            "或者组内用了 StackPanel(窄窗会溢出被裁)");

        // ② 组必须在 EndActionBar **之前**打开, 在 EndAutoPanel 之后关闭
        var groupStart = groupMatch.Index;
        var actionIdx = xaml.IndexOf("x:Name=\"EndActionBar\"", StringComparison.Ordinal);
        var autoIdx = xaml.IndexOf("x:Name=\"EndAutoPanel\"", StringComparison.Ordinal);
        Assert.True(actionIdx > groupStart, "EndActionBar 应该在 EndRightGroup 内部");
        Assert.True(autoIdx > actionIdx, "EndAutoPanel 应该在 EndActionBar 之后(同一组内)");

        // ③ 组内不能再有别的 x:Name 元素把两者隔开 —— 两个都在组里就够了(上面已保证顺序)
        // ④ 外层头部的 WrapPanel 里, EndRightGroup 必须是**一个**子项:
        //    只要 EndActionBar 不在 EndRightGroup 之外出现第二次即可。
        var occurrences = Regex.Matches(xaml, @"x:Name=""EndActionBar""").Count;
        Assert.Equal(1, occurrences);
    }

    /// <summary>
    /// ★ 契约: 头部宽度自适应必须**实测**右侧组宽度, 不能写死常量。
    ///
    /// 旧实现 `reserved = 44 + 12 + 14 + 92 + 16 + 310` 是按 12px 基准字号手算的。
    /// 字号设置上线后(默认 110%)关注按钮与动作栏标签都变宽了, 常量失准 ⇒ 留给 UP 名的
    /// 宽度算多了 ⇒ 名字撑大 ⇒ 整行挤不下 ⇒ 右侧组掉行。这正是用户报的 bug 的成因。
    /// </summary>
    [Fact]
    public void 头部宽度按实测组宽预留()
    {
        var path = Path.Combine(RepoRoot, "BiliDesk", "Views", "Windows", "PlayerWindow.EndPage.cs");
        var src = File.ReadAllText(path);

        Assert.Contains("EndRightGroup", src);
        // 必须读 ActualWidth(实测), 而不是只用常量
        Assert.Contains("ActualWidth", src);
        // 旧的那条硬编码预留串不能再出现
        Assert.DoesNotContain("double reserved = 44 + 12 + 14 + 92 + 16 + 310", src);
    }
    ///
    /// 局部值优先级最高 —— 既不继承窗口字号、也不受 XAML 令牌影响。那批文字会永远停在
    /// 设计字号上(表现是"菜单/正文没跟着变大"), 而 XAML 契约测试完全查不到它们。
    /// 图标字体(右键菜单图标等)按方块尺寸设计, 允许保留字面量。
    /// </summary>
    [Fact]
    public void 代码创建的文字不写死字号()
    {
        var iconPat = new Regex("Segoe Fluent Icons|Segoe MDL2 Assets|Marlett");
        var offenders = new List<string>();

        var dir = Path.Combine(RepoRoot, "BiliDesk");
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) ||
                file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
                continue;
            // UiTextScale 自己就是"把字面量换成令牌"的实现, 跳过
            if (Path.GetFileName(file) == "UiTextScale.cs") continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                // 只抓**赋值**(FontSize = 13), 不抓 const 定义(const double BodyFontSize = 13.5)
                // —— 后者是常量本身, 由调用点决定绑不绑令牌。
                if (!Regex.IsMatch(line, @"(?<!const\s+double\s+)[A-Za-z_]\w*\.?FontSize\s*=\s*[0-9]"))
                    continue;
                if (Regex.IsMatch(line, @"\bconst\b")) continue;
                if (line.TrimStart().StartsWith("//")) continue;

                // 同一初始化器块里(向上/向下各看 6 行)有图标字体就不算违规
                var lo = Math.Max(0, i - 6);
                var hi = Math.Min(lines.Length - 1, i + 6);
                var block = string.Join("\n", lines[lo..(hi + 1)]);
                if (iconPat.IsMatch(block)) continue;

                offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {line.Trim()}");
            }
        }

        Assert.True(offenders.Count == 0,
            "以下代码创建的文字写死了字号(改字号时不会跟着变), 应改用 UiTextScale.BindFontSize:\n" +
            string.Join("\n", offenders.Take(20)));
    }
}
