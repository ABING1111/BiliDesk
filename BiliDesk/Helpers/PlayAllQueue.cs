using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 「播放顺序」面板用的一条展示项(纯数据, 不依赖 WPF)。
///
/// ★ 面板要显示"第几条 / 封面 / 标题 / 时长", 而 <see cref="VideoItem"/> 缺"序号"这个
///   展示字段, 且播放器里需要一份**稳定不可变**的快照(清单在会话期间不重建)。
///   单独抽一个小模型, 顺带让 <see cref="PlayAllQueue.BuildItems"/> 可以脱离 WPF 单测。
/// </summary>
public sealed class PlayAllItem
{
    /// <summary>在本次播放全部清单里的序号(1 起), 面板左上角角标与"第几条"文案都用它。</summary>
    public int Index { get; init; }
    public string Bvid { get; init; } = "";
    public string Title { get; init; } = "";
    public string Cover { get; init; } = "";
    /// <summary>时长文本(直接用 <see cref="VideoItem.Duration"/>; 可能为空 —— 面板隐藏那一格)。</summary>
    public string Duration { get; init; } = "";
}

/// <summary>
/// 「播放全部」播放队列的**纯逻辑构造**(不依赖 WPF, 可直接单测)。
///
/// 稍后再看 / 收藏夹两个页面在点「播放全部」时, 把各自的完整清单交给这里,
/// 由它挑出真正能按顺序播放的条目:
///   · 直播间(RoomId&gt;0)不在"按顺序播放全部视频"的范围内 —— 排除;
///   · 没有 bvid 的条目播不了(失效视频等) —— 排除;
///   · 其余保持**传入顺序**(稍后再看=服务端顺序, 收藏夹=收藏时间倒序)。
///
/// ★ 不做去重: 列表里同一条视频出现多次就播多次。历史/收藏重复条目的取舍属于
///   产品语义, 这里不擅自替调用方决定。
/// </summary>
public static class PlayAllQueue
{
    /// <summary>从源清单构造可播放队列(过滤直播与空 bvid, 保持顺序)。</summary>
    public static List<VideoItem> Build(IEnumerable<VideoItem>? source)
    {
        var result = new List<VideoItem>();
        if (source == null) return result;

        foreach (var item in source)
        {
            if (item is null) continue;
            if (item.IsLive) continue;
            if (string.IsNullOrEmpty(item.Bvid)) continue;
            result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// 从源清单构造「播放顺序」展示项(过滤规则与 <see cref="Build"/> 完全一致):
    ///   · 跳过直播间 / 空 bvid(播不了, 会卡死连播);
    ///   · 保持传入顺序, 序号从 1 连续赋值 —— **不能因跳过条目而断号**, 否则面板显示的
    ///     "第几条"与真实队列下标对不上(跳转/高亮会错位)。
    /// </summary>
    public static List<PlayAllItem> BuildItems(IReadOnlyList<VideoItem>? source)
    {
        var result = new List<PlayAllItem>();
        if (source == null) return result;

        foreach (var item in source)
        {
            if (item is null) continue;
            if (item.IsLive) continue;
            if (string.IsNullOrEmpty(item.Bvid)) continue;
            result.Add(new PlayAllItem
            {
                Index = result.Count + 1,
                Bvid = item.Bvid,
                Title = item.Title ?? "",
                Cover = item.Cover ?? "",
                Duration = item.Duration ?? ""
            });
        }
        return result;
    }
}
