using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// "离屏内容降级"的通用机制(2026-12-12 渲染压力优化)。
///
/// ★ 解决的问题: 非虚拟化的长列表里, 每个条目的正文都可能是个重控件
///   (私信气泡 = RichTextBox + FlowDocument + 全文排版),
///   容器永不销毁 ⇒ 重控件永远常驻, 内存与布局成本随列表长度线性上涨。
///
/// ★ 做法(与评论区 PlayerWindow.Comments.cs 同一套思路):
///   · 离视口足够远 ⇒ 换空模板, 销毁整棵内容视觉树, 但**冻结元素高度**;
///   · 回到视口附近 ⇒ 换回原模板重建。
///   ★ 冻结高度是硬要求: 列表内容的总高(ExtentHeight)不能因降级而变,
///     否则依赖它做补偿的滚动锚点会失真(用户看到内容跳位)。
///
/// ★ 为什么抽成公共类: 评论区(私信的前身)与私信页是同一个问题、同一套解法,
///   各自抄一遍迟早分叉(评论区那份还带着它自己的历史包袱)。
///   抽出来之后"降级/恢复"这件事只有一处实现, 真机探针也能直接驱动它验证。
/// </summary>
public static class OffscreenContent
{
    /// <summary>
    /// 一条目的降级状态。
    /// ★ 不 sealed: 使用方可以继承它挂自己的字段(私信页就这么用)。
    /// </summary>
    public class State
    {
        /// <summary>离屏时被换下来的原模板(换模板 = 销毁整棵内容视觉树)。</summary>
        public DataTemplate? OriginalTemplate;

        /// <summary>是否已经换成占位模板。</summary>
        public bool TemplateSwapped;

        /// <summary>是否已经处于"离屏已释放"状态。</summary>
        public bool Released;

        /// <summary>
        /// 退化路径用: 占位模板拿不到时, 退化成"只清正文"(清掉重控件的内容)。
        /// </summary>
        public Action? ClearContent;

        /// <summary>退化路径用: 把正文重建回来。</summary>
        public Action? RestoreContent;
    }

    /// <summary>
    /// 降级一条内容: 换空模板 ⇒ 销毁整棵内容视觉树, 并**冻结高度**。
    /// </summary>
    /// <param name="card">承载内容的容器(通常是 ContentPresenter)。</param>
    /// <param name="placeholder">空模板; 拿不到时走退化路径(只清正文)。</param>
    /// <param name="state">这条的降级状态。</param>
    /// <param name="frozenHeight">要冻结的高度(<=0 表示还没排版, 不降级)。</param>
    /// <returns>是否真的降级了。</returns>
    /// <remarks>
    /// ★ 高度拿不到就**不降级**: 冻结一个猜出来的高度会让 ExtentHeight 变化,
    ///   滚动锚点的补偿量就失真了 —— 宁可少省这点内存, 也不能让内容跳位。
    /// </remarks>
    public static bool Release(ContentPresenter card, DataTemplate? placeholder, State state, double frozenHeight)
    {
        if (state.Released) return false;
        if (frozenHeight <= 0) return false;

        if (placeholder != null && state.OriginalTemplate != null)
        {
            // 首选: 换空模板 => 销毁整棵内容视觉树。
            card.Height = frozenHeight;      // 冻结高度 => ExtentHeight 不因降级而变
            state.TemplateSwapped = true;
            card.ContentTemplate = placeholder;
            state.Released = true;
            return true;
        }

        // ★ 退化路径(占位模板拿不到): 只清正文, 仍然有效。
        //   不能"就此不降级" —— 那等于这条优化在某些宿主里完全失效。
        if (state.ClearContent == null) return false;
        card.Height = frozenHeight;
        state.ClearContent();
        state.Released = true;
        return true;
    }

    /// <summary>
    /// 恢复一条内容: 换回原模板重建(退化路径则是重建正文)。
    /// </summary>
    /// <returns>是否真的恢复了一条。</returns>
    public static bool Restore(ContentPresenter card, State state)
    {
        if (!state.Released) return false;

        card.ClearValue(FrameworkElement.HeightProperty);
        if (state.TemplateSwapped)
        {
            if (state.OriginalTemplate == null) return false;
            card.ContentTemplate = state.OriginalTemplate;
            state.TemplateSwapped = false;
        }
        else
        {
            state.RestoreContent?.Invoke();
        }
        state.Released = false;
        return true;
    }

    /// <summary>
    /// 把"就地解除降级状态"做掉: 清掉冻结的高度与本地占位模板。
    /// ★ 用在"列表整个换掉"的时候 —— 此时**不要**把原模板设回去:
    ///   列表马上要清空, 设回原模板会一次性重建所有离屏内容的视觉树,
    ///   造成一次巨大的内存与 CPU 尖峰。
    /// </summary>
    public static void Reset(ContentPresenter card, State state)
    {
        if (state.Released) card.ClearValue(FrameworkElement.HeightProperty);
        if (state.TemplateSwapped) card.ClearValue(ContentPresenter.ContentTemplateProperty);
        state.TemplateSwapped = false;
        state.Released = false;
        state.OriginalTemplate = null;
    }

    /// <summary>收集容器子树里的某类控件(退化路径要拿到正文控件)。每条只 BFS 一次。</summary>
    public static T[] Collect<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        CollectInto(root, list);
        return list.ToArray();
    }

    private static void CollectInto<T>(DependencyObject root, List<T> list) where T : DependencyObject
    {
        if (root is T typed) list.Add(typed);
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++) CollectInto(VisualTreeHelper.GetChild(root, i), list);
    }

    /// <summary>
    /// 取容器在滚动区里的上下边界(视口坐标)。
    /// </summary>
    /// <returns>量不到(还没排版/不在同一棵树)时返回 false。</returns>
    public static bool TryGetBounds(FrameworkElement element, ScrollViewer sv, out double top, out double bottom)
    {
        top = bottom = 0;
        var h = element.ActualHeight;
        if (h <= 0) return false;
        try { top = element.TransformToAncestor(sv).Transform(new Point(0, 0)).Y; }
        catch { return false; }
        if (double.IsNaN(top) || double.IsInfinity(top)) return false;
        bottom = top + h;
        return true;
    }
}