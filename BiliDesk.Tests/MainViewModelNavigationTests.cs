using BiliDesk.ViewModels;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// MainViewModel 接入页面历史后的前进 / 后退行为(2026-11-29 用户要求:
/// 鼠标侧键包含前进 / 返回页面)。侧键最终调用这里的方法。
/// </summary>
public class MainViewModelNavigationTests
{
    [Fact]
    public void 正常切页后可后退再前进()
    {
        var vm = new MainViewModel();          // 启动在首页
        vm.Navigate(PageKey.Mine);
        vm.Navigate(PageKey.History);

        Assert.True(vm.TryGoBack());
        Assert.Equal(PageKey.Mine, vm.Current);

        Assert.True(vm.TryGoForward());
        Assert.Equal(PageKey.History, vm.Current);
    }

    [Fact]
    public void 导航页之间也能后退()
    {
        var vm = new MainViewModel();
        vm.Navigate(PageKey.Settings);
        vm.Navigate(PageKey.Home);             // 从设置点导航回首页

        Assert.True(vm.TryGoBack());
        Assert.Equal(PageKey.Settings, vm.Current);
    }

    [Fact]
    public void 启动即首页且无历史时不能后退前进()
    {
        var vm = new MainViewModel();
        Assert.False(vm.TryGoBack());
        Assert.False(vm.TryGoForward());
        Assert.Equal(PageKey.Home, vm.Current);
    }

    [Fact]
    public void 重复点当前页不产生历史()
    {
        var vm = new MainViewModel();
        vm.Navigate(PageKey.Home);             // 与当前页相同

        Assert.False(vm.TryGoBack());
        Assert.Equal(PageKey.Home, vm.Current);
    }

    [Fact]
    public void 后退之后新导航会清空前进()
    {
        var vm = new MainViewModel();
        vm.Navigate(PageKey.Mine);
        Assert.True(vm.TryGoBack());
        Assert.Equal(PageKey.Home, vm.Current);

        vm.Navigate(PageKey.Follow);           // 后退后去新页 ⇒ 前进项作废
        Assert.False(vm.TryGoForward());
        Assert.Equal(PageKey.Follow, vm.Current);
    }

    [Fact]
    public void 子页面返回走来源页且保留前进项()
    {
        var vm = new MainViewModel();
        vm.Navigate(PageKey.Mine);
        vm.Navigate(PageKey.History);

        // 子页面返回按钮 / Esc 走这里: 回来源页「我的」
        Assert.True(vm.GoBackFromChild(PageKey.History));
        Assert.Equal(PageKey.Mine, vm.Current);

        // 刚离开的历史页进了前进栈, 侧键前进能回来
        Assert.True(vm.TryGoForward());
        Assert.Equal(PageKey.History, vm.Current);
    }

    [Fact]
    public void 子页面来源优先于历史顺序()
    {
        var vm = new MainViewModel();
        vm.Navigate(PageKey.Mine);
        vm.Navigate(PageKey.History);

        // 与 ResolveBackTarget 一致: 来源是「我的」
        Assert.Equal(PageKey.Mine, vm.ResolveBackTarget(PageKey.History));
        Assert.True(vm.GoBackFromChild(PageKey.History));
        Assert.Equal(PageKey.Mine, vm.Current);
    }
}
