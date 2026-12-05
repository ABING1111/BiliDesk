using System;
using System.IO;
using System.Threading;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 后台合并写的契约(2026-12-05 新增)。
///
/// ★ 这个组件承载的是**用户数据**(播放进度 / 动态已读基准), 所以每一条语义都必须钉住:
///   ① 合并写: 连点/连拖时只落最后一次, 不产生 N 次磁盘 IO;
///   ② 版本作废: 旧内容不能覆盖新内容(否则"改了设置下次启动又变回去");
///   ③ Flush 排空: 退出前必须真的落盘, 不能只排进后台队列;
///   ④ 写失败不吞掉 dirty 语义 —— 失败计数要能看出来。
///
/// ★ 这里用真实临时文件而不是内存假文件: 被测的正是"文件最终内容对不对",
///   换成假文件就把最有价值的那一层(原子替换)测没了。
/// </summary>
public class AsyncFileWriterTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;

    public AsyncFileWriterTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "bd-afw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "data.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 测试清理尽力而为 */ }
    }

    [Fact]
    public void 写入之后Flush能读到内容()
    {
        var w = new AsyncFileWriter(_path);
        w.Post("{\"a\":1}");
        w.Flush();

        Assert.True(File.Exists(_path));
        Assert.Equal("{\"a\":1}", File.ReadAllText(_path));
    }

    [Fact]
    public void 连续Post只保留最后一次()
    {
        var w = new AsyncFileWriter(_path);
        for (var i = 0; i < 50; i++) w.Post("{\"n\":" + i + "}");
        w.Flush();

        // 最终内容必须是最后一个值(合并写不能把中间某个值留在盘上)
        Assert.Equal("{\"n\":49}", File.ReadAllText(_path));
    }

    [Fact]
    public void Flush之后立刻Post也能落盘()
    {
        // 模拟"退出前 Flush, 之后又有一次写"的边界: 不能因为队列标记没还回来就丢掉
        var w = new AsyncFileWriter(_path);
        w.Post("first");
        w.Flush();
        Assert.Equal("first", File.ReadAllText(_path));

        w.Post("second");
        w.Flush();
        Assert.Equal("second", File.ReadAllText(_path));
    }

    [Fact]
    public void 没有写过时Flush不创建文件()
    {
        var w = new AsyncFileWriter(_path);
        w.Flush();
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void 空内容被忽略()
    {
        var w = new AsyncFileWriter(_path);
        w.Post(null!);
        w.Flush();
        Assert.False(File.Exists(_path));
        Assert.Equal(0, w.WriteCount);
    }

    [Fact]
    public void 多线程并发Post不抛异常且最终值是其中之一()
    {
        var w = new AsyncFileWriter(_path);
        var threads = new Thread[8];
        for (var t = 0; t < threads.Length; t++)
        {
            var id = t;
            threads[t] = new Thread(() =>
            {
                for (var i = 0; i < 200; i++) w.Post($"t{id}-{i}");
            });
        }
        foreach (var th in threads) th.Start();
        foreach (var th in threads) th.Join();

        w.Flush();

        Assert.True(File.Exists(_path));
        var text = File.ReadAllText(_path);
        // 不能是半个内容/空文件 —— 必须能对上一个完整的写入值
        Assert.Matches(@"^t\d-\d+$", text);
    }

    [Fact]
    public void 目标目录不存在时计入失败而不抛异常()
    {
        // 目录不存在 ⇒ AtomicFile 会抛 ⇒ 本类必须吞掉并计数(调用方是"顺手存一下"的路径)
        var bad = Path.Combine(_dir, "no-such-dir", "x.json");
        var w = new AsyncFileWriter(bad);

        w.Post("{}");
        w.Flush();      // 不应抛出

        Assert.True(w.FailureCount > 0);
        Assert.Equal(0, w.WriteCount);
    }

    [Fact]
    public void 成功写入计入WriteCount()
    {
        var w = new AsyncFileWriter(_path);
        w.Post("a");
        w.Flush();
        Assert.True(w.WriteCount >= 1);
        Assert.Equal(0, w.FailureCount);
    }

    [Fact]
    public void 覆盖已有文件()
    {
        File.WriteAllText(_path, "old-content-longer-than-new");
        var w = new AsyncFileWriter(_path);
        w.Post("new");
        w.Flush();
        Assert.Equal("new", File.ReadAllText(_path));
    }

    [Fact]
    public void 路径为空抛参数异常()
    {
        Assert.Throws<ArgumentNullException>(() => new AsyncFileWriter(null!));
    }
}
