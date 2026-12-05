using System;
using System.Collections.Generic;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 预览 playurl 缓存**淘汰规则**的契约(2026-12-05 新增)。
///
/// ★ 要钉住的问题: 这张表原来只写不删 —— 条目过期后不再被命中, 但一直留在字典里
///   (每条还带着一个完整的带签名 URL)。用户"首页滑一天 / 反复搜不同关键词"时只增不减。
///   "有 TTL 但没有回收"是最容易被误认为"已经处理过了"的一类泄漏。
/// </summary>
public class VideoPreviewCacheEvictionTests
{
    private const int Ttl = VideoPreviewPolicy.UrlCacheMs;

    [Fact]
    public void 没到水位不清理()
    {
        Assert.False(VideoPreviewPolicy.ShouldSweep(0));
        Assert.False(VideoPreviewPolicy.ShouldSweep(VideoPreviewPolicy.UrlCacheSweepAt));
        Assert.True(VideoPreviewPolicy.ShouldSweep(VideoPreviewPolicy.UrlCacheSweepAt + 1));
    }

    [Fact]
    public void 空集合没有可淘汰项()
    {
        var evict = VideoPreviewPolicy.PickEvictions(
            Array.Empty<(string, long)>(), 1_000, 10);
        Assert.Empty(evict);
    }

    [Fact]
    public void 过期条目一律淘汰()
    {
        var now = 1_000_000L;
        var entries = new List<(string Key, long CachedAt)>
        {
            ("fresh", now - 1_000),          // 还新
            ("expired", now - Ttl - 1),      // 过期
            ("expired2", now - Ttl * 2),     // 过期
        };

        var evict = VideoPreviewPolicy.PickEvictions(entries, now, keep: 100);

        Assert.Contains("expired", evict);
        Assert.Contains("expired2", evict);
        Assert.DoesNotContain("fresh", evict);
    }

    [Fact]
    public void 全部新鲜但超上限时淘汰最旧的()
    {
        var now = 1_000_000L;
        var entries = new List<(string Key, long CachedAt)>
        {
            ("oldest", now - 4_000),
            ("middle", now - 2_000),
            ("newest", now - 1_000),
        };

        var evict = VideoPreviewPolicy.PickEvictions(entries, now, keep: 2);

        Assert.Single(evict);
        Assert.Equal("oldest", evict[0]);
    }

    [Fact]
    public void 不超上限时一个都不淘汰()
    {
        var now = 1_000_000L;
        var entries = new List<(string Key, long CachedAt)>
        {
            ("a", now - 1_000),
            ("b", now - 2_000),
        };

        Assert.Empty(VideoPreviewPolicy.PickEvictions(entries, now, keep: 5));
    }

    [Fact]
    public void 淘汰数量正好把条目压到上限()
    {
        var now = 1_000_000L;
        var entries = new List<(string Key, long CachedAt)>();
        for (var i = 0; i < 100; i++) entries.Add(("k" + i, now - i * 10));

        var evict = VideoPreviewPolicy.PickEvictions(entries, now, keep: 64);

        Assert.Equal(36, evict.Count);
        Assert.Equal(64, 100 - evict.Count);
        // 被淘汰的必须是最旧的那一批(k99 的 CachedAt 最小)
        Assert.Contains("k99", evict);
        Assert.DoesNotContain("k0", evict);
    }

    [Fact]
    public void 时钟回拨时条目按过期处理()
    {
        // now 小于写入时刻(时钟回拨 / 测试构造): IsCacheFresh 判失效, 应当被淘汰
        var now = 1_000L;
        var entries = new List<(string Key, long CachedAt)> { ("future", 5_000) };

        var evict = VideoPreviewPolicy.PickEvictions(entries, now, keep: 100);

        Assert.Contains("future", evict);
    }

    [Fact]
    public void keep为零时全部淘汰()
    {
        var now = 1_000_000L;
        var entries = new List<(string Key, long CachedAt)>
        {
            ("a", now - 1_000),
            ("b", now - 2_000),
        };

        var evict = VideoPreviewPolicy.PickEvictions(entries, now, keep: 0);

        Assert.Equal(2, evict.Count);
    }
}
