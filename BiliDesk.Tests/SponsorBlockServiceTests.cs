using System;
using System.Linq;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Tests;

/// <summary>
/// SponsorBlock 的纯函数部分(服务端数据的过滤规则)单测。
/// 数据源在 2026-12-04 停服、2026-12-12 由社区接手后恢复, 这里把"哪些片段该跳"的规则钉死,
/// 避免以后改类别表/过滤条件时把多 P 或负投票的脏数据放进来。
/// </summary>
public class SponsorBlockServiceTests
{
    private static SponsorSegment Seg(
        string uuid, long cid, string category, string action, double start, double end, int votes)
        => new()
        {
            Uuid = uuid,
            Cid = cid,
            Category = category,
            ActionType = action,
            StartSec = start,
            EndSec = end,
            Votes = votes
        };

    [Fact]
    public void Select_只保留当前分P可跳且勾选类别的片段()
    {
        var raw = new[]
        {
            Seg("ok1", 100, "sponsor", "skip", 10, 20, 5),      // 保留
            Seg("other-cid", 200, "sponsor", "skip", 1, 2, 5),  // 别的分P
            Seg("full", 100, "sponsor", "full", 0, 0, 5),       // 整片标记
            Seg("mute", 100, "sponsor", "mute", 1, 2, 5),       // 静音
            Seg("negative", 100, "sponsor", "skip", 3, 4, -1),  // 存疑标注
            Seg("not-selected", 100, "intro", "skip", 5, 6, 5), // 没勾选
            Seg("ok2", 100, "sponsor", "skip", 30, 40, 0)       // 保留
        };

        var result = SponsorBlockService.Select(raw, 100, "sponsor");

        Assert.Equal(new[] { "ok1", "ok2" }, result.Select(s => s.Uuid));
        Assert.Equal(10, result[0].StartSec);
        Assert.Equal(30, result[1].StartSec);
    }

    [Fact]
    public void Select_空类别串或空原始数据返回空()
    {
        Assert.Empty(SponsorBlockService.Select(Array.Empty<SponsorSegment>(), 100, "sponsor"));
        Assert.Empty(SponsorBlockService.Select(new[] { Seg("a", 100, "sponsor", "skip", 1, 2, 0) }, 100, ""));
    }

    [Fact]
    public void Select_忽略倒置区间()
    {
        var raw = new[] { Seg("bad", 100, "sponsor", "skip", 20, 10, 0) };
        Assert.Empty(SponsorBlockService.Select(raw, 100, "sponsor"));
    }

    [Fact]
    public void SplitCsv_去空白去重()
    {
        var set = SponsorBlockService.SplitCsv(" sponsor, intro ,,sponsor ,  ");
        Assert.Equal(2, set.Count);
        Assert.Contains("sponsor", set);
        Assert.Contains("intro", set);
    }

    [Fact]
    public void Sanitize_丢弃未知类别并在全空时回退默认()
    {
        Assert.Equal("sponsor,intro", SponsorCategories.Sanitize("sponsor,interaction_old,intro,sponsor"));
        Assert.Equal(SponsorCategories.Sponsor, SponsorCategories.Sanitize(""));
        Assert.Equal(SponsorCategories.Sponsor, SponsorCategories.Sanitize("unknown"));
    }

    [Fact]
    public void 类别表里的id都能拿到中文名和颜色()
    {
        foreach (var (id, label) in SponsorCategories.All)
        {
            Assert.True(SponsorCategories.IsKnown(id));
            Assert.Equal(label, SponsorCategories.LabelOf(id));
            Assert.StartsWith("#", SponsorCategories.MarkColorHex(id));
        }
    }
}
