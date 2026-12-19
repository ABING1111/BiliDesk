using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 本机评论记录存储 (comment_records.json)。
///
/// 只存用户自己发表成功的评论 (含回复), 按发表时间倒序; 每条以 rpid 为唯一键。
/// 读取/规范化/落盘都收在这里, 页面只绑 <see cref="Items"/>。
/// </summary>
public sealed class CommentRecordService
{
    public static CommentRecordService Instance { get; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _dataDir;
    private bool _loaded;

    /// <summary>不传参数用真实数据目录; 单测传临时目录, 绝不碰用户文件。</summary>
    public CommentRecordService(string? dataDir = null)
    {
        _dataDir = dataDir;
    }

    private string? FilePath
    {
        get
        {
            var dir = _dataDir ?? AppPaths.DataDir;
            if (string.IsNullOrEmpty(dir)) return null;
            return Path.Combine(dir, "comment_records.json");
        }
    }

    /// <summary>记录列表, 新的在前。</summary>
    public ObservableCollection<CommentRecord> Items { get; } = new();

    /// <summary>任何增删/加载引起的变化。</summary>
    public event Action? Changed;

    /// <summary>从磁盘读入 (启动时调一次; 重复调用无副作用)。</summary>
    public void Load()
    {
        _loaded = true;
        Items.Clear();
        var path = FilePath;
        if (path == null || !File.Exists(path)) { Changed?.Invoke(); return; }
        try
        {
            var list = JsonSerializer.Deserialize<List<CommentRecord>>(File.ReadAllText(path), JsonOpts);
            if (list != null)
            {
                foreach (var r in list.Where(x => x != null && x.Rpid > 0)
                             .GroupBy(x => x.Rpid).Select(g => g.First())
                             .OrderByDescending(x => x.Ctime))
                    Items.Add(r);
            }
        }
        catch
        {
            // 文件损坏就当没有记录, 不影响使用
            Items.Clear();
        }
        Changed?.Invoke();
    }

    private void Save()
    {
        var path = FilePath;
        if (path == null) return;
        try
        {
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(Items.ToList(), JsonOpts));
        }
        catch
        {
            // 写不进去不影响评论本身
        }
    }

    /// <summary>新增一条记录; 同 rpid 已存在时覆盖并挪到正确位置。</summary>
    public void Add(CommentRecord record)
    {
        if (record == null || record.Rpid <= 0) return;
        if (!_loaded) Load();

        var old = Items.FirstOrDefault(x => x.Rpid == record.Rpid);
        if (old != null) Items.Remove(old);

        var index = 0;
        while (index < Items.Count && Items[index].Ctime >= record.Ctime) index++;
        Items.Insert(index, record);
        Save();
        Changed?.Invoke();
    }

    /// <summary>按 rpid 删除; 没有该记录时静默返回 false。</summary>
    public bool Remove(long rpid)
    {
        if (rpid <= 0) return false;
        if (!_loaded)
        {
            // 尚未加载时先读一次, 否则退出后重进会漏删磁盘里的旧记录
            Load();
        }
        var hit = Items.FirstOrDefault(x => x.Rpid == rpid);
        if (hit == null) return false;
        Items.Remove(hit);
        Save();
        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        if (Items.Count == 0) return;
        Items.Clear();
        Save();
        Changed?.Invoke();
    }
}

/// <summary>把「发表评论成功」的结果转成一条评论记录 (含开关判断与账号快照)。</summary>
public static class CommentRecordRecorder
{
    public static void Record(
        CommentPostResult result, long oid, int type, long rootRpid, long parentRpid,
        string message, string? title, string? bvid, string? cover, string? author)
    {
        // 「记录评论」开关关闭时什么都不存 (也包括删除时的对账, 见 ApiClient.DeleteCommentAsync)
        if (!SettingsStore.Instance.SaveReply) return;
        if (result == null || !result.Ok || result.Rpid <= 0) return;

        long selfMid = 0;
        var cur = SessionManager.Instance.Current;
        if (!string.IsNullOrEmpty(cur.DedeUserID)) long.TryParse(cur.DedeUserID, out selfMid);

        Svc.CommentRecords.Add(new CommentRecord
        {
            Rpid = result.Rpid,
            Oid = oid,
            Type = type > 0 ? type : 1,
            RootRpid = result.RootRpid > 0 ? result.RootRpid : rootRpid,
            ParentRpid = result.ParentRpid > 0 ? result.ParentRpid : parentRpid,
            Message = message ?? "",
            Ctime = result.Ctime > 0 ? result.Ctime : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Title = title ?? "",
            Bvid = bvid ?? "",
            Cover = cover ?? "",
            Author = author ?? "",
            SelfMid = selfMid
        });
    }
}
