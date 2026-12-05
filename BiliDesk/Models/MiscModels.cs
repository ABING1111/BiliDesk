using System;

namespace BiliDesk.Models;

// ★ 2026-11-07 由 Models.cs 拆分而来(纯移动、零逻辑改动)。本文件: 杂项: 离线缓存条目 / 主题与材质枚举 / UrlUtil

/// <summary>
/// 离线缓存里的一条本地视频文件。
/// 它对应下载目录里的一个真实文件, 不是从接口拿到的数据。
/// </summary>
public class CacheEntry
{
    public string FilePath { get; set; } = "";
    public string Name { get; set; } = "";
    public string SizeText { get; set; } = "";
    public string TimeText { get; set; } = "";

    /// <summary>原始字节数(算总占用用, 不显示)</summary>
    public long Bytes { get; set; }

    /// <summary>
    /// 封面地址(2026-12-04 新增)。来自 <see cref="Services.DownloadedVideoStore"/> ——
    /// 下载完成那一刻记下的接口封面。空串 = 旧文件没记录过, 界面显示占位图。
    /// </summary>
    public string Cover { get; set; } = "";

    /// <summary>清晰度标签(如 "1080P HEVC"), 空串时界面不显示那一枚小标签。</summary>
    public string QualityText { get; set; } = "";

    /// <summary>时长角标(如 "12:34"), 0 时为空串。</summary>
    public string DurationText { get; set; } = "";

    /// <summary>标题(记录里的原始标题; 缺记录时等于 <see cref="Name"/>)</summary>
    public string Title { get; set; } = "";
}

/// <summary>外观模式</summary>
public enum AppTheme
{
    System,
    Light,
    Dark
}

/// <summary>
/// 窗口背景材质变体(2026-10-06 新增)。
///
/// ★★★ 为什么做这个而不是"模糊度": 系统**没有**任何 API 能改模糊半径
///   (模糊半径是 DWM 写死的内部常量, 唯一能改的办法是注入 dwm.exe hook 私有符号, 普通应用做不到)。
///   而"用哪种材质"是**官方开放**的 —— <c>DWMWA_SYSTEMBACKDROP_TYPE</c> 就是这个选择器。
///   这是唯一既真实、又观感差异明显的可控项, 所以把这一层开放给用户。
///
/// ★ 枚举值**直接等于** DWMWA_SYSTEMBACKDROP_TYPE 的取值(DWMSBT_*), 下发时不做映射 ——
///   少一层转换就少一处能写错的地方。★ 别改这些数字。
/// </summary>
public enum BackdropMaterial
{
    /// <summary>无材质: 窗口保持全透明(不申请任何 DWM 材质, 桌面直接透出、不模糊)。</summary>
    None = 1,

    /// <summary>
    /// 云母(Mica, 2)。★ 它是**不透明**的: 只采样一次桌面壁纸、且**从不透出后面的窗口**。
    /// 所以选它等于放弃"透出桌面"这个效果, 换来的是更沉稳的壁纸色调。
    /// </summary>
    Mica = 2,

    /// <summary>亚克力(Acrylic, 3) —— 默认。真·半透明磨砂, 实时透出桌面内容。</summary>
    Acrylic = 3,

    /// <summary>云母 Alt / 标签页材质(Tabbed, 4)。同样是壁纸基调的不透明材质, 层次比云母更平。</summary>
    MicaAlt = 4
}

/// <summary>
/// 首页「推荐」tab 的算法来源。
///
/// 两边是**两套不同的服务端模型**, 不是同一个接口换参数:
///   · <see cref="App"/> —— B 站手机客户端首页推荐流(app.bilibili.com/x/v2/feed/index)。
///     每次 10 条, 用 `idx` 游标 + `pull` 往下翻(见 Helpers/AppRecommendCursor)。
///     第三方客户端拿到的是 App 首页流; 按历史实测, 内容可能比网页版更通用。
///   · <see cref="Web"/> —— 浏览器网页版「为你推荐」(wbi/index/top/feed/rcmd)。
///     单次最多 30 条, 通常更贴网页端口味。
///
/// ★ 2026-10-03 曾因 App 端接口对第三方客户端不提供个性化而删除该选择;
///   现在按用户要求恢复, 默认仍为 Web, 并在设置页如实说明差异。
/// </summary>
public enum RecommendSource
{
    App = 0,
    Web = 1
}

/// <summary>
/// LibVLC 的视频输出模块(2026-11-20, issue #98)。
///
/// ★ Auto(默认)= 让 libvlc 自己挑, Windows 上通常是 Direct3D 11。
/// ★ 为什么要开放切换: NVIDIA App 的"游戏内叠加"会挂到创建了 D3D 交换链的进程上,
///   而用户报"启动后首次打开视频会弹出 NVIDIA 覆盖层, 像被识别成游戏"。
///   OpenGL(direct3d9 之外的 glwin32)在不创建 DXGI 交换链这点上通常能绕开它。
/// ★ 这是**规避手段**: 叠加层是否出现最终由 NVIDIA App 的检测策略决定, 应用侧无法保证。
/// </summary>
public enum VideoOutputMode
{
    /// <summary>自动(不传 --vout, 交给 libvlc)</summary>
    Auto = 0,
    Direct3D11 = 1,
    Direct3D9 = 2,
    OpenGL = 3
}

/// <summary>URL 工具(纯函数, 不依赖 WPF)</summary>
public static class UrlUtil
{
    /// <summary>把 bilibili 返回的图片地址规范为 https 绝对地址</summary>
    public static string Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (url.StartsWith("//")) return "https:" + url;
        if (url.StartsWith("http://")) return "https://" + url[7..];
        return url;
    }
}

