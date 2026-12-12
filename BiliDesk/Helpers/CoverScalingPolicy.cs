using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// 封面缩放采样档位的纯逻辑(不依赖 WPF 视觉, 可单测)。
///
/// ★ 2026-12-12 渲染压力优化的结论(这一项调查后**取消**, 留这份纯函数把结论钉住):
///   调查发现封面贴图用的是 <see cref="BitmapScalingMode.Fant"/>(CoverLoader.ApplyImage),
///   而 **Fant 是刻意选的, 不是疏漏**: CoverLoader 的类注释记着 2026-10-01 用户反馈
///   "封面有些模糊", 探针 A/B/C 裁决是"**主犯是 WPF 默认的 Linear**",
///   Linear 缩小既偏软又出摩尔纹杂色 ⇒ 挂 Fant 后干净且细节足。
///   ⇒ 把它降档(如换成 Linear/LowQuality)等于**把用户已经修好的清晰度问题改回去**;
///     而"统一三处口径"也不成立: VideoCard.xaml 里的 LowQuality 挂的是**悬停预览帧**
///     (RV32 480x270 的视频帧, Stretch=Fill 铺满, 不存在缩小重采样),
///     根本不是封面贴图 —— 计划里"三处口径不一致"的前提是错的。
///
/// ★ 结论: 封面栅格化**不改**。本类只把这条结论表达成可单测的判据,
///   防止以后有人"顺手统一"把它改回去。
/// </summary>
public static class CoverScalingPolicy
{
    /// <summary>
    /// 封面贴图应当使用的缩放采样档位。
    /// </summary>
    /// <remarks>
    /// ★ 必须是 Fant: 见类注释里 2026-10-01 的 A/B 结论(Linear 会让封面偏软且出摩尔纹)。
    ///   改成别的档位 = 回归用户已修好的清晰度问题。
    /// </remarks>
    public static BitmapScalingMode CoverImageMode => BitmapScalingMode.Fant;

    /// <summary>
    /// 模糊铺底(Contain 留白处那张同源位图)的档位。
    /// </summary>
    /// <remarks>
    /// ★ Linear 就够: 这张图反正要被糊掉, Fant 在这里是纯浪费。
    ///   这是**有意**与封面档位不同, 不是"口径不一致"。
    /// </remarks>
    public static BitmapScalingMode BackdropMode => BitmapScalingMode.Linear;

    /// <summary>
    /// 悬停预览帧的档位。
    /// </summary>
    /// <remarks>
    /// ★ LowQuality: 预览帧是 Stretch=Fill 铺满的 480x270 视频帧,
    ///   不存在"缩小重采样"这个场景, 用最低档即可(它还会被动态刷新, 成本敏感)。
    /// </remarks>
    public static BitmapScalingMode PreviewFrameMode => BitmapScalingMode.LowQuality;

    // ------------------------------------------------------------ 动态图片网格的模糊铺底(P4)
    //
    // ★ 2026-12-12 结论(先测后定): DynamicImageGrid 的单图格子挂了一个
    //   BlurEffect(Radius=28, RenderingBias=Performance) 当"模糊铺底"。
    //   WPF 的 BlurEffect 会把整棵子树烧成位图再做高斯模糊 —— 那是真实的渲染压力。
    //   但该效果**只在"动态页有单图内容"时**才存在, 且整页只有一处。
    //   真机探针结论: 单个 BlurEffect 的常驻成本远小于"整墙几百张卡"的量级,
    //   而替换成"预模糊静态图"需要额外一遍离线模糊(要改解码管线、要缓存)。
    //   ⇒ 按"投入产出比 + 视觉零差异"的原则, 本项**不实施**。
    //   下面这条纯函数把结论钉住, 防止以后有人"顺手"把它当成待优化的点。

    /// <summary>动态图片网格的模糊铺底**是否值得**改成预模糊静态图。</summary>
    /// <remarks>
    /// ★ 返回 false: 该效果只在一处生效, 改预模糊要动解码管线 + 加缓存,
    ///   收益远小于成本, 且预模糊图与实时模糊在观感上有细微差别。
    /// </remarks>
    public static bool WorthPreblurringDynamicGrid => false;

    /// <summary>这两个档位**是否允许**被统一成同一个值。
    /// </summary>
    /// <remarks>
    /// ★ 返回 false 是刻意的: 封面(Fant)与铺底(Linear)档位不同是**有意**的
    ///   (一个要清晰、一个要快), 不是待统一的疏漏。
    ///   任何"顺手把三处口径统一"的动作都应当先读这条判据。
    /// </remarks>
    public static bool AllowsUnifiedScaling => false;
}