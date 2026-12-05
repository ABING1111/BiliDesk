using System.Collections.Generic;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 长视频弹幕的配额采样(2026-12-05)。
///
/// 锁住的核心契约: 超限时**按段均分 + 段内等间隔抽样**, 保证整条时间轴上都有弹幕 ——
/// 原来是"合并后从前往后填满就 break", 几小时的长视频后半段一条弹幕都没有。
/// </summary>
public class DanmakuQuotaTests
{
    private static List<RawDanmaku> Segment(int count, double startSecond = 0)
    {
        var list = new List<RawDanmaku>(count);
        for (var i = 0; i < count; i++)
            list.Add(new RawDanmaku(startSecond + i, "d" + i, 1));
        return list;
    }

    [Fact]
    public void 短片维持原上限()
    {
        Assert.Equal(DanmakuQuota.DefaultMax, DanmakuQuota.MaxForDuration(0));
        Assert.Equal(DanmakuQuota.DefaultMax, DanmakuQuota.MaxForDuration(60));
        Assert.Equal(DanmakuQuota.DefaultMax, DanmakuQuota.MaxForDuration(DanmakuQuota.LongVideoSeconds));
    }

    [Fact]
    public void 长视频按段放宽并封顶()
    {
        // 30 分钟 + 6 分钟(多一段) ⇒ 6000 + 500
        Assert.Equal(DanmakuQuota.DefaultMax + 500,
            DanmakuQuota.MaxForDuration(DanmakuQuota.LongVideoSeconds + 360));
        // 12 小时(接口的段数上限)也必须被 HardMax 压住
        Assert.Equal(DanmakuQuota.HardMax, DanmakuQuota.MaxForDuration(12 * 3600));
        Assert.Equal(DanmakuQuota.HardMax, DanmakuQuota.MaxForDuration(int.MaxValue));
    }

    [Fact]
    public void 每段配额按段数均分且至少一条()
    {
        Assert.Equal(6000, DanmakuQuota.PerSegmentQuota(6000, 1));
        Assert.Equal(6000, DanmakuQuota.PerSegmentQuota(6000, 0));      // 拿不到时长: 不抽样
        Assert.Equal(100, DanmakuQuota.PerSegmentQuota(1000, 10));
        Assert.Equal(1, DanmakuQuota.PerSegmentQuota(5, 100));          // 段数比上限还多: 不饿死任何一段
        Assert.Equal(0, DanmakuQuota.PerSegmentQuota(0, 10));
    }

    [Fact]
    public void 条数不超配额时原样全收()
    {
        var seg = Segment(50);
        var output = new List<RawDanmaku>();
        DanmakuQuota.SampleInto(seg, 100, output);
        Assert.Equal(50, output.Count);
    }

    [Fact]
    public void 超配额时等间隔抽样且覆盖首尾()
    {
        var seg = Segment(1000);
        var output = new List<RawDanmaku>();
        DanmakuQuota.SampleInto(seg, 10, output);

        Assert.Equal(10, output.Count);
        Assert.Equal("d0", output[0].Text);      // 开头有
        Assert.Equal("d999", output[^1].Text);   // 结尾也有(不饿死尾部)
        // 下标严格递增, 不重复
        for (var i = 1; i < output.Count; i++)
            Assert.True(output[i].Time > output[i - 1].Time);
    }

    [Fact]
    public void 抽样跳过空白文本()
    {
        var seg = new List<RawDanmaku>
        {
            new(0, "  ", 1),
            new(1, "ok", 1),
            new(2, "", 1),
            new(3, "ok2", 1),
        };
        var output = new List<RawDanmaku>();
        DanmakuQuota.SampleInto(seg, 10, output);
        Assert.Equal(2, output.Count);
        Assert.Equal("ok", output[0].Text);
        Assert.Equal("ok2", output[1].Text);
    }

    [Fact]
    public void 配额为零或空段什么都不加()
    {
        var output = new List<RawDanmaku>();
        DanmakuQuota.SampleInto(Segment(10), 0, output);
        DanmakuQuota.SampleInto(new List<RawDanmaku>(), 10, output);
        DanmakuQuota.SampleInto(null!, 10, output);
        Assert.Empty(output);
    }

    /// <summary>
    /// 端到端语义: 一条 2 小时(20 段)的视频、每段 1000 条、总上限 6000 ⇒
    /// 每一段都必须有弹幕(旧的"填满就停"会让后 14 段全空)。
    /// </summary>
    [Fact]
    public void 长视频每一段都有弹幕()
    {
        const int segments = 20;
        const int perSegment = 1000;
        var max = DanmakuQuota.MaxForDuration(2 * 3600);
        var quota = DanmakuQuota.PerSegmentQuota(max, segments);
        Assert.True(quota > 0);

        var merged = new List<RawDanmaku>();
        for (var s = 0; s < segments; s++)
        {
            var seg = Segment(perSegment, s * 360d);
            DanmakuQuota.SampleInto(seg, quota, merged);
        }

        Assert.True(merged.Count <= max);
        for (var s = 0; s < segments; s++)
        {
            var from = s * 360d;
            var inSegment = 0;
            foreach (var d in merged)
                if (d.Time >= from && d.Time < from + 360) inSegment++;
            Assert.True(inSegment > 0, $"第 {s + 1} 段没有弹幕");
        }
    }
}
