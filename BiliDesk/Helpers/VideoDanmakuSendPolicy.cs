using System;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>
/// 点播视频发送弹幕的纯逻辑(2026-12-12 新增): 正文归一化 + 进度夹取 + 接口错误码转人话。
///
/// ★ 与 <see cref="LiveDanmakuSendPolicy"/> 分开而不是复用:
///   · 视频弹幕上限是 100 字, 直播是 20 字 —— 共用一份常量迟早会把一边改坏;
///   · 视频弹幕还要带"发送时进度(毫秒)", 这是直播没有的参数。
///   两者共用的只有"去空白 / 折换行 / 不截出半个代理对"这套写法, 量很小, 分开更清楚。
///
/// ★ 为什么把归一化放在纯函数里: 发送接口对正文有硬限制, 超长会被服务端整条拒绝;
///   而输入框的 MaxLength 挡不住粘贴、输入法上屏、快捷键发送这些路径, 必须在发送前再归一化一次。
/// </summary>
public static class VideoDanmakuSendPolicy
{
    /// <summary>
    /// 视频弹幕正文上限。
    /// ★ B 站普通账号的视频弹幕上限是 100 字(直播的 20 字是另一套规则)。
    ///   按最保守的普通账号卡, 不为极少数高等级账号放宽。
    /// </summary>
    public const int MaxTextLength = 100;

    /// <summary>
    /// 把用户输入整理成可以发送的正文:
    ///   · 去掉首尾空白;
    ///   · 换行/制表符折成单个空格(视频弹幕是单行, 原样发出去会被服务端拒绝或吞掉后半段);
    ///   · 超过 <see cref="MaxTextLength"/> 时截断, 且**不截出半个代理对** ——
    ///     单独的高位代理会让 JSON/表单序列化出问题(表情变问号甚至抛异常)。
    /// </summary>
    public static string NormalizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Trim())
        {
            if (ch is '\r' or '\n' or '\t')
            {
                // 连续空白只留一个空格, 避免 "a\r\n\r\nb" 变成 "a   b"
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            sb.Append(ch);
        }

        var normalized = sb.ToString().TrimEnd();
        if (normalized.Length <= MaxTextLength) return normalized;

        var cut = MaxTextLength;
        if (char.IsHighSurrogate(normalized[cut - 1])) cut--;
        return normalized[..cut];
    }

    /// <summary>
    /// 把发送时的播放进度(毫秒)夹进视频有效区间。
    ///
    /// ★ 为什么必须夹: 进度是弹幕在时间轴上的落点, 负数/超过总时长都会被服务端拒绝;
    ///   而 <c>_mp.Time</c> 在起播/跳转的瞬间可能给出 -1 或旧片源的残值。
    ///   总时长未知(0)时只保证非负 —— 服务端自己会按稿件时长校验。
    /// </summary>
    public static long ClampProgress(long timeMs, long totalMs)
    {
        if (timeMs < 0) timeMs = 0;
        if (totalMs > 0 && timeMs > totalMs) timeMs = totalMs;
        return timeMs;
    }

    /// <summary>
    /// 把发送接口的业务码转成用户能看懂的话。
    ///
    /// ★ 错误码来自视频弹幕发送接口(/x/v2/dm/post)的公开文档与社区记录:
    ///   -101 未登录 / -111 csrf 失效 / -400 参数错误 / -403 无权限 /
    ///   36701 敏感词 / 36702 非法字符 / 36703 发送频率过快 / 36704 视频已关闭弹幕。
    ///   其余一律退回服务端 message, 没有 message 才用 code 兜底 ——
    ///   不要把裸数字直接甩给用户。
    /// </summary>
    public static string DescribeError(int code, string? message)
    {
        var fallback = string.IsNullOrWhiteSpace(message)
            ? $"发送失败 (code {code})"
            : message!.Trim();

        return code switch
        {
            -101 => "请先登录后再发送弹幕",
            -111 => "登录状态已失效, 请重新登录",
            -400 => "弹幕内容不合法, 请修改后再试",
            -403 => "当前账号无权在该视频发送弹幕",
            -404 => "视频不存在或已被删除",
            36700 => "弹幕服务暂时不可用, 请稍后再试",
            36701 => "弹幕内容包含敏感词, 请修改后再试",
            36702 => "弹幕内容包含非法字符, 请修改后再试",
            36703 => "发送频率过快, 请稍后再试",
            36704 => "该视频已关闭弹幕",
            _ => fallback
        };
    }
}
