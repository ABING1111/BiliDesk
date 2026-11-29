using System.Collections.Generic;
using BiliDesk.Helpers;
using BiliDesk.ViewModels;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 主窗口「页面访问历史」的纯逻辑(2026-11-29 用户要求: 鼠标侧键包含前进 / 返回页面)。
/// 钉死的几条浏览器式不变量:
///   · 正常访问追加历史; 重复访问当前页不新增;
///   · 后退 / 前进只移动指针, 后退后还能前进回来;
///   · 后退之后再去新页面 ⇒ 前进项清空;
///   · 超过上限丢最旧, 指针仍指向当前页。
/// </summary>
public class PageHistoryTests
{
    [Fact]
    public void 初始Seek后停在起始页且不能前后()
    {
        var h = new PageHistory();
        h.Seek(PageKey.Home);

        Assert.Equal(PageKey.Home, h.Current);
        Assert.False(h.CanGoBack);
        Assert.False(h.CanGoForward);
        Assert.Null(h.Back());
        Assert.Null(h.Forward());
    }

    [Fact]
    public void 未Seek时没有任何记录()
    {
        var h = new PageHistory();
        Assert.Null(h.Current);
        Assert.False(h.CanGoBack);
        Assert.False(h.CanGoForward);
    }

    [Fact]
    public void 连续访问后能逐页后退()
    {
        var h = new PageHistory();
        h.Seek(PageKey.Home);
        h.Navigate(PageKey.Mine);
        h.Navigate(PageKey.History);

        Assert.Equal(PageKey.History, h.Current);
        Assert.True(h.CanGoBack);
        Assert.Equal(PageKey.Mine, h.Back());
        Assert.Equal(PageKey.Home, h.Back());
        Assert.False(h.CanGoBack);
    }

    [Fact]
    public void 后退再前进回到刚才那页()
    {
        var h = new PageHistory();
        h.Seek(PageKey.Home);
        h.Navigate(PageKey.Mine);
        h.Navigate(PageKey.History);

        Assert.Equal(PageKey.Mine, h.Back());
        Assert.Equal(PageKey.History, h.Forward());
        Assert.Equal(PageKey.History, h.Current);
    }

    [Fact]
    public void 重复访问当前页不新增历史()
    {
        var h = new PageHistory();
        h.Seek(PageKey.Home);
        h.Navigate(PageKey.Home);          // 与当前页相同
        h.Navigate(PageKey.Home);

        Assert.False(h.CanGoBack);         // 没有多出历史
        Assert.Equal(PageKey.Home, h.Current);
    }

    [Fact]
    public void 后退之后访问新页_前进项清空()
    {
        var h = new PageHistory();
        h.Seek(PageKey.Home);
        h.Navigate(PageKey.Mine);
        h.Navigate(PageKey.Settings);

        Assert.Equal(PageKey.Mine, h.Back());   // 退到 Mine, Settings 成为前进项
        Assert.True(h.CanGoForward);

        h.Navigate(PageKey.Follow);             // 去新页 ⇒ 前进项清空
        Assert.False(h.CanGoForward);
        Assert.Equal(PageKey.Follow, h.Current);
    }

    [Fact]
    public void Peek不移动指针()
    {
        var h = new PageHistory();
        h.Seek(PageKey.Home);
        h.Navigate(PageKey.Mine);

        Assert.Equal(PageKey.Home, h.PeekBack);
        Assert.Null(h.PeekForward);
        Assert.Equal(PageKey.Mine, h.Current);  // Peek 之后仍在 Mine
        Assert.True(h.CanGoBack);
    }

    [Fact]
    public void 超过上限丢最旧且仍能后退满上限条()
    {
        var h = new PageHistory();
        h.Seek(PageKey.Home);

        // 交替在几页之间跳, 避免"连续相同"被当成 no-op; 总条数远超上限。
        PageKey[] cycle = { PageKey.Mine, PageKey.History, PageKey.Follow, PageKey.Settings };
        for (var i = 0; i < PageHistory.MaxEntries * 2; i++)
            h.Navigate(cycle[i % cycle.Length]);

        // 上限 50 条 ⇒ 从当前位置最多能后退 49 步。
        var steps = 0;
        while (h.Back() != null) steps++;

        Assert.Equal(PageHistory.MaxEntries - 1, steps);
    }
}
