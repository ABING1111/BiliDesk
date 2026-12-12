using System;
using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// 按"字节预算 + 条数上限"淘汰的 LRU 缓存, 键为字符串。
///
/// ★ 为什么要有它: 图片查看器要同时留预览图、原图位图与原始字节。只按张数限制约束不住
///   内存(九宫格 9 张壁纸 vs 9 张头像差几十倍), 只按字节限制又会在连续小图时让字典无限长。
///
/// ★ <c>protectedKey</c> 是"当前正在显示"的那一张: 淘汰时永远跳过它。理由与旧实现一致 ——
///   当前张一旦被淘汰, 下一次切回来要重新下载/解码, 淘汰了等于没缓存。若只剩当前张且
///   它自己就超预算, 允许暂时超限, 等切走后再自然淘汰。
/// </summary>
public sealed class SizeBoundedCache<T>
{
    private sealed class Entry
    {
        public T Value = default!;
        public long Cost;
    }

    private readonly long _maxBytes;
    private readonly int _maxCount;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    // 最久未用在最前, 最新使用在最后
    private readonly List<string> _order = new();

    public SizeBoundedCache(long maxBytes, int maxCount = int.MaxValue)
    {
        _maxBytes = Math.Max(0, maxBytes);
        _maxCount = Math.Max(1, maxCount);
    }

    public int Count => _entries.Count;
    public long Bytes { get; private set; }

    public bool Contains(string key) => !string.IsNullOrEmpty(key) && _entries.ContainsKey(key);

    /// <summary>取值并把它标记为"最新使用"。</summary>
    public bool TryGet(string key, out T value)
    {
        if (!string.IsNullOrEmpty(key) && _entries.TryGetValue(key, out var entry))
        {
            Touch(key);
            value = entry.Value;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>
    /// 放入/替换一条, 然后按预算淘汰。
    /// <paramref name="cost"/> 由调用方按"解码后估计字节 + 编码字节"给出。
    /// </summary>
    public void Put(string key, T value, long cost, string? protectedKey = null)
    {
        if (string.IsNullOrEmpty(key)) return;
        cost = Math.Max(0, cost);

        if (_entries.TryGetValue(key, out var existing))
        {
            Bytes -= existing.Cost;
            existing.Value = value;
            existing.Cost = cost;
            Bytes += cost;
            Touch(key);
        }
        else
        {
            _entries[key] = new Entry { Value = value, Cost = cost };
            _order.Add(key);
            Bytes += cost;
        }

        Trim(protectedKey);
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrEmpty(key) || !_entries.Remove(key, out var entry)) return false;
        Bytes -= entry.Cost;
        _order.Remove(key);
        return true;
    }

    public void Clear()
    {
        _entries.Clear();
        _order.Clear();
        Bytes = 0;
    }

    private void Touch(string key)
    {
        var at = _order.IndexOf(key);
        if (at >= 0) _order.RemoveAt(at);
        _order.Add(key);
    }

    private void Trim(string? protectedKey)
    {
        while (_entries.Count > 0 && (Bytes > _maxBytes || _entries.Count > _maxCount))
        {
            var victim = -1;
            for (var i = 0; i < _order.Count; i++)
            {
                if (protectedKey != null && _order[i] == protectedKey) continue;
                victim = i;
                break;
            }

            // 只剩当前这张: 宁可在这一张上超预算, 也不要把它淘汰掉
            if (victim < 0) return;

            var key = _order[victim];
            _order.RemoveAt(victim);
            if (_entries.Remove(key, out var entry)) Bytes -= entry.Cost;
        }
    }
}
