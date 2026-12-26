using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views;

namespace BiliDesk.Helpers;

/// <summary>
/// "下载视频"这个动作的统一入口(卡片右键 / 动态卡右键 / 播放器下载按钮共用)。
///
/// 为什么集中一处: 三个入口要做的事情完全一样 —— 补 cid → 弹选择窗 → 后台下载,
/// 而 cid 的来源各不相同(列表页没有、播放器手里有)。各写一遍必然出现
/// "某个入口少了 cid 补查" 或 "某个入口忘了关窗" 这类不一致。
///
/// 下载窗支持多选分 P/剧集, 返回值是"成功落盘的文件路径列表"。
/// 单条入口可以只取第一个, 播放器按钮据此判断是否点绿。
/// </summary>
public static class DownloadActions
{
    /// <summary>
    /// 弹下载选择窗并在确认后开始下载(可多选)。
    /// </summary>
    /// <param name="cid">已知的 cid; ≤0 时窗口会先查一次视频详情(列表页的卡片都走这条)</param>
    /// <param name="preferredQn">默认选中的清晰度(播放器传当前实际清晰度; 列表页传设置里的默认画质)</param>
    /// <param name="cover">封面地址: 下载成功后写进 downloads.json, 离线缓存页显示封面</param>
    /// <param name="episodes">可选的分 P/剧集列表(播放器/番剧页有现成数据时传, 省一次详情请求)</param>
    /// <param name="currentCid">播放器正在播的那一集, 用于默认勾选; 0 = 不指定</param>
    /// <param name="ownerName">UP 主昵称(写音频标签; 空则由窗口/下载器补查)。注意与 owner(Window)区分</param>
    /// <param name="pubdate">稿件发布时间 Unix 秒(写音频年份标签, 可传 0)</param>
    /// <returns>成功落盘的文件路径(可能多条); 用户取消或全部失败返回空列表</returns>
    public static async System.Threading.Tasks.Task<List<string>> ShowAndDownloadAsync(
        string? bvid, long cid, string? title, int preferredQn, Window? owner = null,
        string? cover = null, IReadOnlyList<DownloadEpisode>? episodes = null,
        long currentCid = 0, string? ownerName = null, long pubdate = 0)
    {
        if (string.IsNullOrEmpty(bvid))
        {
            Svc.Toast.Show("缺少视频信息, 无法下载");
            return new List<string>();
        }

        // 1) 补 cid 与封面。列表页的卡片没有 cid, 只能查一次详情;
        //    窗口本身也会在 cid 缺失时补查, 这里只是顺手把标题/封面/UP 主补全。
        if (cid <= 0 && (episodes == null || episodes.Count == 0))
        {
            var (ok, err, detail) = await Svc.Api.GetVideoAsync(bvid);
            if (ok && detail != null && detail.Cid > 0)
            {
                cid = detail.Cid;
                if (string.IsNullOrWhiteSpace(title)) title = detail.Title;
                if (string.IsNullOrWhiteSpace(cover)) cover = detail.Pic;
                if (string.IsNullOrWhiteSpace(ownerName)) ownerName = detail.Owner;
                if (pubdate <= 0) pubdate = detail.Pubdate;
                if (episodes == null && detail.Pages.Count > 1)
                {
                    episodes = detail.Pages
                        .Where(page => page.Cid > 0)
                        .Select(page => new DownloadEpisode
                        {
                            Index = page.Page,
                            Cid = page.Cid,
                            Title = page.DisplayTitle,
                            DurationMs = page.DurationSec > 0 ? page.DurationSec * 1000L : 0
                        })
                        .ToList();
                }
            }
            else if (string.IsNullOrWhiteSpace(title))
            {
                Svc.Toast.Show(err ?? "获取视频信息失败, 无法下载");
                return new List<string>();
            }
        }

        // 2) 弹窗收集选择。窗口自己负责"读取清晰度/提示位置", 这里只管结果。
        var win = new DownloadWindow(bvid, cid, title, preferredQn, cover, episodes, currentCid,
            ownerName, pubdate);
        var host = owner ?? Application.Current?.MainWindow;
        if (host != null && !ReferenceEquals(host, win) && host.IsLoaded) win.Owner = host;
        // 必须在 ShowDialog 之前夹高度: CenterOwner 在 Show 那一刻按当时高度算位置,
        // 之后再变高只会向下长(底部按钮会被裁掉)。
        win.PrepareBeforeShow();

        win.ShowDialog();
        if (win.Requests == null || win.Requests.Count == 0) return new List<string>();

        // 仅封面: 不进入视频下载队列, 直接存原图(同一稿件只存一张, ImageDownloader 自动避开重名)。
        if (win.Requests[0].Output == DownloadOutput.CoverOnly)
            return await SaveCoverRequestsAsync(win.Requests);

        // 3) 后台下载(不阻塞调用方), 结果通过 Toast/进度条/系统通知反馈。
        //    这里必须 await: 播放器按钮要根据"是否成功"决定点绿, 而多选时窗口已关闭,
        //    进度仍由 DownloadProgressService 在右上角显示, 不依赖调用方等待。
        return await VideoDownloader.DownloadBatchAsync(win.Requests);
    }

    private static async System.Threading.Tasks.Task<List<string>> SaveCoverRequestsAsync(
        List<VideoDownloadRequest> requests)
    {
        var saved = new List<string>();
        foreach (var req in requests)
        {
            var path = await ImageDownloader.SaveAsync(req.Cover, req.Title);
            if (path != null) saved.Add(path);
        }

        if (saved.Count == 0)
        {
            Svc.Toast.Show("封面下载失败, 请检查网络或磁盘权限");
            return saved;
        }

        Svc.Toast.Show("已保存封面 " + Path.GetFileName(saved[0]));
        if (requests[0].OpenFolderWhenDone)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "explorer.exe", $"/select,\"{saved[0]}\"") { UseShellExecute = true });
            }
            catch { /* 定位失败不影响已保存的封面 */ }
        }
        return saved;
    }
}
