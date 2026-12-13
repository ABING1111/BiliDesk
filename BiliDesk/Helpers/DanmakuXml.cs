using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>
/// 弹幕 XML(B 站兼容格式)的生成与解析(纯函数, 便于单测)。
///
/// 为什么存 XML 而不是 protobuf: 下载产物要能被**外部播放器**直接认出来
/// (PotPlayer/DanDanPlay 等都读 <c>&lt;d p="..."&gt;</c> 这一套), 而 protobuf 只有本应用能解。
///
/// 字段顺序与 B 站导出一致:
/// <c>时间(秒, 3 位小数), 模式, 字号, 颜色(十进制), 发送时间戳, 池, 用户哈希, 弹幕 id</c>。
/// 解析时只取前 4 项 —— 其余字段本应用不需要, 但保留写出以保持格式完整。
/// </summary>
public static class DanmakuXml
{
    private const string Header =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><i><chatserver>chat.bilibili.com</chatserver>" +
        "<chatid>0</chatid><mission>0</mission><maxlimit>99999</maxlimit><state>0</state>" +
        "<real_name>0</real_name><source>k-v</source>";

    /// <summary>
    /// 生成完整 XML 文档。弹幕按时间升序写出; 文本里的 XML 特殊字符会被转义。
    /// </summary>
    public static string Write(IEnumerable<RawDanmaku> danmaku)
    {
        var sb = new StringBuilder(Header);
        if (danmaku != null)
        {
            foreach (var item in danmaku)
            {
                if (string.IsNullOrEmpty(item.Text)) continue;
                var time = Math.Max(0, item.Time);
                var mode = item.Mode is >= 1 and <= 9 ? item.Mode : 1;
                var color = item.Color == 0 ? 0xFFFFFF : item.Color;
                sb.Append("<d p=\"")
                    .Append(time.ToString("0.000", CultureInfo.InvariantCulture))
                    .Append(",1,")                       // 字号: 本应用不区分, 固定 25 档的 1
                    .Append(mode.ToString(CultureInfo.InvariantCulture))
                    .Append(',')
                    .Append(color.ToString(CultureInfo.InvariantCulture))
                    .Append(",0,0,0,0\">")
                    .Append(Escape(item.Text))
                    .Append("</d>");
            }
        }
        sb.Append("</i>");
        return sb.ToString();
    }

    /// <summary>
    /// 解析 XML 文档(容错: 单条坏数据跳过, 不整份失败)。
    /// 返回按时间升序的弹幕列表。
    /// </summary>
    public static List<RawDanmaku> Parse(string? xml)
    {
        var result = new List<RawDanmaku>();
        if (string.IsNullOrWhiteSpace(xml)) return result;

        try
        {
            var document = System.Xml.Linq.XDocument.Parse(xml);
            foreach (var element in document.Descendants("d"))
            {
                var p = element.Attribute("p")?.Value;
                if (string.IsNullOrEmpty(p)) continue;
                var parts = p.Split(',');
                if (parts.Length < 4) continue;
                if (!double.TryParse(parts[0], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var time)) continue;
                if (!int.TryParse(parts[1], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var _)) continue;   // 字号: 忽略但要求合法
                if (!int.TryParse(parts[2], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var mode)) continue;
                if (!uint.TryParse(parts[3], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var color)) continue;

                var text = element.Value;
                if (string.IsNullOrWhiteSpace(text)) continue;
                result.Add(new RawDanmaku(Math.Max(0, time), text, mode, color));
            }
        }
        catch
        {
            // XML 损坏: 当作没有弹幕, 离线播放照常
            return new List<RawDanmaku>();
        }

        result.Sort((a, b) => a.Time.CompareTo(b.Time));
        return result;
    }

    /// <summary>XML 文本转义(&amp; 必须最先替换)。</summary>
    private static string Escape(string text) => text
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;")
        .Replace("'", "&apos;");
}
