using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器**浅色**(压暗的中性白)关键色值的唯一来源(2026-12-16)。
///
/// ★ 为什么要有这么一个类: 视频边带(letterbox)与全屏底是**同一块区域**的三种画法 ——
///   ① Themes/Colors.Light.xaml 的 PlayerChromeVideoBackdropBrush / PlayerChromeListenSurfaceBrush;
///   ② <see cref="BackdropColorRef"/>: VideoBackdropInterop 给视频宿主窗口类刷的 GDI 笔刷(原生, 盖在最底层);
///   ③ <see cref="Backdrop"/>: PlayerWindow.Fullscreen 的全屏窗口底。
///   三处差一个字节, 缩放/进出全屏时画面四周就会露出"两种白"的接缝(2026-12-13 踩过一次)。
///   C# 这两处现在共用本类的同一个值; XAML 那边引用不到常量, 由
///   BiliDesk.Tests/PlayerLightThemeContractTests 把字面量与本类比在一起。
///
/// ★ 取值与"为什么是压暗的中性白"见 Colors.Light.xaml 里同名键的注释。
/// </summary>
public static class PlayerLightTheme
{
    /// <summary>浅色边带 / 聆听态画布 / 全屏底: 压暗的中性白 #E5E5E5(白, 但压低一档亮度)。</summary>
    public static Color Backdrop { get; } = Color.FromRgb(0xE5, 0xE5, 0xE5);

    /// <summary>
    /// 同一色的 Win32 COLORREF —— **0x00BBGGRR**, 不是 0xRRGGBB:
    /// 本值是灰阶(三通道相等), 所以 BGR 与 RGB 恰好同形, 仍是 0x00E5E5E5; 但要按 BGR 规则写,
    /// 别因为"灰阶抄反了也一样"就养成反着抄的习惯(<see cref="VideoBackdropInterop"/> 的 CreateSolidBrush 只认这个)。
    /// </summary>
    public const int BackdropColorRef = 0x00E5E5E5;

    /// <summary>同一色的 #RRGGBB 写法, 供 XAML 与契约测试对齐(小写/大写都按字面量比对)。</summary>
    public const string BackdropHex = "E5E5E5";
}
