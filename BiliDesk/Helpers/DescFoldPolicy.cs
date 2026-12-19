using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器简介「展开 / 收起」的纯判定逻辑(不依赖 WPF, 可直接单测)。
///
/// 2026-12-19 参考 BiliSail 重排右栏后, 简介不再默认露出六行摘要:
///   · 有简介或标签时, 默认收起, 标题右侧显示「展开简介」;
///   · 展开后正文与标签一起出现在操作栏下方, 再点「收起简介」收回;
///   · 关掉「显示相关视频」时, 下面没有推荐需要让位置 ⇒ 强制展开且不显示按钮;
///   · 既没有简介也没有标签(例如直播/本地文件/空简介) ⇒ 不占位, 也不显示按钮。
///
/// 判定仍集中在这里, 避免「按钮藏了但内容还开着」这类半截状态。
/// </summary>
public static class DescFoldPolicy
{
    /// <summary>判定结果(两个值必须一起应用)。</summary>
    /// <param name="ShowButton">是否显示「展开简介 / 收起简介」按钮</param>
    /// <param name="Expanded">应用后简介内容是否可见(关闭相关视频时可能被强制展开)</param>
    public readonly record struct Result(bool ShowButton, bool Expanded);

    /// <summary>
    /// 按「相关视频是否显示 + 用户当前的展开意图 + 是否有可展示内容」判定结果。
    /// </summary>
    /// <param name="relatedVisible">设置里是否显示相关视频(关闭时简介固定展开、不给按钮)</param>
    /// <param name="expanded">用户当前是否把简介展开(_descExpanded 这类意图值)</param>
    /// <param name="hasContent">是否有简介正文或标签</param>
    public static Result Decide(bool relatedVisible, bool expanded, bool hasContent)
    {
        if (!hasContent) return new Result(false, false);
        if (!relatedVisible) return new Result(false, true);
        return new Result(true, expanded);
    }
}
