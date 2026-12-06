using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 评论/私信/简介正文的 emoji 字体回退判定。
///
/// 背景(issue #155/#157/#158): WPF 的 FlowDocument 在**走自动字体回退**渲染某些 emoji 时
/// 会在 <c>TextParaClient.CreateLineVisual</c> / <c>RenderSimpleLines</c> 断言
/// "Line length is out of sync" 并 FailFast(不可 catch, 进程直接消失)。
/// <see cref="RichTextBuilder"/> 的做法是把 emoji 单独落到 Segoe UI Symbol 字体上,
/// 避开自动回退。因此"哪些字符算 emoji"必须尽量全 —— 漏一个就可能把崩溃重新引回来。
///
/// 这组用例专门钉住 **BMP 里不带 U+FE0F 的 emoji**(❤ ✨ ✅ ⭐ …): 它们是最容易漏的一批,
/// 也正是"打开**部分**评论区会闪退"的来源。
/// </summary>
public class RichTextEmojiTests
{
    [Theory]
    // 增补平面(旧判据就覆盖)
    [InlineData("🖐️")]
    [InlineData("👍")]
    [InlineData("😀")]
    [InlineData("🇨🇳")]           // 区域指示符
    [InlineData("👨‍👩‍👧‍👦")]        // ZWJ 家庭
    // BMP emoji, 不带 U+FE0F —— 旧判据会漏掉的那批
    [InlineData("❤")]
    [InlineData("✨")]
    [InlineData("✅")]
    [InlineData("❌")]
    [InlineData("⭐")]
    [InlineData("⚡")]
    [InlineData("❗")]
    [InlineData("☀")]
    [InlineData("✊")]
    [InlineData("✌")]
    [InlineData("☺")]
    [InlineData("⏰")]
    [InlineData("▪")]
    public void ContainsEmoji_识别各类emoji(string text)
        => Assert.True(RichTextBuilder.ContainsEmoji(text), $"应识别为 emoji: {text}");

    [Theory]
    [InlineData("你好世界")]
    [InlineData("hello 123")]
    [InlineData("这是一段正常的评论，包含标点和 English letters.")]
    [InlineData("→")]              // 普通箭头: 不算 emoji(避免把正文符号也塞进符号字体)
    [InlineData("™")]
    [InlineData("©")]
    [InlineData("[doge]")]         // 表情短代码是普通文本, 由表情表处理, 不是 unicode emoji
    public void ContainsEmoji_不误判普通文本(string text)
        => Assert.False(RichTextBuilder.ContainsEmoji(text), $"不应识别为 emoji: {text}");

    [Fact]
    public void ContainsEmoji_混排时能识别出emoji()
        => Assert.True(RichTextBuilder.ContainsEmoji("今天真的好开心❤下次还来"));
}
