using System;
using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// 搜索联想词的纯规则(2026-12-13)。
///
/// 只回答两件事: 这个输入值不值得发请求、远端返回的词条怎么收。不碰网络和界面 ——
/// 两个搜索入口(首页搜索卡 / 搜索页搜索卡)共用同一份判断, 避免各写一套去重与截断,
/// 时间一长两边表现就不一样了。
/// </summary>
public static class SearchSuggestionPolicy
{
    /// <summary>
    /// 最多展示多少条。联想是"扫一眼就能挑"的辅助列表, 再长就比搜索历史更难用了。
    /// </summary>
    public const int MaxItems = 10;

    /// <summary>
    /// 搜索词与单条联想词的长度上限。超过这个长度的输入服务端也不会给出有意义的候选,
    /// 直接不请求; 单条超长词条同理丢掉, 免得把一行撑满。
    /// </summary>
    public const int MaxTermLength = 200;

    /// <summary>去首尾空白。输入框里的前后空格不该参与请求, 也不该被当成不同的词。</summary>
    public static string TrimQuery(string? raw) => (raw ?? "").Trim();

    /// <summary>空串、纯空白、超长输入都不发请求。</summary>
    public static bool ShouldQuery(string? raw)
    {
        var term = TrimQuery(raw);
        return term.Length is > 0 and <= MaxTermLength;
    }

    /// <summary>
    /// 去空白、丢空串和超长项、按原顺序去重、最多 <see cref="MaxItems"/> 条。
    /// 返回新列表, 不修改入参。
    /// </summary>
    public static List<string> Normalize(IEnumerable<string>? terms)
    {
        var result = new List<string>();
        if (terms == null) return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in terms)
        {
            var term = TrimQuery(raw);
            if (term.Length == 0 || term.Length > MaxTermLength) continue;
            if (!seen.Add(term)) continue;
            result.Add(term);
            if (result.Count == MaxItems) break;
        }
        return result;
    }
}
