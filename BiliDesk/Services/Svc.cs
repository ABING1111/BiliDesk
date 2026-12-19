using BiliDesk.Helpers;
using BiliDesk.Services;

namespace BiliDesk;

/// <summary>全局服务入口(简易服务容器)</summary>
public static class Svc
{
    public static ThemeService Theme => ThemeService.Instance;
    public static SettingsStore Settings => SettingsStore.Instance;
    /// <summary>快捷键映射与改绑(设置页「快捷键」Tab / 播放器 / 主界面共用)</summary>
    public static ShortcutService Shortcuts => ShortcutService.Instance;
    public static SessionManager Session => SessionManager.Instance;
    public static SearchHistoryService SearchHistory => SearchHistoryService.Instance;
    /// <summary>两个搜索入口共用的联想词状态(防抖/旧响应丢弃/加载与错误态)</summary>
    public static SearchSuggestionService SearchSuggestions => SearchSuggestionService.Instance;
    public static ToastService Toast => ToastService.Instance;
    /// <summary>下载进度中心: 同时下多个视频时合并成一条稳定进度, 见 issue #38</summary>
    public static DownloadProgressService DownloadProgress => DownloadProgressService.Instance;
    /// <summary>下载产物的元数据索引(封面/清晰度/时长), 离线缓存页用它显示封面</summary>
    public static DownloadedVideoStore DownloadedVideos => DownloadedVideoStore.Instance;
    public static ApiClient Api { get; } = new();
    /// <summary>「这一季我追了吗」的查询与缓存(详情页追番按钮的状态来源)</summary>
    public static BangumiFollowCache BangumiFollow => BangumiFollowCache.Instance;
    /// <summary>扫码登录接口(不带会话 Cookie, 见 PassportService 的说明)</summary>
    public static PassportService Passport => PassportService.Instance;
    public static WebView2Service WebView2 { get; } = new();
    public static PlayerService Player { get; } = new();
    /// <summary>赞助片段标注数据源(SponsorBlock 兼容服务端, 社区接手的 BiliFlashDrop)</summary>
    public static SponsorBlockService SponsorBlock => SponsorBlockService.Instance;
    /// <summary>视频线路(CDN)测速与选择, 设置页可配</summary>
    public static CdnService Cdn => CdnService.Instance;
    public static HistorySyncService HistorySync => HistorySyncService.Instance;
    /// <summary>本机播放进度记录与自动续播</summary>
    public static PlaybackProgressService PlaybackProgress => PlaybackProgressService.Instance;
    /// <summary>应用级 UP 主动态新消息检测(导航栏红点 / 动态页排序)</summary>
    public static DynamicNotifyService DynamicNotify => DynamicNotifyService.Instance;
    /// <summary>评论输入框的表情面板数据(视频评论区与图文动态评论区共用一份缓存)</summary>
    public static CommentEmoteService CommentEmotes => CommentEmoteService.Instance;
    /// <summary>无痕浏览模式状态(搜索/播放/阅读记录不落盘, 主动操作照常)</summary>
    public static IncognitoService Incognito => IncognitoService.Instance;
    /// <summary>本机评论记录(自己发表成功的评论)</summary>
    public static CommentRecordService CommentRecords => CommentRecordService.Instance;
    /// <summary>
    /// UI 线程冻结看门狗: 窗口冻住时由它从后台线程发现冻结并把现场写进日志
    /// (见 UiFreezeWatchdog 的说明)。
    /// 可空: 测试宿主不跑完整启动流程, 不会创建它。
    /// </summary>
    public static UiFreezeWatchdog? FreezeWatchdog { get; set; }

    /// <summary>
    /// UI 线程延迟的常驻监控。
    ///
    /// 与 <see cref="FreezeWatchdog"/> 的分工: 那个抓"灾难级"冻结(>5s, 带现场快照);
    /// 这个抓"日常手感"(几十毫秒的持续卡顿, 出 p50/p95/max 统计),
    /// 为"这次优化到底有没有用"提供客观对比数据。
    /// 可空: 测试宿主不跑完整启动流程, 不会创建它。
    /// </summary>
    public static UiLatencyMonitor? UiLatency { get; set; }

    public static NavigationDispatcher? Navigate { get; set; }
}
