using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 界面字体存储语义的纯逻辑测试(2026-11-14)。
/// 只覆盖不碰 WPF/IO 的解析/拼接/清洗函数 —— 与测试工程"被测对象全是纯逻辑类"的约定一致。
/// </summary>
public class UiFontTests
{
    // ---------------- ParseStored: 存储值三形态 ----------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseStored_空值回落默认(string? stored)
    {
        var (kind, name) = UiFont.ParseStored(stored);
        Assert.Equal(UiFont.StoredKind.Default, kind);
        Assert.Equal("", name);
    }

    [Fact]
    public void ParseStored_系统字体名()
    {
        var (kind, name) = UiFont.ParseStored("Microsoft YaHei UI");
        Assert.Equal(UiFont.StoredKind.System, kind);
        Assert.Equal("Microsoft YaHei UI", name);
    }

    [Fact]
    public void ParseStored_系统字体名去首尾空白()
    {
        var (kind, name) = UiFont.ParseStored("  Arial  ");
        Assert.Equal(UiFont.StoredKind.System, kind);
        Assert.Equal("Arial", name);
    }

    [Fact]
    public void ParseStored_导入前缀()
    {
        var (kind, name) = UiFont.ParseStored("file:MyFont_20261114");
        Assert.Equal(UiFont.StoredKind.File, kind);
        Assert.Equal("MyFont_20261114", name);
    }

    [Fact]
    public void ParseStored_前缀大小写不敏感()
    {
        var (kind, name) = UiFont.ParseStored("FILE:abc");
        Assert.Equal(UiFont.StoredKind.File, kind);
        Assert.Equal("abc", name);
    }

    [Theory]
    [InlineData("file:")]
    [InlineData("file:   ")]
    public void ParseStored_前缀后为空回落默认(string stored)
    {
        var (kind, _) = UiFont.ParseStored(stored);
        Assert.Equal(UiFont.StoredKind.Default, kind);
    }

    // ---------------- BuildSystemSource: 中文回退栈 ----------------

    [Fact]
    public void BuildSystemSource_拼上中文回退()
    {
        // 纯西文字体下中文仍可读: 回退栈必须跟在用户所选字体之后
        Assert.Equal("Arial, Microsoft YaHei UI, Microsoft YaHei, Tahoma", UiFont.BuildSystemSource("Arial"));
    }

    [Fact]
    public void 默认字体栈_内置字体在前_系统字体兜底()
    {
        // 默认字体栈是 FluentWindow 与设置页「默认」项共用的单一来源, 改动它等于改全应用默认观感 —— 用测试钉住。
        // 首选内置的西文/常用字族与内置中文回退, 之后才是系统中文回退。
        // 精简便携版(-p:EmbedFonts=false)是另一套: 不嵌字体, 栈从系统中文开始。
        if (UiFont.HasBuiltinFonts)
        {
            Assert.Equal(
                "./DouyinSans/#DouyinSans, ./HarmonyOS/#HarmonyOS Sans SC, Microsoft YaHei UI, Microsoft YaHei, Tahoma",
                UiFont.DefaultFamilyList);
            Assert.StartsWith("./DouyinSans/#DouyinSans, ./HarmonyOS/#HarmonyOS Sans SC, ", UiFont.DefaultFamilyList);
        }
        else
        {
            Assert.Equal("Microsoft YaHei UI, Microsoft YaHei, Tahoma", UiFont.DefaultFamilyList);
            Assert.DoesNotContain("DouyinSans", UiFont.DefaultFamilyList);
            Assert.DoesNotContain("HarmonyOS", UiFont.DefaultFamilyList);
        }
    }

    [Fact]
    public void 回退栈必须带文字回退()
    {
        // 2026-11-25: WPF 自动回退不覆盖阿拉伯/希伯来等文字, 删掉这层会让字幕弹层再出现空白选项
        Assert.EndsWith(", " + UiFont.ScriptFallback, UiFont.DefaultFamilyList);
        Assert.EndsWith(", " + UiFont.ScriptFallback, UiFont.CjkFallback);
        Assert.EndsWith(", " + UiFont.ScriptFallback, UiFont.BuildSystemSource("Arial"));
    }

    // ---------------- SanitizeBaseName: 导入目录名清洗 ----------------

    [Theory]
    [InlineData("MyFont.ttf", "MyFont")]
    [InlineData("思源黑体.otf", "思源黑体")]
    [InlineData("archive.tar.gz", "archive.tar")]   // 只去最后一个扩展名
    [InlineData("  spaced.ttf  ", "spaced")]
    public void SanitizeBaseName_常规文件名(string input, string expected)
    {
        Assert.Equal(expected, UiFont.SanitizeBaseName(input));
    }

    [Fact]
    public void SanitizeBaseName_非法字符替换为下划线()
    {
        Assert.Equal("a_b_c", UiFont.SanitizeBaseName("a<b>c.ttf"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".ttf")]
    public void SanitizeBaseName_空名回落font(string? input)
    {
        Assert.Equal("font", UiFont.SanitizeBaseName(input));
    }

    [Fact]
    public void SanitizeBaseName_超长截断到60()
    {
        var input = new string('x', 200) + ".ttf";
        Assert.Equal(60, UiFont.SanitizeBaseName(input).Length);
    }
}