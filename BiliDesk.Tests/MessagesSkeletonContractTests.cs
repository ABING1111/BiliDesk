using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 私信页骨架与真实版式的 XAML 契约测试。
///
/// 私信页的三种列表(左栏会话 / 右栏消息 / 互动消息)以前都复用通用 ListRow
/// (40 方头像 + 三条等宽横线), 与真实内容对不上:
///   · 左栏真实是 40 圆头像 + 两行昵称/摘要 + 右上角时间;
///   · 右栏真实是 34 圆头像 + 昵称/时间元信息行 + 限宽气泡;
///   · 创作助手/社区中心的真实内容是 480 宽居中通知卡, 根本没有外层头像/元信息;
///   · 互动消息真实是带外框的卡片 + 38 圆头像 + 右上时间。
/// 这些都是"写错了不报错、只会在加载完成时跳一下"的版式问题, 只能把 XAML 当文本对一遍。
/// </summary>
public class MessagesSkeletonContractTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    [Fact]
    public void 私信页三种骨架都接上专用版式()
    {
        var page = Read("BiliDesk", "Views", "Pages", "MessagesPage.xaml");

        // 左栏会话行
        Assert.Contains("<controls:SkeletonHost Kind=\"MessageSession\"", page);
        // 右栏按当前会话类型切换普通气泡 / 通知卡片
        Assert.Contains("<controls:SkeletonHost Kind=\"{Binding ThreadSkeletonKind}\"", page);
        // 互动消息 Tab 的卡片流
        Assert.Contains("<controls:SkeletonHost Kind=\"FeedCard\"", page);
    }

    [Fact]
    public void 骨架宿主能构建新增的四种版式()
    {
        var host = Read("BiliDesk", "Views", "Controls", "SkeletonHost.xaml.cs");
        foreach (var kind in new[]
        {
            "SkeletonKind.MessageSession",
            "SkeletonKind.MessageThread",
            "SkeletonKind.NotifyCard",
            "SkeletonKind.FeedCard",
        })
        {
            Assert.Contains(kind, host);
        }

        foreach (var control in new[]
        {
            "SkeletonMessageSessionRow",
            "SkeletonMessageRow",
            "SkeletonNotifyCard",
            "SkeletonFeedCard",
        })
        {
            Assert.Contains(control, host);
        }

        var hostXaml = Read("BiliDesk", "Views", "Controls", "SkeletonHost.xaml");
        Assert.Contains("x:Name=\"MessageHost\"", hostXaml);
    }

    [Fact]
    public void 左栏会话骨架保留圆头像与右上角时间()
    {
        var xaml = Read("BiliDesk", "Views", "Controls", "SkeletonMessageSessionRow.xaml");

        // 真实会话行: ListBox Margin=8,10 + Border Padding=8,7
        Assert.Contains("Margin=\"8,7\"", xaml);
        // 40 圆头像
        Assert.Contains("Width=\"40\"", xaml);
        Assert.Contains("Height=\"40\"", xaml);
        Assert.Contains("CornerRadius=\"20\"", xaml);
        // 第三列时间元信息(通用 ListRow 没有这一列)
        Assert.Contains("Width=\"32\"", xaml);
    }

    [Fact]
    public void 右栏气泡骨架保留34圆头像与元信息行()
    {
        var xaml = Read("BiliDesk", "Views", "Controls", "SkeletonMessageRow.xaml");

        // 真实气泡行: 34 / * / 34 三列, 头像 34 圆, 右侧 Margin=9,0,9,0
        Assert.Contains("<ColumnDefinition Width=\"34\" />", xaml);
        Assert.Contains("Width=\"34\"", xaml);
        Assert.Contains("Height=\"34\"", xaml);
        Assert.Contains("CornerRadius=\"17\"", xaml);
        Assert.Contains("Margin=\"9,0,9,0\"", xaml);
        // 元信息行: 昵称 + 时间
        Assert.Contains("Margin=\"2,0,0,4\"", xaml);
    }

    [Fact]
    public void 通知卡骨架是480宽居中卡片且不带头像()
    {
        var xaml = Read("BiliDesk", "Views", "Controls", "SkeletonNotifyCard.xaml");

        Assert.Contains("MaxWidth=\"480\"", xaml);
        Assert.Contains("Width=\"480\"", xaml);
        Assert.Contains("HorizontalAlignment=\"Center\"", xaml);
        Assert.Contains("CornerRadius=\"12\"", xaml);

        // 通知卡不画头像/元信息块, 与网页版 MsgNotify 一致
        Assert.DoesNotContain("CornerRadius=\"20\"", xaml);
        Assert.DoesNotContain("CornerRadius=\"17\"", xaml);
    }

    [Fact]
    public void 互动消息骨架保留卡片外框与右上时间()
    {
        var xaml = Read("BiliDesk", "Views", "Controls", "SkeletonFeedCard.xaml");

        Assert.Contains("Padding=\"14,12\"", xaml);
        Assert.Contains("CornerRadius=\"10\"", xaml);
        Assert.Contains("Width=\"38\"", xaml);
        Assert.Contains("Height=\"38\"", xaml);
        Assert.Contains("CornerRadius=\"19\"", xaml);
        // 右上时间
        Assert.Contains("Width=\"34\"", xaml);
    }

    [Fact]
    public void 官方通知会话选择通知卡骨架()
    {
        var vm = Read("BiliDesk", "ViewModels", "MessagesViewModel.cs");
        var kindLine = Regex.Match(vm, @"ThreadSkeletonKind\s*=>[^;]+;");
        Assert.True(kindLine.Success, "MessagesViewModel 里找不到 ThreadSkeletonKind 的表达式");
        Assert.Contains("SkeletonKind.NotifyCard", kindLine.Value);
        Assert.Contains("SkeletonKind.MessageThread", kindLine.Value);

        Assert.True(new MsgSession { SystemMsgType = 7 }.IsOfficialNotifySession);
        Assert.False(new MsgSession { SystemMsgType = 0 }.IsOfficialNotifySession);
    }

    [Fact]
    public void 通知卡片在会话区居中而不是贴左()
    {
        var page = Read("BiliDesk", "Views", "Pages", "MessagesPage.xaml");

        // 官方通知卡片按网页版 MsgNotify 居中; 贴左会和 480 宽卡片右侧留出一大块空白
        var notify = Regex.Match(page, @"<Border x:Name=""PeerNotify""(?<attrs>[^>]*)>", RegexOptions.Singleline);
        Assert.True(notify.Success, "MessagesPage.xaml 里找不到 PeerNotify");
        Assert.Contains("HorizontalAlignment=\"Center\"", notify.Groups["attrs"].Value);
    }

    [Fact]
    public void 通知卡信息行的标题列共用宽度()
    {
        // 网页版 MsgNotify 用 table, 所有信息行的 detail 在同一列对齐。
        // 每行各自一个 Grid + Auto 列时, "参考登录地"比"登录方式"宽一个字, 下面几行的内容
        // 就会跟着右移 —— 正是"创作助手/社区中心的元信息位置不符合"的观感来源。
        var page = Read("BiliDesk", "Views", "Pages", "MessagesPage.xaml");

        Assert.Contains("Grid.IsSharedSizeScope=\"True\"", page);
        Assert.Contains("SharedSizeGroup=\"MsgNotifyModuleTitle\"", page);
    }
}