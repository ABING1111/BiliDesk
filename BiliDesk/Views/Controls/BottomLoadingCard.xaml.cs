using System.Windows;
using System.Windows.Controls;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 首页 / 搜索 / 历史 / 稍后再看共用的底部加载小窗口。
/// 转圈由 LoadingRing 驱动；窗口放在页面滚动区之外时始终吸附底部。
/// </summary>
public partial class BottomLoadingCard : UserControl
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(BottomLoadingCard),
        new PropertyMetadata(false, OnIsActiveChanged));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(BottomLoadingCard),
        new PropertyMetadata("加载中…", OnTextChanged));

    public BottomLoadingCard()
    {
        InitializeComponent();
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((BottomLoadingCard)d).Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed;

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((BottomLoadingCard)d).Caption.Text = e.NewValue as string ?? "";
}
