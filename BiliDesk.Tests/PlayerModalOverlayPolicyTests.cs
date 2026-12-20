using System;
using System.IO;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 模态移动/缩放（按住标题栏拖动 / 拖边缘缩放）期间视频区浮层的显隐策略。
/// 要钉住的回归：刚进入视频第一次缓冲时按住标题栏拖动，浮层（连同 LoadingOverlay）被藏掉，
/// 露出没有帧的视频区 -> 整块变白，缓冲结束才恢复。
/// </summary>
public class PlayerModalOverlayPolicyTests
{
    [Fact]
    public void 正常播放且无遮罩_按老策略隐藏浮层()
    {
        Assert.False(PlayerModalOverlayPolicy.ShouldKeepOverlay(
            listenMode: false, maskVisible: false, playing: true, seeking: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 缓冲或加载等遮罩可见_必须保留浮层(bool playing)
    {
        Assert.True(PlayerModalOverlayPolicy.ShouldKeepOverlay(
            listenMode: false, maskVisible: true, playing: playing, seeking: false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void 引擎不在Playing_必须保留浮层(bool listening, bool seeking)
    {
        Assert.True(PlayerModalOverlayPolicy.ShouldKeepOverlay(
            listenMode: listening, maskVisible: false, playing: false, seeking: seeking));
    }

    [Fact]
    public void 正在跳转_即使遮罩暂未弹出也保留浮层()
    {
        Assert.True(PlayerModalOverlayPolicy.ShouldKeepOverlay(
            listenMode: false, maskVisible: false, playing: true, seeking: true));
    }

    [Fact]
    public void 聆听态_始终保留浮层()
    {
        Assert.True(PlayerModalOverlayPolicy.ShouldKeepOverlay(
            listenMode: true, maskVisible: false, playing: true, seeking: false));
    }

    [Fact]
    public void 模态拖动中浮层已藏且出现遮罩_立刻叫回浮层()
    {
        Assert.True(PlayerModalOverlayPolicy.NeedsOverlayReshow(
            modalMoving: true, overlayHidden: true, needsCover: true, infoExpanded: false));
    }

    [Theory]
    [InlineData(false, true, true, false)]  // 不在模态循环里
    [InlineData(true, false, true, false)]  // 浮层本来就显示着
    [InlineData(true, true, false, false)]  // 还没有需要盖住的理由
    [InlineData(true, true, true, true)]    // 详情栏展开态: 浮层本就该藏
    public void 任一条件不满足_不叫回浮层(bool modalMoving, bool overlayHidden, bool needsCover, bool infoExpanded)
    {
        Assert.False(PlayerModalOverlayPolicy.NeedsOverlayReshow(
            modalMoving, overlayHidden, needsCover, infoExpanded));
    }

    // ---- 源码契约: 模态钩子与四个遮罩的显隐订阅必须在位, 防止被后续重构悄悄摘掉 ----

    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln，无法定位仓库根");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(RepoRoot, Path.Combine(parts)));

    [Fact]
    public void 模态钩子使用策略判定且四个遮罩都挂了显隐回调()
    {
        var videoArea = Read("BiliDesk", "Views", "Windows", "PlayerWindow.VideoArea.cs");
        Assert.Contains("PlayerModalOverlayPolicy.ShouldKeepOverlay", videoArea);
        Assert.Contains("PlayerModalOverlayPolicy.NeedsOverlayReshow", videoArea);
        // 模态期间保留浮层时不能再去 Hide()
        Assert.Contains("ShouldKeepVideoOverlayDuringModal()", videoArea);

        var ctor = Read("BiliDesk", "Views", "Windows", "PlayerWindow.Ctor.cs");
        foreach (var mask in new[] { "LoadingOverlay", "FailOverlay", "EndOverlay", "ListenOverlay" })
            Assert.Contains(mask + ".IsVisibleChanged += OnVideoAreaMaskVisibilityChanged;", ctor);
    }
}
