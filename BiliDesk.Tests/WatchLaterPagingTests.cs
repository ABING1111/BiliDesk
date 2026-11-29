using System.Collections.Generic;
using System.Reflection;
using BiliDesk.Models;
using BiliDesk.ViewModels;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「稍后再看」分页游标的不变量(2026-11-29: VM 的补帧泵移除、改由视图 DeferredFill 分帧后)。
///
/// VM 现在只负责"往 Items 里放多少条"(数据游标 _shown), 容器生成不归它管;
/// 这里钉住 HasMore 必须严格由 _shown 与完整清单长度决定 —— 写错就会"明明还有下一页却不再加载"
/// 或"到底了还一直显示有更多"。
/// </summary>
public class WatchLaterPagingTests
{
    private const BindingFlags FieldFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static List<VideoItem> AllOf(WatchLaterViewModel vm)
        => (List<VideoItem>)typeof(WatchLaterViewModel).GetField("_all", FieldFlags)!.GetValue(vm)!;

    private static void SetShown(WatchLaterViewModel vm, int value)
        => typeof(WatchLaterViewModel).GetField("_shown", FieldFlags)!.SetValue(vm, value);

    [Fact]
    public void 每页大小是60()
    {
        var field = typeof(WatchLaterViewModel).GetField(
            "PageSize", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(60, (int)field.GetRawConstantValue()!);
    }

    [Fact]
    public void HasMore_随展示游标与清单长度变化()
    {
        var vm = new WatchLaterViewModel();
        var all = AllOf(vm);
        for (var i = 0; i < 130; i++) all.Add(new VideoItem());

        // 一条都没展示: 还有更多
        SetShown(vm, 0);
        Assert.True(vm.HasMore);

        // 展示完第一页: 仍有更多
        SetShown(vm, 60);
        Assert.True(vm.HasMore);

        // 全部展示完: 到底
        SetShown(vm, 130);
        Assert.False(vm.HasMore);
    }
}
