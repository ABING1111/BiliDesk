using System;
using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// 已下载字节区间集合(左闭右开 <c>[Start, End)</c>), 供播放缓存代理判断
/// "某段是否已在本地缓存、以及从哪里开始是缓存缺口"。
///
/// ★ 纯逻辑、无 IO, 便于单测。区间按起点有序, 加入时**自动合并重叠与相邻**区间
///   (相邻也合并: `[0,10)` + `[10,20)` → `[0,20)`), 这样相邻写入不会把区间表撑成碎片。
/// ★ 区间数量在实际播放中很少(顺序读 + 几次跳转各产生少量段), 故用有序 List 即可。
/// </summary>
public sealed class ByteRangeSet
{
    private readonly List<(long Start, long End)> _ranges = new();
    private readonly object _gate = new();

    /// <summary>已缓存的总字节数(各区间长度之和)。</summary>
    public long CachedBytes
    {
        get
        {
            lock (_gate)
            {
                long n = 0;
                foreach (var r in _ranges) n += r.End - r.Start;
                return n;
            }
        }
    }

    /// <summary>加入一段已缓存区间 <c>[start, end)</c>; 非正长度忽略。</summary>
    public void Add(long start, long end)
    {
        if (end <= start) return;
        lock (_gate)
        {
            // 跳过完全落在新区间左侧、且不相邻的区间
            var i = 0;
            while (i < _ranges.Count && _ranges[i].End < start) i++;

            long ns = start, ne = end;
            var j = i;
            while (j < _ranges.Count && _ranges[j].Start <= ne)
            {
                ns = Math.Min(ns, _ranges[j].Start);
                ne = Math.Max(ne, _ranges[j].End);
                j++;
            }
            _ranges.RemoveRange(i, j - i);
            _ranges.Insert(i, (ns, ne));
        }
    }

    /// <summary>区间 <c>[start, end)</c> 是否已被完整缓存。</summary>
    public bool IsCovered(long start, long end)
    {
        if (end <= start) return true;
        lock (_gate)
        {
            foreach (var r in _ranges)
            {
                if (r.Start <= start && end <= r.End) return true;
                if (r.Start > start) break;
            }
            return false;
        }
    }

    /// <summary>
    /// 从 <paramref name="pos"/> 起的连续已缓存末端(右开)。若 pos 不在任何区间内, 返回 pos 本身
    /// (即"从这里开始是缺口")。
    /// </summary>
    public long ContiguousEndFrom(long pos)
    {
        lock (_gate)
        {
            foreach (var r in _ranges)
            {
                if (r.Start <= pos && pos < r.End) return r.End;
                if (r.Start > pos) break;
            }
            return pos;
        }
    }

    /// <summary>清空(换源/回收时用)。</summary>
    public void Clear()
    {
        lock (_gate) _ranges.Clear();
    }

    /// <summary>
    /// 大于 <paramref name="pos"/> 的下一个已缓存区间的起点; 没有则返回 <see cref="long.MaxValue"/>。
    /// 用于把一段"缓存缺口"一次性回源到底(缺口末端 = 下一段已缓存的起点)。
    /// </summary>
    public long NextCachedStart(long pos)
    {
        lock (_gate)
        {
            foreach (var r in _ranges)
            {
                if (r.Start > pos) return r.Start;
            }
            return long.MaxValue;
        }
    }

    /// <summary>测试/诊断用: 当前区间快照。</summary>
    public IReadOnlyList<(long Start, long End)> Snapshot()
    {
        lock (_gate) return _ranges.ToArray();
    }
}
