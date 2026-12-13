using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// 「切换账号」面板(2026-12-13)。
///
/// ★★ 为什么它挂在 <see cref="MainViewModel"/> 上而不是「我的」页:
///   面板的遮罩必须盖住**左侧导航栏**(用户 2026-12-13 反馈"阴影没覆盖到左侧侧栏")。
///   页面级的浮层只覆盖内容区, 所以它只能挂在 MainWindow 的根 Grid 上(与动态详情遮罩同款)。
///
/// ★ 账号列表来自 <see cref="SessionManager.Accounts"/>(已按最近使用倒序);
///   切换成功后 Session.Changed 会驱动各页面自行刷新, 这里不需要手动通知页面。
/// </summary>
public sealed class AccountSwitchViewModel : ObservableObject
{
    public static AccountSwitchViewModel Instance { get; } = new();

    private AccountSwitchViewModel()
    {
        SwitchAccountCommand = new RelayCommand(p =>
        {
            var mid = p switch
            {
                AccountItem a => a.Mid,
                AccountEntry a => a.Mid,
                long m => m,
                int i => i,
                _ => 0
            };
            if (mid <= 0) return;
            var err = Svc.Session.SwitchTo(mid);
            if (err != null) { Svc.Toast.Show(err); return; }
            IsOpen = false;
            Svc.Toast.Show("已切换账号");
            SyncWebProfileForCurrentAccount();
        });
        AddAccountCommand = new RelayCommand(() =>
        {
            IsOpen = false;
            App.MainVm.OpenLoginWindow(addAccount: true);
        });
        RemoveAccountCommand = new RelayCommand(p =>
        {
            var entry = p switch
            {
                AccountItem a => a.Entry,
                AccountEntry a => a,
                _ => null
            };
            if (entry == null) return;
            if (entry.Mid == Svc.Session.CurrentMid)
            {
                Svc.Toast.Show("这是当前账号, 请用「退出登录」移除");
                return;
            }
            if (!Views.Windows.ConfirmDialog.Show(
                    $"从这台电脑上移除账号「{entry.DisplayName}」? 之后需要重新扫码登录。",
                    "移除账号", "移除")) return;
            Svc.Session.RemoveAccount(entry.Mid);
            Svc.Toast.Show("已移除账号");
        });

        Svc.Session.Changed += Reload;
        Reload();
    }

    public ObservableCollection<AccountItem> Accounts { get; } = new();

    /// <summary>面板是否展开(主窗口据此切遮罩可见性)。</summary>
    private bool _isOpen;
    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (!SetProperty(ref _isOpen, value)) return;
            OnPropertyChanged(nameof(OverlayVisibility));
        }
    }

    /// <summary>直接给 XAML 绑的可见性(省一个转换器)。</summary>
    public System.Windows.Visibility OverlayVisibility
        => IsOpen ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    /// <summary>当前账号昵称(面板标题下方那行小字)。</summary>
    public string CurrentName
    {
        get
        {
            var mid = Svc.Session.CurrentMid;
            foreach (var a in Accounts)
                if (a.Mid == mid) return a.DisplayName;
            return "";
        }
    }

    public ICommand SwitchAccountCommand { get; }
    public ICommand AddAccountCommand { get; }
    public ICommand RemoveAccountCommand { get; }

    /// <summary>打开面板并刷新列表(「我的」页那颗按钮调这里)。</summary>
    public void Open()
    {
        Reload();
        IsOpen = true;
    }

    public void Close() => IsOpen = false;

    public void Reload()
    {
        var current = Svc.Session.CurrentMid;
        Accounts.Clear();
        foreach (var a in Svc.Session.Accounts) Accounts.Add(new AccountItem(a, a.Mid == current));
        OnPropertyChanged(nameof(CurrentName));
    }

    /// <summary>
    /// 切号后把 WebView2 Profile 里的 Cookie 换成新账号的。
    ///
    /// ★ 为什么必须做: 内嵌网页(BrowserWindow 打开的网页)读的是浏览器 Profile,
    ///   不换的话用户点开网页还是**上一个账号**的登录态 —— 接口已换、网页没换, 最容易让人以为切号失败。
    /// ★ 复用登录/登出那两条路已有的两个方法(先清再写), 不另写一份 Cookie 逻辑。
    /// ★ fire-and-forget: 起一个隐藏 WebView2 要几百毫秒, 不该拖住切号这个动作。
    /// </summary>
    private static void SyncWebProfileForCurrentAccount()
    {
        var s = Svc.Session.Current;
        if (string.IsNullOrEmpty(s.SessData)) return;

        var cookies = new Dictionary<string, string>();
        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) cookies[name] = value!;
        }
        Add("SESSDATA", s.SessData);
        Add("bili_jct", s.BiliJct);
        Add("DedeUserID", s.DedeUserID);
        Add("DedeUserID__ckMd5", s.DedeUserIDCkMd5);
        Add("buvid3", s.Buvid3);
        Add("buvid4", s.Buvid4);
        Add("b_nut", s.BNut);
        Add("sid", s.Sid);
        Add("buvid_fp", s.BuvidFp);
        Add("b_lsid", s.Blsid);

        Svc.WebView2.WithHiddenAsync(async wv =>
        {
            await Svc.WebView2.ClearProfileCookiesAsync(wv);
            await Svc.WebView2.SyncSessionCookiesAsync(wv, cookies);
        }).Forget();
    }
}

/// <summary>
/// 「切换账号」面板里的一行。
///
/// ★ 为什么不直接绑 <see cref="AccountEntry"/>: 列表还要表达"这一行是不是当前账号"——
///   那是**会话状态**而不是账号属性, 塞进 AccountEntry 会让模型变成两件事的混合体。
/// </summary>
public sealed class AccountItem
{
    public AccountItem(AccountEntry entry, bool isCurrent)
    {
        Entry = entry;
        IsCurrent = isCurrent;
    }

    public AccountEntry Entry { get; }
    public bool IsCurrent { get; }
    public long Mid => Entry.Mid;
    public string DisplayName => Entry.DisplayName;
    public string Face => Entry.Face;
}
