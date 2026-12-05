using System;
using System.Collections.Generic;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 窗口子类化记录表**自愈清理**的契约(2026-12-05 新增)。
///
/// ★ 要钉住的问题: <c>VideoBackdropInterop.OriginalProcs</c> 的 key 是 libvlc 每次重建 vout
///   时新建的 Static 窗口句柄, 而它原来**只写不删** —— 每开/关一次播放器、每次切清晰度/
///   最大化/全屏重建 vout 就多一条永久记录。用户"连看几小时"时只增不减。
///
/// ★ 为什么测的是 <see cref="HwndPrune"/> 而不是真窗口: 单测宿主里造不出"已销毁的 HWND"
///   (那要真的建/毁窗口), 而"该删哪些"这条规则才是会写错的地方 ——
///   判活谓词在测试里换成可控的假实现即可。
/// </summary>
public class BackdropSubclassPruneTests
{
    [Fact]
    public void 全部存活时一个都不删()
    {
        var keys = new List<IntPtr> { new(1), new(2), new(3) };
        var dead = HwndPrune.PickDeadKeys(keys, _ => true);
        Assert.Empty(dead);
    }

    [Fact]
    public void 全部已销毁时全部删掉()
    {
        var keys = new List<IntPtr> { new(1), new(2) };
        var dead = HwndPrune.PickDeadKeys(keys, _ => false);
        Assert.Equal(2, dead.Count);
    }

    [Fact]
    public void 只挑出已销毁的那些()
    {
        var keys = new List<IntPtr> { new(10), new(20), new(30) };
        // 20 是"已销毁"的
        var dead = HwndPrune.PickDeadKeys(keys, h => h != new IntPtr(20));

        Assert.Single(dead);
        Assert.Equal(new IntPtr(20), dead[0]);
    }

    [Fact]
    public void 空集合安全返回()
    {
        Assert.Empty(HwndPrune.PickDeadKeys(Array.Empty<IntPtr>(), _ => true));
    }

    [Fact]
    public void 空参数安全返回()
    {
        Assert.Empty(HwndPrune.PickDeadKeys(null!, _ => true));
        Assert.Empty(HwndPrune.PickDeadKeys(new List<IntPtr> { new(1) }, null!));
    }

    [Fact]
    public void 保留原有顺序()
    {
        var keys = new List<IntPtr> { new(3), new(1), new(2) };
        var dead = HwndPrune.PickDeadKeys(keys, _ => false);

        Assert.Equal(new IntPtr(3), dead[0]);
        Assert.Equal(new IntPtr(1), dead[1]);
        Assert.Equal(new IntPtr(2), dead[2]);
    }
}
