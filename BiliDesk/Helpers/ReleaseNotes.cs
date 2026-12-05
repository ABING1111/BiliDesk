using System;

namespace BiliDesk.Helpers;

/// <summary>
/// Release 正文(发布脚本写的那段 Markdown)的清洗规则。
///
/// ★ 为什么需要: GitHub Release 的 body 最前面会重复一次版本标题
///   (如 `## 1.8.1 更新内容` / `## BiliDesk v1.8.1 更新内容`), 而弹窗顶部 Hero
///   已经写了"发现新版本 v1.8.1", 正文里再挂一条同样意思的标题只是重复。
///
/// ★ 2026-12-05: 发布方式改为"更新公告不再包含下载板块"(安装包清单与 SHA256 不再写进
///   Release body), 所以这里**不再从 `### 下载` 处截断**。正文完整渲染 —— 新公告里
///   出现名为「下载」的功能分组(比如下载器相关的改动)时也不会被误伤。
///   过渡期检查到 v1.9.0 及更早的旧公告时, 末尾那段安装包/SHA256 会一起显示, 这是
///   预期的取舍, 不要为了"眼不见"再加回按标题猜测段落边界的逻辑。
///
/// ★ 清洗只认"行首标记": 重复标题以 # 开头; 正文里的"下载"二字不做任何匹配。
/// </summary>
public static class ReleaseNotes
{
    /// <summary>
    /// 清洗一份 Release 正文: 只去掉开头的重复版本标题与尾部的空行/分隔线, 其余原样保留。
    /// </summary>
    /// <param name="markdown">Release body 原文</param>
    /// <param name="version">版本号(不带 v), 用于识别重复标题; 可为空</param>
    public static string Clean(string? markdown, string? version = null)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";

        var text = markdown
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .TrimStart('\uFEFF')
            .Trim();

        var lines = text.Split('\n');

        // 1) 开头第一个非空行是"## 1.8.1 更新内容"这类重复标题 ⇒ 跳过它
        var start = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            start = IsDuplicateTitle(line, version) ? i + 1 : i;
            break;
        }

        // 2) 尾部残留的空行与分隔线一并去掉; ★ 不按"下载"等标题截断正文(见类注释):
        //    公告正文从 2026-12-05 起不含下载板块, 但正文中部仍可能出现名为「下载」的
        //    功能分组, 截断会把后面的真实内容一起吞掉。
        var end = lines.Length;
        while (end > start)
        {
            var line = lines[end - 1].Trim();
            if (line.Length == 0 || IsRule(line)) end--;
            else break;
        }

        return string.Join("\n", lines[start..end]).Trim();
    }

    /// <summary>
    /// 是否"重复的版本标题"。判据放宽到"含『更新内容』"——
    /// 发布脚本可能写成 `## 1.8.1 更新内容`、`## BiliDesk v1.8.1 更新内容`, 甚至英文标题。
    /// </summary>
    private static bool IsDuplicateTitle(string trimmedLine, string? version)
    {
        if (trimmedLine.Length == 0 || trimmedLine[0] != '#') return false;
        var text = trimmedLine.TrimStart('#').Trim();
        if (text.Length == 0) return false;
        if (text.Contains("更新内容", StringComparison.Ordinal)) return true;
        return !string.IsNullOrEmpty(version)
               && text.StartsWith(version, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRule(string trimmedLine)
    {
        if (trimmedLine.Length < 3) return false;
        var c = trimmedLine[0];
        if (c != '-' && c != '*' && c != '_') return false;
        foreach (var ch in trimmedLine)
            if (ch != c) return false;
        return true;
    }
}
