using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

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
}
