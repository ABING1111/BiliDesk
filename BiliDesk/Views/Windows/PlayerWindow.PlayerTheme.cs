using System.Windows;
using System.Windows.Controls;
using BiliDesk.Helpers;
using BiliDesk.Models;

using BiliDesk.Services.Playback;

namespace BiliDesk.Views;

/// <summary>
/// 播放器 · 顶栏右上角的播放器主题切换(太阳/月亮)。
///
/// 它改的是播放器主题(<see cref="ThemeService.PlayerChrome"/>): 控制栏、弹层、提示气泡、
/// 视频边带(letterbox)、聆听态画布那一整套深浅配色 —— 与「应用主题」是两件事。
/// 与设置页「通用 → 外观 → 播放器主题」下拉框读写同一个配置:
///   设置页改动 → ThemeService.PlayerChromeChanged → 这里 <see cref="UpdatePlayerThemeButton"/> 换图标;
///   这里点击 → SetPlayerChrome → 设置页下次打开读到新值。
/// 点击写的是显式 <see cref="PlayerChromeTheme.Light"/> / <see cref="PlayerChromeTheme.Dark"/>,
/// 不写 FollowApp: 否则应用主题一变播放器主题又被改回去, 这颗按钮就没有记忆。
/// 图标画的是当前状态(太阳 = 浅色 / 月亮 = 深色), 具体动作写在 ToolTip 里。
/// 字形必须写在显式 TextBlock 上: 全局隐式 TextBlock 样式带 Foreground setter,
/// 写 <c>Button.Foreground</c> 对字形无效(见 UpdateAlwaysOnTopButton 的说明)。
/// 全屏 / 小窗时顶栏整个收起, 这颗按钮自然不可见。
/// </summary>
public partial class PlayerWindow : PlayerSurface
{
    /// <summary>太阳(E706 Sunny): 当前是浅色播放器主题。</summary>
    private const string PlayerThemeLightGlyph = "\uE706";

    /// <summary>月亮(E708): 当前是深色播放器主题。别换成 E70B —— 那个字形在 Segoe Fluent 里
    /// 是一页折角的纸, 不是月亮。</summary>
    private const string PlayerThemeDarkGlyph = "\uE708";

    /// <summary>顶栏「播放器主题」按钮: 浅色 ↔ 深色, 点一次切一次。</summary>
    private void OnPlayerThemeToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        // 判据用解析后的 IsPlayerChromeLight 而不是 PlayerChrome == FollowApp:
        // 跟随应用主题时枚举值本身看不出"现在到底是哪一种", 而这里要切的是"另一种"。
        var light = ThemeService.Instance.IsPlayerChromeLight;
        ThemeService.Instance.SetPlayerChrome(light ? PlayerChromeTheme.Dark : PlayerChromeTheme.Light);
        // SetPlayerChrome 会同步触发 PlayerChromeChanged(→ UpdatePlayerThemeButton), 但那条链
        // 是事件式的、别指望顺序; 这里再显式刷一次, 保证点完立刻就是对的图标。
        UpdatePlayerThemeButton();
        Svc.Toast.Show(ThemeService.Instance.IsPlayerChromeLight ? "播放器主题: 浅色" : "播放器主题: 深色");
    }

    /// <summary>
    /// 同步顶栏「播放器主题」按钮的图标与提示(当前状态)。
    /// 幂等、可重复调用: 初始化(Loading.cs)、配色变化(OnPlayerChromeChanged)、点击之后都会走这里。
    /// 按钮/字形还没建好时直接返回: 播放器有一批"加载期就触发配色变化"的时序, 不能抛。
    /// </summary>
    private void UpdatePlayerThemeButton()
    {
        if (BtnPlayerTheme == null || PlayerThemeGlyph == null) return;
        var light = ThemeService.Instance.IsPlayerChromeLight;
        PlayerThemeGlyph.Text = light ? PlayerThemeLightGlyph : PlayerThemeDarkGlyph;
        BtnPlayerTheme.ToolTip = light
            ? "播放器主题: 浅色（点击切换到深色）"
            : "播放器主题: 深色（点击切换到浅色）";
    }
}
