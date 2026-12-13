using System;

namespace BiliDesk.Models;

/// <summary>
/// 骨架屏占位动效的开关档位(设置页「减少动效」)。
///
/// ★ 为什么是三档而不是一个 bool:
///   一个 bool 表达不了"默认跟随系统"这个最重要的语义 —— 用户在 Windows 里
///   已经关掉了"动画效果"(辅助功能 → 视觉效果), 程序再去强制播 Pulse 就是逆行。
///   FollowSystem 读的是 <c>SystemParameters.ClientAreaAnimation</c>, 与项目里
///   已有的判据一致(见 ImagePreviewWindow.AnimateSlideAsync)。
///
/// ★ 与 Models/AppSettings 的同名属性是**读写契约**, 两处必须一致。
///   老配置缺这个字段 ⇒ 反序列化保留 FollowSystem ⇒ 行为与"跟随系统"一致。
/// </summary>
public enum SkeletonMotionMode
{
    /// <summary>跟随系统「动画效果」开关(默认)。</summary>
    FollowSystem = 0,

    /// <summary>总是播放占位动效(系统关掉动画时也播)。</summary>
    Always = 1,

    /// <summary>从不播放占位动效: 骨架静止显形, 且不做淡出(瞬时切换)。</summary>
    Never = 2,
}

/// <summary>
/// 骨架占位块的版式类别。决定 <c>SkeletonHost</c> 内部用哪套占位模板、
/// 以及占位卡的高度怎么推算。
///
/// ★ 只描述"版式形状", 不描述业务: 同一个 Video 既能服务首页推荐, 也能服务搜索结果。
/// </summary>
public enum SkeletonKind
{
    /// <summary>横封面视频卡(与 VideoCard 同构: 16:9 封面 + 两行标题 + 一行 meta)。</summary>
    Video = 0,

    /// <summary>竖封面海报卡(与 BangumiCard 同构, 卡片墙挂 Aspect=0.75)。</summary>
    Poster = 1,

    /// <summary>单行列表条目(左块 + 右侧 2~3 条线): 评论 / 私信会话 / UP 列表。</summary>
    ListRow = 2,

    /// <summary>评论条目(圆形头像 + 两行正文 + 一行 meta)。</summary>
    CommentRow = 3,

    /// <summary>纯正文段落(若干条不等宽横线): 专栏正文 / 动态详情正文。</summary>
    Lines = 4,

    /// <summary>详情页头(竖版海报块 + 标题两行 + 若干 chip): 番剧详情。</summary>
    DetailHeader = 5,

    /// <summary>
    /// 综合动态卡(与 <see cref="BiliDesk.Views.Controls.DynamicCard"/> 同构, 2026-12-14):
    /// 卡片外壳(MaxWidth=720 居中 / 圆角 12 / Padding=18,16) + 40×40 圆头像 + 昵称两行
    /// + 整宽 16:9 封面(封顶 405) + 底部三等分操作栏。
    ///
    /// ★★★ **不能**用 <see cref="ListRow"/> 顶替: 那个是"头像 + 三条线"的扁行(高 84),
    ///   一屏能铺十几条; 真实动态卡一屏只有 2~3 张。混用的表现是骨架消失瞬间高度骤变,
    ///   用户看到的就是"骨架和内容的位置对不上, 很割裂"。
    /// </summary>
    DynamicCard = 6,
}
