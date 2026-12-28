using System.Reflection;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>「我的」下方默认展示内容(issue #206 第 2 条)的选项映射与持久化契约。</summary>
public class MineSectionPreferenceTests
{
    [Fact]
    public void 默认是我的收藏内容区且老配置与兼容值都落回默认()
    {
        Assert.Equal(MineSectionPreference.FoldersId, MineSectionPreference.DefaultId);
        Assert.Equal(MineSectionPreference.FoldersId, new AppSettings().MineDefaultPage);
        Assert.Equal(MineSectionPreference.FoldersId, new SettingsStore().MineDefaultPage);

        Assert.Equal(MineSectionPreference.FoldersId, MineSectionPreference.Normalize(null));
        Assert.Equal(MineSectionPreference.FoldersId, MineSectionPreference.Normalize(""));
        Assert.Equal(MineSectionPreference.FoldersId, MineSectionPreference.Normalize("overview"));
        Assert.Equal(MineSectionPreference.FoldersId, MineSectionPreference.Normalize("broken"));
        Assert.Equal(MineSectionPreference.HistoryId, MineSectionPreference.Normalize("HISTORY"));
    }

    [Fact]
    public void 三个候选选项文案与id往返一致()
    {
        Assert.Equal(3, MineSectionPreference.All.Length);
        foreach (var choice in MineSectionPreference.All)
        {
            Assert.Equal(choice.Label, MineSectionPreference.LabelOf(choice.Id));
            Assert.Equal(choice.Id, MineSectionPreference.IdOfLabel(choice.Label));
        }
    }

    [Fact]
    public void 配置读取清洗与快照写回成对()
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var store = new SettingsStore();
        var sanitize = typeof(SettingsStore).GetMethod("ApplySanitized", flags);
        var snapshot = typeof(SettingsStore).GetMethod("Snapshot", flags);
        Assert.NotNull(sanitize);
        Assert.NotNull(snapshot);

        sanitize!.Invoke(store, new object[] { new AppSettings { MineDefaultPage = "watchlater" } });
        Assert.Equal("watchlater", store.MineDefaultPage);
        var snap = Assert.IsType<AppSettings>(snapshot!.Invoke(store, null));
        Assert.Equal("watchlater", snap.MineDefaultPage);

        sanitize.Invoke(store, new object[] { new AppSettings { MineDefaultPage = "unknown" } });
        Assert.Equal(MineSectionPreference.DefaultId, store.MineDefaultPage);
    }
}
