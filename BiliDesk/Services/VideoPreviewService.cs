using System;
using System.Windows.Media.Imaging;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 卡片预览的"显示面"。由 <see cref="VideoCard"/> 实现, 服务只负责驱动, 不直接碰卡片控件。
/// </summary>
public interface IVideoPreviewTarget
{
    /// <summary>预览开始出画面: 把这张位图挂到卡片的预览层(UI 线程调用)。</summary>
    void OnPreviewStarted(WriteableBitmap frame);

    /// <summary>预览结束: 收起预览层, 露出封面(UI 线程调用)。</summary>
    void OnPreviewEnded();

    /// <summary>这次没能起播(取流失败/被换卡打断): 卡片保持原样即可(UI 线程调用)。</summary>
    void OnPreviewFailed();
}

/// <summary>
/// 视频卡片"悬停自动播放预览"的进程级单例 —— **libmpv 迁移期已停用（2026-12-19，阶段 C）**。
///
/// 原来这里用 LibVLC 的 vmem 软件渲染回调把预览帧写进 <see cref="WriteableBitmap"/>；
/// 换成 libmpv 后它对应的能力是 libmpv render API 的软件模式（<c>MPV_RENDER_API_TYPE_SW</c>），
/// 按迁移约定**先关、主播放稳定后再重写**（旧实现备份在
/// <c>C:\Agent\Bilidesk-work\.libmpv\VideoPreviewService.vlc.cs.txt</c>）。
///
/// 调用方（<c>App.xaml.cs</c> 的 Shutdown、<c>VideoCard</c> 的 Hover/Leave）保持不变：
/// 这里全部是空操作，卡片悬停不播预览、只显示封面；策略类（<see cref="VideoPreviewPolicy"/>）
/// 及其单测不受影响。重写时把 Hover/Leave/Shutdown 的会话管理接回 libmpv 即可。
/// </summary>
public sealed class VideoPreviewService
{
    public static VideoPreviewService Instance { get; } = new();

    private VideoPreviewService() { }

    /// <summary>迁移期停用：悬停不再起播预览。</summary>
    public void Hover(IVideoPreviewTarget target, VideoItem item, int delayMs = VideoPreviewPolicy.HoverDelayMs)
    {
    }

    /// <summary>迁移期停用：没有会话需要收尾。</summary>
    public void Leave(IVideoPreviewTarget target)
    {
    }

    /// <summary>迁移期停用：没有后台会话需要关闭。</summary>
    public void Shutdown()
    {
    }
}
