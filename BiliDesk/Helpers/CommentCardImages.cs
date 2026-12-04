using System;
using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 把评论图片(<see cref="CommentPicture"/>)映射成图文网格
/// (<see cref="BiliDesk.Views.Controls.DynamicImageGrid"/>)要求的 <see cref="DynamicImage"/>。
///
/// ★ 为什么需要这层映射: 评论图片与动态图片是两套模型 ——
///   评论只给 img_src + 原始宽高, 动态那边分 Url / ThumbUrl / DetailUrl 三档。
///   评论图片没有多档尺寸, 三档统一用同一个地址即可(网格用 DetailUrl 取图)。
/// ★ 顺带过滤空地址: 接口偶尔会下发空串, 直接塞进网格会算不出宽高、图不显示。
/// </summary>
public static class CommentCardImages
{
    /// <summary>按顺序把评论图片转成动态图片; 空地址跳过, 其余保序。</summary>
    public static List<DynamicImage> ToDynamicImages(IEnumerable<CommentPicture>? pictures)
    {
        var list = new List<DynamicImage>();
        if (pictures == null) return list;

        foreach (var p in pictures)
        {
            if (p == null) continue;
            var url = p.Url ?? string.Empty;
            if (url.Length == 0) continue;

            list.Add(new DynamicImage
            {
                Url = url,
                ThumbUrl = url,
                DetailUrl = url,
                // 原始尺寸缺失(0)时保持 0 —— DynamicImageGrid 会按方形兜底,
                // 这里不能瞎填一个比例, 否则长图会被裁。
                Width = p.Width > 0 ? p.Width : 0,
                Height = p.Height > 0 ? p.Height : 0,
            });
        }
        return list;
    }

    /// <summary>评论有没有可显示的图片(已过滤空地址)。</summary>
    public static bool HasVisibleImages(IEnumerable<CommentPicture>? pictures)
        => ToDynamicImages(pictures).Count > 0;
}
