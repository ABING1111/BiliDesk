using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// UP 主页「图文」Tab 收哪些动态。
///
/// feed/space 返回的是综合动态, 专栏解析出来是 <see cref="DynamicKind.Article"/>;
/// 图文 Tab 需同时放行 <see cref="DynamicKind.ImageText"/> 与 <see cref="DynamicKind.Article"/>。
/// 纯文字动态(<see cref="DynamicKind.Text"/>)不收: 图文 Tab 的语义是"有图的内容",
/// 纯文字请到「动态」Tab 看。
/// </summary>
public static class SpaceImagesPolicy
{
    /// <summary>这条动态是否属于 UP 主页「图文」Tab(图文 / 专栏)。</summary>
    public static bool Accepts(DynamicItem? item)
        => item?.Kind is DynamicKind.ImageText or DynamicKind.Article;
}
