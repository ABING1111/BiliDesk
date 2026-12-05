using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// Release 正文清洗。2026-12-05 起更新公告不再包含下载板块(安装包清单 / SHA256),
/// 清洗只负责去掉开头重复的版本标题与尾部空行/分隔线, 正文必须原样保留。
/// </summary>
public class ReleaseNotesTests
{
    /// <summary>照抄 v1.9.0 的真实 Release body: 没有开头重复标题, 也没有下载段。</summary>
    private const string Sample = """
### 新增

- **视频搜索排序**：搜索结果支持按最新发布排序（PR #139）。
- **点播本地回放缓存**：回退到已播过的位置时不再重新向 CDN 拉流。

### 修复

- **长视频进度条**：修复拖动进度条后画面回到初始位置。
- **音频卡顿 / 掉线**：检测到「视频在走、音频卡住」时自动重选音轨 → 重建 input 恢复。

### 界面 / 体验

- 播放页评论区、动态卡、搜索排序统一为直播页矩形圆角按钮样式。

### 说明

- 覆盖安装即可，配置与缓存都会保留。
""";

    [Fact]
    public void 新格式正文原样保留()
    {
        Assert.Equal(Sample, ReleaseNotes.Clean(Sample, "1.9.0"));
    }

    [Fact]
    public void 正文里的下载分组不会被截断()
    {
        var body = """
### 新增

- 下载器支持选择保存目录。

### 下载

- 下载速度提升, 断点续传更稳。
- 修复下载完成后文件名异常。

### 修复

- 其它一条重要修复。
""";

        var clean = ReleaseNotes.Clean(body, "1.10.0");

        // ★ 核心回归: 「### 下载」只是普通的功能分组, 不能从这里把后面的正文截掉。
        Assert.Contains("### 下载", clean);
        Assert.Contains("下载速度提升", clean);
        Assert.Contains("### 修复", clean);
        Assert.Contains("其它一条重要修复", clean);
    }

    [Fact]
    public void 去掉开头重复的版本标题()
    {
        var body = """
## 1.8.1 更新内容

### 新增

- 一条。
""";
        var clean = ReleaseNotes.Clean(body, "1.8.1");
        Assert.DoesNotContain("## 1.8.1 更新内容", clean);
        Assert.StartsWith("### 新增", clean);
    }

    [Fact]
    public void 带品牌前缀的重复标题也认()
    {
        var body = "## BiliDesk v1.8.1 更新内容\n\n### 修复\n\n- 一条。";
        var clean = ReleaseNotes.Clean(body, "1.8.1");
        Assert.DoesNotContain("更新内容", clean);
        Assert.StartsWith("### 修复", clean);
    }

    [Fact]
    public void 首行不是重复标题时一个标题都不删()
    {
        var body = "### 新增\n\n- 一条。";
        Assert.Equal(body, ReleaseNotes.Clean(body, "1.7.0"));
    }

    [Fact]
    public void 旧公告的下载与校验和也原样显示()
    {
        // ★ 2026-12-05 决策: 公告不再写下载段, 应用也不再按「下载」标题截断。
        //   过渡期检查到旧公告时, 末尾这段会一起显示 —— 这是预期行为, 不是回归。
        var body = """
### 修复

- 一条。

---

### 下载

- `BiliDesk-1.9.0-setup.exe` · 安装版
- `BiliDesk-1.9.0-portable.zip` · 便携版

### SHA256

```text
E25BAD4EBB3AE905EB08E7491FF72CAE2CE6D99B353661668B6B1E7F19D0EF63  BiliDesk-1.9.0-setup.exe
```
""";
        var clean = ReleaseNotes.Clean(body, "1.9.0");
        Assert.Contains("### 下载", clean);
        Assert.Contains("便携版", clean);
        Assert.Contains("### SHA256", clean);
        Assert.Contains("E25BAD4E", clean);
    }

    [Fact]
    public void 尾部空行与分隔线去掉()
    {
        var body = "### 修复\n\n- 一条。\n\n---\n\n";
        Assert.Equal("### 修复\n\n- 一条。", ReleaseNotes.Clean(body, "1.9.0"));
    }

    [Fact]
    public void 正文中间的分隔线不动()
    {
        var body = "### 修复\n\n- 一条。\n\n---\n\n### 说明\n\n- 覆盖安装即可。";
        Assert.Equal(body, ReleaseNotes.Clean(body, "1.9.0"));
    }

    [Fact]
    public void CRLF与BOM不影响清洗()
    {
        var body = "\uFEFF## 1.8.0 更新内容\r\n\r\n### 新增\r\n\r\n- 一条。\r\n";
        var clean = ReleaseNotes.Clean(body, "1.8.0");
        Assert.Equal("### 新增\n\n- 一条。", clean.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n")]
    public void 空正文返回空串(string? body)
    {
        Assert.Equal("", ReleaseNotes.Clean(body, "1.8.1"));
    }
}