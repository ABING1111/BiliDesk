using System.Collections.Generic;
using BiliDesk.Models;
using BiliDesk.ViewModels;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「切换账号」面板里每一行的原地刷新(2026-12-13 修"预选账号会往下移一格")。
///
/// ★ 背景: 旧实现每次 Session.Changed 都把 ObservableCollection Clear+Add 重建,
///   ItemsControl 丢掉全部容器重新生成, 用户点完那一行后整列错位。
///   现在同序时只翻 IsCurrent, 行实例必须保持不变。
/// </summary>
public sealed class AccountItemTests
{
    private static AccountEntry Entry(long mid, string name) => new() { Mid = mid, Name = name };

    [Fact]
    public void Update_保持同一实例只翻转IsCurrent()
    {
        var item = new AccountItem(Entry(1, "A"), isCurrent: true);

        item.Update(Entry(1, "A"), isCurrent: false);

        Assert.False(item.IsCurrent);
        Assert.Equal(1, item.Mid);
    }

    [Fact]
    public void Update_触发IsCurrent与DisplayName属性通知()
    {
        var item = new AccountItem(Entry(1, "A"), isCurrent: false);
        var changed = new List<string?>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        item.Update(Entry(1, "B"), isCurrent: true);

        Assert.Contains(nameof(AccountItem.IsCurrent), changed);
        Assert.Contains(nameof(AccountItem.DisplayName), changed);
        Assert.Equal("B", item.DisplayName);
        Assert.True(item.IsCurrent);
    }

    [Fact]
    public void Update_同时通知Face并刷新昵称头像()
    {
        var item = new AccountItem(
            new AccountEntry { Mid = 1, Name = "旧名", Face = "https://i0.hdslb.com/old.jpg" },
            isCurrent: false);
        var changed = new List<string?>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        item.Update(
            new AccountEntry { Mid = 1, Name = "新名", Face = "https://i0.hdslb.com/new.jpg" },
            isCurrent: true);

        Assert.Contains(nameof(AccountItem.Face), changed);
        Assert.Equal("新名", item.Name);
        Assert.Equal("https://i0.hdslb.com/new.jpg", item.Face);
        Assert.True(item.HasProfile);
    }

    [Fact]
    public void 昵称头像为空时DisplayName回退为账号Mid且HasProfile为假()
    {
        var item = new AccountItem(new AccountEntry { Mid = 123, Name = "", Face = "" }, isCurrent: false);

        Assert.Equal("账号 123", item.DisplayName);
        Assert.False(item.HasProfile);
    }
}
