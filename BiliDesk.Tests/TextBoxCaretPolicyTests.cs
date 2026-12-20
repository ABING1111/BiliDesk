using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class TextBoxCaretPolicyTests
{
    // 文本 "你好啊": 三个字各占 [10,26] [26,42] [42,58]
    [Theory]
    [InlineData(0, 11, 0)]   // 第一个字左半 → 字前
    [InlineData(0, 25, 1)]   // 第一个字右半 → 字后
    [InlineData(1, 30, 1)]   // 第二个字左半
    [InlineData(1, 40, 2)]   // 第二个字右半 → 第三个字前
    [InlineData(2, 44, 2)]   // 最后一个字左半
    [InlineData(2, 56, 3)]   // 最后一个字右半 → 末尾
    public void 命中字符时按左右半换算插入位(int hitIndex, double clickX, int expected)
    {
        Assert.Equal(expected, TextBoxCaretPolicy.ResolveClickIndex(
            hitIndex, clickX, 10 + hitIndex * 16, 26 + hitIndex * 16, 42, 3));
    }

    [Fact]
    public void 点到最后一个字右侧空白处落到末尾()
    {
        // 这是原实现卡在 len-1 的场景: snapToText:false 未命中任何字符
        Assert.Equal(3, TextBoxCaretPolicy.ResolveClickIndex(-1, 120, 0, 0, 42, 3));
        Assert.Equal(3, TextBoxCaretPolicy.ResolveClickIndex(-1, 58, 0, 0, 42, 3));
    }

    [Fact]
    public void 点到文字左侧空白处落到开头()
    {
        Assert.Equal(0, TextBoxCaretPolicy.ResolveClickIndex(-1, 0, 0, 0, 42, 3));
        Assert.Equal(0, TextBoxCaretPolicy.ResolveClickIndex(-1, 9, 0, 0, 42, 3));
    }

    [Fact]
    public void 空文本恒为开头()
    {
        Assert.Equal(0, TextBoxCaretPolicy.ResolveClickIndex(-1, 50, 0, 0, 0, 0));
        Assert.Equal(0, TextBoxCaretPolicy.ResolveClickIndex(0, 50, 0, 0, 0, 0));
    }

    [Fact]
    public void 索引越界按未命中处理()
    {
        Assert.Equal(3, TextBoxCaretPolicy.ResolveClickIndex(3, 100, 0, 0, 42, 3));
    }
}
