using System;
using System.IO;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// issue #208: 一键三连把视频收藏进默认夹后，_favFolders 缓存里仍是收藏前的 HasVideo=false，
/// 导致随后点击「收藏」时 FavFolderPickerWindow 没有预勾选实际所在的收藏夹。
/// 三连写入收藏成功后必须同步刷新这份缓存，且只在当前视频未切换时回写。
/// </summary>
public class FavoriteFolderCacheTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("未找到 BiliDesk.sln，无法定位仓库根目录");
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
    public void 三连收藏成功后同步勾选状态与收藏夹缓存()
    {
        var actions = Read("BiliDesk", "Views", "Windows", "PlayerWindow.Actions.cs");
        var combo = Slice(actions, "private async Task RunTripleComboAsync()", "private void OnCoinClick(");
        var favStep = Slice(combo, "// 3) 收藏到默认收藏夹", "if (_closing) return;");

        // 新收藏成功后必须把目标夹标记为已收藏，并用最新 folders 覆盖缓存
        Assert.Contains("if (ok2) target.HasVideo = true;", favStep);
        Assert.Contains("if (aid == _aid && target.HasVideo)", favStep);
        Assert.Contains("_favFolders = folders;", favStep);
        Assert.Contains("_favFoldersAid = aid;", favStep);
        Assert.Contains("SetFavorited(true);", favStep);
        Assert.DoesNotContain("_isFavorited = true;", favStep);

        // 缓存写入发生在 DealFavoriteAsync 之后，确保写入的是收藏后的状态
        var dealIdx = favStep.IndexOf("DealFavoriteAsync(", StringComparison.Ordinal);
        var cacheIdx = favStep.IndexOf("_favFolders = folders;", StringComparison.Ordinal);
        Assert.True(dealIdx >= 0 && dealIdx < cacheIdx);
    }

    [Fact]
    public void 勾选窗读取同一份缓存且手动提交后作废缓存()
    {
        var states = Read("BiliDesk", "Views", "Windows", "PlayerWindow.States.cs");
        var click = Slice(states, "private async void OnFavoriteClick(", "private void InvalidateFavFolderCache()");

        Assert.Contains("var folders = _favFoldersAid == aid ? _favFolders : null;", click);
        Assert.Contains("new FavFolderPickerWindow(folders, _videoTitle)", click);
        Assert.Contains("InvalidateFavFolderCache();", click);
    }
}
