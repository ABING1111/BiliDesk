using System.Linq;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 点播视频发送弹幕的纯逻辑测试(2026-12-12 新增)。
///
/// ★ 真机发送必须登录 + 挑一条视频, 不适合放进单测; 这里只钉死
///   "正文整理 / 进度夹取 / 错误码转人话"三块纯函数。
/// </summary>
public class VideoDanmakuSendPolicyTests
{
    // ------------------------------------------------------------ 正文归一化

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\t")]
    public void NormalizeText_空白输入返回空串(string? input)
    {
        Assert.Equal("", VideoDanmakuSendPolicy.NormalizeText(input));
    }

    [Fact]
    public void NormalizeText_去掉首尾空白()
    {
        Assert.Equal("前方高能", VideoDanmakuSendPolicy.NormalizeText("  前方高能  "));
    }

    [Theory]
    [InlineData("a\r\nb", "a b")]
    [InlineData("a\nb", "a b")]
    [InlineData("a\tb", "a b")]
    [InlineData("a\r\n\r\nb", "a b")]
    public void NormalizeText_换行与制表符折成单个空格(string input, string expected)
    {
        Assert.Equal(expected, VideoDanmakuSendPolicy.NormalizeText(input));
    }

    [Fact]
    public void NormalizeText_超过100字按上限截断()
    {
        var input = new string('弹', 105);

        var result = VideoDanmakuSendPolicy.NormalizeText(input);

        Assert.Equal(100, result.Length);
        Assert.Equal(input[..100], result);
    }

    [Fact]
    public void NormalizeText_不会截出半个代理对()
    {
        // 1 个半角字符 + 50 个 emoji = 101 个 UTF-16 char。
        // 直接截前 100 个会留下半个 emoji(高位代理), 归一化必须再退一格。
        var input = "a" + string.Concat(Enumerable.Repeat("😀", 50));

        var result = VideoDanmakuSendPolicy.NormalizeText(input);

        Assert.Equal(99, result.Length);
        Assert.Equal("a" + string.Concat(Enumerable.Repeat("😀", 49)), result);
        Assert.False(char.IsHighSurrogate(result[^1]));
    }

    [Fact]
    public void NormalizeText_正好100字不截断()
    {
        var input = new string('弹', 100);

        Assert.Equal(input, VideoDanmakuSendPolicy.NormalizeText(input));
    }

    // ------------------------------------------------------------ 进度夹取

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(12_345, 12_345)]
    [InlineData(999_999, 180_000)]
    public void ClampProgress_夹进非负且不超过总时长(long input, long expected)
    {
        Assert.Equal(expected, VideoDanmakuSendPolicy.ClampProgress(input, 180_000));
    }

    [Fact]
    public void ClampProgress_总时长未知时只保证非负()
    {
        Assert.Equal(0, VideoDanmakuSendPolicy.ClampProgress(-5, 0));
        Assert.Equal(42_000, VideoDanmakuSendPolicy.ClampProgress(42_000, 0));
    }

    // ------------------------------------------------------------ 错误码

    [Theory]
    [InlineData(-101, "请先登录后再发送弹幕")]
    [InlineData(-111, "登录状态已失效, 请重新登录")]
    [InlineData(-400, "弹幕内容不合法, 请修改后再试")]
    [InlineData(-403, "当前账号无权在该视频发送弹幕")]
    [InlineData(-404, "视频不存在或已被删除")]
    [InlineData(36700, "弹幕服务暂时不可用, 请稍后再试")]
    [InlineData(36701, "弹幕内容包含敏感词, 请修改后再试")]
    [InlineData(36702, "弹幕内容包含非法字符, 请修改后再试")]
    [InlineData(36703, "发送频率过快, 请稍后再试")]
    [InlineData(36704, "该视频已关闭弹幕")]
    public void DescribeError_已知错误码给中文提示(int code, string expected)
    {
        Assert.Equal(expected, VideoDanmakuSendPolicy.DescribeError(code, "server message"));
    }

    [Fact]
    public void DescribeError_未知错误码优先用服务端message()
    {
        Assert.Equal("服务端自定义错误",
            VideoDanmakuSendPolicy.DescribeError(12345, "  服务端自定义错误  "));
    }

    [Fact]
    public void DescribeError_message为空时用code兜底()
    {
        Assert.Equal("发送失败 (code 12345)",
            VideoDanmakuSendPolicy.DescribeError(12345, "   "));
    }
}
