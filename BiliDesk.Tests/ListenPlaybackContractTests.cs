using System;
using System.IO;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「听视频」两处回归的契约测试:
///   1. ≤720P 走 durl 合流单流时 playurl 返回 audioUrl=null(如 BV1coS4zXERz 的 720P durl),
///      点「听视频」必须先按需拉 DASH 独立音轨, 拿到后再停流切换, 而不是直接报"没有音轨"。
///   2. 听视频进小窗时完整音乐面板高于小窗视口, 且普通控制栏/底部细进度均被收起,
///      必须切到保留可拖动进度条与传输行的小窗紧凑布局。
/// </summary>
public class ListenPlaybackContractTests
{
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

    private static string Slice(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"未找到起始片段: {startMarker}");
        var end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"未找到结束片段: {endMarker}");
        return source[start..end];
    }

    [Fact]
    public void 按需DASH音轨接口与主取流共用选轨规则()
    {
        var api = Read("BiliDesk", "Services", "ApiClient.Playurl.cs");
        Assert.Contains("GetDashAudioUrlAsync(", api);
        Assert.Contains("private static (string? audioUrl, JsonElement? chosenAudio, List<int> audioIds, int actualAudioId)", api);
        var method = Slice(api, "GetDashAudioUrlCoreAsync(", "/// <summary>\n    /// 从 dash 节点");
        Assert.Contains("x/player/wbi/playurl", method);
        Assert.Contains("SelectDashAudio(dash, audioTier)", method);
        Assert.DoesNotContain("FetchMuxedAsync", method);
    }

    [Fact]
    public void 点击听视频先补音轨再切聆听停流失败时不动当前播放()
    {
        var listen = Read("BiliDesk", "Views", "Windows", "PlayerWindow.Listen.cs");
        var enter = Slice(listen, "private async Task EnterListenModeAsync()", "private async Task ExitListenModeAsync()");

        var ensureIdx = enter.IndexOf("EnsureListenAudioUrlAsync(loadGen, bvid, cid)", StringComparison.Ordinal);
        var modeIdx = enter.IndexOf("_isListenMode = true;", StringComparison.Ordinal);
        var stopIdx = enter.IndexOf("await StopPlayerAsync()", StringComparison.Ordinal);
        var playIdx = enter.IndexOf("PlayMedia(BuildMedia(audioUrl, null))", StringComparison.Ordinal);
        var toastIdx = enter.IndexOf("这条视频没有可用的音轨", StringComparison.Ordinal);

        Assert.True(ensureIdx >= 0);
        Assert.True(ensureIdx < modeIdx, "补音轨应在进入聆听态之前完成");
        Assert.True(modeIdx < stopIdx);
        Assert.True(stopIdx < playIdx);
        Assert.True(toastIdx > ensureIdx, "只有补取后仍为空才提示没有音轨");
        Assert.Contains("finally", enter);
        Assert.Contains("_listenSwitching = false;", enter);
    }

    [Fact]
    public void 聆听中换片切档或地址保鲜遇到durl也补取音轨()
    {
        var loading = Read("BiliDesk", "Views", "Windows", "PlayerWindow.Loading.cs");
        var controls = Read("BiliDesk", "Views", "Windows", "PlayerWindow.Controls.cs");
        var recovery = Read("BiliDesk", "Views", "Windows", "PlayerWindow.Recovery.cs");

        Assert.Contains("await EnsureListenAudioUrlAsync(gen, _currentBvid, _currentCid)", loading);
        Assert.Contains("await EnsureListenAudioUrlAsync(_loadGen, _currentBvid, _currentCid)", controls);
        Assert.Contains("EnsureListenAudioUrlAsync(gen, bvid, cid, forceRefresh: true)", recovery);
    }

    [Fact]
    public void 小窗聆听紧凑布局保留进度滑杆时间与返回视频入口()
    {
        var xaml = Read("BiliDesk", "Views", "Windows", "PlayerWindow.xaml");
        foreach (var name in new[]
        {
            "ListenContentPanel", "ListenCoverSection", "ListenWavePanel", "ListenLyricsPanel",
            "ListenProgressRow", "ListenTransportPanel", "ListenSecondaryPanel", "ListenCompactReturnButton"
        })
            Assert.Contains($"x:Name=\"{name}\"", xaml);
        Assert.Contains("x:Name=\"ListenCompactReturnButton\"", xaml);
        Assert.Contains("Visibility=\"Collapsed\"\n                                                    Click=\"OnListenReturnClick\"", xaml);

        var listen = Read("BiliDesk", "Views", "Windows", "PlayerWindow.Listen.cs");
        var compact = Slice(listen, "private void ApplyListenCompactLayout(bool compact)", "private string FormatListenLabel()");
        Assert.Contains("SetVisible(ListenCoverSection, !compact);", compact);
        Assert.Contains("SetVisible(ListenLyricsPanel, !compact);", compact);
        Assert.Contains("SetVisible(ListenSecondaryPanel, !compact);", compact);
        Assert.DoesNotContain("ListenProgressRow.Visibility", compact);
        Assert.DoesNotContain("ListenProgressSlider.Visibility", compact);
        Assert.DoesNotContain("ListenProgressSlider.IsHitTestVisible = false", compact);

        var mini = Read("BiliDesk", "Views", "Windows", "PlayerWindow.MiniWindow.cs");
        Assert.Contains("if (_isListenMode) ApplyListenCompactLayout(true);", mini);
        Assert.Contains("if (_isListenMode) ApplyListenCompactLayout(false);", mini);
    }

    [Fact]
    public void 小窗激活点击补偿不干扰聆听面板自身的按钮和进度条()
    {
        var videoArea = Read("BiliDesk", "Views", "Windows", "PlayerWindow.VideoArea.cs");
        var activated = Slice(videoArea, "private void OnOverlayActivated(", "private void OnActivationClickTick(");
        Assert.Contains("if (_isListenMode) return;", activated);
    }
}
