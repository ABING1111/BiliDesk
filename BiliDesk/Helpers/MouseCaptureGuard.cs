using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace BiliDesk.Helpers;

/// <summary>
/// 鼠标捕获清理。
///
/// ★ 背景(2026-12-09 用户报"点@跳主页后, 点软件任意位置又跳一次主页"):
///   只读 RichTextBox 里的 Hyperlink 被点击时, 文本框/文字引擎会抢走鼠标捕获;
///   导航把新页面/新窗口推到前台之后, 捕获还留在**原控件**上。
///   Win32 的鼠标捕获是进程级/全局的: 之后所有点击都会被重定向回那个链接,
///   于是"点哪都再跳一次对方主页"。
///
///   BrowserWindow 已经有一份"新窗口出现时收掉别处的捕获"的兜底(见其 ReleaseStrayCapture),
///   但 @提及 走的是内嵌页, 没有那层兜底。这里把导航/窗口收尾需要的清理收敛成一个工具:
///     · 主窗口打开内嵌页前;
///     · 播放器隐藏/关闭前。
///   (RichTextBuilder 的点击路径另有一份"延迟释放", 要避开拖选判定, 与本工具互补。)
/// </summary>
public static class MouseCaptureGuard
{
    /// <summary>
    /// 释放仍被 <paramref name="window"/> 内元素持有的鼠标捕获。
    /// 窗口即将隐藏/关闭时调用: 此时窗口里的捕获一定是旧手势留下的, 不清会重定向后续点击。
    /// </summary>
    public static void ReleaseFrom(Window? window)
    {
        try
        {
            if (window == null) return;
            if (Mouse.Captured is not DependencyObject captured) return;
            if (ReferenceEquals(Window.GetWindow(captured), window))
                Mouse.Capture(null);
        }
        catch
        {
            // 释放失败不影响功能; 下一次点击会重新判定
        }
    }

    /// <summary>
    /// 释放正文链接留下的捕获(Hyperlink / RichTextBox 及其内部可视元素)。
    ///
    /// ★ 只清这两类, 不无条件 <c>Mouse.Capture(null)</c>: 用户可能正拖着滚动条/滑块,
    ///   那种捕获是合法的, 打开内嵌页不该把它打断。
    /// ★ 只读 RichTextBox 的捕获者通常是文本框自身; 个别主题/模板下可能是内部的
    ///   FlowDocumentView, 所以再沿可视树找一次 RichTextBox 祖先。
    /// </summary>
    public static void ReleaseFromRichTextLinks()
    {
        try
        {
            if (Mouse.Captured == null) return;

            if (Mouse.Captured is Hyperlink or RichTextBox)
            {
                Mouse.Capture(null);
                return;
            }

            if (Mouse.Captured is DependencyObject captured
                && VisualTreeUtil.FindAncestor<RichTextBox>(captured) != null)
            {
                Mouse.Capture(null);
            }
        }
        catch
        {
            // 释放失败不影响功能
        }
    }
}
