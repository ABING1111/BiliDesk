using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views.Windows;

namespace BiliDesk.ViewModels;

/// <summary>设置页 ViewModel: 外观 + 账户 + 数据 + 关于</summary>
public class SettingsViewModel : ObservableObject
{
    private bool _isLoggedIn;
    private string _userName = "";
    private string _userFace = "";
    private int _userLevel;
    private double _userCoins;
    private string _cacheSizeText = "计算中…";
    private string _videoCacheSizeText = "计算中…";

    public bool IsLoggedIn
    {
        get => _isLoggedIn;
        private set
        {
            if (!SetProperty(ref _isLoggedIn, value)) return;
            // 免登录 1080P 的副标题跟着登录态走(见 NoLogin1080PHint) ——
            // 登录/退出后不刷它, 用户会看到"已登录"却还写着"未登录也能看 1080P"。
            OnPropertyChanged(nameof(NoLogin1080PHint));
        }
    }
    public string UserName { get => _userName; private set => SetProperty(ref _userName, value); }
    public string UserFace { get => _userFace; private set => SetProperty(ref _userFace, value); }
    public int UserLevel { get => _userLevel; private set => SetProperty(ref _userLevel, value); }
    public double UserCoins { get => _userCoins; private set => SetProperty(ref _userCoins, value); }
    public string CacheSizeText { get => _cacheSizeText; private set => SetProperty(ref _cacheSizeText, value); }

    /// <summary>短视频下载缓存(1080P 本地合流的产物)的占用</summary>
    public string VideoCacheSizeText
    {
        get => _videoCacheSizeText;
        private set => SetProperty(ref _videoCacheSizeText, value);
    }

    /// <summary>
    /// 自动清理规则。直接读 ShortVideoCache 里的常量拼出来 ——
    /// 界面上写的规则必须和 Prune 真正在用的阈值是同一个数, 否则就是骗用户。
    /// </summary>
    public string VideoCacheHint =>
        $"位置: {ShortVideoCache.Dir}\n" +
        $"自动清理: 超 {ShortVideoCache.MaxAge.TotalDays:0} 天 / {ShortVideoCache.MaxFiles} 个 / " +
        $"{FormatBytes(ShortVideoCache.MaxTotalBytes)} 时按最久没播放过的先删 (启动时也会清一次)";

    /// <summary>
    /// 封面图片缓存的自动清理规则。与 <see cref="VideoCacheHint"/> 同款: 直接读
    /// <see cref="CoverCachePrune"/> 里的常量, 界面上写的必须和真在跑的是同一个数。
    /// </summary>
    public string CoverCacheHint =>
        $"位置: {AppPaths.CacheDir}\n" +
        $"自动清理: 超 {CoverCachePrune.MaxAge.TotalDays:0} 天 / {CoverCachePrune.MaxFiles} 个 / " +
        $"{FormatBytes(CoverCachePrune.MaxTotalBytes)} 时按最久未使用的先删 (启动时也会清一次)";

    // ------------------------------------------------------------ 下载/缓存位置

    /// <summary>
    /// 当前实际生效的下载位置(下载的视频 / 图片另存为都存这里)。
    /// 读 AppPaths.DownloadDir 而不是 Svc.Settings.DownloadDir: 设置里存的是"填了什么",
    /// 而这里要显示的是"真的落在哪" —— 填的路径非法(比如拔掉的移动盘)时两者会不同,
    /// 显示实际值才能看出填错了或盘没插。
    /// 界面上叫「下载保存位置」(属性名沿用历史 CacheLocation), 实际语义是下载目录。
    /// </summary>
    public string CacheLocation => AppPaths.DownloadDir;

    /// <summary>下载位置那一行的说明: 是否用了自定义位置</summary>
    public string CacheLocationHint => string.Equals(
        AppPaths.DownloadDir, AppPaths.DefaultDownloadDir, StringComparison.OrdinalIgnoreCase)
        ? "默认位置(系统「下载」文件夹)。可改到其它盘, 只影响以后下载的视频"
        : "自定义位置; 下载的视频与另存的图片都会存到这里";

    /// <summary>当前是否用的是自定义位置(决定"恢复默认"按钮是否可点)</summary>
    public bool IsCustomCacheLocation => !string.Equals(
        AppPaths.DownloadDir, AppPaths.DefaultDownloadDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 弹窗让用户选下载目录。
    ///
    /// 用 .NET 8 自带的 <see cref="Microsoft.Win32.OpenFolderDialog"/>: 系统原生的选文件夹
    /// 对话框(与 Windows 设置里选目录同款), 不需要引 WinForms 的 FolderBrowserDialog
    /// (那是另一套老界面), 也不用自己 P/Invoke。
    /// 已下载的视频不会被搬走: 那是成品文件, 改了位置只影响以后的新下载。
    /// </summary>
    private void PickCacheLocation()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择下载位置",
                // 打开时就落在当前下载目录上, 用户不用自己一路点过去
                InitialDirectory = AppPaths.DownloadDir,
                Multiselect = false
            };
            if (dialog.ShowDialog() != true) return;

            var effective = Svc.Settings.SetDownloadDir(dialog.FolderName);
            RefreshCacheLocation();
            Svc.Toast.Show($"下载位置已改为 {effective}");
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("选择下载位置失败: " + ex.Message);
        }
    }

    /// <summary>把下载位置恢复成默认的系统「下载」文件夹</summary>
    private void ResetCacheLocation()
    {
        var effective = Svc.Settings.SetDownloadDir(null);
        RefreshCacheLocation();
        Svc.Toast.Show($"下载位置已恢复默认: {effective}");
    }

    /// <summary>在资源管理器里打开下载目录</summary>
    private void OpenCacheLocation()
    {
        try
        {
            var dir = AppPaths.DownloadDir;
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开下载目录失败: " + ex.Message);
        }
    }

    /// <summary>关于页外链(仓库 / Issues)走设置里的打开方式(默认内置浏览器, 也可改成系统浏览器)。
    /// LinkLauncher 已做同地址去重, 这里只需要把"没开起来"的情况反馈给用户。</summary>
    private static void OpenAboutLink(string url)
    {
        try
        {
            LinkLauncher.OpenInBrowser(url);
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开链接失败: " + ex.Message);
        }
    }

    /// <summary>下载位置变化后, 重算这一行的绑定(内部缓存占用不受影响, 不必重量)</summary>
    private void RefreshCacheLocation()
    {
        OnPropertyChanged(nameof(CacheLocation));
        OnPropertyChanged(nameof(CacheLocationHint));
        OnPropertyChanged(nameof(IsCustomCacheLocation));
        // "恢复默认"的可用性跟着 IsCustomCacheLocation 变 —— 命令不会自己重查, 必须显式喊
        _resetCacheLocationCommand?.RaiseCanExecuteChanged();
    }
    /// <summary>
    /// 「关于」卡片里软件名下面那一行的副标题: 只写技术栈。
    /// 不在这里重复版本号 —— 卡片下方本来就有独立的「版本号」一栏,
    /// 两处都写版本会显得啰嗦, 而且改版本时要同步的地方多一处。
    /// </summary>
    public string RuntimeInfo => ".NET 10 / WPF";

    /// <summary>「关于 → 版本号」一栏右侧显示的版本(与 App.AppVersion 单一来源, 别在这里写死)</summary>
    public string VersionNumber => "v" + App.AppVersion;

    // ----------------- 顶部分类导航 -----------------

    public const int TabCount = 8;

    private int _tabIndex;

    /// <summary>
    /// 当前选中分类序号(与 SettingsSearchCatalog.TabTitles 一致)：
    /// 0=外观与显示 1=通用与交互 2=播放与画质 3=弹幕与跳过
    /// 4=解码与网络 5=快捷键与鼠标 6=账户与存储 7=关于与诊断。
    /// 页面用它切内容; 八个 bool 属性是给 XAML 胶囊 Tab 双向绑定的投影。
    /// </summary>
    public int TabIndex
    {
        get => _tabIndex;
        set
        {
            if (value is < 0 or >= TabCount || !SetProperty(ref _tabIndex, value)) return;
            OnPropertyChanged(nameof(IsAppearanceTab));
            OnPropertyChanged(nameof(IsGeneralTab));
            OnPropertyChanged(nameof(IsPlaybackTab));
            OnPropertyChanged(nameof(IsDanmakuTab));
            OnPropertyChanged(nameof(IsNetworkTab));
            OnPropertyChanged(nameof(IsShortcutTab));
            OnPropertyChanged(nameof(IsDataTab));
            OnPropertyChanged(nameof(IsAboutTab));
        }
    }

    /// <summary>
    /// Tab 投影。只写 true: RadioButton 组里的一个被勾上时, WPF 会先把上一个
    /// Radio 的 IsChecked 置 false —— TwoWay 绑定把 false 也写进来, 如果无条件执行
    /// TabIndex = 0, 刚切到的 Tab 会被立刻盖回去。false 只来自"取消勾选", 忽略即可。
    /// </summary>
    public bool IsAppearanceTab { get => TabIndex == 0; set { if (value) TabIndex = 0; } }
    public bool IsGeneralTab    { get => TabIndex == 1; set { if (value) TabIndex = 1; } }
    public bool IsPlaybackTab   { get => TabIndex == 2; set { if (value) TabIndex = 2; } }
    public bool IsDanmakuTab    { get => TabIndex == 3; set { if (value) TabIndex = 3; } }
    public bool IsNetworkTab    { get => TabIndex == 4; set { if (value) TabIndex = 4; } }
    public bool IsShortcutTab   { get => TabIndex == 5; set { if (value) TabIndex = 5; } }
    public bool IsDataTab       { get => TabIndex == 6; set { if (value) TabIndex = 6; } }
    public bool IsAboutTab      { get => TabIndex == 7; set { if (value) TabIndex = 7; } }

    // ----------------- 设置项搜索 -----------------
    //
    // 形态与收藏页/历史页的吸顶搜索一致(Views/Controls/TabSearchBox), 按钮在胶囊右边、默认收缩。
    // 这里只管"搜什么、命中哪些"; "切 Tab + 滚到那一行 + 高亮"由页面负责
    // (它才拿得到可视树, 见 SettingsPage.OnLocateRequested)。
    //
    // 索引在 Models/SettingsSearchCatalog 里: 纯静态、无网络, 52 条行 + 快捷键目录投影。
    // 每次输入遍历一遍即可, 不需要防抖 —— 本地几十条, 延迟只会让人觉得卡。

    private string _searchText = "";
    private readonly System.Collections.ObjectModel.ObservableCollection<SettingsSearchEntry> _searchHits = new();

    /// <summary>搜索框里的关键词(双向绑到 TabSearchBox)。</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            RebuildSearchHits();
        }
    }

    /// <summary>当前命中的设置项(右上角悬浮卡片的列表源)</summary>
    public System.Collections.ObjectModel.ObservableCollection<SettingsSearchEntry> SearchHits => _searchHits;

    /// <summary>有没有关键词(决定结果卡片显不显示)</summary>
    public bool HasSearch => SearchText.Trim().Length > 0;

    /// <summary>关键词有没有命中任何设置项</summary>
    public bool HasSearchHits => _searchHits.Count > 0;

    /// <summary>有词但零命中: 结果卡片里显示一句提示, 而不是整块消失(用户会以为没响应)</summary>
    public bool ShowSearchEmpty => HasSearch && _searchHits.Count == 0;

    /// <summary>结果卡片的标题行(只在有命中时显示)</summary>
    public string SearchSummaryText => $"找到 {_searchHits.Count} 项设置";

    /// <summary>点结果卡片里的一行</summary>
    public ICommand ActivateSearchHitCommand { get; }

    /// <summary>
    /// 请求页面把某条设置项滚到视野里并高亮。
    /// 走事件而不是让 VM 直接碰可视树: VM 在设置页长期缓存、且完全没有 UI 引用;
    /// 页面在 OnLoaded 里订阅(见 SettingsPage)。
    /// </summary>
    public event Action<SettingsSearchEntry>? LocateRequested;

    private void RebuildSearchHits()
    {
        _searchHits.Clear();
        foreach (var hit in SettingsSearchCatalog.Search(_searchText))
            _searchHits.Add(hit);

        OnPropertyChanged(nameof(HasSearch));
        OnPropertyChanged(nameof(HasSearchHits));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchSummaryText));
    }

    /// <summary>
    /// 跳到一条命中项: 先清空关键词(结果卡片随之收起、搜索框收回圆), 再切 Tab 并请求定位。
    /// 必须先清空: 否则结果卡片会盖在刚跳过去的那一行上, 看不到高亮。
    /// 清空后 TabSearchBox 不会自己收回(它只在失焦/Esc/点外面时收), 由页面补一次
    /// CollapseIfEmpty。
    /// </summary>
    public void ActivateSearchHit(SettingsSearchEntry? hit)
    {
        if (hit == null) return;
        SearchText = "";
        TabIndex = hit.TabIndex;
        LocateRequested?.Invoke(hit);
    }

    /// <summary>回车 = 跳到第一条命中项(没有命中就什么都不做, 让事件继续往下走)。</summary>
    public bool ActivateFirstSearchHit()
    {
        if (_searchHits.Count == 0) return false;
        ActivateSearchHit(_searchHits[0]);
        return true;
    }

    // ----------------- 主题色 -----------------

    /// <summary>
    /// 主题色(强调色)。读写设置并立刻重刷笔刷, 不用重启就生效。
    /// 「跟随系统」时返回系统强调色 —— 调色盘和 HEX 框显示的就是当前**实际生效**的颜色,
    /// 而不是"跟随系统"这个模式本身(模式由 <see cref="IsAccentSystem"/> 那个单选表示)。
    /// </summary>
    public string AccentColor
    {
        get => ThemeService.ToHex(Svc.Theme.Accent);
        set
        {
            // 跟随系统时不比较: 否则用户手打一个正好等于系统色的 HEX 会被当成"没变化",
            // 于是没法用它退出"跟随系统"。
            if (!Svc.Theme.IsAccentSystem &&
                string.Equals(value, AccentColor, StringComparison.OrdinalIgnoreCase)) return;
            Svc.Theme.SetAccent(value);
            RaiseAccentChanged();
        }
    }

    /// <summary>
    /// 调色盘双向绑定的那一份颜色。
    ///
    /// 为什么不直接把 <see cref="AccentColor"/> 给调色盘: 那个属性是字符串(存储格式),
    /// 拖动时每帧都要序列化一次; 更要紧的是拖到纯黑时 `#000000` 反推不出色相, 游标会自己跳
    /// (见 <see cref="Views.Controls.ColorPalette"/> 的类注释)。这里让调色盘直接持有 Color。
    ///
    /// 拖动中不需要任何特殊处理: 强调色笔刷是共享实例, 改 Color 后所有
    /// 引用它的元素在下一帧就变色, 没有"缓存页面还拿着旧色"这回事。
    /// </summary>
    public Color AccentPickerColor
    {
        get => Svc.Theme.Accent;
        set
        {
            if (value == Svc.Theme.Accent) return;
            Svc.Theme.SetAccent(ThemeService.ToHex(value));
            RaiseAccentChanged();
        }
    }

    /// <summary>
    /// 调色盘开始 / 结束拖动。
    ///
    /// 这两个回调什么都不用做: 强调色笔刷是共享可变实例, 拖动过程中每次
    /// `SetAccent` 改 Color, 所有引用它的元素下一帧就跟着变, 不存在"要等松手才全量刷新"
    /// 的问题。保留这两个方法是因为 SettingsPage 已经把它们挂到调色盘的
    /// DragStarted/DragEnded 上, 删掉签名会牵动 UI 代码, 而这里本来就没有副作用需要执行。
    /// </summary>
    public void BeginAccentDrag() { }

    public void EndAccentDrag() { }

    /// <summary>主题色用默认的 B 站粉(单选之一, 默认选中)</summary>
    public bool IsAccentDefault
    {
        get => Svc.Theme.IsDefaultAccent;
        set
        {
            // 单选按钮只会把选中项置 true。置 false 的那一次是"同组里被取消的旧项",
            // 必须忽略 —— 否则会先落一次默认色, 界面闪一下再变回目标色。
            if (!value || value == IsAccentDefault) return;
            // 落回空串 = "没自定义过", 而不是存 "#FB7299" —— 这样默认色以后调了会跟着变
            Svc.Theme.SetAccent("");
            RaiseAccentChanged();
        }
    }

    /// <summary>强调色跟随系统(单选之二)</summary>
    public bool IsAccentSystem
    {
        get => Svc.Theme.IsAccentSystem;
        set
        {
            if (!value || value == IsAccentSystem) return;
            Svc.Theme.SetAccent(ThemeService.AccentSystem);
            RaiseAccentChanged();
        }
    }

    /// <summary>强调色用自定义颜色(单选之三)。就是"既不是默认粉、也不是跟随系统"。</summary>
    public bool IsAccentCustom
    {
        get => !Svc.Theme.IsDefaultAccent && !Svc.Theme.IsAccentSystem;
        set
        {
            if (!value || value == IsAccentCustom) return;
            // 切到自定义: 拿**当前**颜色当起点, 用户想改再拖调色盘 ——
            // 直接跳回默认粉会让"我只是想微调一下当前色"变成"颜色整个变了"。
            Svc.Theme.SetAccent(ThemeService.ToHex(Svc.Theme.Accent));
            RaiseAccentChanged();
        }
    }

    /// <summary>
    /// 调色盘能不能用。
    /// 只有「跟随系统」时不可用 —— 那个颜色由 Windows 决定, 让用户拖了却改不动是骗人。
    /// 「B 站粉」下**保持可用**: 粉只是一个具体颜色, 用户想微调就拖, 一拖就自动变成「自定义」。
    /// </summary>
    public bool CanEditAccent => !Svc.Theme.IsAccentSystem;

    /// <summary>强调色是不是"没自定义过"(存储里空串 = 默认 B 站粉)</summary>
    public bool IsDefaultAccent => Svc.Theme.IsDefaultAccent;

    /// <summary>拖动调色盘 / 切来源之后, 一整组相关属性都要通知一遍</summary>
    private void RaiseAccentChanged()
    {
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(AccentPickerColor));
        OnPropertyChanged(nameof(IsAccentDefault));
        OnPropertyChanged(nameof(IsAccentSystem));
        OnPropertyChanged(nameof(IsAccentCustom));
        OnPropertyChanged(nameof(CanEditAccent));
        OnPropertyChanged(nameof(IsDefaultAccent));
    }

    /// <summary>恢复默认的 B 站粉</summary>
    public ICommand ResetAccentCommand { get; }

    /// <summary>精选色板命令: 参数为 HEX 色值, 直接复用 <see cref="AccentColor"/> setter 走完整落盘与状态刷新</summary>
    public ICommand AccentPresetCommand { get; }

    private void ApplyAccentPreset(object? parameter)
    {
        if (parameter is not string hex || string.IsNullOrWhiteSpace(hex)) return;
        AccentColor = hex;
    }

    public AppTheme ThemeMode
    {
        get => Svc.Theme.Mode;
        set => Svc.Theme.SetMode(value);
    }

    /// <summary>颜色模式下拉框的投影(AppTheme 枚举 0=System 1=Light 2=Dark, 顺序即下拉顺序)。
    /// ComboBox 的 SelectedIndex 只吃 int, 枚举值本身按数字排列, 直接透传。</summary>
    public int ThemeModeInt
    {
        get => (int)Svc.Theme.Mode;
        set => ThemeMode = (AppTheme)value;
    }

    /// <summary>
    /// 下拉框的 ItemsSource(字符串)与选中投影。
    /// 为什么不用 SelectedIndex + ComboBoxItem: ThemeService.Mode 没有变化通知,
    /// ComboBox 的 SelectedIndex 初始化读一次后, 主题在别处被改(跟随系统的自动逻辑)
    /// 下拉框不会跟着刷; 用"字符串列表 + SelectedItem"再靠 OnPropertyChanged 推,
    /// 至少能保证"打开页面就是当前值、点选就生效"。
    /// </summary>
    public string[] ThemeOptions { get; } = { "跟随系统", "浅色", "深色" };

    public string ThemeSelected
    {
        get => ThemeOptions[(int)Svc.Theme.Mode];
        set
        {
            var idx = Array.IndexOf(ThemeOptions, value);
            if (idx < 0 || (int)Svc.Theme.Mode == idx) return;
            ThemeMode = (AppTheme)idx;
            // 必须显式通知: SelectedItem 的显示 = getter 的返回值, 但 TwoWay 回写时
            // WPF 不会重新读一遍 —— 主题模式在 ThemeService 侧落定后, 这里不推通知的话
            // 方框里的文字保持空白/旧值。
            OnPropertyChanged();
        }
    }

    // ---------------- 播放器主题(位于「通用 → 外观」) ----------------
    //
    // 与上面的"应用主题"独立: 播放器那一整套配色(控制栏/弹层/提示气泡/视频边带/聆听画布)
    // 压在视频画面上, 可读性场景与界面不同 —— 有人要"深色界面 + 深色播放器", 也有人要
    // "亮色界面 + 浅色播放器"。绑死在一起就总有一方拿不到想要的组合。
    // 叫「播放器主题」而不是「控制栏配色」: 它管的不止那条控制栏, 连视频上下边带的填充色都跟着换。
    // 默认「跟随应用主题」, 老配置缺字段时就是这个值。

    /// <summary>下拉框的 ItemsSource。顺序必须与 <see cref="PlayerChromeTheme"/> 的枚举值一致。</summary>
    public string[] PlayerChromeOptions { get; } = { "跟随应用主题", "深色", "浅色" };

    /// <summary>
    /// 播放器主题(字符串投影, 写法同 <see cref="ThemeSelected"/>)。
    /// 必须显式通知: ComboBox 的 SelectedItem 显示的是 getter 的返回值, TwoWay 回写时
    /// WPF 不会重新读一遍 —— 不推通知的话方框里会停在旧值(与主题下拉框同一个坑)。
    /// </summary>
    public string PlayerChromeSelected
    {
        get => PlayerChromeOptions[(int)Svc.Theme.PlayerChrome];
        set
        {
            var idx = Array.IndexOf(PlayerChromeOptions, value);
            if (idx < 0 || (int)Svc.Theme.PlayerChrome == idx) return;
            Svc.Theme.SetPlayerChrome((PlayerChromeTheme)idx);
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayerChromeHint));
        }
    }

    /// <summary>副标题: 说清这一项管的是哪块界面, 以及为什么它与"应用主题"分开。</summary>
    public string PlayerChromeHint => Svc.Theme.PlayerChrome switch
    {
        PlayerChromeTheme.Dark => "控制栏、弹层、提示气泡、视频边带与聆听画布始终用深色半透明底 + 白字",
        PlayerChromeTheme.Light => "控制栏、弹层、提示气泡、视频边带与聆听画布始终用白底 + 深字, 适合亮色画面",
        _ => "跟随上面的「应用主题」; 深色主题下是半透明深底, 浅色主题下是白底"
    };

    // ---------------- 图片查看器主题 ----------------
    //
    // 与「播放器主题」/「应用主题」都是独立配置: 查看器是整窗整体浅色/深色(画布、顶栏、
    // 底部工具条胶囊、文字与图标一起变), 不是只换组件。
    // 默认「跟随应用主题」, 老配置缺字段时就是这个值。

    /// <summary>下拉框的 ItemsSource。顺序必须与 <see cref="ImageViewerTheme"/> 的枚举值一致。</summary>
    public string[] ImageViewerThemeOptions { get; } = { "跟随应用主题", "深色", "浅色" };

    /// <summary>
    /// 图片查看器主题(字符串投影, 写法同 <see cref="PlayerChromeSelected"/>)。
    /// 必须显式通知两项: 下拉框显示的是 getter 返回值, 不推通知会停在旧值; 副标题也要跟着换。
    /// </summary>
    public string ImageViewerThemeSelected
    {
        get => ImageViewerThemeOptions[(int)Svc.Theme.ImageViewerTheme];
        set
        {
            var idx = Array.IndexOf(ImageViewerThemeOptions, value);
            if (idx < 0 || (int)Svc.Theme.ImageViewerTheme == idx) return;
            Svc.Theme.SetImageViewerTheme((ImageViewerTheme)idx);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ImageViewerThemeHint));
        }
    }

    /// <summary>副标题: 说清这一项管的是哪块界面。</summary>
    public string ImageViewerThemeHint => Svc.Theme.ImageViewerTheme switch
    {
        ImageViewerTheme.Dark => "查看器始终用近黑画布 + 白字, 看暗色图片不刺眼",
        ImageViewerTheme.Light => "查看器始终用浅灰画布 + 深字, 适合亮色界面与浅色图片",
        _ => "跟随上面的「应用主题」; 浅色主题下查看器是浅色, 深色主题下是深色"
    };

    // ---------------- 窗口背景材质(纯色 / 云母 / 云母 Alt 三选一) ----------------
    //
    // 亚克力已整体移除, 只保留云母家族(云母 Alt 作为云母变体保留)。选"纯色"就是不取壁纸色调。
    // 设置页与设置向导的「窗口材质」页共用这套名称。
    // 材质下发走 DWMWA_SYSTEMBACKDROP_TYPE, 详见 Models.BackdropMaterial。
    //
    // 三个 bool 投影的写法与"主题色来源"那一组一致:
    // RadioButton 组切换时 WPF 会先把旧项 IsChecked 写 false, TwoWay 绑定会把 false 也送进
    // setter —— 所以 setter 只处理 true(`if (!value || ...) return;`),
    // 无条件处理 false 会把刚选中的那一项立刻盖回去(表现为"点了没反应")。

    /// <summary>材质: 纯色(不取壁纸色调，沿用主题底色)</summary>
    public bool IsMaterialNone
    {
        get => Svc.Settings.AcrylicMaterial == BackdropMaterial.None;
        set { if (!value || IsMaterialNone) return; ApplyMaterial(BackdropMaterial.None); }
    }

    /// <summary>材质: 云母(不透明, 只采样壁纸)</summary>
    public bool IsMaterialMica
    {
        get => Svc.Settings.AcrylicMaterial == BackdropMaterial.Mica;
        set { if (!value || IsMaterialMica) return; ApplyMaterial(BackdropMaterial.Mica); }
    }

    /// <summary>材质: 云母 Alt / 标签页材质</summary>
    public bool IsMaterialMicaAlt
    {
        get => Svc.Settings.AcrylicMaterial == BackdropMaterial.MicaAlt;
        set { if (!value || IsMaterialMicaAlt) return; ApplyMaterial(BackdropMaterial.MicaAlt); }
    }

    private void ApplyMaterial(BackdropMaterial material)
    {
        Svc.Settings.SetAcrylicMaterial(material);
        // 三个投影都要通知: 组里被取消选中的那一项也得跟着刷新
        OnPropertyChanged(nameof(IsMaterialNone));
        OnPropertyChanged(nameof(IsMaterialMica));
        OnPropertyChanged(nameof(IsMaterialMicaAlt));
        OnPropertyChanged(nameof(AcrylicMaterialHint));
    }

    /// <summary>当前材质对应的说明(用户一眼知道这个材质是透还是不透)</summary>
    /// 云母的说明要提到"壁纸色调由程序自己算": 不少机器上 DWM 的云母
    /// 会退化成纯灰白(见 Helpers/DesktopTint 的说明), 只靠系统材质会以为"没生效"。
    public string AcrylicMaterialHint => Svc.Settings.AcrylicMaterial switch
    {
        BackdropMaterial.Mica => "云母: 取壁纸色调染在窗口底色上(不透明, 不透出后面的窗口)",
        BackdropMaterial.MicaAlt => "云母 Alt: 与云母同源, 色调更淡、层次更平",
        _ => "纯色: 不取壁纸色调, 沿用主题底色"
    };

    // ---------------- 界面字体 ----------------
    //
    // 全局文字字体: 所有窗口继承 FluentWindow, 选中即生效(不用重启); 弹幕跟随同一字体。
    // 图标字体不受影响(元素局部值优先于继承)。存储语义/导入生命周期见 Helpers/UiFont 类注释。
    // 系统字体列表懒加载: 首次展开字体下拉时才枚举(进程级缓存), 不拖启动、也不卡设置页打开。

    private readonly System.Collections.ObjectModel.ObservableCollection<FontOption> _fontOptions = new();
    private bool _fontOptionsBuilt;
    /// <summary>系统字体全表是否已追加进下拉(展开下拉时才做, 见 EnsureAllFontOptions)</summary>
    private bool _allFontOptionsLoaded;
    /// <summary>分批追加是否在途(防止重复排派发; RebuildFontOptions 会把它置 false 作废)</summary>
    private bool _fontBatchRunning;
    private int _fontBatchCursor;

    /// <summary>
    /// 字体下拉数据源。首次访问只建"默认 / 已导入 / 当前系统字体"这几项 ——
    /// 全表枚举要上百毫秒, 推迟到用户真正展开下拉时再做(见 EnsureAllFontOptions)。
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<FontOption> FontOptions
    {
        get { EnsureFontOptions(); return _fontOptions; }
    }

    private void EnsureFontOptions()
    {
        if (_fontOptionsBuilt) return;
        _fontOptionsBuilt = true;
        RebuildFontOptions();
    }

    /// <summary>
    /// 展开字体下拉时调用: 把系统字体全表分批补进 <see cref="FontOptions"/>。
    ///
    /// 为什么不在打开设置页时做: 枚举全部系统字体 + 为每一项建 FontFamily 实测上百毫秒
    /// (见 UiFont.SystemFonts 的说明), 是"点设置页卡一下"的来源。只有真正要改字体的人
    /// 才会展开这份全表。
    /// 每批 24 项: 一次 Add 一两百项会让下拉弹出/滚动掉帧。
    /// </summary>
    public void EnsureAllFontOptions()
    {
        EnsureFontOptions();
        if (_allFontOptionsLoaded || _fontBatchRunning) return;
        _fontBatchRunning = true;
        _fontBatchCursor = 0;
        // 第一批也排到 Background: 枚举全表要上百毫秒, 不能让它卡在 DropDownOpened
        // 的输入事件里(否则下拉弹出本身会顿一下)。没有 Application(测试宿主)时直接跑。
        if (System.Windows.Application.Current is { } app)
            app.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background, new Action(AppendFontBatch));
        else
            AppendFontBatch();
    }

    private void AppendFontBatch()
    {
        if (!_fontBatchRunning) return;   // RebuildFontOptions 作废了在途批次
        // 诊断标记: 枚举系统字体时冻结看门狗能归因
        using var _diagScope = DiagnosticsState.BeginUiOperation("枚举系统字体");
        var fonts = UiFont.SystemFonts;   // 枚举一次, 进程级缓存
        const int batchSize = 24;
        var added = 0;
        while (_fontBatchCursor < fonts.Count && added < batchSize)
        {
            var (source, display) = fonts[_fontBatchCursor++];
            if (_fontOptions.Any(o => string.Equals(o.Stored, source, StringComparison.OrdinalIgnoreCase)))
                continue;
            _fontOptions.Add(new FontOption(display, source, new FontFamily(UiFont.BuildSystemSource(source))));
            added++;
        }

        if (_fontBatchCursor < fonts.Count)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background, new Action(AppendFontBatch));
            return;
        }
        _allFontOptionsLoaded = true;
        _fontBatchRunning = false;
    }

    /// <summary>
    /// 重建下拉: 「默认」+ 当前导入的字体(若有) + 当前系统字体(若有) (+ 已展开时的全表)。
    /// 每一项用自己的字体渲染(Preview) —— 所见即所得, 不用逐个试。
    /// </summary>
    private void RebuildFontOptions()
    {
        // 作废可能已排队的批次; 重建后按"之前是否已展开"决定要不要重新补全表
        var wasLoaded = _allFontOptionsLoaded;
        _fontBatchRunning = false;
        _allFontOptionsLoaded = false;

        _fontOptions.Clear();
        _fontOptions.Add(new FontOption("默认", "", UiFont.DefaultFamily));

        var stored = Svc.Settings.UiFontFamily;
        var (kind, name) = UiFont.ParseStored(stored);
        if (kind == UiFont.StoredKind.File &&
            UiFont.TryGetImport(name, out var importFamily, out var importDisplay))
        {
            _fontOptions.Add(new FontOption(importDisplay + "（已导入）", stored, importFamily));
        }
        else if (kind == UiFont.StoredKind.System && name.Length > 0)
        {
            // 当前生效的系统字体必须马上在列表里, 否则 SelectedItem 会变成空。
            // 直接用 UiFont.Current(已解析好的 FontFamily), 不再为拿显示名去枚举全表。
            _fontOptions.Add(new FontOption(UiFont.CurrentDisplay, stored, UiFont.Current));
        }

        if (wasLoaded) EnsureAllFontOptions();
    }

    /// <summary>
    /// 当前选中的字体项(字符串投影思路同 ThemeSelected: 存储层没有变化通知, 靠显式推)。
    /// getter 按存储值在列表里找; 找不到(理论上不会, 存储值已清洗)回落「默认」。
    /// </summary>
    public FontOption? FontSelected
    {
        get
        {
            EnsureFontOptions();
            var stored = Svc.Settings.UiFontFamily;
            return _fontOptions.FirstOrDefault(o => string.Equals(o.Stored, stored, StringComparison.Ordinal))
                   ?? _fontOptions[0];
        }
        set
        {
            if (value == null) return;
            if (string.Equals(value.Stored, Svc.Settings.UiFontFamily, StringComparison.Ordinal)) return;
            var hadImport = HasImportOption;
            Svc.Settings.SetUiFont(value.Stored);
            // 「已导入」项的存在性变了才重建(从导入字体切到系统字体时它该消失, 文件也已被清理);
            // 其余情况不动集合 —— 避免下拉正在选择时做无谓的 Clear/Add。
            var wantImport = UiFont.ParseStored(Svc.Settings.UiFontFamily).Kind == UiFont.StoredKind.File;
            if (hadImport != wantImport) RebuildFontOptions();
            RaiseFontChanged();
        }
    }

    private bool HasImportOption => _fontOptions.Any(o =>
        o.Stored.StartsWith(UiFont.FilePrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>是否用的默认字体(决定「恢复默认」按钮是否可点)</summary>
    public bool IsDefaultFont => Svc.Settings.UiFontFamily.Length == 0;

    /// <summary>字体行说明: 当前生效的字体名 + 作用范围(弹幕跟随、图标不受影响)</summary>
    public string FontHint => IsDefaultFont
        ? (UiFont.HasBuiltinFonts
            ? "默认字体（抖音美好体 / HarmonyOS Sans）；弹幕跟随同一字体，图标不受影响"
            : "默认字体（系统字体：微软雅黑）；弹幕跟随同一字体，图标不受影响")
        : $"当前：{UiFont.CurrentDisplay}；弹幕跟随同一字体，图标不受影响";

    /// <summary>导入字体文件(.ttf / .otf / .ttc): 复制到数据目录, 无需安装到系统</summary>
    public ICommand ImportFontCommand { get; }

    /// <summary>恢复默认字体</summary>
    public ICommand ResetFontCommand { get; }

    /// <summary>强类型引用: 可用性随 IsDefaultFont 变, 状态变化时要显式 RaiseCanExecuteChanged</summary>
    private RelayCommand? _resetFontCommand;

    private void ImportFont()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择字体文件",
                Filter = "字体文件 (*.ttf;*.otf;*.ttc)|*.ttf;*.otf;*.ttc",
                Multiselect = false
            };
            if (dialog.ShowDialog() != true) return;

            var stored = UiFont.ImportFile(dialog.FileName, out var display);
            if (stored == null)
            {
                Svc.Toast.Show("导入失败: 不是可用的字体文件(支持 .ttf / .otf / .ttc)");
                return;
            }
            Svc.Settings.SetUiFont(stored);
            RebuildFontOptions();   // 把新导入的项加进下拉
            RaiseFontChanged();
            Svc.Toast.Show($"已导入并启用字体: {display}");
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("导入字体失败: " + ex.Message);
        }
    }

    private void ResetFont()
    {
        Svc.Settings.SetUiFont("");
        RebuildFontOptions();   // 移除「已导入」项(文件已由存储层清理)
        RaiseFontChanged();
    }

    /// <summary>换字体后一整组相关属性都要通知一遍(思路同 RaiseAccentChanged)</summary>
    private void RaiseFontChanged()
    {
        OnPropertyChanged(nameof(FontSelected));
        OnPropertyChanged(nameof(FontHint));
        OnPropertyChanged(nameof(IsDefaultFont));
        _resetFontCommand?.RaiseCanExecuteChanged();
    }

    // ---------------- 快捷键自定义 ----------------
    //
    // 目录(哪些操作、默认键、分组、说明)全部来自 Models/ShortcutCatalog, 这里只负责把它
    // 投影成设置页可绑定的分组列表。改绑/校验/落盘/重建映射都在 Services/ShortcutService 里;
    // 本 VM 的职责是"改完之后把每一行的显示都刷新一遍" —— 否则让出默认键的那一行会停在旧值。

    private readonly System.Collections.ObjectModel.ObservableCollection<ShortcutGroupViewModel> _shortcutGroups = new();
    private bool _shortcutGroupsBuilt;
    private RelayCommand? _resetAllShortcutsCommand;

    /// <summary>快捷键 Tab 的分组数据(首次访问时构建, 与字体下拉同一套懒加载思路)</summary>
    public System.Collections.ObjectModel.ObservableCollection<ShortcutGroupViewModel> ShortcutGroups
    {
        get { EnsureShortcutGroups(); return _shortcutGroups; }
    }

    /// <summary>全部恢复默认(只在有覆盖项时可点)</summary>
    public ICommand ResetAllShortcutsCommand { get; }

    private void EnsureShortcutGroups()
    {
        if (_shortcutGroupsBuilt) return;
        _shortcutGroupsBuilt = true;
        RebuildShortcutGroups();
    }

    private void RebuildShortcutGroups()
    {
        _shortcutGroups.Clear();
        foreach (var groupTitle in ShortcutCatalog.Groups)
        {
            var items = ShortcutCatalog.All
                .Where(d => d.Group == groupTitle)
                .Select((d, index) => new ShortcutItemViewModel(this, d, index == 0))
                .ToList();
            if (items.Count > 0)
                _shortcutGroups.Add(new ShortcutGroupViewModel(groupTitle, items));
        }
    }

    /// <summary>改绑一项(空串 = 清空)。失败原因交给行 VM 弹 Toast。</summary>
    internal bool TryAssignShortcut(ShortcutItemViewModel item, string? raw, out string error)
    {
        if (!Svc.Shortcuts.TryAssign(item.Action, raw, out error)) return false;
        RefreshShortcutRows();
        return true;
    }

    /// <summary>单项恢复默认</summary>
    internal void ResetShortcut(ShortcutItemViewModel item)
    {
        Svc.Shortcuts.Reset(item.Action);
        RefreshShortcutRows();
    }

    private void ResetAllShortcuts()
    {
        Svc.Shortcuts.ResetAll();
        RefreshShortcutRows();
        Svc.Toast.Show("已恢复默认快捷键");
    }

    /// <summary>
    /// 改绑/重置后刷新所有行。不能只刷当前行: 一条覆盖项可能让出/占用另一个默认键
    /// (例如把「静音」改成 K 后, 原本用 K 的自定义项会被校验拦下, 但显示必须一致)。
    /// </summary>
    private void RefreshShortcutRows()
    {
        foreach (var group in _shortcutGroups)
            foreach (var item in group.Items)
                item.RaiseGestureChanged();
        _resetAllShortcutsCommand?.RaiseCanExecuteChanged();
    }

    // ---------------- 鼠标侧键 ----------------
    //
    // 侧键不是键盘键, 进不了 ShortcutCatalog(那套只认 Key 枚举); 这里单独一组:
    // 一个总开关 + 页面翻页开关(沿页面历史后退/前进) + 两个方向各自选鼠标键。
    // 规则/清洗在 Helpers.SideKeyNavigationPolicy, 落盘在 SettingsStore,
    // 主窗口在鼠标按下时现读 —— 改完立即生效。

    private static readonly IReadOnlyList<SideKeyChoice> SideKeyChoices = SideKeyNavigationPolicy.CreateChoices();

    /// <summary>鼠标侧键总开关(默认开)。关闭后侧键不再动作, 但保留各方向已选的键。</summary>
    public bool SideKeyNavigationEnabled
    {
        get => Svc.Settings.SideKeyNavigationEnabled;
        set
        {
            if (value == Svc.Settings.SideKeyNavigationEnabled) return;
            Svc.Settings.SetSideKeyNavigationEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SideKeyNavigationHint));
            OnPropertyChanged(nameof(SideKeyForwardConfigEnabled));
        }
    }

    /// <summary>开关下面那行说明: 关闭时明确告诉用户侧键不再动作。</summary>
    public string SideKeyNavigationHint => Svc.Settings.SideKeyNavigationEnabled
        ? "启用鼠标侧键: 返回键用于返回上一级, 是否沿页面历史翻页由下方开关决定"
        : "已关闭: 鼠标侧键不再执行任何动作; 下方选过的按键会保留, 重新打开即恢复";

    /// <summary>
    /// 页面翻页开关(默认开): 关闭后侧键仍能关闭内层 / 从子页面返回上一级,
    /// 但不会跳回上一个页面, 前进键也不生效。
    /// </summary>
    public bool SideKeyPageHistoryEnabled
    {
        get => Svc.Settings.SideKeyPageHistoryEnabled;
        set
        {
            if (value == Svc.Settings.SideKeyPageHistoryEnabled) return;
            Svc.Settings.SetSideKeyPageHistoryEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SideKeyPageHistoryHint));
            OnPropertyChanged(nameof(SideKeyForwardConfigEnabled));
        }
    }

    /// <summary>页面翻页开关的说明文案, 明确区分「返回上一级」与「跳回上一个页面」。</summary>
    public string SideKeyPageHistoryHint => Svc.Settings.SideKeyPageHistoryEnabled
        ? "开启: 返回键会在页面历史里后退到上一个页面, 前进键前进到下一页"
        : "已关闭: 只保留「返回上一级」(关闭 / 收起内层、子页面回到来源页), 不会跳回上一个页面; 前进键停用";

    /// <summary>前进按键是否可编辑: 总开关打开且页面翻页打开时才有意义。</summary>
    public bool SideKeyForwardConfigEnabled
        => Svc.Settings.SideKeyNavigationEnabled && Svc.Settings.SideKeyPageHistoryEnabled;

    /// <summary>两个下拉框共用的鼠标键选项(含「不使用」)。</summary>
    public IReadOnlyList<SideKeyChoice> SideKeyButtonOptions => SideKeyChoices;

    /// <summary>「返回」当前选择的鼠标键。</summary>
    public SideKeyChoice SideKeyBackSelected
    {
        get => FindSideKeyChoice(Svc.Settings.SideKeyBackButton, SideKeyButton.XButton1);
        set
        {
            if (value == null || Svc.Settings.SideKeyBackButton == value.Token) return;
            Svc.Settings.SetSideKeyBackButton(value.Token);
            OnPropertyChanged();
        }
    }

    /// <summary>「前进」当前选择的鼠标键。</summary>
    public SideKeyChoice SideKeyForwardSelected
    {
        get => FindSideKeyChoice(Svc.Settings.SideKeyForwardButton, SideKeyButton.XButton2);
        set
        {
            if (value == null || Svc.Settings.SideKeyForwardButton == value.Token) return;
            Svc.Settings.SetSideKeyForwardButton(value.Token);
            OnPropertyChanged();
        }
    }

    private static SideKeyChoice FindSideKeyChoice(string? token, SideKeyButton fallback)
    {
        var parsed = SideKeyNavigationPolicy.ParseToken(token, fallback);
        var canonical = SideKeyNavigationPolicy.ToToken(parsed);
        return SideKeyChoices.FirstOrDefault(c => string.Equals(c.Token, canonical, StringComparison.Ordinal))
               ?? SideKeyChoices[0];
    }

    // ---------------- 软件缩放 ----------------
    //
    // 与"系统 DPI 缩放"是两件事: 那个由 Windows 管、作用于所有程序; 这个是本程序自己缩界面。
    // 播放器的缩放范围: 只有右侧信息栏(含评论区)跟着缩, 视频画面与顶栏保持原尺寸。
    // 不能连视频区一起缩 —— LibVLCSharp.WPF 3.8.0 把控制栏/弹幕层放在一棵独立浮层窗口里,
    // 那层按局部坐标定尺寸、不认祖先缩放, 整窗缩放时实测会与视频区错开 195×186px。
    // 说明文案要把这条讲清楚, 否则会以为"视频没缩放"是 bug。
    //
    // 滑杆绑的是"草稿值"而不是 UiScalePercent: 软件缩放作用于整窗内容(含设置页自身),
    // 若每改一档就 SetUiScalePercent → ApplyAll, 整页重排、滑杆随缩放不断长大/位移,
    // 鼠标下的滑块一路跑开, 根本没法微调到某个百分比。
    // 所以拖动只更新 <see cref="UiScaleDraft"/> 与说明文字, 不碰布局; 松手(DragCompleted)、
    // 点轨道、键盘方向键时由 <see cref="CommitUiScaleDrag"/> 一次性提交并落盘。
    // 提交判定走 <see cref="Helpers.UiScale.NeedsApply"/>: 与已生效值相同就 no-op, 不 Save 不重排。

    /// <summary>软件缩放百分比(已生效值, 80~150, 默认 100)。UI 滑杆不直接绑它, 见 UiScaleDraft。</summary>
    public int UiScalePercent
    {
        get => Svc.Settings.UiScalePercent;
        set
        {
            if (value == Svc.Settings.UiScalePercent) return;
            Svc.Settings.SetUiScalePercent(value);
            // 外部改值(测试/命令)时把草稿也拉齐, 免得滑杆还停在旧草稿上。
            _uiScaleDraft = Svc.Settings.UiScalePercent;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UiScaleDraft));
            OnPropertyChanged(nameof(UiScaleText));
        }
    }

    /// <summary>
    /// 缩放滑杆双向绑定的**草稿值**: 拖动中只更新它和文字, 不触发全局缩放(见类注释)。
    /// get 在未初始化(-1)时回落到已生效值; set 一律夹到合法范围。
    /// </summary>
    public int UiScaleDraft
    {
        get => _uiScaleDraft >= 0 ? _uiScaleDraft : Svc.Settings.UiScalePercent;
        set
        {
            var v = Helpers.UiScale.ClampPercent(value);
            if (_uiScaleDraft == v) return;
            _uiScaleDraft = v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UiScaleText));
        }
    }

    /// <summary>是否正在拖动缩放滑杆(决定说明文字是否带"松开鼠标生效")</summary>
    private bool _uiScaleDragging;

    /// <summary>草稿值; -1 = 尚未与已生效值同步(首次读取时回落)</summary>
    private int _uiScaleDraft = -1;

    /// <summary>缩放滑杆下方那行说明(拖动中显示"松开鼠标生效")</summary>
    public string UiScaleText
    {
        get
        {
            var pct = UiScaleDraft;
            if (_uiScaleDragging && pct != Svc.Settings.UiScalePercent)
                return $"界面缩放 {pct}%（松开鼠标生效）";
            return pct == 100
                ? "界面缩放 100%（默认）"
                : $"界面缩放 {pct}%";
        }
    }

    /// <summary>滑杆开始拖动: 只改说明文字, 不动布局。</summary>
    public void BeginUiScaleDrag()
    {
        if (_uiScaleDragging) return;
        _uiScaleDragging = true;
        OnPropertyChanged(nameof(UiScaleText));
    }

    /// <summary>
    /// 提交草稿: 结束拖动并真正应用缩放。松手 / 点轨道 / 键盘改变都走这里。
    /// 与已生效值相同则 no-op(不 Save、不 ApplyAll), 避免初始化同步时白重排一次。
    /// </summary>
    public void CommitUiScaleDrag()
    {
        var wasDragging = _uiScaleDragging;
        _uiScaleDragging = false;

        var draft = UiScaleDraft;
        if (Helpers.UiScale.NeedsApply(draft, Svc.Settings.UiScalePercent))
            Svc.Settings.SetUiScalePercent(draft);

        // 回读已生效值(夹取后), 让滑杆/文字与存储一致。
        _uiScaleDraft = Svc.Settings.UiScalePercent;
        OnPropertyChanged(nameof(UiScaleDraft));
        OnPropertyChanged(nameof(UiScalePercent));
        if (wasDragging) OnPropertyChanged(nameof(UiScaleText));
    }

    /// <summary>把草稿同步成已生效值(进入设置页 / 外部改值后调)。</summary>
    public void SyncUiScaleDraft()
    {
        _uiScaleDraft = Svc.Settings.UiScalePercent;
        OnPropertyChanged(nameof(UiScaleDraft));
        OnPropertyChanged(nameof(UiScaleText));
    }

    /// <summary>缩放滑杆下限(取自 Helpers.UiScale, 单一来源)</summary>
    public double UiScaleMin => Helpers.UiScale.MinPercent;
    /// <summary>缩放滑杆上限</summary>
    public double UiScaleMax => Helpers.UiScale.MaxPercent;

    // ---------------- 字号 / 行距 ----------------
    //
    // 与上面的「软件缩放」是两件事, 说明文案必须把它们区分开:
    // 软件缩放 = 整窗按比例放大(字、控件、间距、图片一起变, 一屏条目数变少);
    // 字号缩放 = 只放大文字(控件不动, 一屏条目数几乎不变)。
    // 这里不需要"拖动只预览、松手才提交"那套(与软件缩放相反): 字号只是改字典里的几个 Double,
    // WPF 增量重排、滑杆自身尺寸不受影响, 所以用分段按钮点一下就生效。
    // 用分段按钮而不是滑杆: 五档够用, 且"标准/大/更大"比"112%"更好理解。
    // 档位定义只在 Helpers.UiTextScale.Presets 一处。

    /// <summary>字号缩放百分比(已生效值, 85~140, 默认 110)。</summary>
    public int UiTextScalePercent
    {
        get => Svc.Settings.UiTextScalePercent;
        set
        {
            if (value == Svc.Settings.UiTextScalePercent) return;
            Svc.Settings.SetUiTextScalePercent(value);
            RaiseTextScaleChanged();
        }
    }

    /// <summary>字号档位的可选项(设置页分段按钮的数据源)。</summary>
    public IReadOnlyList<TextScalePresetOption> TextScaleOptions { get; } = BuildTextScaleOptions();

    private static IReadOnlyList<TextScalePresetOption> BuildTextScaleOptions()
    {
        var list = new List<TextScalePresetOption>();
        foreach (var (percent, label) in Helpers.UiTextScale.Presets)
            list.Add(new TextScalePresetOption(percent, label));
        return list;
    }

    /// <summary>
    /// 字号那一行的说明文字: 当前档 + 具体百分比 + 与"软件缩放"的区别。
    /// 说明必须点明"只放大文字、控件不变" —— 否则会以为它与软件缩放重复。
    /// </summary>
    public string TextScaleText
    {
        get
        {
            var pct = Svc.Settings.UiTextScalePercent;
            var label = LabelFor(pct);
            var head = label.Length > 0 ? $"{label}（{pct}%）" : $"{pct}%";
            return pct == Helpers.UiTextScale.DefaultPercent
                ? $"字号 {head}（默认）；只放大文字，按钮与间距不变"
                : $"字号 {head}；只放大文字，按钮与间距不变";
        }
    }

    private static string LabelFor(int percent)
    {
        foreach (var (p, label) in Helpers.UiTextScale.Presets)
            if (p == percent) return label;
        return "";
    }

    /// <summary>当前档位的说明行(供 XAML 里的分段按钮绑定选中态用)。</summary>
    public bool IsTextScaleDefault => Svc.Settings.UiTextScalePercent == Helpers.UiTextScale.DefaultPercent;

    /// <summary>把字号恢复默认档(设置页「恢复默认」按钮)。</summary>
    public void ResetTextScale() => UiTextScalePercent = Helpers.UiTextScale.DefaultPercent;

    /// <summary>行距倍率百分比(已生效值, 85~150, 默认 100)。</summary>
    public int UiLineSpacingPercent
    {
        get => Svc.Settings.UiLineSpacingPercent;
        set
        {
            if (value == Svc.Settings.UiLineSpacingPercent) return;
            Svc.Settings.SetUiLineSpacingPercent(value);
            RaiseTextScaleChanged();
        }
    }

    /// <summary>行距档位的可选项(设置页分段按钮的数据源)。</summary>
    public IReadOnlyList<TextScalePresetOption> LineSpacingOptions { get; } = BuildLineSpacingOptions();

    private static IReadOnlyList<TextScalePresetOption> BuildLineSpacingOptions()
    {
        var list = new List<TextScalePresetOption>();
        foreach (var (percent, label) in Helpers.UiTextScale.LineSpacingPresets)
            list.Add(new TextScalePresetOption(percent, label));
        return list;
    }

    /// <summary>行距那一行的说明文字。</summary>
    public string LineSpacingText
    {
        get
        {
            var pct = Svc.Settings.UiLineSpacingPercent;
            var label = LabelForLineSpacing(pct);
            var head = label.Length > 0 ? $"{label}（{pct}%）" : $"{pct}%";
            return pct == Helpers.UiTextScale.DefaultLineSpacing
                ? $"行距 {head}（默认）；只影响多行段落，单行标签不变"
                : $"行距 {head}；只影响多行段落，单行标签不变";
        }
    }

    private static string LabelForLineSpacing(int percent)
    {
        foreach (var (p, label) in Helpers.UiTextScale.LineSpacingPresets)
            if (p == percent) return label;
        return "";
    }

    /// <summary>把行距恢复默认档。</summary>
    public void ResetLineSpacing() => UiLineSpacingPercent = Helpers.UiTextScale.DefaultLineSpacing;

    /// <summary>字号/行距任一变化后, 把相关属性一起通知一遍(思路同 RaiseAccentChanged)。</summary>
    private void RaiseTextScaleChanged()
    {
        OnPropertyChanged(nameof(UiTextScalePercent));
        OnPropertyChanged(nameof(TextScaleText));
        OnPropertyChanged(nameof(IsTextScaleDefault));
        OnPropertyChanged(nameof(IsTextScale90));
        OnPropertyChanged(nameof(IsTextScale100));
        OnPropertyChanged(nameof(IsTextScale110));
        OnPropertyChanged(nameof(IsTextScale120));
        OnPropertyChanged(nameof(IsTextScale130));
        OnPropertyChanged(nameof(UiLineSpacingPercent));
        OnPropertyChanged(nameof(LineSpacingText));
        OnPropertyChanged(nameof(IsLineSpacingDefault));
        OnPropertyChanged(nameof(IsLineSpacing90));
        OnPropertyChanged(nameof(IsLineSpacing100));
        OnPropertyChanged(nameof(IsLineSpacing115));
        OnPropertyChanged(nameof(IsLineSpacing130));
    }

    /// <summary>行距是否处于默认档。</summary>
    public bool IsLineSpacingDefault
        => Svc.Settings.UiLineSpacingPercent == Helpers.UiTextScale.DefaultLineSpacing;

    // 分段单选(RadioButton)的选中态。
    // 沿用「主题色来源」「窗口背景材质」那套写法: 每个档位一个 bool 属性,
    // 而不是 ItemsControl + 转换器 —— 避免设置页出现第三种"看起来一样、行为略有差异"的分段控件。
    // setter 里的 `if (!value) return` 不是多余的: 同组里被取消选中的旧项也会收到
    // false, 不挡掉就会"先落一次别的档, 界面闪一下再变回目标档"(见 IsAccentDefault)。

    /// <summary>字号档: 紧凑 90%</summary>
    public bool IsTextScale90
    {
        get => Svc.Settings.UiTextScalePercent == 90;
        set { if (value) UiTextScalePercent = 90; }
    }

    /// <summary>字号档: 标准 100%</summary>
    public bool IsTextScale100
    {
        get => Svc.Settings.UiTextScalePercent == 100;
        set { if (value) UiTextScalePercent = 100; }
    }

    /// <summary>字号档: 大 110%(默认)</summary>
    public bool IsTextScale110
    {
        get => Svc.Settings.UiTextScalePercent == 110;
        set { if (value) UiTextScalePercent = 110; }
    }

    /// <summary>字号档: 更大 120%</summary>
    public bool IsTextScale120
    {
        get => Svc.Settings.UiTextScalePercent == 120;
        set { if (value) UiTextScalePercent = 120; }
    }

    /// <summary>字号档: 超大 130%</summary>
    public bool IsTextScale130
    {
        get => Svc.Settings.UiTextScalePercent == 130;
        set { if (value) UiTextScalePercent = 130; }
    }

    /// <summary>行距档: 紧凑 90%</summary>
    public bool IsLineSpacing90
    {
        get => Svc.Settings.UiLineSpacingPercent == 90;
        set { if (value) UiLineSpacingPercent = 90; }
    }

    /// <summary>行距档: 标准 100%(默认)</summary>
    public bool IsLineSpacing100
    {
        get => Svc.Settings.UiLineSpacingPercent == 100;
        set { if (value) UiLineSpacingPercent = 100; }
    }

    /// <summary>行距档: 宽松 115%</summary>
    public bool IsLineSpacing115
    {
        get => Svc.Settings.UiLineSpacingPercent == 115;
        set { if (value) UiLineSpacingPercent = 115; }
    }

    /// <summary>行距档: 很宽松 130%</summary>
    public bool IsLineSpacing130
    {
        get => Svc.Settings.UiLineSpacingPercent == 130;
        set { if (value) UiLineSpacingPercent = 130; }
    }

    /// <summary>字号档位上限/下限(分段按钮用不到, 留给将来的滑杆与单测)。</summary>
    public double TextScaleMin => Helpers.UiTextScale.MinPercent;
    /// <inheritdoc cref="TextScaleMin"/>
    public double TextScaleMax => Helpers.UiTextScale.MaxPercent;

    // ---------------- 滚轮速度 ----------------
    //
    // 语义是"每格滑多远"的百分比: 100% = 与引擎默认一格的距离相同, 250% = 2.5 倍。
    // 弹簧平滑(滑过去而不是瞬移)由 Helpers/WheelScroll 统一施加, 这里只调距离。
    // 条目滚动的虚拟化列表(动态页动态流等)不受影响, 保持引擎原生的"一格 3 条"。

    /// <summary>滚轮速度百分比(100 = 原生距离; 默认 250)</summary>
    public int WheelSpeedPercent
    {
        get => Svc.Settings.WheelSpeedPercent;
        set
        {
            if (value == Svc.Settings.WheelSpeedPercent) return;
            Svc.Settings.SetWheelSpeedPercent(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(WheelSpeedText));
        }
    }

    /// <summary>滚轮速度滑杆下方那行说明(与其它滑杆同款: 数值写进描述行)</summary>
    public string WheelSpeedText => WheelSpeedPercent == 100
        ? "滚轮速度 100%（与系统默认距离相同）"
        : $"滚轮速度 {WheelSpeedPercent}%（系统默认的 {WheelSpeedPercent / 100.0:0.##} 倍）";

    /// <summary>滚轮速度滑杆下限(取自 Helpers/WheelScroll, 单一来源)</summary>
    public double WheelSpeedMin => Helpers.WheelScroll.MinPercent;
    /// <summary>滚轮速度滑杆上限</summary>
    public double WheelSpeedMax => Helpers.WheelScroll.MaxPercent;

    // ---------------- 卡片列数 ----------------
    //
    // 0 = 自动(按窗口宽度算); 2~8 = 固定列数。
    // 作用于所有卡片页: 首页/历史/收藏/搜索/分区/稍后再看/关注/个人空间 共用同一套卡片墙。

    /// <summary>卡片页每行显示几列(0 = 自动)</summary>
    public int CardColumns
    {
        get => Svc.Settings.CardColumns;
        set
        {
            if (value == Svc.Settings.CardColumns) return;
            Svc.Settings.SetCardColumns(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CardColumnsText));
            OnPropertyChanged(nameof(IsCardColumnsAuto));
        }
    }

    /// <summary>列数是"自动"还是"固定几列"</summary>
    public bool IsCardColumnsAuto => CardColumns <= 0;

    /// <summary>列数滑杆下方那行说明(与其它滑杆同款: 数值写进描述行)</summary>
    public string CardColumnsText => CardColumns <= 0
        ? "自动（按窗口宽度排列）"
        : $"固定每行 {CardColumns} 列";

    /// <summary>列数滑杆下限(0 = 自动)</summary>
    public double CardColumnsMin => 0;
    /// <summary>列数滑杆上限(取自 Helpers.CardWall, 单一来源)</summary>
    public double CardColumnsMax => Helpers.CardWall.FixedColumnsMax;

    // ----------------- 首页推荐来源(网页版 / App 端) -----------------

    /// <summary>推荐来源下拉框的显示项</summary>
    private static readonly (string Label, RecommendSource Value)[] RecommendChoices =
    {
        ("网页版推荐", RecommendSource.Web),
        ("App 端推荐", RecommendSource.App),
    };

    /// <summary>下拉框数据源(顺序即界面顺序)</summary>
    public string[] RecommendOptions { get; } =
        RecommendChoices.Select(c => c.Label).ToArray();

    /// <summary>
    /// 当前推荐来源(字符串投影, 理由同 ThemeSelected —— SettingsStore 没有变化通知)。
    /// setter 里落盘 + 推自己的通知: 下拉框的 SelectedItem 靠 getter 读回显示文字。
    /// </summary>
    public string RecommendSelected
    {
        get
        {
            foreach (var c in RecommendChoices)
                if (c.Value == Svc.Settings.RecommendSource) return c.Label;
            return RecommendChoices[0].Label;
        }
        set
        {
            var hit = RecommendChoices.FirstOrDefault(c => c.Label == value);
            if (hit.Label == null) return;
            if (hit.Value == Svc.Settings.RecommendSource) return;
            Svc.Settings.SetRecommendSource(hit.Value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RecommendSourceHint));
        }
    }

    /// <summary>
    /// 当前来源的一句话说明。
    /// 不强推 App "更准": 实测它对第三方客户端可能返回更通用的内容,
    /// 文案要如实说明差异, 由用户自己选。
    /// </summary>
    public string RecommendSourceHint => Svc.Settings.RecommendSource == RecommendSource.App
        ? "使用 B 站手机客户端首页推荐流, 每次 10 条; 第三方客户端拿到的内容可能比网页版更通用"
        : "使用网页版「为你推荐」流, 每次最多 30 条, 通常更贴近网页端口味";

    // ----------------- 「我的」默认展示内容 -----------------

    /// <summary>「我的」下方默认内容下拉框选项(顺序与 MineSectionPreference.All 一致)。</summary>
    public string[] MineDefaultPageOptions { get; } =
        MineSectionPreference.All.Select(c => c.Label).ToArray();

    /// <summary>当前「我的」下方默认展示内容(字符串投影, 理由同 RecommendSelected)。</summary>
    public string MineDefaultPageSelected
    {
        get => MineSectionPreference.LabelOf(Svc.Settings.MineDefaultPage);
        set
        {
            var id = MineSectionPreference.IdOfLabel(value);
            if (string.Equals(id, Svc.Settings.MineDefaultPage, StringComparison.Ordinal)) return;
            Svc.Settings.SetMineDefaultPage(id);
            OnPropertyChanged();
            OnPropertyChanged(nameof(MineDefaultPageHint));
        }
    }

    /// <summary>说明上方资料卡不变、只替换下方内容区。</summary>
    public string MineDefaultPageHint
    {
        get
        {
            var id = MineSectionPreference.Normalize(Svc.Settings.MineDefaultPage);
            return id == MineSectionPreference.DefaultId
                ? "「我的」下方默认展示我的收藏夹卡片墙（上方资料卡保持不变）"
                : $"「我的」上方资料卡仍在原位置，下方默认展示「{MineSectionPreference.LabelOf(id)}」（往下滑时资料卡随内容收起）";
        }
    }

    // ----------------- 跳过赞助片段(SponsorBlock) -----------------

    /// <summary>
    /// 总开关。关掉之后: 播放器不再自动跳过任何片段, 也不会再向社区服务端查询。
    /// 默认关 —— 开着意味着每条视频的 BV 号都会被发到第三方服务器, 这必须由用户自己选。
    /// </summary>
    public bool SponsorBlockEnabled
    {
        get => Svc.Settings.SponsorBlockEnabled;
        set
        {
            Svc.Settings.SetSponsorBlock(value, CurrentCategoryCsv());
            OnPropertyChanged();
            OnPropertyChanged(nameof(SponsorBlockSummary));
        }
    }

    /// <summary>
    /// 片段类别勾选项(多选)。列表本身来自 Models 里的 SponsorCategories.All ——
    /// 界面顺序、id、中文名都只有那一处定义, 加一个类别不用改这里。
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<SponsorCategoryOption> SponsorCategoryOptions { get; } = new();

    /// <summary>当前勾选情况的一句话说明(让用户确认自己的勾选被解析成了什么)</summary>
    public string SponsorBlockSummary
    {
        get
        {
            var n = SponsorCategoryOptions.Count(o => o.IsChecked);
            if (n == 0) return "未勾选任何类别 —— 相当于不跳过";
            var names = string.Join("、", SponsorCategoryOptions.Where(o => o.IsChecked).Select(o => o.Label));
            return $"已勾选 {n} 类: {names}";
        }
    }

    /// <summary>把勾选项拼成逗号分隔的 category 串(存进设置的那份)</summary>
    private string CurrentCategoryCsv()
        => string.Join(",", SponsorCategoryOptions.Where(o => o.IsChecked).Select(o => o.Id));

    /// <summary>类别勾选变化: 重新落盘并刷新说明文字</summary>
    private void OnCategoryOptionChanged()
    {
        Svc.Settings.SetSponsorBlock(Svc.Settings.SponsorBlockEnabled, CurrentCategoryCsv());
        OnPropertyChanged(nameof(SponsorBlockSummary));
    }

    // ----------------- 托盘 -----------------

    /// <summary>
    /// 关闭主窗口时最小化到托盘(默认开)。
    /// 关闭这个开关后, 点右上角关闭键就是真的退出程序 —— 一部分用户不接受"关了还在后台跑"。
    /// </summary>
    public bool CloseToTray
    {
        get => Svc.Settings.CloseToTray;
        set
        {
            if (value == Svc.Settings.CloseToTray) return;
            Svc.Settings.SetCloseToTray(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseToTrayHint));
        }
    }

    public string CloseToTrayHint => Svc.Settings.CloseToTray
        ? "点右上角关闭键会收进系统托盘, 双击托盘图标可恢复"
        : "点右上角关闭键将直接退出程序";

    /// <summary>立即把主界面收进托盘(等价于点关闭键的效果, 方便先试一下手感)</summary>
    public ICommand MinimizeToTrayCommand { get; }

    /// <summary>重新打开设置向导(设置 → 关于 → 软件「重新打开」)。</summary>
    public ICommand ShowOnboardingCommand { get; }

    // ----------------- 链接打开方式(issue #111) -----------------

    /// <summary>
    /// 点击正文里的链接时用系统默认浏览器打开(默认关 = 用内置浏览器)。
    /// 只影响网页链接(<see cref="LinkLauncher.OpenWebBrowser"/>); 内置浏览器里的
    /// "在浏览器中打开"按钮始终走系统浏览器, 不受这个开关影响。
    /// B 站视频 / 番剧 / 直播链接不走这里 —— 它们在应用内播放(见 <see cref="Services.BiliMediaRouter"/>)。
    /// </summary>
    public bool OpenLinksInExternalBrowser
    {
        get => Svc.Settings.OpenLinksInExternalBrowser;
        set
        {
            if (value == Svc.Settings.OpenLinksInExternalBrowser) return;
            Svc.Settings.OpenLinksInExternalBrowser = value;
            Svc.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(OpenLinksInExternalBrowserHint));
        }
    }

    public string OpenLinksInExternalBrowserHint => Svc.Settings.OpenLinksInExternalBrowser
        ? "普通网页链接交给系统默认浏览器打开; B 站视频 / 番剧 / 直播链接始终在应用内播放"
        : "普通网页链接在应用内置浏览器中打开, 共用 B 站登录态; B 站视频 / 番剧 / 直播链接始终在应用内播放";

    // ----------------- 免登录 1080P -----------------

    /// <summary>
    /// 未登录时把匿名可见清晰度从 360P/480P 提到 720P/1080P(默认开)。
    /// 已登录用户不受影响 —— 那种情况按账号等级取流, 开关不参与(见 ApiClient.ApplyTryLook)。
    /// </summary>
    public bool NoLogin1080P
    {
        get => Svc.Settings.NoLogin1080P;
        set
        {
            if (value == Svc.Settings.NoLogin1080P) return;
            Svc.Settings.SetNoLogin1080P(value);
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 副标题随登录态变化 —— 这个开关只对未登录有意义, 登录用户看到"已登录, 按账号等级取流"
    /// 才不会以为是开关坏了。
    /// </summary>
    public string NoLogin1080PHint => IsLoggedIn
        ? "已登录, 按账号等级取流, 此开关不参与"
        : "未登录也能看 1080P; 关闭后回到 360P/480P";

    // ----------------- 单窗口模式 -----------------

    /// <summary>
    /// 单窗口模式(默认开): 播放器内嵌到主窗口, 不再另开播放器顶层窗口。
    /// 开关在下一次起播时生效; 已打开的播放器不受影响。
    /// </summary>
    public bool SingleWindowMode
    {
        get => Svc.Settings.SingleWindowMode;
        set
        {
            if (value == Svc.Settings.SingleWindowMode) return;
            Svc.Settings.SetSingleWindowMode(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SingleWindowModeHint));
        }
    }

    public string SingleWindowModeHint => Svc.Settings.SingleWindowMode
        ? "播放器在主窗口内打开, 不另建窗口; 点「返回」可后台继续播放, 右下角「播放页」回到播放器"
        : "播放器使用独立窗口; 开启后视频/直播/本地播放都内嵌到主窗口, 下一次打开视频时生效";

    // ----------------- 播放器窗口大小记忆 -----------------

    /// <summary>
    /// 是否记住播放器窗口大小和位置(默认开)。
    /// 只记宽高与位置, 不记最大化状态 —— 全屏是临时态, 不该带到下一次启动。
    /// </summary>
    public bool RememberPlayerWindowSize
    {
        get => Svc.Settings.RememberPlayerWindowSize;
        set
        {
            if (value == Svc.Settings.RememberPlayerWindowSize) return;
            Svc.Settings.SetRememberPlayerWindowSize(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RememberPlayerWindowSizeHint));
        }
    }

    /// <summary>副标题: 说明它记什么、什么时候生效, 以及关掉后的行为</summary>
    public string RememberPlayerWindowSizeHint => Svc.Settings.RememberPlayerWindowSize
        ? "关闭播放器时记住窗口大小和位置, 下次打开沿用"
        : "播放器每次打开都用默认窗口大小并居中显示";

    /// <summary>
    /// 是否记住主界面窗口大小和位置(issue #98)。
    /// 与播放器开关独立: 两者是完全不同的窗口, 可能只想让其中一个保持固定。
    /// </summary>
    public bool RememberMainWindowPlacement
    {
        get => Svc.Settings.RememberMainWindowPlacement;
        set
        {
            if (value == Svc.Settings.RememberMainWindowPlacement) return;
            Svc.Settings.SetRememberMainWindowPlacement(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RememberMainWindowPlacementHint));
        }
    }

    /// <summary>副标题: 同一套"开启后沿用、关闭后回到 XAML 默认"的说法, 两个开关才好对比。</summary>
    public string RememberMainWindowPlacementHint => Svc.Settings.RememberMainWindowPlacement
        ? "退出时记住主界面窗口大小、位置和最大化状态, 下次启动沿用"
        : "主界面每次启动都用默认窗口大小并居中显示";

    // ----------------- 硬件解码(issue #119) -----------------

    /// <summary>
    /// 是否允许 libmpv 硬件解码（默认开，hwdec=auto-safe）。关掉后新起播的文件以 hwdec=no 走 CPU 软解；
    /// 按逐文件 mpv 选项生效，**不需要重启应用**，下一次起播就生效。
    /// </summary>
    public bool HardwareDecoding
    {
        get => Svc.Settings.HardwareDecodingEnabled;
        set
        {
            if (value == Svc.Settings.HardwareDecodingEnabled) return;
            Svc.Settings.SetHardwareDecodingEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(HardwareDecodingHint));
        }
    }

    /// <summary>说明用途、代价与生效时机(避免用户以为关了马上会对当前画面生效)。</summary>
    public string HardwareDecodingHint
    {
        get
        {
            if (!Svc.Settings.HardwareDecodingEnabled)
                return "已关闭：新起播的视频用 CPU 软解（hwdec=no），更吃 CPU；下次起播生效";
            // 自动自愈是**会话级**的: 设置本身仍写着“开”, 但本次运行已经临时软解。
            // 不解释的话用户会看到开关是开的、却一直在软解。
            if (PlaybackCompatibility.ForceSoftwareDecode)
                return "本次运行检测到画面冻结，已临时改用软解；重新打开应用可恢复硬解，也可在此关闭此项";
            return "默认开启（hwdec=auto-safe）；若硬解花屏/画面冻结可关闭此项改用软解（更吃 CPU，下次起播生效）";
        }
    }

    // ----------------- 默认画质 -----------------

    /// <summary>默认画质下拉框的显示项(顺序即 QualityPreference.All 的顺序)</summary>
    public string[] QualityOptions { get; } =
        QualityPreference.All.Select(c => c.Label).ToArray();

    /// <summary>
    /// 当前默认画质(用**字符串投影**, 理由同 CdnModeSelected —— SettingsStore 没有变化通知,
    /// 直接绑 qn 会在别处改动后不刷新)。
    ///
    /// setter 里落盘 + 推自己的通知: 下拉框的 SelectedItem 靠 getter 读回显示文字,
    /// WPF 在 TwoWay 回写后不会重新读一遍 —— 不推通知的话方框里可能停在旧文字上。
    /// </summary>
    public string QualitySelected
    {
        get => QualityPreference.LabelOf(Svc.Settings.PreferredQualityQn);
        set
        {
            var qn = QualityPreference.QnOf(value);
            if (qn == Svc.Settings.PreferredQualityQn) return;
            Svc.Settings.SetPreferredQuality(qn);
            OnPropertyChanged();
            OnPropertyChanged(nameof(QualityHint));
        }
    }

    /// <summary>
    /// 副标题: 把"预先选定 + 不可用时自动降级"这条行为写清楚 ——
    /// 这是本设置项唯一容易误解的地方(用户会以为选了 4K 就一定有 4K)。
    /// </summary>
    public string QualityHint =>
        Svc.Settings.PreferredQualityQn == QualityPreference.AutoQn
            ? "每次起播自动取当前账号可用的最高清晰度(最高到 4K; 杜比视界/HDR/8K 播放器暂不支持, 不在清晰度菜单里)"
            : $"每次起播都请求 {QualityPreference.LabelOf(Svc.Settings.PreferredQualityQn)}; " +
              "该清晰度不存在或没有权限时自动降到可用的下一档";

    // ----------------- 默认长按倍速 -----------------

    /// <summary>
    /// 默认长按倍速下拉框选项(与长按倍速 OSD 三档 1.5x / 2.0x / 3.0x 一致)。
    /// 读写的就是 SettingsStore.FastForwardRate —— 鼠标长按画面与键盘长按快进键
    /// 在 StartFastForward 里共用同一个 RememberedFastForwardRate 现读该值, 改完立即生效。
    /// </summary>
    public string[] LongPressSpeedOptions { get; } =
        FastForwardSpeedPolicy.Steps
            .Select(s => s.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "x")
            .ToArray();

    /// <summary>当前默认长按倍速(字符串投影, 理由同 QualitySelected)。</summary>
    public string LongPressSpeedSelected
    {
        get
        {
            var rate = FastForwardSpeedPolicy.Normalize(Svc.Settings.FastForwardRate);
            var idx = Array.IndexOf(FastForwardSpeedPolicy.Steps, rate);
            return LongPressSpeedOptions[idx < 0 ? 0 : idx];
        }
        set
        {
            var idx = Array.IndexOf(LongPressSpeedOptions, value);
            if (idx < 0) return;
            var rate = FastForwardSpeedPolicy.Steps[idx];
            if (Math.Abs(Svc.Settings.FastForwardRate - rate) < 0.001f) return;
            Svc.Settings.SetFastForwardRate(rate);
            OnPropertyChanged();
        }
    }

    /// <summary>副标题如实说明两个长按入口共用, 以及长按中切档的记忆行为。</summary>
    public string LongPressSpeedHint =>
        "鼠标长按画面、键盘长按快进键（默认 →）都切到该倍速，松手恢复原倍速；长按中按 ↑/↓ 或滚轮切档也会记住为新档位";

    // ----------------- 音质 -----------------

    /// <summary>音质下拉框的显示项(顺序即 AudioPreference.All 的顺序)</summary>
    public string[] AudioTierOptions { get; } =
        AudioPreference.All.Select(AudioPreference.LabelOf).ToArray();

    /// <summary>
    /// 当前音质档位(字符串投影, 理由同 QualitySelected)。
    /// 与播放器控制栏那枚音质按钮读写同一个配置, 两处随时一致。
    /// </summary>
    public string AudioTierSelected
    {
        get => AudioPreference.LabelOf(Svc.Settings.PreferredAudioTier);
        set
        {
            var tier = AudioPreference.Normalize(
                AudioPreference.All.FirstOrDefault(t => AudioPreference.LabelOf(t) == value));
            if (tier == Svc.Settings.PreferredAudioTier) return;
            Svc.Settings.PreferredAudioTier = tier;
            Svc.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(AudioTierHint));
        }
    }

    /// <summary>副标题: 说明"只换音轨不换画质"与降级规则</summary>
    public string AudioTierHint =>
        Svc.Settings.PreferredAudioTier == AudioTier.Auto
            ? "有 Hi-Res 无损 / 杜比音轨时优先使用, 否则用可用的最高音质; 普通视频仍是 192K AAC"
            : $"播放器优先使用 {AudioPreference.LabelOf(Svc.Settings.PreferredAudioTier)}; " +
              "该视频没有这一档时自动降到可用音质, 不影响画面清晰度";

    // ----------------- 下载附属文件与格式 -----------------

    /// <summary>下载时随包保存弹幕(默认开)。与下载窗的勾选读写同一个配置。</summary>
    public bool DownloadSaveDanmaku
    {
        get => Svc.Settings.DownloadSaveDanmaku;
        set
        {
            if (value == Svc.Settings.DownloadSaveDanmaku) return;
            Svc.Settings.DownloadSaveDanmaku = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>下载时随包保存字幕(默认开)。</summary>
    public bool DownloadSaveSubtitles
    {
        get => Svc.Settings.DownloadSaveSubtitles;
        set
        {
            if (value == Svc.Settings.DownloadSaveSubtitles) return;
            Svc.Settings.DownloadSaveSubtitles = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>下载时随包保存同名封面图片(默认开)。</summary>
    public bool DownloadSaveCover
    {
        get => Svc.Settings.DownloadSaveCover;
        set
        {
            if (value == Svc.Settings.DownloadSaveCover) return;
            Svc.Settings.DownloadSaveCover = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>下载保存格式的显示项(顺序即下拉框顺序)。</summary>
    public string[] DownloadOutputOptions { get; } =
    {
        DownloadSelection.LabelOfOutput(DownloadOutput.MuxedMp4),
        DownloadSelection.LabelOfOutput(DownloadOutput.Separate),
        DownloadSelection.LabelOfOutput(DownloadOutput.AudioOnly),
        DownloadSelection.LabelOfOutput(DownloadOutput.CoverOnly),
    };

    /// <summary>
    /// 当前保存格式(字符串投影, 理由同 QualitySelected)。
    /// 与下载窗的「保存格式」读写同一个配置。
    /// </summary>
    public string DownloadOutputLabel
    {
        get => DownloadSelection.LabelOfOutput(Svc.Settings.DownloadOutput);
        set
        {
            var output = DownloadSelection.OutputOfLabel(value);
            if (output == Svc.Settings.DownloadOutput) return;
            Svc.Settings.DownloadOutput = output;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    // ----------------- 高音质音轨 -----------------

    /// <summary>
    /// 优先 Hi-Res 无损 / 杜比音轨。开启后取流请求带 fnval=4048,
    /// 有 30251(FLAC) / 30250(杜比) 时优先使用; 普通视频仍回落到 192K AAC。
    /// </summary>
    public bool PreferHighQualityAudio
    {
        get => Svc.Settings.PreferHighQualityAudio;
        set
        {
            if (value == Svc.Settings.PreferHighQualityAudio) return;
            Svc.Settings.PreferHighQualityAudio = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>副标题: 说清楚"需要大会员且视频本身提供", 避免普通视频没变化被当成开关坏了</summary>
    public string PreferHighQualityAudioHint =>
        "有 Hi-Res 无损 / 杜比音轨时优先使用; 需要大会员且视频本身提供, 普通视频仍是 192K AAC";

    // ----------------- 音量均衡 -----------------

    /// <summary>
    /// 音量均衡(响度归一化): 经 SettingsStore.SetVolumeNormalization 落盘并广播,
    /// 已打开的播放器立即挂上/卸下 loudnorm 音频滤镜。
    /// </summary>
    public bool VolumeNormalization
    {
        get => Svc.Settings.VolumeNormalization;
        set
        {
            if (value == Svc.Settings.VolumeNormalization) return;
            Svc.Settings.SetVolumeNormalization(value);
            OnPropertyChanged();
        }
    }

    public string VolumeNormalizationHint =>
        "自动平衡不同视频之间忽大忽小的响度, 防止切视频时声音突然炸耳; 开启后立即生效";

    // ----------------- 自动续播 -----------------

    /// <summary>打开视频时自动跳到此前的本机 / B 站云端进度</summary>
    public bool AutoResume
    {
        get => Svc.Settings.AutoResume;
        set
        {
            if (value == Svc.Settings.AutoResume) return;
            Svc.Settings.AutoResume = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>副标题: 说明关闭后仍然记录, 只是不自动跳</summary>
    public string AutoResumeHint =>
        "打开视频时自动跳到此前的观看进度(本机记录 + B 站云端); 关闭后仍会记录, 只是从头播放";

    public bool OpenVideoOnComments
    {
        get => Svc.Settings.OpenVideoOnComments;
        set
        {
            if (value == Svc.Settings.OpenVideoOnComments) return;
            Svc.Settings.OpenVideoOnComments = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>「记录评论」: 发表成功的评论是否写入本机评论记录 (默认开)。</summary>
    public bool SaveReply
    {
        get => Svc.Settings.SaveReply;
        set
        {
            if (value == Svc.Settings.SaveReply) return;
            Svc.Settings.SaveReply = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    // ----------------- 相关视频 -----------------

    /// <summary>
    /// 是否在播放器信息栏显示「相关视频」(默认开)。
    /// 关闭后播放器不再请求相关视频接口, 信息栏也不显示那一块。
    /// </summary>
    public bool ShowRelatedVideos
    {
        get => Svc.Settings.ShowRelatedVideos;
        set
        {
            if (value == Svc.Settings.ShowRelatedVideos) return;
            Svc.Settings.SetShowRelatedVideos(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowRelatedVideosHint));
        }
    }

    /// <summary>
    /// 副标题: 说清关闭后的行为(不再请求 + 不再显示 + 简介不再折叠), 以及立即生效。
    /// 简介折叠是为了给相关视频让位置, 两者联动(见 DescFoldPolicy):
    /// 不写明的话会以为"关掉推荐"与"简介折着"是两件互不相干的事。
    /// </summary>
    public string ShowRelatedVideosHint => Svc.Settings.ShowRelatedVideos
        ? "播放器右侧简介下方显示相关推荐; 关闭后不再加载相关视频, 简介也不再折叠"
        : "已关闭, 播放器不再请求与显示相关视频, 简介整段展开";

    // ----------------- 骨架屏动效 -----------------

    /// <summary>
    /// 骨架屏占位动效是否跟随系统「动画效果」(默认)。
    ///
    /// 三档做成三颗 RadioButton(与「窗口背景材质」「主题色来源」同一套 SegmentRadioStyle),
    /// setter 只处理 true —— WPF 在组内切换时会先把旧项 IsChecked 写 false,
    /// TwoWay 绑定会把 false 也送进来, 无条件处理会把刚选中的那项立刻盖回去(点着没反应)。
    ///   这个坑在 IsMaterialNone 那组已经踩过并写在注释里, 这里照抄同一套写法。
    /// </summary>
    public bool IsSkeletonMotionFollowSystem
    {
        get => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.FollowSystem;
        set { if (!value || IsSkeletonMotionFollowSystem) return; ApplySkeletonMotion(SkeletonMotionMode.FollowSystem); }
    }

    /// <summary>骨架动效: 总是播放(系统关掉动画时也播)。</summary>
    public bool IsSkeletonMotionAlways
    {
        get => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.Always;
        set { if (!value || IsSkeletonMotionAlways) return; ApplySkeletonMotion(SkeletonMotionMode.Always); }
    }

    /// <summary>骨架动效: 从不播放(骨架静止显形, 也不做淡出)。</summary>
    public bool IsSkeletonMotionNever
    {
        get => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.Never;
        set { if (!value || IsSkeletonMotionNever) return; ApplySkeletonMotion(SkeletonMotionMode.Never); }
    }

    /// <summary>当前档位的说明(用户一眼知道选了会怎样)。</summary>
    public string SkeletonMotionHint => Svc.Settings.SkeletonMotionMode switch
    {
        SkeletonMotionMode.Always => "加载时占位块持续呼吸, 即使系统已关闭动画效果",
        SkeletonMotionMode.Never => "占位块静止显示, 不做呼吸也不做淡出 —— 最省电, 适合低配机",
        _ => Svc.Settings.SkeletonMotionMode == SkeletonMotionMode.FollowSystem
             ? "跟随系统「辅助功能 → 视觉效果 → 动画效果」开关; 系统关掉时占位块静止"
             : "跟随系统「动画效果」开关",
    };

    private void ApplySkeletonMotion(SkeletonMotionMode mode)
    {
        Svc.Settings.SetSkeletonMotionMode(mode);
        // 组里被取消选中的那两项也要跟着刷新
        OnPropertyChanged(nameof(IsSkeletonMotionFollowSystem));
        OnPropertyChanged(nameof(IsSkeletonMotionAlways));
        OnPropertyChanged(nameof(IsSkeletonMotionNever));
        OnPropertyChanged(nameof(SkeletonMotionHint));
    }

    // ----------------- 详情栏展开把手 -----------------

    /// <summary>
    /// 播放器详情栏左缘那条「展开/收起」把手是否显示(默认开)。
    /// 关掉之后那条窄条不再出现, 右栏保持常规的 400 宽。
    /// </summary>
    public bool ShowInfoExpandGrip
    {
        get => Svc.Settings.ShowInfoExpandGrip;
        set
        {
            if (value == Svc.Settings.ShowInfoExpandGrip) return;
            Svc.Settings.SetShowInfoExpandGrip(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowInfoExpandGripHint));
        }
    }

    /// <summary>
    /// 副标题: 说清这个把手干什么、关掉之后怎么用, 以及立即生效。
    /// 必须写明"关掉只是没有入口, 已展开的仍能按 Esc 收回" —— 否则会担心
    /// 关掉开关时万一正处于展开态, 就再也回不到视频了。
    /// </summary>
    public string ShowInfoExpandGripHint => Svc.Settings.ShowInfoExpandGrip
        ? "详情栏左缘显示一条展开把手, 点一下让详情栏(含评论区)铺满整个窗口"
        : "已隐藏该把手; 详情栏保持常规宽度, 已展开的窗口仍可按 Esc 收回";

    // ----------------- 点楼中楼直接开卡片 -----------------

    /// <summary>
    /// 点楼中楼预览框时直接打开图文卡片(默认关)。关 = 保持原行为(右栏展开详情)。
    /// </summary>
    public bool ThreadClickOpensCard
    {
        get => Svc.Settings.ThreadClickOpensCard;
        set
        {
            if (value == Svc.Settings.ThreadClickOpensCard) return;
            Svc.Settings.SetThreadClickOpensCard(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ThreadClickOpensCardHint));
        }
    }

    public string ThreadClickOpensCardHint => Svc.Settings.ThreadClickOpensCard
        ? "点楼中楼会直接弹出图文卡片(覆盖播放器, 整层楼自动展开)"
        : "点楼中楼在右侧信息栏展开评论详情; 开启后改为直接弹出图文卡片";

    // ----------------- 自动连播 -----------------

    /// <summary>
    /// 播完自动播下一条(默认开)。多P 视频先接下一个 P, 然后是合集/番剧的下一集,
    /// 都没有才接相关视频列表; 换片前有 5 秒倒计时, 可随时取消。
    /// </summary>
    public bool AutoPlayNext
    {
        get => Svc.Settings.AutoPlayNext;
        set
        {
            if (value == Svc.Settings.AutoPlayNext) return;
            Svc.Settings.SetAutoPlayNext(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoPlayNextHint));
        }
    }

    /// <summary>
    /// 副标题: 说清"下一条"从哪来 + 有倒计时可取消。
    /// 必须写明"倒计时可取消": 否则会担心"开了就停不下来"。
    /// 也要说明它独立于「显示相关视频」: 关了显示时连播仍然用那份推荐当队列。
    /// </summary>
    public string AutoPlayNextHint => Svc.Settings.AutoPlayNext
        ? "播完后 5 秒自动播下一条: 多P 视频先接下一个 P, 再接合集/番剧的下一集, 都没有才播相关视频; 倒计时中可随时取消"
        : "已关闭; 播完后停在「已播完」, 需要自己点下一条";

    // ----------------- 字幕 -----------------

    /// <summary>有字幕的视频自动显示(默认关; 在播放器点一次 CC 也会记住)</summary>
    public bool SubtitleEnabled
    {
        get => Svc.Settings.SubtitleEnabled;
        set
        {
            if (value == Svc.Settings.SubtitleEnabled) return;
            Svc.Settings.UpdateSubtitleSettings(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SubtitleEnabledHint));
        }
    }

    /// <summary>副标题: 说清"AI 字幕需要登录"这个最常见的困惑</summary>
    public string SubtitleEnabledHint => Svc.Settings.SubtitleEnabled
        ? "有字幕的视频自动显示(优先上次选择的语言); AI 字幕需要登录后才能获取"
        : "已关闭; 在播放器点「CC」或按 C 键可临时开启, 开过的语言会被记住";

    /// <summary>字幕字号缩放(80~160)。即时生效, 播放中的字幕立刻跟着变。</summary>
    public int SubtitleFontPercent
    {
        get => Svc.Settings.SubtitleFontPercent;
        set
        {
            if (value == Svc.Settings.SubtitleFontPercent) return;
            Svc.Settings.SetSubtitleFontPercent(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SubtitleFontText));
        }
    }

    public string SubtitleFontText
    {
        get
        {
            var p = SubtitleFontPercent;
            if (p == 100) return "默认大小";
            return p > 100 ? $"放大到 {p}%" : $"缩小到 {p}%";
        }
    }

    public int SubtitleFontMin => Services.SettingsStore.SubtitleFontMinPercent;
    public int SubtitleFontMax => Services.SettingsStore.SubtitleFontMaxPercent;

    // ----------------- 起播缓冲(网络缓存) -----------------

    /// <summary>
    /// 缓冲策略下拉框的显示项: 自动(按带宽挑值) / 手动(固定值)。
    /// 顺序即 CdnSelectMode…不对, 是 BufferPolicy 的语义顺序, 取值 = index 0 自动 / 1 手动。
    /// </summary>
    public string[] BufferPolicyOptions { get; } = { "自动(推荐)", "手动" };

    /// <summary>当前缓冲策略(字符串投影, 理由同 CdnModeSelected —— 设置对象没有变化通知)</summary>
    public string BufferPolicySelected
    {
        get => BufferPolicyOptions[Svc.Settings.AutoBufferPolicy ? 0 : 1];
        set
        {
            var idx = Array.IndexOf(BufferPolicyOptions, value);
            if (idx < 0) return;
            var auto = idx == 0;
            if (auto == Svc.Settings.AutoBufferPolicy) return;
            Svc.Settings.SetAutoBufferPolicy(auto);
            OnPropertyChanged();
            OnPropertyChanged(nameof(BufferPolicyHint));
            OnPropertyChanged(nameof(CanPickNetworkCaching));
        }
    }

    /// <summary>
    /// 副标题: 写清自动档挑值的依据与手动档的语义 ——
    /// 自动档的值随每条视频变化, 固定写一个数字反而会变成错报。
    /// </summary>
    public string BufferPolicyHint =>
        Svc.Settings.AutoBufferPolicy
            ? "按最近一次 CDN 测速的带宽与码率自动挑预读深度(快线更省内存, 慢线更抗卡顿), 下一条视频生效"
            : $"恒用下面设置的固定缓冲值 · 当前 {Svc.Settings.NetworkCachingMs}ms, 下一条视频生效";

    /// <summary>手动缓冲值下拉框只在手动档可用(自动档置灰但保留可见, 同 CanPickCdn 的做法)</summary>
    public bool CanPickNetworkCaching => !Svc.Settings.AutoBufferPolicy;

    /// <summary>
    /// 网络缓冲的可选档位(文字 + 毫秒)。顺序即下拉框顺序: 从"最小/最省"到"最抗抖动"。
    /// 值为 300/500/1000/3000, 与 SettingsStore.NetworkCachingMin/Max 的夹取范围一致。
    /// </summary>
    private static readonly (string Label, int Ms)[] NetworkCachingChoices =
    {
        ("300ms · 最小", 300),
        ("500ms · 偏小", 500),
        ("1000ms · 默认", 1000),
        ("3000ms · 弱网", 3000),
    };

    /// <summary>网络缓冲下拉框的显示项</summary>
    public string[] NetworkCachingOptions { get; } =
        NetworkCachingChoices.Select(c => c.Label).ToArray();

    /// <summary>
    /// 当前网络缓冲(字符串投影, 理由同 CdnModeSelected)。落盘走 SetNetworkCaching,
    /// 它在读取时已经夹到合法范围, 所以这里不会出现"选了个不存在的档"。
    /// </summary>
    public string NetworkCachingSelected
    {
        get
        {
            foreach (var c in NetworkCachingChoices)
                if (c.Ms == Svc.Settings.NetworkCachingMs) return c.Label;
            return NetworkCachingChoices[2].Label;   // 越界值(手改配置)显示默认档
        }
        set
        {
            var hit = NetworkCachingChoices.FirstOrDefault(c => c.Label == value);
            if (hit.Label == null) return;
            if (hit.Ms == Svc.Settings.NetworkCachingMs) return;
            Svc.Settings.SetNetworkCaching(hit.Ms);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NetworkCachingHint));
        }
    }

    /// <summary>
    /// 副标题: 说清它是"抗抖动余量"而不是"起播开关" —— 实测起播阶段 300/3000 几乎测不出差别
    /// (见 SettingsStore.NetworkCachingMs 的说明), 不写清楚会让人以为调小就能秒开。
    /// 自动档时这个值只是"手动时的预选项", 提示里要交代清楚。
    /// </summary>
    public string NetworkCachingHint =>
        $"固定预读缓冲(手动档生效): 越大越抗网络抖动, 越小越省内存 · 当前 {Svc.Settings.NetworkCachingMs}ms, 下一条视频生效";

    // ----------------- CDN(线路)设置 -----------------
    // 逻辑见 Services/CdnService.cs; 实测依据见该文件顶部注释

    /// <summary>
    /// 线路策略下拉框的显示项。
    /// "自动测速"已删除(见 CdnService 顶注), 只剩这两项。
    /// 取值与 <see cref="CdnSelectMode"/> 的数值不再对应, 所以下面用显式映射,
    /// 不要再用 `(CdnSelectMode)idx` —— 下标映射漏改一处就会静默错位。
    /// </summary>
    private static readonly (string Label, CdnSelectMode Mode)[] CdnModeChoices =
    {
        ("跟随服务端", CdnSelectMode.ServerDefault),
        ("手动指定", CdnSelectMode.Manual),
    };

    /// <summary>线路策略下拉框的显示项</summary>
    public string[] CdnModeOptions { get; } = CdnModeChoices.Select(c => c.Label).ToArray();

    /// <summary>当前策略(用字符串投影, 理由同 ThemeSelected —— 服务对象没有变化通知)</summary>
    public string CdnModeSelected
    {
        get
        {
            foreach (var c in CdnModeChoices)
                if (c.Mode == Svc.Settings.CdnMode) return c.Label;
            return CdnModeChoices[0].Label;   // Auto(旧配置残留)显示成默认项
        }
        set
        {
            var hit = CdnModeChoices.FirstOrDefault(c => c.Label == value);
            if (hit.Label == null) return;
            if (hit.Mode == Svc.Settings.CdnMode) return;
            Svc.Settings.SetCdn(hit.Mode, Svc.Settings.CdnManualId, Svc.Settings.BlockPcdn);
            RaiseCdnChanged();
        }
    }

    /// <summary>可选 CDN 的名字列表(下拉框数据源)</summary>
    public string[] CdnHostOptions { get; } = CdnOption.All.Select(o => o.Name).ToArray();

    /// <summary>
    /// 手动模式下选中的 CDN 名。
    /// 老配置里 Id 已失效时 CdnManualId 是空串 → 下拉框落到第一项(不显示空白)。
    /// </summary>
    public string CdnHostSelected
    {
        get
        {
            var cur = CdnOption.ById(Svc.Settings.CdnManualId);
            return cur?.Name ?? CdnOption.All[0].Name;
        }
        set
        {
            var opt = CdnOption.All.FirstOrDefault(o => o.Name == value);
            if (opt == null || opt.Id == Svc.Settings.CdnManualId) return;
            Svc.Settings.SetCdn(Svc.Settings.CdnMode, opt.Id, Svc.Settings.BlockPcdn);
            RaiseCdnChanged();
        }
    }

    /// <summary>
    /// 手动选择的下拉框是否可用 —— 只有"手动指定"模式下才让它可点。
    /// 置灰而不是隐藏: 用户要能看见"有这么个选项、只是当前模式用不到"。
    /// </summary>
    public bool CanPickCdn => Svc.Settings.CdnMode == CdnSelectMode.Manual;

    /// <summary>屏蔽 PCDN(点对点分发)</summary>
    public bool BlockPcdn
    {
        get => Svc.Settings.BlockPcdn;
        set
        {
            if (value == Svc.Settings.BlockPcdn) return;
            Svc.Settings.SetCdn(Svc.Settings.CdnMode, Svc.Settings.CdnManualId, value);
            RaiseCdnChanged();
        }
    }

    /// <summary>CDN 相关属性整组刷新(切换模式会影响联动项, 一次全推开免漏)</summary>
    private void RaiseCdnChanged()
    {
        OnPropertyChanged(nameof(CdnModeSelected));
        OnPropertyChanged(nameof(CdnHostSelected));
        OnPropertyChanged(nameof(CanPickCdn));
        OnPropertyChanged(nameof(BlockPcdn));
    }

    // ----------------- 检查更新 -----------------

    /// <summary>启动后自动检查更新(默认开; 关掉后仍可用下面的「检查更新」按钮手动查)</summary>
    public bool AutoCheckUpdate
    {
        get => Svc.Settings.AutoCheckUpdate;
        set
        {
            if (value == Svc.Settings.AutoCheckUpdate) return;
            Svc.Settings.SetAutoCheckUpdate(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoCheckUpdateHint));
        }
    }

    public string AutoCheckUpdateHint => Svc.Settings.AutoCheckUpdate
        ? "启动后在后台检查一次, 有新版本或网络异常时弹窗提醒(网络异常每天最多提示一次)"
        : "已关闭, 仍可随时点「检查更新」手动检查";

    public string[] UpdateMirrorOptions { get; } = { "gh-proxy", "自定义" };

    /// <summary>使用更新镜像(关闭 = 直连 GitHub)</summary>
    public bool UseUpdateMirror
    {
        get => Svc.Settings.UpdateMirrorEnabled;
        set
        {
            if (value == Svc.Settings.UpdateMirrorEnabled) return;
            Svc.Settings.SetUpdateMirror(value, Svc.Settings.UpdateMirrorPreset, Svc.Settings.UpdateMirrorCustom);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomUpdateMirror));
            OnPropertyChanged(nameof(UpdateMirrorHint));
        }
    }

    /// <summary>镜像预设(gh-proxy / 自定义)</summary>
    public string UpdateMirrorPreset
    {
        get => Svc.Settings.UpdateMirrorPreset;
        set
        {
            var next = value is "gh-proxy" or "自定义" ? value : "gh-proxy";
            if (next == Svc.Settings.UpdateMirrorPreset) return;
            Svc.Settings.SetUpdateMirror(Svc.Settings.UpdateMirrorEnabled, next, Svc.Settings.UpdateMirrorCustom);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomUpdateMirror));
            OnPropertyChanged(nameof(UpdateMirrorHint));
        }
    }

    public bool IsCustomUpdateMirror => Svc.Settings.UpdateMirrorEnabled && Svc.Settings.UpdateMirrorPreset == "自定义";

    /// <summary>自定义镜像地址(前缀或含 {url} 的模板); 仅预设=自定义且开关打开时生效</summary>
    public string UpdateMirrorCustom
    {
        get => Svc.Settings.UpdateMirrorCustom;
        set
        {
            var next = (value ?? "").Trim();
            if (next == Svc.Settings.UpdateMirrorCustom) return;
            Svc.Settings.SetUpdateMirror(Svc.Settings.UpdateMirrorEnabled, Svc.Settings.UpdateMirrorPreset, next);
            OnPropertyChanged();
            OnPropertyChanged(nameof(UpdateMirrorHint));
        }
    }

    public string UpdateMirrorHint => !Svc.Settings.UpdateMirrorEnabled
        ? "未开启，直连 GitHub"
        : string.IsNullOrEmpty(Svc.Settings.UpdateMirror)
            ? "地址为空或无效，直连 GitHub"
            : $"当前走镜像：{Svc.Settings.UpdateMirror}";

    /// <summary>最近一次检查的结果(手动检查的反馈就落在这里, 让用户确认按钮点下去有反应)</summary>
    private string _updateStatusText = "";
    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    /// <summary>防抖: 手动检查进行中再点按钮直接忽略, 避免连点弹两个窗</summary>
    private bool _checkingUpdate;

    public ICommand CheckUpdateCommand { get; }

    /// <summary>
    /// 手动检查更新。与新版弹窗共用 UpdatePromptWindow —— 但手动检查时用户是主动来的,
    /// 「跳过此版本」没有意义, 那个按钮会被隐藏。
    /// </summary>
    private async System.Threading.Tasks.Task CheckUpdateAsync()
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        UpdateStatusText = "正在检查更新…";
        try
        {
            var info = await UpdateChecker.CheckAsync();
            if (info == null)
            {
                UpdateStatusText = $"已是最新版本 v{App.AppVersion}";
                Svc.Toast.Show("已是最新版本");
                return;
            }

            UpdateStatusText = $"发现新版本 v{info.Version}";
            var owner = System.Windows.Application.Current.MainWindow;
            var win = new Views.Windows.UpdatePromptWindow(info)
            {
                Owner = owner,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner
            };
            win.AllowSkip = false;
            win.ShowDialog();
        }
        catch (UpdateCheckException ex)
        {
            // 失败原因已经分好类了(VPN/超时/限流…), 直接给用户看具体的那一句,
            // 不再笼统地说"检查更新失败"。
            UpdateStatusText = ex.UserMessage;
            App.ReportError(ex);
            Svc.Toast.Show(ex.UserMessage);
        }
        catch (Exception ex)
        {
            UpdateStatusText = "检查失败, 请稍后再试";
            // catch 不静默是本项目的硬规矩: 记日志但不打断用户
            App.ReportError(ex);
            Svc.Toast.Show("检查更新失败, 请检查网络后重试");
        }
        finally
        {
            _checkingUpdate = false;
        }
    }

    // ----------------- 弹幕设置(全局) -----------------

    public bool DanmakuEnabled
    {
        get => Svc.Settings.DanmakuEnabled;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(value, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter);
            OnPropertyChanged();
        }
    }

    /// <summary>弹幕显示区域占比(25~100)</summary>
    public int DanmakuAreaPercent
    {
        get => Svc.Settings.DanmakuAreaPercent;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(Svc.Settings.DanmakuEnabled, value, Svc.Settings.DanmakuSmartFilter);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuAreaText));
        }
    }

    public string DanmakuAreaText => $"画面上方 {DanmakuAreaPercent}%";

    // ---- 外观三项: 不透明度 / 字号 / 速度 ----
    //
    // 三个属性写法与上面的 DanmakuAreaPercent 一致: 只把"自己这一项"作为可选覆盖
    // 传给存储层, 其余传 null(= 不改)。这样加新字段时不需要回头改这些调用点。

    /// <summary>弹幕不透明度(20~100)。低于 100 时弹幕会半透明, 白字压亮画面不再晃眼。</summary>
    public int DanmakuOpacityPercent
    {
        get => Svc.Settings.DanmakuOpacityPercent;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                opacityPercent: value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuOpacityText));
        }
    }

    public string DanmakuOpacityText => $"{DanmakuOpacityPercent}%";

    /// <summary>弹幕字号倍率(50~300)。改了会连带泳道高一起变, 见 PlayerWindow.DanmakuLaneRatio</summary>
    public int DanmakuFontScalePercent
    {
        get => Svc.Settings.DanmakuFontScalePercent;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                fontScalePercent: value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuFontScaleText));
        }
    }

    /// <summary>
    /// 字号的人话描述。倍率直接印成 "150%" 不好懂 —— 玩家关心的是"比默认大多少/小多少"。
    /// </summary>
    public string DanmakuFontScaleText
    {
        get
        {
            var p = DanmakuFontScalePercent;
            if (p == 100) return "默认大小";
            return p > 100 ? $"放大到 {p}%" : $"缩小到 {p}%";
        }
    }

    /// <summary>弹幕速度档位(0 最慢 ~ 4 最快)</summary>
    public int DanmakuSpeedLevel
    {
        get => Svc.Settings.DanmakuSpeedLevel;
        set
        {
            var v = Math.Clamp(value,
                BiliDesk.Helpers.DanmakuMotion.MinSpeedLevel, BiliDesk.Helpers.DanmakuMotion.MaxSpeedLevel);
            if (v == Svc.Settings.DanmakuSpeedLevel) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                speedLevel: v);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DanmakuSpeedText));
        }
    }

    public string DanmakuSpeedText => BiliDesk.Helpers.DanmakuMotion.SpeedLabel(DanmakuSpeedLevel);

    /// <summary>
    /// 弹幕是否带半透明圆角胶囊底衬。
    ///
    /// 默认关(默认配置: 胶囊底衬关 + 重墨描边); 打开是半透明圆角底衬, 关掉是纯文字观感。
    /// 走"只把自己这一项作为可选覆盖传下去"的写法, 与上面三个外观项一致。
    /// </summary>
    public bool DanmakuPillBackground
    {
        get => Svc.Settings.DanmakuPillBackground;
        set
        {
            if (value == Svc.Settings.DanmakuPillBackground) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
                pillBackground: value);
            OnPropertyChanged();
        }
    }

    // ---- 弹幕文字效果: 重墨 / 描边 / 45°投影 / 关 ----
    //
    // 写法与下面的"速度五档"一致: RadioButton 的 IsChecked 是 bool, 枚举是四档,
    // 中间没有现成转换器, 所以每个档位给一个"读枚举、判等号、转发 setter"的投影属性。
    // 四条都走 SetDanmakuTextEffect, 落库与广播只有一处。

    /// <summary>是否选中「重墨」(默认档)</summary>
    public bool DanmakuTextEffectIsHeavyInk
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.HeavyInk;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.HeavyInk); }
    }

    /// <summary>是否选中「描边」</summary>
    public bool DanmakuTextEffectIsOutline
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.Outline;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.Outline); }
    }

    /// <summary>是否选中「45°投影」</summary>
    public bool DanmakuTextEffectIsShadow45
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.Shadow45;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.Shadow45); }
    }

    /// <summary>是否选中「关」(纯文字)</summary>
    public bool DanmakuTextEffectIsOff
    {
        get => Svc.Settings.DanmakuTextEffect == Helpers.DanmakuTextEffect.Off;
        set { if (value) SetDanmakuTextEffect(Helpers.DanmakuTextEffect.Off); }
    }

    /// <summary>切档: 走 UpdateDanmakuSettings 的可选参数, 然后把四个选中态一起刷新。</summary>
    private void SetDanmakuTextEffect(Helpers.DanmakuTextEffect effect)
    {
        if (effect == Svc.Settings.DanmakuTextEffect) return;
        Svc.Settings.UpdateDanmakuSettings(
            Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, Svc.Settings.DanmakuSmartFilter,
            textEffect: effect);
        OnPropertyChanged(nameof(DanmakuTextEffectIsHeavyInk));
        OnPropertyChanged(nameof(DanmakuTextEffectIsOutline));
        OnPropertyChanged(nameof(DanmakuTextEffectIsShadow45));
        OnPropertyChanged(nameof(DanmakuTextEffectIsOff));
    }

    /// <summary>速度可选值的文案列表(给播放器里的说明文案复用)</summary>
    public string[] DanmakuSpeedOptions => BiliDesk.Helpers.DanmakuMotion.SpeedLevelLabels;

    // ---- 五个档位各自的"选中态" ----
    //
    // 为什么是 5 个 bool 属性而不是把 int 档位绑进 RadioButtonGroup:
    // RadioButton 的 IsChecked 是 bool, 档位是 int, 中间隔着一个不存在的转换器。
    // 那种写法(Slider→int 直绑)在这里会静默失灵, 而且失效时不报任何错。
    //   5 个属性各自"读档位、判等号、转发 setter", 选中逻辑一眼可读, 也好加档。
    //   命名末尾用数字而不是名字: 档位号与 DanmakuSpeedLevel 的值必须一一对应。

    /// <summary>是否选中「慢」档(档位 0)。set 为 true 时把档位设成 0。</summary>
    public bool DanmakuSpeedIs0 { get => IsSpeed(0); set { if (value) SetSpeed(0); } }

    /// <summary>是否选中「较慢」档(档位 1)</summary>
    public bool DanmakuSpeedIs1 { get => IsSpeed(1); set { if (value) SetSpeed(1); } }

    /// <summary>是否选中「适中」档(档位 2)</summary>
    public bool DanmakuSpeedIs2 { get => IsSpeed(2); set { if (value) SetSpeed(2); } }

    /// <summary>是否选中「较快」档(档位 3)</summary>
    public bool DanmakuSpeedIs3 { get => IsSpeed(3); set { if (value) SetSpeed(3); } }

    /// <summary>是否选中「极快」档(档位 4)</summary>
    public bool DanmakuSpeedIs4 { get => IsSpeed(4); set { if (value) SetSpeed(4); } }

    private bool IsSpeed(int level) => DanmakuSpeedLevel == level;

    /// <summary>切档: 走 DanmakuSpeedLevel 的 setter, 然后把五个选中态一起刷新</summary>
    private void SetSpeed(int level)
    {
        DanmakuSpeedLevel = level;
        OnPropertyChanged(nameof(DanmakuSpeedIs0));
        OnPropertyChanged(nameof(DanmakuSpeedIs1));
        OnPropertyChanged(nameof(DanmakuSpeedIs2));
        OnPropertyChanged(nameof(DanmakuSpeedIs3));
        OnPropertyChanged(nameof(DanmakuSpeedIs4));
    }


    public bool DanmakuSmartFilter
    {
        get => Svc.Settings.DanmakuSmartFilter;
        set
        {
            Svc.Settings.UpdateDanmakuSettings(Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent, value);
            OnPropertyChanged();
        }
    }

    // ---- 弹幕类型过滤(滚动/固定/彩色/高级) ----
    // 四个属性写法完全一致, 只是把"自己这一项"作为可选覆盖传给存储层 ——
    // UpdateDanmakuSettings 的其余参数传 null 表示"不改那一项",
    // 所以这里不需要把别的开关再抄一遍(抄了反而会在加字段时漏掉)。

    /// <summary>滚动弹幕(mode 1/2/3/6)</summary>
    public bool DanmakuFilterScroll
    {
        get => Svc.Settings.DanmakuFilterScroll;
        set
        {
            if (value == Svc.Settings.DanmakuFilterScroll) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterScroll: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>固定弹幕(顶部/底部)</summary>
    public bool DanmakuFilterFixed
    {
        get => Svc.Settings.DanmakuFilterFixed;
        set
        {
            if (value == Svc.Settings.DanmakuFilterFixed) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterFixed: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>彩色弹幕(按颜色过滤, 与 DanmakuColorful 的"是否上色"不同)</summary>
    public bool DanmakuFilterColorful
    {
        get => Svc.Settings.DanmakuFilterColorful;
        set
        {
            if (value == Svc.Settings.DanmakuFilterColorful) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterColorful: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>高级弹幕(mode 7/8/9)</summary>
    public bool DanmakuFilterAdvanced
    {
        get => Svc.Settings.DanmakuFilterAdvanced;
        set
        {
            if (value == Svc.Settings.DanmakuFilterAdvanced) return;
            Svc.Settings.UpdateDanmakuSettings(
                Svc.Settings.DanmakuEnabled, Svc.Settings.DanmakuAreaPercent,
                Svc.Settings.DanmakuSmartFilter, filterAdvanced: value);
            OnPropertyChanged(nameof(DanmakuTypeFilterHint));
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 类型过滤的说明文案(四个开关上方的提示)。
    /// 全部打开时说"不过滤", 这样用户一眼知道当前是默认态。
    /// </summary>
    public string DanmakuTypeFilterHint =>
        Svc.Settings.DanmakuFilterScroll && Svc.Settings.DanmakuFilterFixed
        && Svc.Settings.DanmakuFilterColorful && Svc.Settings.DanmakuFilterAdvanced
            ? "当前显示全部类型; 关掉某一类即可把它从画面里去掉"
            : "只显示已选中的类型";

    public ICommand ThemeSystemCommand { get; }

    /// <summary>
    /// 「添加账号」: 打开登录窗口的"添加"模式。
    /// 真正的账号切换列表在「我的」页(那里有头像与昵称), 这里只给一个"加一个账号"的入口 ——
    /// 设置页这一格本来就窄, 塞一整个列表会把卡片撑爆。
    /// </summary>
    public ICommand SwitchAccountCommand { get; }

    public ICommand ThemeLightCommand { get; }
    public ICommand ThemeDarkCommand { get; }
    public ICommand LoginCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand ClearCacheCommand { get; }
    public ICommand ClearVideoCacheCommand { get; }
    /// <summary>改缓存位置(弹系统选目录对话框)</summary>
    public ICommand ChangeCacheLocationCommand { get; }
    /// <summary>缓存位置恢复默认</summary>
    public ICommand ResetCacheLocationCommand { get; }
    /// <summary>在资源管理器里打开缓存目录</summary>
    public ICommand OpenCacheLocationCommand { get; }

    /// <summary>
    /// 保留"恢复默认"命令的强类型引用。
    /// 它的可用性取决于当前是不是自定义位置(见 RefreshCacheLocation) ——
    /// WPF 的 ICommand 不会自己重新询问 CanExecute, 必须在状态变化时显式喊一声
    /// (只声明 canExecute 而不 RaiseCanExecuteChanged 的典型症状: 按钮该亮/该灰时不动)。
    /// </summary>
    private RelayCommand? _resetCacheLocationCommand;

    /// <summary>关于页显示的真实地址(绑在副标题上, 让用户点之前就知道会去哪)。
    /// 必须是实例属性: WPF 绑定按实例属性描述符查找, static 属性绑不上。</summary>
    public string GitHubRepoUrl => UpdateChecker.RepoPageUrl;
    public string FeedbackUrl => UpdateChecker.IssuesPageUrl;

    /// <summary>打开 GitHub 仓库(「关于」栏为开源仓库地址 + 反馈入口, 统一走内置浏览器,
    /// 与正文链接同一入口, 共用 WebView2 Profile, 不用切到系统浏览器)。</summary>
    public ICommand OpenRepoCommand { get; }
    /// <summary>打开 GitHub Issues(反馈入口)。</summary>
    public ICommand OpenFeedbackCommand { get; }

    // ----------------- 问题诊断 -----------------

    /// <summary>是否开启崩溃转储(见 <see cref="CrashDumpService"/>)。</summary>
    public bool CrashDumpEnabled
    {
        get => Svc.Settings.CrashDumpEnabled;
        set
        {
            if (value == Svc.Settings.CrashDumpEnabled) return;
            var ok = Svc.Settings.SetCrashDumpEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CrashDumpHint));
            // 能力没落地必须告诉用户 —— 否则界面显示"已开启"、崩了却没有转储。
            if (!ok)
                Svc.Toast.Show(value
                    ? "崩溃转储没能开启(转储目录不可写), 详情已记入日志"
                    : "崩溃转储没能关闭, 详情已记入日志");
            else if (value && !CrashDumpService.IsRuntimeDumpActive)
                // createdump 的环境变量只能在进程启动前给, 当前进程开了也要下次启动才生效。
                Svc.Toast.Show("崩溃转储已开启, 重启 BiliDesk 后生效");
        }
    }

    /// <summary>崩溃转储那一行的说明。写清楚"什么时候开、开了会发生什么"。</summary>
    public string CrashDumpHint
    {
        get
        {
            if (!CrashDumpEnabled)
                return "默认关闭。遇到「卡死或闪退」且能稳定复现时打开它, 复现一次后再导出报告 —— " +
                       "崩溃现场会被存成转储文件, 是定位原生崩溃的唯一手段";
            var dir = CrashDumpService.CurrentDumpDirectory() ?? CrashDumpService.DefaultDumpDirectory;
            var count = CrashDumpService.ListDumpFiles(dir).Length;
            var active = CrashDumpService.IsRuntimeDumpActive ? "本进程已生效" : "重启后生效";
            return $"已开启（{active}）。转储文件保存在 {dir}(当前 {count} 个); 崩溃后导出报告时会一并打包";
        }
    }

    /// <summary>导出诊断报告(zip)。</summary>
    public ICommand ExportDiagnosticReportCommand { get; }

    /// <summary>在资源管理器里打开报告所在目录。</summary>
    public ICommand OpenReportFolderCommand { get; }

    /// <summary>
    /// 最近一次导出的报告路径(空 = 还没导过)。
    /// 只给「打开目录」用: 没导过时它落到下载目录, 导过之后落到报告所在的目录 ——
    /// 点完"导出"紧接着去"打开目录", 期望看到的就是刚生成的那个文件。
    /// </summary>
    private string _lastReportPath = "";

    /// <summary>导出诊断报告的说明文字。</summary>
    public string ExportReportHint =>
        "把运行日志、播放诊断、崩溃记录和系统信息打包成一个 zip, 存到「下载」文件夹。" +
        "反馈问题时把这个文件一起发出来, 定位会快很多(不含登录凭据与个人信息)";

    /// <summary>
    /// 本次运行的"界面卡住"统计。
    ///
    /// 为什么把它显示出来: 界面卡住时最难的是分清"真卡了"还是"以为卡了"。
    /// 看门狗是客观测出来的(从另一个线程问 UI 线程), 显示出来就能自己确认 ——
    /// 顺便也让人知道"这功能一直在跑, 卡了会被记下来"。
    /// </summary>
    public string FreezeStatsText
    {
        get
        {
            var watchdog = Svc.FreezeWatchdog;
            if (watchdog == null) return "界面卡住检测: 未启动";
            var count = watchdog.FreezeCount;
            return count == 0
                ? "界面卡住检测: 本次运行未检测到卡住"
                : $"界面卡住检测: 本次运行检测到 {count} 次卡住(最近一次: {watchdog.LastFreezeSummary})";
        }
    }

    /// <summary>
    /// 导出诊断报告。
    ///
    /// 打包要读几个日志文件 + 事件日志, 都是磁盘 IO ⇒ 放后台线程,
    /// 免得点了按钮界面卡住(日志动辄几百 KB, 事件日志还要解码)。
    /// 导出完在资源管理器里选中那个文件 —— 下一步就是把它发出去,
    /// 直接把文件摆出来比只弹一句"导出成功"有用得多。
    /// </summary>
    private async Task ExportDiagnosticReportAsync()
    {
        try
        {
            var path = await System.Threading.Tasks.Task.Run(() =>
                DiagnosticReportService.Export());
            _lastReportPath = path;
            Svc.Toast.Show("诊断报告已导出: " + path);
            RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            Svc.Toast.Show("导出诊断报告失败: " + ex.Message);
        }
    }

    /// <summary>在资源管理器里选中文件(失败就退化成打开所在目录)。</summary>
    private static void RevealInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
            {
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Path.GetDirectoryName(path) ?? AppPaths.DownloadDir)
                {
                    UseShellExecute = true
                });
            }
            catch { /* 打开不了就算了, 路径已经显示给用户了 */ }
        }
    }

    /// <summary>打开上次导出的报告所在目录。</summary>
    private void OpenReportFolder()
    {
        try
        {
            var dir = string.IsNullOrEmpty(_lastReportPath)
                ? AppPaths.DownloadDir
                : Path.GetDirectoryName(_lastReportPath) ?? AppPaths.DownloadDir;
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Svc.Toast.Show("打开目录失败: " + ex.Message);
        }
    }

    public SettingsViewModel()
    {
        ThemeSystemCommand = new RelayCommand(() => ThemeMode = AppTheme.System);
        ThemeLightCommand = new RelayCommand(() => ThemeMode = AppTheme.Light);
        ThemeDarkCommand = new RelayCommand(() => ThemeMode = AppTheme.Dark);

        // 恢复默认 = 落回空串(存"没自定义过", 而不是存 "#FB7299" —— 这样默认色以后调了会跟着变)
        ResetAccentCommand = new RelayCommand(() => AccentColor = "");
        AccentPresetCommand = new RelayCommand(ApplyAccentPreset);

        // 设置项搜索: 结果卡片里每一行带自己的 entry 当 CommandParameter
        ActivateSearchHitCommand = new RelayCommand(
            p => ActivateSearchHit(p as SettingsSearchEntry));

        // 界面字体: 导入文件 / 恢复默认。下拉选择走 FontSelected(TwoWay)。
        ImportFontCommand = new RelayCommand(ImportFont);
        _resetFontCommand = new RelayCommand(ResetFont,
            // 已经是默认字体时按钮置灰(与"缓存位置恢复默认"同款)
            canExecute: () => !IsDefaultFont);
        ResetFontCommand = _resetFontCommand;

        CheckUpdateCommand = new AsyncRelayCommand(CheckUpdateAsync);

        LoginCommand = new RelayCommand(() =>
        {
            var owner = System.Windows.Application.Current.MainWindow;
            var win = new Views.LoginWindow
            {
                Owner = owner,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner
            };
            win.ShowDialog();
        });

        LogoutCommand = new AsyncRelayCommand(LogoutAsync);
        // 添加账号: 设置页账户卡片上的入口; 完整的切换列表在主窗口的账号面板里。
        SwitchAccountCommand = new RelayCommand(() => App.MainVm.OpenLoginWindow(addAccount: true));

        // GitHub 仓库 / 问题反馈(设置页「关于」Tab)
        OpenRepoCommand = new RelayCommand(() => OpenAboutLink(UpdateChecker.RepoPageUrl));
        OpenFeedbackCommand = new RelayCommand(() => OpenAboutLink(UpdateChecker.IssuesPageUrl));

        // 问题诊断: 一键导出诊断报告 + 打开报告所在目录
        ExportDiagnosticReportCommand = new AsyncRelayCommand(ExportDiagnosticReportAsync);
        OpenReportFolderCommand = new RelayCommand(OpenReportFolder);

        // 立即收进托盘(按钮点一下就能验证"关闭到托盘"是什么效果, 不用真的去点关闭键)
        MinimizeToTrayCommand = new RelayCommand(() => TrayService.Instance.MinimizeToTray());

        // 设置向导入口: 用户主动打开, 模态没问题(与首次启动的非模态弹出不同)。
        // 向导只有一套文案，从设置页重开 = 把同一份引导再看一遍；
        // 版本号没变，所以关掉之后也不会因为这次重开又"待看"。
        ShowOnboardingCommand = new RelayCommand(() =>
        {
            var win = new BiliDesk.Views.Windows.OnboardingWindow();
            if (System.Windows.Application.Current?.MainWindow is { } owner)
            {
                win.Owner = owner;
                win.WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner;
            }
            win.ShowDialog();
        });

        // 快捷键: 全部恢复默认(没有覆盖项时按钮置灰)
        _resetAllShortcutsCommand = new RelayCommand(
            ResetAllShortcuts,
            canExecute: () => Svc.Settings.Shortcuts.Count > 0);
        ResetAllShortcutsCommand = _resetAllShortcutsCommand;

        // 原来这里还有"清空本机观看历史" —— 本机历史已整体移除(历史统一走云端), 一并删掉。

        ClearCacheCommand = new AsyncRelayCommand(async () =>
        {
            var freed = await System.Threading.Tasks.Task.Run(() => CoverLoader.ClearDiskCache());
            UpdateCacheSizeText();
            Svc.Toast.Show($"图片缓存已清理, 释放 {FormatBytes(freed)}");
        });

        // 清短视频缓存。删文件要遍历目录, 同样放后台线程 ——
        // 虽然一般只有几十个文件, 但万一用户缓存了几百个, 同步删会在 UI 线程上卡出白屏。
        //
        // 清完把"正在播的那个视频"也一并忘掉是不必要的: 播放器手里握的是文件句柄,
        // 正在播的文件删不掉(Windows 会拦), 所以不会把播放中的视频从脚底下抽走。
        ClearVideoCacheCommand = new AsyncRelayCommand(async () =>
        {
            var freed = await System.Threading.Tasks.Task.Run(() => ShortVideoCache.ClearAll());
            UpdateVideoCacheSizeText();
            Svc.Toast.Show(freed > 0
                ? $"短视频缓存已清理, 释放 {FormatBytes(freed)}"
                : "没有可清理的短视频缓存");
        });

        // 下载位置: 改 / 恢复默认 / 打开目录。三个都只做很小的事 ——
        // 真正的写入在 SettingsStore.SetDownloadDir 里(它会过 AppPaths 的校验)。
        // 不搬文件: 已下载的视频是成品, 不该被程序自动挪走。
        ChangeCacheLocationCommand = new RelayCommand(PickCacheLocation);
        _resetCacheLocationCommand = new RelayCommand(ResetCacheLocation,
            // 已经是默认位置时按钮置灰: 点了没有任何效果, 留着反而让人怀疑"点了没反应"
            canExecute: () => IsCustomCacheLocation);
        ResetCacheLocationCommand = _resetCacheLocationCommand;
        OpenCacheLocationCommand = new RelayCommand(OpenCacheLocation);

        SessionManager.Instance.Changed += () => _ = RefreshUserAsync();

        // 缓存位置变化也可能来自别处(别的入口/多窗口), 统一在这里跟一次 ——
        // 只靠"点了按钮自己刷", 换个入口就会看到界面上的路径是旧的。
        Svc.Settings.DownloadDirChanged += RefreshCacheLocation;
        _ = RefreshUserAsync();
        UpdateCacheSizeText();
        UpdateVideoCacheSizeText();
        BuildSponsorCategoryOptions();
    }

    /// <summary>进入设置页时刷新</summary>
    public void OnNavigated()
    {
        // 下载位置可能被外部改过(设置页长期缓存着, 不会重建 ViewModel), 进来先同步一次路径。
        RefreshCacheLocation();
        // 软件缩放的草稿同理: 进来先与已生效值对齐, 免得滑杆停在旧草稿上(见 UiScaleDraft)。
        SyncUiScaleDraft();
        // 两块内部缓存的占用也重新量一次: 播放过程中会新增封面/短视频合流缓存,
        // 而这个 ViewModel 是长期存活的, 只在构造时量一次的话隔天再看就是旧数字。
        UpdateCacheSizeText();
        UpdateVideoCacheSizeText();
        _ = RefreshUserAsync();
        // 快捷键 Tab: 若已经建过列表, 进来时同步一次(覆盖项可能被手改配置或未来别的入口改过)
        if (_shortcutGroupsBuilt) RefreshShortcutRows();
        // 冻结统计与崩溃转储状态都会随运行变化, 进来时同步一次
        OnPropertyChanged(nameof(FreezeStatsText));
        OnPropertyChanged(nameof(CrashDumpHint));
    }

    private void UpdateVideoCacheSizeText()
    {
        VideoCacheSizeText = "计算中…";
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            var (count, bytes) = ShortVideoCache.GetStats();
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                VideoCacheSizeText = count == 0
                    ? "尚无缓存(只对 1 分钟 / 8MB 以内的视频做本地合流)"
                    : $"{count} 个视频 · 共 {FormatBytes(bytes)}");
        });
    }

    /// <summary>
    /// 按 Models 里的类别表建勾选项, 并把设置里存的勾选状态还原上去。
    /// 认不出来的 id(用户手改过 settings.json / 以后服务端加了新类别)直接忽略 ——
    /// 界面按自己认识的这几类显示, 不认识的类别的开关状态保持原样(不会被这次改写抹掉)。
    /// </summary>
    private void BuildSponsorCategoryOptions()
    {
        var enabled = SponsorBlockService.SplitCsv(Svc.Settings.SponsorBlockCategories);
        SponsorCategoryOptions.Clear();
        foreach (var (id, label) in SponsorCategories.All)
            SponsorCategoryOptions.Add(new SponsorCategoryOption(id, label, enabled.Contains(id), OnCategoryOptionChanged));
    }

    private void UpdateCacheSizeText()
    {
        // 缓存目录可能有数千个文件, 枚举大小必须在后台线程做,
        // 否则 UI 线程同步遍历会冻结界面("清缓存卡死"的根因)
        CacheSizeText = "计算中…";
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            var bytes = CoverLoader.GetDiskCacheSize();
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                CacheSizeText = FormatBytes(bytes));
        });
    }

    private static string FormatBytes(long bytes) => ByteSize.Format(bytes);

    public async System.Threading.Tasks.Task RefreshUserAsync()
    {
        IsLoggedIn = Svc.Session.HasLogin;
        if (!IsLoggedIn)
        {
            UserName = "";
            UserFace = "";
            UserLevel = 0;
            UserCoins = 0;
            return;
        }

        var (_, _, user) = await Svc.Api.GetUserStateAsync();
        if (user is { IsLogin: true })
        {
            UserName = user.Name;
            UserFace = user.Face;
            UserLevel = user.Level;
            UserCoins = user.Coins;
            // 同步进多账号索引: 首页问候语与「切换账号」面板都从这里取昵称/头像
            Svc.Session.UpdateAccountProfile(user.Mid, user.Name, user.Face);
        }
        else
        {
            UserName = "(登录状态可能已过期)";
        }
    }

    /// <summary>退出登录: 清除会话 + 清除 WebView2 中的 Cookie</summary>
    private async System.Threading.Tasks.Task LogoutAsync()
    {
        if (!ConfirmDialog.Show(
                "退出登录后需要重新扫码才能登录, 确定退出吗?",
                "退出登录", "退出登录"))
            return;

        Svc.Session.Clear();
        try
        {
            // 临时建一个隐藏 WebView2 去清 Profile 里的 Cookie, 用完 Dispose。
            await Svc.WebView2.WithHiddenAsync(wv => Svc.WebView2.ClearProfileCookiesAsync(wv));
        }
        catch
        {
            // 清理失败不影响本地退出
        }
        await RefreshUserAsync();
    }
}

/// <summary>
/// 设置页里"跳过赞助片段"的一个类别勾选项。
///
/// 单独做一个 ViewModel 项(而不是直接在 XAML 里绑字符串集合的 CheckBox):
/// 勾选状态要能回写、还要触发"重新拼 category 串 + 落盘 + 刷新说明文字",
/// 这三件事需要一个带变更通知的对象来承载。
/// </summary>
public sealed class SponsorCategoryOption : ObservableObject
{
    private readonly Action _onChanged;
    private bool _isChecked;

    public SponsorCategoryOption(string id, string label, bool isChecked, Action onChanged)
    {
        Id = id;
        Label = label;
        _isChecked = isChecked;
        _onChanged = onChanged;
    }

    /// <summary>服务端的 category 原值(存进设置用的就是它)</summary>
    public string Id { get; }

    /// <summary>界面显示的中文名</summary>
    public string Label { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            // 构造时赋初值不走通知, 也不该触发落盘
            if (!SetProperty(ref _isChecked, value)) return;
            _onChanged();
        }
    }
}

/// <summary>
/// 字号 / 行距分段按钮的一项。
///
/// 只承载"百分比 + 文案"两个值, 选中态由 XAML 用 <c>IsChecked</c> 绑定比较得出
/// (见 SettingsTabs.xaml 里那两个 ItemsControl 的 ItemTemplate)。
/// 不做成 ObservableObject: 它是不可变的常量集合, 选中态是每次读设置算出来的,
/// 自己存一份会与 SettingsStore 漂移。
/// </summary>
public sealed class TextScalePresetOption
{
    public TextScalePresetOption(int percent, string label)
    {
        Percent = percent;
        Label = label;
    }

    /// <summary>百分比(直接存进设置)</summary>
    public int Percent { get; }

    /// <summary>界面显示的中文档位名(紧凑/标准/大…)</summary>
    public string Label { get; }

    /// <summary>按钮上的完整文字: "大 110%" —— 只写档位名看不出实际大小, 两者都给。</summary>
    public string Display => Label + " " + Percent + "%";
}

/// <summary>
/// 界面字体下拉的一项: 显示名 + 存储值 + 预览字体。
/// Preview 让每一项用自己的字体渲染(所见即所得); 「默认」项用默认字体栈。
/// 相等性只看 Stored: 下拉重建后新旧实例仍能匹配成同一项 ——
/// 否则 ComboBox.SelectedItem 在重建后找不到相等项, 选中显示会落空。
/// </summary>
public sealed class FontOption : IEquatable<FontOption>
{
    public FontOption(string label, string stored, FontFamily preview)
    {
        Label = label;
        Stored = stored;
        Preview = preview;
    }

    /// <summary>界面显示名(系统字体优先中文名; 导入项带"（已导入）"后缀)</summary>
    public string Label { get; }

    /// <summary>存储值(空串 = 默认; 字体名 = 系统字体; "file:目录名" = 导入), 见 Helpers.UiFont</summary>
    public string Stored { get; }

    /// <summary>预览用字体(下拉项与选中框都用它渲染)</summary>
    public FontFamily Preview { get; }

    public bool Equals(FontOption? other)
        => other != null && string.Equals(Stored, other.Stored, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as FontOption);

    public override int GetHashCode() => Stored.GetHashCode();

    /// <summary>
    /// 必须重写: SettingsComboStyle 关闭态的选中框是 `Text="{Binding SelectionBoxItem}"`
    /// (为字符串数组写的模板), 对象项不重写就会显示成类名。下拉项本身仍走 ItemTemplate
    /// 用各自字体渲染; 选中框显示字体名(用当前界面字体), 不改共享模板免得波及其它下拉。
    /// </summary>
    public override string ToString() => Label;
}
