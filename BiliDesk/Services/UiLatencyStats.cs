using System;
using System.Text;

namespace BiliDesk.Services;

/// <summary>
/// UI 线程**响应延迟**的直方图(2026-12-05 新增)。
///
/// ★ 要解决的问题: 项目里已经有好几处"探针"(滚动帧率、首帧耗时…), 但它们都是
///   **环境变量开关 + 一次性输出**, 而且只在被特意跑起来时才有数。
///   ⇒ 用户报"卡"的时候, 手里没有任何"平时到底多卡"的基线, 也无法验证一次优化到底有没有用。
///   本类提供**常驻、廉价、可对比**的指标: p50 / p95 / max / 长帧数。
///
/// ★ 为什么是直方图而不是保存所有样本:
///   常驻运行意味着样本量无上限(一天几十万个)。保存全部样本既吃内存又要排序。
///   分桶之后内存恒定(O(桶数)), 每个样本只是"一次数组自增"。
///   ★ 代价: 分位数是**桶内近似**(报桶的上界)。对我们的用途(判断"有没有明显变差")完全够 ——
///     我们不需要精确到毫秒, 只需要知道 p95 是 20ms 还是 200ms。
///
/// ★ 纯逻辑(不碰 Dispatcher/时钟): 由调用方把每次测到的延迟喂进来,
///   这样分桶边界、分位数、复位三条规则都能单测。
/// </summary>
public sealed class UiLatencyStats
{
    /// <summary>
    /// 分桶上界(毫秒)。最后一个桶是"≥ 最后一档"。
    /// ★ 分档按"人眼可感知的程度"来定, 不是等距:
    ///   · 16ms = 60fps 一帧; 33ms = 30fps 一帧(开始有轻微顿感);
    ///   · 100ms = 明显卡一下; 500ms = 用户会怀疑程序没响应。
    ///   等距分桶(每 50ms 一档)会把"16~33ms"这段最要命的信息糊在一起。
    /// </summary>
    private static readonly int[] BucketUpperMs = { 16, 33, 50, 100, 250, 500 };

    /// <summary>桶数 = 上界档数 + 1(最后那个是"≥ 500ms"的溢出桶)。</summary>
    private static readonly int BucketCount = BucketUpperMs.Length + 1;

    private readonly int[] _buckets = new int[BucketCount];

    /// <summary>样本总数。</summary>
    private int _count;

    /// <summary>累计最大值(毫秒)。</summary>
    private int _maxMs;

    /// <summary>长帧阈值: 超过它就认为"用户能察觉到卡"(与既有 ScrollFrameProbe 的 33ms 对齐)。</summary>
    private const int LongFrameMs = 33;

    /// <summary>累计样本数。</summary>
    public int Count => _count;

    /// <summary>累计最大值(毫秒); 0 = 还没有样本。</summary>
    public int MaxMs => _maxMs;

    /// <summary>
    /// 喂一个延迟样本(毫秒)。
    /// ★ 负数/0 直接忽略: 那不是"延迟", 是时钟抖动或调用方算错了。
    /// </summary>
    public void Add(int latencyMs)
    {
        if (latencyMs <= 0) return;

        var idx = BucketCount - 1;   // 默认落溢出桶
        for (var i = 0; i < BucketUpperMs.Length; i++)
        {
            if (latencyMs <= BucketUpperMs[i]) { idx = i; break; }
        }

        _buckets[idx]++;
        _count++;
        if (latencyMs > _maxMs) _maxMs = latencyMs;
    }

    /// <summary>
    /// 取某个分位数(0~1)的**桶上界**(毫秒)。没有样本返回 0。
    /// ★ 返回的是上界而不是精确值: 见类注释里的取舍说明。
    /// </summary>
    public int Percentile(double q)
    {
        if (_count == 0) return 0;
        if (q <= 0) q = 0;
        if (q >= 1) return _maxMs > 0 ? _maxMs : BucketUpperMs[^1];

        // 目标名次(1-based): ceil(count * q), 至少 1
        var rank = (int)Math.Ceiling(_count * q);
        if (rank < 1) rank = 1;

        var seen = 0;
        for (var i = 0; i < BucketCount; i++)
        {
            seen += _buckets[i];
            if (seen < rank) continue;
            // 命中这个桶: 溢出桶报"至少 max"更诚实, 报一个假上界反而误导
            return i < BucketUpperMs.Length ? BucketUpperMs[i] : Math.Max(_maxMs, BucketUpperMs[^1]);
        }
        return Math.Max(_maxMs, BucketUpperMs[^1]);
    }

    /// <summary>超过 <see cref="LongFrameMs"/> 的样本数(用户能察觉的卡顿次数)。</summary>
    public int LongFrameCount
    {
        get
        {
            var n = 0;
            for (var i = 0; i < BucketCount; i++)
            {
                // 桶 i 的上界 > LongFrameMs ⇒ 该桶全部算长帧;
                // 上界 == LongFrameMs 的桶里可能混着"正好 33ms"的样本, 但按上界口径它不算超,
                // 与 ScrollFrameProbe 的 "> 33" 语义保持一致。
                if (i < BucketUpperMs.Length && BucketUpperMs[i] <= LongFrameMs) continue;
                n += _buckets[i];
            }
            return n;
        }
    }

    /// <summary>清空(每次汇报完之后调, 让下一分钟独立统计)。</summary>
    public void Reset()
    {
        Array.Clear(_buckets, 0, _buckets.Length);
        _count = 0;
        _maxMs = 0;
    }

    /// <summary>一行摘要(写诊断日志用)。</summary>
    public string Describe()
    {
        if (_count == 0) return "无样本";
        return $"样本={_count} p50={Percentile(0.50)}ms p95={Percentile(0.95)}ms " +
               $"max={MaxMs}ms 长帧(>{LongFrameMs}ms)={LongFrameCount}";
    }

    /// <summary>
    /// 详细分桶(排查时看分布形状用)。
    /// </summary>
    public string DescribeBuckets()
    {
        if (_count == 0) return "无样本";
        var sb = new StringBuilder();
        for (var i = 0; i < BucketCount; i++)
        {
            if (_buckets[i] == 0) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(i < BucketUpperMs.Length ? $"≤{BucketUpperMs[i]}ms" : $"≥{BucketUpperMs[^1]}ms");
            sb.Append('=').Append(_buckets[i]);
        }
        return sb.ToString();
    }
}
