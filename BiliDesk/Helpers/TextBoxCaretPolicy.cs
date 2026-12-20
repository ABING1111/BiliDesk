namespace BiliDesk.Helpers;

/// <summary>
/// 弹幕输入框这类"自己接管鼠标按下"的单行输入框: 把点击位置换算成光标插入位。
///
/// 为什么不直接把 <c>TextBox.GetCharacterIndexFromPoint(point, snapToText: true)</c>
/// 的返回值赋给 CaretIndex:
///   · 点到文字末尾右侧的空白处时, 它只会返回"最后一个字符"的索引(len - 1),
///     CaretIndex 停在最后一个字前面, 表现为"怎么点都选不到最后一个字后面";
///   · 命中的是字符整格而不是插入位, 点在某个字的右半格同样给的是该字索引,
///     应该落到这个字后面(索引 + 1)。
/// 这里按"命中字符左/右半"换算插入位; 没命中任何字符时按是否在文字区域之后
/// 决定落到末尾还是开头。
/// </summary>
public static class TextBoxCaretPolicy
{
    /// <summary>
    /// 计算点击后的光标索引。
    /// </summary>
    /// <param name="hitIndex">GetCharacterIndexFromPoint(point, snapToText: false) 的结果; 负数表示未命中字符。</param>
    /// <param name="clickX">点击点的 X(与字符矩形同一坐标系)。</param>
    /// <param name="hitLeading">命中字符左边界 X。</param>
    /// <param name="hitTrailing">命中字符右边界 X。</param>
    /// <param name="lastLeading">最后一个字符左边界 X(用于判断未命中时在文字前还是文字后)。</param>
    /// <param name="textLength">当前文本长度。</param>
    public static int ResolveClickIndex(
        int hitIndex, double clickX, double hitLeading, double hitTrailing,
        double lastLeading, int textLength)
    {
        if (textLength <= 0) return 0;
        if (hitIndex < 0 || hitIndex >= textLength)
            return clickX >= lastLeading ? textLength : 0;
        return clickX >= (hitLeading + hitTrailing) / 2 ? hitIndex + 1 : hitIndex;
    }
}
