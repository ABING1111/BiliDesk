using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class ByteRangeSetTests
{
    [Fact]
    public void Empty_NothingCovered()
    {
        var set = new ByteRangeSet();
        Assert.Equal(0, set.CachedBytes);
        Assert.False(set.IsCovered(0, 10));
        Assert.Equal(0, set.ContiguousEndFrom(0));
        Assert.Equal(5, set.ContiguousEndFrom(5));
    }

    [Fact]
    public void Add_SingleRange()
    {
        var set = new ByteRangeSet();
        set.Add(0, 10);
        Assert.Equal(10, set.CachedBytes);
        Assert.True(set.IsCovered(0, 10));
        Assert.True(set.IsCovered(0, 5));
        Assert.True(set.IsCovered(5, 10));
        Assert.False(set.IsCovered(0, 11));
        Assert.Equal(10, set.ContiguousEndFrom(0));
        Assert.Equal(10, set.ContiguousEndFrom(5));
        Assert.Equal(10, set.ContiguousEndFrom(10));   // 已在区间外 = 缺口起点
    }

    [Fact]
    public void Add_Adjacent_Merges()
    {
        var set = new ByteRangeSet();
        set.Add(0, 10);
        set.Add(10, 20);
        Assert.Equal(20, set.CachedBytes);
        var snap = set.Snapshot();
        Assert.Single(snap);
        Assert.Equal((0L, 20L), snap[0]);
    }

    [Fact]
    public void Add_Overlapping_Merges()
    {
        var set = new ByteRangeSet();
        set.Add(0, 20);
        set.Add(5, 15);
        Assert.Equal(20, set.CachedBytes);
        Assert.Single(set.Snapshot());
    }

    [Fact]
    public void Add_OverlappingExtends()
    {
        var set = new ByteRangeSet();
        set.Add(0, 10);
        set.Add(5, 25);
        Assert.Equal(25, set.CachedBytes);
        var snap = set.Snapshot();
        Assert.Single(snap);
        Assert.Equal((0L, 25L), snap[0]);
    }

    [Fact]
    public void Add_Disjoint_KeepsTwo_AndFindsGap()
    {
        var set = new ByteRangeSet();
        set.Add(0, 30);
        set.Add(40, 50);
        Assert.Equal(40, set.CachedBytes);
        Assert.Equal(2, set.Snapshot().Count);
        Assert.False(set.IsCovered(30, 40));
        Assert.Equal(30, set.ContiguousEndFrom(25));   // 25 在 [0,30) 内 → 30
        Assert.Equal(30, set.ContiguousEndFrom(30));   // 30 是缺口起点
        Assert.Equal(50, set.ContiguousEndFrom(40));   // 40 在 [40,50) 内 → 50
    }

    [Fact]
    public void Add_BridgesGap_MergesAll()
    {
        var set = new ByteRangeSet();
        set.Add(0, 30);
        set.Add(40, 50);
        set.Add(30, 40);   // 填上缺口
        Assert.Equal(50, set.CachedBytes);
        Assert.Single(set.Snapshot());
        Assert.True(set.IsCovered(0, 50));
    }

    [Fact]
    public void Add_InsertBefore_KeepsSorted()
    {
        var set = new ByteRangeSet();
        set.Add(100, 200);
        set.Add(0, 50);
        var snap = set.Snapshot();
        Assert.Equal(2, snap.Count);
        Assert.Equal((0L, 50L), snap[0]);
        Assert.Equal((100L, 200L), snap[1]);
    }

    [Fact]
    public void Add_NonPositive_Ignored()
    {
        var set = new ByteRangeSet();
        set.Add(10, 10);
        set.Add(20, 10);
        Assert.Equal(0, set.CachedBytes);
    }

    [Fact]
    public void NextCachedStart_FindsFollowingInterval()
    {
        var set = new ByteRangeSet();
        set.Add(0, 30);
        set.Add(40, 50);
        Assert.Equal(40, set.NextCachedStart(30));
        Assert.Equal(40, set.NextCachedStart(35));
        Assert.Equal(long.MaxValue, set.NextCachedStart(50));
        Assert.Equal(long.MaxValue, set.NextCachedStart(long.MaxValue));
    }

    [Fact]
    public void Clear_Empties()
    {
        var set = new ByteRangeSet();
        set.Add(0, 100);
        set.Clear();
        Assert.Equal(0, set.CachedBytes);
        Assert.Empty(set.Snapshot());
    }
}
