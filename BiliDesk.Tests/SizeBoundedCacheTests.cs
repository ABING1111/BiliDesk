using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 图片查看器的字节预算缓存(2026-12-12):
///   · 淘汰按"最久未使用"而不是字典顺序;
///   · 当前正在显示的那一张永不淘汰;
///   · 只剩当前张且它自己就超预算时允许暂时超限(否则等于没有缓存)。
/// </summary>
public class SizeBoundedCacheTests
{
    [Fact]
    public void 超预算时淘汰最久未使用的那张()
    {
        var cache = new SizeBoundedCache<string>(100);
        cache.Put("a", "A", 40);
        cache.Put("b", "B", 40);
        Assert.True(cache.TryGet("a", out _));   // a 变成最新
        cache.Put("c", "C", 40);                 // 100 → 需要淘汰一张

        Assert.True(cache.Contains("a"));
        Assert.False(cache.Contains("b"));
        Assert.True(cache.Contains("c"));
        Assert.Equal(80, cache.Bytes);
    }

    [Fact]
    public void 当前张即使最旧也不淘汰()
    {
        var cache = new SizeBoundedCache<string>(100);
        cache.Put("a", "A", 40, protectedKey: "a");
        cache.Put("b", "B", 40, protectedKey: "a");
        cache.Put("c", "C", 40, protectedKey: "a");

        Assert.True(cache.Contains("a"));
        Assert.False(cache.Contains("b"));
        Assert.True(cache.Contains("c"));
    }

    [Fact]
    public void 只剩当前张且自身超预算时允许暂时超限()
    {
        var cache = new SizeBoundedCache<string>(50);
        cache.Put("big", "BIG", 100, protectedKey: "big");

        Assert.True(cache.Contains("big"));
        Assert.Equal(100, cache.Bytes);
    }

    [Fact]
    public void 条数上限作为第二道保险()
    {
        var cache = new SizeBoundedCache<string>(1_000_000, maxCount: 2);
        cache.Put("a", "A", 1);
        cache.Put("b", "B", 1);
        cache.Put("c", "C", 1);

        Assert.False(cache.Contains("a"));
        Assert.True(cache.Contains("b"));
        Assert.True(cache.Contains("c"));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void 替换同一键时字节数按差值更新()
    {
        var cache = new SizeBoundedCache<string>(1000);
        cache.Put("a", "A", 40);
        cache.Put("a", "A2", 70);

        Assert.Equal(1, cache.Count);
        Assert.Equal(70, cache.Bytes);
        Assert.True(cache.TryGet("a", out var value));
        Assert.Equal("A2", value);
    }

    [Fact]
    public void 删除与清空()
    {
        var cache = new SizeBoundedCache<string>(1000);
        cache.Put("a", "A", 40);
        cache.Put("b", "B", 40);

        Assert.True(cache.Remove("a"));
        Assert.False(cache.Contains("a"));
        Assert.Equal(40, cache.Bytes);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.Bytes);
    }
}
