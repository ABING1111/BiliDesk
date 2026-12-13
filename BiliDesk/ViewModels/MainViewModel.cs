using System;
using System.Windows;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views;

namespace BiliDesk.ViewModels;

public enum PageKey
{
    Home = 0,
    Follow = 1,
    Search = 2,
    History = 3,
    Favorites = 4,
    Settings = 5,
    /// <summary>离线缓存(下载目录里的视频文件)</summary>
    Cache = 6,
    /// <summary>B 站消息(私信)</summary>
    Messages = 7,
    /// <summary>分区页(点左上角 logo 的分区面板里的一项切过来; 带参数, 不在导航栏上)</summary>
    Region = 8,
    /// <summary>我的页(2026-09-26 新增: 资料+快捷入口+收藏夹; 收藏/历史从侧栏收进这里)</summary>
    Mine = 9,
    /// <summary>稍后再看(2026-09-28 新增: 入口是「我的」页的快捷入口, 不在导航栏上)</summary>
    WatchLater = 10,
    /// <summary>我的订阅(2026-11-27 新增: 追番/追剧/订阅的合集; 入口是「我的」页)</summary>
    Subscription = 11
}

/// <summary>主窗口 ViewModel: 导航(登录态/用户信息的展示由各页面自己的 VM 负责)</summary>
public class MainViewModel : ObservableObject
{
    private PageKey _current = PageKey.Home;

    public PageKey Current
    {
        get => _current;
        set
        {
            // WPF RadioButton 在 GroupName 下总是按 TwoWay 绑定 IsChecked, 源属性必须有 public setter
            if (SetProperty(ref _current, value))
                PageChanged?.Invoke();
        }
    }

    public event Action? PageChanged;

    /// <summary>「切换账号」面板的状态(遮罩盖住整个窗口, 包括左侧导航栏)。</summary>
    public AccountSwitchViewModel AccountSwitch => AccountSwitchViewModel.Instance;

    /// <summary>
    /// 子页面的「来源页」(2026-11-28 用户要求"侧键返回上一级")。
    ///
    /// ★ 键 = 子页面自己, 值 = **进入它时**停着的那一页。
    ///   侧键 / Esc / 页面上的返回按钮都用它来决定退回哪一页 —— 用户回到的是自己真的来过的
    ///   地方, 而不是各页写死的目标(那些目标只对"现在的入口"成立)。
    /// ★ 只记 <see cref="PageBackPolicy.IsChildPage"/> 认的那 6 个页面: 首页/动态/我的/设置
    ///   没有"上一级"概念, 不进这张表, 侧键落在它们上面仍然什么都不做。
    /// </summary>
    private readonly Dictionary<PageKey, PageKey> _origins = new();

    /// <summary>某个页面的来源页; 没记录过返回 null(由调用方回落到默认上级)。</summary>
    public PageKey? OriginOf(PageKey key)
        => _origins.TryGetValue(key, out var parent) ? parent : null;

    /// <summary>
    /// "返回上一级"的目标页。没有上一级的页面返回它自己, 调用方据此判断"没得退"。
    /// ★ 子页面上的返回按钮 / Esc 都走这一条(或走可维护前进栈的 <see cref="GoBackFromChild"/>),
    ///   目标永远一致。
    /// </summary>
    public PageKey ResolveBackTarget(PageKey key) => PageBackPolicy.Resolve(key, OriginOf(key));

    /// <summary>
    /// 页面访问历史(2026-11-29 用户要求"鼠标侧键包含前进 / 返回页面")。
    /// 正常切页记在 <see cref="Navigate"/> 里; 前进 / 后退走 <see cref="TryGoBack"/> /
    /// <see cref="TryGoForward"/>, 只移动指针、不新增条目 —— 判定全在 <see cref="PageHistory"/>。
    /// </summary>
    private readonly PageHistory _history = new();

    public ICommand NavigateCommand { get; }

    public MainViewModel()
    {
        NavigateCommand = new RelayCommand(
            p => { if (p is PageKey k) Navigate(k); });

        // 启动固定落在首页, 作为页面历史的第一条(之后才能"返回/前进")。
        _history.Seek(Current);
    }

    public void Navigate(PageKey key)
    {
        if (Current == key)
        {
            // 点的是当前页也要通知一次: 主窗口靠这个信号关掉内嵌页(UP 主主页那种覆盖层)。
            // 页面内容没变时 ShowPage 会自己短路, 所以不会有闪烁。
            // ★ 重复点当前页不进历史(否则"返回"会立刻停在同一条上)。
            PageChanged?.Invoke();
            return;
        }

        // ★ 记来源(2026-11-28): 是"真切页"才记 —— 点当前页那条分支在上面已经 return,
        //   否则"点一下当前导航项"就会把来源冲成自己, 侧键立刻退不回去。
        if (PageBackPolicy.IsChildPage(key)) _origins[key] = Current;

        // 正常切页才算一次"访问": 追加历史并清空前进项(浏览器语义)。
        _history.Navigate(key);

        SetCurrent(key);
    }

    /// <summary>
    /// 侧键「返回」: 沿页面历史退一页(导航页之间也能退)。
    /// 子页面的"回来源页"走 <see cref="GoBackFromChild"/> —— 它同样作用于历史, 保留前进项。
    /// </summary>
    public bool TryGoBack()
    {
        if (_history.Back() is not { } target) return false;
        SetCurrent(target);
        return true;
    }

    /// <summary>侧键「前进」: 沿页面历史进一页; 没有可进的返回 false(不动状态)。</summary>
    public bool TryGoForward()
    {
        if (_history.Forward() is not { } target) return false;
        SetCurrent(target);
        return true;
    }

    /// <summary>
    /// 子页面「返回上一级」(返回按钮 / Esc / 侧键共用): 目标是来源页(见 <see cref="ResolveBackTarget"/>)。
    ///
    /// ★ 走页面历史的"后退"而不是 <see cref="Navigate"/>, 这样刚离开的子页面会进前进栈 ——
    ///   用户按完返回还能用侧键前进回来; 若用 Navigate 会被当成"新访问", 前进栈被清空。
    /// ★ 历史里没有这一步时(理论上只在"启动就落在子页面"时才可能)直接切过去, 不动历史。
    /// </summary>
    public bool GoBackFromChild(PageKey key)
    {
        var target = ResolveBackTarget(key);
        if (target == key) return TryGoBack();

        if (_history.PeekBack == target) _history.Back();  // 真正的后退: 保留前进项
        SetCurrent(target);
        return true;
    }

    /// <summary>统一"切换到某页"的收口: 更新诊断标记 + 触发 PageChanged(经 Current setter)。</summary>
    private void SetCurrent(PageKey key)
    {
        // ★ 诊断: 记下"用户当时停在哪个页面"。UI 线程冻住时, 这是现场的一部分
        //   (见 Services/DiagnosticsState 与 UiFreezeWatchdog)。
        Services.DiagnosticsState.Set("当前页面", key.ToString());
        Services.DiagnosticsState.Note($"切到页面 {key}");
        Current = key; // setter 内部已 fire PageChanged
    }

    /// <summary>
    /// 导航栏上的页面(离线缓存 / 消息 / 搜索不在其中)。
    ///
    /// **搜索页不在导航栏上**(2026-09-26 用户要求"弃用侧边栏搜索"): 它是搜索结果页,
    /// 唯一入口是首页右上角那个搜索卡(选词后由 MainWindow.NavigateToSearch 切过去)。
    ///
    /// **收藏/历史也不在导航栏上了**(2026-09-26 改版): 侧栏改为 首页/动态/我的/设置,
    /// 这两个入口收进「我的」页。
    /// </summary>
    public static readonly PageKey[] NavPages =
    {
        PageKey.Home, PageKey.Follow, PageKey.Mine, PageKey.Settings
    };

    /// <summary>
    /// 打开登录窗口。
    /// <paramref name="addAccount"/> = true 表示"添加账号"(多账号): 登录成功后把新账号
    /// 存成额外一条并切过去, 而不是覆盖当前账号。
    /// </summary>
    public void OpenLoginWindow(bool addAccount = false)
    {
        var owner = Application.Current.MainWindow;
        var win = new LoginWindow
        {
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            AddAccountMode = addAccount
        };
        if (addAccount) Svc.Session.BeginAccountAdd();
        win.ShowDialog();
        // 窗口被用户直接关掉(没走 FinishLoginAsync)时也要把留底还原 —— 否则当前会话
        // 停在"添加中"的快照上, 下一次登录会串。
        if (addAccount) Svc.Session.CommitAccountAdd(commit: false);
    }

    /// <summary>
    /// 打开「切换账号」面板(2026-12-13)。
    ///
    /// ★ 面板本体与遮罩都挂在 MainWindow 的根 Grid 上 —— 用户反馈"阴影没覆盖到左侧侧栏",
    ///   页面级浮层只能盖住内容区。这里只负责把 ViewModel 的状态翻成"打开"。
    /// </summary>
    public void OpenAccountSwitcher() => AccountSwitch.Open();
}
