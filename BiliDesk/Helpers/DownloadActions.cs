using System;
using System.Collections.Generic;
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
/// ★ 2026-12-13: 下载窗支持多选分 P/剧集, 返回值改成"成功落盘的文件路径列表"。
///   单条入口可以只取第一个(旧行为), 播放器按钮据此判断是否点绿。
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
    /// <returns>成功落盘的文件路径(可能多条); 用户取消或全部失败返回空列表</returns>
    public static async System.Threading.Tasks.Task<List<string>> ShowAndDownloadAsync(
        string? bvid, long cid, string? title, int preferredQn, Window? owner = null,
        string? cover = null, IReadOnlyList<DownloadEpisode>? episodes = null,
        long currentCid = 0)
    {
        if (string.IsNullOrEmpty(bvid))
        {
            Svc.Toast.Show("缺少视频信息, 无法下载");
            return new List<string>();
        }

        // 1) 补 cid 与封面。列表页的卡片没有 cid, 只能查一次详情;
        //    窗口本身也会在 cid 缺失时补查, 这里只是顺手把标题/封面补全。
        if (cid <= 0 && (episodes == null || episodes.Count == 0))
        {
            var (ok, err, detail) = await Svc.Api.GetVideoAsync(bvid);
            if (ok && detail != null && detail.Cid > 0)
            {
                cid = detail.Cid;
                if (string.IsNullOrWhiteSpace(title)) title = detail.Title;
                if (string.IsNullOrWhiteSpace(cover)) cover = detail.Pic;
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
        var win = new DownloadWindow(bvid, cid, title, preferredQn, cover, episodes, currentCid);
        var host = owner ?? Application.Current?.MainWindow;
        if (host != null && !ReferenceEquals(host, win) && host.IsLoaded) win.Owner = host;
        // ★ 必须在 ShowDialog 之前夹高度: CenterOwner 在 Show 那一刻按当时高度算位置,
        //   之后再变高只会向下长(用户报的"底部按钮被裁掉"就是它)。
        win.PrepareBeforeShow();

        win.ShowDialog();
        if (win.Requests == null || win.Requests.Count == 0) return new List<string>();

        // 3) 后台下载(不阻塞调用方), 结果通过 Toast/进度条/系统通知反馈。
        //    ★ 这里必须 await: 播放器按钮要根据"是否成功"决定点绿, 而多选时窗口已关闭,
        //      进度仍由 DownloadProgressService 在右上角显示, 不依赖调用方等待。
        return await VideoDownloader.DownloadBatchAsync(win.Requests);
    }
}
