using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器及其视频浮层窗口的输入法闸门：焦点不在可编辑文本框时关闭 IME。
///
/// 为什么需要：WPF 只给 Button 这类天生"不接受文本"的控件默认关掉 IME；Window、UserControl、
/// Grid、ListBoxItem 等元素默认 <see cref="InputMethod.IsInputMethodEnabledProperty"/> 仍是 true。
/// 中文拼音模式下焦点落在这些元素（点视频区/浮层窗口/播放器视图本身）时，按 F/空格/方向键
/// 会先被输入法吃掉拼成候选词，候选框还会因为窗口没有光标定位跑到屏幕左上角，
/// 全屏等快捷键反而不触发。焦点进入真正可编辑的文本框时再单独打开，弹幕/评论输入法不受影响。
/// </summary>
internal static class ImeGuard
{
    /// <summary>给窗口或视图根挂上闸门；子元素获得键盘焦点时自动切换 IME。</summary>
    public static void Attach(UIElement root)
    {
        if (root == null) return;
        InputMethod.SetIsInputMethodEnabled(root, false);
        root.AddHandler(Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnGotKeyboardFocus), handledEventsToo: true);
    }

    private static void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not DependencyObject target) return;
        var enable = AcceptsIme(e.NewFocus);
        if (InputMethod.GetIsInputMethodEnabled(target) != enable)
            InputMethod.SetIsInputMethodEnabled(target, enable);
    }

    /// <summary>只有真正可编辑的输入控件才需要 IME；只读文本框/普通控件一律关闭。</summary>
    internal static bool AcceptsIme(IInputElement? element) => element switch
    {
        TextBoxBase textBox => !textBox.IsReadOnly,
        PasswordBox => true,
        ComboBox comboBox => comboBox.IsEditable,
        _ => false,
    };
}
