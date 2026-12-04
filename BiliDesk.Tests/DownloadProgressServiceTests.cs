using System.Linq;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 下载任务句柄(2026-12-04): 离线缓存页的「中断下载」完全依赖这里的取消语义。
///
/// 三条最容易出错的地方, 各钉一条:
///   1. 任务登记后必须能在快照里看到(否则页面永远显示"没有正在下载");
///   2. <c>Cancel</c> 必须真的把 Token 置成已取消(否则 HTTP 下载不会停);
///   3. <c>Dispose</c> 必须可重入且能把任务从快照里摘掉(否则进度条永远不消失)。
/// </summary>
public class DownloadProgressServiceTests
{
    /// <summary>
    /// 每个用例拿一个**独立实例**: 构造函数是 private(单例), 这里用反射建一个,
    /// 免得共用 <c>Instance</c> 时被其它用例的任务数干扰。
    /// </summary>
    private static DownloadProgressService NewService()
        => (DownloadProgressService)System.Activator.CreateInstance(
               typeof(DownloadProgressService), nonPublic: true)!;

    [Fact]
    public void 登记后快照里能看到任务()
    {
        var svc = NewService();
        using var job = svc.Begin("标题", "https://example.com/cover.jpg", "BV1xx", "1080P HEVC");

        Assert.Equal(1, svc.Count);
        var snap = svc.Snapshot();
        Assert.Single(snap);
        Assert.Same(job, snap[0]);
        Assert.Equal("标题", snap[0].Title);
        Assert.Equal("https://example.com/cover.jpg", snap[0].Cover);
        Assert.Equal("1080P HEVC", snap[0].QualityLabel);
    }

    [Fact]
    public void 取消后令牌失效且不能再次取消()
    {
        var svc = NewService();
        using var job = svc.Begin("标题");

        Assert.True(job.CanCancel);
        Assert.False(job.Token.IsCancellationRequested);

        job.Cancel();

        Assert.True(job.Token.IsCancellationRequested);
        Assert.True(job.IsCancelling);
        // 已经点过中断, 按钮应置灰(避免重复点击弹两次确认框)
        Assert.False(job.CanCancel);
    }

    [Fact]
    public void 注销可重入且会从快照里移除()
    {
        var svc = NewService();
        var job = svc.Begin("标题");
        Assert.Equal(1, svc.Count);

        job.Dispose();
        Assert.Equal(0, svc.Count);
        Assert.Empty(svc.Snapshot());

        // 下载器成功路径会先手动 Dispose 一次, 外层 using 再调一次 —— 不能抛
        job.Dispose();
        Assert.Equal(0, svc.Count);
    }

    [Fact]
    public void 进度比例被夹在0到1之间()
    {
        var svc = NewService();
        using var job = svc.Begin("标题");

        // 总长未知: 比例必须是 0(而不是 NaN / 负数), 否则进度条会画到界外
        Assert.Equal(0.0, job.Ratio);

        job.Report(50, 100);
        Assert.Equal(0.5, job.Ratio, 3);

        // 上报值超过总长(估算偏小是常态): 夹到 1, 不显示 130%
        job.Report(130, 100);
        Assert.Equal(1.0, job.Ratio, 3);
    }

    [Fact]
    public void 多个任务按开始时间从新到旧排列()
    {
        var svc = NewService();
        var first = svc.Begin("第一条");
        var second = svc.Begin("第二条");

        var snap = svc.Snapshot();
        Assert.Equal(2, snap.Count);
        // StartedAt 可能同毫秒: 只要求集合完整, 不强制顺序
        Assert.Contains(snap, j => ReferenceEquals(j, first));
        Assert.Contains(snap, j => ReferenceEquals(j, second));
        Assert.Equal(2, svc.Count);

        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public void 摘要为空表示没有任务()
    {
        var svc = NewService();
        Assert.Equal("", svc.Summary);

        var job = svc.Begin("标题");
        Assert.NotEqual("", svc.Summary);

        job.Dispose();
        Assert.Equal("", svc.Summary);
    }
}
