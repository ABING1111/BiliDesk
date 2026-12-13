using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 多账号的索引与凭据文件读写。
///
/// ★★ 每个用例都用**临时根目录**(<see cref="AccountStore"/> 接受 dataDir 参数):
///   绝不能指向真实 <c>%LocalAppData%\BiliDesk</c> —— 那会覆盖用户的 accounts.json。
/// </summary>
public sealed class AccountStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly AccountStore _store;

    public AccountStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "bd-acct-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new AccountStore(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const long Mid1 = 990000001;
    private const long Mid2 = 990000002;

    private static Session MakeSession(long mid, string sess = "sessdata-value")
        => new()
        {
            SessData = sess,
            BiliJct = "jct",
            DedeUserID = mid.ToString(),
            DedeUserIDCkMd5 = "ckmd5",
            Buvid3 = "buv3",
            Buvid4 = "buv4"
        };

    [Fact]
    public void 会话能存能读且字段一致()
    {
        Assert.True(_store.SaveSession(MakeSession(Mid1)));

        var loaded = _store.LoadSession(Mid1);
        Assert.NotNull(loaded);
        Assert.Equal("sessdata-value", loaded!.SessData);
        Assert.Equal(Mid1.ToString(), loaded.DedeUserID);
        Assert.Equal("buv4", loaded.Buvid4);
    }

    [Fact]
    public void 没有SESSDATA的会话不落盘()
    {
        Assert.False(_store.SaveSession(MakeSession(Mid1, sess: "")));
        Assert.Null(_store.LoadSession(Mid1));
    }

    [Fact]
    public void mid无效的会话不落盘()
    {
        var s = MakeSession(Mid1);
        s.DedeUserID = "abc";
        Assert.False(_store.SaveSession(s));
    }

    [Fact]
    public void 读不存在的账号返回null()
    {
        Assert.Null(_store.LoadSession(Mid2));
        Assert.Null(_store.LoadSession(0));
        Assert.Null(_store.LoadSession(-1));
    }

    [Fact]
    public void 会话文件里的mid与文件名不一致时视为无效()
    {
        Assert.True(_store.SaveSession(MakeSession(Mid1)));

        // 把文件内容改成另一个 mid, 模拟手改坏了
        var path = Path.Combine(_dir, "accounts", Mid1 + ".json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(MakeSession(Mid2)));

        Assert.Null(_store.LoadSession(Mid1));
    }

    [Fact]
    public void 删除账号后读不到()
    {
        Assert.True(_store.SaveSession(MakeSession(Mid1)));
        _store.DeleteSession(Mid1);
        Assert.Null(_store.LoadSession(Mid1));
    }

    [Fact]
    public void 索引去重并按最近使用倒序()
    {
        _store.SaveIndex(new List<AccountEntry>
        {
            new() { Mid = Mid1, Name = "A", LastUsedAt = 100 },
            new() { Mid = Mid2, Name = "B", LastUsedAt = 300 },
            new() { Mid = Mid1, Name = "A2", LastUsedAt = 200 }   // 重复 mid
        });

        var loaded = _store.LoadIndex();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(Mid2, loaded[0].Mid);   // 300 最前
        Assert.Equal(Mid1, loaded[1].Mid);
    }

    [Fact]
    public void 索引里的非法项被丢掉()
    {
        _store.SaveIndex(new List<AccountEntry>
        {
            new() { Mid = 0, Name = "无效" },
            new() { Mid = -5, Name = "负数" },
            new() { Mid = Mid1, Name = "正常" }
        });

        var loaded = _store.LoadIndex();
        Assert.DoesNotContain(loaded, a => a.Mid <= 0);
        Assert.Contains(loaded, a => a.Mid == Mid1);
    }

    [Fact]
    public void 索引文件损坏时返回空列表而不是抛异常()
    {
        var path = Path.Combine(_dir, "accounts.json");
        File.WriteAllText(path, "{ this is not json");
        Assert.Empty(_store.LoadIndex());
    }

    [Fact]
    public void 空目录返回空索引()
    {
        Assert.Empty(_store.LoadIndex());
    }

    [Fact]
    public void 显示名在昵称为空时退回账号号()
    {
        Assert.Equal("账号 42", new AccountEntry { Mid = 42 }.DisplayName);
        Assert.Equal("小明", new AccountEntry { Mid = 42, Name = "小明" }.DisplayName);
    }
}
