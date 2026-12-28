using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 主窗口左侧全局导航栏的视觉/动效契约。测试工程不实例化 WPF 控件，只核对源码结构：
/// VisualState 找不到 TargetName 是运行时才抛的异常，必须在静态测试里提前拦住。
/// </summary>
public class SidebarMotionContractTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(RepoRoot, Path.Combine(parts)));

    [Fact]
    public void 侧边栏宽度状态引用的元素全部存在且四个导航项保持同组居中()
    {
        var xaml = Read("BiliDesk", "MainWindow.xaml");
        foreach (Match m in Regex.Matches(xaml, @"Storyboard\.TargetName=""([^""]+)"""))
        {
            var target = m.Groups[1].Value;
            Assert.Contains($"x:Name=\"{target}\"", xaml);
        }

        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Parse(xaml).Root!;
        var navButtons = new[] { "NavHome", "NavFollow", "NavMine", "NavSettings" }
            .Select(name => Assert.Single(root.Descendants(p + "RadioButton"),
                b => (string?)b.Attribute(x + "Name") == name))
            .ToList();

        // 「设置」移到底部会被否决：四项必须在同一个 VerticalAlignment=Center 的 StackPanel 里。
        var parent = navButtons[0].Parent;
        Assert.NotNull(parent);
        Assert.Equal("StackPanel", parent!.Name.LocalName);
        Assert.Equal("Center", (string?)parent.Attribute("VerticalAlignment"));
        Assert.All(navButtons, b => Assert.Same(parent, b.Parent));
    }

    [Fact]
    public void 导航样式具备分层动效目标并尊重系统动画开关()
    {
        var styles = Read("BiliDesk", "Themes", "Styles.xaml");
        var navStyleStart = styles.IndexOf("x:Key=\"NavRadioStyle\"", StringComparison.Ordinal);
        var nextStyle = styles.IndexOf("</Style>", navStyleStart, StringComparison.Ordinal);
        Assert.True(navStyleStart > 0 && nextStyle > navStyleStart);
        var block = styles.Substring(navStyleStart, nextStyle - navStyleStart);

        Assert.Contains("helpers:NavMotion.IsEnabled", block);
        Assert.Contains("x:Name=\"HoverLayer\"", block);
        Assert.Contains("x:Name=\"SelectedLayer\"", block);
        Assert.DoesNotContain("x:Name=\"Indicator\"", block);   // 用户明确不要左侧竖线
        Assert.Contains("x:Name=\"Cp\"", block);

        var motionCode = Read("BiliDesk", "Helpers", "NavMotion.cs");
        Assert.Contains("SystemParameters.ClientAreaAnimation", motionCode);
        Assert.Contains("BrandLogoEnabledProperty", motionCode);
        // ControlTemplate 的 ScaleTransform 是冻结共享的，必须给每个实例新建未冻结实例。
        Assert.Contains("cp.RenderTransform = contentScale", motionCode);

        Assert.Contains("helpers:NavMotion.BrandLogoEnabled=\"True\"",
            Read("BiliDesk", "MainWindow.xaml"));
    }
}
