using System;
using System.IO;
using System.Linq;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>评论记录的本机存储契约: 增删、去重、倒序、持久化与损坏兜底。</summary>
public sealed class CommentRecordServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly CommentRecordService _svc;

    public CommentRecordServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "bd-crec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _svc = new CommentRecordService(_dir);
        _svc.Load();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static CommentRecord Rec(long rpid, long ctime, string msg = "hi", long oid = 100, int type = 1)
        => new() { Rpid = rpid, Oid = oid, Type = type, Ctime = ctime, Message = msg };

    [Fact]
    public void 新增按时间倒序且重复rpid覆盖()
    {
        _svc.Add(Rec(1, 100, "a"));
        _svc.Add(Rec(2, 200, "b"));
        _svc.Add(Rec(3, 150, "c"));
        Assert.Equal(new long[] { 2, 3, 1 }, _svc.Items.Select(x => x.Rpid).ToArray());

        _svc.Add(Rec(1, 300, "a2"));
        Assert.Equal(new long[] { 1, 2, 3 }, _svc.Items.Select(x => x.Rpid).ToArray());
        Assert.Equal("a2", _svc.Items[0].Message);
        Assert.Equal(3, _svc.Items.Count);
    }

    [Fact]
    public void 持久化后重新加载仍保留()
    {
        _svc.Add(new CommentRecord
        {
            Rpid = 42, Oid = 80433022, Type = 1, RootRpid = 10, ParentRpid = 10,
            Message = "test [doge]", Ctime = 1700000000, Title = "标题", Bvid = "BV1xx",
            Cover = "c", Author = "UP", SelfMid = 7
        });
        Assert.True(File.Exists(Path.Combine(_dir, "comment_records.json")));

        var reloaded = new CommentRecordService(_dir);
        reloaded.Load();
        var r = Assert.Single(reloaded.Items);
        Assert.Equal(42, r.Rpid);
        Assert.Equal(10, r.RootRpid);
        Assert.Equal("test [doge]", r.Message);
        Assert.Equal("BV1xx", r.Bvid);
        Assert.True(r.IsReply);
    }

    [Fact]
    public void 删除记录即落盘移除()
    {
        _svc.Add(Rec(1, 100));
        _svc.Add(Rec(2, 200));
        Assert.True(_svc.Remove(2));
        Assert.False(_svc.Remove(999));
        Assert.Equal(1, Assert.Single(_svc.Items).Rpid);

        var reloaded = new CommentRecordService(_dir);
        reloaded.Load();
        Assert.Equal(1, Assert.Single(reloaded.Items).Rpid);
    }

    [Fact]
    public void 损坏文件当空记录不抛异常()
    {
        File.WriteAllText(Path.Combine(_dir, "comment_records.json"), "{not json");
        var svc = new CommentRecordService(_dir);
        svc.Load();
        Assert.Empty(svc.Items);
    }

    [Fact]
    public void 无半成品文件的原子写()
    {
        _svc.Add(Rec(1, 100));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp-*"));
    }
}
