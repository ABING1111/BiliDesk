using System.Reflection;
using System.Text.Json;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 评论 <c>content.members</c> → <see cref="CommentItem.MentionMids"/> 的解析(2026-12-06)。
///
/// ★ 实测依据: /x/v2/reply/main 与 /x/v2/reply/reply 的 content 都带 members[],
///   元素形如 { mid, uname, avatar, ... }; mid 可能以**字符串**下发("45845312")。
/// ★ 沿用 CommentUpLikeTests 的做法: 用反射直接打到 private 的 ApiClient.ParseComment,
///   防止后续重构把这条解析悄悄挪走(UI 上就表现为"@ 的人点不进主页")。
/// </summary>
public class CommentMentionMidsTests
{
    private static CommentItem Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var method = typeof(ApiClient).GetMethod(
            "ParseComment", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var item = method!.Invoke(null, new object[] { doc.RootElement, false, 0L });
        return Assert.IsType<CommentItem>(item);
    }

    [Fact]
    public void content_members解析为昵称到mid映射()
    {
        var item = Parse("""
            {
              "rpid": 325808192640,
              "mid": 1,
              "content": {
                "message": "@铭-逝忆 说得对",
                "members": [ { "mid": "45845312", "uname": "铭-逝忆", "avatar": "" } ]
              }
            }
            """);

        Assert.True(item.MentionMids.ContainsKey("铭-逝忆"));
        Assert.Equal(45845312, item.MentionMids["铭-逝忆"]);
    }

    [Fact]
    public void mid为数字也能解析()
    {
        var item = Parse("""
            {
              "rpid": 1,
              "content": {
                "message": "@Alice hi",
                "members": [ { "mid": 12345, "uname": "Alice" } ]
              }
            }
            """);

        Assert.Equal(12345, item.MentionMids["Alice"]);
    }

    [Fact]
    public void 缺少members时映射为空且不抛异常()
    {
        var item = Parse("""
            { "rpid": 1, "content": { "message": "@某人 hi" } }
            """);

        Assert.Empty(item.MentionMids);
        Assert.True(item.HasMentions); // 通用扫描仍能识别(用于无 members 时的染色)
    }

    [Fact]
    public void 空members数组不报错()
    {
        var item = Parse("""
            { "rpid": 1, "content": { "message": "普通评论", "members": [] } }
            """);

        Assert.Empty(item.MentionMids);
    }
}
