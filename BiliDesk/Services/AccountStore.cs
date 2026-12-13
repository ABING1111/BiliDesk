using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 多账号的磁盘存储: <c>accounts/&lt;mid&gt;.json</c>(每账号一份完整 Session)
/// + <c>accounts.json</c>(索引: mid / 昵称 / 头像 / 最近使用时刻)。
///
/// ★★★ 为什么 <c>session.json</c> 仍然保留: 它继续表示"**当前生效**的会话", 格式与语义
///   完全不变。这样 <see cref="ApiClient"/>、<see cref="WebView2Service"/> 与全部
///   <c>Session.Changed</c> 订阅者都不需要知道"多账号"这件事 —— 切号只是把另一份会话
///   写进 session.json。否则就要改几十处读取点, 而每一处漏改都会变成"某个页面还是旧账号"。
///
/// ★ 账号文件与 session.json 同为明文(与现有行为一致)。要加密得引入
///   System.Security.Cryptography.ProtectedData, 那是另一个决定, 不在本次范围。
///
/// ★ 所有写入都走 <see cref="AtomicFile"/>: 切号时半份 JSON = 账号失效。
///
/// ★ 做成"可指定根目录"的实例(而不是纯静态): 单测必须能指向临时目录,
///   否则 <c>SaveIndex</c> 会覆盖用户真实的 accounts.json。
/// </summary>
public sealed class AccountStore
{
    /// <summary>生产用的那一份(根目录 = <see cref="AppPaths.DataDir"/>)。</summary>
    public static AccountStore Default { get; } = new(null);

    /// <summary>账号数量上限。够用, 也能挡住索引无限增长。</summary>
    public const int MaxAccounts = 10;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string? _root;

    /// <param name="dataDir">数据根目录; null = 用 <see cref="AppPaths.DataDir"/>(生产路径)。</param>
    public AccountStore(string? dataDir) => _root = dataDir;

    private string DataDir => _root ?? AppPaths.DataDir;

    private string IndexPath => Path.Combine(DataDir, "accounts.json");

    private string AccountsDir => Path.Combine(DataDir, "accounts");

    private string SessionPath(long mid) => Path.Combine(AccountsDir, mid + ".json");

    /// <summary>
    /// 读索引。文件不存在 / 读不懂 / schema 不认识 ⇒ 返回空列表。
    /// ★ 读不懂时**不删文件**: 它可能是用户唯一的账号列表, 留着还有人工抢救的余地;
    ///   下一次写入会覆盖它(此时列表本来就是空的), 不会把程序卡死。
    /// </summary>
    public List<AccountEntry> LoadIndex()
    {
        try
        {
            if (!File.Exists(IndexPath)) return new List<AccountEntry>();
            var text = File.ReadAllText(IndexPath);
            if (string.IsNullOrWhiteSpace(text)) return new List<AccountEntry>();
            var index = JsonSerializer.Deserialize<AccountIndex>(text, JsonOpts);
            if (index?.Accounts == null) return new List<AccountEntry>();
            // 去重 + 丢掉非法项(mid 必须是正整数), 索引脏了也不该把界面带崩
            return index.Accounts
                .Where(a => a != null && a.Mid > 0)
                .GroupBy(a => a.Mid)
                .Select(g => g.First())
                .OrderByDescending(a => a.LastUsedAt)
                .ToList();
        }
        catch
        {
            return new List<AccountEntry>();
        }
    }

    /// <summary>写索引(原子替换)。</summary>
    public void SaveIndex(IReadOnlyList<AccountEntry> accounts)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var index = new AccountIndex { Schema = 1, Accounts = accounts.ToList() };
            AtomicFile.WriteAllText(IndexPath, JsonSerializer.Serialize(index, JsonOpts));
        }
        catch
        {
            // 索引写失败不该影响会话本身(下次切号会再写一次)
        }
    }

    /// <summary>把一份会话存成某个账号。mid 取自会话的 DedeUserID。</summary>
    public bool SaveSession(Session session)
    {
        if (!long.TryParse(session.DedeUserID, out var mid) || mid <= 0) return false;
        if (string.IsNullOrEmpty(session.SessData)) return false;
        try
        {
            Directory.CreateDirectory(AccountsDir);
            AtomicFile.WriteAllText(SessionPath(mid), JsonSerializer.Serialize(session, JsonOpts));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读某个账号的会话。不存在 / 读不懂 / 没有 SESSDATA 都返回 null。</summary>
    public Session? LoadSession(long mid)
    {
        if (mid <= 0) return null;
        try
        {
            var path = SessionPath(mid);
            if (!File.Exists(path)) return null;
            var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(path), JsonOpts);
            if (s == null || string.IsNullOrEmpty(s.SessData)) return null;
            // ★ 会话里的 DedeUserID 与文件名不一致 = 文件被手改坏了, 当作不存在
            if (!long.TryParse(s.DedeUserID, out var stored) || stored != mid) return null;
            return s;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>删掉某个账号的凭据文件。</summary>
    public void DeleteSession(long mid)
    {
        if (mid <= 0) return;
        try
        {
            var path = SessionPath(mid);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉也不该挡住"从索引里移除"
        }
    }
}
